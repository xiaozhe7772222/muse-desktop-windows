using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MuseDesktop;

/// <summary>
/// Dark-themed Windows 11 Settings, 3-Tier Permissions, Multi-Profile,
/// Bridge Status, and WinCUA Agent Console.
/// </summary>
public sealed class SettingsForm : Form
{
    private readonly string _dataDir;
    private readonly AppSettings _settings;
    private readonly PermissionGate _gate;
    private readonly BridgeServer? _bridge;
    private readonly SessionTokenVault? _vault;
    private readonly WindowsNodeHost? _nodeHost;
    private readonly string? _bridgeError;
    private readonly Action<bool, bool> _onSaved;
    private readonly Func<IReadOnlyDictionary<string, string>, string?>? _tryApplyHotkeys;

    private const int TabCount = 5;
    private const int HotkeysTab = 3;
    public const int ChangesTab = 4;

    // Page 4: file changes & undo
    private ListView _lvChanges = null!;
    private Label _lblChangesStatus = null!;
    private readonly Panel[] _pages = new Panel[TabCount];
    private readonly ModernButton[] _tabButtons = new ModernButton[TabCount];

    // Page 3: Hotkeys
    private readonly Dictionary<string, HotkeyBox> _hotkeyBoxes = new();
    private Label _lblHotkeyStatus = null!;

    // Page 0: Permissions
    private ComboBox _cbFiles = null!;
    private ComboBox _cbExec = null!;
    private ComboBox _cbCua = null!;
    private ComboBox _cbConnectors = null!;
    private CheckBox _chkApproval = null!;
    private CheckBox _chkWorkspace = null!;
    private TextBox _txtWorkspace = null!;
    private CheckBox _chkServe = null!;
    private ListBox _lstRules = null!;
    private ComboBox _cbRuleCommand = null!;
    private TextBox _txtRuleProgram = null!;
    private ComboBox _cbRuleDecision = null!;
    // Rule edits are applied on Save, so a rule saved from an approval prompt meanwhile is kept.
    private readonly List<CommandRule> _ruleDraft = new();
    private readonly List<CommandRule> _removedRules = new();
    private readonly List<CommandRule> _addedRules = new();

    // Page 1: Profiles & Desktop
    private ComboBox _cbProfiles = null!;
    private TextBox _txtNewProfile = null!;
    private CheckBox _chkCloseToTray = null!;
    private NumericUpDown _numPort = null!;
    private TextBox _txtLoginEmail = null!;
    private TextBox _txtOtpHelperUrl = null!;

    // Page 2: Bridge & WinCUA
    private Label _lblBridgeStatus = null!;
    private TextBox _txtBridgeLog = null!;
    private TextBox _txtCuaBaseUrl = null!;
    private TextBox _txtCuaApiKey = null!;
    private TextBox _txtCuaModel = null!;
    private TextBox _txtCuaGoal = null!;
    private TextBox _txtCuaOutput = null!;
    private ModernButton _btnRunCua = null!;
    private ModernButton _btnStopCua = null!;
    private CancellationTokenSource? _cuaCts;

    private readonly int _initialPort;
    private readonly string _initialProfile;

    public SettingsForm(
        string dataDir,
        AppSettings settings,
        PermissionGate gate,
        BridgeServer? bridge,
        SessionTokenVault? vault,
        WindowsNodeHost? nodeHost,
        string? bridgeError,
        Action<bool, bool> onSaved,
        int initialTab = 0,
        Func<IReadOnlyDictionary<string, string>, string?>? tryApplyHotkeys = null)
    {
        _dataDir = dataDir;
        _settings = settings;
        _gate = gate;
        _bridge = bridge;
        _vault = vault;
        _nodeHost = nodeHost;
        _bridgeError = bridgeError;
        _onSaved = onSaved;
        _tryApplyHotkeys = tryApplyHotkeys;
        _initialPort = settings.BridgePort;
        _initialProfile = settings.ActiveProfile;

        Text = "Muse 设置与权限中心 / Settings & Permissions";
        // Every size below is in 96-DPI units; Dpi auto-scaling multiplies them by the real DPI at Load
        // (fonts are in points and already follow the DPI), so layouts keep their proportions at 150 %.
        SuspendLayout(); // auto-scaling runs when layout resumes at the end of the constructor
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Width = 900;
        Height = 680;
        MinimumSize = new Size(820, 600);
        StartPosition = FormStartPosition.CenterParent;

        DwmHelper.ApplyDarkTheme(this);

        var tabBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 48,
            BackColor = ThemeColors.BgSidebar,
            Padding = new Padding(12, 8, 12, 6),
            WrapContents = false,
        };

        string[] tabNames = { "权限与安全", "会话与桌面", "Bridge 与 WinCUA", "快捷键", "改动与撤销" };
        var tabFont = new Font("Segoe UI", 9f, FontStyle.Bold);
        for (int i = 0; i < TabCount; i++)
        {
            int idx = i;
            var btn = new ModernButton
            {
                Text = tabNames[i],
                Width = LogicalTextWidth(tabNames[i], tabFont) + 36,
                Height = 32,
                CornerRadius = 8,
                Font = tabFont,
                Margin = new Padding(0, 0, 8, 0),
            };
            btn.Click += (_, _) => SwitchTab(idx);
            _tabButtons[i] = btn;
            tabBar.Controls.Add(btn);
        }

        var contentHost = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16),
            BackColor = ThemeColors.BgWindow,
        };

        _pages[0] = BuildPermissionsPage();
        _pages[1] = BuildProfilesPage();
        _pages[2] = BuildBridgeAndCuaPage();
        _pages[3] = BuildHotkeysPage();
        _pages[4] = BuildChangesPage();

        foreach (var page in _pages)
        {
            page.Dock = DockStyle.Fill;
            page.Visible = false;
            contentHost.Controls.Add(page);
        }

        var footer = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 56,
            BackColor = ThemeColors.BgSidebar,
            Padding = new Padding(16, 10, 16, 10),
        };

        var btnSave = new ModernButton
        {
            Text = "保存并应用 (Save)",
            Dock = DockStyle.Right,
            Width = 160,
            CornerRadius = 8,
            NormalBackColor = ThemeColors.Accent,
            HoverBackColor = ThemeColors.AccentHover,
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
        };
        btnSave.Click += (_, _) => SaveAndClose();

        var btnCancel = new ModernButton
        {
            Text = "取消",
            Dock = DockStyle.Right,
            Width = 96,
            CornerRadius = 8,
            NormalBackColor = ThemeColors.BgSurface,
            HoverBackColor = ThemeColors.BgElevated,
            ForeColor = ThemeColors.TextPrimary,
            Font = new Font("Segoe UI", 9.5f),
            Margin = new Padding(0, 0, 10, 0),
        };
        btnCancel.Click += (_, _) => Close();

        footer.Controls.Add(btnCancel);
        footer.Controls.Add(btnSave);

        Controls.Add(contentHost);
        Controls.Add(tabBar);
        Controls.Add(footer);

        SwitchTab(Math.Clamp(initialTab, 0, TabCount - 1));
        FormClosed += (_, _) => _cuaCts?.Cancel();
        ResumeLayout(false);
        PerformLayout();
        // ListView column widths are not auto-scaled; set them in device pixels once the DPI is applied.
        Load += (_, _) =>
        {
            for (int i = 0; i < _lvChanges.Columns.Count && i < ChangeColumnWidths.Length; i++)
            {
                _lvChanges.Columns[i].Width = LogicalToDeviceUnits(ChangeColumnWidths[i]);
            }
        };
    }

    private static readonly int[] ChangeColumnWidths = { 120, 120, 90, 380, 110 };

    internal const int TabCountForSnapshot = TabCount;

    // Text width in 96-DPI units (MeasureText answers in device pixels; auto-scaling multiplies at Load).
    private int LogicalTextWidth(string text, Font font) =>
        (int)Math.Ceiling(TextRenderer.MeasureText(text, font).Width * 96f / DeviceDpi);

    /// <summary>Selects a tab; used by <c>--ui-snapshot</c>.</summary>
    internal void SelectTab(int index) => SwitchTab(index);

    /// <summary>Scrolls a tab's page to its end; used by <c>--ui-snapshot</c> to check long pages.</summary>
    internal void ScrollPageToEnd(int index) =>
        _pages[index].AutoScrollPosition = new Point(0, _pages[index].DisplayRectangle.Height);

    private void SwitchTab(int index)
    {
        for (int i = 0; i < TabCount; i++)
        {
            _pages[i].Visible = i == index;
            _tabButtons[i].IsActive = i == index;
        }
        if (index == 2) RefreshBridgeUi();
        if (index == ChangesTab) RefreshChanges();
    }

    private Panel BuildChangesPage()
    {
        var panel = new Panel { BackColor = ThemeColors.BgWindow, AutoScroll = true };
        int y = 8;
        panel.Controls.Add(SectionTitle("Muse 对本机文件的改动 (Checkpoints)", 0, y));
        y += 30;
        panel.Controls.Add(MutedLabel(
            "Muse 通过设备节点写入、编辑、移动、复制文件或新建文件夹之前都会先记录，被覆盖的文件会先备份，可以在这里撤销；" +
            "撤销本身也会记录，可以再撤销回来。PowerShell / 程序命令造成的改动不在此列。",
            0, y, height: 40));
        y += 46;

        _lvChanges = new ListView
        {
            Location = new Point(0, y),
            Size = new Size(840, 330),
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = true,
            HideSelection = false,
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 9f),
        };
        _lvChanges.Columns.Add("时间", 120);
        _lvChanges.Columns.Add("命令", 120);
        _lvChanges.Columns.Add("操作", 90);
        _lvChanges.Columns.Add("路径", 370);
        _lvChanges.Columns.Add("状态", 100);
        panel.Controls.Add(_lvChanges);
        y += 338;

        var btnUndo = SmallActionBtn("撤销所选", UndoSelectedChanges);
        btnUndo.Location = new Point(0, y);
        var btnRefresh = SmallActionBtn("刷新", RefreshChanges);
        btnRefresh.Location = new Point(118, y);
        var btnOpen = SmallActionBtn("打开备份文件夹", () =>
        {
            if (_nodeHost is null) return;
            System.IO.Directory.CreateDirectory(_nodeHost.Checkpoints.Root);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_nodeHost.Checkpoints.Root) { UseShellExecute = true });
        });
        btnOpen.Location = new Point(236, y);
        btnOpen.Width = 130;
        _lblChangesStatus = new Label
        {
            Location = new Point(378, y + 5),
            Size = new Size(430, 22),
            ForeColor = ThemeColors.TextMuted,
            Font = new Font("Segoe UI", 8.8f),
        };
        panel.Controls.AddRange(new Control[] { btnUndo, btnRefresh, btnOpen, _lblChangesStatus });
        return panel;
    }

    private static string KindLabel(FileChangeKind kind) => kind switch
    {
        FileChangeKind.Modified => "修改",
        FileChangeKind.Created => "新建",
        FileChangeKind.Renamed => "移动 / 改名",
        FileChangeKind.FolderCreated => "新建文件夹",
        FileChangeKind.Deleted => "已移走",
        FileChangeKind.Trashed => "回收站",
        _ => kind.ToString(),
    };

    private void RefreshChanges()
    {
        if (_lvChanges is null) return;
        _lvChanges.BeginUpdate();
        _lvChanges.Items.Clear();
        var changes = _nodeHost?.Checkpoints.Recent(300) ?? Array.Empty<FileChange>();
        foreach (var c in changes)
        {
            string state = c.UndoneAt is not null ? "已撤销" : c.Undoable ? "可撤销" : (c.Note ?? "不可撤销");
            string path = c.FromPath is null ? c.Path : $"{c.FromPath} → {c.Path}";
            var item = new ListViewItem(new[]
            {
                c.Time.ToLocalTime().ToString("MM-dd HH:mm:ss"),
                c.Command,
                KindLabel(c.Kind),
                path,
                state,
            })
            {
                Tag = c.Id,
                ForeColor = c.CanUndo ? ThemeColors.TextPrimary : ThemeColors.TextMuted,
            };
            _lvChanges.Items.Add(item);
        }
        _lvChanges.EndUpdate();
        _lblChangesStatus.Text = changes.Count == 0 ? "还没有记录到改动。" : $"共 {changes.Count} 条（最新在上）。";
    }

    private void UndoSelectedChanges()
    {
        if (_nodeHost is null || _lvChanges.SelectedItems.Count == 0) return;
        var ids = _lvChanges.SelectedItems.Cast<ListViewItem>()
            .Select(i => (string)i.Tag!)
            .OrderByDescending(id => id, StringComparer.Ordinal) // newest first
            .ToList();
        if (MessageBox.Show(this, $"撤销所选的 {ids.Count} 项改动？撤销会被记录，之后还能再撤销回来。", "Muse",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
        {
            return;
        }

        var failures = new List<string>();
        foreach (var id in ids)
        {
            try
            {
                _nodeHost.Checkpoints.Undo(id);
            }
            catch (Exception ex) when (ex is NodeCommandException or System.IO.IOException or UnauthorizedAccessException)
            {
                failures.Add($"{id}: {ex.Message}");
            }
        }
        RefreshChanges();
        _lblChangesStatus.Text = failures.Count == 0
            ? $"已撤销 {ids.Count} 项。"
            : $"撤销 {ids.Count - failures.Count} 项，{failures.Count} 项失败。";
        if (failures.Count > 0)
        {
            MessageBox.Show(this, string.Join(Environment.NewLine, failures), "部分改动未能撤销",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private Panel BuildPermissionsPage()
    {
        var panel = new Panel { BackColor = ThemeColors.BgWindow, AutoScroll = true };
        int y = 8;

        panel.Controls.Add(SectionTitle("三级能力权限控制 (3-Tier Permission Gate)", 0, y));
        y += 30;
        panel.Controls.Add(MutedLabel("对齐 Mac 版 Muse 权限模型：可按域分别设为 关闭 (Off)、只读 (ReadOnly) 或 读写交互 (ReadAndInteract)。", 0, y));
        y += 28;

        _cbFiles = AddPermissionRow(panel, "本地文件访问 (Files)", _settings.FilesPermission, ref y);
        _cbExec = AddPermissionRow(panel, "程序与 PowerShell 执行 (Exec)", _settings.ExecPermission, ref y);
        _cbCua = AddPermissionRow(panel, "桌面视觉控制与 UIA (WinCUA)", _settings.DesktopCuaPermission, ref y);
        _cbConnectors = AddPermissionRow(panel, "外部应用桥接 (Resolve / Express)", _settings.ConnectorsPermission, ref y);

        y += 12;
        panel.Controls.Add(SectionTitle("高危操作人工审批 (Human-in-the-Loop)", 0, y));
        y += 30;

        _chkApproval = new CheckBox
        {
            Text = "执行删除文件、运行命令/PowerShell、强杀进程、WinCUA 自动代理时强制弹出人工确认窗",
            Checked = _settings.RequireHumanApproval,
            Location = new Point(0, y),
            Width = 820,
            Height = 26,
            ForeColor = ThemeColors.TextPrimary,
            Font = new Font("Segoe UI", 9.5f),
        };
        panel.Controls.Add(_chkApproval);
        y += 34;

        var btnClearApprovals = new ModernButton
        {
            Text = "清除本次会话已放行授权",
            Location = new Point(0, y),
            Size = new Size(210, 32),
            CornerRadius = 8,
            NormalBackColor = ThemeColors.BgSurface,
            HoverBackColor = ThemeColors.BgElevated,
            Font = new Font("Segoe UI", 9f),
        };
        btnClearApprovals.Click += (_, _) =>
        {
            _gate.ClearSessionApprovals();
            MessageBox.Show("已清除本次会话的临时免确认授权。", "Muse", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        panel.Controls.Add(btnClearApprovals);
        y += 48;

        panel.Controls.Add(SectionTitle("工作区目录沙盒 (Workspace Scope)", 0, y));
        y += 30;

        _chkWorkspace = new CheckBox
        {
            Text = "启用工作区限制：仅允许 Bridge 访问下方指定目录及其子目录内的文件",
            Checked = _settings.WorkspaceScopeEnabled,
            Location = new Point(0, y),
            Width = 820,
            Height = 26,
            ForeColor = ThemeColors.TextPrimary,
            Font = new Font("Segoe UI", 9.5f),
        };
        panel.Controls.Add(_chkWorkspace);
        y += 32;

        _txtWorkspace = new TextBox
        {
            Text = _settings.WorkspaceRootPath,
            Location = new Point(0, y + 2),
            Width = 580,
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 9.5f),
        };
        var btnBrowse = new ModernButton
        {
            Text = "浏览...",
            Location = new Point(590, y),
            Size = new Size(96, 30),
            CornerRadius = 8,
            NormalBackColor = ThemeColors.BgSurface,
            HoverBackColor = ThemeColors.BgElevated,
            Font = new Font("Segoe UI", 9f),
        };
        btnBrowse.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { SelectedPath = _txtWorkspace.Text };
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                _txtWorkspace.Text = dlg.SelectedPath;
            }
        };
        panel.Controls.Add(_txtWorkspace);
        panel.Controls.Add(btnBrowse);
        y += 44;

        panel.Controls.Add(SectionTitle("本地预览服务 (system.serve)", 0, y));
        y += 30;
        _chkServe = new CheckBox
        {
            Text = "允许 Muse 在 127.0.0.1 上临时只读预览本地文件夹（如生成的网页、报告），仅本机可访问",
            Checked = _settings.SystemServeEnabled,
            Location = new Point(0, y),
            Width = 820,
            Height = 26,
            ForeColor = ThemeColors.TextPrimary,
            Font = new Font("Segoe UI", 9.5f),
        };
        panel.Controls.Add(_chkServe);
        y += 40;

        panel.Controls.Add(SectionTitle("已记住的命令规则 (Always allow / Always deny)", 0, y));
        y += 30;
        panel.Controls.Add(MutedLabel(
            "审批窗里勾选「记住选择」会保存到这里；也可以手动添加。规则不会突破上面设为「关闭」或「只读」的能力。", 0, y));
        y += 26;

        _ruleDraft.AddRange(CommandRules.Snapshot(_settings));
        _lstRules = new ListBox
        {
            Location = new Point(0, y),
            Size = new Size(580, 96),
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 9f),
            FormattingEnabled = true,
        };
        _lstRules.Format += (_, e) => e.Value = e.ListItem is CommandRule r ? r.Describe() : e.Value;
        RefreshRuleList();
        panel.Controls.Add(_lstRules);

        var btnRemoveRule = SmallActionBtn("删除所选", () =>
        {
            if (_lstRules.SelectedItem is not CommandRule rule) return;
            _ruleDraft.Remove(rule);
            if (!_addedRules.Remove(rule)) _removedRules.Add(rule);
            RefreshRuleList();
        });
        btnRemoveRule.Location = new Point(590, y);
        btnRemoveRule.Width = 96;
        var btnClearRules = SmallActionBtn("全部清除", () =>
        {
            foreach (var rule in _ruleDraft.ToList())
            {
                if (!_addedRules.Remove(rule)) _removedRules.Add(rule);
            }
            _ruleDraft.Clear();
            RefreshRuleList();
        });
        btnClearRules.Location = new Point(590, y + 36);
        btnClearRules.Width = 96;
        panel.Controls.Add(btnRemoveRule);
        panel.Controls.Add(btnClearRules);
        y += 106;

        _cbRuleCommand = new ComboBox
        {
            Location = new Point(0, y),
            Width = 210,
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            Font = new Font("Segoe UI", 9f),
        };
        _cbRuleCommand.Items.AddRange(WindowsNodeHost.BuildCommandsCatalog().Keys
            .Where(k => k is not ("ping" or "environment.describe"))
            .OrderBy(k => k, StringComparer.Ordinal)
            .Cast<object>()
            .ToArray());
        _cbRuleCommand.SelectedItem = "system.run_shell";
        _txtRuleProgram = new TextBox
        {
            Location = new Point(220, y + 1),
            Width = 210,
            PlaceholderText = "程序（仅 system.run，可空）",
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 9f),
        };
        _cbRuleDecision = new ComboBox
        {
            Location = new Point(440, y),
            Width = 110,
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            Font = new Font("Segoe UI", 9f),
        };
        _cbRuleDecision.Items.AddRange(new object[] { "始终拒绝", "始终允许" });
        _cbRuleDecision.SelectedIndex = 0;
        var btnAddRule = SmallActionBtn("添加规则", () =>
        {
            if (_cbRuleCommand.SelectedItem is not string command) return;
            string? program = command == "system.run" && !string.IsNullOrWhiteSpace(_txtRuleProgram.Text)
                ? CommandRules.NormalizeProgram(_txtRuleProgram.Text)
                : null;
            var rule = new CommandRule
            {
                Command = command,
                Program = program,
                Decision = _cbRuleDecision.SelectedIndex == 1 ? CommandRuleDecision.AlwaysAllow : CommandRuleDecision.AlwaysDeny,
            };
            foreach (var same in _ruleDraft.Where(r => r.Target.Equals(rule.Target, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                _ruleDraft.Remove(same);
                if (!_addedRules.Remove(same)) _removedRules.Add(same);
            }
            _ruleDraft.Add(rule);
            _addedRules.Add(rule);
            _txtRuleProgram.Clear();
            RefreshRuleList();
        });
        btnAddRule.Location = new Point(560, y - 1);
        btnAddRule.Width = 96;
        panel.Controls.Add(_cbRuleCommand);
        panel.Controls.Add(_txtRuleProgram);
        panel.Controls.Add(_cbRuleDecision);
        panel.Controls.Add(btnAddRule);

        return panel;
    }

    private void RefreshRuleList()
    {
        _lstRules.Items.Clear();
        foreach (var rule in _ruleDraft.OrderBy(r => r.Target, StringComparer.OrdinalIgnoreCase))
        {
            _lstRules.Items.Add(rule);
        }
        if (_lstRules.Items.Count == 0) _lstRules.Items.Add("（还没有记住的规则）");
    }

    private void ApplyRuleEdits()
    {
        foreach (var rule in _removedRules) CommandRules.Remove(_settings, rule);
        foreach (var rule in _addedRules) CommandRules.Set(_settings, rule.Command, rule.Program, rule.Decision);
        _removedRules.Clear();
        _addedRules.Clear();
    }

    private ComboBox AddPermissionRow(Panel parent, string label, PermissionLevel current, ref int y)
    {
        var lbl = new Label
        {
            Text = label,
            Location = new Point(0, y + 5),
            Width = 360,
            ForeColor = ThemeColors.TextPrimary,
            Font = new Font("Segoe UI", 9.5f),
        };
        var cb = new ComboBox
        {
            Location = new Point(380, y),
            Width = 260,
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 9.5f),
        };
        cb.Items.AddRange(new object[] { PermissionLevel.Off, PermissionLevel.ReadOnly, PermissionLevel.ReadAndInteract });
        cb.SelectedItem = current;

        parent.Controls.Add(lbl);
        parent.Controls.Add(cb);
        y += 38;
        return cb;
    }

    private Panel BuildProfilesPage()
    {
        var panel = new Panel { BackColor = ThemeColors.BgWindow, AutoScroll = true };
        int y = 8;

        panel.Controls.Add(SectionTitle("多账号隔离会话 (Profiles)", 0, y));
        y += 30;
        panel.Controls.Add(MutedLabel("每个 Profile 拥有独立的 WebView2 Cookie 与登录态（如工作号 / 个人号互不干扰）。", 0, y));
        y += 30;

        _cbProfiles = new ComboBox
        {
            Location = new Point(0, y),
            Width = 260,
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            Font = new Font("Segoe UI", 9.5f),
        };
        RefreshProfilesCombo();

        _txtNewProfile = new TextBox
        {
            Location = new Point(280, y + 2),
            Width = 180,
            PlaceholderText = "新 Profile 名称",
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 9.5f),
        };

        var btnAddProfile = new ModernButton
        {
            Text = "添加",
            Location = new Point(470, y),
            Size = new Size(76, 28),
            CornerRadius = 7,
            NormalBackColor = ThemeColors.BgSurface,
            HoverBackColor = ThemeColors.BgElevated,
        };
        btnAddProfile.Click += (_, _) =>
        {
            var name = _txtNewProfile.Text.Trim();
            if (string.IsNullOrEmpty(name)) return;
            if (!_settings.Profiles.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                _settings.Profiles.Add(name);
            }
            _settings.ActiveProfile = name;
            _txtNewProfile.Clear();
            RefreshProfilesCombo();
        };

        var btnDelProfile = new ModernButton
        {
            Text = "删除当前",
            Location = new Point(554, y),
            Size = new Size(90, 28),
            CornerRadius = 7,
            NormalBackColor = Color.FromArgb(65, 28, 34),
            HoverBackColor = ThemeColors.Danger,
        };
        btnDelProfile.Click += (_, _) =>
        {
            if (_settings.Profiles.Count <= 1)
            {
                MessageBox.Show("至少保留一个 Profile。", "Muse", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var cur = _cbProfiles.SelectedItem?.ToString();
            if (!string.IsNullOrEmpty(cur))
            {
                _settings.Profiles.Remove(cur);
                _settings.ActiveProfile = _settings.Profiles[0];
                RefreshProfilesCombo();
            }
        };

        panel.Controls.Add(_cbProfiles);
        panel.Controls.Add(_txtNewProfile);
        panel.Controls.Add(btnAddProfile);
        panel.Controls.Add(btnDelProfile);
        y += 52;

        panel.Controls.Add(SectionTitle("窗口与网络端口 (Desktop & Bridge Port)", 0, y));
        y += 32;

        _chkCloseToTray = new CheckBox
        {
            Text = "点击窗口关闭按钮 (×) 时最小化到系统托盘（保持 Bridge 与全局热键可用）",
            Checked = _settings.CloseToTray,
            Location = new Point(0, y),
            Width = 820,
            Height = 26,
            ForeColor = ThemeColors.TextPrimary,
            Font = new Font("Segoe UI", 9.5f),
        };
        panel.Controls.Add(_chkCloseToTray);
        y += 38;

        panel.Controls.Add(new Label
        {
            Text = "Muse Bridge 监听端口:",
            Location = new Point(0, y + 4),
            Width = 200,
            ForeColor = ThemeColors.TextPrimary,
            Font = new Font("Segoe UI", 9.5f),
        });
        _numPort = new NumericUpDown
        {
            Location = new Point(210, y),
            Width = 110,
            Minimum = 1024,
            Maximum = 65535,
            Value = _settings.BridgePort,
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            Font = new Font("Segoe UI", 9.5f),
        };
        panel.Controls.Add(_numPort);
        y += 46;

        panel.Controls.Add(SectionTitle("一键全自动登录 (Auto Login & OTP Helper)", 0, y));
        y += 30;
        panel.Controls.Add(SmallLabel("Muse 登录邮箱:", 0, y + 4));
        _txtLoginEmail = SmallTextBox(_settings.MuseLoginEmail, 130, y, 250);
        _txtLoginEmail.PlaceholderText = "例如 name@example.com";
        panel.Controls.Add(_txtLoginEmail);

        panel.Controls.Add(SmallLabel("验证码接口:", 394, y + 4));
        _txtOtpHelperUrl = SmallTextBox(_settings.OtpHelperBaseUrl, 476, y, 224);
        panel.Controls.Add(_txtOtpHelperUrl);
        y += 40;

        panel.Controls.Add(SectionTitle("快捷键 (Shortcuts)", 0, y));
        y += 30;
        panel.Controls.Add(MutedLabel("全局与窗口内快捷键都可在「快捷键 (Hotkeys)」标签页中查看和自定义。", 0, y));

        return panel;
    }

    private Panel BuildHotkeysPage()
    {
        var panel = new Panel { BackColor = ThemeColors.BgWindow, AutoScroll = true };
        int y = 8;

        panel.Controls.Add(SectionTitle("自定义快捷键 (Hotkeys)", 0, y));
        y += 30;
        panel.Controls.Add(MutedLabel(
            "点击右侧输入框后直接按下新的组合键；单独按 Backspace / Delete 清除（禁用该快捷键）。\n" +
            "「全局」在 Muse 隐藏到托盘时也有效，需含 Ctrl / Alt / Win 或用 F1–F24；「窗口内」需含 Ctrl / Alt 或用 F1–F24。",
            0, y, height: 40));
        y += 48;

        foreach (var action in HotkeyCatalog.Actions)
        {
            bool global = action.Scope == HotkeyScope.Global;
            panel.Controls.Add(new Label
            {
                Text = action.DisplayName,
                Location = new Point(0, y + 5),
                Width = 300,
                ForeColor = ThemeColors.TextPrimary,
                Font = new Font("Segoe UI", 9.5f),
            });
            panel.Controls.Add(new Label
            {
                Text = global ? "全局" : "窗口内",
                Location = new Point(304, y + 6),
                Width = 62,
                ForeColor = global ? ThemeColors.Accent : ThemeColors.TextMuted,
                Font = new Font("Segoe UI", 8.5f, global ? FontStyle.Bold : FontStyle.Regular),
            });

            var box = new HotkeyBox
            {
                Location = new Point(370, y + 1),
                Width = 220,
                BackColor = ThemeColors.BgSurface,
                ForeColor = ThemeColors.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Segoe UI", 9.5f),
            };
            HotkeyParser.TryParse(_settings.GetHotkey(action.Id), out var current);
            box.Chord = current;
            box.ChordChanged += (_, _) => RefreshHotkeyStatus();
            _hotkeyBoxes[action.Id] = box;
            panel.Controls.Add(box);

            var defaultBinding = action.DefaultBinding;
            var btnDefault = new ModernButton
            {
                Text = "默认",
                Location = new Point(600, y),
                Size = new Size(60, 28),
                CornerRadius = 7,
                NormalBackColor = ThemeColors.BgSurface,
                HoverBackColor = ThemeColors.BgElevated,
                Font = new Font("Segoe UI", 8.5f),
            };
            btnDefault.Click += (_, _) =>
            {
                HotkeyParser.TryParse(defaultBinding, out var chord);
                box.Chord = chord;
            };
            panel.Controls.Add(btnDefault);
            y += 34;
        }

        y += 8;
        var btnAllDefaults = new ModernButton
        {
            Text = "全部恢复默认",
            Location = new Point(0, y),
            Size = new Size(130, 30),
            CornerRadius = 8,
            NormalBackColor = ThemeColors.BgSurface,
            HoverBackColor = ThemeColors.BgElevated,
            Font = new Font("Segoe UI", 9f),
        };
        btnAllDefaults.Click += (_, _) =>
        {
            foreach (var action in HotkeyCatalog.Actions)
            {
                HotkeyParser.TryParse(action.DefaultBinding, out var chord);
                _hotkeyBoxes[action.Id].Chord = chord;
            }
        };
        panel.Controls.Add(btnAllDefaults);

        _lblHotkeyStatus = new Label
        {
            Location = new Point(144, y + 6),
            Size = new Size(556, 40),
            Font = new Font("Segoe UI", 9f),
        };
        panel.Controls.Add(_lblHotkeyStatus);
        RefreshHotkeyStatus();

        return panel;
    }

    private Dictionary<string, string> CollectHotkeyBindings() =>
        _hotkeyBoxes.ToDictionary(kv => kv.Key, kv => kv.Value.Chord.IsEmpty ? "" : kv.Value.Chord.ToString());

    private void RefreshHotkeyStatus()
    {
        // Runs from each box's ChordChanged; skip until the page is fully built.
        if (_lblHotkeyStatus is null || _hotkeyBoxes.Count < HotkeyCatalog.Actions.Count) return;
        string? problem = HotkeyParser.ValidateBindings(CollectHotkeyBindings());
        _lblHotkeyStatus.ForeColor = problem is null ? ThemeColors.Success : ThemeColors.Warning;
        _lblHotkeyStatus.Text = problem ?? "✓ 组合键有效且互不冲突，保存后立即生效。";
    }

    private Panel BuildBridgeAndCuaPage()
    {
        var panel = new Panel { BackColor = ThemeColors.BgWindow, AutoScroll = true };
        int y = 4;

        panel.Controls.Add(SectionTitle("Muse Bridge 状态与审计日志", 0, y));
        y += 26;

        _lblBridgeStatus = new Label
        {
            Location = new Point(0, y),
            Size = new Size(840, 74),
            ForeColor = ThemeColors.TextPrimary,
            BackColor = ThemeColors.BgSurface,
            Padding = new Padding(10),
            Font = new Font("Cascadia Mono", 8.5f),
        };
        panel.Controls.Add(_lblBridgeStatus);
        y += 82;

        var btnRow = new FlowLayoutPanel
        {
            Location = new Point(0, y),
            Size = new Size(840, 34),
            WrapContents = false,
        };
        var btnCopyAddr = SmallActionBtn("复制地址", () =>
        {
            var addrs = GetBridgeAddresses();
            var ts = addrs.FirstOrDefault(a => !a.Contains("127.0.0.1")) ?? addrs[0];
            Clipboard.SetText(ts);
        });
        var btnCopyToken = SmallActionBtn("复制 Token", () =>
        {
            if (_bridge is not null) Clipboard.SetText(_bridge.Token);
        });
        var btnRegen = SmallActionBtn("重置 Token", () =>
        {
            if (_bridge is not null)
            {
                _bridge.RegenerateToken();
                RefreshBridgeUi();
            }
        });
        var btnPause = SmallActionBtn(_bridge?.Paused == true ? "恢复 Bridge" : "暂停 Bridge", () =>
        {
            if (_bridge is not null)
            {
                _bridge.Paused = !_bridge.Paused;
                RefreshBridgeUi();
            }
        });
        var btnHatchTest = SmallActionBtn("启动/重连 Windows 节点", async () => await ConnectNodeHostAsync());
        btnHatchTest.Width = 172;
        var btnCheckExt = SmallActionBtn("检测浏览器扩展/节点", async () => await RefreshPairedNodesAsync());
        btnCheckExt.Width = 160;
        btnRow.Controls.AddRange(new Control[] { btnCopyAddr, btnCopyToken, btnRegen, btnPause, btnHatchTest, btnCheckExt });
        panel.Controls.Add(btnRow);
        y += 40;

        _txtBridgeLog = new TextBox
        {
            Location = new Point(0, y),
            Size = new Size(840, 110),
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextMuted,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Cascadia Mono", 8f),
        };
        panel.Controls.Add(_txtBridgeLog);
        y += 120;

        panel.Controls.Add(SectionTitle("WinCUA (Meta metacua 协议) — Muse Spark 桌面控制", 0, y));
        y += 28;

        panel.Controls.Add(SmallLabel("API Base:", 0, y + 3));
        _txtCuaBaseUrl = SmallTextBox(_settings.CuaApiBaseUrl, 74, y, 250);
        panel.Controls.Add(_txtCuaBaseUrl);

        panel.Controls.Add(SmallLabel("Model:", 336, y + 3));
        _txtCuaModel = SmallTextBox(_settings.CuaModel, 386, y, 130);
        panel.Controls.Add(_txtCuaModel);

        panel.Controls.Add(SmallLabel("Key:", 524, y + 3));
        _txtCuaApiKey = SmallTextBox(_settings.CuaApiKey, 558, y, 152);
        _txtCuaApiKey.UseSystemPasswordChar = true;
        panel.Controls.Add(_txtCuaApiKey);
        y += 32;

        _txtCuaGoal = new TextBox
        {
            Location = new Point(0, y + 2),
            Width = 490,
            PlaceholderText = "输入桌面自动化目标（例如：打开计算器计算 45 * 23）",
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 9f),
        };

        _btnRunCua = new ModernButton
        {
            Text = "运行 WinCUA",
            Location = new Point(500, y),
            Size = new Size(116, 28),
            CornerRadius = 7,
            NormalBackColor = ThemeColors.Accent,
            HoverBackColor = ThemeColors.AccentHover,
            ForeColor = Color.White,
        };
        _btnRunCua.Click += async (_, _) => await RunCuaTaskAsync();

        _btnStopCua = new ModernButton
        {
            Text = "紧急停止",
            Location = new Point(622, y),
            Size = new Size(88, 28),
            CornerRadius = 7,
            Enabled = false,
            NormalBackColor = Color.FromArgb(80, 30, 36),
            HoverBackColor = ThemeColors.Danger,
        };
        _btnStopCua.Click += (_, _) => _cuaCts?.Cancel();

        panel.Controls.Add(_txtCuaGoal);
        panel.Controls.Add(_btnRunCua);
        panel.Controls.Add(_btnStopCua);
        y += 34;

        _txtCuaOutput = new TextBox
        {
            Location = new Point(0, y),
            Size = new Size(840, 96),
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Cascadia Mono", 8.5f),
            Text = "WinCUA 就绪：Bridge 已暴露 /cua/screen-info、/cua/action、/cua/batch、/cua/agent-run。",
        };
        panel.Controls.Add(_txtCuaOutput);

        return panel;
    }

    private async Task RefreshPairedNodesAsync()
    {
        if (_nodeHost is null) return;
        try
        {
            var nodes = await _nodeHost.FetchPairedNodesAsync();
            RefreshBridgeUi();
            var extNodes = nodes.Where(WindowsNodeHost.IsBrowserExtensionNode).ToList();
            _txtCuaOutput.Text = extNodes.Count > 0
                ? $"已检测到官方浏览器扩展节点 ({extNodes.Count}): " +
                  string.Join(", ", extNodes.Select(n => $"{n.DisplayName} [{n.Platform}/{n.Status}]"))
                : $"未检测到 Chrome/Edge 扩展节点（当前共 {nodes.Count} 个已配对节点）。如需浏览器控制，请在 Chrome/Edge 安装官方 Muse 扩展并登录同一账号。";
        }
        catch (Exception ex)
        {
            _txtCuaOutput.Text = "查询已配对节点失败: " + ex.Message;
        }
    }

    private async Task ConnectNodeHostAsync()
    {
        string? abra = _vault?.GetAbraToken();
        var lease = _vault?.GetDirectLease();
        if (string.IsNullOrEmpty(abra) && lease is null)
        {
            _txtCuaOutput.Text = "尚未捕获官方会话凭证：请先在主窗口登录 muse.ai（或使用「一键登录」）。";
            return;
        }
        if (_nodeHost is null)
        {
            await TestHatchGatewayAsync();
            return;
        }
        _txtCuaOutput.Text = $"正在将本机 ({_nodeHost.NodeId}) 注册为官方 Muse Windows 设备节点...";
        try
        {
            await _nodeHost.StartAsync(abra);
            RefreshBridgeUi();
            _txtCuaOutput.Text =
                $"Windows 设备节点已上线！\r\n" +
                $"NodeId: {_nodeHost.NodeId}\r\n" +
                $"VM: {_nodeHost.ConnectedVmName}\r\n" +
                $"已注册命令数: {WindowsNodeHost.BuildCommandsCatalog().Count}";
        }
        catch (Exception ex)
        {
            RefreshBridgeUi();
            _txtCuaOutput.Text = "节点注册失败: " + ex.Message;
        }
    }

    private async Task TestHatchGatewayAsync()
    {
        string? abra = _vault?.GetAbraToken();
        var directLease = _vault?.GetDirectLease();
        if (string.IsNullOrEmpty(abra) && directLease is null)
        {
            _txtCuaOutput.Text = "尚未捕获官方会话凭证：请先在主窗口登录 muse.ai（或使用「一键登录」）。";
            return;
        }
        if (string.IsNullOrEmpty(abra) && directLease is not null)
        {
            _txtCuaOutput.Text = $"使用从 muse.ai 捕获的 VM 租约 ({directLease.VmName}) 测试 Noise 网关...";
            try
            {
                await using var gw = new HatchGatewayClient();
                await gw.ConnectAsync(directLease);
                _txtCuaOutput.Text = $"官方 Noise 网关握手成功！VM: {directLease.VmName}";
            }
            catch (Exception ex)
            {
                _txtCuaOutput.Text = "官方 Noise 网关连接失败: " + ex.Message;
            }
            return;
        }
        _txtCuaOutput.Text = $"使用 ABRA ({_vault?.AbraTokenFingerprint}) 连接 hatch-api.meta.ai...";
        try
        {
            using var identity = await HatchApiClient.VerifyOAuthTokenAsync(abra!);
            var leases = await HatchApiClient.FetchLeasedVmsAsync(abra!);
            if (leases.Count == 0)
            {
                _txtCuaOutput.Text = "未找到账号名下的云端 VM 租约。";
                return;
            }
            var lease = leases.FirstOrDefault(l => l.IsDefault) ?? leases[0];
            _txtCuaOutput.Text = $"已获取 VM: {lease.VmName} (Confidential={lease.IsConfidential})，正在完成 Noise_XX 握手...";

            await using var gw = new HatchGatewayClient();
            await gw.ConnectAsync(lease);
            var nodesResp = await gw.ListNodesAsync();
            var sessResp = await gw.ListSessionsAsync();
            _txtCuaOutput.Text =
                $"Noise 网关直连成功！VM={lease.VmName}\r\n" +
                $"Nodes HTTP {nodesResp.Status}: {nodesResp.Text}\r\n" +
                $"Sessions HTTP {sessResp.Status}: {sessResp.Text[..Math.Min(400, sessResp.Text.Length)]}";
        }
        catch (Exception ex)
        {
            _txtCuaOutput.Text = "官方 Noise 网关连接失败: " + ex.Message;
        }
    }

    private async Task RunCuaTaskAsync()
    {
        var goal = _txtCuaGoal.Text.Trim();
        if (string.IsNullOrEmpty(goal)) return;

        ApplyFormToSettings();
        _settings.Save(_dataDir);

        _btnRunCua.Enabled = false;
        _btnStopCua.Enabled = true;
        _txtCuaOutput.Clear();
        _cuaCts = new CancellationTokenSource();

        try
        {
            var res = await WinCuaEngine.RunMuseSparkLoopAsync(
                goal,
                _settings,
                maxSteps: 15,
                progress =>
                {
                    if (!IsDisposed)
                    {
                        BeginInvoke(new Action(() =>
                            _txtCuaOutput.AppendText(progress + Environment.NewLine)));
                    }
                },
                _cuaCts.Token);
            _txtCuaOutput.AppendText("Result: " + System.Text.Json.JsonSerializer.Serialize(res) + Environment.NewLine);
        }
        catch (Exception ex)
        {
            _txtCuaOutput.AppendText("Error: " + ex.Message + Environment.NewLine);
        }
        finally
        {
            _btnRunCua.Enabled = true;
            _btnStopCua.Enabled = false;
        }
    }

    private void RefreshBridgeUi()
    {
        if (_lblBridgeStatus is null) return;
        var addrs = GetBridgeAddresses();
        string state = _bridge?.Running == true
            ? (_bridge.Paused ? "PAUSED" : "RUNNING")
            : "NOT RUNNING";
        string err = _bridgeError ?? _bridge?.LastError ?? "";
        string abraInfo = _vault?.HasAbraToken == true
            ? $"ABRA ({_vault.AbraTokenFingerprint})"
            : _vault?.HasDirectLease == true
                ? $"VM Lease ({_vault.DirectLeaseSummary})"
                : "Waiting for WebView2 sign-in";
        string nodeInfo = _nodeHost is null
            ? "N/A"
            : $"{_nodeHost.Status} ({_nodeHost.NodeId}, handled={_nodeHost.CommandsHandledCount}, reconnects={_nodeHost.ReconnectCount})";
        var extNodes = _nodeHost?.PairedNodes.Where(WindowsNodeHost.IsBrowserExtensionNode).ToList() ?? new List<PairedNodeInfo>();
        string extInfo = _nodeHost is null
            ? "N/A"
            : extNodes.Count > 0
                ? $"Connected ({string.Join(", ", extNodes.Select(n => n.DisplayName))})"
                : "Not detected";
        _lblBridgeStatus.Text =
            $"Bridge: {state} ({string.Join(", ", addrs)})  |  Token: {_bridge?.ExpectedTokenFingerprint ?? "-"}\r\n" +
            $"Auth: {abraInfo}  |  Windows Node: {nodeInfo}\r\n" +
            $"Browser Ext: {extInfo}  |  " +
            (string.IsNullOrEmpty(err) ? "Log: " + System.IO.Path.Combine(_dataDir, "bridge-log.jsonl") : "Error: " + err);

        var log = new List<string>();
        if (_nodeHost is not null)
        {
            if (_nodeHost.PairedNodes.Count > 0)
            {
                log.Add($"── 已配对设备节点 ({_nodeHost.PairedNodes.Count}) ──");
                foreach (var n in _nodeHost.PairedNodes)
                {
                    string tag = WindowsNodeHost.IsBrowserExtensionNode(n) ? " [Browser Ext]" : "";
                    log.Add($"  • {n.DisplayName} ({n.Platform}, {n.Status}, id={n.NodeId}){tag}");
                }
                log.Add("");
            }
            log.Add("── Windows 节点命令（最新在上，完整记录见 node-log.jsonl） ──");
            if (!string.IsNullOrEmpty(_nodeHost.LastError)) log.Add($"节点状态 {_nodeHost.Status}: {_nodeHost.LastError}");
            if (_nodeHost.RejectedCommandIds.Count > 0)
            {
                log.Add("网关拒绝的命令: " + string.Join(", ", _nodeHost.RejectedCommandIds));
            }
            var recent = _nodeHost.AuditLog.Recent(15);
            log.AddRange(recent.Count == 0 ? new[] { "(暂无节点命令)" } : recent.Select(NodeAuditLog.Format));
            log.Add("");
        }
        log.Add("── Bridge 调用 ──");
        var bridgeLines = _bridge?.RecentLog(30) ?? Array.Empty<string>();
        log.AddRange(bridgeLines.Length == 0 ? new[] { "(暂无调用记录)" } : bridgeLines.Reverse());
        _txtBridgeLog.Text = string.Join(Environment.NewLine, log);
    }

    private List<string> GetBridgeAddresses()
    {
        int port = _bridge?.Port ?? _settings.BridgePort;
        var list = new List<string> { $"http://127.0.0.1:{port}" };
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var b = addr.Address.GetAddressBytes();
                    if (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                    {
                        list.Add($"http://{addr.Address}:{port}");
                    }
                }
            }
        }
        catch { }
        return list;
    }

    private void RefreshProfilesCombo()
    {
        _cbProfiles.Items.Clear();
        foreach (var p in _settings.Profiles)
        {
            _cbProfiles.Items.Add(p);
        }
        _cbProfiles.SelectedItem = _settings.ActiveProfile;
    }

    private void ApplyFormToSettings()
    {
        _settings.FilesPermission = (PermissionLevel)_cbFiles.SelectedItem!;
        _settings.ExecPermission = (PermissionLevel)_cbExec.SelectedItem!;
        _settings.DesktopCuaPermission = (PermissionLevel)_cbCua.SelectedItem!;
        _settings.ConnectorsPermission = (PermissionLevel)_cbConnectors.SelectedItem!;
        _settings.RequireHumanApproval = _chkApproval.Checked;
        _settings.WorkspaceScopeEnabled = _chkWorkspace.Checked;
        _settings.WorkspaceRootPath = _txtWorkspace.Text.Trim();
        _settings.SystemServeEnabled = _chkServe.Checked;
        ApplyRuleEdits();

        if (_cbProfiles.SelectedItem is string prof)
        {
            _settings.ActiveProfile = prof;
        }
        _settings.CloseToTray = _chkCloseToTray.Checked;
        _settings.BridgePort = (int)_numPort.Value;
        _settings.MuseLoginEmail = _txtLoginEmail.Text.Trim();
        _settings.OtpHelperBaseUrl = _txtOtpHelperUrl.Text.Trim();

        _settings.CuaApiBaseUrl = _txtCuaBaseUrl.Text.Trim();
        _settings.CuaModel = _txtCuaModel.Text.Trim();
        _settings.CuaApiKey = _txtCuaApiKey.Text;
        _settings.Normalize();
    }

    private void SaveAndClose()
    {
        // Hotkeys first: a combination owned by another program must keep the dialog open.
        var bindings = CollectHotkeyBindings();
        string? hotkeyProblem = HotkeyParser.ValidateBindings(bindings);
        if (hotkeyProblem is null && _tryApplyHotkeys is not null)
        {
            hotkeyProblem = _tryApplyHotkeys(bindings);
        }
        if (hotkeyProblem is not null)
        {
            SwitchTab(HotkeysTab);
            _lblHotkeyStatus.ForeColor = ThemeColors.Warning;
            _lblHotkeyStatus.Text = hotkeyProblem;
            MessageBox.Show(this, hotkeyProblem, "Muse 快捷键", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _settings.Hotkeys = bindings;

        ApplyFormToSettings();
        _settings.Save(_dataDir);

        bool portChanged = _settings.BridgePort != _initialPort;
        bool profileChanged = !_settings.ActiveProfile.Equals(_initialProfile, StringComparison.OrdinalIgnoreCase);
        _onSaved(portChanged, profileChanged);
        Close();
    }

    // UseMnemonic = false: titles such as "Desktop & Bridge Port" must show their "&".
    private static Label SectionTitle(string text, int x, int y) => new()
    {
        Text = text,
        Location = new Point(x, y),
        AutoSize = true,
        UseMnemonic = false,
        ForeColor = ThemeColors.Accent,
        Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
    };

    private static Label MutedLabel(string text, int x, int y, int height = 22) => new()
    {
        Text = text,
        Location = new Point(x, y),
        Size = new Size(820, height),
        UseMnemonic = false,
        ForeColor = ThemeColors.TextMuted,
        Font = new Font("Segoe UI", 8.8f),
    };

    private static Label SmallLabel(string text, int x, int y) => new()
    {
        Text = text,
        Location = new Point(x, y),
        AutoSize = true,
        UseMnemonic = false,
        ForeColor = ThemeColors.TextMuted,
        Font = new Font("Segoe UI", 8.5f),
    };

    private static TextBox SmallTextBox(string text, int x, int y, int width) => new()
    {
        Text = text,
        Location = new Point(x, y),
        Width = width,
        BackColor = ThemeColors.BgSurface,
        ForeColor = ThemeColors.TextPrimary,
        BorderStyle = BorderStyle.FixedSingle,
        Font = new Font("Segoe UI", 8.5f),
    };

    private static ModernButton SmallActionBtn(string text, Action onClick)
    {
        var btn = new ModernButton
        {
            Text = text,
            Size = new Size(110, 28),
            CornerRadius = 7,
            NormalBackColor = ThemeColors.BgSurface,
            HoverBackColor = ThemeColors.BgElevated,
            Font = new Font("Segoe UI", 8.5f),
            Margin = new Padding(0, 0, 8, 0),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
