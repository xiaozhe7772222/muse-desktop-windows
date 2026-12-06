using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace MuseDesktop;

/// <summary>One device command the connected VM asked this PC to run.</summary>
public sealed record NodeAuditEntry(
    DateTimeOffset Time,
    string Channel,
    string InvokeId,
    string CommandId,
    bool Ok,
    string? ErrorCode,
    string? ErrorMessage,
    long DurationMs,
    JsonElement? Params);

/// <summary>
/// Append-only JSONL record of every device command invoked through the Muse VM
/// (<c>%LocalAppData%\MuseDesktop\node-log.jsonl</c>), so the user can see what Muse did on this PC.
/// Text bodies (file content, typed text) are replaced by their length, other strings are shortened,
/// and the file rolls over to <c>node-log.1.jsonl</c> at 5 MB. Logging never throws.
/// </summary>
public sealed class NodeAuditLog
{
    public const string FileName = "node-log.jsonl";
    private const long RollOverBytes = 5L * 1024 * 1024;
    private const int MaxStringChars = 300;
    private const int MaxArrayItems = 20;

    private static readonly HashSet<string> BodyKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "content", "old_text", "new_text", "text", "body", "message",
    };

    // Relaxed escaping keeps the log readable (Chinese text, "<18 chars>") — it is a local file, never HTML.
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _lock = new();

    public NodeAuditLog(string dataDir)
    {
        FilePath = Path.Combine(dataDir, FileName);
    }

    public string FilePath { get; }

    public void Record(NodeAuditEntry entry)
    {
        try
        {
            string line = JsonSerializer.Serialize(entry, JsonOptions);
            lock (_lock)
            {
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > RollOverBytes)
                {
                    File.Move(FilePath, Path.ChangeExtension(FilePath, ".1.jsonl"), overwrite: true);
                }
                File.AppendAllText(FilePath, line + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
        }
        catch
        {
            // The audit log must never break command handling.
        }
    }

    /// <summary>Most recent entries, newest first.</summary>
    public IReadOnlyList<NodeAuditEntry> Recent(int count)
    {
        string[] lines;
        try
        {
            lock (_lock)
            {
                if (!File.Exists(FilePath)) return Array.Empty<NodeAuditEntry>();
                lines = File.ReadAllLines(FilePath);
            }
        }
        catch
        {
            return Array.Empty<NodeAuditEntry>();
        }

        var entries = new List<NodeAuditEntry>(Math.Min(count, lines.Length));
        for (int i = lines.Length - 1; i >= 0 && entries.Count < count; i--)
        {
            try
            {
                var entry = JsonSerializer.Deserialize<NodeAuditEntry>(lines[i], JsonOptions);
                if (entry is not null) entries.Add(entry);
            }
            catch (JsonException)
            {
                // Skip a torn or foreign line.
            }
        }
        return entries;
    }

    /// <summary>
    /// Copies the command parameters for the log: text bodies become "&lt;N chars&gt;", other strings
    /// are cut to 300 characters, arrays to 20 items, nesting to 4 levels.
    /// </summary>
    public static JsonElement? SummarizeParams(string? paramsJson)
    {
        if (string.IsNullOrWhiteSpace(paramsJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(paramsJson);
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                WriteSummary(writer, doc.RootElement, propertyName: null, depth: 0);
            }
            using var summary = JsonDocument.Parse(ms.ToArray());
            return summary.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void WriteSummary(Utf8JsonWriter w, JsonElement el, string? propertyName, int depth)
    {
        if (propertyName is not null && BodyKeys.Contains(propertyName) && el.ValueKind == JsonValueKind.String)
        {
            w.WriteStringValue($"<{el.GetString()!.Length} chars>");
            return;
        }

        switch (el.ValueKind)
        {
            case JsonValueKind.Object when depth < 4:
                w.WriteStartObject();
                foreach (var prop in el.EnumerateObject())
                {
                    w.WritePropertyName(prop.Name);
                    WriteSummary(w, prop.Value, prop.Name, depth + 1);
                }
                w.WriteEndObject();
                break;
            case JsonValueKind.Array when depth < 4:
                w.WriteStartArray();
                int n = 0;
                foreach (var item in el.EnumerateArray())
                {
                    if (n++ == MaxArrayItems)
                    {
                        w.WriteStringValue($"<{el.GetArrayLength() - MaxArrayItems} more>");
                        break;
                    }
                    WriteSummary(w, item, propertyName: null, depth + 1);
                }
                w.WriteEndArray();
                break;
            case JsonValueKind.Object or JsonValueKind.Array:
                w.WriteStringValue("<nested>");
                break;
            case JsonValueKind.String:
                string s = el.GetString()!;
                w.WriteStringValue(s.Length <= MaxStringChars ? s : s[..MaxStringChars] + $"…<{s.Length} chars>");
                break;
            default:
                el.WriteTo(w);
                break;
        }
    }

    /// <summary>One line per entry for the Settings console, e.g. "20:31:05 ✓ files.read 12 ms".</summary>
    public static string Format(NodeAuditEntry e)
    {
        string error = e.ErrorMessage is { Length: > 120 } message ? message[..120] + "…" : e.ErrorMessage ?? "";
        return $"{e.Time.ToLocalTime():HH:mm:ss} {(e.Ok ? "✓" : "✗")} {e.CommandId} {e.DurationMs} ms" +
               (e.Ok ? "" : $" [{e.ErrorCode}] {error}") +
               (e.Channel == "client" ? " (client)" : "");
    }
}
