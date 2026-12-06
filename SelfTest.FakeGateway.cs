using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MuseDesktop;

internal static partial class SelfTest
{
    /// <summary>
    /// Loopback stand-in for wss://hatch.metaaivm.com/v1/noise. Each WebSocket gets a real Noise XX
    /// responder handshake. It serves the VM file routes (/fs/upload, /fs/stat, /fs/raw/...), the node
    /// routes (register, capabilities, heartbeat, invoke-ack, invoke-result, /chat/subscribe), and
    /// test routes (/echo, /big, /hang); large bodies go out as Response + BodyChunk frames. Tests can
    /// push events on the live subscription, end it, or drop the connection.
    /// </summary>
    private sealed class FakeNoiseGateway : IAsyncDisposable
    {
        private const int ResponseChunkBytes = 40 * 1024;
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly List<Task> _connectionTasks = new();
        private Task? _acceptTask;
        private volatile Connection? _current;
        private int _connections;
        private int _registrations;
        private int _heartbeats;

        public int Port { get; private set; }
        public ConcurrentDictionary<string, byte[]> Files { get; } = new();
        public ConcurrentDictionary<string, bool> Directories { get; } = new();
        public ConcurrentBag<long> HungStreams { get; } = new();
        public ConcurrentBag<long> ResetStreams { get; } = new();
        public ConcurrentBag<string> RawRequests { get; } = new();
        public ConcurrentBag<string> InvokeAcks { get; } = new();
        public ConcurrentDictionary<string, string> InvokeResults { get; } = new();
        public ConcurrentDictionary<string, string> InvokeResultPaths { get; } = new();
        public ConcurrentDictionary<string, int> ResultCounts { get; } = new();
        public string[] RejectIds { get; init; } = Array.Empty<string>();

        public int Connections => Volatile.Read(ref _connections);
        public int Registrations => Volatile.Read(ref _registrations);
        public int Heartbeats => Volatile.Read(ref _heartbeats);
        public bool HasLiveSubscription => _current?.SubscriptionStreamId is not null;

        /// <summary>First protocol-level failure seen (decrypt, framing); dropped sockets do not count.</summary>
        public string? Error { get; private set; }
        public string ErrorSuffix => Error is null ? "" : $"(gateway error: {Error})";

        public void Start()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public async Task PushEventAsync(object evt)
        {
            var conn = _current ?? throw new InvalidOperationException("No live gateway connection.");
            long id = conn.SubscriptionStreamId ?? throw new InvalidOperationException("No live subscription.");
            byte[] line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(evt) + "\n");
            await conn.SendAsync(t => t.EncryptServiceBodyChunk(id, line, endBody: false), _cts.Token);
        }

        /// <summary>Ends the live subscription stream the way a gateway restart would (end_body).</summary>
        public async Task EndSubscriptionAsync()
        {
            var conn = _current ?? throw new InvalidOperationException("No live gateway connection.");
            long id = conn.SubscriptionStreamId ?? throw new InvalidOperationException("No live subscription.");
            conn.SubscriptionStreamId = null;
            await conn.SendAsync(t => t.EncryptServiceBodyChunk(id, ReadOnlySpan<byte>.Empty, endBody: true), _cts.Token);
        }

        /// <summary>Cuts the live TCP connection without a WebSocket close.</summary>
        public void DropConnection()
        {
            var conn = _current;
            if (conn is null) return;
            conn.Dropped = true;
            _current = null;
            try { conn.Client.Client.Close(0); } catch { }
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(ct);
                }
                catch
                {
                    return;
                }
                Interlocked.Increment(ref _connections);
                var task = Task.Run(() => ServeConnectionAsync(client, ct));
                lock (_connectionTasks) _connectionTasks.Add(task);
            }
        }

        private async Task ServeConnectionAsync(TcpClient client, CancellationToken ct)
        {
            Connection? conn = null;
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    string upgradeRequest = await ReadHttpHeaderAsync(stream, ct);
                    string key = Regex.Match(upgradeRequest, @"Sec-WebSocket-Key:\s*(\S+)", RegexOptions.IgnoreCase).Groups[1].Value;
                    string accept = Convert.ToBase64String(SHA1.HashData(
                        Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                        "Sec-WebSocket-Accept: " + accept + "\r\n\r\n"), ct);

                    using var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.Zero);
                    using var handshake = new NoiseXxHandshake(initiator: false);
                    handshake.ReadMessage1(await ReceiveAsync(ws, ct) ?? throw new IOException("closed in handshake msg1"));
                    await SendRawAsync(ws, handshake.WriteMessage2(ReadOnlySpan<byte>.Empty), ct);
                    handshake.ReadMessage3(await ReceiveAsync(ws, ct) ?? throw new IOException("closed in handshake msg3"));
                    var (send, recv) = handshake.Split();
                    using var tx = new NoiseTransport(send, recv);
                    conn = new Connection(client, ws, tx);
                    _current = conn;

                    var open = new Dictionary<long, (HatchApplicationRequest Request, MemoryStream Body)>();
                    while (!ct.IsCancellationRequested)
                    {
                        byte[]? packet = await ReceiveAsync(ws, ct);
                        if (packet is null)
                        {
                            try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", ct); } catch { }
                            return;
                        }

                        var frame = tx.DecryptIncomingPacket(packet, isServerEnvelope: false);
                        if (frame is null) continue;
                        long id = frame.StreamId;
                        bool complete;
                        if (frame.Reset is not null)
                        {
                            ResetStreams.Add(id);
                            open.Remove(id);
                            continue;
                        }
                        if (frame.Request is not null)
                        {
                            var body = new MemoryStream();
                            body.Write(frame.Request.Body);
                            open[id] = (frame.Request, body);
                            complete = frame.Request.EndBody;
                        }
                        else if (frame.BodyChunk is not null && open.TryGetValue(id, out var pending))
                        {
                            pending.Body.Write(frame.BodyChunk.Data);
                            complete = frame.BodyChunk.EndBody;
                        }
                        else
                        {
                            continue;
                        }
                        if (!complete) continue;

                        var (request, requestBody) = open[id];
                        open.Remove(id);
                        var reply = Handle(conn, id, request, requestBody.ToArray());
                        if (reply.Status == 0) continue; // /hang never answers
                        await SendResponseAsync(conn, id, reply, ct);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or WebSocketException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                // Closed, aborted or dropped connections are normal here.
            }
            catch (Exception ex)
            {
                Error ??= ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                if (conn is not null && ReferenceEquals(_current, conn)) _current = null;
            }
        }

        private readonly record struct Reply(int Status, string ContentType, byte[] Body, bool KeepOpen = false);

        private Reply Handle(Connection conn, long id, HatchApplicationRequest req, byte[] body)
        {
            string path = req.Path;
            string query = "";
            int q = path.IndexOf('?');
            if (q >= 0)
            {
                query = path[(q + 1)..];
                path = path[..q];
            }

            switch (req.Verb, path)
            {
                case ("POST", "/echo"):
                    return new Reply(200, "application/octet-stream", body);
                case ("GET", "/big"):
                    return new Reply(200, "application/octet-stream", new byte[int.Parse(query.Split('=')[1])]);
                case ("POST", "/hang"):
                    HungStreams.Add(id);
                    return new Reply(0, "", Array.Empty<byte>());
                case ("POST", VmFileTransfer.UploadRoute):
                    return HandleUpload(req, body);
                case ("POST", VmFileTransfer.StatRoute):
                    return HandleStat(body);
                case ("POST", "/api/nodes/register"):
                    Interlocked.Increment(ref _registrations);
                    return Json(200, new { ok = true });
                case ("POST", "/client/register-capabilities"):
                    return Json(200, new { accepted_device_commands = Array.Empty<string>(), rejected_ids = RejectIds });
                case ("POST", "/api/nodes/heartbeat"):
                    Interlocked.Increment(ref _heartbeats);
                    return Json(200, new { ok = true });
                case ("POST", "/nodes/invoke-ack"):
                    InvokeAcks.Add(ReadJsonString(body, "invoke_id"));
                    return Json(200, new { ok = true });
                case ("POST", "/nodes/invoke-result"):
                case ("POST", "/client/invoke-result"):
                    string invokeId = ReadJsonString(body, "invoke_id");
                    InvokeResults[invokeId] = Encoding.UTF8.GetString(body);
                    InvokeResultPaths[invokeId] = path;
                    ResultCounts.AddOrUpdate(invokeId, 1, (_, n) => n + 1);
                    return Json(200, new { ok = true });
                case ("POST", "/chat/subscribe"):
                    conn.SubscriptionStreamId = id;
                    return new Reply(200, "application/x-ndjson", Array.Empty<byte>(), KeepOpen: true);
            }

            if (req.Verb == "GET" && path.StartsWith(VmFileTransfer.RawRoutePrefix, StringComparison.Ordinal))
            {
                string rel = string.Join('/', path[VmFileTransfer.RawRoutePrefix.Length..].Split('/').Select(Uri.UnescapeDataString));
                RawRequests.Add(rel);
                return Files.TryGetValue(rel, out var data)
                    ? new Reply(200, "application/octet-stream", data)
                    : Json(404, new { error = "not_found" });
            }
            return Json(404, new { error = "no_route" });
        }

        private Reply HandleUpload(HatchApplicationRequest req, byte[] body)
        {
            string contentType = req.Headers.FirstOrDefault(h => h.Key == "content-type")?.Value ?? "";
            string boundary = contentType.Split("boundary=")[1];
            byte[] headerEnd = Encoding.ASCII.GetBytes("\r\n\r\n");
            int start = body.AsSpan().IndexOf(headerEnd) + headerEnd.Length;
            int end = body.AsSpan().LastIndexOf(Encoding.ASCII.GetBytes("\r\n--" + boundary + "--"));
            string partHeader = Encoding.UTF8.GetString(body, 0, start);
            string fileName = Regex.Match(partHeader, "name=\"file\"; filename=\"([^\"]*)\"").Groups[1].Value;
            if (start < headerEnd.Length || end < start || fileName.Length == 0)
            {
                return Json(400, new { error = "bad_multipart" });
            }

            string dir = Guid.NewGuid().ToString("N")[..8];
            Files[$"uploads/{dir}/{fileName}"] = body[start..end];
            // An absolute home path exercises the uploads/... normalization on the client.
            return Json(200, new { path = $"/home/muse/uploads/{dir}/{fileName}", size = end - start });
        }

        private Reply HandleStat(byte[] body)
        {
            using var doc = JsonDocument.Parse(body);
            string rel = doc.RootElement.GetProperty("path").GetString() ?? "";
            if (rel == "workspace/huge.bin") return Json(200, new { type = "file", size = 60L * 1024 * 1024 });
            if (Directories.ContainsKey(rel)) return Json(200, new { type = "directory", size = 0L });
            if (Files.TryGetValue(rel, out var data)) return Json(200, new { type = "file", size = (long)data.Length });
            return Json(404, new { error = "not_found" });
        }

        private static Reply Json(int status, object value) =>
            new(status, "application/json", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)));

        private static string ReadJsonString(byte[] body, string property)
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty(property, out var v) ? v.GetString() ?? "" : "";
        }

        private static async Task SendResponseAsync(Connection conn, long id, Reply reply, CancellationToken ct)
        {
            byte[] payload = reply.Body;
            int first = Math.Min(payload.Length, ResponseChunkBytes);
            bool endNow = !reply.KeepOpen && first == payload.Length;
            var head = new HatchApplicationResponse(
                reply.Status, new[] { new HatchHeader("content-type", reply.ContentType) }, payload[..first], EndBody: endNow);
            await conn.SendAsync(t => t.EncryptServiceResponse(id, head), ct);

            for (int offset = first; offset < payload.Length; offset += ResponseChunkBytes)
            {
                int start = offset;
                int len = Math.Min(ResponseChunkBytes, payload.Length - offset);
                bool last = start + len >= payload.Length;
                await conn.SendAsync(t => t.EncryptServiceBodyChunk(id, payload.AsSpan(start, len), last), ct);
            }
        }

        private static async Task<string> ReadHttpHeaderAsync(NetworkStream stream, CancellationToken ct)
        {
            var bytes = new List<byte>(1024);
            var one = new byte[1];
            while (bytes.Count < 16 * 1024)
            {
                if (await stream.ReadAsync(one, ct) == 0) throw new IOException("Client closed before the WebSocket upgrade.");
                bytes.Add(one[0]);
                if (bytes.Count >= 4 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n') break;
            }
            return Encoding.ASCII.GetString(bytes.ToArray());
        }

        private static async Task<byte[]?> ReceiveAsync(WebSocket ws, CancellationToken ct)
        {
            var buffer = new byte[64 * 1024];
            using var ms = new MemoryStream();
            while (true)
            {
                var res = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (res.MessageType == WebSocketMessageType.Close) return null;
                ms.Write(buffer, 0, res.Count);
                if (res.EndOfMessage) return ms.ToArray();
            }
        }

        private static Task SendRawAsync(WebSocket ws, byte[] data, CancellationToken ct) =>
            ws.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Binary, endOfMessage: true, ct);

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            DropConnection();
            if (_acceptTask is not null)
            {
                try { await _acceptTask; } catch { }
            }
            Task[] tasks;
            lock (_connectionTasks) tasks = _connectionTasks.ToArray();
            try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            _cts.Dispose();
        }

        /// <summary>One accepted WebSocket; sends are serialized so Noise nonces stay in order.</summary>
        private sealed class Connection
        {
            private readonly SemaphoreSlim _sendLock = new(1, 1);

            public Connection(TcpClient client, WebSocket ws, NoiseTransport tx)
            {
                Client = client;
                Ws = ws;
                Tx = tx;
            }

            public TcpClient Client { get; }
            public WebSocket Ws { get; }
            public NoiseTransport Tx { get; }
            public long? SubscriptionStreamId { get; set; }
            public volatile bool Dropped;

            public async Task SendAsync(Func<NoiseTransport, List<byte[]>> encrypt, CancellationToken ct)
            {
                await _sendLock.WaitAsync(ct);
                try
                {
                    foreach (var pkt in encrypt(Tx))
                    {
                        await Ws.SendAsync(new ArraySegment<byte>(pkt), WebSocketMessageType.Binary, endOfMessage: true, ct);
                    }
                }
                finally
                {
                    _sendLock.Release();
                }
            }
        }
    }
}
