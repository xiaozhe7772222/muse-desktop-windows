using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MuseDesktop;

/// <summary>
/// Windows native port of Meta's official MIT metacua (03_use_cases/13_macos_cua).
/// Maps 0..1000 normalized coordinates to primary display pixels, executes
/// single and batched computer.computer GUI actions via Win32 SendInput,
/// captures primary-screen PNG screenshots, and can run the Look-Act-Look
/// agent loop against Muse Spark / OpenAI-compatible APIs.
/// </summary>
public static class WinCuaEngine
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x01000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const int WHEEL_DELTA = 120;

    [StructLayout(LayoutKind.Sequential)]
    internal struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamR;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    private static readonly HashSet<string> ValidActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "left_click", "right_click", "middle_click", "double_click", "triple_click",
        "left_press", "left_mouse_down", "left_mouse_up", "mouse_move",
        "left_click_drag", "scroll", "key", "type", "hold_key", "release_key",
        "wait", "screenshot",
    };

    private static readonly Dictionary<string, ushort> KeyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["lctrl"] = 0xA2, ["rctrl"] = 0xA3,
        ["shift"] = 0x10, ["lshift"] = 0xA0, ["rshift"] = 0xA1,
        ["alt"] = 0x12, ["option"] = 0x12, ["lalt"] = 0xA4, ["ralt"] = 0xA5,
        ["win"] = 0x5B, ["super"] = 0x5B, ["meta"] = 0x5B, ["command"] = 0x5B, ["cmd"] = 0x5B,
        ["return"] = 0x0D, ["enter"] = 0x0D,
        ["escape"] = 0x1B, ["esc"] = 0x1B,
        ["tab"] = 0x09,
        ["space"] = 0x20, [" "] = 0x20,
        ["backspace"] = 0x08, ["back"] = 0x08,
        ["delete"] = 0x2E, ["del"] = 0x2E,
        ["insert"] = 0x2D, ["ins"] = 0x2D,
        ["home"] = 0x24, ["end"] = 0x23,
        ["page_up"] = 0x21, ["pageup"] = 0x21, ["prior"] = 0x21,
        ["page_down"] = 0x22, ["pagedown"] = 0x22, ["next"] = 0x22,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27,
        ["caps_lock"] = 0x14, ["capslock"] = 0x14,
        ["print_screen"] = 0x2C, ["snapshot"] = 0x2C,
        ["f1"] = 0x70, ["f2"] = 0x71, ["f3"] = 0x72, ["f4"] = 0x73,
        ["f5"] = 0x74, ["f6"] = 0x75, ["f7"] = 0x76, ["f8"] = 0x77,
        ["f9"] = 0x78, ["f10"] = 0x79, ["f11"] = 0x7A, ["f12"] = 0x7B,
        ["minus"] = 0xBD, ["-"] = 0xBD,
        ["equal"] = 0xBB, ["plus"] = 0xBB, ["="] = 0xBB,
        ["comma"] = 0xBC, [","] = 0xBC,
        ["period"] = 0xBE, ["."] = 0xBE,
        ["slash"] = 0xBF, ["/"] = 0xBF,
        ["semicolon"] = 0xBA, [";"] = 0xBA,
        ["apostrophe"] = 0xDE, ["'"] = 0xDE,
        ["bracket_left"] = 0xDB, ["["] = 0xDB,
        ["bracket_right"] = 0xDD, ["]"] = 0xDD,
        ["backslash"] = 0xDC, ["\\"] = 0xDC,
        ["grave"] = 0xC0, ["`"] = 0xC0,
    };

    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(90) };

    public static object GetScreenInfo()
    {
        var primary = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        var virtualBounds = SystemInformation.VirtualScreen;
        return new
        {
            normalizedRange = 1000,
            inputStructSizeBytes = Marshal.SizeOf<INPUT>(),
            primary = new
            {
                left = primary.Left,
                top = primary.Top,
                width = primary.Width,
                height = primary.Height,
            },
            virtualScreen = new
            {
                left = virtualBounds.Left,
                top = virtualBounds.Top,
                width = virtualBounds.Width,
                height = virtualBounds.Height,
            },
            monitors = Screen.AllScreens.Select((s, idx) => new
            {
                index = idx,
                primary = s.Primary,
                left = s.Bounds.Left,
                top = s.Bounds.Top,
                width = s.Bounds.Width,
                height = s.Bounds.Height,
            }).ToArray(),
        };
    }

    public static (int PixelX, int PixelY, int AbsX, int AbsY) NormalizeToPixel(int normX, int normY)
    {
        var primary = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        int cx = Math.Clamp(normX, 0, 1000);
        int cy = Math.Clamp(normY, 0, 1000);

        int px = primary.Left + (int)Math.Round(cx / 1000.0 * Math.Max(1, primary.Width - 1));
        int py = primary.Top + (int)Math.Round(cy / 1000.0 * Math.Max(1, primary.Height - 1));

        int absX = (int)Math.Round(cx / 1000.0 * 65535.0);
        int absY = (int)Math.Round(cy / 1000.0 * 65535.0);
        return (px, py, absX, absY);
    }

    public static object CapturePrimaryScreenshot()
    {
        var bounds = Screen.PrimaryScreen?.Bounds ?? SystemInformation.VirtualScreen;
        using var bmp = new Bitmap(bounds.Width, bounds.Height);
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException(
                "Screen capture unavailable (locked desktop or non-interactive session): " + ex.Message, ex);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return new
        {
            width = bounds.Width,
            height = bounds.Height,
            normalizedRange = 1000,
            pngBase64 = Convert.ToBase64String(ms.ToArray()),
        };
    }

    /// <summary>
    /// Maps the action names agents commonly send onto WinCUA's metacua names. The live Muse agent sent
    /// "click"; "button" (right / middle) and "click_count" / "clicks" (2, 3) refine a plain click.
    /// Unknown names are returned lower-cased and then rejected by validation.
    /// </summary>
    public static string CanonicalAction(JsonElement obj)
    {
        string raw = obj.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String
            ? a.GetString()!.Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_')
            : "";
        string action = raw switch
        {
            "click" or "tap" or "left" or "leftclick" or "mouse_click" => "left_click",
            "doubleclick" or "dblclick" or "double" => "double_click",
            "tripleclick" or "triple" => "triple_click",
            "rightclick" or "context_click" or "contextclick" => "right_click",
            "middleclick" => "middle_click",
            "move" or "mousemove" or "hover" or "move_mouse" or "mouse_over" => "mouse_move",
            "drag" or "left_drag" or "drag_and_drop" or "mouse_drag" => "left_click_drag",
            "keypress" or "key_press" or "press" or "press_key" or "hotkey" or "shortcut" or "keys" => "key",
            "type_text" or "input_text" or "text" => "type",
            "sleep" or "pause" => "wait",
            "capture" or "take_screenshot" => "screenshot",
            _ => raw,
        };

        if (action == "left_click")
        {
            string? button = obj.TryGetProperty("button", out var b) && b.ValueKind == JsonValueKind.String
                ? b.GetString()!.Trim().ToLowerInvariant()
                : null;
            int clicks = obj.TryGetProperty("click_count", out var cc) && cc.ValueKind == JsonValueKind.Number ? cc.GetInt32()
                : obj.TryGetProperty("clicks", out var c2) && c2.ValueKind == JsonValueKind.Number ? c2.GetInt32()
                : 1;
            if (button is "right" or "secondary") return "right_click";
            if (button is "middle" or "wheel") return "middle_click";
            if (clicks == 2) return "double_click";
            if (clicks >= 3) return "triple_click";
        }
        return action;
    }

    public static object ExecuteAction(JsonElement actionObj, bool captureScreenshotAfter = true)
    {
        ValidateActionObject(actionObj, allowScreenshot: true);
        string action = CanonicalAction(actionObj);
        if (action == "screenshot")
        {
            return new { action = "screenshot", screenshot = CapturePrimaryScreenshot() };
        }

        ExecuteValidatedAction(actionObj);
        Thread.Sleep(50);

        return captureScreenshotAfter
            ? new { action, executed = true, screenshot = CapturePrimaryScreenshot() }
            : new { action, executed = true };
    }

    public static object ExecuteBatch(JsonElement actionsArray, bool captureScreenshotAfter = true)
    {
        if (actionsArray.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException("actions must be a JSON array");
        }

        var items = new List<JsonElement>();
        foreach (var item in actionsArray.EnumerateArray())
        {
            ValidateActionObject(item, allowScreenshot: false);
            items.Add(item);
        }

        foreach (var item in items)
        {
            ExecuteValidatedAction(item);
            Thread.Sleep(40);
        }

        return captureScreenshotAfter
            ? new { executedCount = items.Count, screenshot = CapturePrimaryScreenshot() }
            : new { executedCount = items.Count };
    }

    private static void ValidateActionObject(JsonElement obj, bool allowScreenshot)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("action item must be a JSON object");
        }
        if (!obj.TryGetProperty("action", out var actProp) || actProp.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException("missing string property: action");
        }
        string action = CanonicalAction(obj);
        if (!ValidActions.Contains(action))
        {
            throw new ArgumentException(
                $"unsupported CUA action: {actProp.GetString()}. Use one of: {string.Join(", ", ValidActions.OrderBy(v => v))}" +
                " (click_element is handled by computer.control).");
        }
        if (!allowScreenshot && action == "screenshot")
        {
            throw new ArgumentException("screenshot action is single-action only and cannot appear inside a batch");
        }

        if (obj.TryGetProperty("coordinate", out var coord))
        {
            _ = ParseCoordinate(coord);
        }
        if (obj.TryGetProperty("start_coordinate", out var startCoord))
        {
            _ = ParseCoordinate(startCoord);
        }
        if (action is "mouse_move" or "left_click_drag" && !obj.TryGetProperty("coordinate", out _))
        {
            throw new ArgumentException($"{action} requires coordinate: [x, y]");
        }
        if (action is "key" or "type" or "hold_key" or "release_key" &&
            (!obj.TryGetProperty("text", out var t) || t.ValueKind != JsonValueKind.String))
        {
            throw new ArgumentException($"{action} requires string property: text");
        }
    }

    private static (int X, int Y) ParseCoordinate(JsonElement coord)
    {
        int x, y;
        if (coord.ValueKind == JsonValueKind.Array && coord.GetArrayLength() == 2)
        {
            x = coord[0].GetInt32();
            y = coord[1].GetInt32();
        }
        else if (coord.ValueKind == JsonValueKind.Object &&
                 coord.TryGetProperty("x", out var xProp) && xProp.ValueKind == JsonValueKind.Number &&
                 coord.TryGetProperty("y", out var yProp) && yProp.ValueKind == JsonValueKind.Number)
        {
            x = xProp.GetInt32();
            y = yProp.GetInt32();
        }
        else
        {
            throw new ArgumentException("coordinate must be [x, y] or {x, y}");
        }
        if (x < 0 || x > 1000 || y < 0 || y > 1000)
        {
            throw new ArgumentException($"coordinate [{x}, {y}] out of normalized 0..1000 range");
        }
        return (x, y);
    }

    private static string? GetOptionalString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static void ExecuteValidatedAction(JsonElement obj)
    {
        string action = CanonicalAction(obj);
        var coord = obj.TryGetProperty("coordinate", out var cProp) ? ParseCoordinate(cProp) : ((int X, int Y)?)null;
        string? text = GetOptionalString(obj, "text");

        switch (action)
        {
            case "mouse_move":
                MoveCursor(coord!.Value.X, coord.Value.Y);
                break;

            case "left_click":
                ClickWithModifiers(coord, text, MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP, clicks: 1);
                break;
            case "double_click":
                ClickWithModifiers(coord, text, MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP, clicks: 2);
                break;
            case "triple_click":
                ClickWithModifiers(coord, text, MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP, clicks: 3);
                break;
            case "right_click":
                ClickWithModifiers(coord, text, MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP, clicks: 1);
                break;
            case "middle_click":
                ClickWithModifiers(coord, text, MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP, clicks: 1);
                break;

            case "left_press":
                ClickWithModifiers(coord, text, MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP, clicks: 1, holdMs: 120);
                break;

            case "left_mouse_down":
                if (coord.HasValue) MoveCursor(coord.Value.X, coord.Value.Y);
                SendMouseFlag(MOUSEEVENTF_LEFTDOWN);
                break;

            case "left_mouse_up":
                if (coord.HasValue) MoveCursor(coord.Value.X, coord.Value.Y);
                SendMouseFlag(MOUSEEVENTF_LEFTUP);
                break;

            case "left_click_drag":
            {
                var end = coord!.Value;
                if (obj.TryGetProperty("start_coordinate", out var sc))
                {
                    var start = ParseCoordinate(sc);
                    MoveCursor(start.X, start.Y);
                    Thread.Sleep(30);
                    SendMouseFlag(MOUSEEVENTF_LEFTDOWN);
                    InterpolateMove(start.X, start.Y, end.X, end.Y);
                }
                else
                {
                    SendMouseFlag(MOUSEEVENTF_LEFTDOWN);
                    Thread.Sleep(40);
                    MoveCursor(end.X, end.Y);
                }
                Thread.Sleep(40);
                SendMouseFlag(MOUSEEVENTF_LEFTUP);
                break;
            }

            case "scroll":
            {
                if (coord.HasValue) MoveCursor(coord.Value.X, coord.Value.Y);
                string dir = (GetOptionalString(obj, "scroll_direction") ?? "down").ToLowerInvariant();
                int amount = obj.TryGetProperty("scroll_amount", out var sa) && sa.TryGetInt32(out var n)
                    ? Math.Clamp(n, 1, 50)
                    : 3;

                var mods = ParseModifiers(text);
                foreach (var vk in mods) SendKeyVk(vk, down: true);
                try
                {
                    uint flag = dir is "left" or "right" ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL;
                    int sign = dir is "up" or "right" ? 1 : -1;
                    int delta = sign * amount * WHEEL_DELTA;
                    SendMouseWheel(flag, unchecked((uint)delta));
                }
                finally
                {
                    foreach (var vk in Enumerable.Reverse(mods)) SendKeyVk(vk, down: false);
                }
                break;
            }

            case "key":
                SendKeyChord(text!);
                break;

            case "hold_key":
                foreach (var vk in ParseKeyCombo(text!)) SendKeyVk(vk, down: true);
                break;

            case "release_key":
                foreach (var vk in Enumerable.Reverse(ParseKeyCombo(text!))) SendKeyVk(vk, down: false);
                break;

            case "type":
                TypeUnicodeString(text!);
                break;

            case "wait":
            {
                double secs = obj.TryGetProperty("duration", out var dur) && dur.TryGetDouble(out var d) ? d : 1.0;
                int ms = (int)Math.Clamp(secs * 1000.0, 50.0, 30000.0);
                Thread.Sleep(ms);
                break;
            }
        }
    }

    private static void MoveCursor(int normX, int normY)
    {
        var (px, py, absX, absY) = NormalizeToPixel(normX, normY);
        SetCursorPos(px, py);
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = absX,
                    dy = absY,
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE,
                },
            },
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static void InterpolateMove(int x0, int y0, int x1, int y1)
    {
        const int steps = 10;
        for (int i = 1; i <= steps; i++)
        {
            int xi = x0 + (int)Math.Round((x1 - x0) * (i / (double)steps));
            int yi = y0 + (int)Math.Round((y1 - y0) * (i / (double)steps));
            MoveCursor(xi, yi);
            Thread.Sleep(15);
        }
    }

    private static void ClickWithModifiers(
        (int X, int Y)? coord,
        string? modifiersText,
        uint downFlag,
        uint upFlag,
        int clicks,
        int holdMs = 15)
    {
        if (coord.HasValue)
        {
            MoveCursor(coord.Value.X, coord.Value.Y);
            Thread.Sleep(25);
        }

        var mods = ParseModifiers(modifiersText);
        foreach (var vk in mods) SendKeyVk(vk, down: true);
        try
        {
            for (int i = 0; i < clicks; i++)
            {
                SendMouseFlag(downFlag);
                Thread.Sleep(holdMs);
                SendMouseFlag(upFlag);
                if (i + 1 < clicks) Thread.Sleep(45);
            }
        }
        finally
        {
            foreach (var vk in Enumerable.Reverse(mods)) SendKeyVk(vk, down: false);
        }
    }

    private static void SendMouseFlag(uint flag)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion { mi = new MOUSEINPUT { dwFlags = flag } },
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static void SendMouseWheel(uint flag, uint mouseData)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion { mi = new MOUSEINPUT { dwFlags = flag, mouseData = mouseData } },
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static List<ushort> ParseModifiers(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new List<ushort>();
        return ParseKeyCombo(text);
    }

    private static List<ushort> ParseKeyCombo(string combo)
    {
        var list = new List<ushort>();
        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            if (KeyMap.TryGetValue(part, out var mapped))
            {
                list.Add(mapped);
                continue;
            }
            if (part.Length == 1)
            {
                char ch = char.ToUpperInvariant(part[0]);
                if (ch is >= 'A' and <= 'Z' || ch is >= '0' and <= '9')
                {
                    list.Add(ch);
                    continue;
                }
            }
            throw new ArgumentException("Unknown key token in WinCUA: " + part);
        }
        return list;
    }

    private static void SendKeyChord(string combo)
    {
        var vks = ParseKeyCombo(combo);
        foreach (var vk in vks) SendKeyVk(vk, down: true);
        Thread.Sleep(25);
        foreach (var vk in Enumerable.Reverse(vks)) SendKeyVk(vk, down: false);
    }

    private static void SendKeyVk(ushort vk, bool down)
    {
        uint flags = down ? 0u : KEYEVENTF_KEYUP;
        if (IsExtendedVk(vk)) flags |= KEYEVENTF_EXTENDEDKEY;
        ushort scan = (ushort)MapVirtualKey(vk, 0);

        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags },
            },
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static bool IsExtendedVk(ushort vk) => vk is
        0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or
        0x2D or 0x2E or 0x5B or 0x5C or 0xA3 or 0xA5;

    private static void TypeUnicodeString(string text)
    {
        var inputs = new List<INPUT>(text.Length * 2);
        foreach (char ch in text)
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                inputs.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion { ki = new KEYBDINPUT { wVk = 0x0D } },
                });
                inputs.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion { ki = new KEYBDINPUT { wVk = 0x0D, dwFlags = KEYEVENTF_KEYUP } },
                });
                continue;
            }

            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE } },
            });
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } },
            });
        }

        if (inputs.Count > 0)
        {
            SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
        }
    }

    // ---------- Built-in Muse Spark Look-Act-Look Runner ----------

    public static async Task<object> RunMuseSparkLoopAsync(
        string goal,
        AppSettings settings,
        int maxSteps = 15,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(settings.CuaApiKey))
        {
            throw new InvalidOperationException(
                "CUA API Key is empty. Configure CuaApiKey in Settings -> WinCUA, " +
                "or let Muse drive /cua/action and /cua/batch directly over Muse Bridge.");
        }

        maxSteps = Math.Clamp(maxSteps, 1, 50);
        string baseUrl = settings.CuaApiBaseUrl.TrimEnd('/');
        string endpoint = baseUrl.EndsWith("/responses", StringComparison.OrdinalIgnoreCase) ||
                          baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : baseUrl + "/chat/completions";

        var tools = new object[]
        {
            new
            {
                type = "function",
                function = new
                {
                    name = "computer.computer",
                    description = "Execute a Windows GUI action using normalized 0..1000 coordinates and receive a fresh screenshot.",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            action = new { type = "string" },
                            coordinate = new { type = "array", items = new { type = "integer" } },
                            start_coordinate = new { type = "array", items = new { type = "integer" } },
                            text = new { type = "string" },
                            scroll_direction = new { type = "string" },
                            scroll_amount = new { type = "integer" },
                            duration = new { type = "number" },
                        },
                        required = new[] { "action" },
                    },
                },
            },
            new
            {
                type = "function",
                function = new
                {
                    name = "computer.stop",
                    description = "Stop the CUA session and report the final answer.",
                    parameters = new
                    {
                        type = "object",
                        properties = new { answer = new { type = "string" } },
                        required = new[] { "answer" },
                    },
                },
            },
        };

        var initialShot = CapturePrimaryScreenshot();
        string initialB64 = GetBase64FromShot(initialShot);

        var messages = new List<object>
        {
            new
            {
                role = "system",
                content = "You are a Windows desktop automation agent using normalized 0..1000 coordinates. " +
                          "Use computer.computer to inspect/interact and call computer.stop when done.",
            },
            new
            {
                role = "user",
                content = new object[]
                {
                    new { type = "text", text = "Goal: " + goal },
                    new { type = "image_url", image_url = new { url = "data:image/png;base64," + initialB64 } },
                },
            },
        };

        string? finalAnswer = null;
        int stepsExecuted = 0;

        for (int step = 1; step <= maxSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            onProgress?.Invoke($"Step {step}/{maxSteps}: querying {settings.CuaModel}...");

            var payload = new
            {
                model = settings.CuaModel,
                messages,
                tools,
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.CuaApiKey);

            using var resp = await SharedHttp.SendAsync(req, ct);
            string raw = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                throw new Exception($"CUA API HTTP {(int)resp.StatusCode}: {raw}");
            }

            using var doc = JsonDocument.Parse(raw);
            var msg = doc.RootElement.GetProperty("choices")[0].GetProperty("message");
            messages.Add(JsonSerializer.Deserialize<object>(msg.GetRawText())!);

            if (!msg.TryGetProperty("tool_calls", out var toolCalls) || toolCalls.GetArrayLength() == 0)
            {
                finalAnswer = msg.TryGetProperty("content", out var c) ? c.GetString() : "Completed without tool calls.";
                break;
            }

            foreach (var tc in toolCalls.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                string callId = tc.GetProperty("id").GetString()!;
                var fn = tc.GetProperty("function");
                string fnName = fn.GetProperty("name").GetString()!;
                using var argsDoc = JsonDocument.Parse(fn.GetProperty("arguments").GetString() ?? "{}");

                if (fnName == "computer.stop")
                {
                    finalAnswer = argsDoc.RootElement.TryGetProperty("answer", out var ans)
                        ? ans.GetString()
                        : "Done.";
                    onProgress?.Invoke("Completed: " + finalAnswer);
                    return new { completed = true, steps = stepsExecuted, answer = finalAnswer };
                }

                stepsExecuted++;
                string actName = argsDoc.RootElement.TryGetProperty("action", out var a) ? a.GetString() ?? "?" : "?";
                onProgress?.Invoke($"Step {step}: executing {actName}");

                var resultObj = ExecuteAction(argsDoc.RootElement, captureScreenshotAfter: true);
                string resultJson = JsonSerializer.Serialize(resultObj);
                using var resultDoc = JsonDocument.Parse(resultJson);
                string shotB64 = resultDoc.RootElement.GetProperty("screenshot").GetProperty("pngBase64").GetString()!;

                messages.Add(new
                {
                    role = "tool",
                    tool_call_id = callId,
                    content = "Action executed. Screenshot attached in next user turn.",
                });
                messages.Add(new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = $"Result of {actName}:" },
                        new { type = "image_url", image_url = new { url = "data:image/png;base64," + shotB64 } },
                    },
                });
            }
        }

        return new
        {
            completed = finalAnswer is not null,
            steps = stepsExecuted,
            answer = finalAnswer ?? "Reached maxSteps limit.",
        };
    }

    private static string GetBase64FromShot(object shot)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(shot));
        return doc.RootElement.GetProperty("pngBase64").GetString()!;
    }
}
