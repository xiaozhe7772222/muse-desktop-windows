using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MuseDesktop;

/// <summary>
/// Muse Desktop for Windows v3.0 (win-x64):
/// Windows 11 dark-themed WebView2 host for muse.ai &amp; meta.ai with multi-profile
/// isolation, global Quick-Access hotkey and in-app shortcuts (all rebindable, see
/// <see cref="HotkeyCatalog"/>), 3-tier Permission Gate,
/// Human-in-the-Loop approval prompts, Muse Bridge, and WinCUA.
/// </summary>
public sealed class MainForm : Form
{
    private const string MuseUrl = "https://muse.ai";
    private const string MetaAiUrl = "https://www.meta.ai";

    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_QUICK_CHAT_ID = 1001;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly string _dataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MuseDesktop");

    private string SettingsWindowPath => Path.Combine(_dataDir, "window.json");

    private AppSettings _settings;
    private readonly PermissionGate _gate = new();
    private readonly SessionTokenVault _vault;
    private readonly WindowsNodeHost _nodeHost;
    private CancellationTokenSource? _autoLoginCts;

    private WebView2 _web = new() { Dock = DockStyle.Fill };
    private CoreWebView2Environment? _webEnv;
    private string? _webEnvProfile;

    private BridgeServer? _bridge;
    private string? _lastBridgeError;
    private NotifyIcon? _tray;
    private ExpressForm? _expressForm;
    private QuickChatForm? _quickChatForm;
    private bool _reallyExit;

    private ModernButton _btnBack = null!;
    private ModernButton _btnForward = null!;
    private ModernButton _btnSiteToggle = null!;
    private Label _urlLabel = null!;
    private ModernButton _sitePill = null!;
    private ModernButton _autoLoginBtn = null!;
    private ModernButton _profileBtn = null!;
    private ModernButton _bridgePill = null!;
    private ToolStripMenuItem? _trayPauseItem;
    private ToolStripMenuItem? _trayQuickItem;

    private readonly ToolTip _tips = new();
    private readonly List<(Control Target, string Label, string ActionId)> _hotkeyHints = new();
    private readonly Dictionary<Keys, string> _shortcutMap = new();
    private HotkeyChord _registeredQuickChat = HotkeyChord.None;

    public MainForm()
    {
        Directory.CreateDirectory(_dataDir);
        _settings = AppSettings.Load(_dataDir);

        // Muse is the product, and the device node signs in through muse.ai: every start opens
        // https://muse.ai. meta.ai stays one click away (site pill / shortcut) for the current session.
        if (!_settings.ActiveSite.StartsWith(MuseUrl, StringComparison.OrdinalIgnoreCase))
        {
            _settings.ActiveSite = MuseUrl;
            _settings.Save(_dataDir);
        }
        _vault = new SessionTokenVault(_dataDir);
        _vault.LoadForProfile(_settings.ActiveProfile);
        _nodeHost = new WindowsNodeHost(_dataDir, _settings, _gate, PromptHumanApproval, new WindowsNodeHostOptions
        {
            // Reconnects pick up whatever token or direct VM lease the signed-in WebView2 session holds by then.
            TokenProvider = () => _vault.GetAbraToken(),
            DirectLeaseProvider = () => _vault.GetDirectLease(),
            Notify = ShowNodeNotification,
        });
        _nodeHost.OnStatusChanged += () => { if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(UpdateBridgePill)); };
        void OnCredentialsCaptured()
        {
            if (IsHandleCreated && !IsDisposed)
            {
                BeginInvoke(new Action(() =>
                {
                    UpdateBridgePill();
                    if (_vault.HasAnyCredentials && _nodeHost.Status is "Disconnected" or "Error")
                    {
                        _ = Task.Run(() => _nodeHost.StartAsync(_vault.GetAbraToken()));
                    }
                }));
            }
        }
        _vault.TokenCaptured += _ => OnCredentialsCaptured();
        _vault.LeaseCaptured += _ => OnCredentialsCaptured();

        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;

        Text = "Muse";
        Width = 1280;
        Height = 840;
        MinimumSize = new Size(560, 420);

        DwmHelper.ApplyDarkTheme(this);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        Controls.Add(_web);
        BuildModernShell();
        ResumeLayout(false);
        PerformLayout();
        StartBridge();
        SetupTray();
        RestoreSavedBounds();
        RebuildShortcutMap();
        UpdateHotkeyHints();

        Load += OnLoad;
        FormClosing += OnClosing;
    }

    // ---------- Modern Windows 11 Shell ----------

    private void BuildModernShell()
    {
        var iconFont = DwmHelper.CreateIconFont(14f);
        var tips = _tips;

        // Buttons tied to a rebindable action show its current shortcut in the tooltip (UpdateHotkeyHints).
        ModernButton SideButton(string glyph, string tip, Action onClick, string? actionId = null)
        {
            var btn = new ModernButton
            {
                Text = glyph,
                Size = new Size(42, 42),
                Font = iconFont,
                CornerRadius = 10,
                ForeColor = ThemeColors.TextMuted,
            };
            tips.SetToolTip(btn, tip);
            if (actionId is not null) _hotkeyHints.Add((btn, tip, actionId));
            btn.Click += (_, _) => onClick();
            return btn;
        }

        // Left Sidebar (54px)
        var sidebar = new Panel
        {
            Dock = DockStyle.Left,
            Width = 54,
            BackColor = ThemeColors.BgSidebar,
        };
        var divider = new Panel
        {
            Dock = DockStyle.Right,
            Width = 1,
            BackColor = ThemeColors.BorderSubtle,
        };
        sidebar.Controls.Add(divider);

        var topGroup = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 400,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(6, 10, 5, 0),
            BackColor = Color.Transparent,
        };

        _btnBack = SideButton("\uE72B", "后退", () => { if (_web.CanGoBack) _web.GoBack(); }, HotkeyCatalog.GoBack);
        _btnForward = SideButton("\uE72A", "前进", () => { if (_web.CanGoForward) _web.GoForward(); }, HotkeyCatalog.GoForward);
        var btnReload = SideButton("\uE72C", "刷新", () => _web.Reload(), HotkeyCatalog.Reload);
        var btnHome = SideButton("\uE80F", "回到主页", () => NavigateToActiveSite(), HotkeyCatalog.GoHome);
        _btnSiteToggle = SideButton("\uE8AB", "切换 muse.ai ↔ meta.ai", () => ToggleSite(), HotkeyCatalog.ToggleSite);
        var btnClip = SideButton("\uE77F", "剪贴板存为文本附件", () => SaveClipboardAsClip(), HotkeyCatalog.SaveClip);
        var btnQuick = SideButton("\uE8A7", "呼出全局悬浮窗", () => _ = ShowQuickChatAsync(), HotkeyCatalog.QuickChat);
        var btnLocalTask = SideButton("\uE756", "在本机目录执行 Muse 任务 (Track 8)", () => OpenLocalTaskDialog());

        foreach (var b in new[] { _btnBack, _btnForward, btnReload, btnHome, _btnSiteToggle, btnClip, btnQuick, btnLocalTask })
        {
            b.Margin = new Padding(0, 0, 0, 6);
            topGroup.Controls.Add(b);
        }

        var bottomGroup = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 106,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(6, 4, 5, 8),
            BackColor = Color.Transparent,
        };

        var btnExpress = SideButton("\uE8B9", "打开 Adobe Express 窗口", () => ShowExpressWindow());
        var btnSettings = SideButton("\uE713", "设置、权限与 WinCUA", () => OpenSettingsDialog(0), HotkeyCatalog.OpenSettings);
        btnExpress.Margin = new Padding(0, 0, 0, 6);
        bottomGroup.Controls.Add(btnExpress);
        bottomGroup.Controls.Add(btnSettings);

        sidebar.Controls.Add(topGroup);
        sidebar.Controls.Add(bottomGroup);

        // Top Header Bar (44px)
        var topBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 44,
            BackColor = ThemeColors.BgSidebar,
        };
        var topDivider = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 1,
            BackColor = ThemeColors.BorderSubtle,
        };
        topBar.Controls.Add(topDivider);

        var brand = new Label
        {
            Text = "MUSE",
            Location = new Point(12, 12),
            AutoSize = true,
            ForeColor = ThemeColors.Accent,
            Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
        };
        topBar.Controls.Add(brand);

        _sitePill = new ModernButton
        {
            Text = IsMetaSite() ? "meta.ai" : "muse.ai",
            Location = new Point(68, 7),
            Size = new Size(80, 28),
            CornerRadius = 7,
            NormalBackColor = ThemeColors.BgSurface,
            HoverBackColor = ThemeColors.BgElevated,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            ForeColor = ThemeColors.TextPrimary,
        };
        tips.SetToolTip(_sitePill, "点击切换 muse.ai ↔ meta.ai");
        _hotkeyHints.Add((_sitePill, "点击切换 muse.ai ↔ meta.ai", HotkeyCatalog.ToggleSite));
        _sitePill.Click += (_, _) => ToggleSite();
        topBar.Controls.Add(_sitePill);

        var urlBox = new Panel
        {
            Location = new Point(156, 7),
            Height = 28,
            BackColor = ThemeColors.BgSurface,
        };
        _urlLabel = new Label
        {
            Location = new Point(10, 5),
            AutoSize = false,
            UseMnemonic = false,
            ForeColor = ThemeColors.TextMuted,
            Font = new Font("Segoe UI", 9f),
            Text = _settings.ActiveSite,
        };
        urlBox.Controls.Add(_urlLabel);
        topBar.Controls.Add(urlBox);

        _autoLoginBtn = new ModernButton
        {
            Text = "一键登录",
            Size = new Size(86, 28),
            CornerRadius = 7,
            NormalBackColor = Color.FromArgb(24, 52, 92),
            HoverBackColor = ThemeColors.Accent,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            ForeColor = ThemeColors.TextPrimary,
        };
        tips.SetToolTip(_autoLoginBtn, "使用配置的邮箱与验证码接口自动登录 muse.ai");
        _autoLoginBtn.Click += async (_, _) => await HandleAutoLoginClickAsync();
        topBar.Controls.Add(_autoLoginBtn);

        _profileBtn = new ModernButton
        {
            Text = _settings.ActiveProfile,
            Size = new Size(92, 28),
            CornerRadius = 7,
            NormalBackColor = ThemeColors.BgSurface,
            HoverBackColor = ThemeColors.BgElevated,
            Font = new Font("Segoe UI", 8.5f),
            ForeColor = ThemeColors.TextPrimary,
        };
        tips.SetToolTip(_profileBtn, "切换或管理多账号 Profile");
        _profileBtn.Click += (_, _) => OpenSettingsDialog(1);
        topBar.Controls.Add(_profileBtn);

        _bridgePill = new ModernButton
        {
            Text = "● Bridge",
            Size = new Size(134, 28),
            CornerRadius = 7,
            NormalBackColor = ThemeColors.BgSurface,
            HoverBackColor = ThemeColors.BgElevated,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
        };
        tips.SetToolTip(_bridgePill, "查看 Bridge 端口、Token 与 WinCUA 控制台");
        _bridgePill.Click += (_, _) => OpenSettingsDialog(2);
        topBar.Controls.Add(_bridgePill);

        topBar.Resize += (_, _) =>
        {
            int rightMargin = 12;
            _bridgePill.Location = new Point(topBar.Width - _bridgePill.Width - rightMargin, 7);
            _profileBtn.Location = new Point(_bridgePill.Left - _profileBtn.Width - 8, 7);
            _autoLoginBtn.Location = new Point(_profileBtn.Left - _autoLoginBtn.Width - 8, 7);
            urlBox.Width = Math.Max(100, _autoLoginBtn.Left - urlBox.Left - 8);
            _urlLabel.Width = Math.Max(80, urlBox.Width - 20);
        };

        Controls.Add(topBar);
        Controls.Add(sidebar);
        UpdateNavState();
        UpdateBridgePill();
    }

    private bool IsMetaSite() =>
        _settings.ActiveSite.Contains("meta.ai", StringComparison.OrdinalIgnoreCase);

    private void OpenLocalTaskDialog()
    {
        using var dlg = new LocalTaskForm(_settings, _dataDir, _vault, _nodeHost);
        dlg.ShowDialog(this);
    }

    private void ToggleSite()
    {
        _settings.ActiveSite = IsMetaSite() ? MuseUrl : MetaAiUrl;
        _settings.Save(_dataDir);
        _sitePill.Text = IsMetaSite() ? "meta.ai" : "muse.ai";
        NavigateToActiveSite();
    }

    private void NavigateToActiveSite()
    {
        if (_web.CoreWebView2 is not null)
        {
            _web.Source = new Uri(_settings.ActiveSite);
        }
    }

    private void UpdateNavState()
    {
        if (_btnBack is null) return;
        _btnBack.Enabled = _web.CanGoBack;
        _btnForward.Enabled = _web.CanGoForward;
        try { _urlLabel.Text = _web.Source?.ToString() ?? _settings.ActiveSite; } catch { }
    }

    private void UpdateBridgePill()
    {
        if (_bridgePill is null) return;
        int port = _bridge?.Port ?? _settings.BridgePort;
        if (_bridge is null || !_bridge.Running)
        {
            _bridgePill.Text = $"⚠ :{port} 冲突";
            _bridgePill.ForeColor = ThemeColors.Danger;
        }
        else if (_bridge.Paused)
        {
            _bridgePill.Text = $"⏸ :{port} 已暂停";
            _bridgePill.ForeColor = ThemeColors.Warning;
        }
        else
        {
            _bridgePill.Text = $"● Bridge :{port}";
            _bridgePill.ForeColor = ThemeColors.Success;
        }
        UpdateTrayText();
    }

    // ---------- WebView2 & Multi-Profile ----------

    private async void OnLoad(object? sender, EventArgs e)
    {
        await InitializeWebViewForProfileAsync(_settings.ActiveProfile);
        if (_vault.HasAnyCredentials && _nodeHost.Status is "Disconnected" or "Error")
        {
            _ = Task.Run(() => _nodeHost.StartAsync(_vault.GetAbraToken()));
        }
    }

    private async Task<(CoreWebView2Environment Env, string Profile, string SiteUrl)> GetOrCreateEnvAsync()
    {
        string profile = _settings.ActiveProfile;
        if (_webEnv is not null &&
            string.Equals(_webEnvProfile, profile, StringComparison.OrdinalIgnoreCase))
        {
            return (_webEnv, profile, _settings.ActiveSite);
        }

        string profilesRoot = Path.Combine(_dataDir, "Profiles");
        string profileFolder = Path.Combine(profilesRoot, SanitizeProfileFolder(profile));
        string legacyFolder = Path.Combine(_dataDir, "WebView2");

        // Migrate existing v2 login cookies into Profiles\Default automatically.
        if (profile.Equals("Default", StringComparison.OrdinalIgnoreCase) &&
            !Directory.Exists(profileFolder) &&
            Directory.Exists(legacyFolder))
        {
            Directory.CreateDirectory(profilesRoot);
            try { Directory.Move(legacyFolder, profileFolder); }
            catch { Directory.CreateDirectory(profileFolder); }
        }
        else
        {
            Directory.CreateDirectory(profileFolder);
        }

        _webEnv = await CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: null,
            userDataFolder: profileFolder);
        _webEnvProfile = profile;
        return (_webEnv, profile, _settings.ActiveSite);
    }

    private static string SanitizeProfileFolder(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }
        return string.IsNullOrWhiteSpace(name) ? "Default" : name.Trim();
    }

    private async Task InitializeWebViewForProfileAsync(string profileName)
    {
        try
        {
            if (_web.CoreWebView2 is not null &&
                !string.Equals(_webEnvProfile, profileName, StringComparison.OrdinalIgnoreCase))
            {
                Controls.Remove(_web);
                _web.Dispose();
                _web = new WebView2 { Dock = DockStyle.Fill };
                Controls.Add(_web);
                Controls.SetChildIndex(_web, 0);
                _webEnv = null;
            }

            _vault.LoadForProfile(_settings.ActiveProfile);
            var (env, profile, siteUrl) = await GetOrCreateEnvAsync();
            _profileBtn.Text = profile;
            await _web.EnsureCoreWebView2Async(env);

            var core = _web.CoreWebView2
                ?? throw new InvalidOperationException("CoreWebView2 initialization returned null.");
            core.Settings.AreDevToolsEnabled = false;

            try
            {
                core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += (_, reqArgs) =>
                {
                    try
                    {
                        _vault.TryCaptureNoiseWebSocketUrl(reqArgs.Request.Uri, profile);
                        if (reqArgs.Request.Headers.Contains("Authorization"))
                        {
                            var auth = reqArgs.Request.Headers.GetHeader("Authorization");
                            _vault.TryCaptureAuthorizationHeader(auth, profile);
                        }
                    }
                    catch { }
                };

                // Capture wss://hatch.metaaivm.com/v1/noise?vm_id=...&auth_token=... opened by muse.ai web app
                await core.AddScriptToExecuteOnDocumentCreatedAsync(@"
(() => {
  if (window.__museNoiseWsHooked) return;
  window.__museNoiseWsHooked = true;
  const OrigWS = window.WebSocket;
  if (typeof OrigWS !== 'function') return;
  function WrappedWebSocket(url, protocols) {
    try {
      if (typeof url === 'string' && url.includes('hatch.metaaivm.com/v1/noise')) {
        window.chrome?.webview?.postMessage(JSON.stringify({ __muse_hatch_ws: url }));
      }
    } catch {}
    return protocols !== undefined ? new OrigWS(url, protocols) : new OrigWS(url);
  }
  WrappedWebSocket.prototype = OrigWS.prototype;
  Object.setPrototypeOf(WrappedWebSocket, OrigWS);
  for (const k of ['CONNECTING', 'OPEN', 'CLOSING', 'CLOSED']) {
    if (k in OrigWS) WrappedWebSocket[k] = OrigWS[k];
  }
  window.WebSocket = WrappedWebSocket;
})();");

                core.WebMessageReceived += (_, msgArgs) =>
                {
                    try
                    {
                        if (!QuickChatForm.IsMuseOrMetaOrigin(msgArgs.Source)) return;
                        using var doc = System.Text.Json.JsonDocument.Parse(msgArgs.WebMessageAsJson);
                        string? raw = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.String
                            ? doc.RootElement.GetString()
                            : msgArgs.WebMessageAsJson;
                        if (string.IsNullOrEmpty(raw)) return;
                        using var inner = System.Text.Json.JsonDocument.Parse(raw);
                        if (inner.RootElement.TryGetProperty("__muse_hatch_ws", out var wsUrl) &&
                            wsUrl.ValueKind == System.Text.Json.JsonValueKind.String)
                        {
                            _vault.TryCaptureNoiseWebSocketUrl(wsUrl.GetString(), profile);
                        }
                    }
                    catch { }
                };
            }
            catch { }

            core.PermissionRequested += (_, args) =>
            {
                if (args.PermissionKind == CoreWebView2PermissionKind.Microphone &&
                    QuickChatForm.IsMuseOrMetaOrigin(args.Uri))
                {
                    args.State = CoreWebView2PermissionState.Allow;
                    args.Handled = true;
                }
            };

            core.NewWindowRequested += (_, args) =>
            {
                _ = PopupWebForm.AttachAsync(env, args, QuickChatForm.IsMuseOrMetaOrigin);
            };

            core.NavigationStarting += (_, _) => UpdateNavState();
            core.NavigationCompleted += (_, _) => UpdateNavState();
            core.SourceChanged += (_, _) => UpdateNavState();
            core.HistoryChanged += (_, _) => UpdateNavState();

            _web.Source = new Uri(siteUrl);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "Muse 需要 Microsoft Edge WebView2 Runtime。\n\n详情: " + ex.Message,
                "Muse",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    // ---------- Global Hotkey & Shortcuts ----------

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _registeredQuickChat = HotkeyChord.None;
        if (HotkeyParser.TryParse(_settings.GetHotkey(HotkeyCatalog.QuickChat), out var chord))
        {
            TryRegisterQuickChat(chord, out _);
        }
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        try { UnregisterHotKey(Handle, HOTKEY_QUICK_CHAT_ID); } catch { }
        _registeredQuickChat = HotkeyChord.None;
        base.OnHandleDestroyed(e);
    }

    private bool TryRegisterQuickChat(HotkeyChord chord, out int win32Error)
    {
        win32Error = 0;
        if (chord.IsEmpty) return true;
        if (RegisterHotKey(Handle, HOTKEY_QUICK_CHAT_ID, chord.NativeModifiers | MOD_NOREPEAT, chord.VirtualKey))
        {
            _registeredQuickChat = chord;
            return true;
        }
        win32Error = Marshal.GetLastWin32Error();
        return false;
    }

    /// <summary>
    /// Applies shortcuts edited in Settings. When another program already owns the requested global
    /// combination, the previous global hotkey stays registered and the error text is returned.
    /// </summary>
    private string? TryApplyHotkeys(IReadOnlyDictionary<string, string> bindings)
    {
        bindings.TryGetValue(HotkeyCatalog.QuickChat, out var quickText);
        if (!HotkeyParser.TryParse(quickText, out var newQuick))
        {
            return "无法识别全局快捷键：" + quickText;
        }

        if (IsHandleCreated && !newQuick.Equals(_registeredQuickChat))
        {
            var previous = _registeredQuickChat;
            UnregisterHotKey(Handle, HOTKEY_QUICK_CHAT_ID);
            _registeredQuickChat = HotkeyChord.None;
            if (!TryRegisterQuickChat(newQuick, out int err))
            {
                TryRegisterQuickChat(previous, out _);
                return $"全局快捷键 {newQuick} 注册失败（多半已被其他程序占用，Win32 错误 {err}），请换一个组合。";
            }
        }

        _settings.Hotkeys = new Dictionary<string, string>(bindings);
        RebuildShortcutMap();
        UpdateHotkeyHints();
        return null;
    }

    private void RebuildShortcutMap()
    {
        _shortcutMap.Clear();
        foreach (var action in HotkeyCatalog.Actions)
        {
            if (action.Scope != HotkeyScope.InApp) continue;
            if (HotkeyParser.TryParse(_settings.GetHotkey(action.Id), out var chord) && !chord.IsEmpty && !chord.Win)
            {
                _shortcutMap[chord.KeyData] = action.Id;
            }
        }
    }

    private string DisplayBinding(string actionId) =>
        HotkeyParser.TryParse(_settings.GetHotkey(actionId), out var chord) && !chord.IsEmpty ? chord.ToString() : "";

    private void UpdateHotkeyHints()
    {
        foreach (var (target, label, actionId) in _hotkeyHints)
        {
            string binding = DisplayBinding(actionId);
            _tips.SetToolTip(target, binding.Length == 0 ? label : $"{label} ({binding})");
        }
        if (_trayQuickItem is not null)
        {
            string quick = DisplayBinding(HotkeyCatalog.QuickChat);
            _trayQuickItem.Text = quick.Length == 0 ? "Quick Access 悬浮窗" : $"Quick Access 悬浮窗 ({quick})";
        }
    }

    private bool RunShortcut(string actionId)
    {
        switch (actionId)
        {
            case HotkeyCatalog.GoBack:
                if (_web.CanGoBack) _web.GoBack();
                return true;
            case HotkeyCatalog.GoForward:
                if (_web.CanGoForward) _web.GoForward();
                return true;
            case HotkeyCatalog.GoHome:
                NavigateToActiveSite();
                return true;
            case HotkeyCatalog.Reload:
                _web.Reload();
                return true;
            case HotkeyCatalog.ToggleSite:
                ToggleSite();
                return true;
            case HotkeyCatalog.SaveClip:
                SaveClipboardAsClip();
                return true;
            case HotkeyCatalog.OpenSettings:
                OpenSettingsDialog(0);
                return true;
            case HotkeyCatalog.ZoomIn:
                _web.ZoomFactor = Math.Min(2.5, _web.ZoomFactor + 0.1);
                return true;
            case HotkeyCatalog.ZoomOut:
                _web.ZoomFactor = Math.Max(0.5, _web.ZoomFactor - 0.1);
                return true;
            case HotkeyCatalog.ZoomReset:
                _web.ZoomFactor = 1.0;
                return true;
            default:
                return false;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_QUICK_CHAT_ID)
        {
            _ = ShowQuickChatAsync();
            return;
        }
        base.WndProc(ref m);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        try
        {
            // Exact binding first, then the numeric-keypad twin (Ctrl+NumAdd zooms like Ctrl+Plus).
            if ((_shortcutMap.TryGetValue(keyData, out var actionId) ||
                 _shortcutMap.TryGetValue(HotkeyParser.NormalizeNumpad(keyData), out actionId)) &&
                RunShortcut(actionId))
            {
                return true;
            }
        }
        catch { }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void SaveClipboardAsClip()
    {
        try
        {
            if (!Clipboard.ContainsText())
            {
                MessageBox.Show("剪贴板中没有文本内容。", "Muse", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string text = Clipboard.GetText();
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "Muse Clips");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, $"clip-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(file, text);
            Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + file + "\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("保存剪贴板失败: " + ex.Message, "Muse", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task ShowQuickChatAsync()
    {
        _quickChatForm ??= new QuickChatForm(GetOrCreateEnvAsync, url =>
        {
            ActivateFromExternalInstance();
            if (_web.CoreWebView2 is not null && !string.IsNullOrEmpty(url))
            {
                _web.Source = new Uri(url);
            }
        });
        await _quickChatForm.TogglePopupAsync();
    }

    // ---------- Bridge, Settings & Single-Instance Activation ----------

    private ApprovalDecision PromptHumanApproval(ApprovalRequest req)
    {
        var decision = ApprovalDecision.Deny;
        using var done = new ManualResetEventSlim();
        BeginInvoke(new Action(() =>
        {
            try { decision = ApprovalDialog.ShowPrompt(req); }
            finally { done.Set(); }
        }));
        done.Wait(TimeSpan.FromSeconds(65));
        return decision;
    }

    private void StartBridge()
    {
        _lastBridgeError = null;
        try
        {
            _bridge?.Dispose();
            _bridge = new BridgeServer(_dataDir, _settings, _gate, PromptHumanApproval);
            BridgeServer.UiThreadInvoke = action => BeginInvoke(action);
            _bridge.Start();
            if (!_bridge.Running)
            {
                _lastBridgeError = _bridge.LastError;
            }

            BridgeApps.ExpressOpenWindow = () => BeginInvoke(new Action(ShowExpressWindow));
            BridgeApps.ExpressEvalJs = script =>
            {
                var tcs = new TaskCompletionSource<string>();
                BeginInvoke(new Action(async () =>
                {
                    try
                    {
                        ShowExpressWindow();
                        tcs.TrySetResult(await _expressForm!.EvalAsync(script));
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetResult("{\"error\":" + JsonSerializer.Serialize(ex.Message) + "}");
                    }
                }));
                return tcs.Task;
            };
            BridgeApps.ExpressWindowInfo = () =>
                _expressForm?.Info() ?? new { ready = false, note = "express window not opened yet" };
        }
        catch (Exception ex)
        {
            _lastBridgeError = ex.Message;
        }
        UpdateBridgePill();
    }

    private void OpenSettingsDialog(int initialTab)
    {
        using var dlg = new SettingsForm(
            _dataDir,
            _settings,
            _gate,
            _bridge,
            _vault,
            _nodeHost,
            _lastBridgeError,
            (portChanged, profileChanged) =>
            {
                if (portChanged)
                {
                    StartBridge();
                }
                if (profileChanged)
                {
                    _ = InitializeWebViewForProfileAsync(_settings.ActiveProfile);
                }
                UpdateBridgePill();
            },
            initialTab,
            tryApplyHotkeys: TryApplyHotkeys);
        dlg.ShowDialog(this);
        UpdateBridgePill();
    }

    private async Task HandleAutoLoginClickAsync()
    {
        if (_autoLoginCts is not null)
        {
            _autoLoginCts.Cancel();
            return;
        }
        if (_web.CoreWebView2 is null)
        {
            MessageBox.Show("浏览器内核尚未初始化，请稍候再试。", "Muse", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (string.IsNullOrWhiteSpace(_settings.MuseLoginEmail))
        {
            string? entered = PromptEmailAddress();
            if (string.IsNullOrWhiteSpace(entered)) return;
            _settings.MuseLoginEmail = entered.Trim();
            _settings.Save(_dataDir);
        }

        if (string.IsNullOrWhiteSpace(_settings.OtpHelperBaseUrl))
        {
            MessageBox.Show(
                "请先在「设置 → 会话与桌面」中配置自动登录验证码接口 URL（OtpHelperBaseUrl）。",
                "Muse",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            OpenSettingsDialog(1);
            return;
        }

        _autoLoginCts = new CancellationTokenSource();
        _autoLoginBtn.Text = "登录中...";
        try
        {
            await AutoLoginController.RunWebViewAutoLoginAsync(
                _web.CoreWebView2,
                _settings.MuseLoginEmail,
                _settings.OtpHelperBaseUrl,
                status =>
                {
                    if (!IsDisposed)
                    {
                        BeginInvoke(new Action(() => _urlLabel.Text = status));
                    }
                },
                _autoLoginCts.Token);
        }
        catch (OperationCanceledException)
        {
            _urlLabel.Text = "已取消自动登录";
        }
        catch (Exception ex)
        {
            MessageBox.Show("自动登录失败: " + ex.Message, "Muse", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _autoLoginCts?.Dispose();
            _autoLoginCts = null;
            _autoLoginBtn.Text = "一键登录";
        }
    }

    private string? PromptEmailAddress()
    {
        using var prompt = new Form
        {
            Text = "设置 Muse 自动登录邮箱",
            Width = 440,
            Height = 190,
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
        };
        DwmHelper.ApplyDarkTheme(prompt);
        var lbl = new Label
        {
            Text = "输入你的 Muse 登录邮箱（例如 name@example.com）：",
            Location = new Point(18, 18),
            AutoSize = true,
            ForeColor = ThemeColors.TextPrimary,
        };
        var txt = new TextBox
        {
            Location = new Point(18, 46),
            Width = 386,
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            Text = _settings.MuseLoginEmail,
        };
        var ok = new ModernButton
        {
            Text = "保存并开始登录",
            Location = new Point(264, 92),
            Size = new Size(140, 32),
            CornerRadius = 7,
            NormalBackColor = ThemeColors.Accent,
            HoverBackColor = ThemeColors.AccentHover,
            ForeColor = Color.White,
        };
        string? result = null;
        ok.Click += (_, _) =>
        {
            result = txt.Text;
            prompt.DialogResult = DialogResult.OK;
            prompt.Close();
        };
        prompt.Controls.AddRange(new Control[] { lbl, txt, ok });
        return prompt.ShowDialog(this) == DialogResult.OK ? result : null;
    }

    private void ShowExpressWindow()
    {
        _expressForm ??= new ExpressForm(_dataDir);
        if (!_expressForm.Visible) _expressForm.Show();
        _expressForm.Activate();
    }

    /// <summary>Quits for real (not to the tray) when another process asks, e.g. the installer updating Muse.</summary>
    public void ExitFromExternalInstance()
    {
        if (IsDisposed) return;
        BeginInvoke(new Action(() =>
        {
            _reallyExit = true;
            // Close Settings / approval / other windows first, then the main window once their modal loops unwind.
            foreach (var form in Application.OpenForms.Cast<Form>().Where(f => !ReferenceEquals(f, this)).ToList())
            {
                try { form.Close(); } catch { }
            }
            BeginInvoke(new Action(Close));
        }));
    }

    public void ActivateFromExternalInstance()
    {
        if (IsDisposed) return;
        BeginInvoke(new Action(() =>
        {
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized)
            {
                WindowState = FormWindowState.Normal;
            }
            Activate();
            BringToFront();
        }));
    }

    private void SetupTray()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("打开 Muse 主窗口", null, (_, _) => ActivateFromExternalInstance());
        _trayQuickItem = new ToolStripMenuItem("Quick Access 悬浮窗", null, (_, _) => _ = ShowQuickChatAsync());
        menu.Items.Add(_trayQuickItem);
        menu.Items.Add("切换 muse.ai / meta.ai", null, (_, _) => ToggleSite());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("设置、权限与 WinCUA…", null, (_, _) => OpenSettingsDialog(0));
        menu.Items.Add("撤销 Muse 的文件改动…", null, (_, _) => OpenSettingsDialog(SettingsForm.ChangesTab));
        menu.Items.Add("打开 Adobe Express 窗口", null, (_, _) => ShowExpressWindow());
        _trayPauseItem = new ToolStripMenuItem("暂停 Bridge");
        _trayPauseItem.Click += (_, _) =>
        {
            if (_bridge is null) return;
            _bridge.Paused = !_bridge.Paused;
            UpdateBridgePill();
        };
        menu.Items.Add(_trayPauseItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("彻底退出 Muse", null, (_, _) =>
        {
            _reallyExit = true;
            Close();
        });

        _tray = new NotifyIcon
        {
            Icon = Icon,
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ActivateFromExternalInstance();
        UpdateTrayText();
    }

    private void UpdateTrayText()
    {
        if (_trayPauseItem is not null && _bridge is not null)
        {
            _trayPauseItem.Text = _bridge.Paused ? "恢复 Bridge" : "暂停 Bridge";
        }
        if (_tray is null) return;
        int port = _bridge?.Port ?? _settings.BridgePort;
        string state = _bridge is null ? "off"
            : _bridge.Paused ? "paused"
            : _bridge.Running ? $"on :{port}" : "port conflict";
        string text = $"Muse v3.0 — bridge {state} · node {_nodeHost.Status}";
        _tray.Text = text.Length > 127 ? text[..127] : text;
    }

    // system.notify from the device node; runs on a worker thread.
    private void ShowNodeNotification(string title, string body)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(new Action(() => _tray?.ShowBalloonTip(6000, title, body, ToolTipIcon.Info)));
    }

    private void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (!_reallyExit && _settings.CloseToTray && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        try
        {
            if (_tray is not null) { _tray.Visible = false; _tray.Dispose(); }
            _bridge?.Dispose();
            _ = _nodeHost.DisposeAsync();
            _quickChatForm?.Dispose();
            _expressForm?.Dispose();
        }
        catch { }

        try
        {
            Directory.CreateDirectory(_dataDir);
            var state = new SavedWindow
            {
                Bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds,
                Maximized = WindowState == FormWindowState.Maximized,
            };
            File.WriteAllText(SettingsWindowPath, JsonSerializer.Serialize(state));
        }
        catch { }
    }

    private void RestoreSavedBounds()
    {
        try
        {
            if (!File.Exists(SettingsWindowPath)) return;
            var state = JsonSerializer.Deserialize<SavedWindow>(File.ReadAllText(SettingsWindowPath));
            if (state is null || state.Bounds.Width < 200 || state.Bounds.Height < 200) return;

            foreach (var screen in Screen.AllScreens)
            {
                if (!screen.WorkingArea.IntersectsWith(state.Bounds)) continue;
                StartPosition = FormStartPosition.Manual;
                Bounds = state.Bounds;
                if (state.Maximized) WindowState = FormWindowState.Maximized;
                return;
            }
        }
        catch { }
    }

    private sealed class SavedWindow
    {
        public Rectangle Bounds { get; set; }
        public bool Maximized { get; set; }
    }
}
