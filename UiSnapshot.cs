using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace MuseDesktop;

/// <summary>
/// <c>Muse.exe --ui-snapshot &lt;folder&gt;</c>: renders every Settings tab and the approval dialog to PNG
/// files at this PC's real DPI, with the windows placed beyond the right edge of the desktop so nothing
/// flashes on screen. Lets agents check layout (clipping, overlap) without clicking through the UI.
/// </summary>
internal static class UiSnapshot
{
    private const uint PwRenderFullContent = 2;

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    public static int Run(string outDir)
    {
        ApplicationConfiguration.Initialize();
        Directory.CreateDirectory(outDir);
        string dataDir = Path.Combine(Path.GetTempPath(), "MuseDesktop_UiSnapshot_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dataDir);
        try
        {
            var settings = new AppSettings();
            settings.Normalize();
            CommandRules.Set(settings, "system.run", "git.exe", CommandRuleDecision.AlwaysAllow);
            CommandRules.Set(settings, "files.trash", null, CommandRuleDecision.AlwaysDeny);

            var gate = new PermissionGate();
            var node = new WindowsNodeHost(dataDir, settings, gate);
            SeedChanges(node, dataDir);

            var offscreen = new Point(SystemInformation.VirtualScreen.Right + 400, SystemInformation.VirtualScreen.Top);
            using (var form = new SettingsForm(dataDir, settings, gate, null, null, node, null, (_, _) => { }))
            {
                Prepare(form, offscreen);
                for (int tab = 0; tab < SettingsForm.TabCountForSnapshot; tab++)
                {
                    form.SelectTab(tab);
                    Pump(250);
                    Capture(form, Path.Combine(outDir, $"settings-tab{tab}.png"));
                    form.ScrollPageToEnd(tab);
                    Pump(250);
                    Capture(form, Path.Combine(outDir, $"settings-tab{tab}-end.png"));
                }
                form.Close();
            }

            var request = new ApprovalRequest(CapabilityDomain.Exec, "system.run_shell", "exec:powershell",
                "Execute PowerShell script", "Command: system.run_shell\n\nParameters:\n{\"script\":\"Get-ChildItem ~\\\\Desktop\"}",
                OfferPersistentRule: true, RuleTarget: "system.run_shell");
            using (var dialog = ApprovalDialog.CreateForSnapshot(request))
            {
                Prepare(dialog, offscreen);
                Capture(dialog, Path.Combine(outDir, "approval.png"));
                dialog.Close();
            }

            Console.WriteLine($"UI snapshots written to {outDir} (DPI {new Form().DeviceDpi}).");
            return 0;
        }
        finally
        {
            try { Directory.Delete(dataDir, recursive: true); } catch { }
        }
    }

    private static void SeedChanges(WindowsNodeHost node, string dataDir)
    {
        string sample = Path.Combine(dataDir, "sample.txt");
        File.WriteAllText(sample, "before");
        var modified = node.Checkpoints.BeforeWrite("files.write", sample);
        File.WriteAllText(sample, "after");
        node.Checkpoints.Commit(modified);
        var created = node.Checkpoints.BeforeWrite("files.write", Path.Combine(dataDir, "new-report.md"));
        node.Checkpoints.Commit(created);
    }

    private static void Prepare(Form form, Point location)
    {
        form.StartPosition = FormStartPosition.Manual;
        form.Location = location;
        form.ShowInTaskbar = false;
        form.Show();
        Pump(400);
    }

    private static void Capture(Form form, string path)
    {
        using var bitmap = new Bitmap(form.Width, form.Height);
        using (var g = Graphics.FromImage(bitmap))
        {
            IntPtr hdc = g.GetHdc();
            try
            {
                PrintWindow(form.Handle, hdc, PwRenderFullContent);
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }
        bitmap.Save(path, ImageFormat.Png);
    }

    private static void Pump(int milliseconds)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < milliseconds)
        {
            Application.DoEvents();
            Thread.Sleep(15);
        }
    }
}
