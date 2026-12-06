using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseDesktop;

public enum PermissionLevel
{
    Off = 0,
    ReadOnly = 1,
    ReadAndInteract = 2,
}

public enum CapabilityDomain
{
    Files,
    Exec,
    DesktopCua,
    Connectors,
}

/// <summary>
/// Persistent application settings stored in %LocalAppData%\MuseDesktop\settings.json.
/// </summary>
public sealed class AppSettings
{
    private static readonly object SyncLock = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public int BridgePort { get; set; } = 8765;
    public string ActiveProfile { get; set; } = "Default";
    public List<string> Profiles { get; set; } = new() { "Default", "Work" };
    public string ActiveSite { get; set; } = "https://muse.ai";
    public bool CloseToTray { get; set; } = true;

    private const uint DefaultQuickChatModifiers = 0x0002 | 0x0004; // MOD_CONTROL | MOD_SHIFT
    private const uint DefaultQuickChatVirtualKey = 0x20;            // VK_SPACE

    /// <summary>v3.0 storage of the Quick Chat hotkey; kept in step with <see cref="Hotkeys"/> for older builds.</summary>
    public uint QuickChatModifiers { get; set; } = DefaultQuickChatModifiers;
    public uint QuickChatVirtualKey { get; set; } = DefaultQuickChatVirtualKey;

    /// <summary>
    /// Action id (see <see cref="HotkeyCatalog"/>) → shortcut text such as "Ctrl+Shift+Space";
    /// an empty string disables the action. Null until first normalized.
    /// </summary>
    public Dictionary<string, string>? Hotkeys { get; set; }

    public string GetHotkey(string actionId) =>
        Hotkeys is not null && Hotkeys.TryGetValue(actionId, out var text)
            ? text
            : HotkeyCatalog.Find(actionId)?.DefaultBinding ?? "";

    public PermissionLevel FilesPermission { get; set; } = PermissionLevel.ReadAndInteract;
    public PermissionLevel ExecPermission { get; set; } = PermissionLevel.ReadAndInteract;
    public PermissionLevel DesktopCuaPermission { get; set; } = PermissionLevel.ReadAndInteract;
    public PermissionLevel ConnectorsPermission { get; set; } = PermissionLevel.ReadAndInteract;

    public bool RequireHumanApproval { get; set; } = true;

    /// <summary>Lets the device node run system.serve (read-only previews on 127.0.0.1).</summary>
    public bool SystemServeEnabled { get; set; } = true;

    /// <summary>Remembered "always allow / always deny" answers for device commands (see <see cref="MuseDesktop.CommandRules"/>).</summary>
    public List<CommandRule> CommandRules { get; set; } = new();
    public bool WorkspaceScopeEnabled { get; set; } = false;
    public string WorkspaceRootPath { get; set; } =
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    public string CuaApiBaseUrl { get; set; } = "https://api.meta.ai/v1";
    public string CuaApiKey { get; set; } = "";
    public string CuaModel { get; set; } = "muse-spark-1.3";

    public string MuseLoginEmail { get; set; } = "";
    public string OtpHelperBaseUrl { get; set; } = "";

    public PermissionLevel GetLevel(CapabilityDomain domain) => domain switch
    {
        CapabilityDomain.Files => FilesPermission,
        CapabilityDomain.Exec => ExecPermission,
        CapabilityDomain.DesktopCua => DesktopCuaPermission,
        CapabilityDomain.Connectors => ConnectorsPermission,
        _ => PermissionLevel.Off,
    };

    public void SetLevel(CapabilityDomain domain, PermissionLevel level)
    {
        switch (domain)
        {
            case CapabilityDomain.Files: FilesPermission = level; break;
            case CapabilityDomain.Exec: ExecPermission = level; break;
            case CapabilityDomain.DesktopCua: DesktopCuaPermission = level; break;
            case CapabilityDomain.Connectors: ConnectorsPermission = level; break;
        }
    }

    public static string GetSettingsPath(string dataDir) => Path.Combine(dataDir, "settings.json");

    public static AppSettings Load(string dataDir)
    {
        lock (SyncLock)
        {
            var path = GetSettingsPath(dataDir);
            try
            {
                if (File.Exists(path))
                {
                    var json = File.ReadAllText(path);
                    var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                    if (loaded is not null)
                    {
                        loaded.Normalize();
                        return loaded;
                    }
                }
            }
            catch { }

            var fresh = new AppSettings();
            fresh.Normalize();
            return fresh;
        }
    }

    public void Save(string dataDir)
    {
        lock (SyncLock)
        {
            Normalize();
            Directory.CreateDirectory(dataDir);
            var json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(GetSettingsPath(dataDir), json);
        }
    }

    public void Normalize()
    {
        if (BridgePort is < 1024 or > 65535) BridgePort = 8765;
        if (Profiles is null || Profiles.Count == 0) Profiles = new List<string> { "Default", "Work" };
        if (string.IsNullOrWhiteSpace(ActiveProfile) || !Profiles.Contains(ActiveProfile))
        {
            ActiveProfile = Profiles[0];
        }
        if (string.IsNullOrWhiteSpace(ActiveSite)) ActiveSite = "https://muse.ai";
        if (string.IsNullOrWhiteSpace(WorkspaceRootPath))
        {
            WorkspaceRootPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }
        if (string.IsNullOrWhiteSpace(CuaApiBaseUrl)) CuaApiBaseUrl = "https://api.meta.ai/v1";
        if (string.IsNullOrWhiteSpace(CuaModel)) CuaModel = "muse-spark-1.3";
        MuseLoginEmail ??= "";
        OtpHelperBaseUrl ??= "";
        CommandRules ??= new List<CommandRule>();
        CommandRules.RemoveAll(r => r is null || string.IsNullOrWhiteSpace(r.Command));
        NormalizeHotkeys();
    }

    private void NormalizeHotkeys()
    {
        bool firstRun = Hotkeys is null;
        Hotkeys ??= new Dictionary<string, string>();

        // v3.0 settings stored only the Quick Chat chord, as raw RegisterHotKey values.
        if (firstRun &&
            (QuickChatModifiers != DefaultQuickChatModifiers || QuickChatVirtualKey != DefaultQuickChatVirtualKey))
        {
            var legacy = HotkeyChord.FromNative(QuickChatModifiers, QuickChatVirtualKey);
            if (!legacy.IsEmpty) Hotkeys[HotkeyCatalog.QuickChat] = legacy.ToString();
        }

        foreach (var action in HotkeyCatalog.Actions)
        {
            if (!Hotkeys.TryGetValue(action.Id, out var text) || text is null)
            {
                Hotkeys[action.Id] = action.DefaultBinding;
            }
        }

        if (HotkeyParser.TryParse(Hotkeys[HotkeyCatalog.QuickChat], out var quick) && !quick.IsEmpty)
        {
            QuickChatModifiers = quick.NativeModifiers;
            QuickChatVirtualKey = quick.VirtualKey;
        }
    }
}
