using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using GeminiDesktop.Automation;
using GeminiDesktop.Host;
using GeminiDesktop.Mcp;
using GeminiDesktop.Models;
using GeminiDesktop.Native;

namespace DeepLink.Tests;

public sealed class FakeMonotonicClock : IMonotonicClock
{
    private long _elapsedMs;
    public readonly List<(long AtMs, Action Callback)> ScheduledEvents = new();

    public long ElapsedMs => _elapsedMs;

    public void Advance(long deltaMs)
    {
        if (deltaMs <= 0) return;
        long target = _elapsedMs + deltaMs;

        while (true)
        {
            var next = ScheduledEvents
                .Where(e => e.AtMs <= target)
                .OrderBy(e => e.AtMs)
                .FirstOrDefault();

            if (next.Callback == null) break;
            ScheduledEvents.Remove(next);
            _elapsedMs = Math.Max(_elapsedMs, next.AtMs);
            next.Callback();
        }

        _elapsedMs = target;
    }

    public void ScheduleAt(long atMs, Action callback)
    {
        ScheduledEvents.Add((atMs, callback));
    }

    public Func<int, CancellationToken, Task>? AsyncDelayHook { get; set; }

    public async Task DelayAsync(int ms, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (AsyncDelayHook != null)
        {
            await AsyncDelayHook(ms, ct);
        }
        Advance(Math.Max(0, ms));
        ct.ThrowIfCancellationRequested();
    }
}

public sealed class FakeDisplayProvider : IDisplayProvider
{
    public List<MonitorInfoDto> Monitors { get; } = new();

    public FakeDisplayProvider(params MonitorInfoDto[] monitors)
    {
        if (monitors.Length == 0)
        {
            Monitors.Add(new MonitorInfoDto
            {
                Index = 1,
                DeviceName = @"\\.\DISPLAY_TEST1",
                Label = "Monitor 1 (Test Primary) - 1920×1080",
                IsPrimary = true,
                IsSelected = true,
                X = 0, Y = 0, Width = 1920, Height = 1080,
                WorkX = 0, WorkY = 0, WorkWidth = 1920, WorkHeight = 1040
            });
        }
        else
        {
            Monitors.AddRange(monitors);
        }
    }

    public List<MonitorInfoDto> GetMonitors(int selectedMonitorIndex = 0) =>
        Monitors.Select(m => new MonitorInfoDto
        {
            Index = m.Index,
            DeviceName = m.DeviceName,
            Label = m.Label,
            IsPrimary = m.IsPrimary,
            IsSelected = m.Index == selectedMonitorIndex,
            X = m.X, Y = m.Y, Width = m.Width, Height = m.Height,
            WorkX = m.WorkX, WorkY = m.WorkY, WorkWidth = m.WorkWidth, WorkHeight = m.WorkHeight
        }).ToList();

    public MonitorInfoDto GetPrimaryMonitor() =>
        GetMonitors().FirstOrDefault(m => m.IsPrimary) ?? GetMonitors()[0];

    public MonitorInfoDto GetMonitorByIndex(int index)
    {
        var all = GetMonitors(index);
        return (index >= 1 && index <= all.Count) ? all[index - 1] : (all.FirstOrDefault(m => m.IsPrimary) ?? all[0]);
    }

    public int FindMonitorIndexForPoint(int screenX, int screenY)
    {
        foreach (var m in Monitors)
        {
            if (screenX >= m.X && screenX < m.X + m.Width &&
                screenY >= m.Y && screenY < m.Y + m.Height)
                return m.Index;
        }
        return GetPrimaryMonitor().Index;
    }

    public int FindMonitorIndexForRect(int x, int y, int width, int height) =>
        FindMonitorIndexForPoint(x + width / 2, y + height / 2);

    public (int ScreenX, int ScreenY) ClampToMonitor(MonitorInfoDto monitor, int screenX, int screenY) =>
        (Math.Clamp(screenX, monitor.X + 1, monitor.X + monitor.Width - 2),
         Math.Clamp(screenY, monitor.Y + 1, monitor.Y + monitor.Height - 2));

    public bool IsInsideMonitor(MonitorInfoDto monitor, int screenX, int screenY) =>
        screenX >= monitor.X && screenX < monitor.X + monitor.Width &&
        screenY >= monitor.Y && screenY < monitor.Y + monitor.Height;
}

public sealed record RecordedInputAction(
    string Kind,
    int? X = null,
    int? Y = null,
    int? ToX = null,
    int? ToY = null,
    string? Text = null,
    string? Button = null,
    int Clicks = 0);

public sealed class FakeDesktopInputProvider : IDesktopInputProvider
{
    private string _clipboardText = string.Empty;
    private uint _clipboardSequence = 1;
    public bool SmoothCursorGlide { get; set; } = true;
    public SpeedProfile SpeedProfile { get; set; } = SpeedProfile.Hyperdrive;
    public Func<bool>? IsStopSignaled { get; set; }

    public string ClipboardText
    {
        get => _clipboardText;
        set
        {
            _clipboardText = value ?? string.Empty;
            _clipboardSequence++;
        }
    }

    public bool ClipboardHasNonTextObject { get; set; }
    public bool SimulateClipboardWriteFailure { get; set; }
    public bool SimulatePartialTypingFailure { get; set; }
    public Action? OnAfterClipboardPasteKeystroke { get; set; }
    public int NextLaunchPid { get; set; } = 4242;
    public readonly List<RecordedInputAction> Actions = new();
    public Action<RecordedInputAction>? OnAction;

    private void CheckStop(CancellationToken ct)
    {
        if (IsStopSignaled?.Invoke() == true)
            throw new OperationCanceledException("Synchronous stop signal active.");
        ct.ThrowIfCancellationRequested();
    }

    public void SetHighResolutionTiming(bool enabled) { }
    public void ReleaseAllStuckInputs() { }
    public void RestoreSystemCursors() { }

    public Action? BeforeMouseDownHook { get; set; }

    public Task MoveCursorAsync(int targetX, int targetY, CancellationToken ct, int? glideMsOverride = null, (int Width, int Height)? targetSize = null)
    {
        CheckStop(ct);
        Record(new RecordedInputAction("move", X: targetX, Y: targetY));
        return Task.CompletedTask;
    }

    public Task ClickAsync(
        int screenX,
        int screenY,
        string button,
        int clicks,
        IReadOnlyList<string>? modifiers,
        CancellationToken ct,
        (int Width, int Height)? targetSize = null,
        Func<(int ScreenX, int ScreenY)>? preMouseDownRecheck = null)
    {
        CheckStop(ct);
        BeforeMouseDownHook?.Invoke();
        CheckStop(ct);
        if (preMouseDownRecheck != null)
        {
            var updated = preMouseDownRecheck();
            screenX = updated.ScreenX;
            screenY = updated.ScreenY;
        }
        Record(new RecordedInputAction("click", X: screenX, Y: screenY, Button: button, Clicks: clicks));
        return Task.CompletedTask;
    }

    public Task DragAsync(int fromX, int fromY, int toX, int toY, string button, CancellationToken ct)
    {
        CheckStop(ct);
        Record(new RecordedInputAction("drag", X: fromX, Y: fromY, ToX: toX, ToY: toY, Button: button));
        return Task.CompletedTask;
    }

    public Task ScrollAsync(int? screenX, int? screenY, int deltaY, int deltaX, CancellationToken ct)
    {
        CheckStop(ct);
        Record(new RecordedInputAction("scroll", X: screenX, Y: screenY, Text: $"dy={deltaY},dx={deltaX}"));
        return Task.CompletedTask;
    }

    public Task TypeTextAsync(string text, CancellationToken ct)
    {
        CheckStop(ct);
        if (SimulatePartialTypingFailure)
            throw new InputDeliveryException((uint)(text.Length * 2), 1, "FakeUnicodeBurst");
        Record(new RecordedInputAction("type", Text: text));
        return Task.CompletedTask;
    }

    public Task PressKeysAsync(string chord, CancellationToken ct)
    {
        CheckStop(ct);
        Record(new RecordedInputAction("keys", Text: chord));
        if (string.Equals(chord, "Ctrl+V", StringComparison.OrdinalIgnoreCase))
            OnAfterClipboardPasteKeystroke?.Invoke();
        return Task.CompletedTask;
    }

    public string GetClipboardText() => ClipboardText;
    public void SetClipboardText(string text) => ClipboardText = text ?? string.Empty;

    public ClipboardSnapshot CaptureClipboardSnapshot()
    {
        if (ClipboardHasNonTextObject)
            return new ClipboardSnapshot(Succeeded: true, CanPreserve: false, IsEmpty: false, Text: string.Empty, SequenceNumber: _clipboardSequence);

        return new ClipboardSnapshot(
            Succeeded: true,
            CanPreserve: true,
            IsEmpty: string.IsNullOrEmpty(_clipboardText),
            Text: _clipboardText,
            SequenceNumber: _clipboardSequence);
    }

    public bool TryWriteClipboardAndConfirm(string text, out uint sequenceNumber)
    {
        if (SimulateClipboardWriteFailure)
        {
            sequenceNumber = 0;
            return false;
        }

        ClipboardText = text ?? string.Empty;
        sequenceNumber = _clipboardSequence;
        return true;
    }

    public bool IsClipboardOwned(string expectedOwnedText, uint expectedSequenceNumber) =>
        _clipboardSequence == expectedSequenceNumber &&
        string.Equals(_clipboardText, expectedOwnedText, StringComparison.Ordinal);

    public bool TryRestoreClipboardIfOwned(ClipboardSnapshot prior, string expectedOwnedText, uint expectedSequenceNumber)
    {
        if (!prior.Succeeded || !prior.CanPreserve)
            return false;

        if (_clipboardSequence != expectedSequenceNumber ||
            !string.Equals(_clipboardText, expectedOwnedText, StringComparison.Ordinal))
        {
            return false;
        }

        ClipboardText = prior.IsEmpty ? string.Empty : prior.Text;
        return true;
    }

    public int LaunchTarget(string target, string? arguments)
    {
        Record(new RecordedInputAction("launch", Text: $"{target} {arguments}".Trim()));
        return NextLaunchPid;
    }

    private void Record(RecordedInputAction act)
    {
        Actions.Add(act);
        OnAction?.Invoke(act);
    }

    public void Dispose() { }
}

public sealed class FakeOverlayFeedback : IOverlayFeedback
{
    public bool IsAllExcludedFromCapture { get; set; } = true;
    public bool ShowCustomCursor { get; set; } = true;
    public readonly List<string> StatusHistory = new();
    public readonly List<string> RippleLabels = new();
    public readonly List<string> HighlightLabels = new();

    public void ActivateAllMonitorsScanning(IReadOnlyList<MonitorInfoDto> monitors, int primaryFocusIndex, bool readOnlyObserver = false) { }
    public void ActivateSingleMonitor(MonitorInfoDto monitor, string actionText, bool readOnlyObserver = false) => StatusHistory.Add(actionText);
    public void ShowPausedForUser(MonitorInfoDto monitor, string reason) => StatusHistory.Add($"PAUSED:{reason}");
    public void UpdateActionStatus(string actionText) => StatusHistory.Add(actionText);
    public void DeactivateAll() { }
    public void FlashEscAborted() => StatusHistory.Add("ESC_ABORTED");
    public void ShowClickRipple(int screenX, int screenY, string label) => RippleLabels.Add(label);
    public void ShowHighlightBox(int screenX, int screenY, int screenW, int screenH, string? label, int durationMs = 1100)
    {
        if (!string.IsNullOrEmpty(label)) HighlightLabels.Add(label);
    }
    public void ShowDragPath(int fromX, int fromY, int toX, int toY) { }
    public void Dispose() { }
}

public sealed class FakeSafetyHooks : ISafetyHooks
{
    public bool EscInstalled => true;
    public bool MouseInstalled => true;
    public bool EscArmed { get; set; }
    public bool TakeoverArmed { get; set; }
    public bool TakeoverEnabled { get; set; } = true;
    public event Action<string>? SynchronousStopSignaled;
    public event Action? EscTriggered;
    public event Action<string>? UserTakeoverTriggered;

    public void TriggerEsc()
    {
        SynchronousStopSignaled?.Invoke("esc");
        EscTriggered?.Invoke();
    }

    public void TriggerTakeover(string reason = "User moved physical mouse")
    {
        SynchronousStopSignaled?.Invoke("takeover");
        UserTakeoverTriggered?.Invoke(reason);
    }

    public void Dispose() { }
}

public sealed class InMemorySettingsStore : ISettingsStore
{
    public AppSettings Settings { get; }

    public InMemorySettingsStore(AppSettings? settings = null)
    {
        Settings = settings ?? new AppSettings
        {
            SpeedProfileName = nameof(SpeedProfile.Hyperdrive),
            TurboMode = true,
            RestrictToFramedMonitor = true,
            EnableNativeOcr = true,
            YieldOnMouseMove = true,
            ReadOnlyObserverMode = false
        };
    }

    public void Save() { } // Never writes to %LOCALAPPDATA%
}

public sealed class FakeDesktopInspectionProvider : IDesktopInspectionProvider
{
    private readonly FakeMonotonicClock _clock;
    private readonly FakeDisplayProvider _displays;

    public string UiaBackendName { get; set; } = "UIA3-Fake";
    public bool NativeOcrAvailable { get; set; } = true;
    public string CaptureBackendName { get; set; } = "DXGI"; // "DXGI" or "GDI"
    public int VisualRevision { get; set; } = 1;
    public bool SuppressUiaEvents { get; set; }
    public int ActiveUiaSubscriptionCount { get; private set; }
    public long CpuReadbackBytes { get; private set; }
    public long OcrAreaEvaluatedPx { get; private set; }
    public int UiaScanCount { get; private set; }
    public int PixelBaselineCount { get; private set; }
    public int VisualStabilityCallCount { get; private set; }
    public bool FailOcr { get; set; }
    public OcrCompleteness? SimulatedOcrCompleteness { get; set; }
    public bool AssignSyntheticRuntimeIds { get; set; } = true;
    private readonly ConditionalWeakTable<UiElementInfo, string> _syntheticRuntimeIds = new();
    private int _nextSyntheticRuntimeSeq = 1;
    public Win32.RECT? LatestDirtyRoi { get; private set; }
    public readonly DisplayObservationBroker Broker;
    private readonly List<CoalescedChangeSubscription> _activeUiaSubs = new();

    public readonly List<WindowInfoDto> Windows = new();
    public readonly List<UiElementInfo> Elements = new();
    public readonly List<OcrLineInfo> OcrLines = new();
    public readonly List<RecordedInputAction> DirectUiaActions = new();

    public Func<int, int, (bool Handled, string Pattern)>? DirectInvokeHandler { get; set; }
    public Func<int, int, string, bool>? DirectSetValueHandler { get; set; }
    public Action? OnBeforeLiveQuery { get; set; }

    public DisplayObservationBroker ObservationBroker => Broker;

    public FakeDesktopInspectionProvider(FakeMonotonicClock clock, FakeDisplayProvider displays)
    {
        _clock = clock;
        _displays = displays;
        Broker = new DisplayObservationBroker(clock);
    }

    public void ResetTelemetry()
    {
        CpuReadbackBytes = 0;
        OcrAreaEvaluatedPx = 0;
        UiaScanCount = 0;
        PixelBaselineCount = 0;
        VisualStabilityCallCount = 0;
        LatestDirtyRoi = null;
    }

    public void EmitUiaChangeSignal()
    {
        if (SuppressUiaEvents) return;
        foreach (var s in _activeUiaSubs.ToArray())
            s.SignalFromCallback();
    }

    public void PublishDirtyRegion(MonitorInfoDto mon, Win32.RECT dirtyMonitorRelRect)
    {
        LatestDirtyRoi = dirtyMonitorRelRect;
        long area = (long)Math.Max(0, dirtyMonitorRelRect.Width) * Math.Max(0, dirtyMonitorRelRect.Height);
        Broker.PublishChange(mon, area, dirtyMonitorRelRect, CaptureBackendName);
    }

    public CoalescedChangeSubscription SubscribeUiaChanges(MonitorInfoDto monitor, long? windowHandle = null)
    {
        ActiveUiaSubscriptionCount++;
        CoalescedChangeSubscription? sub = null;
        sub = new CoalescedChangeSubscription(() =>
        {
            ActiveUiaSubscriptionCount = Math.Max(0, ActiveUiaSubscriptionCount - 1);
            if (sub != null) _activeUiaSubs.Remove(sub);
        });
        _activeUiaSubs.Add(sub);
        return sub;
    }

    public List<WindowInfoDto> ListWindows(int? filterMonitorIndex = null) =>
        Windows
            .Where(w => !filterMonitorIndex.HasValue || w.IsMinimized || w.MonitorIndex == filterMonitorIndex.Value)
            .Select(CloneWindow)
            .ToList();

    public WindowInfoDto? FindWindow(string? titleContains, string? processName, long? handle = null)
    {
        var all = ListWindows();
        if (handle.HasValue && handle.Value != 0)
            return all.FirstOrDefault(w => w.Handle == handle.Value);

        return all
            .Where(w =>
            {
                bool t = string.IsNullOrWhiteSpace(titleContains) || w.Title.Contains(titleContains, StringComparison.OrdinalIgnoreCase);
                bool p = string.IsNullOrWhiteSpace(processName) || w.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase) || w.ProcessName.Contains(processName, StringComparison.OrdinalIgnoreCase);
                return t && p;
            })
            .OrderBy(w => w.IsMinimized ? 1 : 0)
            .ThenByDescending(w => !string.IsNullOrWhiteSpace(processName) && w.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(w => w.IsForeground)
            .ThenBy(w => w.ZOrder)
            .FirstOrDefault();
    }

    public int? GetWindowMonitorIndex(long handle) =>
        Windows.FirstOrDefault(w => w.Handle == handle && !w.IsMinimized)?.MonitorIndex;

    public Win32.RECT? GetForegroundBoundsOnMonitor(MonitorInfoDto mon)
    {
        var fg = Windows.FirstOrDefault(w => w.IsForeground && !w.IsMinimized && w.MonitorIndex == mon.Index);
        if (fg == null) return null;
        return new Win32.RECT { Left = fg.X, Top = fg.Y, Right = fg.X + fg.Width, Bottom = fg.Y + fg.Height };
    }

    public string GetForegroundProcessName() =>
        Windows.FirstOrDefault(w => w.IsForeground && !w.IsMinimized)?.ProcessName ?? string.Empty;

    public long GetForegroundWindowHandle() =>
        Windows.FirstOrDefault(w => w.IsForeground && !w.IsMinimized)?.Handle ?? 0;

    public bool FocusWindow(long handle)
    {
        var target = Windows.FirstOrDefault(w => w.Handle == handle);
        if (target == null) return false;
        foreach (var w in Windows) w.IsForeground = false;
        target.IsForeground = true;
        target.IsMinimized = false;
        return true;
    }

    public bool MinimizeWindow(long handle)
    {
        var target = Windows.FirstOrDefault(w => w.Handle == handle);
        if (target == null) return false;
        target.IsMinimized = true;
        target.IsForeground = false;
        return true;
    }

    public bool MaximizeWindow(long handle)
    {
        var target = Windows.FirstOrDefault(w => w.Handle == handle);
        if (target == null) return false;
        target.IsMinimized = false;
        target.IsMaximized = true;
        FocusWindow(handle);
        return true;
    }

    public bool MoveWindowToMonitor(long handle, MonitorInfoDto monitor, bool maximize = false)
    {
        var target = Windows.FirstOrDefault(w => w.Handle == handle);
        if (target == null) return false;
        target.MonitorIndex = monitor.Index;
        target.X = monitor.WorkX + 40;
        target.Y = monitor.WorkY + 40;
        target.IsMinimized = false;
        if (maximize) target.IsMaximized = true;
        FocusWindow(handle);
        return true;
    }

    public bool TryDirectInvoke(int screenX, int screenY, out string patternUsed)
    {
        if (DirectInvokeHandler != null)
        {
            var (handled, pat) = DirectInvokeHandler(screenX, screenY);
            patternUsed = pat;
            if (handled) DirectUiaActions.Add(new RecordedInputAction("direct_invoke", X: screenX, Y: screenY, Text: pat));
            return handled;
        }
        patternUsed = string.Empty;
        return false;
    }

    public bool TryDirectSetValue(int screenX, int screenY, string value)
    {
        if (DirectSetValueHandler != null && DirectSetValueHandler(screenX, screenY, value))
        {
            DirectUiaActions.Add(new RecordedInputAction("direct_set_value", X: screenX, Y: screenY, Text: value));
            return true;
        }
        return false;
    }

    public ScreenCaptureResult CaptureUiOnly(MonitorInfoDto monitor, int targetWidth = 1280, SpeedProfile profile = SpeedProfile.Standard, int startingElementId = 1)
    {
        OnBeforeLiveQuery?.Invoke();
        UiaScanCount++;
        int targetW = monitor.Width > targetWidth ? targetWidth : monitor.Width;
        double ratio = (double)targetW / monitor.Width;
        int targetH = Math.Max(1, (int)Math.Round(monitor.Height * ratio));
        double scaleX = (double)monitor.Width / targetW;
        double scaleY = (double)monitor.Height / targetH;
        var wins = ListWindows(monitor.Index);
        var fg = wins.FirstOrDefault(w => w.IsForeground);
        return new ScreenCaptureResult
        {
            Monitor = monitor,
            ImageWidth = targetW,
            ImageHeight = targetH,
            ScaleX = scaleX,
            ScaleY = scaleY,
            CropOffsetMonitorX = 0,
            CropOffsetMonitorY = 0,
            CropPhysicalWidth = monitor.Width,
            CropPhysicalHeight = monitor.Height,
            UiaBackend = UiaBackendName,
            ElevatedForegroundWarning = (fg is { IsElevated: true })
                ? $"ELEVATED WINDOW (UIPI): Active window \"{fg.Title}\" ({fg.ProcessName}) is running as Administrator."
                : null,
            Elements = ProjectElements(monitor, 0, 0, monitor.Width, monitor.Height, scaleX, scaleY, startingElementId),
            Windows = wins,
            ForegroundWindow = fg
        };
    }

    public Task<(List<OcrLineInfo> Lines, long OcrMs, string Backend, OcrCompleteness Completeness)> CaptureOcrOnlyAsync(MonitorInfoDto monitor, CancellationToken ct, int maxWidth = 2560)
    {
        ct.ThrowIfCancellationRequested();
        OnBeforeLiveQuery?.Invoke();
        if (!NativeOcrAvailable)
            return Task.FromResult((new List<OcrLineInfo>(), 0L, "OCR-Unavailable", OcrCompleteness.Unavailable));
        if (FailOcr)
            return Task.FromResult((new List<OcrLineInfo>(), 1L, "OCR-Failed", OcrCompleteness.Failed));
        CpuReadbackBytes += (long)monitor.Width * monitor.Height * 4;
        OcrAreaEvaluatedPx += (long)monitor.Width * monitor.Height;
        int refW = monitor.Width > 1280 ? 1280 : monitor.Width;
        int refH = refW == monitor.Width ? monitor.Height : Math.Max(1, (int)Math.Round(monitor.Height * ((double)refW / monitor.Width)));
        double sx = (double)monitor.Width / refW;
        double sy = (double)monitor.Height / refH;

        if (SimulatedOcrCompleteness is OcrCompleteness forced)
        {
            if (forced is OcrCompleteness.Failed or OcrCompleteness.Unavailable)
                return Task.FromResult((new List<OcrLineInfo>(), 3L, CaptureBackendName, forced));
            var partialLines = ProjectOcrLines(monitor, 0, 0, monitor.Width, monitor.Height, sx, sy);
            if (forced == OcrCompleteness.Partial && partialLines.Count > 0)
                partialLines = partialLines.Take(Math.Max(0, partialLines.Count - 1)).ToList();
            return Task.FromResult((partialLines, 3L, CaptureBackendName, forced));
        }

        var lines = ProjectOcrLines(monitor, 0, 0, monitor.Width, monitor.Height, sx, sy);
        return Task.FromResult((lines, 5L, CaptureBackendName, OcrCompleteness.Complete));
    }

    public Task<(List<OcrLineInfo> Lines, long OcrMs, string Backend, bool UsedTightRoi, OcrCompleteness Completeness)> CaptureOcrRegionOrFullAsync(
        MonitorInfoDto monitor,
        Win32.RECT? preferredMonitorRelRoi,
        Func<IReadOnlyList<OcrLineInfo>, bool>? acceptRoiPredicate,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        OnBeforeLiveQuery?.Invoke();
        if (!NativeOcrAvailable)
            return Task.FromResult((new List<OcrLineInfo>(), 0L, "OCR-Unavailable", false, OcrCompleteness.Unavailable));
        if (FailOcr)
            return Task.FromResult((new List<OcrLineInfo>(), 1L, "OCR-Failed", false, OcrCompleteness.Failed));
        if (SimulatedOcrCompleteness is OcrCompleteness forcedFail &&
            forcedFail is OcrCompleteness.Failed or OcrCompleteness.Unavailable)
        {
            CpuReadbackBytes += (long)monitor.Width * monitor.Height * 4;
            OcrAreaEvaluatedPx += (long)monitor.Width * monitor.Height;
            return Task.FromResult((new List<OcrLineInfo>(), 3L, CaptureBackendName, false, forcedFail));
        }

        int refW = monitor.Width > 1280 ? 1280 : monitor.Width;
        int refH = refW == monitor.Width ? monitor.Height : Math.Max(1, (int)Math.Round(monitor.Height * ((double)refW / monitor.Width)));
        double sx = (double)monitor.Width / refW;
        double sy = (double)monitor.Height / refH;

        Win32.RECT? roi = preferredMonitorRelRoi ?? LatestDirtyRoi;
        if (roi.HasValue)
        {
            var r = roi.Value;
            int pad = 28;
            int rx = Math.Clamp(r.Left - pad, 0, Math.Max(0, monitor.Width - 64));
            int ry = Math.Clamp(r.Top - pad, 0, Math.Max(0, monitor.Height - 48));
            int rr = Math.Clamp(r.Right + pad, rx + 64, monitor.Width);
            int rb = Math.Clamp(r.Bottom + pad, ry + 48, monitor.Height);
            int rw = rr - rx;
            int rh = rb - ry;
            long roiArea = (long)rw * rh;
            long fullArea = (long)monitor.Width * monitor.Height;

            if (rw >= 48 && rh >= 32 && roiArea < fullArea * 3 / 4)
            {
                CpuReadbackBytes += roiArea * 4;
                OcrAreaEvaluatedPx += roiArea;
                var roiLines = ProjectOcrLines(monitor, rx, ry, rw, rh, sx, sy);
                if (acceptRoiPredicate == null || acceptRoiPredicate(roiLines))
                    return Task.FromResult((roiLines, 2L, CaptureBackendName, true, OcrCompleteness.Partial));
            }
        }

        CpuReadbackBytes += (long)monitor.Width * monitor.Height * 4;
        OcrAreaEvaluatedPx += (long)monitor.Width * monitor.Height;
        var fullLines = ProjectOcrLines(monitor, 0, 0, monitor.Width, monitor.Height, sx, sy);
        return Task.FromResult((fullLines, 5L, CaptureBackendName, false, SimulatedOcrCompleteness ?? OcrCompleteness.Complete));
    }

    public (string ImageBase64, string SavedPath, int Width, int Height, List<WindowInfoDto> AllWindows) CaptureAllMonitorsOverview(
        List<MonitorInfoDto> monitors,
        SpeedProfile profile = SpeedProfile.Standard)
    {
        foreach (var m in monitors)
            CpuReadbackBytes += (long)m.Width * m.Height * 4;
        return ("AA==", "", 1280, 720, ListWindows());
    }

    public Task<ScreenCaptureResult> CaptureMonitorAsync(
        MonitorInfoDto monitor,
        bool? annotate = null,
        bool includeUiTree = true,
        bool includeImage = true,
        bool fullResolution = false,
        SpeedProfile profile = SpeedProfile.Standard,
        bool? showGrid = null,
        bool? runOcr = null,
        bool enableAutoOcr = true,
        int? regionX = null,
        int? regionY = null,
        int? regionW = null,
        int? regionH = null,
        ScreenCaptureResult? previousImageCapture = null,
        (int ScreenX, int ScreenY)? lastClickMarker = null,
        int startingElementId = 1,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        OnBeforeLiveQuery?.Invoke();

        int cropMonX = 0, cropMonY = 0, cropW = monitor.Width, cropH = monitor.Height;
        if (regionX.HasValue && regionY.HasValue && regionW.HasValue && regionH.HasValue &&
            regionW.Value > 20 && regionH.Value > 20)
        {
            if (previousImageCapture != null && previousImageCapture.Monitor.Index == monitor.Index)
            {
                cropMonX = Math.Clamp(previousImageCapture.CropOffsetMonitorX + (int)Math.Round(regionX.Value * previousImageCapture.ScaleX), 0, monitor.Width - 20);
                cropMonY = Math.Clamp(previousImageCapture.CropOffsetMonitorY + (int)Math.Round(regionY.Value * previousImageCapture.ScaleY), 0, monitor.Height - 20);
                cropW = Math.Clamp((int)Math.Round(regionW.Value * previousImageCapture.ScaleX), 20, monitor.Width - cropMonX);
                cropH = Math.Clamp((int)Math.Round(regionH.Value * previousImageCapture.ScaleY), 20, monitor.Height - cropMonY);
            }
            else
            {
                cropMonX = Math.Clamp(regionX.Value, 0, monitor.Width - 20);
                cropMonY = Math.Clamp(regionY.Value, 0, monitor.Height - 20);
                cropW = Math.Clamp(regionW.Value, 20, monitor.Width - cropMonX);
                cropH = Math.Clamp(regionH.Value, 20, monitor.Height - cropMonY);
            }
        }

        int maxWidth = fullResolution ? int.MaxValue : 1280;
        int targetW = cropW > maxWidth ? maxWidth : cropW;
        int targetH = cropW > maxWidth ? Math.Max(1, (int)Math.Round(cropH * ((double)maxWidth / cropW))) : cropH;
        double scaleX = (double)cropW / targetW;
        double scaleY = (double)cropH / targetH;

        var wins = ListWindows(monitor.Index);
        var fg = wins.FirstOrDefault(w => w.IsForeground);
        if (includeUiTree) UiaScanCount++;
        bool doOcr = NativeOcrAvailable && !FailOcr && (runOcr == true || (runOcr != false && enableAutoOcr));
        OcrCompleteness ocrStatus = !doOcr
            ? (FailOcr ? OcrCompleteness.Failed : OcrCompleteness.Unavailable)
            : (SimulatedOcrCompleteness ?? ((cropW < monitor.Width || cropH < monitor.Height) ? OcrCompleteness.Partial : OcrCompleteness.Complete));
        if (includeImage || doOcr)
            CpuReadbackBytes += (long)cropW * cropH * 4;
        if (doOcr)
            OcrAreaEvaluatedPx += (long)cropW * cropH;
        var res = new ScreenCaptureResult
        {
            Monitor = monitor,
            ImageWidth = targetW,
            ImageHeight = targetH,
            ScaleX = scaleX,
            ScaleY = scaleY,
            CropOffsetMonitorX = cropMonX,
            CropOffsetMonitorY = cropMonY,
            CropPhysicalWidth = cropW,
            CropPhysicalHeight = cropH,
            CaptureBackend = CaptureBackendName,
            UiaBackend = UiaBackendName,
            OcrRan = doOcr && ocrStatus is OcrCompleteness.Complete or OcrCompleteness.Partial,
            OcrCompleteness = ocrStatus,
            ElevatedForegroundWarning = (fg is { IsElevated: true })
                ? $"ELEVATED WINDOW (UIPI): Active window \"{fg.Title}\" ({fg.ProcessName}) is running as Administrator."
                : null,
            ImageBase64 = includeImage ? "AA==" : string.Empty,
            ImageMimeType = "image/jpeg",
            Elements = includeUiTree ? ProjectElements(monitor, cropMonX, cropMonY, cropW, cropH, scaleX, scaleY, startingElementId) : new(),
            OcrLines = (doOcr && ocrStatus is OcrCompleteness.Complete or OcrCompleteness.Partial)
                ? ProjectOcrLines(monitor, cropMonX, cropMonY, cropW, cropH, scaleX, scaleY)
                : new(),
            Windows = wins,
            ForegroundWindow = fg
        };
        return Task.FromResult(res);
    }

    private int _lastPolledDxgiRevision = 1;

    private static byte[] MakeSyntheticThumb(int revision)
    {
        byte[] rgb = new byte[96 * 3]; // 96 sample pixels (>= 8 threshold)
        byte r = (byte)((revision * 73) & 0xFF);
        byte g = (byte)((revision * 131 + 17) & 0xFF);
        byte b = (byte)((revision * 197 + 43) & 0xFF);
        for (int i = 0; i + 2 < rgb.Length; i += 3)
        {
            rgb[i] = r;
            rgb[i + 1] = g;
            rgb[i + 2] = b;
        }
        return rgb;
    }

    public SettleBaseline CaptureSettleBaseline(MonitorInfoDto monitor)
    {
        PixelBaselineCount++;
        bool dxgi = CaptureBackendName.Equals("DXGI", StringComparison.OrdinalIgnoreCase);
        _lastPolledDxgiRevision = VisualRevision;
        return new SettleBaseline
        {
            DxgiActive = dxgi,
            ThumbRgb = MakeSyntheticThumb(VisualRevision)
        };
    }

    public async Task<(int ElapsedMs, bool SawVisualChange)> WaitForVisualStabilityAsync(
        MonitorInfoDto monitor,
        int minWaitMs,
        int maxWaitMs,
        CancellationToken ct,
        SettleBaseline? baseline = null,
        SpeedProfile profile = SpeedProfile.Standard)
    {
        VisualStabilityCallCount++;
        long start = _clock.ElapsedMs;
        byte[] baseThumb = baseline?.ThumbRgb ?? MakeSyntheticThumb(VisualRevision);
        await _clock.DelayAsync(Math.Clamp(minWaitMs, 1, 200), ct);
        bool changed = !baseThumb.AsSpan().SequenceEqual(MakeSyntheticThumb(VisualRevision));
        return ((int)(_clock.ElapsedMs - start), changed);
    }

    public Task<(bool Changed, int ElapsedMs)> WaitForExplicitVisualChangeAsync(
        MonitorInfoDto monitor,
        int timeoutMs,
        IMonotonicClock clock,
        CancellationToken ct,
        SettleBaseline? baseline = null,
        SpeedProfile profile = SpeedProfile.Standard)
    {
        return ScreenCaptureService.WaitForExplicitVisualChangeCoreAsync(
            monitor,
            timeoutMs,
            clock,
            baseline,
            profile,
            (MonitorInfoDto mon, int _, out long dirtyArea, out bool updated, out Win32.RECT unionRect) =>
            {
                OnBeforeLiveQuery?.Invoke();
                if (!CaptureBackendName.Equals("DXGI", StringComparison.OrdinalIgnoreCase))
                {
                    dirtyArea = 0;
                    updated = false;
                    unionRect = default;
                    return false;
                }
                bool changed = VisualRevision != _lastPolledDxgiRevision;
                _lastPolledDxgiRevision = VisualRevision;
                dirtyArea = changed ? 50000L : 0L;
                updated = changed;
                unionRect = changed
                    ? (LatestDirtyRoi ?? new Win32.RECT { Left = 100, Top = 100, Right = 350, Bottom = 300 })
                    : default;
                return true;
            },
            _ =>
            {
                OnBeforeLiveQuery?.Invoke();
                return MakeSyntheticThumb(VisualRevision);
            },
            Broker,
            ct);
    }

    private List<UiElementInfo> ProjectElements(MonitorInfoDto mon, int cropMonX, int cropMonY, int cropW, int cropH, double scaleX, double scaleY, int startingElementId = 1)
    {
        int clipL = mon.X + cropMonX, clipT = mon.Y + cropMonY, clipR = clipL + cropW, clipB = clipT + cropH;
        var list = new List<UiElementInfo>();
        int nextId = Math.Max(1, startingElementId);
        foreach (var e in Elements)
        {
            int cx = e.CenterScreenX, cy = e.CenterScreenY;
            if (cx < clipL || cx >= clipR || cy < clipT || cy >= clipB) continue;
            string? resolvedRuntimeId = !string.IsNullOrWhiteSpace(e.RuntimeId)
                ? e.RuntimeId
                : (AssignSyntheticRuntimeIds
                    ? _syntheticRuntimeIds.GetValue(e, obj => $"42.{(obj.WindowHandle != 0 ? obj.WindowHandle : 1)}.{Interlocked.Increment(ref _nextSyntheticRuntimeSeq)}")
                    : null);
            list.Add(new UiElementInfo
            {
                Id = nextId++,
                WindowHandle = e.WindowHandle,
                RuntimeId = resolvedRuntimeId,
                ControlType = e.ControlType,
                Name = e.Name,
                Value = e.Value,
                AutomationId = e.AutomationId,
                Source = e.Source,
                HasFocus = e.HasFocus,
                IsReadOnly = e.IsReadOnly,
                ToggleState = e.ToggleState,
                IsSelected = e.IsSelected,
                ExpandState = e.ExpandState,
                ScreenX = e.ScreenX,
                ScreenY = e.ScreenY,
                ScreenW = e.ScreenW,
                ScreenH = e.ScreenH,
                ClickScreenX = e.ClickScreenX,
                ClickScreenY = e.ClickScreenY,
                ImageX = (int)Math.Round((e.ScreenX - clipL) / scaleX),
                ImageY = (int)Math.Round((e.ScreenY - clipT) / scaleY),
                ImageW = Math.Max(1, (int)Math.Round(e.ScreenW / scaleX)),
                ImageH = Math.Max(1, (int)Math.Round(e.ScreenH / scaleY)),
                CenterImageX = (int)Math.Round((cx - clipL) / scaleX),
                CenterImageY = (int)Math.Round((cy - clipT) / scaleY)
            });
            nextId++;
        }
        return list;
    }

    private List<OcrLineInfo> ProjectOcrLines(MonitorInfoDto mon, int cropMonX, int cropMonY, int cropW, int cropH, double scaleX, double scaleY)
    {
        int clipL = mon.X + cropMonX, clipT = mon.Y + cropMonY, clipR = clipL + cropW, clipB = clipT + cropH;
        var list = new List<OcrLineInfo>();
        int idx = 0;
        foreach (var l in OcrLines)
        {
            if (l.CenterScreenX < clipL || l.CenterScreenX >= clipR || l.CenterScreenY < clipT || l.CenterScreenY >= clipB)
                continue;
            var words = l.Words.Select(w => new OcrWordInfo
            {
                Text = w.Text,
                LineIndex = idx,
                ScreenX = w.ScreenX,
                ScreenY = w.ScreenY,
                ScreenW = w.ScreenW,
                ScreenH = w.ScreenH,
                ImageX = (int)Math.Round((w.ScreenX - clipL) / scaleX),
                ImageY = (int)Math.Round((w.ScreenY - clipT) / scaleY),
                ImageW = Math.Max(1, (int)Math.Round(w.ScreenW / scaleX)),
                ImageH = Math.Max(1, (int)Math.Round(w.ScreenH / scaleY))
            }).ToList();

            list.Add(new OcrLineInfo
            {
                LineIndex = idx++,
                Text = l.Text,
                ScreenX = l.ScreenX,
                ScreenY = l.ScreenY,
                ScreenW = l.ScreenW,
                ScreenH = l.ScreenH,
                ImageX = (int)Math.Round((l.ScreenX - clipL) / scaleX),
                ImageY = (int)Math.Round((l.ScreenY - clipT) / scaleY),
                ImageW = Math.Max(1, (int)Math.Round(l.ScreenW / scaleX)),
                ImageH = Math.Max(1, (int)Math.Round(l.ScreenH / scaleY)),
                Words = words
            });
        }
        return list;
    }

    private static WindowInfoDto CloneWindow(WindowInfoDto w) => new()
    {
        Handle = w.Handle,
        Title = w.Title,
        ProcessName = w.ProcessName,
        ProcessId = w.ProcessId,
        MonitorIndex = w.MonitorIndex,
        IsForeground = w.IsForeground,
        IsMinimized = w.IsMinimized,
        IsMaximized = w.IsMaximized,
        IsElevated = w.IsElevated,
        X = w.X, Y = w.Y, Width = w.Width, Height = w.Height,
        ZOrder = w.ZOrder
    };

    public static OcrLineInfo MakeOcrLine(string text, int screenX, int screenY, int charWidth = 9, int height = 18)
    {
        var tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var words = new List<OcrWordInfo>();
        int curX = screenX;
        foreach (var tok in tokens)
        {
            int ww = Math.Max(8, tok.Length * charWidth);
            words.Add(new OcrWordInfo
            {
                Text = tok,
                ScreenX = curX,
                ScreenY = screenY,
                ScreenW = ww,
                ScreenH = height,
                ImageX = curX,
                ImageY = screenY,
                ImageW = ww,
                ImageH = height
            });
            curX += ww + charWidth;
        }
        int totalW = Math.Max(10, curX - screenX - charWidth);
        return new OcrLineInfo
        {
            Text = text,
            ScreenX = screenX,
            ScreenY = screenY,
            ScreenW = totalW,
            ScreenH = height,
            ImageX = screenX,
            ImageY = screenY,
            ImageW = totalW,
            ImageH = height,
            Words = words
        };
    }

    public void Dispose() { }
}

public sealed class InMemoryIpcTransport : IIpcClientTransport
{
    private readonly SessionController _controller;
    public string ClientId { get; }
    public int SendCount { get; private set; }

    public InMemoryIpcTransport(SessionController controller, string? clientId = null)
    {
        _controller = controller;
        ClientId = string.IsNullOrWhiteSpace(clientId) ? "client-primary" : clientId!;
    }

    public void ResetTelemetry() => SendCount = 0;

    public Task<IpcResponse> SendAsync(IpcRequest request, CancellationToken ct = default)
    {
        SendCount++;
        request.ProtocolVersion = IpcProtocol.CurrentSafetyProtocolVersion;
        request.ClientId = string.IsNullOrWhiteSpace(request.ClientId) ? ClientId : request.ClientId;
        request.RequestId = string.IsNullOrWhiteSpace(request.RequestId) ? Guid.NewGuid().ToString("N") : request.RequestId;
        return _controller.HandleCommandAsync(request, ct);
    }

    public Task CancelRequestAsync(string requestId, CancellationToken ct = default)
    {
        return _controller.HandleCommandAsync(new IpcRequest
        {
            ProtocolVersion = IpcProtocol.CurrentSafetyProtocolVersion,
            ClientId = ClientId,
            RequestId = Guid.NewGuid().ToString("N"),
            CancelRequestId = requestId,
            Command = "cancel_request"
        });
    }

    public Task DisconnectAsync()
    {
        _controller.HandleClientDisconnected(ClientId);
        return Task.CompletedTask;
    }

    public void Dispose() { }
}

public sealed class HeadlessTestRig : IDisposable
{
    public FakeMonotonicClock Clock { get; }
    public FakeDisplayProvider Displays { get; }
    public FakeDesktopInspectionProvider Inspection { get; }
    public FakeDesktopInputProvider Input { get; }
    public FakeOverlayFeedback Overlay { get; }
    public FakeSafetyHooks Hooks { get; }
    public InMemorySettingsStore SettingsStore { get; }
    public SessionController Controller { get; }
    public InMemoryIpcTransport Transport { get; }

    public HeadlessTestRig(params MonitorInfoDto[] monitors)
    {
        Clock = new FakeMonotonicClock();
        Displays = new FakeDisplayProvider(monitors);
        Inspection = new FakeDesktopInspectionProvider(Clock, Displays);
        Input = new FakeDesktopInputProvider();
        Overlay = new FakeOverlayFeedback();
        Hooks = new FakeSafetyHooks();
        SettingsStore = new InMemorySettingsStore();
        Controller = new SessionController(Clock, Displays, Inspection, Input, Overlay, Hooks, SettingsStore);
        Transport = new InMemoryIpcTransport(Controller);

        Inspection.Windows.Add(new WindowInfoDto
        {
            Handle = 1001,
            Title = "Test Workspace",
            ProcessName = "testapp",
            ProcessId = 1234,
            MonitorIndex = Displays.GetPrimaryMonitor().Index,
            IsForeground = true,
            X = Displays.GetPrimaryMonitor().WorkX + 50,
            Y = Displays.GetPrimaryMonitor().WorkY + 50,
            Width = 1200,
            Height = 800
        });
    }

    public InMemoryIpcTransport CreateClientTransport(string clientId) =>
        new(Controller, clientId);

    public Task<(bool IsError, string Text, JsonNode Raw)> CallMcpToolAsync(string toolName, object arguments) =>
        CallMcpToolWithTransportAsync(Transport, toolName, arguments);

    public static async Task<(bool IsError, string Text, JsonNode Raw)> CallMcpToolWithTransportAsync(
        IIpcClientTransport transport,
        string toolName,
        object arguments)
    {
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = toolName,
                ["arguments"] = JsonSerializer.SerializeToNode(arguments)
            }
        };

        var resp = await McpStdioServer.ProcessJsonRpcLineAsync(req.ToJsonString(), transport)
            ?? throw new InvalidOperationException("Null JSON-RPC response.");
        var result = resp["result"] ?? throw new InvalidOperationException($"JSON-RPC error: {resp.ToJsonString()}");
        bool isError = result["isError"]?.GetValue<bool>() ?? false;
        string text = string.Empty;
        if (result["content"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item?["type"]?.GetValue<string>() == "text")
                {
                    text = item["text"]?.GetValue<string>() ?? string.Empty;
                    break;
                }
            }
        }
        return (isError, text, resp);
    }

    public void Dispose()
    {
        Transport.Dispose();
        Controller.Dispose();
    }
}
