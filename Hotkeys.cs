using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MuseDesktop;

public enum HotkeyScope
{
    /// <summary>System-wide via RegisterHotKey; works while Muse is hidden in the tray.</summary>
    Global,

    /// <summary>Only while a Muse window has focus (ProcessCmdKey, fed by WebView2 accelerator keys).</summary>
    InApp,
}

public sealed record HotkeyAction(string Id, string DisplayName, HotkeyScope Scope, string DefaultBinding);

/// <summary>
/// One key combination. <see cref="Modifiers"/> holds Control / Shift / Alt only; the Windows key
/// is a separate flag because <see cref="Keys"/> has no Win modifier.
/// </summary>
public readonly record struct HotkeyChord(Keys Modifiers, Keys Key, bool Win)
{
    public static readonly HotkeyChord None = default;

    public bool IsEmpty => Key == Keys.None;
    public bool Ctrl => (Modifiers & Keys.Control) != 0;
    public bool Shift => (Modifiers & Keys.Shift) != 0;
    public bool Alt => (Modifiers & Keys.Alt) != 0;

    /// <summary>The keyData value WinForms passes to ProcessCmdKey for this chord.</summary>
    public Keys KeyData => Modifiers | Key;

    /// <summary>MOD_ALT / MOD_CONTROL / MOD_SHIFT / MOD_WIN flags for RegisterHotKey.</summary>
    public uint NativeModifiers => (Alt ? 0x0001u : 0) | (Ctrl ? 0x0002u : 0) | (Shift ? 0x0004u : 0) | (Win ? 0x0008u : 0);

    public uint VirtualKey => (uint)Key;

    /// <summary>Builds a chord from the raw RegisterHotKey values that v3.0 settings stored.</summary>
    public static HotkeyChord FromNative(uint nativeModifiers, uint virtualKey)
    {
        Keys mods = Keys.None;
        if ((nativeModifiers & 0x0001) != 0) mods |= Keys.Alt;
        if ((nativeModifiers & 0x0002) != 0) mods |= Keys.Control;
        if ((nativeModifiers & 0x0004) != 0) mods |= Keys.Shift;
        return new HotkeyChord(mods, (Keys)virtualKey & Keys.KeyCode, (nativeModifiers & 0x0008) != 0);
    }

    public override string ToString() => HotkeyParser.Format(this);
}

/// <summary>Every rebindable shortcut, its scope and its default.</summary>
public static class HotkeyCatalog
{
    public const string QuickChat = "quick_chat";
    public const string ToggleSite = "toggle_site";
    public const string SaveClip = "save_clip";
    public const string OpenSettings = "open_settings";
    public const string Reload = "reload";
    public const string GoBack = "go_back";
    public const string GoForward = "go_forward";
    public const string GoHome = "go_home";
    public const string ZoomIn = "zoom_in";
    public const string ZoomOut = "zoom_out";
    public const string ZoomReset = "zoom_reset";

    public static readonly IReadOnlyList<HotkeyAction> Actions = new[]
    {
        new HotkeyAction(QuickChat, "呼出 / 隐藏 Quick Access 悬浮窗", HotkeyScope.Global, "Ctrl+Shift+Space"),
        new HotkeyAction(ToggleSite, "切换 muse.ai ↔ meta.ai", HotkeyScope.InApp, "Ctrl+Shift+M"),
        new HotkeyAction(SaveClip, "剪贴板文本存为 Muse Clips", HotkeyScope.InApp, "Ctrl+Shift+S"),
        new HotkeyAction(OpenSettings, "打开设置", HotkeyScope.InApp, "Ctrl+Comma"),
        new HotkeyAction(Reload, "刷新页面", HotkeyScope.InApp, "F5"),
        new HotkeyAction(GoBack, "后退", HotkeyScope.InApp, "Alt+Left"),
        new HotkeyAction(GoForward, "前进", HotkeyScope.InApp, "Alt+Right"),
        new HotkeyAction(GoHome, "回到当前站点首页", HotkeyScope.InApp, "Alt+Home"),
        new HotkeyAction(ZoomIn, "页面放大", HotkeyScope.InApp, "Ctrl+Plus"),
        new HotkeyAction(ZoomOut, "页面缩小", HotkeyScope.InApp, "Ctrl+Minus"),
        new HotkeyAction(ZoomReset, "重置缩放", HotkeyScope.InApp, "Ctrl+0"),
    };

    public static HotkeyAction? Find(string id) => Actions.FirstOrDefault(a => a.Id == id);

    public static Dictionary<string, string> Defaults() => Actions.ToDictionary(a => a.Id, a => a.DefaultBinding);
}

/// <summary>Parses, formats and validates shortcut text such as "Ctrl+Shift+Space".</summary>
public static class HotkeyParser
{
    // First entry per key is the display name; later entries are accepted aliases.
    private static readonly (string Name, Keys Key)[] NamedKeys =
    {
        ("Space", Keys.Space), ("Enter", Keys.Enter), ("Return", Keys.Enter), ("Tab", Keys.Tab),
        ("Esc", Keys.Escape), ("Escape", Keys.Escape), ("Backspace", Keys.Back),
        ("Delete", Keys.Delete), ("Del", Keys.Delete), ("Insert", Keys.Insert), ("Ins", Keys.Insert),
        ("Home", Keys.Home), ("End", Keys.End),
        ("PageUp", Keys.PageUp), ("PgUp", Keys.PageUp), ("PageDown", Keys.PageDown), ("PgDn", Keys.PageDown),
        ("Left", Keys.Left), ("Right", Keys.Right), ("Up", Keys.Up), ("Down", Keys.Down),
        ("Plus", Keys.Oemplus), ("=", Keys.Oemplus), ("Minus", Keys.OemMinus), ("-", Keys.OemMinus),
        ("Comma", Keys.Oemcomma), (",", Keys.Oemcomma), ("Period", Keys.OemPeriod), (".", Keys.OemPeriod),
        ("Slash", Keys.OemQuestion), ("/", Keys.OemQuestion), ("Semicolon", Keys.OemSemicolon), (";", Keys.OemSemicolon),
        ("Quote", Keys.OemQuotes), ("'", Keys.OemQuotes), ("Backquote", Keys.Oemtilde), ("`", Keys.Oemtilde),
        ("LeftBracket", Keys.OemOpenBrackets), ("[", Keys.OemOpenBrackets),
        ("RightBracket", Keys.OemCloseBrackets), ("]", Keys.OemCloseBrackets),
        ("Backslash", Keys.OemPipe), ("\\", Keys.OemPipe),
        ("NumAdd", Keys.Add), ("NumSubtract", Keys.Subtract), ("NumMultiply", Keys.Multiply),
        ("NumDivide", Keys.Divide), ("NumDecimal", Keys.Decimal),
        ("PrintScreen", Keys.PrintScreen), ("Pause", Keys.Pause),
    };

    private static readonly HotkeyChord[] Reserved =
    {
        new(Keys.Control, Keys.C, false), new(Keys.Control, Keys.V, false), new(Keys.Control, Keys.X, false),
        new(Keys.Control, Keys.A, false), new(Keys.Control, Keys.Z, false), new(Keys.Control, Keys.Y, false),
        new(Keys.Alt, Keys.F4, false), new(Keys.Alt, Keys.Tab, false), new(Keys.Control, Keys.Escape, false),
        new(Keys.Control | Keys.Shift, Keys.Escape, false),
    };

    /// <summary>
    /// Parses shortcut text. Empty text or "None" parses to <see cref="HotkeyChord.None"/> (action disabled).
    /// </summary>
    public static bool TryParse(string? text, out HotkeyChord chord)
    {
        chord = HotkeyChord.None;
        if (string.IsNullOrWhiteSpace(text) || text.Trim().Equals("None", StringComparison.OrdinalIgnoreCase)) return true;

        string t = text.Trim();
        if (t.EndsWith("++", StringComparison.Ordinal)) t = t[..^1] + "Plus"; // "Ctrl++" → "Ctrl+Plus"
        var parts = t.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        Keys mods = Keys.None;
        bool win = false;
        Keys key = Keys.None;
        foreach (var part in parts)
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control":
                    mods |= Keys.Control;
                    continue;
                case "shift":
                    mods |= Keys.Shift;
                    continue;
                case "alt":
                    mods |= Keys.Alt;
                    continue;
                case "win" or "windows":
                    win = true;
                    continue;
            }
            if (key != Keys.None || !TryParseKey(part, out key)) return false;
        }
        if (key == Keys.None) return false;

        chord = new HotkeyChord(mods, key, win);
        return true;
    }

    public static string Format(HotkeyChord chord)
    {
        if (chord.IsEmpty) return "";
        string mods = FormatModifiers(chord.Modifiers, chord.Win);
        return mods.Length == 0 ? KeyName(chord.Key) : mods + "+" + KeyName(chord.Key);
    }

    public static string FormatModifiers(Keys modifiers, bool win)
    {
        var names = new List<string>(4);
        if ((modifiers & Keys.Control) != 0) names.Add("Ctrl");
        if ((modifiers & Keys.Alt) != 0) names.Add("Alt");
        if ((modifiers & Keys.Shift) != 0) names.Add("Shift");
        if (win) names.Add("Win");
        return string.Join("+", names);
    }

    public static bool IsModifierKey(Keys key) => key is Keys.None or Keys.ShiftKey or Keys.ControlKey or Keys.Menu
        or Keys.LShiftKey or Keys.RShiftKey or Keys.LControlKey or Keys.RControlKey or Keys.LMenu or Keys.RMenu
        or Keys.LWin or Keys.RWin;

    /// <summary>Maps numeric-keypad keys onto the main-keyboard keys they mirror (NumAdd → Plus, Num0 → 0).</summary>
    public static Keys NormalizeNumpad(Keys keyData)
    {
        Keys key = keyData & Keys.KeyCode;
        Keys mapped = key switch
        {
            Keys.Add => Keys.Oemplus,
            Keys.Subtract => Keys.OemMinus,
            >= Keys.NumPad0 and <= Keys.NumPad9 => Keys.D0 + (key - Keys.NumPad0),
            _ => key,
        };
        return (keyData & Keys.Modifiers) | mapped;
    }

    /// <summary>Returns why <paramref name="chord"/> cannot be used for <paramref name="action"/>, or null if it can.</summary>
    public static string? Validate(HotkeyAction action, HotkeyChord chord)
    {
        if (chord.IsEmpty) return null;
        if (IsModifierKey(chord.Key)) return "请再按一个非修饰键（字母、数字、F1–F24 等）。";

        bool functionKey = chord.Key is >= Keys.F1 and <= Keys.F24;
        if (action.Scope == HotkeyScope.Global)
        {
            if (!(chord.Ctrl || chord.Alt || chord.Win || functionKey))
            {
                return "全局快捷键需包含 Ctrl、Alt 或 Win（或使用 F1–F24），否则会吞掉正常输入。";
            }
        }
        else
        {
            if (chord.Win) return "窗口内快捷键不能使用 Win 键（Windows 会先拦截）。";
            if (!(chord.Ctrl || chord.Alt || functionKey))
            {
                return "窗口内快捷键需包含 Ctrl 或 Alt（或使用 F1–F24），网页获得焦点时才能触发。";
            }
        }

        var normalized = chord with { Key = NormalizeNumpad(chord.Key) };
        if (Reserved.Contains(normalized)) return $"{chord} 是系统或编辑保留组合键，请换一个。";
        return null;
    }

    /// <summary>Pairs of actions bound to the same combination (numeric-keypad twins count as the same).</summary>
    public static List<(string A, string B)> FindConflicts(IReadOnlyDictionary<string, HotkeyChord> chords)
    {
        var seen = new Dictionary<(Keys, bool), string>();
        var conflicts = new List<(string, string)>();
        foreach (var action in HotkeyCatalog.Actions)
        {
            if (!chords.TryGetValue(action.Id, out var chord) || chord.IsEmpty) continue;
            var key = (NormalizeNumpad(chord.KeyData), chord.Win);
            if (seen.TryGetValue(key, out var other)) conflicts.Add((other, action.Id));
            else seen[key] = action.Id;
        }
        return conflicts;
    }

    /// <summary>Checks a full action → text map; returns the first problem in user-facing wording, or null.</summary>
    public static string? ValidateBindings(IReadOnlyDictionary<string, string> bindings)
    {
        var chords = new Dictionary<string, HotkeyChord>();
        foreach (var action in HotkeyCatalog.Actions)
        {
            string text = bindings.TryGetValue(action.Id, out var t) ? t : "";
            if (!TryParse(text, out var chord)) return $"「{action.DisplayName}」的快捷键无法识别：{text}";
            string? problem = Validate(action, chord);
            if (problem is not null) return $"「{action.DisplayName}」：{problem}";
            chords[action.Id] = chord;
        }

        var conflict = FindConflicts(chords).FirstOrDefault();
        if (conflict != default)
        {
            return $"「{HotkeyCatalog.Find(conflict.A)!.DisplayName}」与「{HotkeyCatalog.Find(conflict.B)!.DisplayName}」" +
                   $"都绑定了 {chords[conflict.A]}。";
        }
        return null;
    }

    private static bool TryParseKey(string token, out Keys key)
    {
        key = Keys.None;
        if (token.Length == 1 && char.IsAsciiLetter(token[0]))
        {
            key = Keys.A + (char.ToUpperInvariant(token[0]) - 'A');
            return true;
        }
        if (token.Length == 1 && char.IsAsciiDigit(token[0]))
        {
            key = Keys.D0 + (token[0] - '0');
            return true;
        }
        if (token.Length == 4 && token.StartsWith("Num", StringComparison.OrdinalIgnoreCase) && char.IsAsciiDigit(token[3]))
        {
            key = Keys.NumPad0 + (token[3] - '0');
            return true;
        }
        if (token.Length is 2 or 3 && (token[0] is 'F' or 'f') && int.TryParse(token[1..], out int fn) && fn is >= 1 and <= 24)
        {
            key = Keys.F1 + (fn - 1);
            return true;
        }
        foreach (var (name, k) in NamedKeys)
        {
            if (name.Equals(token, StringComparison.OrdinalIgnoreCase))
            {
                key = k;
                return true;
            }
        }
        // Raw Keys enum names ("Oemplus", "NumPad5") round-trip too.
        if (Enum.TryParse(token, ignoreCase: true, out Keys parsed) && !int.TryParse(token, out _) &&
            (parsed & Keys.Modifiers) == 0 && Enum.IsDefined(parsed) && !IsModifierKey(parsed))
        {
            key = parsed;
            return true;
        }
        return false;
    }

    private static string KeyName(Keys key)
    {
        if (key is >= Keys.A and <= Keys.Z) return ((char)('A' + (key - Keys.A))).ToString();
        if (key is >= Keys.D0 and <= Keys.D9) return ((char)('0' + (key - Keys.D0))).ToString();
        if (key is >= Keys.NumPad0 and <= Keys.NumPad9) return "Num" + (key - Keys.NumPad0);
        if (key is >= Keys.F1 and <= Keys.F24) return "F" + (key - Keys.F1 + 1);
        foreach (var (name, k) in NamedKeys)
        {
            if (k == key) return name;
        }
        return key.ToString();
    }
}

/// <summary>
/// Read-only box that records the next key combination pressed while it has focus.
/// Backspace or Delete on its own clears the binding (disables the action).
/// </summary>
internal sealed class HotkeyBox : TextBox
{
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;
    private const string EmptyText = "（未设置）";

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    private HotkeyChord _chord;

    public event EventHandler? ChordChanged;

    public HotkeyBox()
    {
        ReadOnly = true;
        ShortcutsEnabled = false;
        Cursor = Cursors.Hand;
        TextAlign = HorizontalAlignment.Center;
        Text = EmptyText;
    }

    public HotkeyChord Chord
    {
        get => _chord;
        set
        {
            _chord = value;
            Text = value.IsEmpty ? EmptyText : value.ToString();
            ChordChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    // Plain Tab / Shift+Tab still move focus so the page stays keyboard-navigable.
    protected override bool IsInputKey(Keys keyData) => keyData != Keys.Tab && keyData != (Keys.Shift | Keys.Tab);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        e.Handled = true;
        e.SuppressKeyPress = true;

        Keys mods = e.Modifiers & (Keys.Control | Keys.Shift | Keys.Alt);
        bool win = GetKeyState(VK_LWIN) < 0 || GetKeyState(VK_RWIN) < 0;
        if (mods == Keys.None && !win && e.KeyCode is Keys.Back or Keys.Delete)
        {
            Chord = HotkeyChord.None;
            return;
        }
        if (HotkeyParser.IsModifierKey(e.KeyCode))
        {
            string held = HotkeyParser.FormatModifiers(mods, win);
            Text = held.Length == 0 ? EmptyText : held + "+…";
            return;
        }
        Chord = new HotkeyChord(mods, e.KeyCode, win);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (HotkeyParser.IsModifierKey(e.KeyCode))
        {
            Text = _chord.IsEmpty ? EmptyText : _chord.ToString(); // released modifiers only: show the saved chord again
        }
        base.OnKeyUp(e);
    }

    protected override void OnLostFocus(EventArgs e)
    {
        Text = _chord.IsEmpty ? EmptyText : _chord.ToString();
        base.OnLostFocus(e);
    }
}
