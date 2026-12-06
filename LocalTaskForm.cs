using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MuseDesktop;

/// <summary>
/// Track 8: Local task entry dialog — run a Muse task scoped to a chosen Windows folder
/// via POST /chat/stream targeting this Windows Device Node.
/// </summary>
public sealed class LocalTaskForm : Form
{
    private readonly AppSettings _settings;
    private readonly string _dataDir;
    private readonly SessionTokenVault _vault;
    private readonly WindowsNodeHost _nodeHost;

    private readonly TextBox _txtFolder;
    private readonly CheckBox _chkScope;
    private readonly TextBox _txtPrompt;
    private readonly TextBox _txtOutput;
    private readonly ModernButton _btnRun;
    private readonly ModernButton _btnCancel;
    private CancellationTokenSource? _runCts;

    public LocalTaskForm(
        AppSettings settings,
        string dataDir,
        SessionTokenVault vault,
        WindowsNodeHost nodeHost)
    {
        _settings = settings;
        _dataDir = dataDir;
        _vault = vault;
        _nodeHost = nodeHost;

        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;

        Text = "Muse — 本机任务 (Track 8)";
        Size = new Size(760, 560);
        MinimumSize = new Size(600, 440);
        StartPosition = FormStartPosition.CenterParent;
        DwmHelper.ApplyDarkTheme(this);

        var lblScope = new Label
        {
            Text = "工作目录 (Workspace Scope):",
            Location = new Point(16, 16),
            AutoSize = true,
            UseMnemonic = false,
            ForeColor = ThemeColors.TextPrimary,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
        };
        Controls.Add(lblScope);

        _txtFolder = new TextBox
        {
            Location = new Point(16, 42),
            Size = new Size(560, 26),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            Text = string.IsNullOrWhiteSpace(_settings.WorkspaceRootPath)
                ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
                : _settings.WorkspaceRootPath,
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 9.5f),
        };
        Controls.Add(_txtFolder);

        var btnBrowse = new ModernButton
        {
            Text = "选择文件夹…",
            Location = new Point(584, 40),
            Size = new Size(140, 28),
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
            CornerRadius = 7,
            NormalBackColor = ThemeColors.BgSurface,
            HoverBackColor = ThemeColors.BgElevated,
            ForeColor = ThemeColors.TextPrimary,
        };
        btnBrowse.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { SelectedPath = _txtFolder.Text };
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                _txtFolder.Text = dlg.SelectedPath;
            }
        };
        Controls.Add(btnBrowse);

        _chkScope = new CheckBox
        {
            Text = "将文件/命令沙箱限定在此目录（推荐）",
            Location = new Point(16, 74),
            AutoSize = true,
            Checked = true,
            UseMnemonic = false,
            ForeColor = ThemeColors.TextMuted,
            Font = new Font("Segoe UI", 9f),
        };
        Controls.Add(_chkScope);

        var lblPrompt = new Label
        {
            Text = "任务指令 (发送至官方 Muse 并在本机节点执行):",
            Location = new Point(16, 106),
            AutoSize = true,
            UseMnemonic = false,
            ForeColor = ThemeColors.TextPrimary,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
        };
        Controls.Add(lblPrompt);

        _txtPrompt = new TextBox
        {
            Location = new Point(16, 132),
            Size = new Size(708, 72),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            Multiline = true,
            PlaceholderText = "例如：读取当前目录的 README.md，在桌面创建一个 summary.txt 总结要点",
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 9.5f),
        };
        Controls.Add(_txtPrompt);

        _btnRun = new ModernButton
        {
            Text = "发送并执行",
            Location = new Point(16, 214),
            Size = new Size(132, 32),
            CornerRadius = 7,
            NormalBackColor = ThemeColors.Accent,
            HoverBackColor = ThemeColors.AccentHover,
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
        };
        _btnRun.Click += async (_, _) => await RunTaskAsync();
        Controls.Add(_btnRun);

        _btnCancel = new ModernButton
        {
            Text = "停止",
            Location = new Point(158, 214),
            Size = new Size(88, 32),
            CornerRadius = 7,
            NormalBackColor = ThemeColors.BgSurface,
            HoverBackColor = Color.FromArgb(140, 45, 45),
            ForeColor = ThemeColors.TextPrimary,
            Enabled = false,
        };
        _btnCancel.Click += (_, _) => _runCts?.Cancel();
        Controls.Add(_btnCancel);

        _txtOutput = new TextBox
        {
            Location = new Point(16, 256),
            Size = new Size(708, 250),
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = ThemeColors.BgSurface,
            ForeColor = ThemeColors.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Cascadia Mono", 9f),
        };
        Controls.Add(_txtOutput);

        ResumeLayout(false);
        PerformLayout();
        FormClosing += (_, _) => _runCts?.Cancel();
    }

    private async Task RunTaskAsync()
    {
        string prompt = _txtPrompt.Text.Trim();
        if (string.IsNullOrEmpty(prompt))
        {
            AppendLine("[提示] 请输入任务指令。");
            return;
        }
        if (!_vault.HasAnyCredentials)
        {
            AppendLine("[错误] 尚未捕获官方 muse.ai 会话凭证，请先在主窗口登录。");
            return;
        }

        if (_chkScope.Checked && !string.IsNullOrWhiteSpace(_txtFolder.Text))
        {
            _settings.WorkspaceScopeEnabled = true;
            _settings.WorkspaceRootPath = _txtFolder.Text.Trim();
            _settings.Save(_dataDir);
        }

        _btnRun.Enabled = false;
        _btnCancel.Enabled = true;
        _txtOutput.Clear();
        _runCts = new CancellationTokenSource();

        try
        {
            if (_nodeHost.Status != "Online")
            {
                AppendLine($"正在连接 Windows 设备节点 ({_nodeHost.NodeId})...");
                await _nodeHost.StartAsync(_vault.GetAbraToken(), _runCts.Token);
                AppendLine($"节点已上线 (VM: {_nodeHost.ConnectedVmName})。");
            }

            AppendLine($"> {prompt}\r\n");
            await _nodeHost.StreamTaskAsync(prompt, null, rawLine =>
            {
                if (IsDisposed) return;
                BeginInvoke(new Action(() =>
                {
                    var ev = LocalTaskRunner.ParseEventLine(rawLine);
                    if (ev.Kind == "delta") _txtOutput.AppendText(ev.Text);
                    else if (!string.IsNullOrEmpty(ev.Text)) AppendLine(ev.Text);
                }));
            }, _runCts.Token);
            AppendLine("\r\n[任务流结束]");
        }
        catch (OperationCanceledException)
        {
            AppendLine("\r\n[已取消]");
        }
        catch (Exception ex)
        {
            AppendLine("\r\n[错误] " + ex.Message);
        }
        finally
        {
            _btnRun.Enabled = true;
            _btnCancel.Enabled = false;
            _runCts?.Dispose();
            _runCts = null;
        }
    }

    private void AppendLine(string line) => _txtOutput.AppendText(line + Environment.NewLine);
}
