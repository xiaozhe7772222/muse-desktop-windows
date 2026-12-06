using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MuseDesktop;

/// <summary>
/// system.serve: a read-only HTTP preview of one folder at <c>http://127.0.0.1:&lt;port&gt;/</c>.
/// GET/HEAD only; paths cannot leave the folder or pass through links; dot-files are never served;
/// the Host header must name the loopback address (blocks DNS-rebinding pages); no CORS headers.
/// </summary>
public sealed class LocalPreviewServer : IDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;

    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8", [".htm"] = "text/html; charset=utf-8",
        [".css"] = "text/css; charset=utf-8", [".js"] = "text/javascript; charset=utf-8",
        [".mjs"] = "text/javascript; charset=utf-8", [".json"] = "application/json; charset=utf-8",
        [".map"] = "application/json; charset=utf-8", [".txt"] = "text/plain; charset=utf-8",
        [".md"] = "text/markdown; charset=utf-8", [".csv"] = "text/csv; charset=utf-8",
        [".xml"] = "application/xml", [".svg"] = "image/svg+xml", [".png"] = "image/png",
        [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp",
        [".ico"] = "image/x-icon", [".pdf"] = "application/pdf", [".wasm"] = "application/wasm",
        [".mp4"] = "video/mp4", [".webm"] = "video/webm", [".mp3"] = "audio/mpeg", [".wav"] = "audio/wav",
        [".woff"] = "font/woff", [".woff2"] = "font/woff2", [".ttf"] = "font/ttf",
    };

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private int _requests;

    public string Id { get; }
    public string Root { get; }

    /// <summary>File to open first, relative to <see cref="Root"/> (set when a single file was served).</summary>
    public string? EntryPath { get; }

    public int Port { get; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;
    public int RequestCount => Volatile.Read(ref _requests);
    public string Url => $"http://127.0.0.1:{Port}/";
    public string OpenUrl => EntryPath is null ? Url : Url + EscapePath(EntryPath);

    public LocalPreviewServer(string id, string root, string? entryPath, int port)
    {
        Id = id;
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        EntryPath = entryPath;
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    public static string EscapePath(string relative) =>
        string.Join('/', relative.Replace('\\', '/').Split('/').Select(Uri.EscapeDataString));

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch
            {
                break;
            }
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var stream = client.GetStream();
                string? head = await ReadHeadAsync(stream, timeout.Token);
                if (head is null) return;
                Interlocked.Increment(ref _requests);

                string[] lines = head.Split("\r\n");
                string[] requestLine = lines[0].Split(' ');
                if (requestLine.Length != 3)
                {
                    await WriteTextAsync(stream, 400, "Bad Request", "Malformed request line.", false, timeout.Token);
                    return;
                }
                string method = requestLine[0];
                bool headOnly = method == "HEAD";
                if (method is not ("GET" or "HEAD"))
                {
                    await WriteTextAsync(stream, 405, "Method Not Allowed", "Only GET and HEAD are served.", false, timeout.Token);
                    return;
                }

                string? host = lines.Skip(1)
                    .Where(l => l.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))
                    .Select(l => l[5..].Trim())
                    .FirstOrDefault();
                if (!IsLoopbackHost(host))
                {
                    await WriteTextAsync(stream, 403, "Forbidden", "This preview only answers http://127.0.0.1 or http://localhost.", headOnly, timeout.Token);
                    return;
                }

                string target = requestLine[1].Split('?', '#')[0];
                string relative;
                try
                {
                    relative = Uri.UnescapeDataString(target).TrimStart('/');
                }
                catch (UriFormatException)
                {
                    await WriteTextAsync(stream, 400, "Bad Request", "Malformed path.", headOnly, timeout.Token);
                    return;
                }

                var (status, fullPath) = Resolve(relative);
                if (status != 200)
                {
                    await WriteTextAsync(stream, status, status == 404 ? "Not Found" : "Forbidden",
                        status == 404 ? "Not found." : "Not served.", headOnly, timeout.Token);
                    return;
                }

                if (Directory.Exists(fullPath))
                {
                    string index = Path.Combine(fullPath!, "index.html");
                    if (File.Exists(index) && !IsLinked(index))
                    {
                        await WriteFileAsync(stream, index, headOnly, timeout.Token);
                    }
                    else
                    {
                        await WriteListingAsync(stream, fullPath!, relative, headOnly, timeout.Token);
                    }
                    return;
                }
                await WriteFileAsync(stream, fullPath!, headOnly, timeout.Token);
            }
            catch
            {
                // A broken or slow client only loses its own connection.
            }
        }
    }

    private bool IsLoopbackHost(string? host) =>
        host is not null &&
        (host.Equals($"127.0.0.1:{Port}", StringComparison.OrdinalIgnoreCase) ||
         host.Equals($"localhost:{Port}", StringComparison.OrdinalIgnoreCase) ||
         host.Equals($"[::1]:{Port}", StringComparison.OrdinalIgnoreCase));

    /// <summary>Maps a URL path to a file or folder inside <see cref="Root"/>; 403/404 otherwise.</summary>
    internal (int Status, string? FullPath) Resolve(string relative)
    {
        if (relative.Contains(':') || relative.Contains('\0')) return (403, null);
        var segments = relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == ".." || s.StartsWith('.'))) return (404, null);

        string full = Path.GetFullPath(Path.Combine(new[] { Root }.Concat(segments).ToArray()));
        bool inside = full.Equals(Root, StringComparison.OrdinalIgnoreCase) ||
                      full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (!inside) return (403, null);
        if (!File.Exists(full) && !Directory.Exists(full)) return (404, null);
        if (IsLinked(full)) return (403, null);
        return (200, full);
    }

    // Refuses symlinks / junctions anywhere between the root and the target, so a link cannot reach outside.
    private bool IsLinked(string full)
    {
        string current = full;
        while (current.Length > Root.Length)
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
            }
            catch
            {
                return true;
            }
            current = Path.GetDirectoryName(current) ?? Root;
        }
        return false;
    }

    private static async Task<string?> ReadHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxHeaderBytes];
        int used = 0;
        while (used < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(used), ct);
            if (n == 0) return null;
            used += n;
            int end = buffer.AsSpan(0, used).IndexOf("\r\n\r\n"u8);
            if (end >= 0) return Encoding.ASCII.GetString(buffer, 0, end);
        }
        return null;
    }

    private static async Task WriteFileAsync(NetworkStream stream, string path, bool headOnly, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
        string type = ContentTypes.TryGetValue(Path.GetExtension(path), out var t) ? t : "application/octet-stream";
        await WriteHeadAsync(stream, 200, "OK", type, file.Length, ct);
        if (!headOnly) await file.CopyToAsync(stream, ct);
    }

    private static async Task WriteListingAsync(NetworkStream stream, string folder, string relative, bool headOnly, CancellationToken ct)
    {
        string prefix = relative.Length == 0 ? "/" : "/" + EscapePath(relative.TrimEnd('/')) + "/";
        var html = new StringBuilder()
            .Append("<!doctype html><meta charset=\"utf-8\"><title>")
            .Append(WebUtility.HtmlEncode("/" + relative))
            .Append("</title><body style=\"font-family:Segoe UI,sans-serif\"><h3>")
            .Append(WebUtility.HtmlEncode("/" + relative))
            .Append("</h3><ul>");
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos()
                     .Where(e => !e.Name.StartsWith('.') && (e.Attributes & FileAttributes.ReparsePoint) == 0)
                     .OrderBy(e => e is FileInfo)
                     .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                     .Take(2000))
        {
            string name = entry.Name + (entry is DirectoryInfo ? "/" : "");
            html.Append("<li><a href=\"").Append(prefix).Append(Uri.EscapeDataString(entry.Name))
                .Append(entry is DirectoryInfo ? "/" : "").Append("\">")
                .Append(WebUtility.HtmlEncode(name)).Append("</a></li>");
        }
        html.Append("</ul></body>");
        byte[] body = Encoding.UTF8.GetBytes(html.ToString());
        await WriteHeadAsync(stream, 200, "OK", "text/html; charset=utf-8", body.Length, ct);
        if (!headOnly) await stream.WriteAsync(body, ct);
    }

    private static async Task WriteTextAsync(NetworkStream stream, int status, string reason, string text, bool headOnly, CancellationToken ct)
    {
        byte[] body = Encoding.UTF8.GetBytes(text);
        await WriteHeadAsync(stream, status, reason, "text/plain; charset=utf-8", body.Length, ct);
        if (!headOnly) await stream.WriteAsync(body, ct);
    }

    private static Task WriteHeadAsync(NetworkStream stream, int status, string reason, string contentType, long length, CancellationToken ct)
    {
        string head =
            $"HTTP/1.1 {status} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            "Connection: close\r\n\r\n";
        return stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).AsTask();
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
    }
}

/// <summary>The preview servers started through system.serve, at most <see cref="MaxServers"/> at a time.</summary>
public sealed class LocalPreviewServers
{
    public const int MaxServers = 5;
    private readonly List<LocalPreviewServer> _servers = new();
    private readonly object _lock = new();

    /// <summary>Starts a server for <paramref name="root"/>, or returns the one already serving it.</summary>
    public LocalPreviewServer Start(string root, string? entryPath, int port)
    {
        lock (_lock)
        {
            string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var existing = _servers.FirstOrDefault(s =>
                s.Root.Equals(normalized, StringComparison.OrdinalIgnoreCase) && s.EntryPath == entryPath &&
                (port == 0 || s.Port == port));
            if (existing is not null) return existing;

            if (_servers.Count >= MaxServers)
            {
                throw new NodeCommandException("too_many_servers",
                    $"{MaxServers} preview servers are already running; stop one with system.serve_stop first.");
            }
            string id = "serve-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
            LocalPreviewServer server;
            try
            {
                server = new LocalPreviewServer(id, normalized, entryPath, port);
            }
            catch (SocketException ex)
            {
                throw new NodeCommandException("port_unavailable", $"Port {port} cannot be used on 127.0.0.1: {ex.Message}");
            }
            _servers.Add(server);
            return server;
        }
    }

    public LocalPreviewServer? Find(string? id)
    {
        lock (_lock)
        {
            return string.IsNullOrEmpty(id)
                ? _servers.LastOrDefault()
                : _servers.FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        }
    }

    public IReadOnlyList<LocalPreviewServer> List()
    {
        lock (_lock)
        {
            return _servers.ToArray();
        }
    }

    /// <summary>Stops one server by id, or all of them when <paramref name="id"/> is empty; returns the stopped ids.</summary>
    public IReadOnlyList<string> Stop(string? id)
    {
        lock (_lock)
        {
            var targets = string.IsNullOrEmpty(id)
                ? _servers.ToList()
                : _servers.Where(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var server in targets)
            {
                server.Dispose();
                _servers.Remove(server);
            }
            return targets.Select(s => s.Id).ToArray();
        }
    }

    public void StopAll() => Stop(null);
}
