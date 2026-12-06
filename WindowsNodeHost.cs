using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.VisualBasic.FileIO;

namespace MuseDesktop;

public sealed record PairedNodeInfo(
    string NodeId,
    string DisplayName,
    string Platform,
    string Status,
    bool Online);

/// <summary>Optional hooks for <see cref="WindowsNodeHost"/>: UI callbacks, reconnect pacing, and test seams.</summary>
public sealed class WindowsNodeHostOptions
{
    /// <summary>Returns the freshest ABRA token for reconnects (the WebView2 session keeps refreshing it).</summary>
    public Func<string?>? TokenProvider { get; init; }

    /// <summary>Returns a direct VM lease captured from muse.ai's Noise WebSocket URL when ABRA isn't present.</summary>
    public Func<HatchVmLease?>? DirectLeaseProvider { get; init; }

    /// <summary>Shows a desktop notification for system.notify (title, body).</summary>
    public Action<string, string>? Notify { get; init; }

    /// <summary>Opens a URL for system.serve_open; defaults to the user's default browser.</summary>
    public Action<string>? OpenUrl { get; init; }

    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Waits before each reconnect attempt; the last value repeats.</summary>
    public IReadOnlyList<TimeSpan> ReconnectDelays { get; init; } = new[]
    {
        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60),
    };

    /// <summary>Test seam: replaces the hatch-api.meta.ai VM lease lookup.</summary>
    public Func<string, CancellationToken, Task<List<HatchVmLease>>>? LeaseProvider { get; init; }

    /// <summary>Test seam: builds the gateway client (e.g. pointed at a loopback gateway).</summary>
    public Func<HatchGatewayClient>? GatewayFactory { get; init; }

    /// <summary>Test seam: replaces the live gateway for VM file transfer (files.upload / files.write vm_path).</summary>
    public VmRequestSender? VmRequestSender { get; init; }

    /// <summary>Largest file backed up before it is overwritten (larger ones are recorded as not undoable).</summary>
    public long CheckpointMaxFileBytes { get; init; } = FileCheckpointStore.DefaultMaxFileBytes;
}

/// <summary>
/// Registers this Windows PC as a Device Node on the user's official Muse cloud VM
/// (via HatchGatewayClient) and executes Mac-compatible commands_v2 / device.invoke
/// actions locally under PermissionGate + WorkspaceScope + ApprovalDialog controls.
/// Once online it keeps the node online: lost connections, closed event streams and failed
/// heartbeats trigger reconnects with backoff, using the freshest ABRA token.
/// </summary>
public sealed class WindowsNodeHost : IAsyncDisposable
{
    private readonly string _dataDir;
    private readonly AppSettings _settings;
    private readonly PermissionGate _gate;
    private readonly Func<ApprovalRequest, ApprovalDecision>? _approvalUi;
    private readonly WindowsNodeHostOptions _options;
    private readonly RecentIdSet _recentInvokes = new(512);
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly LocalPreviewServers _previewServers = new();
    private event Action<string>? OnSubscribeRawLine;

    private NodeSession? _session;
    private string? _abraToken;
    private CancellationTokenSource? _runCts;
    private Task? _supervisor;
    private int _commandsHandled;
    private int _reconnects;

    public string NodeId { get; }
    public string DisplayName => $"{Environment.MachineName} (Windows)";
    public string Status { get; private set; } = "Disconnected";
    public string? ConnectedVmName { get; private set; }
    public string? LastError { get; private set; }
    public int CommandsHandledCount => Volatile.Read(ref _commandsHandled);
    public int ReconnectCount => Volatile.Read(ref _reconnects);
    public NodeAuditLog AuditLog { get; }

    /// <summary>Backups and records of the file changes Muse made, for files.history / files.undo and Settings.</summary>
    public FileCheckpointStore Checkpoints { get; }

    /// <summary>HTTP status of the last client.register_capabilities call (-1: failed, 0: not sent).</summary>
    public int CapabilitiesStatus { get; private set; }
    public string CapabilitiesDetail { get; private set; } = "";

    /// <summary>Command ids the gateway listed in rejected_ids at the last capability registration.</summary>
    public IReadOnlyList<string> RejectedCommandIds { get; private set; } = Array.Empty<string>();

    /// <summary>Paired nodes reported by /api/nodes/list (used to detect official Chrome/Edge extension nodes).</summary>
    public IReadOnlyList<PairedNodeInfo> PairedNodes { get; private set; } = Array.Empty<PairedNodeInfo>();

    public event Action? OnStatusChanged;

    public WindowsNodeHost(
        string dataDir,
        AppSettings settings,
        PermissionGate gate,
        Func<ApprovalRequest, ApprovalDecision>? approvalUi = null,
        WindowsNodeHostOptions? options = null)
    {
        _dataDir = dataDir;
        _settings = settings;
        _gate = gate;
        _approvalUi = approvalUi;
        _options = options ?? new WindowsNodeHostOptions();
        NodeId = LoadOrCreateNodeId(dataDir);
        AuditLog = new NodeAuditLog(dataDir);
        Checkpoints = new FileCheckpointStore(Path.Combine(dataDir, "checkpoints"), _options.CheckpointMaxFileBytes);
    }

    internal static bool IsValidNodeId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length < 8 || id.Length > 64) return false;
        foreach (char c in id)
        {
            bool ok = c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_';
            if (!ok) return false;
        }
        return true;
    }

    private static string LoadOrCreateNodeId(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        string path = Path.Combine(dataDir, "node-id.txt");
        try
        {
            if (File.Exists(path))
            {
                string existing = File.ReadAllText(path).Trim();
                if (IsValidNodeId(existing)) return existing;
            }
        }
        catch { }

        string machine = new string(Environment.MachineName
            .Where(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-')
            .ToArray()).ToLowerInvariant();
        if (string.IsNullOrEmpty(machine)) machine = "pc";
        if (machine.Length > 32) machine = machine[..32];
        string suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        string nodeId = $"win-{machine}-{suffix}";
        try { File.WriteAllText(path, nodeId); } catch { }
        return nodeId;
    }

    public static Dictionary<string, object> BuildCommandsCatalog()
    {
        static object Cmd(string description, object? required = null, object? optional = null, int timeoutMs = 30000) => new
        {
            description,
            required = required ?? new { },
            optional = optional ?? new { },
            permissions = Array.Empty<string>(),
            datatype = "json",
            timeout_ms = timeoutMs,
        };

        return new Dictionary<string, object>
        {
            ["ping"] = Cmd("Connection liveness check."),
            ["environment.describe"] = Cmd("Inspect Windows machine specs, drives, monitors, and installed creative tools."),
            ["files.list"] = Cmd("List one Windows folder.", new { path = new { type = "string" } },
                new { limit = new { type = "integer" }, offset = new { type = "integer" } }),
            ["files.search"] = Cmd(
                "Search files and folders under a Windows path by wildcard name pattern and optionally by Muse tag, " +
                "searching subfolders unless recursive=false.",
                new { path = new { type = "string" } },
                new
                {
                    pattern = new { type = "string" },
                    tag = new { type = "string", description = "Exact Muse tag name, case-insensitive." },
                    recursive = new { type = "boolean" },
                    max = new { type = "integer" },
                }),
            ["files.history"] = Cmd(
                "List recent changes Muse made to files on this Windows PC through files.* commands, newest first, " +
                "with ids for files.undo. Side effects of system.run / system.run_shell are not tracked.",
                optional: new { limit = new { type = "integer" } }),
            ["files.undo"] = Cmd(
                "Undo changes Muse made to files on this Windows PC: pass ids from files.history, or last=N for the N most " +
                "recent changes. Overwritten files are restored from their backup, created files are moved aside, moves are " +
                "reversed, and each undo returns a reverse_id that can itself be undone. Reports a result per change.",
                optional: new { ids = new { type = "array" }, last = new { type = "integer" } }),
            ["files.get_tags"] = Cmd(
                "Read the Muse tag names on a Windows file or folder (kept with the item on NTFS). To change them, use files.update_tags.",
                new { path = new { type = "string" } }),
            ["files.update_tags"] = Cmd(
                "Add or remove Muse tags on a Windows file or folder, keeping its other tags. Pass add, remove or both; " +
                "names are case-sensitive and may not appear in both. Returns the tags read back after saving; " +
                "the item's modified time is kept.",
                new { path = new { type = "string" } },
                new { add = new { type = "array" }, remove = new { type = "array" } }),
            ["files.read"] = Cmd("Read a UTF-8 text file (paged) or an image up to 3 MB on Windows. For binaries or larger images use files.upload.",
                new { path = new { type = "string" } },
                new { offset = new { type = "integer" }, limit = new { type = "integer" } }),
            ["files.write"] = Cmd(
                "Create or overwrite a file on this Windows PC. Pass exactly one of content (UTF-8 text) or vm_path " +
                "(a file on the connected VM, copied byte-for-byte up to 50 MB; use it for images, PDFs, archives and " +
                "other binaries made on the VM). The parent folder must exist (files.mkdir). To change part of a text file, use files.edit.",
                new { path = new { type = "string" } },
                new
                {
                    content = new { type = "string" },
                    vm_path = new { type = "string", description = "One file relative to the VM home, e.g. workspace/out/report.pdf" },
                },
                120000),
            ["files.upload"] = Cmd(
                "Copy one complete regular Windows file, up to 50 MB, to the connected VM (not a browser or cloud upload), " +
                "e.g. a binary or text that files.read truncated. The original is unchanged. Returns uploaded_path, " +
                "a unique uploads/ path relative to the VM home that VM file tools accept.",
                new { path = new { type = "string" } },
                timeoutMs: 120000),
            ["files.edit"] = Cmd("Replace one exact verbatim snippet in an existing Windows text file.",
                new { path = new { type = "string" }, old_text = new { type = "string" }, new_text = new { type = "string" } }),
            ["files.mkdir"] = Cmd("Create a directory on Windows.", new { path = new { type = "string" } },
                new { create_intermediates = new { type = "boolean" } }),
            ["files.rename"] = Cmd("Move or rename a Windows file or directory.",
                new { path = new { type = "string" }, destination = new { type = "string" } }),
            ["files.copy"] = Cmd("Copy a Windows file or folder.",
                new { path = new { type = "string" }, destination = new { type = "string" } }),
            ["files.trash"] = Cmd("Move a Windows file or folder to the Recycle Bin.", new { path = new { type = "string" } }),
            ["system.run"] = Cmd("Execute a CLI Windows program and wait for it to finish. For GUI apps or URLs like Edge/Chrome, use apps.launch instead so it returns immediately.", new { program = new { type = "string" } },
                new { args = new { type = "string" }, cwd = new { type = "string" }, timeout_ms = new { type = "integer" } }, 60000),
            ["system.run_shell"] = Cmd("Execute a PowerShell block on Windows.", new { script = new { type = "string" } },
                new { timeout_ms = new { type = "integer" } }, 120000),
            ["screen.snap"] = Cmd("Capture a PNG screenshot of the primary Windows display."),
            ["computer.observe"] = Cmd("Capture primary display screenshot, screen geometry, and numbered UI Automation elements (observation_tree) for WinCUA."),
            ["computer.control"] = Cmd(
                "Control the Windows desktop with normalized 0..1000 coordinates ([x, y] or {x, y}). action is one of: " +
                "left_click (alias click; button=right|middle or click_count=2|3 also work), double_click, triple_click, " +
                "right_click, middle_click, mouse_move (alias move / hover), left_click_drag (start_coordinate → coordinate), " +
                "scroll, key (text like \"ctrl+s\"), type (text), wait (duration seconds), screenshot, or click_element " +
                "(element_number or label from computer.observe). Pass actions=[...] to run several in order.",
                new { action = new { type = "string" } },
                new { coordinate = new { type = "array" }, element_number = new { type = "integer" }, label = new { type = "string" }, text = new { type = "string" }, actions = new { type = "array" } }),
            ["apps.list"] = Cmd("List visible Windows desktop windows and processes."),
            ["apps.launch"] = Cmd("Launch a Windows application or URL.", new { target = new { type = "string" } },
                new { args = new { type = "string" } }),
            ["system.notify"] = Cmd(
                "Show a short desktop notification on this Windows PC (tray balloon), e.g. to tell the user a long task " +
                "finished or needs them. body is required; title defaults to Muse.",
                new { body = new { type = "string" } },
                new { title = new { type = "string" } }),
            ["system.privilege"] = Cmd(
                "Report whether Muse runs elevated on this Windows PC and whether the user can elevate (administrator, UAC). " +
                "Read-only: Muse never elevates commands itself."),
            ["system.serve"] = Cmd(
                "Serve one local folder (or the folder of one file) read-only at http://127.0.0.1:<port>/ to preview a site " +
                "or report built on this PC. Only this PC can reach it. Returns serve_id, url and open_url; serving the same " +
                "folder again returns the running server. Open it with system.serve_open, stop it with system.serve_stop.",
                new { path = new { type = "string" } },
                new { port = new { type = "integer", description = "0 or omitted picks a free port." } }),
            ["system.serve_open"] = Cmd(
                "Open a page served by system.serve in the user's default browser. serve_id defaults to the latest server; " +
                "path is an optional file inside the served folder.",
                optional: new { serve_id = new { type = "string" }, path = new { type = "string" } }),
            ["system.serve_stop"] = Cmd(
                "Stop one preview server by serve_id, or all of them when serve_id is omitted.",
                optional: new { serve_id = new { type = "string" } }),
        };
    }

    /// <summary>
    /// Connects and registers the node, then keeps it online in the background. Throws (status
    /// "Error") when the first connection fails; later drops are retried automatically.
    /// </summary>
    public async Task StartAsync(string? abraToken, CancellationToken ct = default)
    {
        await _lifecycle.WaitAsync(ct);
        try
        {
            await StopCoreAsync();

            var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _runCts = runCts;
            _abraToken = string.IsNullOrWhiteSpace(abraToken) ? null : abraToken;
            var token = runCts.Token;

            SetStatus("Connecting...", null, null);
            NodeSession session;
            try
            {
                session = await ConnectSessionAsync(_abraToken, token);
            }
            catch (Exception ex)
            {
                SetStatus("Error", null, ex.Message);
                throw;
            }

            _session = session;
            SetStatus("Online", session.Lease.VmName, null);
            _supervisor = Task.Run(() => SuperviseAsync(session, token));
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            await StopCoreAsync();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        var runCts = _runCts;
        _runCts = null;
        runCts?.Cancel();

        var supervisor = _supervisor;
        _supervisor = null;
        if (supervisor is not null)
        {
            try { await supervisor; } catch { }
        }

        var session = _session;
        _session = null;
        if (session is not null)
        {
            try { await session.DisposeAsync(); } catch { }
        }
        runCts?.Dispose();
        _previewServers.StopAll();
        SetStatus("Disconnected", null, LastError);
    }

    private async Task<NodeSession> ConnectSessionAsync(string? abraToken, CancellationToken ct)
    {
        HatchVmLease lease;
        if (!string.IsNullOrWhiteSpace(abraToken))
        {
            var leases = _options.LeaseProvider is not null
                ? await _options.LeaseProvider(abraToken, ct)
                : await HatchApiClient.FetchLeasedVmsAsync(abraToken, ct);
            if (leases.Count == 0)
            {
                throw new InvalidOperationException("No leased VM found for this Muse account.");
            }
            lease = leases.FirstOrDefault(l => l.IsDefault) ?? leases[0];
        }
        else if (_options.DirectLeaseProvider?.Invoke() is { } directLease)
        {
            lease = directLease;
        }
        else
        {
            throw new InvalidOperationException("No ABRA token or direct VM lease available.");
        }

        var gw = _options.GatewayFactory?.Invoke() ?? new HatchGatewayClient();
        var session = new NodeSession(gw, lease);
        try
        {
            gw.OnDisconnected += reason => session.Lost.TrySetResult("gateway connection lost: " + reason);
            await gw.ConnectAsync(lease, "endo-macos", ct);
            TraceDiag($"Noise connected to vm={lease.VmName}");

            // Real Meta Hatch gateway requires an active /chat/subscribe stream before node.register.
            await gw.StartSubscriptionAsync("POST", "/chat/subscribe", new { },
                line => HandleInboundEventLine(line, ct),
                HatchServiceType.Daemon,
                ct,
                onClosed: reason => session.Lost.TrySetResult("event stream closed: " + reason));
            TraceDiag("/chat/subscribe started");
            await Task.Delay(400, ct);

            var catalog = BuildCommandsCatalog();
            var registration = new { node_id = NodeId, display_name = DisplayName, platform = "windows", commands_v2 = catalog };
            var regResp = await PostAsync(gw, registration, ct, "/api/nodes/register", "/nodes/register");
            if (regResp.Status == 400 && regResp.Text.Contains("chat.subscribe", StringComparison.OrdinalIgnoreCase))
            {
                await Task.Delay(600, ct);
                regResp = await PostAsync(gw, registration, ct, "/api/nodes/register", "/nodes/register");
            }
            TraceDiag($"node.register -> HTTP {regResp.Status}: {(regResp.Text.Length > 300 ? regResp.Text[..300] : regResp.Text)}");
            EnsureSuccess(regResp, "node.register");
            await RegisterCapabilitiesAsync(gw, catalog, ct);
            TraceDiag($"client.register_capabilities -> HTTP {CapabilitiesStatus} ({CapabilitiesDetail}), rejected={string.Join(",", RejectedCommandIds)}");
            await RefreshPairedNodesBestEffortAsync(gw, ct);
            TraceDiag($"nodes/list -> count={PairedNodes.Count} [{string.Join("; ", PairedNodes.Select(n => $"{n.NodeId}:{n.Platform}:{n.Status}"))}]");
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    private async Task RegisterCapabilitiesAsync(HatchGatewayClient gw, Dictionary<string, object> catalog, CancellationToken ct)
    {
        try
        {
            var numericCatalog = ToNumericSchemaCatalog(catalog);
            var resp = await gw.RegisterClientCapabilitiesAsync(NodeId, DisplayName, numericCatalog, NodeId, ct);
            CapabilitiesStatus = resp.Status;
            CapabilitiesDetail = resp.Text.Length > 250 ? resp.Text[..250] : resp.Text;
            RejectedCommandIds = resp.Status is >= 200 and < 300 ? ParseRejectedIds(resp.Body) : Array.Empty<string>();
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Session-scoped capabilities are best effort; the persistent node registration already succeeded.
            CapabilitiesStatus = -1;
            RejectedCommandIds = Array.Empty<string>();
        }
    }

    internal static Dictionary<string, object> ToNumericSchemaCatalog(Dictionary<string, object> catalog)
    {
        static int MapType(string? t) => t switch
        {
            "string" => 1,
            "integer" => 2,
            "number" => 3,
            "boolean" => 4,
            "object" => 5,
            "array" => 6,
            _ => 1,
        };

        static Dictionary<string, object> ConvertParamMap(JsonElement el)
        {
            var map = new Dictionary<string, object>();
            if (el.ValueKind != JsonValueKind.Object) return map;
            foreach (var prop in el.EnumerateObject())
            {
                string? t = prop.Value.TryGetProperty("type", out var tp) && tp.ValueKind == JsonValueKind.String
                    ? tp.GetString()
                    : "string";
                string desc = prop.Value.TryGetProperty("description", out var dp) && dp.ValueKind == JsonValueKind.String
                    ? dp.GetString() ?? ""
                    : "";
                map[prop.Name] = new
                {
                    type = MapType(t),
                    description = desc,
                    enum_values = Array.Empty<string>(),
                };
            }
            return map;
        }

        var result = new Dictionary<string, object>();
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(catalog));
        foreach (var cmd in doc.RootElement.EnumerateObject())
        {
            var v = cmd.Value;
            string desc = v.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
            var req = v.TryGetProperty("required", out var r) ? ConvertParamMap(r) : new Dictionary<string, object>();
            var opt = v.TryGetProperty("optional", out var o) ? ConvertParamMap(o) : new Dictionary<string, object>();
            int timeoutMs = v.TryGetProperty("timeout_ms", out var tm) && tm.ValueKind == JsonValueKind.Number ? tm.GetInt32() : 30000;
            result[cmd.Name] = new
            {
                description = desc,
                required = req,
                optional = opt,
                permissions = Array.Empty<string>(),
                datatype = "application/json",
                timeout_ms = timeoutMs,
            };
        }
        return result;
    }

    /// <summary>Queries /api/nodes/list (fallback /nodes/list) on the active gateway session.</summary>
    public async Task<IReadOnlyList<PairedNodeInfo>> FetchPairedNodesAsync(CancellationToken ct = default)
    {
        var session = _session;
        if (session is null || !session.Gateway.IsConnected)
        {
            return PairedNodes;
        }
        var resp = await PostAsync(session.Gateway, new { }, ct, "/api/nodes/list", "/nodes/list");
        if (resp.Status is >= 200 and < 300)
        {
            var list = ParsePairedNodes(resp.Body);
            PairedNodes = list;
            return list;
        }
        return PairedNodes;
    }

    private async Task RefreshPairedNodesBestEffortAsync(HatchGatewayClient gw, CancellationToken ct)
    {
        try
        {
            var resp = await PostAsync(gw, new { }, ct, "/api/nodes/list", "/nodes/list");
            if (resp.Status is >= 200 and < 300)
            {
                PairedNodes = ParsePairedNodes(resp.Body);
            }
        }
        catch { }
    }

    public static List<PairedNodeInfo> ParsePairedNodes(byte[] body)
    {
        var list = new List<PairedNodeInfo>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            JsonElement arr = default;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                arr = doc.RootElement;
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (!doc.RootElement.TryGetProperty("nodes", out arr) &&
                    !doc.RootElement.TryGetProperty("items", out arr))
                {
                    return list;
                }
            }
            if (arr.ValueKind != JsonValueKind.Array) return list;

            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                string id = el.TryGetProperty("node_id", out var nid) ? nid.GetString() ?? "" : "";
                string name = el.TryGetProperty("display_name", out var dn) ? dn.GetString() ?? "" : "";
                string platform = el.TryGetProperty("platform", out var pf) ? pf.GetString() ?? "" : "";
                string status = el.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "";
                bool online = el.TryGetProperty("online", out var on) && on.ValueKind == JsonValueKind.True;
                if (string.IsNullOrEmpty(status)) status = online ? "online" : "unknown";
                if (!string.IsNullOrEmpty(id) || !string.IsNullOrEmpty(name))
                {
                    list.Add(new PairedNodeInfo(id, name, platform, status, online));
                }
            }
        }
        catch { }
        return list;
    }

    public static bool IsBrowserExtensionNode(PairedNodeInfo node)
    {
        string combined = $"{node.Platform} {node.DisplayName} {node.NodeId}".ToLowerInvariant();
        return combined.Contains("chrome") ||
               combined.Contains("edge") ||
               combined.Contains("browser") ||
               combined.Contains("extension");
    }

    /// <summary>
    /// Track 8: sends a local task prompt to POST /chat/stream targeting this node and streams events.
    /// </summary>
    public async Task StreamTaskAsync(
        string prompt,
        string? sessionId,
        Action<string> onRawLine,
        CancellationToken ct = default)
    {
        var session = _session ?? throw new InvalidOperationException("Windows Node is not online.");
        var payload = new Dictionary<string, object?>
        {
            ["items"] = new[] { new { type = "text", text = prompt } },
            ["node_id"] = NodeId,
        };
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            payload["session_id"] = sessionId;
        }

        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = ct.Register(() => done.TrySetCanceled(ct));

        string? expectedSessionId = sessionId;
        string? expectedMsgId = null;

        void OnSubLine(string line)
        {
            try
            {
                // Forward matching chat events (or all delta/message/task events if session_id not yet known)
                bool matches = true;
                if (!string.IsNullOrEmpty(expectedSessionId) && line.Contains("\"session_id\"", StringComparison.Ordinal))
                {
                    matches = line.Contains(expectedSessionId, StringComparison.Ordinal);
                }
                else if (line.Contains("\"job_id\":\"heartbeat\"", StringComparison.Ordinal))
                {
                    return;
                }
                if (!matches) return;

                var ev = LocalTaskRunner.ParseEventLine(line);
                if (ev.Kind is "delta" or "message" or "tool" or "status" or "error" or "text")
                {
                    TraceDiag($"/chat/subscribe task event: {ev.Kind} ({ev.EventName})");
                    onRawLine(line);
                    if (ev.IsTerminal) done.TrySetResult(true);
                }
            }
            catch { }
        }

        OnSubscribeRawLine += OnSubLine;
        try
        {
            TraceDiag($"/chat/stream sending node_id={NodeId} prompt_len={prompt.Length}");
            await session.Gateway.StartSubscriptionAsync(
                "POST",
                "/chat/stream",
                payload,
                line =>
                {
                    TraceDiag($"/chat/stream line: {(line.Length > 250 ? line[..250] : line)}");
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        if (doc.RootElement.TryGetProperty("session_id", out var sid) && sid.ValueKind == JsonValueKind.String)
                            expectedSessionId = sid.GetString();
                        if (doc.RootElement.TryGetProperty("message_id", out var mid) && mid.ValueKind == JsonValueKind.String)
                            expectedMsgId = mid.GetString();
                    }
                    catch { }
                    var ev = LocalTaskRunner.ParseEventLine(line);
                    if (ev.Kind is "delta" or "message" or "tool" or "status" or "error")
                    {
                        onRawLine(line);
                        if (ev.IsTerminal) done.TrySetResult(true);
                    }
                },
                HatchServiceType.Daemon,
                ct,
                onClosed: reason => TraceDiag($"/chat/stream ack stream closed: {reason} (waiting on /chat/subscribe for session={expectedSessionId ?? "-"}, msg={expectedMsgId ?? "-"})"));

            await done.Task;
        }
        finally
        {
            OnSubscribeRawLine -= OnSubLine;
        }
    }

    private static IReadOnlyList<string> ParseRejectedIds(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("rejected_ids", out var ids) && ids.ValueKind == JsonValueKind.Array)
            {
                return ids.EnumerateArray()
                    .Where(i => i.ValueKind == JsonValueKind.String)
                    .Select(i => i.GetString()!)
                    .ToArray();
            }
        }
        catch (JsonException) { }
        return Array.Empty<string>();
    }

    /// <summary>Keeps the node online: waits for the session to drop, then reconnects with backoff.</summary>
    private async Task SuperviseAsync(NodeSession session, CancellationToken ct)
    {
        var current = session;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string reason = await RunSessionAsync(current, ct);
                if (ReferenceEquals(_session, current)) _session = null;
                try { await current.DisposeAsync(); } catch { }
                current = await ReconnectAsync(reason, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped.
        }
    }

    /// <summary>Sends heartbeats until the session is lost; returns why.</summary>
    private async Task<string> RunSessionAsync(NodeSession session, CancellationToken ct)
    {
        int failures = 0;
        while (true)
        {
            var tick = Task.Delay(_options.HeartbeatInterval, ct);
            if (await Task.WhenAny(session.Lost.Task, tick) == session.Lost.Task)
            {
                return await session.Lost.Task;
            }
            ct.ThrowIfCancellationRequested();

            try
            {
                EnsureSuccess(await PostAsync(session.Gateway, new { node_id = NodeId }, ct,
                    "/api/nodes/heartbeat", "/nodes/heartbeat"), "node.heartbeat");
                failures = 0;
                if (Status != "Online") SetStatus("Online", session.Lease.VmName, null);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (++failures >= 2) return "two heartbeats failed: " + ex.Message;
                SetStatus("Degraded", session.Lease.VmName, ex.Message);
            }
        }
    }

    private async Task<NodeSession> ReconnectAsync(string reason, CancellationToken ct)
    {
        var delays = _options.ReconnectDelays.Count > 0 ? _options.ReconnectDelays : new[] { TimeSpan.FromSeconds(5) };
        for (int attempt = 0; ; attempt++)
        {
            var delay = delays[Math.Min(attempt, delays.Count - 1)];
            SetStatus("Reconnecting", null, $"{reason} (attempt {attempt + 1}, waiting {delay.TotalSeconds:0.#}s)");
            await Task.Delay(delay, ct);

            string token = _options.TokenProvider?.Invoke() is { Length: > 0 } fresh ? fresh : _abraToken ?? "";
            try
            {
                var session = await ConnectSessionAsync(token, ct);
                _abraToken = token;
                _session = session;
                Interlocked.Increment(ref _reconnects);
                SetStatus("Online", session.Lease.VmName, null);
                return session;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                reason = ex.Message;
            }
        }
    }

    // Tries each path in turn; only "404 unknown route" falls through to the Mac alias route.
    private static async Task<HatchRpcResult> PostAsync(HatchGatewayClient gw, object body, CancellationToken ct, params string[] paths)
    {
        HatchRpcResult? result = null;
        foreach (var path in paths)
        {
            result = await gw.RequestJsonAsync("POST", path, body, HatchServiceType.Daemon, ct);
            if (result.Status != 404) break;
        }
        return result!;
    }

    private static void EnsureSuccess(HatchRpcResult result, string what)
    {
        if (result.Status is >= 200 and < 300) return;
        string body = result.Body.Length == 0 ? "(empty body)" : result.Text.ReplaceLineEndings(" ");
        throw new InvalidOperationException($"{what} failed (HTTP {result.Status}): {(body.Length > 300 ? body[..300] : body)}");
    }

    private void HandleInboundEventLine(string jsonLine, CancellationToken runToken)
    {
        OnSubscribeRawLine?.Invoke(jsonLine);
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var tProp) || tProp.GetString() != "event") return;
            string eventName = root.TryGetProperty("event", out var ev) ? ev.GetString() ?? "" : "";
            if (!eventName.StartsWith("delta.", StringComparison.Ordinal))
            {
                TraceDiag($"/chat/subscribe event={eventName} raw={(jsonLine.Length > 220 ? jsonLine[..220] : jsonLine)}");
            }
            if (eventName is not ("client.invoke" or "node.invoke")) return;
            if (!root.TryGetProperty("payload", out var payload)) return;

            string commandId = payload.TryGetProperty("command_id", out var cid) ? cid.GetString() ?? "" : "";
            string invokeId = payload.TryGetProperty("invoke_id", out var iid) ? iid.GetString() ?? "" : "";
            string? paramsJson = payload.TryGetProperty("params_json", out var pj) ? pj.GetString() : null;
            if (string.IsNullOrEmpty(commandId) || string.IsNullOrEmpty(invokeId)) return;

            // A gateway may redeliver an invoke after a reconnect; run each invoke_id once.
            if (!_recentInvokes.TryAdd(invokeId)) return;

            bool isNodeInvoke = eventName == "node.invoke";
            _ = Task.Run(async () =>
            {
                var gw = _session?.Gateway;
                if (gw is null || !gw.IsConnected) return;

                if (isNodeInvoke)
                {
                    try { await gw.SendNodeInvokeAckAsync(NodeId, invokeId, runToken); } catch { }
                }

                var started = Stopwatch.StartNew();
                var (ok, resultObj, errCode, errMsg) = await ExecuteCommandAsync(commandId, paramsJson, runToken);
                AuditLog.Record(new NodeAuditEntry(
                    DateTimeOffset.Now, isNodeInvoke ? "node" : "client", invokeId, commandId, ok, errCode, errMsg,
                    started.ElapsedMilliseconds, NodeAuditLog.SummarizeParams(paramsJson)));
                Interlocked.Increment(ref _commandsHandled);
                OnStatusChanged?.Invoke();

                // Reply on the live session; after a reconnect that is the new gateway.
                gw = _session?.Gateway ?? gw;
                try
                {
                    if (isNodeInvoke)
                    {
                        await gw.SendNodeInvokeResultAsync(NodeId, invokeId, ok, resultObj, errCode, errMsg, runToken);
                    }
                    else
                    {
                        await gw.SendClientInvokeResultAsync(invokeId, ok, resultObj, errCode, errMsg, runToken);
                    }
                }
                catch (Exception ex) when (!runToken.IsCancellationRequested)
                {
                    LastError = $"Could not return the {commandId} result: {ex.Message}";
                    OnStatusChanged?.Invoke();
                }
            });
        }
        catch { }
    }

    private sealed class NodeSession : IAsyncDisposable
    {
        public NodeSession(HatchGatewayClient gateway, HatchVmLease lease)
        {
            Gateway = gateway;
            Lease = lease;
        }

        public HatchGatewayClient Gateway { get; }
        public HatchVmLease Lease { get; }

        /// <summary>Completes with a reason when the connection or the event stream is lost.</summary>
        public TaskCompletionSource<string> Lost { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask DisposeAsync() => Gateway.DisposeAsync();
    }

    /// <summary>Bounded set of recently seen ids (oldest evicted first).</summary>
    private sealed class RecentIdSet
    {
        private readonly int _capacity;
        private readonly HashSet<string> _set = new(StringComparer.Ordinal);
        private readonly Queue<string> _order = new();

        public RecentIdSet(int capacity) => _capacity = capacity;

        public bool TryAdd(string id)
        {
            lock (_set)
            {
                if (!_set.Add(id)) return false;
                _order.Enqueue(id);
                if (_order.Count > _capacity) _set.Remove(_order.Dequeue());
                return true;
            }
        }
    }

    public async Task<(bool Ok, object? Payload, string? ErrorCode, string? ErrorMessage)> ExecuteCommandAsync(
        string commandId,
        string? paramsJson,
        CancellationToken ct = default)
    {
        try
        {
            using var doc = string.IsNullOrWhiteSpace(paramsJson)
                ? JsonDocument.Parse("{}")
                : JsonDocument.Parse(paramsJson);
            var args = doc.RootElement;

            CheckCommandPermission(commandId, args);

            object result = commandId switch
            {
                "ping" => new { ok = true, pong = true, node_id = NodeId, timestamp = DateTimeOffset.UtcNow.ToString("o") },
                "environment.describe" => ExecuteEnvironmentDescribe(),
                "files.list" => ExecuteFilesList(args),
                "files.search" => ExecuteFilesSearch(args),
                "files.read" => ExecuteFilesRead(args),
                "files.write" => await ExecuteFilesWriteAsync(args, ct),
                "files.upload" => await ExecuteFilesUploadAsync(args, ct),
                "files.edit" => ExecuteFilesEdit(args),
                "files.mkdir" => ExecuteFilesMkdir(args),
                "files.rename" => ExecuteFilesCopyOrMove(args, move: true),
                "files.copy" => ExecuteFilesCopyOrMove(args, move: false),
                "files.trash" => ExecuteFilesTrash(args),
                "system.run" => ExecuteSystemRun(args),
                "system.run_shell" => ExecuteSystemRunShell(args),
                "screen.snap" => WinCuaEngine.CapturePrimaryScreenshot(),
                "computer.observe" => ExecuteComputerObserve(),
                "computer.control" => ExecuteComputerControl(args),
                "apps.list" => ExecuteAppsList(),
                "apps.launch" => ExecuteAppsLaunch(args),
                "files.history" => ExecuteFilesHistory(args),
                "files.undo" => ExecuteFilesUndo(args),
                "files.get_tags" => ExecuteFilesGetTags(args),
                "files.update_tags" => ExecuteFilesUpdateTags(args),
                "system.notify" => ExecuteSystemNotify(args),
                "system.privilege" => WindowsPrivilege.Describe(),
                "system.serve" => ExecuteSystemServe(args),
                "system.serve_open" => ExecuteSystemServeOpen(args),
                "system.serve_stop" => ExecuteSystemServeStop(args),
                _ => throw new NodeCommandException("unsupported_command", "Unsupported command_id: " + commandId),
            };

            return (true, result, null, null);
        }
        catch (PermissionDeniedException pex)
        {
            return (false, null, "permission_denied", pex.Message);
        }
        catch (NodeCommandException nex)
        {
            return (false, null, nex.Code, nex.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, null, "cancelled", "The Windows node stopped before the command finished.");
        }
        catch (Exception ex)
        {
            return (false, null, "execution_failed", ex.Message);
        }
    }

    private void CheckCommandPermission(string commandId, JsonElement args)
    {
        if (commandId is "ping" or "environment.describe") return;

        var (domain, isWrite, isHighRisk, catKey, summary) = commandId switch
        {
            "files.list" or "files.search" or "files.read" =>
                (CapabilityDomain.Files, false, false, "files:read", $"Read local files ({commandId})"),
            "files.upload" =>
                (CapabilityDomain.Files, false, false, "files:upload", "Copy a local file to the connected VM"),
            "files.write" or "files.edit" or "files.mkdir" or "files.rename" or "files.copy" =>
                (CapabilityDomain.Files, true, false, "files:write", $"Modify local files ({commandId})"),
            "files.trash" =>
                (CapabilityDomain.Files, true, true, "files:trash", "Move file/folder to Recycle Bin"),
            "apps.list" =>
                (CapabilityDomain.Exec, false, false, "apps:list", "List open Windows apps"),
            "apps.launch" =>
                (CapabilityDomain.Exec, true, false, "apps:manage", "Launch Windows application"),
            "files.history" =>
                (CapabilityDomain.Files, false, false, "files:read", "List Muse's recorded file changes"),
            "files.undo" =>
                (CapabilityDomain.Files, true, false, "files:write", "Undo Muse's recorded file changes"),
            "files.get_tags" =>
                (CapabilityDomain.Files, false, false, "files:read", "Read Muse tags on a local item"),
            "files.update_tags" =>
                (CapabilityDomain.Files, true, false, "files:write", "Change Muse tags on a local item"),
            "system.notify" =>
                (CapabilityDomain.DesktopCua, false, false, "system:notify", "Show a desktop notification"),
            "system.privilege" =>
                (CapabilityDomain.Exec, false, false, "system:privilege", "Report elevation status"),
            "system.serve" or "system.serve_open" =>
                (CapabilityDomain.Exec, true, false, "system:serve", "Serve a local folder on 127.0.0.1"),
            "system.serve_stop" =>
                (CapabilityDomain.Exec, false, false, "system:serve", "Stop a local preview server"),
            "system.run" =>
                (CapabilityDomain.Exec, true, true, "exec:run", "Run local Windows program"),
            "system.run_shell" =>
                (CapabilityDomain.Exec, true, true, "exec:powershell", "Execute PowerShell script"),
            "screen.snap" or "computer.observe" =>
                (CapabilityDomain.DesktopCua, false, false, "cua:read", "Observe Windows screen"),
            "computer.control" =>
                (CapabilityDomain.DesktopCua, true, false, "cua:interact", "Control mouse/keyboard via WinCUA"),
            _ => (CapabilityDomain.Exec, true, true, "unknown", commandId),
        };

        // Capability levels come first: no saved rule can reopen a domain that is Off or Read-Only.
        var level = _settings.GetLevel(domain);
        if (level == PermissionLevel.Off)
        {
            throw new PermissionDeniedException(403, $"{domain} capability is turned Off.");
        }
        if (level == PermissionLevel.ReadOnly && isWrite)
        {
            throw new PermissionDeniedException(403, $"{domain} capability is set to Read-Only (blocked {commandId}).");
        }

        string? program = commandId == "system.run" && args.TryGetProperty("program", out var p) && p.ValueKind == JsonValueKind.String &&
                          !string.IsNullOrWhiteSpace(p.GetString())
            ? CommandRules.NormalizeProgram(p.GetString()!)
            : null;
        var rule = CommandRules.Find(_settings, commandId, program);
        if (rule?.Decision == CommandRuleDecision.AlwaysDeny)
        {
            throw new PermissionDeniedException(403,
                $"{rule.Target} is blocked by a saved rule on this PC (Settings → 权限与安全). Don't retry; ask the user.");
        }
        if (rule?.Decision == CommandRuleDecision.AlwaysAllow) return;

        if (isHighRisk && _settings.RequireHumanApproval && !_gate.IsCategoryApprovedForSession(catKey))
        {
            if (_approvalUi is null)
            {
                throw new PermissionDeniedException(403, $"{commandId} requires human approval.");
            }
            var req = new ApprovalRequest(domain, commandId, catKey, summary,
                $"Command: {commandId}\n\nParameters:\n{args.GetRawText()}",
                OfferPersistentRule: true,
                RuleTarget: program is null ? commandId : $"{commandId} · {program}");
            switch (_approvalUi(req))
            {
                case ApprovalDecision.AllowOnce:
                    break;
                case ApprovalDecision.AllowSession:
                    _gate.ApproveForSession(catKey);
                    break;
                case ApprovalDecision.AlwaysAllow:
                    SaveRule(commandId, program, CommandRuleDecision.AlwaysAllow);
                    break;
                case ApprovalDecision.AlwaysDeny:
                    SaveRule(commandId, program, CommandRuleDecision.AlwaysDeny);
                    throw new PermissionDeniedException(403, $"User denied {commandId} and asked not to be asked again.");
                default:
                    throw new PermissionDeniedException(403, $"User denied {commandId}.");
            }
        }
    }

    private void SaveRule(string commandId, string? program, CommandRuleDecision decision)
    {
        CommandRules.Set(_settings, commandId, program, decision);
        try { _settings.Save(_dataDir); } catch { }
        OnStatusChanged?.Invoke();
    }

    private string ValidateAndExpandPath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) throw new ArgumentException("path is required.");
        string expanded = rawPath.StartsWith("~/", StringComparison.Ordinal) || rawPath.StartsWith("~\\", StringComparison.Ordinal) || rawPath == "~"
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), rawPath.Length > 2 ? rawPath[2..] : "")
            : rawPath;
        string full = Path.GetFullPath(expanded);

        string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] blockedSubpaths =
        {
            Path.Combine(userHome, ".ssh"),
            Path.Combine(userHome, ".gnupg"),
            Path.Combine(userHome, ".aws"),
        };
        foreach (var b in blockedSubpaths)
        {
            if (full.Equals(b, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new PermissionDeniedException(403, "Protected credential path rejected: " + full);
            }
        }

        PermissionGate.ValidateFilePath(_settings, full);
        return full;
    }

    private object ExecuteEnvironmentDescribe() => new
    {
        node_id = NodeId,
        display_name = DisplayName,
        platform = "windows",
        os = Environment.OSVersion.VersionString,
        arch = RuntimeInformation.OSArchitecture.ToString(),
        cpu_count = Environment.ProcessorCount,
        home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        drives = DriveInfo.GetDrives().Where(d => d.IsReady).Select(d => new
        {
            name = d.Name,
            free_gb = Math.Round(d.AvailableFreeSpace / 1073741824.0, 1),
            total_gb = Math.Round(d.TotalSize / 1073741824.0, 1),
        }).ToArray(),
        screen = WinCuaEngine.GetScreenInfo(),
        resolve = BridgeApps.ResolveDetect(),
        express = BridgeApps.ExpressDetect(),
    };

    private object ExecuteFilesList(JsonElement args)
    {
        string path = ValidateAndExpandPath(GetStr(args, "path"));
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException("Folder not found: " + path);
        int offset = GetInt(args, "offset", 0);
        int limit = Math.Clamp(GetInt(args, "limit", 50), 1, 500);

        var all = Directory.EnumerateFileSystemEntries(path)
            .Select(p =>
            {
                bool isDir = Directory.Exists(p);
                long size = isDir ? 0 : new FileInfo(p).Length;
                return new { name = Path.GetFileName(p), path = p, dir = isDir, size };
            })
            .OrderByDescending(e => e.size)
            .ThenBy(e => e.name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var page = all.Skip(offset).Take(limit).ToArray();
        return new
        {
            path,
            total_count = all.Count,
            offset,
            next_offset = offset + page.Length < all.Count ? offset + page.Length : (int?)null,
            entries = page,
        };
    }

    private object ExecuteFilesSearch(JsonElement args)
    {
        string root = ValidateAndExpandPath(GetStr(args, "path"));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Folder not found: " + root);
        string pattern = GetOptStr(args, "pattern", "*")!;
        string? tag = GetOptStr(args, "tag", null);
        bool recursive = !args.TryGetProperty("recursive", out var r) || r.ValueKind != JsonValueKind.False;
        int max = Math.Clamp(GetInt(args, "max", 200), 1, 1000);

        var matches = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0 && matches.Count < max)
        {
            string cur = stack.Pop();
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(cur, pattern))
                {
                    if (!string.IsNullOrEmpty(tag) && !FileTags.HasTag(entry, tag)) continue;
                    matches.Add(entry);
                    if (matches.Count >= max) break;
                }
                if (recursive)
                {
                    foreach (var sub in Directory.EnumerateDirectories(cur)) stack.Push(sub);
                }
            }
            catch { }
        }
        return new { path = root, pattern, tag, count = matches.Count, matches };
    }

    private object ExecuteFilesGetTags(JsonElement args)
    {
        string path = ValidateAndExpandPath(GetStr(args, "path"));
        return new { path, tags = FileTags.Read(path) };
    }

    private object ExecuteFilesUpdateTags(JsonElement args)
    {
        string path = ValidateAndExpandPath(GetStr(args, "path"));
        var tags = FileTags.Update(path, FileTags.ReadNameList(args, "add"), FileTags.ReadNameList(args, "remove"));
        return new { path, tags };
    }

    private object ExecuteSystemNotify(JsonElement args)
    {
        var notify = _options.Notify
            ?? throw new NodeCommandException("unavailable", "Desktop notifications are not available in this Muse window.");
        string body = GetOptStr(args, "body", null) ?? GetOptStr(args, "message", null) ?? GetOptStr(args, "text", null)
            ?? throw new NodeCommandException("invalid_params", "system.notify requires body.");
        string title = GetOptStr(args, "title", null) is { Length: > 0 } t ? t : "Muse";
        title = title.Length > 63 ? title[..63] : title;
        body = body.Length > 255 ? body[..255] : body;
        notify(title, body);
        return new { shown = true, title, body };
    }

    private object ExecuteSystemServe(JsonElement args)
    {
        if (!_settings.SystemServeEnabled)
        {
            throw new NodeCommandException("serve_disabled",
                "system.serve is turned off in Muse on this PC, so nothing is being served. " +
                "Don't retry: it isn't available until the user turns it back on.");
        }

        string path = ValidateAndExpandPath(GetStr(args, "path"));
        string root;
        string? entry = null;
        if (Directory.Exists(path))
        {
            root = path;
        }
        else if (File.Exists(path))
        {
            root = Path.GetDirectoryName(path)!;
            entry = Path.GetFileName(path);
        }
        else
        {
            throw new FileNotFoundException("Not found: " + path);
        }

        string trimmedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd(Path.DirectorySeparatorChar);
        bool tooBroad = trimmedRoot.Equals((Path.GetPathRoot(root) ?? "").TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ||
                        trimmedRoot.Equals(profile, StringComparison.OrdinalIgnoreCase);
        if (tooBroad)
        {
            throw new NodeCommandException("serve_root_too_broad",
                $"{root} is a drive or the user profile root; serve the project folder itself instead.");
        }

        int port = GetInt(args, "port", 0);
        if (port != 0 && port is < 1024 or > 65535)
        {
            throw new NodeCommandException("invalid_params", "port must be 0 (any free port) or 1024–65535.");
        }

        var server = _previewServers.Start(root, entry, port);
        return new
        {
            serve_id = server.Id,
            url = server.Url,
            open_url = server.OpenUrl,
            root = server.Root,
            port = server.Port,
            active = _previewServers.List().Select(s => new { serve_id = s.Id, url = s.Url, root = s.Root }).ToArray(),
        };
    }

    private object ExecuteSystemServeOpen(JsonElement args)
    {
        string? id = GetOptStr(args, "serve_id", null);
        var server = _previewServers.Find(id) ?? throw new NodeCommandException("not_found",
            string.IsNullOrEmpty(id) ? "No preview server is running; start one with system.serve." : $"No preview server {id}.");
        string? relative = GetOptStr(args, "path", null)?.Replace('\\', '/').TrimStart('/');
        if (!string.IsNullOrEmpty(relative) && server.Resolve(relative).Status != 200)
        {
            throw new NodeCommandException("not_found", $"{relative} is not served by {server.Id}.");
        }
        string url = string.IsNullOrEmpty(relative) ? server.OpenUrl : server.Url + LocalPreviewServer.EscapePath(relative);
        if (_options.OpenUrl is not null) _options.OpenUrl(url);
        else Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        return new { opened = url, serve_id = server.Id };
    }

    private object ExecuteSystemServeStop(JsonElement args)
    {
        var stopped = _previewServers.Stop(GetOptStr(args, "serve_id", null));
        return new { stopped, active = _previewServers.List().Select(s => s.Id).ToArray() };
    }

    private object ExecuteFilesRead(JsonElement args)
    {
        string path = ValidateAndExpandPath(GetStr(args, "path"));
        var fi = new FileInfo(path);
        if (!fi.Exists) throw new FileNotFoundException("File not found: " + path);

        string ext = fi.Extension.ToLowerInvariant();
        if (ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp")
        {
            if (fi.Length > 3 * 1024 * 1024)
            {
                throw new NodeCommandException("file_too_large",
                    $"{path} is over the 3 MB inline image limit. Use files.upload to copy the complete file to the VM.");
            }
            return new { path, kind = "image", size = fi.Length, base64 = Convert.ToBase64String(File.ReadAllBytes(path)) };
        }
        if (LooksBinary(path))
        {
            throw new NodeCommandException("unsupported_content",
                $"{path} isn't UTF-8 text and isn't a supported image. Use files.upload to copy the complete file to the VM.");
        }

        int offset = Math.Max(1, GetInt(args, "offset", 1));
        int limit = Math.Clamp(GetInt(args, "limit", 2000), 1, 5000);
        string[] lines = File.ReadAllLines(path, Encoding.UTF8);
        int startIdx = Math.Min(lines.Length, offset - 1);
        var slice = lines.Skip(startIdx).Take(limit).ToArray();
        bool eof = startIdx + slice.Length >= lines.Length;
        return new
        {
            path,
            total_lines = lines.Length,
            offset,
            eof,
            next_offset = eof ? (int?)null : offset + slice.Length,
            text = string.Join("\n", slice),
        };
    }

    // A NUL byte in the first 8 KB marks a binary file; BOM-marked UTF-16/32 text still reads as text.
    private static bool LooksBinary(string path)
    {
        Span<byte> head = stackalloc byte[8192];
        int n;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            n = fs.Read(head);
        }
        var sample = head[..n];
        bool unicodeBom = sample.StartsWith(new byte[] { 0xFF, 0xFE }) || sample.StartsWith(new byte[] { 0xFE, 0xFF }) ||
                          sample.StartsWith(new byte[] { 0x00, 0x00, 0xFE, 0xFF });
        return !unicodeBom && sample.IndexOf((byte)0) >= 0;
    }

    private async Task<object> ExecuteFilesWriteAsync(JsonElement args, CancellationToken ct)
    {
        string path = ValidateAndExpandPath(GetStr(args, "path"));
        bool hasContent = args.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String;
        bool hasVmPath = args.TryGetProperty("vm_path", out var vmPathEl) && vmPathEl.ValueKind == JsonValueKind.String &&
                         !string.IsNullOrWhiteSpace(vmPathEl.GetString());
        if (hasContent && hasVmPath)
        {
            throw new NodeCommandException("invalid_params", "files.write accepts either content or vm_path, not both.");
        }
        if (!hasContent && !hasVmPath)
        {
            throw new NodeCommandException("invalid_params", "files.write requires content or vm_path.");
        }
        if (Directory.Exists(path))
        {
            throw new NodeCommandException("invalid_params", path + " is a folder; pass the full path of the file to write.");
        }
        string? dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            throw new DirectoryNotFoundException("Parent directory does not exist (call files.mkdir first): " + dir);
        }

        if (hasVmPath)
        {
            string vmPath = VmFileTransfer.NormalizeVmPath(vmPathEl.GetString()); // reject bad input before taking a backup
            var vmChange = Checkpoints.BeforeWrite("files.write", path);
            object downloaded = await TrackedAsync(vmChange,
                () => VmFileTransfer.DownloadToLocalFileAsync(GetVmSender(), vmPath, path, ct));
            return WithChangeId(downloaded, vmChange);
        }

        string content = contentEl.GetString()!;
        var change = Checkpoints.BeforeWrite("files.write", path);
        return Tracked(change, () =>
        {
            File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return new { path, bytes = Encoding.UTF8.GetByteCount(content), written = true, change_id = change.Id };
        });
    }

    // Records the change before the disk is touched, keeps it if the write succeeds, drops it otherwise.
    private object Tracked(FileChange? change, Func<object> write)
    {
        try
        {
            object result = write();
            if (change is not null) Checkpoints.Commit(change);
            return result;
        }
        catch
        {
            if (change is not null) Checkpoints.Discard(change);
            throw;
        }
    }

    private async Task<object> TrackedAsync(FileChange change, Func<Task<object>> write)
    {
        try
        {
            object result = await write();
            Checkpoints.Commit(change);
            return result;
        }
        catch
        {
            Checkpoints.Discard(change);
            throw;
        }
    }

    private static object WithChangeId(object result, FileChange change)
    {
        var node = JsonSerializer.SerializeToNode(result, result.GetType()) as System.Text.Json.Nodes.JsonObject
                   ?? new System.Text.Json.Nodes.JsonObject();
        node["change_id"] = change.Id;
        return node;
    }

    private object ExecuteFilesHistory(JsonElement args)
    {
        int limit = Math.Clamp(GetInt(args, "limit", 20), 1, 200);
        var changes = Checkpoints.Recent(limit);
        return new
        {
            count = changes.Count,
            changes = changes.Select(FileCheckpointStore.Describe).ToArray(),
            note = "Only changes made through files.* commands are tracked; system.run / system.run_shell side effects are not.",
        };
    }

    private object ExecuteFilesUndo(JsonElement args)
    {
        var ids = new List<string>();
        if (args.TryGetProperty("ids", out var idsEl) && idsEl.ValueKind == JsonValueKind.Array)
        {
            ids.AddRange(idsEl.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!));
        }
        int last = GetInt(args, "last", 0);
        if (ids.Count == 0 && last > 0)
        {
            ids.AddRange(Checkpoints.Recent(500)
                .Where(c => c.CanUndo && !c.Command.StartsWith("undo:", StringComparison.Ordinal))
                .Take(Math.Min(last, 100))
                .Select(c => c.Id));
        }
        if (ids.Count == 0)
        {
            throw new NodeCommandException("invalid_params",
                "Pass ids (from files.history) or last (how many of the latest changes to undo).");
        }

        // Newest first, so later changes are reverted before the ones they built on.
        var results = new List<object>();
        int undone = 0;
        foreach (var id in ids.Distinct().OrderByDescending(i => i, StringComparer.Ordinal))
        {
            try
            {
                var change = Checkpoints.Find(id) ?? throw new NodeCommandException("not_found", $"No recorded change {id}.");
                ValidateAndExpandPath(change.Path); // Muse may only undo inside today's sandbox
                if (change.FromPath is not null) ValidateAndExpandPath(change.FromPath);
                var reverse = Checkpoints.Undo(id);
                undone++;
                results.Add(new { id, ok = true, path = change.Path, reverse_id = reverse.Id == id ? null : reverse.Id });
            }
            catch (NodeCommandException ex)
            {
                results.Add(new { id, ok = false, error = ex.Code, message = ex.Message });
            }
            catch (PermissionDeniedException ex)
            {
                results.Add(new { id, ok = false, error = "permission_denied", message = ex.Message });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                results.Add(new { id, ok = false, error = "io_error", message = ex.Message });
            }
        }
        return new { undone, results };
    }

    private async Task<object> ExecuteFilesUploadAsync(JsonElement args, CancellationToken ct)
    {
        string path = ValidateAndExpandPath(GetStr(args, "path"));
        return await VmFileTransfer.UploadLocalFileAsync(GetVmSender(), path, ct);
    }

    private VmRequestSender GetVmSender()
    {
        if (_options.VmRequestSender is not null) return _options.VmRequestSender;
        var gw = _session?.Gateway;
        if (gw is null || !gw.IsConnected)
        {
            throw new NodeCommandException("vm_unavailable",
                "This Windows node is not connected to a Muse VM, so no file can be copied right now.");
        }
        return (method, route, body, contentType, maxBytes, idle, ct) =>
            gw.RequestAsync(method, route, body, contentType, HatchServiceType.Daemon, idle, maxBytes, ct);
    }

    private object ExecuteFilesEdit(JsonElement args)
    {
        string path = ValidateAndExpandPath(GetStr(args, "path"));
        if (!File.Exists(path)) throw new FileNotFoundException("File not found: " + path);
        string oldText = GetStr(args, "old_text");
        string newText = GetStr(args, "new_text");
        if (string.IsNullOrEmpty(oldText)) throw new ArgumentException("old_text must be non-empty.");

        string content = File.ReadAllText(path, Encoding.UTF8);
        int first = content.IndexOf(oldText, StringComparison.Ordinal);
        if (first < 0) throw new InvalidOperationException("old_text was not found in file.");
        int second = content.IndexOf(oldText, first + oldText.Length, StringComparison.Ordinal);
        if (second >= 0) throw new InvalidOperationException("old_text matched multiple locations; provide more context.");

        string updated = content[..first] + newText + content[(first + oldText.Length)..];
        var change = Checkpoints.BeforeWrite("files.edit", path);
        return Tracked(change, () =>
        {
            File.WriteAllText(path, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return new { path, edited = true, change_id = change.Id };
        });
    }

    private object ExecuteFilesMkdir(JsonElement args)
    {
        string path = ValidateAndExpandPath(GetStr(args, "path"));
        bool createIntermediates = args.TryGetProperty("create_intermediates", out var ci) && ci.ValueKind == JsonValueKind.True;
        if (!createIntermediates)
        {
            string? parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
            {
                throw new DirectoryNotFoundException("Parent directory missing and create_intermediates=false: " + parent);
            }
        }
        var change = Checkpoints.BeforeMkdir("files.mkdir", path);
        return Tracked(change, () =>
        {
            Directory.CreateDirectory(path);
            return new { path, created = true, change_id = change?.Id };
        });
    }

    private object ExecuteFilesCopyOrMove(JsonElement args, bool move)
    {
        string src = ValidateAndExpandPath(GetStr(args, "path"));
        string dst = ValidateAndExpandPath(GetStr(args, "destination"));
        if (File.Exists(dst) || Directory.Exists(dst))
        {
            throw new IOException("Destination already exists: " + dst);
        }
        bool isDirectory = Directory.Exists(src);
        if (!isDirectory && !File.Exists(src))
        {
            throw new FileNotFoundException("Source not found: " + src);
        }

        var change = move
            ? Checkpoints.BeforeRename("files.rename", src, dst)
            : Checkpoints.BeforeCopy("files.copy", src, dst);
        return Tracked(change, () =>
        {
            if (isDirectory)
            {
                if (move) Directory.Move(src, dst);
                else FileSystem.CopyDirectory(src, dst, overwrite: false);
            }
            else
            {
                if (move) File.Move(src, dst, overwrite: false);
                else File.Copy(src, dst, overwrite: false);
            }
            return new { from = src, to = dst, ok = true, change_id = change.Id };
        });
    }

    private object ExecuteFilesTrash(JsonElement args)
    {
        string path = ValidateAndExpandPath(GetStr(args, "path"));
        bool isDirectory = Directory.Exists(path);
        if (isDirectory)
        {
            FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
        }
        else if (File.Exists(path))
        {
            FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
        }
        else
        {
            throw new FileNotFoundException("Not found: " + path);
        }
        var change = Checkpoints.RecordTrashed("files.trash", path, isDirectory);
        return new { ok = true, trashed_path = path, change_id = change.Id };
    }

    private static object ExecuteSystemRun(JsonElement args)
    {
        string program = GetStr(args, "program");
        string procArgs = GetOptStr(args, "args", "")!;
        string? cwd = GetOptStr(args, "cwd", null);
        int timeoutMs = GetInt(args, "timeout_ms", 60000);
        return BridgeServer.RunProcess(program, procArgs, cwd, timeoutMs);
    }

    private static object ExecuteSystemRunShell(JsonElement args)
    {
        string script = GetStr(args, "script");
        int timeoutMs = GetInt(args, "timeout_ms", 120000);
        return BridgeServer.RunProcess(
            "powershell.exe",
            "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command -",
            null,
            timeoutMs,
            stdinText: script);
    }

    private static object ExecuteComputerObserve()
    {
        var obs = UiAutomationTree.ObserveForegroundWindow();
        object? screenshot = null;
        string? screenshotError = null;
        try
        {
            screenshot = WinCuaEngine.CapturePrimaryScreenshot();
        }
        catch (Exception ex)
        {
            screenshotError = ex.Message;
        }

        return new
        {
            observation_id = obs.ObservationId,
            window_title = obs.WindowTitle,
            process_name = obs.ProcessName,
            screen = WinCuaEngine.GetScreenInfo(),
            screenshot,
            screenshot_error = screenshotError,
            observation_tree = obs.Elements.Select(e => new
            {
                element_number = e.ElementNumber,
                name = e.Name,
                control_type = e.ControlType,
                automation_id = e.AutomationId,
                bounds = new { x = e.X, y = e.Y, width = e.Width, height = e.Height },
                center_0_1000 = e.Center0To1000,
            }).ToArray(),
        };
    }

    private static object ExecuteComputerControl(JsonElement args)
    {
        if (args.TryGetProperty("actions", out var batch) && batch.ValueKind == JsonValueKind.Array)
        {
            return WinCuaEngine.ExecuteBatch(batch, captureScreenshotAfter: false);
        }

        string action = GetOptStr(args, "action", "") ?? "";
        if (action.Equals("click_element", StringComparison.OrdinalIgnoreCase))
        {
            int? elemNum = args.TryGetProperty("element_number", out var en) && en.ValueKind == JsonValueKind.Number
                ? en.GetInt32()
                : null;
            string? label = GetOptStr(args, "label", null) ?? GetOptStr(args, "name", null);
            var target = UiAutomationTree.ResolveElement(elemNum, label);
            if (target is null)
            {
                // Refresh UIA tree once if cache was empty or stale.
                UiAutomationTree.ObserveForegroundWindow();
                target = UiAutomationTree.ResolveElement(elemNum, label);
            }
            if (target is null)
            {
                throw new NodeCommandException("element_not_found",
                    $"No observed UI element matched element_number={elemNum?.ToString() ?? "-"}, label='{label ?? ""}'.");
            }

            using var clickDoc = JsonDocument.Parse(
                JsonSerializer.Serialize(new { action = "left_click", coordinate = target.Center0To1000 }));
            var clickRes = WinCuaEngine.ExecuteAction(clickDoc.RootElement, captureScreenshotAfter: false);
            return new
            {
                ok = true,
                action = "click_element",
                element_number = target.ElementNumber,
                name = target.Name,
                control_type = target.ControlType,
                coordinate = target.Center0To1000,
                click = clickRes,
            };
        }

        return WinCuaEngine.ExecuteAction(args, captureScreenshotAfter: false);
    }

    private static object ExecuteAppsList()
    {
        var list = new List<object>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (p.MainWindowHandle != IntPtr.Zero)
                    {
                        list.Add(new { pid = p.Id, name = p.ProcessName, title = p.MainWindowTitle });
                    }
                }
                catch { }
            }
        }
        return new { count = list.Count, windows = list };
    }

    private static object ExecuteAppsLaunch(JsonElement args)
    {
        string target = GetStr(args, "target");
        string procArgs = GetOptStr(args, "args", "")!;
        var p = Process.Start(new ProcessStartInfo(target, procArgs) { UseShellExecute = true });
        return new { launched = true, target, pid = p?.Id };
    }

    private static string GetStr(JsonElement el, string name)
    {
        if (el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
        {
            return v.GetString()!;
        }
        throw new ArgumentException("Missing string parameter: " + name);
    }

    private static string? GetOptStr(JsonElement el, string name, string? fallback) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : fallback;

    private static int GetInt(JsonElement el, string name, int fallback) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : fallback;

    private void SetStatus(string status, string? vmName, string? error)
    {
        Status = status;
        ConnectedVmName = vmName;
        LastError = error;
        TraceDiag($"Status={status} vm={vmName ?? "-"} err={error ?? "-"}");
        OnStatusChanged?.Invoke();
    }

    private void TraceDiag(string msg)
    {
        try
        {
            string path = Path.Combine(_dataDir, "node-status.log");
            if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024)
            {
                File.WriteAllText(path, "");
            }
            File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}{Environment.NewLine}");
        }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }
}
