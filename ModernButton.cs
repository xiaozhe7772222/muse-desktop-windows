using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace MuseDesktop;

/// <summary>
/// Sleek Windows 11 rounded button with optional active indicator pill,
/// hover/pressed state transitions, and glyph + optional label rendering.
/// </summary>
public sealed class ModernButton : Button
{
    private bool _hover;
    private bool _pressed;
    private bool _isActive;

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive != value)
            {
                _isActive = value;
                Invalidate();
            }
        }
    }

    public int CornerRadius { get; set; } = 10;
    public Color ActiveAccentColor { get; set; } = ThemeColors.Accent;
    public Color NormalBackColor { get; set; } = Color.Transparent;
    public Color HoverBackColor { get; set; } = ThemeColors.BgElevated;
    public Color ActiveBackColor { get; set; } = ThemeColors.BgSurface;
    public string? SubLabel { get; set; }

    public ModernButton()
    {
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        BackColor = Color.Transparent;
        ForeColor = ThemeColors.TextPrimary;
        TabStop = false;
        UseVisualStyleBackColor = false;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor,
                 true);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        _pressed = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs mevent)
    {
        if (mevent.Button == MouseButtons.Left)
        {
            _pressed = true;
            Invalidate();
        }
        base.OnMouseDown(mevent);
    }

    protected override void OnMouseUp(MouseEventArgs mevent)
    {
        _pressed = false;
        Invalidate();
        base.OnMouseUp(mevent);
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        Invalidate();
        base.OnEnabledChanged(e);
    }

    private static GraphicsPath RoundedRect(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        int d = Math.Max(2, Math.Min(radius * 2, Math.Min(rect.Width, rect.Height)));
        var arc = new Rectangle(rect.Location, new Size(d, d));
        path.AddArc(arc, 180, 90);
        arc.X = rect.Right - d;
        path.AddArc(arc, 270, 90);
        arc.Y = rect.Bottom - d;
        path.AddArc(arc, 0, 90);
        arc.X = rect.Left;
        path.AddArc(arc, 90, 90);
        path.CloseFigure();
        return path;
    }

    // The first opaque background behind the button (its panels and forms are all opaque).
    private Color EffectiveParentBackColor()
    {
        for (Control? c = Parent; c is not null; c = c.Parent)
        {
            if (c.BackColor.A == 255) return c.BackColor;
        }
        return ThemeColors.BgWindow;
    }

    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        // Everything is painted in OnPaint, starting with an opaque fill.
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        // Fill the whole button first: a "transparent" button otherwise shows whatever another control
        // left in the shared double buffer (the overlapping tab captions seen at 150 % scaling).
        g.Clear(EffectiveParentBackColor());
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var rect = new Rectangle(1, 1, Math.Max(1, Width - 3), Math.Max(1, Height - 3));
        Color fill = NormalBackColor;
        if (Enabled)
        {
            if (_pressed)
            {
                fill = ControlPaint.Dark(HoverBackColor, 0.08f);
            }
            else if (_hover)
            {
                fill = HoverBackColor;
            }
            else if (_isActive)
            {
                fill = ActiveBackColor;
            }
        }

        using (var path = RoundedRect(rect, LogicalToDeviceUnits(CornerRadius)))
        {
            if (fill != Color.Transparent)
            {
                using var brush = new SolidBrush(fill);
                g.FillPath(brush, path);
            }

            if (_isActive || _hover)
            {
                var border = _isActive
                    ? Color.FromArgb(140, ActiveAccentColor)
                    : ThemeColors.BorderSubtle;
                using var pen = new Pen(border, 1f);
                g.DrawPath(pen, path);
            }
        }

        if (_isActive)
        {
            int pillWidth = LogicalToDeviceUnits(3);
            var pillRect = new Rectangle(pillWidth, Math.Max(6, Height / 4), pillWidth, Math.Max(8, Height / 2));
            using var pillPath = RoundedRect(pillRect, 2);
            using var accentBrush = new SolidBrush(ActiveAccentColor);
            g.FillPath(accentBrush, pillPath);
        }

        var textColor = !Enabled
            ? Color.FromArgb(90, 102, 124)
            : _isActive ? ThemeColors.TextPrimary : ForeColor;

        // One line, centred; text that does not fit ends in "…" instead of being cut on both sides.
        const TextFormatFlags flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                                      TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
        int pad = LogicalToDeviceUnits(4);
        if (!string.IsNullOrEmpty(SubLabel))
        {
            int sub = LogicalToDeviceUnits(16);
            var topRect = new Rectangle(pad, LogicalToDeviceUnits(4), Width - 2 * pad, Height - sub - LogicalToDeviceUnits(2));
            var subRect = new Rectangle(pad, Height - sub, Width - 2 * pad, LogicalToDeviceUnits(13));
            TextRenderer.DrawText(g, Text, Font, topRect, textColor, flags);
            using var subFont = new Font("Segoe UI", 7f, FontStyle.Regular);
            TextRenderer.DrawText(g, SubLabel, subFont, subRect, ThemeColors.TextMuted, flags);
        }
        else
        {
            TextRenderer.DrawText(g, Text, Font, new Rectangle(pad, 0, Width - 2 * pad, Height), textColor, flags);
        }
    }
}
