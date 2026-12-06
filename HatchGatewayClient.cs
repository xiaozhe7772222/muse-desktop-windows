using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MuseDesktop;

public sealed record HatchVmLease(
    string VmName,
    string VmAuthToken,
    bool IsDefault,
    bool IsConfidential);

public sealed record HatchRpcResult(
    int Status,
    IReadOnlyList<HatchHeader> Headers,
    byte[] Body)
{
    public string Text => Encoding.UTF8.GetString(Body);
    public JsonDocument ParseJson() => JsonDocument.Parse(Body);
}

/// <summary>Raised when a gateway response grows past the caller's byte limit.</summary>
public sealed class HatchResponseTooLargeException : IOException
{
    public long LimitBytes { get; }

    public HatchResponseTooLargeException(string label, long limitBytes)
        : base($"Gateway response for {label} exceeded {limitBytes} bytes.")
    {
        LimitBytes = limitBytes;
    }
}

/// <summary>
/// REST client for https://hatch-api.meta.ai (OAuth token check + VM lease lookup).
/// </summary>
public static class HatchApiClient
{
    private const string Origin = "https://hatch-api.meta.ai";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public static async Task<JsonDocument> VerifyOAuthTokenAsync(string abraToken, CancellationToken ct = default)
    {
        return await GetJsonAsync("/hatch/verify_oauth_token", abraToken, ct);
    }

    public static async Task<List<HatchVmLease>> FetchLeasedVmsAsync(string abraToken, CancellationToken ct = default)
    {
        using var doc = await GetJsonAsync("/hatch/fetch_leased_vm", abraToken, ct);
        var list = new List<HatchVmLease>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            string name = el.TryGetProperty("vm_name", out var vn) ? vn.GetString() ?? "" : "";
            string tok = el.TryGetProperty("vm_auth_token", out var vt) ? vt.GetString() ?? "" : "";
            bool isDef = el.TryGetProperty("default", out var df) && df.ValueKind == JsonValueKind.True;
            bool isConf = el.TryGetProperty("is_confidential", out var cf) && cf.ValueKind == JsonValueKind.True;
            if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(tok))
            {
                list.Add(new HatchVmLease(name, tok, isDef, isConf));
            }
        }
        return list;
    }

    private static async Task<JsonDocument> GetJsonAsync(string path, string abraToken, CancellationToken ct)
    {
        if (!SessionTokenVault.IsValidAbraToken(abraToken))
        {
            throw new ArgumentException("Invalid or missing ABRA OAuth token.");
        }
        using var req = new HttpRequestMessage(HttpMethod.Get, Origin + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", abraToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await Http.SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Hatch API {path} returned HTTP {(int)resp.StatusCode}: {body}");
        }
        return JsonDocument.Parse(body);
    }
}

/// <summary>
/// Native WebSocket + Noise_XX_25519_AESGCM_SHA256 RPC client for wss://hatch.metaaivm.com/v1/noise.
/// </summary>
public sealed class HatchGatewayClient : IAsyncDisposable
{
    private const string GatewayBaseUrl = "wss://hatch.metaaivm.com/v1/noise";

    private readonly string _gatewayBaseUrl;
    private readonly ClientWebSocket _ws = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<long, PendingStream> _pending = new();
    private readonly ConcurrentDictionary<long, SubscriptionStream> _subscriptions = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public event Action<string>? OnDisconnected;

    private NoiseTransport? _transport;
    private Task? _recvLoop;

    public bool IsConnected => _ws.State == WebSocketState.Open && _transport is not null;

    /// <param name="gatewayBaseUrl">Overrides the production gateway URL; the self-test points it at a loopback fake.</param>
    public HatchGatewayClient(string? gatewayBaseUrl = null)
    {
        _gatewayBaseUrl = gatewayBaseUrl ?? GatewayBaseUrl;
    }

    public async Task ConnectAsync(
        HatchVmLease lease,
        string appId = "endo-macos",
        CancellationToken ct = default)
    {
        string url = $"{_gatewayBaseUrl}?vm_id={Uri.EscapeDataString(lease.VmName)}" +
                     $"&auth_token={Uri.EscapeDataString(lease.VmAuthToken)}" +
                     $"&app_id={Uri.EscapeDataString(appId)}" +
                     $"&request_id={Guid.NewGuid()}";

        await _ws.ConnectAsync(new Uri(url), ct);

        using var handshake = new NoiseXxHandshake(initiator: true);

        // Msg 1: protobuf field 1 = 32 random bytes
        byte[] msg1Payload;
        using (var pms = new MemoryStream())
        {
            HatchProto.WriteBytesField(pms, 1, RandomNumberGenerator.GetBytes(32));
            msg1Payload = pms.ToArray();
        }
        byte[] msg1 = handshake.WriteMessage1(msg1Payload);
        await SendRawBinaryAsync(msg1, ct);

        // Msg 2
        byte[] msg2 = await ReceiveRawBinaryAsync(ct);
        byte[] serverPayload = handshake.ReadMessage2(msg2);
        if (serverPayload.Length > 0)
        {
            var fields = HatchProto.DecodeFields(serverPayload);
            ulong rvState = HatchProto.FirstVarint(fields, 2);
            byte[] nonce = HatchProto.FirstBytes(fields, 3);
            if ((rvState == 1 || rvState == 2) && nonce.Length == 32)
            {
                throw new InvalidOperationException(
                    "Confidential VM owner-RV challenge encountered; recovery credentials required.");
            }
        }

        // Msg 3
        byte[] msg3 = handshake.WriteMessage3(ReadOnlySpan<byte>.Empty);
        await SendRawBinaryAsync(msg3, ct);

        var (sendCipher, recvCipher) = handshake.Split();
        _transport = new NoiseTransport(sendCipher, recvCipher);
        _recvLoop = Task.Run(() => ReceiveLoopAsync(_cts.Token));
    }

    /// <summary>Request bodies above this size are streamed as BodyChunk frames instead of inline.</summary>
    public const int InlineBodyLimitBytes = 256 * 1024;

    /// <summary>Data per streamed BodyChunk, so each frame fits in one 48 KB Noise chunk.</summary>
    public const int StreamedBodyChunkBytes = 32 * 1024;

    public const long DefaultMaxResponseBytes = 16L * 1024 * 1024;
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(45);

    public Task<HatchRpcResult> RequestJsonAsync(
        string method,
        string path,
        object? body = null,
        HatchServiceType service = HatchServiceType.Daemon,
        CancellationToken ct = default)
    {
        byte[]? bodyBytes = body is null ? null : JsonSerializer.SerializeToUtf8Bytes(body);
        return RequestAsync(method, path, bodyBytes, body is null ? null : "application/json", service, ct: ct);
    }

    /// <summary>
    /// Sends one HTTP-over-Noise request and buffers the complete response. Bodies larger than
    /// <see cref="InlineBodyLimitBytes"/> are streamed as BodyChunk frames. The call fails when
    /// no frame arrives for <paramref name="idleTimeout"/> or the response grows past
    /// <paramref name="maxResponseBytes"/>; an unfinished stream is reset on the gateway.
    /// </summary>
    public async Task<HatchRpcResult> RequestAsync(
        string method,
        string path,
        byte[]? body = null,
        string? contentType = null,
        HatchServiceType service = HatchServiceType.Daemon,
        TimeSpan? idleTimeout = null,
        long maxResponseBytes = DefaultMaxResponseBytes,
        CancellationToken ct = default)
    {
        EnsureConnected();
        byte[] bodyBytes = body ?? Array.Empty<byte>();
        bool streamBody = bodyBytes.Length > InlineBodyLimitBytes;
        var head = new HatchApplicationRequest(
            method,
            path,
            BuildRequestHeaders(contentType),
            streamBody ? Array.Empty<byte>() : bodyBytes,
            EndBody: !streamBody);

        var pending = new PendingStream($"{method} {path}", maxResponseBytes, idleTimeout ?? DefaultIdleTimeout);
        long streamId = 0;
        bool bodyFullySent = !streamBody;
        bool completed = false;
        try
        {
            await SendFramesAsync(t =>
            {
                // Register before the bytes leave so a fast response is never dropped.
                streamId = t.AllocateStreamId();
                _pending[streamId] = pending;
                return t.EncryptHttpRequest(service, streamId, head);
            }, ct);
            pending.Touch();

            for (int offset = 0; streamBody && offset < bodyBytes.Length; offset += StreamedBodyChunkBytes)
            {
                if (pending.Tcs.Task.IsCompleted) break; // gateway answered or failed early
                int start = offset;
                int len = Math.Min(StreamedBodyChunkBytes, bodyBytes.Length - offset);
                bool last = start + len >= bodyBytes.Length;
                await SendFramesAsync(t => t.EncryptBodyChunk(service, streamId, bodyBytes.AsSpan(start, len), last), ct);
                pending.Touch();
                bodyFullySent = last;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
            using var reg = linked.Token.Register(() => pending.Tcs.TrySetCanceled(linked.Token));
            var result = await pending.Tcs.Task;
            completed = true;
            return result;
        }
        finally
        {
            if (streamId != 0)
            {
                _pending.TryRemove(streamId, out _);
                if (!completed || !bodyFullySent)
                {
                    _ = TrySendResetAsync(service, streamId, completed ? "request body abandoned" : "client cancelled");
                }
            }
            pending.Dispose();
        }
    }

    private void EnsureConnected()
    {
        if (_transport is null || _ws.State != WebSocketState.Open)
        {
            throw new InvalidOperationException("HatchGatewayClient is not connected.");
        }
    }

    private static List<HatchHeader> BuildRequestHeaders(string? contentType)
    {
        var headers = new List<HatchHeader>
        {
            new("x-app-id", "endo-macos"),
            new("x-request-id", Guid.NewGuid().ToString()),
            new("accept-language", "en-US"),
        };
        if (!string.IsNullOrEmpty(contentType))
        {
            headers.Add(new HatchHeader("content-type", contentType));
        }
        return headers;
    }

    /// <summary>
    /// Encrypts and sends under one lock: AES-GCM nonces are a counter, so packets must reach the
    /// wire in exactly the order they were sealed, even when several commands reply at once.
    /// </summary>
    private async Task SendFramesAsync(Func<NoiseTransport, List<byte[]>> encrypt, CancellationToken ct)
    {
        var transport = _transport ?? throw new InvalidOperationException("HatchGatewayClient is not connected.");
        await _sendLock.WaitAsync(ct);
        try
        {
            foreach (var pkt in encrypt(transport))
            {
                // Only disposal aborts a send: cancelling mid-message would tear down the shared socket.
                await SendRawBinaryAsync(pkt, _cts.Token);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task TrySendResetAsync(HatchServiceType service, long streamId, string reason)
    {
        try
        {
            if (!IsConnected) return;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await SendFramesAsync(t => t.EncryptReset(service, streamId, reason), cts.Token);
        }
        catch { }
    }

    public Task<HatchRpcResult> ListNodesAsync(CancellationToken ct = default) =>
        RequestJsonAsync("POST", "/api/nodes/list", new { }, HatchServiceType.Daemon, ct);

    public Task<HatchRpcResult> ListSessionsAsync(CancellationToken ct = default) =>
        RequestJsonAsync("GET", "/api/session/list", null, HatchServiceType.Daemon, ct);

    public Task<HatchRpcResult> RegisterNodeAsync(
        string nodeId,
        string displayName,
        string platform,
        object commandsV2,
        CancellationToken ct = default) =>
        RequestJsonAsync("POST", "/api/nodes/register", new
        {
            node_id = nodeId,
            display_name = displayName,
            platform,
            commands_v2 = commandsV2,
        }, HatchServiceType.Daemon, ct);

    public Task<HatchRpcResult> SendHeartbeatAsync(string nodeId, CancellationToken ct = default) =>
        RequestJsonAsync("POST", "/api/nodes/heartbeat", new { node_id = nodeId }, HatchServiceType.Daemon, ct);

    public Task<HatchRpcResult> SyncNodesAsync(string nodeId, CancellationToken ct = default) =>
        RequestJsonAsync("POST", "/nodes/sync", new { node_id = nodeId }, HatchServiceType.Daemon, ct);

    public Task<HatchRpcResult> SendNodeInvokeAckAsync(string nodeId, string invokeId, CancellationToken ct = default) =>
        RequestJsonAsync("POST", "/nodes/invoke-ack", new { node_id = nodeId, invoke_id = invokeId }, HatchServiceType.Daemon, ct);

    public Task<HatchRpcResult> SendNodeInvokeResultAsync(
        string nodeId,
        string invokeId,
        bool ok,
        object? payload,
        string? errorCode = null,
        string? errorMessage = null,
        CancellationToken ct = default)
    {
        object body = ok
            ? new
            {
                node_id = nodeId,
                invoke_id = invokeId,
                ok = true,
                payload_json = payload is string s ? s : JsonSerializer.Serialize(payload ?? new { }),
            }
            : new
            {
                node_id = nodeId,
                invoke_id = invokeId,
                ok = false,
                error = new { code = errorCode ?? "execution_failed", message = errorMessage ?? "Command failed" },
            };
        return RequestJsonAsync("POST", "/nodes/invoke-result", body, HatchServiceType.Daemon, ct);
    }

    public Task<HatchRpcResult> RegisterClientCapabilitiesAsync(
        string clientId,
        string displayName,
        object deviceCommands,
        string? linkedNodeId = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["client_id"] = clientId,
            ["platform"] = "windows",
            ["display_name"] = displayName,
            ["version"] = "3.0.0",
            ["capabilities"] = new
            {
                data_sources = new { },
                device_commands = deviceCommands,
                hatch_app_commands = new { },
                rendering = new { },
            },
        };
        if (!string.IsNullOrEmpty(linkedNodeId))
        {
            payload["linked_nodes"] = new[] { new { node_id = linkedNodeId } };
        }
        return RequestJsonAsync("POST", "/client/register-capabilities", payload, HatchServiceType.Daemon, ct);
    }

    public Task<HatchRpcResult> SendClientInvokeResultAsync(
        string invokeId,
        bool ok,
        object? payload,
        string? errorCode = null,
        string? errorMessage = null,
        CancellationToken ct = default)
    {
        object body = ok
            ? new
            {
                invoke_id = invokeId,
                ok = true,
                payload_json = payload is string s ? s : JsonSerializer.Serialize(payload ?? new { }),
            }
            : new
            {
                invoke_id = invokeId,
                ok = false,
                error = new { code = errorCode ?? "unavailable", message = errorMessage ?? "Command failed" },
            };
        return RequestJsonAsync("POST", "/client/invoke-result", body, HatchServiceType.Daemon, ct);
    }

    /// <param name="onClosed">
    /// Called once with a reason when the stream ends, is reset by the gateway, or the connection drops.
    /// </param>
    public async Task<long> StartSubscriptionAsync(
        string method,
        string path,
        object? body,
        Action<string> onEventLine,
        HatchServiceType service = HatchServiceType.Daemon,
        CancellationToken ct = default,
        Action<string>? onClosed = null)
    {
        EnsureConnected();
        byte[] bodyBytes = body is null ? Array.Empty<byte>() : JsonSerializer.SerializeToUtf8Bytes(body);
        var req = new HatchApplicationRequest(
            method,
            path,
            BuildRequestHeaders(body is null ? null : "application/json"),
            bodyBytes,
            EndBody: true);

        long streamId = 0;
        await SendFramesAsync(t =>
        {
            streamId = t.AllocateStreamId();
            _subscriptions[streamId] = new SubscriptionStream(onEventLine, onClosed);
            return t.EncryptHttpRequest(service, streamId, req);
        }, ct);
        return streamId;
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        string reason = "receive loop ended";
        try
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                byte[] pkt = await ReceiveRawBinaryAsync(ct);
                if (pkt.Length == 0) continue;

                var decoded = _transport?.DecryptIncomingPacket(pkt, isServerEnvelope: true);
                if (decoded is null) continue;

                if (_pending.TryGetValue(decoded.StreamId, out var stream))
                {
                    stream.Touch();
                    if (decoded.Reset is not null)
                    {
                        stream.Tcs.TrySetException(new IOException(
                            $"Gateway stream reset ({decoded.Reset.Code}): {decoded.Reset.Reason}"));
                        continue;
                    }
                    if (decoded.Response is not null)
                    {
                        stream.Status = decoded.Response.Status;
                        stream.Headers = decoded.Response.Headers;
                        if (!stream.TryAppend(decoded.Response.Body)) continue;
                        if (decoded.Response.EndBody) stream.Complete();
                    }
                    if (decoded.BodyChunk is not null)
                    {
                        if (!stream.TryAppend(decoded.BodyChunk.Data)) continue;
                        if (decoded.BodyChunk.EndBody) stream.Complete();
                    }
                }
                else if (_subscriptions.TryGetValue(decoded.StreamId, out var sub))
                {
                    if (decoded.Reset is not null)
                    {
                        _subscriptions.TryRemove(decoded.StreamId, out _);
                        sub.Close($"reset by gateway ({decoded.Reset.Code}): {decoded.Reset.Reason}");
                        continue;
                    }
                    if (decoded.Response is not null)
                    {
                        sub.Status = decoded.Response.Status;
                    }
                    if (decoded.Response?.Body.Length > 0)
                    {
                        sub.FeedBytes(decoded.Response.Body);
                    }
                    if (decoded.BodyChunk?.Data.Length > 0)
                    {
                        sub.FeedBytes(decoded.BodyChunk.Data);
                    }
                    if (decoded.Response?.EndBody == true || decoded.BodyChunk?.EndBody == true)
                    {
                        sub.Flush();
                        _subscriptions.TryRemove(decoded.StreamId, out _);
                        sub.Close(sub.Status is 0 or (>= 200 and < 300)
                            ? "stream ended by gateway"
                            : $"stream ended by gateway (HTTP {sub.Status})");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            reason = ex.Message;
        }

        // Every way out of the loop means the connection is unusable: fail waiters and close streams.
        var lost = new IOException("Gateway connection lost: " + reason);
        foreach (var kv in _pending)
        {
            kv.Value.Tcs.TrySetException(lost);
        }
        foreach (var kv in _subscriptions)
        {
            kv.Value.Close("connection lost: " + reason);
        }
        _subscriptions.Clear();
        OnDisconnected?.Invoke(reason);
    }

    private async Task SendRawBinaryAsync(byte[] data, CancellationToken ct)
    {
        await _ws.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Binary, endOfMessage: true, ct);
    }

    private async Task<byte[]> ReceiveRawBinaryAsync(CancellationToken ct)
    {
        byte[] buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var res = await _ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
            if (res.MessageType == WebSocketMessageType.Close)
            {
                throw new WebSocketException("WebSocket closed by gateway.");
            }
            if (res.Count > 0)
            {
                ms.Write(buf, 0, res.Count);
            }
            if (res.EndOfMessage)
            {
                return ms.ToArray();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            if (_ws.State == WebSocketState.Open)
            {
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
            }
        }
        catch { }
        if (_recvLoop is not null)
        {
            try { await _recvLoop; } catch { }
        }
        _transport?.Dispose();
        _ws.Dispose();
        _cts.Dispose();
        _sendLock.Dispose();
    }

    private sealed class PendingStream : IDisposable
    {
        private readonly string _label;
        private readonly long _maxBytes;
        private readonly TimeSpan _idleTimeout;
        private readonly CancellationTokenSource _idleCts = new();
        private readonly CancellationTokenRegistration _idleReg;
        private readonly MemoryStream _buffer = new();

        public PendingStream(string label, long maxBytes, TimeSpan idleTimeout)
        {
            _label = label;
            _maxBytes = maxBytes;
            _idleTimeout = idleTimeout;
            _idleReg = _idleCts.Token.Register(() => Tcs.TrySetException(new TimeoutException(
                $"Gateway request {_label} received no data for {_idleTimeout.TotalSeconds:0}s.")));
        }

        public int Status { get; set; }
        public IReadOnlyList<HatchHeader> Headers { get; set; } = Array.Empty<HatchHeader>();
        public TaskCompletionSource<HatchRpcResult> Tcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Restarts the idle timer; called for every frame sent or received on the stream.</summary>
        public void Touch()
        {
            try { _idleCts.CancelAfter(_idleTimeout); }
            catch (ObjectDisposedException) { }
        }

        /// <summary>Buffers response bytes; fails the request instead once the size limit is passed.</summary>
        public bool TryAppend(byte[] data)
        {
            if (data.Length == 0) return true;
            if (_buffer.Length + data.Length > _maxBytes)
            {
                Tcs.TrySetException(new HatchResponseTooLargeException(_label, _maxBytes));
                return false;
            }
            _buffer.Write(data, 0, data.Length);
            return true;
        }

        public void Complete() => Tcs.TrySetResult(new HatchRpcResult(Status, Headers, _buffer.ToArray()));

        public void Dispose()
        {
            // The buffer is left to the GC: the receive loop may still hold this stream for one frame.
            _idleReg.Dispose();
            _idleCts.Dispose();
        }
    }

    internal sealed class SubscriptionStream
    {
        private readonly Action<string> _onLine;
        private readonly Action<string>? _onClosed;
        private readonly StringBuilder _sb = new();
        private int _closed;

        public SubscriptionStream(Action<string> onLine, Action<string>? onClosed = null)
        {
            _onLine = onLine;
            _onClosed = onClosed;
        }

        public int Status { get; set; }

        /// <summary>Reports the end of the stream once, however many paths observe it.</summary>
        public void Close(string reason)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            try { _onClosed?.Invoke(reason); } catch { }
        }

        public void FeedBytes(ReadOnlySpan<byte> bytes)
        {
            _sb.Append(Encoding.UTF8.GetString(bytes));
            DrainCompleteLines();
        }

        public void Flush()
        {
            DrainCompleteLines();
            string rem = _sb.ToString().Trim();
            _sb.Clear();
            if (!string.IsNullOrEmpty(rem))
            {
                EmitCleanLine(rem);
            }
        }

        private void DrainCompleteLines()
        {
            while (true)
            {
                string current = _sb.ToString();
                int idx = current.IndexOf('\n');
                if (idx < 0) break;
                string line = current[..idx].Trim();
                _sb.Remove(0, idx + 1);
                if (!string.IsNullOrEmpty(line))
                {
                    EmitCleanLine(line);
                }
            }
        }

        private void EmitCleanLine(string line)
        {
            if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                line = line[5..].Trim();
            }
            if (!string.IsNullOrEmpty(line) && line != "[DONE]")
            {
                _onLine(line);
            }
        }
    }
}
