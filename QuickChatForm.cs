using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MuseDesktop;

/// <summary>
/// Mac-style global Quick-Access floating window (default Ctrl+Shift+Space; rebindable in Settings → Hotkeys).
/// Shares the active profile's CoreWebView2Environment so sign-in cookies stay synced.
/// </summary>
public sealed class QuickChatForm : Form
{
    private readonly Func<Task<(CoreWebView2Environment Env, string Profile, string SiteUrl)>> _getEnvAsync;
    private readonly Action<string> _openInMainWindow;

    private WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly Label _profileBadge;
    private readonly ModernButton _pinBtn;
    private bool _pinned;
    private string? _initializedProfile;
    private bool _isInitializing;

    public QuickChatForm(
        Func<Task<(CoreWebView2Environment Env, string Profile, string SiteUrl)>> getEnvAsync,
        Action<string> openInMainWindow)
    {
        _getEnvAsync = getEnvAsync;
        _openInMainWindow = openInMainWindow;

        Text = "Muse Quick Access";
        Width = 780;
        Height = 540;
        MinimumSize = new Size(480, 360);
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;

        DwmHelper.ApplyDarkTheme(this);

        var topBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 40,
            BackColor = ThemeColors.BgSidebar,
            Padding = new Padding(10, 4, 10, 4),
        };

        var title = new Label
        {
            Text = "MUSE  Quick Access",
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            ForeColor = ThemeColors.Accent,
            AutoSize = true,
            Location = new Point(12, 11),
        };

        _profileBadge = new Label
        {
            Text = "Profile: Default",
            Font = new Font("Segoe UI", 8.5f),
            ForeColor = ThemeColors.TextMuted,
            AutoSize = true,
            Location = new Point(165, 12),
        };

        var rightPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            Width = 230,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            BackColor = Color.Transparent,
        };

        var btnClose = new ModernButton
        {
            Text = "\uE711",
            Font = DwmHelper.CreateIconFont(10f),
            Size = new Size(32, 30),
            CornerRadius = 6,
            ForeColor = ThemeColors.TextMuted,
        };
        btnClose.Click += (_, _) => Hide();

        var btnPopOut = new ModernButton
        {
            Text = "打开主窗口",
            Font = new Font("Segoe UI", 8.5f),
            Size = new Size(88, 30),
            CornerRadius = 6,
            NormalBackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            Margin = new Padding(4, 0, 4, 0),
        };
        btnPopOut.Click += (_, _) =>
        {
            string url = _web.CoreWebView2?.Source ?? "https://muse.ai";
            Hide();
            _openInMainWindow(url);
        };

        _pinBtn = new ModernButton
        {
            Text = "\uE718", // Pin
            Font = DwmHelper.CreateIconFont(11f),
            Size = new Size(32, 30),
            CornerRadius = 6,
            ForeColor = ThemeColors.TextMuted,
        };
        _pinBtn.Click += (_, _) =>
        {
            _pinned = !_pinned;
            _pinBtn.IsActive = _pinned;
            _pinBtn.ForeColor = _pinned ? ThemeColors.Accent : ThemeColors.TextMuted;
        };

        var tips = new ToolTip();
        tips.SetToolTip(_pinBtn, "固定窗口 (Pin — 失去焦点时不自动隐藏)");
        tips.SetToolTip(btnClose, "隐藏 (Esc)");

        rightPanel.Controls.Add(btnClose);
        rightPanel.Controls.Add(btnPopOut);
        rightPanel.Controls.Add(_pinBtn);

        topBar.Controls.Add(title);
        topBar.Controls.Add(_profileBadge);
        topBar.Controls.Add(rightPanel);

        Controls.Add(_web);
        Controls.Add(topBar);

        Deactivate += (_, _) =>
        {
            if (!_pinned && Visible)
            {
                Hide();
            }
        };

        FormClosing += (_, e) =>
        {
            e.Cancel = true;
            Hide();
        };

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                Hide();
                e.Handled = true;
            }
        };
    }

    public async Task TogglePopupAsync()
    {
        if (Visible)
        {
            Hide();
            return;
        }

        PositionNearTopCenter();
        Show();
        Activate();
        await EnsureReadyAsync();
    }

    public async Task EnsureReadyAsync()
    {
        if (_isInitializing) return;
        _isInitializing = true;
        try
        {
            var (env, profile, siteUrl) = await _getEnvAsync();
            _profileBadge.Text = $"Profile: {profile}";

            if (_initializedProfile is not null &&
                !_initializedProfile.Equals(profile, StringComparison.OrdinalIgnoreCase))
            {
                Controls.Remove(_web);
                _web.Dispose();
                _web = new WebView2 { Dock = DockStyle.Fill };
                Controls.Add(_web);
                Controls.SetChildIndex(_web, 0);
                _initializedProfile = null;
            }

            if (_initializedProfile is null)
            {
                await _web.EnsureCoreWebView2Async(env);
                var core = _web.CoreWebView2;
                core.Settings.AreDevToolsEnabled = false;
                core.PermissionRequested += (_, args) =>
                {
                    if (args.PermissionKind == CoreWebView2PermissionKind.Microphone &&
                        IsMuseOrMetaOrigin(args.Uri))
                    {
                        args.State = CoreWebView2PermissionState.Allow;
                        args.Handled = true;
                    }
                };
                core.NewWindowRequested += (_, args) =>
                {
                    _ = PopupWebForm.AttachAsync(env, args, IsMuseOrMetaOrigin);
                };
                _initializedProfile = profile;
                _web.Source = new Uri(siteUrl);
            }
        }
        catch (Exception ex)
        {
            _profileBadge.Text = "Init error: " + ex.Message;
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private void PositionNearTopCenter()
    {
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
        int x = area.Left + Math.Max(0, (area.Width - Width) / 2);
        int y = area.Top + Math.Max(20, area.Height / 7);
        Location = new Point(x, y);
    }

    internal static bool IsMuseOrMetaOrigin(string? uri)
    {
        if (string.IsNullOrEmpty(uri) || !Uri.TryCreate(uri, UriKind.Absolute, out var u))
        {
            return false;
        }
        var host = u.Host.ToLowerInvariant();
        return host == "muse.ai" || host.EndsWith(".muse.ai") ||
               host == "meta.ai" || host.EndsWith(".meta.ai");
    }
}
