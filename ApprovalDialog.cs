using System;
using System.Drawing;
using System.Windows.Forms;

namespace MuseDesktop;

/// <summary>
/// Topmost Windows 11 dark-themed Human-in-the-Loop confirmation dialog
/// with a 60-second auto-deny countdown for high-risk Bridge/WinCUA actions.
/// </summary>
public sealed class ApprovalDialog : Form
{
    private readonly System.Windows.Forms.Timer _countdownTimer;
    private int _secondsRemaining = 60;
    private readonly Label _timerLabel;
    private readonly CheckBox? _rememberBox;

    public ApprovalDecision Decision { get; private set; } = ApprovalDecision.Deny;

    // With "remember" ticked, any allow becomes AlwaysAllow and deny becomes AlwaysDeny.
    private bool Remember => _rememberBox?.Checked == true;

    private ApprovalDialog(ApprovalRequest request)
    {
        Text = "Muse 安全审批 / Action Approval Required";
        // Sizes are in 96-DPI units and scaled to the real DPI when layout resumes (see SettingsForm).
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Width = 540;
        Height = request.OfferPersistentRule ? 428 : 400;
        MinimumSize = new Size(460, 340);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        TopMost = true;
        ShowInTaskbar = true;

        DwmHelper.ApplyDarkTheme(this);

        var root = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(18),
            BackColor = ThemeColors.BgWindow,
        };

        var headerPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 58,
            BackColor = ThemeColors.BgWindow,
        };

        var iconLabel = new Label
        {
            Text = "\uEA18", // Shield
            Font = DwmHelper.CreateIconFont(22f),
            ForeColor = ThemeColors.Warning,
            Location = new Point(0, 4),
            Size = new Size(40, 44),
            TextAlign = ContentAlignment.MiddleCenter,
        };

        var titleLabel = new Label
        {
            Text = "Muse 请求执行敏感操作",
            Font = new Font("Segoe UI", 12.5f, FontStyle.Bold),
            ForeColor = ThemeColors.TextPrimary,
            Location = new Point(46, 2),
            AutoSize = true,
        };

        var subtitleLabel = new Label
        {
            Text = $"{request.Domain}  •  {request.Summary}",
            Font = new Font("Segoe UI", 9.5f),
            ForeColor = ThemeColors.TextMuted,
            Location = new Point(46, 28),
            AutoSize = true,
        };

        headerPanel.Controls.Add(iconLabel);
        headerPanel.Controls.Add(titleLabel);
        headerPanel.Controls.Add(subtitleLabel);

        var detailsBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            Font = new Font("Cascadia Mono", 9f),
            Text = request.Details.Replace("\n", Environment.NewLine),
        };

        var footer = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = request.OfferPersistentRule ? 104 : 76,
            BackColor = ThemeColors.BgWindow,
        };

        if (request.OfferPersistentRule)
        {
            _rememberBox = new CheckBox
            {
                Dock = DockStyle.Top,
                Height = 26,
                Text = $"记住选择：以后「{request.RuleTarget ?? request.Endpoint}」不再询问（设置 → 权限与安全 可撤销）",
                ForeColor = ThemeColors.TextPrimary,
                Font = new Font("Segoe UI", 8.8f),
            };
            _rememberBox.CheckedChanged += (_, _) =>
                _rememberBox.ForeColor = _rememberBox.Checked ? ThemeColors.Warning : ThemeColors.TextPrimary;
        }

        _timerLabel = new Label
        {
            Dock = DockStyle.Top,
            Height = 24,
            Font = new Font("Segoe UI", 9f),
            ForeColor = ThemeColors.Warning,
            Text = "60 秒内未确认将自动拒绝 (Auto-deny in 60s)",
            TextAlign = ContentAlignment.MiddleLeft,
        };

        var btnRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 42,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Padding = new Padding(0, 6, 0, 0),
        };

        var btnDeny = new ModernButton
        {
            Text = "拒绝 (Deny)",
            Width = 112,
            Height = 34,
            CornerRadius = 8,
            NormalBackColor = Color.FromArgb(65, 28, 34),
            HoverBackColor = ThemeColors.Danger,
            ForeColor = ThemeColors.TextPrimary,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
        };
        btnDeny.Click += (_, _) =>
        {
            Decision = Remember ? ApprovalDecision.AlwaysDeny : ApprovalDecision.Deny;
            DialogResult = DialogResult.Cancel;
            Close();
        };

        var btnSession = new ModernButton
        {
            Text = "本次会话允许此类",
            Width = 148,
            Height = 34,
            CornerRadius = 8,
            NormalBackColor = ThemeColors.BgSurface,
            HoverBackColor = ThemeColors.BgElevated,
            ForeColor = ThemeColors.TextPrimary,
            Font = new Font("Segoe UI", 9f),
            Margin = new Padding(8, 0, 8, 0),
        };
        btnSession.Click += (_, _) =>
        {
            Decision = Remember ? ApprovalDecision.AlwaysAllow : ApprovalDecision.AllowSession;
            DialogResult = DialogResult.OK;
            Close();
        };

        var btnAllowOnce = new ModernButton
        {
            Text = "允许一次 (Allow)",
            Width = 136,
            Height = 34,
            CornerRadius = 8,
            NormalBackColor = ThemeColors.Accent,
            HoverBackColor = ThemeColors.AccentHover,
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
        };
        btnAllowOnce.Click += (_, _) =>
        {
            Decision = Remember ? ApprovalDecision.AlwaysAllow : ApprovalDecision.AllowOnce;
            DialogResult = DialogResult.OK;
            Close();
        };

        btnRow.Controls.Add(btnDeny);
        btnRow.Controls.Add(btnSession);
        btnRow.Controls.Add(btnAllowOnce);

        // Docking runs from the last control added: timer on top, then "remember", buttons at the bottom.
        footer.Controls.Add(btnRow);
        if (_rememberBox is not null) footer.Controls.Add(_rememberBox);
        footer.Controls.Add(_timerLabel);

        root.Controls.Add(detailsBox);
        root.Controls.Add(headerPanel);
        root.Controls.Add(footer);
        Controls.Add(root);

        _countdownTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _countdownTimer.Tick += (_, _) =>
        {
            _secondsRemaining--;
            if (_secondsRemaining <= 0)
            {
                _countdownTimer.Stop();
                Decision = ApprovalDecision.Deny;
                DialogResult = DialogResult.Cancel;
                Close();
                return;
            }
            _timerLabel.Text = $"{_secondsRemaining} 秒内未确认将自动拒绝 (Auto-deny in {_secondsRemaining}s)";
        };
        Shown += (_, _) =>
        {
            Activate();
            btnDeny.Focus();
            _countdownTimer.Start();
        };
        FormClosed += (_, _) => _countdownTimer.Dispose();
        ResumeLayout(false);
        PerformLayout();
    }

    /// <summary>An unshown dialog for <c>--ui-snapshot</c>; its countdown starts only when shown.</summary>
    internal static Form CreateForSnapshot(ApprovalRequest request) => new ApprovalDialog(request);

    public static ApprovalDecision ShowPrompt(ApprovalRequest request)
    {
        using var dlg = new ApprovalDialog(request);
        dlg.ShowDialog();
        return dlg.Decision;
    }
}
