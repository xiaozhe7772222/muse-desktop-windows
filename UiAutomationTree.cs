using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace MuseDesktop;

public sealed record ObservedUiElement(
    int ElementNumber,
    string Name,
    string ControlType,
    string AutomationId,
    int X,
    int Y,
    int Width,
    int Height,
    int[] Center0To1000);

public sealed record UiObservationResult(
    string ObservationId,
    string WindowTitle,
    string ProcessName,
    int ScreenWidth,
    int ScreenHeight,
    IReadOnlyList<ObservedUiElement> Elements);

/// <summary>
/// Walks the foreground window's Windows UI Automation tree to produce numbered
/// interactive elements (observation_tree) and resolve click_element targets by
/// element_number or label.
/// </summary>
public static class UiAutomationTree
{
    private static readonly object CacheLock = new();
    private static UiObservationResult? _lastObservation;

    private static readonly HashSet<ControlType> InteractiveTypes = new()
    {
        ControlType.Button,
        ControlType.Edit,
        ControlType.CheckBox,
        ControlType.RadioButton,
        ControlType.ComboBox,
        ControlType.MenuItem,
        ControlType.TabItem,
        ControlType.Hyperlink,
        ControlType.ListItem,
        ControlType.TreeItem,
        ControlType.SplitButton,
        ControlType.Slider,
    };

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    public static UiObservationResult ObserveForegroundWindow(int maxElements = 80)
    {
        var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds
                     ?? System.Windows.Forms.SystemInformation.VirtualScreen;
        int screenW = bounds.Width > 0 ? bounds.Width : 1920;
        int screenH = bounds.Height > 0 ? bounds.Height : 1080;

        string obsId = "obs-" + Guid.NewGuid().ToString("N")[..12];
        var elements = new List<ObservedUiElement>();
        string winTitle = "";
        string procName = "";

        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd != IntPtr.Zero)
            {
                var root = AutomationElement.FromHandle(hwnd);
                if (root is not null)
                {
                    try { winTitle = root.Current.Name ?? ""; } catch { }
                    try
                    {
                        int pid = root.Current.ProcessId;
                        if (pid > 0)
                        {
                            using var p = Process.GetProcessById(pid);
                            procName = p.ProcessName;
                        }
                    }
                    catch { }

                    WalkTree(root, screenW, screenH, maxElements, elements);
                }
            }
        }
        catch
        {
            // Headless or restricted UIPI windows return empty elements rather than crashing.
        }

        var result = new UiObservationResult(obsId, winTitle, procName, screenW, screenH, elements);
        SetLastObservation(result);
        return result;
    }

    public static void SetLastObservation(UiObservationResult observation)
    {
        lock (CacheLock) _lastObservation = observation;
    }

    public static UiObservationResult? GetLastObservation()
    {
        lock (CacheLock) return _lastObservation;
    }

    /// <summary>
    /// Resolves an element from the given (or latest cached) observation by 1-based
    /// element_number or case-insensitive label/name match.
    /// </summary>
    public static ObservedUiElement? ResolveElement(
        int? elementNumber,
        string? label,
        UiObservationResult? observation = null)
    {
        var obs = observation ?? GetLastObservation();
        if (obs is null || obs.Elements.Count == 0) return null;

        if (elementNumber is > 0)
        {
            var byNum = obs.Elements.FirstOrDefault(e => e.ElementNumber == elementNumber.Value);
            if (byNum is not null) return byNum;
        }

        if (!string.IsNullOrWhiteSpace(label))
        {
            string needle = label.Trim();
            var exact = obs.Elements.FirstOrDefault(e =>
                string.Equals(e.Name, needle, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;

            var partial = obs.Elements.FirstOrDefault(e =>
                e.Name.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.AutomationId, needle, StringComparison.OrdinalIgnoreCase));
            if (partial is not null) return partial;
        }

        return null;
    }

    public static int[] NormalizeCenter(double rectLeft, double rectTop, double rectWidth, double rectHeight, int screenW, int screenH)
    {
        double cx = rectLeft + rectWidth / 2.0;
        double cy = rectTop + rectHeight / 2.0;
        int nx = (int)Math.Clamp(Math.Round(cx * 1000.0 / Math.Max(1, screenW - 1)), 0, 1000);
        int ny = (int)Math.Clamp(Math.Round(cy * 1000.0 / Math.Max(1, screenH - 1)), 0, 1000);
        return new[] { nx, ny };
    }

    private static void WalkTree(
        AutomationElement root,
        int screenW,
        int screenH,
        int maxElements,
        List<ObservedUiElement> output)
    {
        var walker = TreeWalker.ControlViewWalker;
        var queue = new Queue<AutomationElement>();
        queue.Enqueue(root);
        int visited = 0;

        while (queue.Count > 0 && output.Count < maxElements && visited < 1500)
        {
            var el = queue.Dequeue();
            visited++;

            try
            {
                var current = el.Current;
                if (!current.IsOffscreen && InteractiveTypes.Contains(current.ControlType))
                {
                    var rect = current.BoundingRectangle;
                    if (!rect.IsEmpty && rect.Width >= 4 && rect.Height >= 4 &&
                        rect.Right > 0 && rect.Bottom > 0 && rect.Left < screenW && rect.Top < screenH)
                    {
                        string name = (current.Name ?? "").Trim();
                        string autoId = (current.AutomationId ?? "").Trim();
                        if (!string.IsNullOrEmpty(name) || !string.IsNullOrEmpty(autoId))
                        {
                            string typeName = current.ControlType.ProgrammaticName.Replace("ControlType.", "");
                            int[] center = NormalizeCenter(rect.Left, rect.Top, rect.Width, rect.Height, screenW, screenH);
                            output.Add(new ObservedUiElement(
                                ElementNumber: output.Count + 1,
                                Name: name,
                                ControlType: typeName,
                                AutomationId: autoId,
                                X: (int)Math.Round(rect.Left),
                                Y: (int)Math.Round(rect.Top),
                                Width: (int)Math.Round(rect.Width),
                                Height: (int)Math.Round(rect.Height),
                                Center0To1000: center));
                        }
                    }
                }

                var child = walker.GetFirstChild(el);
                while (child is not null)
                {
                    queue.Enqueue(child);
                    child = walker.GetNextSibling(child);
                }
            }
            catch
            {
                // Individual elements may disappear mid-walk; skip safely.
            }
        }
    }
}
