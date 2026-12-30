using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using GeminiDesktop.Models;
using GeminiDesktop.Native;

namespace GeminiDesktop.Automation;

/// <summary>
/// Injectable WinEvent hook API so unit tests can verify same-thread registration/removal
/// and zero leaked subscriptions without installing live OS hooks.
/// </summary>
public interface IWinEventHookApi
{
    IntPtr SetHook(uint eventMin, uint eventMax, Win32.WinEventDelegate callback, uint processId, uint flags);
    bool Unhook(IntPtr hookHandle);
}

internal sealed class LiveWinEventHookApi : IWinEventHookApi
{
    public static readonly LiveWinEventHookApi Instance = new();

    public IntPtr SetHook(uint eventMin, uint eventMax, Win32.WinEventDelegate callback, uint processId, uint flags) =>
        Win32.SetWinEventHook(eventMin, eventMax, IntPtr.Zero, callback, processId, 0, flags);

    public bool Unhook(IntPtr hookHandle) => Win32.UnhookWinEvent(hookHandle);
}

/// <summary>
/// Dedicated lightweight Win32 message-loop thread for WINEVENT_OUTOFCONTEXT hooks.
/// Guarantees every SetWinEventHook and matching UnhookWinEvent executes on the exact same
/// message-pumping thread and cleans up every active handle deterministically on exit.
/// </summary>
public sealed class WinEventHookMessageLoop : IDisposable
{
    private const uint WM_APP_RUN_WORK = Win32.WM_APP + 17;

    private readonly IWinEventHookApi _api;
    private readonly object _startLock = new();
    private readonly ConcurrentQueue<Action> _workQueue = new();
    private readonly HashSet<IntPtr> _trackedHandles = new();
    private Thread? _thread;
    private uint _nativeThreadId;
    private int _managedThreadId;
    private ManualResetEventSlim? _ready;
    private bool _disposed;
    private int _activeSubscriptions;

    public int ActiveSubscriptionCount => Volatile.Read(ref _activeSubscriptions);
    public int LoopManagedThreadId => Volatile.Read(ref _managedThreadId);

    public WinEventHookMessageLoop(IWinEventHookApi? api = null)
    {
        _api = api ?? LiveWinEventHookApi.Instance;
    }

    private bool EnsureStarted()
    {
        if (_disposed) return false;
        if (_thread != null && _nativeThreadId != 0) return true;

        lock (_startLock)
        {
            if (_disposed) return false;
            if (_thread != null && _nativeThreadId != 0) return true;

            _ready = new ManualResetEventSlim(false);
            _thread = new Thread(RunMessageLoop)
            {
                IsBackground = true,
                Name = "DeepLink.WinEventHookLoop"
            };
            _thread.Start();
            _ready.Wait(500);
            return _nativeThreadId != 0;
        }
    }

    private void RunMessageLoop()
    {
        _nativeThreadId = Win32.GetCurrentThreadId();
        _managedThreadId = Environment.CurrentManagedThreadId;

        // Force creation of the Win32 message queue before signaling ready
        Win32.PeekMessage(out _, IntPtr.Zero, 0, 0, Win32.PM_NOREMOVE);
        _ready?.Set();

        try
        {
            while (Win32.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WM_APP_RUN_WORK)
                {
                    DrainWorkQueue();
                }
                else
                {
                    Win32.TranslateMessage(ref msg);
                    Win32.DispatchMessage(ref msg);
                }
            }
        }
        finally
        {
            DrainWorkQueue();
            foreach (var h in _trackedHandles.ToArray())
            {
                try { _api.Unhook(h); } catch { }
            }
            _trackedHandles.Clear();
            Volatile.Write(ref _activeSubscriptions, 0);
            _nativeThreadId = 0;
        }
    }

    private void DrainWorkQueue()
    {
        while (_workQueue.TryDequeue(out var act))
        {
            try { act(); } catch { }
        }
    }

    private bool InvokeOnLoopThread(Action action, int timeoutMs = 250)
    {
        if (_disposed && _nativeThreadId == 0)
            return false;

        if (Environment.CurrentManagedThreadId == _managedThreadId && _managedThreadId != 0)
        {
            action();
            return true;
        }

        if (!EnsureStarted())
            return false;

        using var done = new ManualResetEventSlim(false);
        _workQueue.Enqueue(() =>
        {
            try { action(); }
            finally { done.Set(); }
        });

        uint tid = _nativeThreadId;
        if (tid == 0)
            return false;

        Win32.PostThreadMessage(tid, WM_APP_RUN_WORK, UIntPtr.Zero, IntPtr.Zero);
        return done.Wait(timeoutMs);
    }

    public CoalescedChangeSubscription Subscribe(uint targetPid, long? windowHandle = null)
    {
        CoalescedChangeSubscription? sub = null;
        IntPtr hookObj = IntPtr.Zero;
        IntPtr hookFg = IntPtr.Zero;
        bool registered = false;

        Win32.WinEventDelegate callback = (_, _, _, _, _, _, _) =>
        {
            sub?.SignalFromCallback();
        };

        GCHandle pin = GCHandle.Alloc(callback);
        sub = new CoalescedChangeSubscription(() =>
        {
            bool unhookedOnLoop = InvokeOnLoopThread(() =>
            {
                if (hookObj != IntPtr.Zero)
                {
                    try { _api.Unhook(hookObj); } catch { }
                    _trackedHandles.Remove(hookObj);
                    hookObj = IntPtr.Zero;
                }
                if (hookFg != IntPtr.Zero)
                {
                    try { _api.Unhook(hookFg); } catch { }
                    _trackedHandles.Remove(hookFg);
                    hookFg = IntPtr.Zero;
                }
                if (registered)
                {
                    registered = false;
                    Interlocked.Decrement(ref _activeSubscriptions);
                }
            });

            if (!unhookedOnLoop && registered)
            {
                registered = false;
                Interlocked.Decrement(ref _activeSubscriptions);
            }

            if (pin.IsAllocated)
                pin.Free();
        });

        InvokeOnLoopThread(() =>
        {
            try
            {
                uint flags = Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS;
                hookObj = _api.SetHook(Win32.EVENT_OBJECT_SHOW, Win32.EVENT_OBJECT_VALUECHANGE, callback, targetPid, flags);
                hookFg = _api.SetHook(Win32.EVENT_SYSTEM_FOREGROUND, Win32.EVENT_SYSTEM_FOREGROUND, callback, 0, flags);
                if (hookObj != IntPtr.Zero) _trackedHandles.Add(hookObj);
                if (hookFg != IntPtr.Zero) _trackedHandles.Add(hookFg);
                if (hookObj != IntPtr.Zero || hookFg != IntPtr.Zero)
                {
                    registered = true;
                    Interlocked.Increment(ref _activeSubscriptions);
                }
            }
            catch
            {
                // Bounded polling fallback operates cleanly if hook registration is restricted
            }
        });

        return sub;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        uint tid = _nativeThreadId;
        if (tid != 0)
        {
            Win32.PostThreadMessage(tid, Win32.WM_QUIT, UIntPtr.Zero, IntPtr.Zero);
        }

        try { _thread?.Join(300); } catch { }
        try { _ready?.Dispose(); } catch { }
    }
}

public sealed class UiAutomationService : IDisposable
{
    private readonly MonitorManager _monitors;
    private readonly NativeUia3Client _uia3 = new();
    private readonly WinEventHookMessageLoop _hookLoop = new();
    private static readonly int CurrentPid = Environment.ProcessId;

    public string BackendName => _uia3.IsAvailable ? "UIA3" : "UIA2";
    public int ActiveWinEventSubscriptionCount => _hookLoop.ActiveSubscriptionCount;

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

    private static readonly HashSet<string> KnownPopupClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "#32768",              // Classic Win32 context menu
        "ComboLBox",           // Win32 combo dropdown
        "DropDown",            // Legacy dropdown
        "Popup",               // WPF/WinUI popup
        "Xaml_WindowedPopupClass", // Win11 XAML flyouts & context menus
        "NetUIHWND",           // Office ribbon/dropdown popups
        "Chrome_WidgetWin_1",  // Chromium/Edge/Electron context menus & dropdowns (when untitled)
        "MozillaDropShadowWindowClass"
    };

    public UiAutomationService(MonitorManager monitors)
    {
        _monitors = monitors;
    }

    /// <summary>
    /// Subscribes to out-of-context UIA/WinEvent state, value, name, focus, and foreground changes
    /// on a dedicated Win32 message-loop thread so registration, callbacks, and removal always run
    /// on the same message-loop thread and unhook deterministically on every exit.
    /// </summary>
    public CoalescedChangeSubscription SubscribeUiaChanges(MonitorInfoDto monitor, long? windowHandle = null)
    {
        uint targetPid = 0;
        if (windowHandle.HasValue && windowHandle.Value != 0)
        {
            Win32.GetWindowThreadProcessId(new IntPtr(windowHandle.Value), out targetPid);
        }

        return _hookLoop.Subscribe(targetPid, windowHandle);
    }

    public List<WindowInfoDto> ListWindows(int? filterMonitorIndex = null)
    {
        var results = new List<WindowInfoDto>();
        IntPtr fg = Win32.GetForegroundWindow();
        int zOrder = 0;

        Win32.EnumWindows((hWnd, lParam) =>
        {
            if (!Win32.IsWindowVisible(hWnd)) return true;
            if (Win32.IsWindowCloaked(hWnd)) return true;

            int exStyle = Win32.GetWindowLong(hWnd, Win32.GWL_EXSTYLE);
            if ((exStyle & (Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_TRANSPARENT)) != 0) return true;

            string title = Win32.GetWindowTitle(hWnd);
            if (string.IsNullOrWhiteSpace(title)) return true;

            Win32.GetWindowThreadProcessId(hWnd, out uint pid);

            if (!Win32.GetWindowRect(hWnd, out var rect)) return true;
            bool minimized = Win32.IsIconic(hWnd);
            if (!minimized && (rect.Width < 50 || rect.Height < 30)) return true;

            int monIdx = minimized
                ? _monitors.GetPrimaryMonitor().Index
                : _monitors.FindMonitorIndexForRect(rect.Left, rect.Top, rect.Width, rect.Height);

            if (filterMonitorIndex.HasValue && !minimized && monIdx != filterMonitorIndex.Value)
                return true;

            var (procName, isElevated) = Win32.QueryProcessInfoFast(pid);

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
                IsElevated = isElevated,
                X = rect.Left,
                Y = rect.Top,
                Width = rect.Width,
                Height = rect.Height,
                ZOrder = zOrder++
            });
            return true;
        }, IntPtr.Zero);

        return results;
    }

    /// <summary>
    /// Discovers top-most visible popup menus, combo dropdowns, Win11 XAML flyouts, and untitled
    /// floating menus on the target monitor (which ListWindows skips due to WS_EX_TOOLWINDOW or empty title).
    /// </summary>
    private List<(IntPtr Handle, string ProcessName, Win32.RECT Rect)> FindVisiblePopupsOnMonitor(MonitorInfoDto monitor)
    {
        var popups = new List<(IntPtr, string, Win32.RECT)>();
        IntPtr fg = Win32.GetForegroundWindow();
        Win32.GetWindowThreadProcessId(fg, out uint fgPid);

        Win32.EnumWindows((hWnd, _) =>
        {
            if (popups.Count >= 2) return false;
            if (!Win32.IsWindowVisible(hWnd) || Win32.IsWindowCloaked(hWnd) || Win32.IsIconic(hWnd))
                return true;

            Win32.GetWindowThreadProcessId(hWnd, out uint pid);
            int exStyle = Win32.GetWindowLong(hWnd, Win32.GWL_EXSTYLE);
            if ((int)pid == CurrentPid && (exStyle & Win32.WS_EX_TRANSPARENT) != 0) return true;

            if (!Win32.GetWindowRect(hWnd, out var rect)) return true;
            if (rect.Width < 24 || rect.Height < 20) return true;

            int monIdx = _monitors.FindMonitorIndexForRect(rect.Left, rect.Top, rect.Width, rect.Height);
            if (monIdx != monitor.Index) return true;

            string cls = Win32.GetWindowClassName(hWnd);
            string title = Win32.GetWindowTitle(hWnd);
            int style = Win32.GetWindowLong(hWnd, Win32.GWL_STYLE);

            bool isKnownMenuClass = KnownPopupClasses.Contains(cls);
            bool isOwnedPopup = pid == fgPid && string.IsNullOrWhiteSpace(title) &&
                                (((style & Win32.WS_POPUP) != 0) || ((exStyle & Win32.WS_EX_TOPMOST) != 0));

            if (isKnownMenuClass || isOwnedPopup)
            {
                // Ignore transparent 1px helper windows or full-monitor invisible overlays
                if (rect.Width >= monitor.Width && rect.Height >= monitor.Height)
                    return true;
                var (procName, _) = Win32.QueryProcessInfoFast(pid);
                popups.Add((hWnd, procName, rect));
            }
            return true;
        }, IntPtr.Zero);

        return popups;
    }

    public WindowInfoDto? FindWindow(string? titleContains, string? processName, long? handle = null)
    {
        var all = ListWindows();
        if (handle.HasValue && handle.Value != 0)
            return all.FirstOrDefault(w => w.Handle == handle.Value);

        return all
            .Where(w =>
            {
                bool titleMatch = string.IsNullOrWhiteSpace(titleContains) ||
                                  w.Title.Contains(titleContains, StringComparison.OrdinalIgnoreCase);
                bool procMatch = string.IsNullOrWhiteSpace(processName) ||
                                 w.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase) ||
                                 w.ProcessName.Contains(processName, StringComparison.OrdinalIgnoreCase);
                return titleMatch && procMatch;
            })
            .OrderBy(w => w.IsMinimized ? 1 : 0)
            .ThenByDescending(w => !string.IsNullOrWhiteSpace(processName) && w.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(w => w.IsForeground)
            .ThenBy(w => w.ZOrder)
            .FirstOrDefault();
    }

    public int? GetWindowMonitorIndex(long handle)
    {
        var hWnd = new IntPtr(handle);
        if (hWnd == IntPtr.Zero || Win32.IsIconic(hWnd)) return null;
        if (!Win32.GetWindowRect(hWnd, out var rect) || rect.Width < 20 || rect.Height < 20) return null;
        return _monitors.FindMonitorIndexForRect(rect.Left, rect.Top, rect.Width, rect.Height);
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

        // Apply twice if DPI changes across monitors so PerMonitorV2 windows settle to exact target dimensions
        Win32.SetWindowPos(hWnd, IntPtr.Zero, x, y, w, h, Win32.SWP_NOZORDER | Win32.SWP_SHOWWINDOW);
        Win32.SetWindowPos(hWnd, IntPtr.Zero, x, y, w, h, Win32.SWP_NOZORDER | Win32.SWP_SHOWWINDOW);
        Win32.ForceForegroundWindow(hWnd);

        if (maximize)
        {
            Thread.Sleep(25);
            Win32.ShowWindow(hWnd, Win32.SW_SHOWMAXIMIZED);
        }
        return true;
    }

    public bool TryDirectInvoke(int screenX, int screenY, out string patternUsed) =>
        _uia3.TryDirectInvokeAtPoint(screenX, screenY, out patternUsed);

    public bool TryDirectSetValue(int screenX, int screenY, string value) =>
        _uia3.TryDirectSetValueAtPoint(screenX, screenY, value);

    /// <summary>
    /// High-speed UIA3 collection with:
    /// - Popup/context-menu/dropdown discovery FIRST (so open menus take priority & occlude behind them)
    /// - True Win32 Z-order occlusion filtering (never returns ghost elements behind foreground windows)
    /// - Single-IPC FindAllBuildCache on native Windows apps (~15-40ms)
    /// - Rich control state metadata (HasFocus, ToggleState, IsSelected, ExpandState, IsReadOnly, ClickablePoint)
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
        int maxElements = 80,
        int timeoutMs = 420,
        bool shallowOnly = false,
        int startingElementId = 1)
    {
        var result = new List<UiElementInfo>(maxElements);
        var sw = Stopwatch.StartNew();

        // Keep true Z-order (EnumWindows returns top-to-bottom), foreground first if present
        var windowsOnMonitor = (prelistedMonitorWindows ?? ListWindows(monitor.Index))
            .Where(w => !w.IsMinimized)
            .OrderByDescending(w => w.IsForeground)
            .ThenBy(w => w.ZOrder)
            .Take(2)
            .ToList();

        var seenCenters = new HashSet<(int, int)>();
        var occluderRects = new List<Win32.RECT>();
        int nextId = Math.Max(1, startingElementId);

        int clipLeft = monitor.X + cropMonitorX;
        int clipTop = monitor.Y + cropMonitorY;
        int clipRight = clipLeft + cropW;
        int clipBottom = clipTop + cropH;

        // 1. Inspect top-most visible popup menus / combo dropdowns / XAML flyouts first!
        var popups = FindVisiblePopupsOnMonitor(monitor);
        foreach (var (popupHwnd, popupProc, popupRect) in popups)
        {
            if (sw.ElapsedMilliseconds > timeoutMs || result.Count >= maxElements)
                break;

            if (_uia3.IsAvailable)
            {
                _uia3.CollectForWindow(
                    popupHwnd, popupProc, isPopupWindow: true, sw, timeoutMs, maxElements,
                    shallowOnly: false, clipLeft, clipTop, clipRight, clipBottom,
                    scaleX, scaleY, occluderRects, seenCenters, result, ref nextId);
            }
            else
            {
                CollectManagedFallback(
                    popupHwnd, sw, timeoutMs, maxElements, clipLeft, clipTop, clipRight, clipBottom,
                    scaleX, scaleY, occluderRects, seenCenters, result, ref nextId);
            }

            occluderRects.Add(popupRect);
        }

        // 2. Inspect visible top-level windows in Z-order, adding each window's rect to occluderRects afterward
        foreach (var win in windowsOnMonitor)
        {
            if (sw.ElapsedMilliseconds > timeoutMs || result.Count >= maxElements)
                break;

            // Skip elevated admin windows if DeepLink is non-elevated (avoids wasted RPC timeout)
            if (win.IsElevated && !Win32.CurrentProcessIsElevated)
            {
                occluderRects.Add(new Win32.RECT { Left = win.X, Top = win.Y, Right = win.X + win.Width, Bottom = win.Y + win.Height });
                continue;
            }

            var hwnd = new IntPtr(win.Handle);
            if (_uia3.IsAvailable)
            {
                _uia3.CollectForWindow(
                    hwnd, win.ProcessName, isPopupWindow: false, sw, timeoutMs, maxElements,
                    shallowOnly, clipLeft, clipTop, clipRight, clipBottom,
                    scaleX, scaleY, occluderRects, seenCenters, result, ref nextId);
            }
            else
            {
                CollectManagedFallback(
                    hwnd, sw, timeoutMs, maxElements, clipLeft, clipTop, clipRight, clipBottom,
                    scaleX, scaleY, occluderRects, seenCenters, result, ref nextId);
            }

            // Record this window as an occluder so lower Z-order windows never emit ghost badges behind it
            // Inset slightly by 6px to ignore invisible DWM drop-shadow borders
            occluderRects.Add(new Win32.RECT
            {
                Left = win.X + 6,
                Top = win.Y + 2,
                Right = win.X + win.Width - 6,
                Bottom = win.Y + win.Height - 6
            });
        }

        return result;
    }

    /// <summary>
    /// Searches a list of UI elements by name, automationId, and optional controlType,
    /// ranked by exactness so semantic batch clicks hit the right control every time.
    /// </summary>
    public static List<UiElementInfo> FindMatchingElements(
        IReadOnlyList<UiElementInfo> elements,
        string? elementName,
        string? automationId = null,
        string? controlType = null,
        (int ScreenX, int ScreenY)? nearScreenPoint = null)
    {
        var scored = new List<(UiElementInfo El, int Score)>();

        foreach (var el in elements)
        {
            if (!string.IsNullOrWhiteSpace(controlType) &&
                !el.ControlType.Equals(controlType, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int score = 0;

            if (!string.IsNullOrWhiteSpace(automationId))
            {
                if (string.Equals(el.AutomationId, automationId, StringComparison.OrdinalIgnoreCase))
                    score += 200;
                else if (el.AutomationId != null && el.AutomationId.Contains(automationId, StringComparison.OrdinalIgnoreCase))
                    score += 110;
                else
                    continue;
            }

            if (!string.IsNullOrWhiteSpace(elementName))
            {
                string q = elementName.Trim();
                if (el.Name.Equals(q, StringComparison.OrdinalIgnoreCase))
                    score += 160;
                else if (el.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                    score += 110;
                else if (el.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                    score += 80;
                else if (el.Value != null && el.Value.Contains(q, StringComparison.OrdinalIgnoreCase))
                    score += 65;
                else if (el.AutomationId != null && el.AutomationId.Contains(q, StringComparison.OrdinalIgnoreCase))
                    score += 55;
                else
                    continue;
            }

            if (score > 0 || (!string.IsNullOrWhiteSpace(controlType) && string.IsNullOrWhiteSpace(elementName) && string.IsNullOrWhiteSpace(automationId)))
            {
                scored.Add((el, score));
            }
        }

        if (nearScreenPoint.HasValue && scored.Count > 0)
        {
            var anchor = nearScreenPoint.Value;
            int bestScore = scored.Max(x => x.Score);
            int minKeep = bestScore >= 140 ? 90 : 0;
            return scored
                .Where(x => x.Score >= minKeep)
                .OrderBy(x => NativeOcrService.RowWeightedDistance(x.El.CenterScreenX, x.El.CenterScreenY, anchor.ScreenX, anchor.ScreenY))
                .ThenByDescending(x => x.Score)
                .Select(x => x.El)
                .ToList();
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.El.ScreenY)
            .ThenBy(x => x.El.ScreenX)
            .Select(x => x.El)
            .ToList();
    }

    private static void CollectManagedFallback(
        IntPtr hwnd,
        Stopwatch sw,
        int timeoutMs,
        int maxElements,
        int clipLeft,
        int clipTop,
        int clipRight,
        int clipBottom,
        double scaleX,
        double scaleY,
        IReadOnlyList<Win32.RECT> occluderRects,
        HashSet<(int, int)> seenCenters,
        List<UiElementInfo> output,
        ref int nextId)
    {
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root == null) return;

            var req = new CacheRequest
            {
                TreeScope = TreeScope.Element | TreeScope.Children,
                AutomationElementMode = AutomationElementMode.Full,
                TreeFilter = System.Windows.Automation.Automation.ControlViewCondition
            };
            req.Add(AutomationElement.RuntimeIdProperty);
            req.Add(AutomationElement.IsOffscreenProperty);
            req.Add(AutomationElement.IsEnabledProperty);
            req.Add(AutomationElement.BoundingRectangleProperty);
            req.Add(AutomationElement.ControlTypeProperty);
            req.Add(AutomationElement.NameProperty);
            req.Add(AutomationElement.AutomationIdProperty);
            req.Add(AutomationElement.IsPasswordProperty);
            req.Add(AutomationElement.HasKeyboardFocusProperty);
            req.Add(ValuePattern.Pattern);
            req.Add(ValuePattern.ValueProperty);

            var queue = new Queue<(AutomationElement Node, int Depth)>();
            queue.Enqueue((root, 0));
            int visited = 0;

            while (queue.Count > 0 && output.Count < maxElements && visited < 120 && sw.ElapsedMilliseconds <= timeoutMs)
            {
                var (node, depth) = queue.Dequeue();
                visited++;
                AutomationElement cachedParent;
                AutomationElementCollection children;
                try
                {
                    cachedParent = node.GetUpdatedCache(req);
                    children = cachedParent.CachedChildren;
                }
                catch { continue; }

                int childCount = Math.Min(children.Count, 80);
                for (int i = 0; i < childCount && output.Count < maxElements && sw.ElapsedMilliseconds <= timeoutMs; i++)
                {
                    AutomationElement child;
                    try { child = children[i]; } catch { continue; }

                    try
                    {
                        var cur = child.Cached;
                        if (cur.IsOffscreen || !cur.IsEnabled) continue;
                        var rect = cur.BoundingRectangle;
                        if (rect.IsEmpty || double.IsInfinity(rect.X) || rect.Width < 6 || rect.Height < 6) continue;

                        int left = (int)Math.Round(rect.Left);
                        int top = (int)Math.Round(rect.Top);
                        int right = (int)Math.Round(rect.Right);
                        int bottom = (int)Math.Round(rect.Bottom);
                        if (right <= clipLeft || left >= clipRight || bottom <= clipTop || top >= clipBottom) continue;

                        var ct = cur.ControlType;
                        bool isFullPane = rect.Width >= (clipRight - clipLeft) * 0.96 && rect.Height >= (clipBottom - clipTop) * 0.96;

                        if (InteractiveTypes.Contains(ct) && (!isFullPane || ct == ControlType.Edit || ct == ControlType.Document))
                        {
                            int cl = Math.Clamp(left, clipLeft, clipRight - 1);
                            int ctTop = Math.Clamp(top, clipTop, clipBottom - 1);
                            int cr = Math.Clamp(right, clipLeft + 1, clipRight);
                            int cb = Math.Clamp(bottom, clipTop + 1, clipBottom);
                            int w = cr - cl, h = cb - ctTop;
                            int cx = cl + w / 2, cy = ctTop + h / 2;

                            bool occluded = false;
                            for (int o = 0; o < occluderRects.Count; o++)
                            {
                                var r = occluderRects[o];
                                if (cx >= r.Left && cx < r.Right && cy >= r.Top && cy < r.Bottom) { occluded = true; break; }
                            }

                            if (!occluded && w >= 6 && h >= 6)
                            {
                                string name = (cur.Name ?? string.Empty).Trim();
                                string? autoId = string.IsNullOrWhiteSpace(cur.AutomationId) ? null : cur.AutomationId.Trim();
                                string? val = TryGetCachedValue(child, cur.IsPassword);
                                if ((!string.IsNullOrEmpty(name) || !string.IsNullOrEmpty(val) || ct == ControlType.Edit || ct == ControlType.Document) &&
                                    seenCenters.Add((cx / 6, cy / 6)))
                                {
                                    int imgX = (int)Math.Round((cl - clipLeft) / scaleX);
                                    int imgY = (int)Math.Round((ctTop - clipTop) / scaleY);
                                    int imgW = Math.Max(1, (int)Math.Round(w / scaleX));
                                    int imgH = Math.Max(1, (int)Math.Round(h / scaleY));
                                    string? rtId = TryGetCachedRuntimeId(child);
                                    output.Add(new UiElementInfo
                                    {
                                        Id = nextId++,
                                        WindowHandle = hwnd.ToInt64(),
                                        RuntimeId = rtId,
                                        ControlType = CleanControlTypeName(ct),
                                        Name = name.Length > 80 ? name[..80] + "…" : name,
                                        Value = val != null && val.Length > 80 ? val[..80] + "…" : val,
                                        AutomationId = autoId,
                                        Source = "uia",
                                        HasFocus = cur.HasKeyboardFocus,
                                        ImageX = imgX,
                                        ImageY = imgY,
                                        ImageW = imgW,
                                        ImageH = imgH,
                                        CenterImageX = imgX + imgW / 2,
                                        CenterImageY = imgY + imgH / 2,
                                        ScreenX = cl,
                                        ScreenY = ctTop,
                                        ScreenW = w,
                                        ScreenH = h,
                                        ClickScreenX = cx,
                                        ClickScreenY = cy
                                    });
                                }
                            }
                        }

                        if (depth + 1 < 10 && !LeafControlTypes.Contains(ct))
                            queue.Enqueue((child, depth + 1));
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    private static string? TryGetCachedRuntimeId(AutomationElement node)
    {
        try
        {
            if (node.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty, true) is int[] ids && ids.Length > 0)
                return string.Join(".", ids);
        }
        catch { }
        return null;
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

    public void Dispose()
    {
        _hookLoop.Dispose();
        _uia3.Dispose();
    }
}
