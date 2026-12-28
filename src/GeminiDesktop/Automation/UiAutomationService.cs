using System.Diagnostics;
using System.Windows.Automation;
using GeminiDesktop.Models;
using GeminiDesktop.Native;

namespace GeminiDesktop.Automation;

public sealed class UiAutomationService
{
    private readonly MonitorManager _monitors;
    private static readonly int CurrentPid = Environment.ProcessId;

    private static readonly HashSet<ControlType> InteractiveTypes = new()
    {
        ControlType.Button,
        ControlType.Edit,
        ControlType.Document,
        ControlType.Hyperlink,
        ControlType.MenuItem,
        ControlType.TabItem,
        ControlType.CheckBox,
        ControlType.RadioButton,
        ControlType.ComboBox,
        ControlType.ListItem,
        ControlType.TreeItem,
        ControlType.SplitButton,
        ControlType.Slider,
        ControlType.DataItem
    };

    // Leaf controls that rarely hold nested interactive controls — skip recursing into them for speed
    private static readonly HashSet<ControlType> LeafControlTypes = new()
    {
        ControlType.Button,
        ControlType.Hyperlink,
        ControlType.CheckBox,
        ControlType.RadioButton,
        ControlType.Slider,
        ControlType.Image,
        ControlType.Text,
        ControlType.ScrollBar,
        ControlType.Separator,
        ControlType.Thumb
    };

    public UiAutomationService(MonitorManager monitors)
    {
        _monitors = monitors;
    }

    public List<WindowInfoDto> ListWindows(int? filterMonitorIndex = null)
    {
        var results = new List<WindowInfoDto>();
        IntPtr fg = Win32.GetForegroundWindow();

        Win32.EnumWindows((hWnd, lParam) =>
        {
            if (!Win32.IsWindowVisible(hWnd)) return true;
            if (Win32.IsWindowCloaked(hWnd)) return true;

            int exStyle = Win32.GetWindowLong(hWnd, Win32.GWL_EXSTYLE);
            if ((exStyle & Win32.WS_EX_TOOLWINDOW) != 0) return true;

            string title = Win32.GetWindowTitle(hWnd);
            if (string.IsNullOrWhiteSpace(title)) return true;

            Win32.GetWindowThreadProcessId(hWnd, out uint pid);
            if ((int)pid == CurrentPid) return true;

            if (!Win32.GetWindowRect(hWnd, out var rect)) return true;
            bool minimized = Win32.IsIconic(hWnd);
            if (!minimized && (rect.Width < 50 || rect.Height < 30)) return true;

            int monIdx = minimized
                ? _monitors.GetPrimaryMonitor().Index
                : _monitors.FindMonitorIndexForRect(rect.Left, rect.Top, rect.Width, rect.Height);

            if (filterMonitorIndex.HasValue && !minimized && monIdx != filterMonitorIndex.Value)
                return true;

            string procName = string.Empty;
            try
            {
                using var p = Process.GetProcessById((int)pid);
                procName = p.ProcessName;
            }
            catch { }

            results.Add(new WindowInfoDto
            {
                Handle = hWnd.ToInt64(),
                Title = title.Length > 120 ? title[..120] + "…" : title,
                ProcessName = procName,
                ProcessId = (int)pid,
                MonitorIndex = monIdx,
                IsForeground = hWnd == fg,
                IsMinimized = minimized,
                IsMaximized = Win32.IsZoomed(hWnd),
                X = rect.Left,
                Y = rect.Top,
                Width = rect.Width,
                Height = rect.Height
            });
            return true;
        }, IntPtr.Zero);

        return results;
    }

    public WindowInfoDto? FindWindow(string? titleContains, string? processName, long? handle = null)
    {
        var all = ListWindows();
        if (handle.HasValue && handle.Value != 0)
            return all.FirstOrDefault(w => w.Handle == handle.Value);

        return all.FirstOrDefault(w =>
        {
            bool titleMatch = string.IsNullOrWhiteSpace(titleContains) ||
                              w.Title.Contains(titleContains, StringComparison.OrdinalIgnoreCase);
            bool procMatch = string.IsNullOrWhiteSpace(processName) ||
                             w.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase) ||
                             w.ProcessName.Contains(processName, StringComparison.OrdinalIgnoreCase);
            return titleMatch && procMatch;
        });
    }

    public bool FocusWindow(long handle)
    {
        var hWnd = new IntPtr(handle);
        if (hWnd == IntPtr.Zero) return false;
        Win32.ForceForegroundWindow(hWnd);
        return true;
    }

    public bool MinimizeWindow(long handle)
    {
        var hWnd = new IntPtr(handle);
        if (hWnd == IntPtr.Zero) return false;
        return Win32.ShowWindow(hWnd, Win32.SW_SHOWMINIMIZED);
    }

    public bool MaximizeWindow(long handle)
    {
        var hWnd = new IntPtr(handle);
        if (hWnd == IntPtr.Zero) return false;
        Win32.ForceForegroundWindow(hWnd);
        return Win32.ShowWindow(hWnd, Win32.SW_SHOWMAXIMIZED);
    }

    public bool MoveWindowToMonitor(long handle, MonitorInfoDto monitor, bool maximize = false)
    {
        var hWnd = new IntPtr(handle);
        if (hWnd == IntPtr.Zero) return false;

        if (Win32.IsIconic(hWnd) || Win32.IsZoomed(hWnd))
            Win32.ShowWindow(hWnd, Win32.SW_RESTORE);

        Win32.GetWindowRect(hWnd, out var rect);
        int w = Math.Clamp(rect.Width > 100 ? rect.Width : (int)(monitor.WorkWidth * 0.8), 400, monitor.WorkWidth);
        int h = Math.Clamp(rect.Height > 100 ? rect.Height : (int)(monitor.WorkHeight * 0.8), 300, monitor.WorkHeight);
        int x = monitor.WorkX + Math.Max(0, (monitor.WorkWidth - w) / 2);
        int y = monitor.WorkY + Math.Max(0, (monitor.WorkHeight - h) / 2);

        Win32.SetWindowPos(hWnd, IntPtr.Zero, x, y, w, h, Win32.SWP_NOZORDER | Win32.SWP_SHOWWINDOW);
        Win32.ForceForegroundWindow(hWnd);

        if (maximize)
        {
            Thread.Sleep(40);
            Win32.ShowWindow(hWnd, Win32.SW_SHOWMAXIMIZED);
        }
        return true;
    }

    /// <summary>
    /// Fast batched UIA collection using Windows CacheRequest (TreeScope.Element | TreeScope.Children)
    /// and breadth-first traversal so every visible child's properties are fetched in a single COM IPC call.
    /// Typically completes in 40–180ms even on dense Chromium/Electron windows.
    /// </summary>
    public List<UiElementInfo> CollectInteractiveElements(
        MonitorInfoDto monitor,
        int cropMonitorX,
        int cropMonitorY,
        int cropW,
        int cropH,
        double scaleX,
        double scaleY,
        List<WindowInfoDto>? prelistedMonitorWindows = null,
        int maxElements = 75,
        int timeoutMs = 600)
    {
        var result = new List<UiElementInfo>(maxElements);
        var sw = Stopwatch.StartNew();

        var windowsOnMonitor = (prelistedMonitorWindows ?? ListWindows(monitor.Index))
            .Where(w => !w.IsMinimized)
            .OrderByDescending(w => w.IsForeground)
            .Take(2)
            .ToList();

        var seenCenters = new HashSet<(int, int)>();
        int nextId = 1;

        int clipLeft = monitor.X + cropMonitorX;
        int clipTop = monitor.Y + cropMonitorY;
        int clipRight = clipLeft + cropW;
        int clipBottom = clipTop + cropH;

        var cacheReq = BuildCacheRequest();

        foreach (var win in windowsOnMonitor)
        {
            if (sw.ElapsedMilliseconds > timeoutMs || result.Count >= maxElements)
                break;

            try
            {
                var root = AutomationElement.FromHandle(new IntPtr(win.Handle));
                if (root == null) continue;

                WalkBreadthFirstCached(
                    root, cacheReq, sw, timeoutMs, maxElements,
                    clipLeft, clipTop, clipRight, clipBottom,
                    scaleX, scaleY, seenCenters, result, ref nextId);
            }
            catch
            {
                // Window closed or elevated (UIPI) — gracefully skip; Gemini still sees the screenshot
            }
        }

        return result;
    }

    private static CacheRequest BuildCacheRequest()
    {
        var req = new CacheRequest
        {
            TreeScope = TreeScope.Element | TreeScope.Children,
            AutomationElementMode = AutomationElementMode.Full,
            TreeFilter = System.Windows.Automation.Automation.ControlViewCondition
        };
        req.Add(AutomationElement.IsOffscreenProperty);
        req.Add(AutomationElement.IsEnabledProperty);
        req.Add(AutomationElement.BoundingRectangleProperty);
        req.Add(AutomationElement.ControlTypeProperty);
        req.Add(AutomationElement.NameProperty);
        req.Add(AutomationElement.AutomationIdProperty);
        req.Add(AutomationElement.IsPasswordProperty);
        req.Add(ValuePattern.Pattern);
        req.Add(ValuePattern.ValueProperty);
        return req;
    }

    private static void WalkBreadthFirstCached(
        AutomationElement root,
        CacheRequest cacheReq,
        Stopwatch sw,
        int timeoutMs,
        int maxElements,
        int clipLeft,
        int clipTop,
        int clipRight,
        int clipBottom,
        double scaleX,
        double scaleY,
        HashSet<(int, int)> seenCenters,
        List<UiElementInfo> output,
        ref int nextId)
    {
        var queue = new Queue<(AutomationElement Node, int Depth)>();
        queue.Enqueue((root, 0));

        const int maxDepth = 10;
        const int maxContainersVisited = 140;
        int containersVisited = 0;

        while (queue.Count > 0 &&
               output.Count < maxElements &&
               containersVisited < maxContainersVisited &&
               sw.ElapsedMilliseconds <= timeoutMs)
        {
            var (node, depth) = queue.Dequeue();
            containersVisited++;

            AutomationElement cachedParent;
            try
            {
                cachedParent = node.GetUpdatedCache(cacheReq);
            }
            catch
            {
                continue;
            }

            AutomationElementCollection children;
            try
            {
                children = cachedParent.CachedChildren;
            }
            catch
            {
                continue;
            }

            int childCount = Math.Min(children.Count, 80);
            for (int i = 0; i < childCount && output.Count < maxElements && sw.ElapsedMilliseconds <= timeoutMs; i++)
            {
                AutomationElement child;
                try { child = children[i]; } catch { continue; }

                try
                {
                    var cur = child.Cached;
                    if (cur.IsOffscreen || !cur.IsEnabled)
                        continue;

                    var rect = cur.BoundingRectangle;
                    if (rect.IsEmpty || double.IsInfinity(rect.X) || double.IsInfinity(rect.Y) || rect.Width < 4 || rect.Height < 4)
                        continue;

                    int left = (int)Math.Round(rect.Left);
                    int top = (int)Math.Round(rect.Top);
                    int right = (int)Math.Round(rect.Right);
                    int bottom = (int)Math.Round(rect.Bottom);

                    if (right <= clipLeft || left >= clipRight || bottom <= clipTop || top >= clipBottom)
                        continue;

                    var ct = cur.ControlType;
                    bool isInteractive = InteractiveTypes.Contains(ct);

                    if (isInteractive && rect.Width < (clipRight - clipLeft) * 0.96)
                    {
                        int clampedL = Math.Clamp(left, clipLeft, clipRight - 1);
                        int clampedT = Math.Clamp(top, clipTop, clipBottom - 1);
                        int clampedR = Math.Clamp(right, clipLeft + 1, clipRight);
                        int clampedB = Math.Clamp(bottom, clipTop + 1, clipBottom);

                        int w = clampedR - clampedL;
                        int h = clampedB - clampedT;

                        if (w >= 6 && h >= 6)
                        {
                            int cx = clampedL + w / 2;
                            int cy = clampedT + h / 2;
                            var bucket = (cx / 10, cy / 10);

                            string name = (cur.Name ?? string.Empty).Trim();
                            string? autoId = string.IsNullOrWhiteSpace(cur.AutomationId) ? null : cur.AutomationId.Trim();
                            string? val = TryGetCachedValue(child, cur.IsPassword);

                            bool worthKeeping = !string.IsNullOrEmpty(name) ||
                                                !string.IsNullOrEmpty(val) ||
                                                ct == ControlType.Edit ||
                                                ct == ControlType.Document ||
                                                ct == ControlType.ComboBox ||
                                                ct == ControlType.CheckBox ||
                                                ct == ControlType.Slider;

                            if (worthKeeping && seenCenters.Add(bucket))
                            {
                                int imgX = (int)Math.Round((clampedL - clipLeft) / scaleX);
                                int imgY = (int)Math.Round((clampedT - clipTop) / scaleY);
                                int imgW = Math.Max(1, (int)Math.Round(w / scaleX));
                                int imgH = Math.Max(1, (int)Math.Round(h / scaleY));

                                output.Add(new UiElementInfo
                                {
                                    Id = nextId++,
                                    ControlType = CleanControlTypeName(ct),
                                    Name = name.Length > 70 ? name[..70] + "…" : name,
                                    Value = val != null && val.Length > 80 ? val[..80] + "…" : val,
                                    AutomationId = autoId,
                                    ImageX = imgX,
                                    ImageY = imgY,
                                    ImageW = imgW,
                                    ImageH = imgH,
                                    CenterImageX = imgX + imgW / 2,
                                    CenterImageY = imgY + imgH / 2,
                                    ScreenX = clampedL,
                                    ScreenY = clampedT,
                                    ScreenW = w,
                                    ScreenH = h
                                });
                            }
                        }
                    }

                    // Only recurse into non-leaf container controls
                    if (depth + 1 < maxDepth && !LeafControlTypes.Contains(ct))
                    {
                        queue.Enqueue((child, depth + 1));
                    }
                }
                catch
                {
                    // Element vanished or property unavailable
                }
            }
        }
    }

    private static string? TryGetCachedValue(AutomationElement node, bool isPassword)
    {
        if (isPassword) return "[password]";
        try
        {
            if (node.TryGetCachedPattern(ValuePattern.Pattern, out var patObj) && patObj is ValuePattern vp)
            {
                string v = vp.Cached.Value ?? string.Empty;
                return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
            }
        }
        catch { }
        return null;
    }

    private static string CleanControlTypeName(ControlType ct)
    {
        string name = ct.ProgrammaticName ?? "Control";
        int dot = name.LastIndexOf('.');
        return dot >= 0 ? name[(dot + 1)..] : name;
    }
}
