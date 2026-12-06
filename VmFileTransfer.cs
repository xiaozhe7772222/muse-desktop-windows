using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MuseDesktop;

/// <summary>
/// Sends one request to the connected Muse VM over the Noise gateway (daemon service).
/// <see cref="WindowsNodeHost"/> binds it to <see cref="HatchGatewayClient.RequestAsync"/>;
/// the self-test binds an in-memory fake VM.
/// </summary>
public delegate Task<HatchRpcResult> VmRequestSender(
    string method,
    string path,
    byte[]? body,
    string? contentType,
    long maxResponseBytes,
    TimeSpan idleTimeout,
    CancellationToken ct);

/// <summary>A commands_v2 failure that carries a stable error code for invoke-result.</summary>
public sealed class NodeCommandException : Exception
{
    public string Code { get; }

    public NodeCommandException(string code, string message) : base(message)
    {
        Code = code;
    }
}

/// <summary>
/// Byte-for-byte file transfer between this PC and the connected Muse VM, matching the Mac
/// Muse 15.0 commands:
/// <list type="bullet">
/// <item><c>files.upload</c>: local file → <c>POST /fs/upload</c> (multipart field <c>file</c>) → <c>uploaded_path</c>.</item>
/// <item><c>files.write</c> with <c>vm_path</c>: <c>POST /fs/stat</c>, then <c>GET /fs/raw/{path}</c> → local file.</item>
/// </list>
/// Each transfer is capped at 50 MB.
/// </summary>
public static class VmFileTransfer
{
    public const long MaxTransferBytes = 50L * 1024 * 1024;
    public const string UploadRoute = "/fs/upload";
    public const string StatRoute = "/fs/stat";
    public const string RawRoutePrefix = "/fs/raw/";

    private const long SmallResponseBytes = 256 * 1024;
    private static readonly TimeSpan TransferIdleTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StatIdleTimeout = TimeSpan.FromSeconds(15);

    private const string VmPathRule =
        "vm_path must name one file relative to the VM home, e.g. workspace/out/party.gif, with no .. segments, " +
        "control characters or absolute path. Move a file from outside the VM home (e.g. /tmp) into it first.";

    private static readonly string[] PathKeys = { "uploaded_path", "path", "relative_path", "rel_path", "file_path", "vm_path" };
    private static readonly string[] ContainerKeys = { "file", "upload", "result", "data", "files", "uploads", "paths", "results" };
    private static readonly string[] StatContainerKeys = { "stat", "entry", "data", "result" };

    /// <summary>
    /// Validates a VM path and returns it in canonical form (forward slashes, no "." segments).
    /// A <c>sandbox://</c> prefix, as chat attachments show it, is accepted and dropped.
    /// </summary>
    public static string NormalizeVmPath(string? vmPath)
    {
        if (string.IsNullOrWhiteSpace(vmPath) || vmPath.Any(char.IsControl)) throw InvalidVmPath();

        string p = vmPath.Trim().Replace('\\', '/');
        if (p.StartsWith("sandbox://", StringComparison.OrdinalIgnoreCase)) p = p["sandbox://".Length..];

        bool driveRooted = p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':' && (p.Length == 2 || p[2] == '/');
        if (p.StartsWith('/') || p.StartsWith('~') || driveRooted || p.Contains("://") || p.EndsWith('/'))
        {
            throw InvalidVmPath();
        }

        var segments = p.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(s => s != ".").ToList();
        if (segments.Count == 0 || segments.Contains("..")) throw InvalidVmPath();
        return string.Join('/', segments);
    }

    /// <summary>Builds <c>/fs/raw/{*path}</c> with each segment percent-encoded.</summary>
    public static string BuildRawRoute(string normalizedVmPath) =>
        RawRoutePrefix + string.Join('/', normalizedVmPath.Split('/').Select(Uri.EscapeDataString));

    /// <summary>Builds a one-part multipart/form-data body carrying the file in field <c>file</c>.</summary>
    public static (byte[] Body, string ContentType) BuildMultipartFileBody(string fileName, byte[] content)
    {
        string boundary;
        do
        {
            boundary = "----MuseWindowsUpload" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        }
        while (content.AsSpan().IndexOf(Encoding.ASCII.GetBytes(boundary)) >= 0);

        byte[] head = Encoding.UTF8.GetBytes(
            $"--{boundary}\r\n" +
            $"Content-Disposition: form-data; name=\"file\"; filename=\"{EscapeMultipartFileName(fileName)}\"\r\n" +
            "Content-Type: application/octet-stream\r\n\r\n");
        byte[] tail = Encoding.ASCII.GetBytes($"\r\n--{boundary}--\r\n");

        byte[] body = new byte[head.Length + content.Length + tail.Length];
        head.CopyTo(body, 0);
        content.CopyTo(body, head.Length);
        tail.CopyTo(body, head.Length + content.Length);
        return (body, "multipart/form-data; boundary=" + boundary);
    }

    /// <summary>
    /// Reads the uploaded file's path from a <c>/fs/upload</c> response and returns it relative to
    /// the VM home (<c>uploads/...</c>). Returns null when the response names no path.
    /// </summary>
    public static string? TryParseUploadedPath(byte[] responseBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            string? found = FindPath(doc.RootElement, depth: 0);
            return found is null ? null : ToHomeRelative(found);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>files.upload: copies one regular local file (≤ 50 MB) to the VM.</summary>
    public static async Task<object> UploadLocalFileAsync(VmRequestSender send, string localPath, CancellationToken ct)
    {
        if (Directory.Exists(localPath))
        {
            throw new NodeCommandException("not_regular_file",
                $"{localPath} is a folder. files.upload copies one regular file; archive the folder first.");
        }
        var info = new FileInfo(localPath);
        if (!info.Exists) throw new FileNotFoundException("File not found: " + localPath);
        if (info.Length > MaxTransferBytes)
        {
            throw new NodeCommandException("file_too_large",
                $"{localPath} is {info.Length:N0} bytes; files.upload copies at most 50 MB. Nothing was uploaded.");
        }

        byte[] content = await ReadWholeFileAsync(localPath, ct);
        var (body, contentType) = BuildMultipartFileBody(info.Name, content);
        var resp = await send("POST", UploadRoute, body, contentType, SmallResponseBytes, TransferIdleTimeout, ct);
        if (resp.Status is < 200 or >= 300)
        {
            throw new NodeCommandException("vm_upload_failed",
                $"The VM refused the upload (HTTP {resp.Status}): {Excerpt(resp)}");
        }

        string uploaded = TryParseUploadedPath(resp.Body)
            ?? throw new NodeCommandException("vm_upload_failed",
                "The VM accepted the upload but its response named no path: " + Excerpt(resp));
        return new
        {
            uploaded_path = uploaded,
            local_path = localPath,
            bytes = content.LongLength,
            sha256 = Sha256Hex(content),
        };
    }

    /// <summary>
    /// files.write with vm_path: copies one VM file (≤ 50 MB) byte-for-byte to <paramref name="localPath"/>.
    /// The caller has already validated the local path and checked that its parent folder exists.
    /// </summary>
    public static async Task<object> DownloadToLocalFileAsync(
        VmRequestSender send,
        string vmPath,
        string localPath,
        CancellationToken ct)
    {
        string rel = NormalizeVmPath(vmPath);

        var stat = await TryStatAsync(send, rel, ct);
        if (stat.Exists == false)
        {
            throw new NodeCommandException("vm_path_not_found", $"{rel} does not exist on the VM. Nothing was written.");
        }
        if (stat.IsDirectory == true || stat.IsFile == false)
        {
            throw new NodeCommandException("vm_path_not_file",
                $"{rel} is not a regular file on the VM. vm_path must name one file. Nothing was written.");
        }
        if (stat.Size > MaxTransferBytes)
        {
            throw new NodeCommandException("file_too_large",
                $"{rel} is {stat.Size:N0} bytes on the VM; files.write copies at most 50 MB. Nothing was written.");
        }

        HatchRpcResult raw;
        try
        {
            raw = await send("GET", BuildRawRoute(rel), null, null, MaxTransferBytes, TransferIdleTimeout, ct);
        }
        catch (HatchResponseTooLargeException)
        {
            throw new NodeCommandException("file_too_large",
                $"{rel} is larger than 50 MB, so the copy stopped and nothing was written.");
        }
        if (raw.Status == 404)
        {
            throw new NodeCommandException("vm_path_not_found", $"{rel} does not exist on the VM. Nothing was written.");
        }
        if (raw.Status is < 200 or >= 300)
        {
            throw new NodeCommandException("vm_download_failed",
                $"The VM could not serve {rel} (HTTP {raw.Status}): {Excerpt(raw)}");
        }

        WriteAtomically(localPath, raw.Body);
        return new
        {
            path = localPath,
            vm_path = rel,
            bytes = raw.Body.LongLength,
            sha256 = Sha256Hex(raw.Body),
            written = true,
        };
    }

    internal readonly record struct VmStat(bool? Exists, bool? IsFile, bool? IsDirectory, long? Size);

    /// <summary>Reads the fields this transfer needs from a <c>/fs/stat</c> response; unknown fields stay null.</summary>
    internal static VmStat ParseStat(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var el = doc.RootElement;
            if (el.ValueKind != JsonValueKind.Object) return default;
            foreach (var key in StatContainerKeys)
            {
                if (el.TryGetProperty(key, out var inner) && inner.ValueKind == JsonValueKind.Object)
                {
                    el = inner;
                    break;
                }
            }

            bool? isFile = ReadBool(el, "is_file", "isFile");
            bool? isDir = ReadBool(el, "is_dir", "is_directory", "isDir", "isDirectory");
            string? type = ReadString(el, "type", "kind", "file_type")?.ToLowerInvariant();
            if (type is "file" or "regular" or "regular_file")
            {
                isFile ??= true;
                isDir ??= false;
            }
            else if (type is "dir" or "directory" or "folder")
            {
                isDir ??= true;
                isFile ??= false;
            }
            else if (type is "socket" or "fifo" or "device" or "other")
            {
                isFile ??= false;
            }
            return new VmStat(ReadBool(el, "exists"), isFile, isDir, ReadLong(el, "size", "size_bytes", "bytes", "length"));
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static async Task<VmStat> TryStatAsync(VmRequestSender send, string rel, CancellationToken ct)
    {
        try
        {
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(new { path = rel });
            var resp = await send("POST", StatRoute, body, "application/json", SmallResponseBytes, StatIdleTimeout, ct);
            // A non-2xx stat proves nothing on its own; the raw GET below decides.
            return resp.Status is >= 200 and < 300 ? ParseStat(resp.Body) : default;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return default; // stat is advisory; the raw GET still enforces existence and the size limit
        }
    }

    private static async Task<byte[]> ReadWholeFileAsync(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = await fs.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + n > MaxTransferBytes)
            {
                throw new NodeCommandException("file_too_large",
                    $"{path} grew past 50 MB while it was being read. Nothing was uploaded.");
            }
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    // A sibling temp file plus rename means a failed copy never leaves a truncated target behind.
    private static void WriteAtomically(string path, byte[] data)
    {
        string dir = Path.GetDirectoryName(path) ?? throw new DirectoryNotFoundException("No parent folder: " + path);
        string tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.muse-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private static string? FindPath(JsonElement el, int depth)
    {
        if (depth > 3) return null;
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                string? s = el.GetString();
                return string.IsNullOrWhiteSpace(s) ? null : s;
            case JsonValueKind.Array:
                foreach (var item in el.EnumerateArray())
                {
                    string? inArray = FindPath(item, depth + 1);
                    if (inArray is not null) return inArray;
                }
                return null;
            case JsonValueKind.Object:
                foreach (var key in PathKeys)
                {
                    if (el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(v.GetString()))
                    {
                        return v.GetString();
                    }
                }
                foreach (var key in ContainerKeys)
                {
                    if (el.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        string? nested = FindPath(v, depth + 1);
                        if (nested is not null) return nested;
                    }
                }
                return null;
            default:
                return null;
        }
    }

    // The VM reports uploads relative to its home (uploads/...); an absolute home path is cut back to that form.
    private static string ToHomeRelative(string path)
    {
        string p = path.Trim();
        if (p.StartsWith("sandbox://", StringComparison.OrdinalIgnoreCase)) return p["sandbox://".Length..];
        if (p.StartsWith('/'))
        {
            int idx = p.IndexOf("/uploads/", StringComparison.Ordinal);
            if (idx >= 0) return p[(idx + 1)..];
        }
        return p;
    }

    // Browsers percent-escape these characters inside a quoted multipart filename.
    private static string EscapeMultipartFileName(string fileName) =>
        fileName.Replace("\"", "%22").Replace("\r", "%0D").Replace("\n", "%0A");

    private static bool? ReadBool(JsonElement el, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (!el.TryGetProperty(k, out var v)) continue;
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
        }
        return null;
    }

    private static string? ReadString(JsonElement el, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (el.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString();
        }
        return null;
    }

    private static long? ReadLong(JsonElement el, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (el.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n)) return n;
        }
        return null;
    }

    private static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static string Excerpt(HatchRpcResult r)
    {
        if (r.Body.Length == 0) return "(empty body)";
        return Encoding.UTF8.GetString(r.Body, 0, Math.Min(r.Body.Length, 300)).ReplaceLineEndings(" ").Trim();
    }

    private static NodeCommandException InvalidVmPath() => new("invalid_vm_path", VmPathRule);
}
