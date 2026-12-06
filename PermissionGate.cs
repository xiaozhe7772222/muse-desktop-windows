using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace MuseDesktop;

public enum ApprovalDecision
{
    Deny = 0,
    AllowOnce = 1,
    AllowSession = 2,

    /// <summary>Allow and remember (device commands only; saved as a <see cref="CommandRule"/>).</summary>
    AlwaysAllow = 3,

    /// <summary>Deny and remember (device commands only; saved as a <see cref="CommandRule"/>).</summary>
    AlwaysDeny = 4,
}

/// <param name="OfferPersistentRule">Show "remember my choice" so the answer becomes a saved rule.</param>
/// <param name="RuleTarget">What a remembered answer applies to, e.g. "system.run · git.exe".</param>
public sealed record ApprovalRequest(
    CapabilityDomain Domain,
    string Endpoint,
    string CategoryKey,
    string Summary,
    string Details,
    bool OfferPersistentRule = false,
    string? RuleTarget = null);

public sealed class PermissionDeniedException : Exception
{
    public int StatusCode { get; }
    public PermissionDeniedException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}

/// <summary>
/// Enforces Meta Muse-style 3-tier permissions (Off / ReadOnly / ReadAndInteract),
/// Workspace folder sandboxing, and Human-in-the-Loop approval prompts.
/// </summary>
public sealed class PermissionGate
{
    private readonly object _lock = new();
    private readonly HashSet<string> _sessionApprovedCategories = new(StringComparer.OrdinalIgnoreCase);

    public void ClearSessionApprovals()
    {
        lock (_lock)
        {
            _sessionApprovedCategories.Clear();
        }
    }

    public bool IsCategoryApprovedForSession(string categoryKey)
    {
        lock (_lock)
        {
            return _sessionApprovedCategories.Contains(categoryKey);
        }
    }

    /// <summary>Skips further prompts for this category until the app restarts or approvals are cleared.</summary>
    public void ApproveForSession(string categoryKey)
    {
        lock (_lock)
        {
            _sessionApprovedCategories.Add(categoryKey);
        }
    }

    public IReadOnlyCollection<string> GetSessionApprovedCategories()
    {
        lock (_lock)
        {
            return new List<string>(_sessionApprovedCategories);
        }
    }

    public void CheckEndpoint(
        AppSettings settings,
        string path,
        JsonElement? requestBody,
        Func<ApprovalRequest, ApprovalDecision>? promptUi)
    {
        if (IsMetadataEndpoint(path))
        {
            return;
        }

        var (domain, isWriteOrInteract, isHighRisk, categoryKey, humanDesc) = Classify(path, requestBody);
        var level = settings.GetLevel(domain);

        if (level == PermissionLevel.Off)
        {
            throw new PermissionDeniedException(403,
                $"{domain} capability is turned Off in Muse Desktop permissions.");
        }

        if (level == PermissionLevel.ReadOnly && isWriteOrInteract)
        {
            throw new PermissionDeniedException(403,
                $"{domain} capability is set to Read-Only (blocked {path}).");
        }

        if (isHighRisk && settings.RequireHumanApproval)
        {
            if (IsCategoryApprovedForSession(categoryKey))
            {
                return;
            }

            if (promptUi is null)
            {
                throw new PermissionDeniedException(403,
                    $"High-risk action '{path}' requires human approval on desktop.");
            }

            string details = FormatDetails(path, requestBody);
            var req = new ApprovalRequest(domain, path, categoryKey, humanDesc, details);
            var decision = promptUi(req);
            if (decision is ApprovalDecision.Deny or ApprovalDecision.AlwaysDeny)
            {
                throw new PermissionDeniedException(403,
                    "Action denied by user on Windows desktop.");
            }

            // Bridge endpoints have no saved rules; a remembered allow lasts for the session.
            if (decision is ApprovalDecision.AllowSession or ApprovalDecision.AlwaysAllow)
            {
                ApproveForSession(categoryKey);
            }
        }
    }

    public static void ValidateFilePath(AppSettings settings, string candidatePath)
    {
        if (!settings.WorkspaceScopeEnabled)
        {
            return;
        }

        string rootFull;
        string targetFull;
        try
        {
            rootFull = Path.GetFullPath(settings.WorkspaceRootPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            targetFull = Path.GetFullPath(candidatePath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex)
        {
            throw new PermissionDeniedException(403, "Invalid file path: " + ex.Message);
        }

        bool isExactRoot = targetFull.Equals(rootFull, StringComparison.OrdinalIgnoreCase);
        bool isInsideRoot = targetFull.StartsWith(
            rootFull + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

        if (!isExactRoot && !isInsideRoot)
        {
            throw new PermissionDeniedException(403,
                $"Path '{targetFull}' is outside the allowed Workspace folder ('{rootFull}').");
        }
    }

    private static bool IsMetadataEndpoint(string path) => path is
        "/health" or "/info" or "/log" or "/permissions";

    private static (CapabilityDomain Domain, bool IsWriteOrInteract, bool IsHighRisk, string CategoryKey, string Description)
        Classify(string path, JsonElement? body)
    {
        switch (path)
        {
            // Files — Read
            case "/files/list":
            case "/files/stat":
            case "/files/search":
            case "/files/read-text":
            case "/files/read-base64":
            case "/files/hash":
                return (CapabilityDomain.Files, false, false, "files:read", "Read local files");

            // Files — Write / Open
            case "/files/write-text":
            case "/files/write-base64":
            case "/files/mkdir":
            case "/files/copy":
            case "/files/move":
            case "/files/zip":
            case "/files/unzip":
            case "/files/open":
            case "/files/reveal":
                return (CapabilityDomain.Files, true, false, "files:write", "Modify or open local files");

            // Files — High-Risk Delete
            case "/files/trash":
                return (CapabilityDomain.Files, true, true, "files:trash", "Move file/folder to Recycle Bin");
            case "/files/delete":
                return (CapabilityDomain.Files, true, true, "files:delete", "Permanently delete file/folder");

            // Exec & Processes
            case "/apps/list":
                return (CapabilityDomain.Exec, false, false, "apps:list", "List running windows");
            case "/apps/launch":
            case "/apps/focus":
            case "/apps/close":
                return (CapabilityDomain.Exec, true, false, "apps:manage", "Manage application windows");
            case "/apps/kill":
                return (CapabilityDomain.Exec, true, true, "apps:kill", "Force-kill a running process");
            case "/exec/run":
                return (CapabilityDomain.Exec, true, true, "exec:run", "Execute a local program");
            case "/exec/powershell":
                return (CapabilityDomain.Exec, true, true, "exec:powershell", "Execute a PowerShell script");

            // Desktop CUA & UI Automation — Read
            case "/screen/screenshot":
            case "/ui/windows":
            case "/ui/tree":
            case "/cua/screen-info":
                return (CapabilityDomain.DesktopCua, false, false, "cua:read", "Inspect screen or UI tree");

            // Desktop CUA — Single action (screenshot is read-only)
            case "/cua/action":
                if (body is { ValueKind: JsonValueKind.Object } obj &&
                    obj.TryGetProperty("action", out var act) &&
                    act.ValueKind == JsonValueKind.String &&
                    string.Equals(act.GetString(), "screenshot", StringComparison.OrdinalIgnoreCase))
                {
                    return (CapabilityDomain.DesktopCua, false, false, "cua:read", "Capture desktop screenshot");
                }
                return (CapabilityDomain.DesktopCua, true, false, "cua:interact", "Simulate mouse/keyboard input");

            case "/cua/batch":
            case "/ui/click":
            case "/ui/set-text":
            case "/ui/type":
            case "/ui/key":
                return (CapabilityDomain.DesktopCua, true, false, "cua:interact", "Simulate GUI/CUA interaction");

            case "/cua/agent-run":
                return (CapabilityDomain.DesktopCua, true, true, "cua:agent-run",
                    "Run autonomous Muse Spark WinCUA Look-Act-Look desktop loop");

            // Connectors (DaVinci Resolve / Adobe Express)
            case "/resolve/detect":
            case "/express/detect":
            case "/express/window-info":
                return (CapabilityDomain.Connectors, false, false, "connectors:read", "Inspect Resolve / Express status");

            case "/resolve/launch":
            case "/resolve/python":
            case "/resolve/queue-script":
            case "/express/launch":
            case "/express/eval":
                return (CapabilityDomain.Connectors, true, false, "connectors:interact",
                    "Drive DaVinci Resolve or Adobe Express");

            default:
                return (CapabilityDomain.Exec, true, false, "unknown", "Invoke bridge endpoint");
        }
    }

    private static string FormatDetails(string path, JsonElement? body)
    {
        if (body is null || body.Value.ValueKind == JsonValueKind.Undefined)
        {
            return $"Endpoint: {path}\n(no JSON payload)";
        }

        try
        {
            string pretty = JsonSerializer.Serialize(body.Value, new JsonSerializerOptions { WriteIndented = true });
            if (pretty.Length > 1500) pretty = pretty[..1500] + "\n...[truncated]";
            return $"Endpoint: {path}\n\nPayload:\n{pretty}";
        }
        catch
        {
            return $"Endpoint: {path}";
        }
    }
}
