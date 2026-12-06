using System;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MuseDesktop;

/// <summary>
/// Shared Windows 11 dark-mode color palette for Muse Desktop v3.0.
/// </summary>
internal static class ThemeColors
{
    public static readonly Color BgWindow = Color.FromArgb(14, 18, 26);       // #0E121A
    public static readonly Color BgSidebar = Color.FromArgb(18, 23, 34);      // #121722
    public static readonly Color BgSurface = Color.FromArgb(26, 33, 48);      // #1A2130
    public static readonly Color BgElevated = Color.FromArgb(35, 44, 63);     // #232C3F
    public static readonly Color BorderSubtle = Color.FromArgb(45, 56, 79);   // #2D384F
    public static readonly Color Accent = Color.FromArgb(79, 140, 255);       // #4F8CFF
    public static readonly Color AccentHover = Color.FromArgb(107, 160, 255); // #6BA0FF
    public static readonly Color Success = Color.FromArgb(34, 197, 94);       // #22C55E
    public static readonly Color Warning = Color.FromArgb(245, 158, 11);      // #F59E0B
    public static readonly Color Danger = Color.FromArgb(239, 68, 68);        // #EF4444
    public static readonly Color TextPrimary = Color.FromArgb(241, 245, 249); // #F1F5F9
    public static readonly Color TextMuted = Color.FromArgb(148, 163, 184);   // #94A3B8
}

/// <summary>
/// Applies Windows 11 DWM immersive dark mode, rounded corners, and caption coloring.
/// </summary>
internal static class DwmHelper
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_CAPTION_COLOR = 35;

    private const int DWMWCP_ROUND = 2;
    private const int CAPTION_COLOR_BGR = 0x001A120E; // #0E121A in COLORREF (0x00BBGGRR)

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private static readonly string PreferredIconFontName = ResolveIconFontName();

    private static string ResolveIconFontName()
    {
        try
        {
            if (FontFamily.Families.Any(f =>
                f.Name.Equals("Segoe Fluent Icons", StringComparison.OrdinalIgnoreCase)))
            {
                return "Segoe Fluent Icons";
            }
        }
        catch { }
        return "Segoe MDL2 Assets";
    }

    public static Font CreateIconFont(float size = 14f) => new(PreferredIconFontName, size);

    public static void ApplyDarkTheme(Form form, bool rounded = true)
    {
        form.BackColor = ThemeColors.BgWindow;
        form.ForeColor = ThemeColors.TextPrimary;

        void ApplyNow()
        {
            if (!form.IsHandleCreated) return;
            var hwnd = form.Handle;
            try
            {
                int dark = 1;
                if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int)) != 0)
                {
                    DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref dark, sizeof(int));
                }
            }
            catch { }

            if (rounded)
            {
                try
                {
                    int corner = DWMWCP_ROUND;
                    DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
                }
                catch { }
            }

            try
            {
                int caption = CAPTION_COLOR_BGR;
                DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
            }
            catch { }
        }

        if (form.IsHandleCreated)
        {
            ApplyNow();
        }
        form.HandleCreated += (_, _) => ApplyNow();
    }
}
