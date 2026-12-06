using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MuseDesktop;

/// <summary>
/// Child popup window for WebView2 NewWindowRequested events (e.g. Meta OAuth),
/// sharing the parent's CoreWebView2Environment so window.opener and cookies stay intact.
/// </summary>
public sealed class PopupWebForm : Form
{
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };

    private PopupWebForm()
    {
        Text = "Muse — 登录与授权";
        Width = 960;
        Height = 720;
        MinimumSize = new Size(460, 420);
        StartPosition = FormStartPosition.CenterScreen;
        DwmHelper.ApplyDarkTheme(this);
        Controls.Add(_web);
    }

    public static async Task AttachAsync(
        CoreWebView2Environment env,
        CoreWebView2NewWindowRequestedEventArgs args,
        Func<string?, bool> isMicAllowedOrigin)
    {
        var deferral = args.GetDeferral();
        PopupWebForm? popup = null;
        try
        {
            popup = new PopupWebForm();
            popup.Show();
            await popup._web.EnsureCoreWebView2Async(env);

            var core = popup._web.CoreWebView2
                ?? throw new InvalidOperationException("Popup CoreWebView2 unavailable.");

            core.Settings.AreDevToolsEnabled = false;
            core.DocumentTitleChanged += (_, _) =>
            {
                if (!popup.IsDisposed && !string.IsNullOrWhiteSpace(core.DocumentTitle))
                {
                    popup.Text = core.DocumentTitle + " — Muse";
                }
            };
            core.PermissionRequested += (_, permArgs) =>
            {
                if (permArgs.PermissionKind == CoreWebView2PermissionKind.Microphone &&
                    isMicAllowedOrigin(permArgs.Uri))
                {
                    permArgs.State = CoreWebView2PermissionState.Allow;
                    permArgs.Handled = true;
                }
            };
            core.NewWindowRequested += (_, nestedArgs) =>
            {
                _ = AttachAsync(env, nestedArgs, isMicAllowedOrigin);
            };
            core.WindowCloseRequested += (_, _) =>
            {
                if (!popup.IsDisposed) popup.Close();
            };

            args.NewWindow = core;
            args.Handled = true;
        }
        catch
        {
            popup?.Dispose();
            if (!string.IsNullOrEmpty(args.Uri))
            {
                args.Handled = false;
            }
        }
        finally
        {
            deferral.Complete();
        }
    }
}
