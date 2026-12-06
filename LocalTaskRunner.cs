using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MuseDesktop;

public sealed record ChatStreamEvent(
    string Kind,
    string EventName,
    string Text,
    bool IsTerminal);

/// <summary>
/// Track 8: parses /chat/stream SSE/NDJSON events and executes local folder-scoped
/// Muse tasks via CLI (`Muse.exe task "..." --dir <folder>`) or the GUI dialog.
/// </summary>
public static class LocalTaskRunner
{
    public static ChatStreamEvent ParseEventLine(string rawLine)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            return new ChatStreamEvent("empty", "", "", false);
        }

        string trimmed = rawLine.Trim();
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ChatStreamEvent("text", "", trimmed, false);
            }

            string eventName =
                GetStr(root, "event") ??
                GetStr(root, "type") ??
                GetStr(root, "kind") ??
                "";

            JsonElement payload = root.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object
                ? p
                : root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object
                    ? d
                    : root;

            if (eventName.StartsWith("delta.text", StringComparison.OrdinalIgnoreCase) ||
                eventName.StartsWith("delta.message", StringComparison.OrdinalIgnoreCase))
            {
                string delta =
                    GetStr(payload, "delta") ??
                    GetStr(payload, "text") ??
                    GetStr(payload, "content") ??
                    "";
                return new ChatStreamEvent("delta", eventName, delta, false);
            }

            if (eventName.StartsWith("delta.tool", StringComparison.OrdinalIgnoreCase))
            {
                string toolName = GetStr(payload, "tool_name") ?? GetStr(payload, "name") ?? GetStr(payload, "command_id") ?? "tool";
                string status = GetStr(payload, "status") ?? "";
                string summary = string.IsNullOrEmpty(status) ? $"[tool] {toolName}" : $"[tool] {toolName}: {status}";
                return new ChatStreamEvent("tool", eventName, summary, false);
            }

            if (eventName.StartsWith("message.", StringComparison.OrdinalIgnoreCase))
            {
                string text =
                    GetStr(payload, "text") ??
                    GetStr(payload, "content") ??
                    "";
                bool done = eventName.Contains("complete", StringComparison.OrdinalIgnoreCase) ||
                            eventName.Contains("done", StringComparison.OrdinalIgnoreCase) ||
                            eventName.Contains("final", StringComparison.OrdinalIgnoreCase);
                return new ChatStreamEvent("message", eventName, text, done);
            }

            if (eventName.Equals("task.status", StringComparison.OrdinalIgnoreCase) ||
                eventName.StartsWith("tasks.", StringComparison.OrdinalIgnoreCase))
            {
                string st = GetStr(payload, "status") ?? GetStr(payload, "state") ?? "";
                bool done = st is "completed" or "succeeded" or "failed" or "cancelled" or "done";
                return new ChatStreamEvent("status", eventName, $"[status] {st}", done);
            }

            if (eventName.Equals("error", StringComparison.OrdinalIgnoreCase) ||
                root.TryGetProperty("error", out _))
            {
                string err = GetStr(payload, "message") ?? GetStr(root, "error") ?? trimmed;
                return new ChatStreamEvent("error", eventName, err, true);
            }

            string fallbackText = GetStr(payload, "text") ?? GetStr(payload, "delta") ?? "";
            if (!string.IsNullOrEmpty(fallbackText))
            {
                return new ChatStreamEvent("text", eventName, fallbackText, false);
            }

            return new ChatStreamEvent("raw", eventName, trimmed, false);
        }
        catch (JsonException)
        {
            return new ChatStreamEvent("text", "", trimmed, false);
        }
    }

    public static async Task<int> RunCliAsync(string[] args)
    {
        string? dir = null;
        var promptParts = new System.Collections.Generic.List<string>();

        for (int i = 1; i < args.Length; i++)
        {
            if ((args[i].Equals("--dir", StringComparison.OrdinalIgnoreCase) ||
                 args[i].Equals("-d", StringComparison.OrdinalIgnoreCase)) &&
                i + 1 < args.Length)
            {
                dir = args[++i];
            }
            else
            {
                promptParts.Add(args[i]);
            }
        }

        string prompt = string.Join(" ", promptParts).Trim();
        if (string.IsNullOrWhiteSpace(prompt))
        {
            Console.Error.WriteLine("Usage: Muse.exe task \"<prompt>\" [--dir <folder>]");
            return 2;
        }

        string dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MuseDesktop");
        var settings = AppSettings.Load(dataDir);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            settings.WorkspaceScopeEnabled = true;
            settings.WorkspaceRootPath = Path.GetFullPath(dir);
        }

        var vault = new SessionTokenVault(dataDir);
        vault.LoadForProfile(settings.ActiveProfile);
        if (!vault.HasAnyCredentials)
        {
            Console.Error.WriteLine("No saved Muse credentials for profile '" + settings.ActiveProfile + "'. Sign in via Muse first.");
            return 1;
        }

        var gate = new PermissionGate();
        await using var node = new WindowsNodeHost(dataDir, settings, gate, null, new WindowsNodeHostOptions
        {
            TokenProvider = () => vault.GetAbraToken(),
            DirectLeaseProvider = () => vault.GetDirectLease(),
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        await node.StartAsync(vault.GetAbraToken(), cts.Token);
        Console.Error.WriteLine($"[Muse] Windows Node {node.NodeId} online (VM: {node.ConnectedVmName}), scope: {(settings.WorkspaceScopeEnabled ? settings.WorkspaceRootPath : "unscoped")}");

        await node.StreamTaskAsync(prompt, null, rawLine =>
        {
            var ev = ParseEventLine(rawLine);
            switch (ev.Kind)
            {
                case "delta":
                    Console.Write(ev.Text);
                    break;
                case "message":
                case "text":
                    if (!string.IsNullOrEmpty(ev.Text)) Console.WriteLine(ev.Text);
                    break;
                case "tool":
                case "status":
                    Console.Error.WriteLine(ev.Text);
                    break;
                case "error":
                    Console.Error.WriteLine("[ERROR] " + ev.Text);
                    break;
            }
        }, cts.Token);

        Console.WriteLine();
        return 0;
    }

    private static string? GetStr(JsonElement el, string prop)
    {
        if (el.ValueKind == JsonValueKind.Object &&
            el.TryGetProperty(prop, out var v) &&
            v.ValueKind == JsonValueKind.String)
        {
            return v.GetString();
        }
        return null;
    }
}
