using System.Diagnostics;
using GeminiDesktop.Automation;
using GeminiDesktop.Models;
using GeminiDesktop.Native;

namespace GeminiDesktop.Host;

public interface IMonotonicClock
{
    long ElapsedMs { get; }
    Task DelayAsync(int ms, CancellationToken ct);
}

public sealed class SystemMonotonicClock : IMonotonicClock
{
    private static readonly long OriginTimestamp = Stopwatch.GetTimestamp();

    public long ElapsedMs =>
        (long)((Stopwatch.GetTimestamp() - OriginTimestamp) * 1000.0 / Stopwatch.Frequency);

    public Task DelayAsync(int ms, CancellationToken ct) =>
        InputEngine.PreciseDelayAsync(ms, ct);
}

public interface IDisplayProvider
{
    List<MonitorInfoDto> GetMonitors(int selectedMonitorIndex = 0);
    MonitorInfoDto GetPrimaryMonitor();
    MonitorInfoDto GetMonitorByIndex(int index);
    int FindMonitorIndexForPoint(int screenX, int screenY);
    int FindMonitorIndexForRect(int x, int y, int width, int height);
    (int ScreenX, int ScreenY) ClampToMonitor(MonitorInfoDto monitor, int screenX, int screenY);
    bool IsInsideMonitor(MonitorInfoDto monitor, int screenX, int screenY);
}

public interface IDesktopInspectionProvider : IDisposable
{
    string UiaBackendName { get; }
    bool NativeOcrAvailable { get; }
    DisplayObservationBroker ObservationBroker { get; }
    CoalescedChangeSubscription SubscribeUiaChanges(MonitorInfoDto monitor, long? windowHandle = null);
    List<WindowInfoDto> ListWindows(int? filterMonitorIndex = null);
    WindowInfoDto? FindWindow(string? titleContains, string? processName, long? handle = null);
    int? GetWindowMonitorIndex(long handle);
    Win32.RECT? GetForegroundBoundsOnMonitor(MonitorInfoDto mon);
    string GetForegroundProcessName();
    long GetForegroundWindowHandle();
    bool FocusWindow(long handle);
    bool MinimizeWindow(long handle);
    bool MaximizeWindow(long handle);
    bool MoveWindowToMonitor(long handle, MonitorInfoDto monitor, bool maximize = false);
    bool TryDirectInvoke(int screenX, int screenY, out string patternUsed);
    bool TryDirectSetValue(int screenX, int screenY, string value);
    ScreenCaptureResult CaptureUiOnly(MonitorInfoDto monitor, int targetWidth = 1280, SpeedProfile profile = SpeedProfile.Standard, int startingElementId = 1);
    Task<(List<OcrLineInfo> Lines, long OcrMs, string Backend, OcrCompleteness Completeness)> CaptureOcrOnlyAsync(MonitorInfoDto monitor, CancellationToken ct, int maxWidth = 2560);
    Task<(List<OcrLineInfo> Lines, long OcrMs, string Backend, bool UsedTightRoi, OcrCompleteness Completeness)> CaptureOcrRegionOrFullAsync(
        MonitorInfoDto monitor,
        Win32.RECT? preferredMonitorRelRoi,
        Func<IReadOnlyList<OcrLineInfo>, bool>? acceptRoiPredicate,
        CancellationToken ct);
    (string ImageBase64, string SavedPath, int Width, int Height, List<WindowInfoDto> AllWindows) CaptureAllMonitorsOverview(List<MonitorInfoDto> monitors, SpeedProfile profile = SpeedProfile.Standard);
    Task<ScreenCaptureResult> CaptureMonitorAsync(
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
        CancellationToken ct = default);
    SettleBaseline CaptureSettleBaseline(MonitorInfoDto monitor);
    Task<(int ElapsedMs, bool SawVisualChange)> WaitForVisualStabilityAsync(
        MonitorInfoDto monitor,
        int minWaitMs,
        int maxWaitMs,
        CancellationToken ct,
        SettleBaseline? baseline = null,
        SpeedProfile profile = SpeedProfile.Standard);
    Task<(bool Changed, int ElapsedMs)> WaitForExplicitVisualChangeAsync(
        MonitorInfoDto monitor,
        int timeoutMs,
        IMonotonicClock clock,
        CancellationToken ct,
        SettleBaseline? baseline = null,
        SpeedProfile profile = SpeedProfile.Standard);
}

public sealed class LiveDesktopInspectionProvider : IDesktopInspectionProvider
{
    private readonly IDisplayProvider _monitors;
    private readonly UiAutomationService _uia;
    private readonly ScreenCaptureService _capture;

    public LiveDesktopInspectionProvider(IDisplayProvider monitors, UiAutomationService uia, ScreenCaptureService capture)
    {
        _monitors = monitors;
        _uia = uia;
        _capture = capture;
    }

    public string UiaBackendName => _uia.BackendName;
    public bool NativeOcrAvailable => _capture.NativeOcrAvailable;
    public DisplayObservationBroker ObservationBroker => _capture.ObservationBroker;

    public CoalescedChangeSubscription SubscribeUiaChanges(MonitorInfoDto monitor, long? windowHandle = null) =>
        _uia.SubscribeUiaChanges(monitor, windowHandle);

    public List<WindowInfoDto> ListWindows(int? filterMonitorIndex = null) => _uia.ListWindows(filterMonitorIndex);
    public WindowInfoDto? FindWindow(string? titleContains, string? processName, long? handle = null) => _uia.FindWindow(titleContains, processName, handle);
    public int? GetWindowMonitorIndex(long handle) => _uia.GetWindowMonitorIndex(handle);

    public Win32.RECT? GetForegroundBoundsOnMonitor(MonitorInfoDto mon)
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero || Win32.IsIconic(fg)) return null;
        if (!Win32.GetWindowRect(fg, out var rect) || rect.Width < 40 || rect.Height < 30) return null;
        if (_monitors.FindMonitorIndexForRect(rect.Left, rect.Top, rect.Width, rect.Height) != mon.Index) return null;

        int workBottom = mon.WorkY + mon.WorkHeight;
        if (Win32.IsZoomed(fg) && rect.Bottom > workBottom && rect.Bottom <= workBottom + 16)
        {
            rect.Bottom = workBottom;
        }
        return rect;
    }

    public string GetForegroundProcessName()
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero) return string.Empty;
        Win32.GetWindowThreadProcessId(fg, out uint pid);
        return pid != 0 ? Win32.QueryProcessInfoFast(pid).ProcessName : string.Empty;
    }

    public long GetForegroundWindowHandle() => Win32.GetForegroundWindow().ToInt64();

    public bool FocusWindow(long handle) => _uia.FocusWindow(handle);
    public bool MinimizeWindow(long handle) => _uia.MinimizeWindow(handle);
    public bool MaximizeWindow(long handle) => _uia.MaximizeWindow(handle);
    public bool MoveWindowToMonitor(long handle, MonitorInfoDto monitor, bool maximize = false) => _uia.MoveWindowToMonitor(handle, monitor, maximize);
    public bool TryDirectInvoke(int screenX, int screenY, out string patternUsed) => _uia.TryDirectInvoke(screenX, screenY, out patternUsed);
    public bool TryDirectSetValue(int screenX, int screenY, string value) => _uia.TryDirectSetValue(screenX, screenY, value);

    public ScreenCaptureResult CaptureUiOnly(MonitorInfoDto monitor, int targetWidth = 1280, SpeedProfile profile = SpeedProfile.Standard, int startingElementId = 1) =>
        _capture.CaptureUiOnly(monitor, targetWidth, profile, startingElementId);

    public Task<(List<OcrLineInfo> Lines, long OcrMs, string Backend, OcrCompleteness Completeness)> CaptureOcrOnlyAsync(MonitorInfoDto monitor, CancellationToken ct, int maxWidth = 2560) =>
        _capture.CaptureOcrOnlyAsync(monitor, ct, maxWidth);

    public Task<(List<OcrLineInfo> Lines, long OcrMs, string Backend, bool UsedTightRoi, OcrCompleteness Completeness)> CaptureOcrRegionOrFullAsync(
        MonitorInfoDto monitor,
        Win32.RECT? preferredMonitorRelRoi,
        Func<IReadOnlyList<OcrLineInfo>, bool>? acceptRoiPredicate,
        CancellationToken ct) =>
        _capture.CaptureOcrRegionOrFullAsync(monitor, preferredMonitorRelRoi, acceptRoiPredicate, ct);

    public (string ImageBase64, string SavedPath, int Width, int Height, List<WindowInfoDto> AllWindows) CaptureAllMonitorsOverview(List<MonitorInfoDto> monitors, SpeedProfile profile = SpeedProfile.Standard) =>
        _capture.CaptureAllMonitorsOverview(monitors, profile);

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
        CancellationToken ct = default) =>
        _capture.CaptureMonitorAsync(
            monitor, annotate, includeUiTree, includeImage, fullResolution, profile,
            showGrid, runOcr, enableAutoOcr, regionX, regionY, regionW, regionH,
            previousImageCapture, lastClickMarker, startingElementId, ct);

    public SettleBaseline CaptureSettleBaseline(MonitorInfoDto monitor) =>
        _capture.CaptureSettleBaseline(monitor);

    public Task<(int ElapsedMs, bool SawVisualChange)> WaitForVisualStabilityAsync(
        MonitorInfoDto monitor,
        int minWaitMs,
        int maxWaitMs,
        CancellationToken ct,
        SettleBaseline? baseline = null,
        SpeedProfile profile = SpeedProfile.Standard) =>
        _capture.WaitForVisualStabilityAsync(monitor, minWaitMs, maxWaitMs, ct, baseline, profile);

    public Task<(bool Changed, int ElapsedMs)> WaitForExplicitVisualChangeAsync(
        MonitorInfoDto monitor,
        int timeoutMs,
        IMonotonicClock clock,
        CancellationToken ct,
        SettleBaseline? baseline = null,
        SpeedProfile profile = SpeedProfile.Standard) =>
        _capture.WaitForExplicitVisualChangeAsync(monitor, timeoutMs, clock, ct, baseline, profile);

    public void Dispose()
    {
        _capture.Dispose();
        _uia.Dispose();
    }
}

public sealed record ClipboardSnapshot(
    bool Succeeded,
    bool CanPreserve,
    bool IsEmpty,
    string Text,
    uint SequenceNumber);

public interface IDesktopInputProvider : IDisposable
{
    bool SmoothCursorGlide { get; set; }
    SpeedProfile SpeedProfile { get; set; }
    Func<bool>? IsStopSignaled { get; set; }
    void SetHighResolutionTiming(bool enabled);
    void ReleaseAllStuckInputs();
    void RestoreSystemCursors();
    Task MoveCursorAsync(int targetX, int targetY, CancellationToken ct, int? glideMsOverride = null, (int Width, int Height)? targetSize = null);
    Task ClickAsync(int screenX, int screenY, string button, int clicks, IReadOnlyList<string>? modifiers, CancellationToken ct, (int Width, int Height)? targetSize = null, Func<(int ScreenX, int ScreenY)>? preMouseDownRecheck = null);
    Task DragAsync(int fromX, int fromY, int toX, int toY, string button, CancellationToken ct);
    Task ScrollAsync(int? screenX, int? screenY, int deltaY, int deltaX, CancellationToken ct);
    Task TypeTextAsync(string text, CancellationToken ct);
    Task PressKeysAsync(string chord, CancellationToken ct);
    string GetClipboardText();
    void SetClipboardText(string text);
    ClipboardSnapshot CaptureClipboardSnapshot();
    bool TryWriteClipboardAndConfirm(string text, out uint sequenceNumber);
    bool IsClipboardOwned(string expectedOwnedText, uint expectedSequenceNumber);
    bool TryRestoreClipboardIfOwned(ClipboardSnapshot prior, string expectedOwnedText, uint expectedSequenceNumber);
    int LaunchTarget(string target, string? arguments);
}

public sealed class LiveDesktopInputProvider : IDesktopInputProvider
{
    public InputEngine Engine { get; }

    public LiveDesktopInputProvider(InputEngine? engine = null)
    {
        Engine = engine ?? new InputEngine();
    }

    public bool SmoothCursorGlide
    {
        get => Engine.SmoothCursorGlide;
        set => Engine.SmoothCursorGlide = value;
    }

    public SpeedProfile SpeedProfile
    {
        get => Engine.SpeedProfile;
        set => Engine.SpeedProfile = value;
    }

    public Func<bool>? IsStopSignaled
    {
        get => Engine.IsStopSignaled;
        set => Engine.IsStopSignaled = value;
    }

    public void SetHighResolutionTiming(bool enabled) => Engine.SetHighResolutionTiming(enabled);
    public void ReleaseAllStuckInputs() => Engine.ReleaseAllStuckInputs();
    public void RestoreSystemCursors() => NativeCursorManager.RestoreSystemCursors();
    public Task MoveCursorAsync(int targetX, int targetY, CancellationToken ct, int? glideMsOverride = null, (int Width, int Height)? targetSize = null) =>
        Engine.MoveCursorAsync(targetX, targetY, ct, glideMsOverride, targetSize);
    public Task ClickAsync(int screenX, int screenY, string button, int clicks, IReadOnlyList<string>? modifiers, CancellationToken ct, (int Width, int Height)? targetSize = null, Func<(int ScreenX, int ScreenY)>? preMouseDownRecheck = null) =>
        Engine.ClickAsync(screenX, screenY, button, clicks, modifiers, ct, targetSize, preMouseDownRecheck);
    public Task DragAsync(int fromX, int fromY, int toX, int toY, string button, CancellationToken ct) => Engine.DragAsync(fromX, fromY, toX, toY, button, ct);
    public Task ScrollAsync(int? screenX, int? screenY, int deltaY, int deltaX, CancellationToken ct) => Engine.ScrollAsync(screenX, screenY, deltaY, deltaX, ct);
    public Task TypeTextAsync(string text, CancellationToken ct) => Engine.TypeTextAsync(text, ct);
    public Task PressKeysAsync(string chord, CancellationToken ct) => Engine.PressKeysAsync(chord, ct);
    public string GetClipboardText() => InputEngine.GetClipboardText();
    public void SetClipboardText(string text) => InputEngine.SetClipboardText(text);
    public ClipboardSnapshot CaptureClipboardSnapshot() => InputEngine.CaptureClipboardSnapshot();
    public bool TryWriteClipboardAndConfirm(string text, out uint sequenceNumber) => InputEngine.TryWriteClipboardAndConfirm(text, out sequenceNumber);
    public bool IsClipboardOwned(string expectedOwnedText, uint expectedSequenceNumber) =>
        InputEngine.IsClipboardOwned(expectedOwnedText, expectedSequenceNumber);
    public bool TryRestoreClipboardIfOwned(ClipboardSnapshot prior, string expectedOwnedText, uint expectedSequenceNumber) =>
        InputEngine.TryRestoreClipboardIfOwned(prior, expectedOwnedText, expectedSequenceNumber);
    public int LaunchTarget(string target, string? arguments) => InputEngine.LaunchTarget(target, arguments);
    public void Dispose() => Engine.Dispose();
}

public interface IOverlayFeedback : IDisposable
{
    bool IsAllExcludedFromCapture { get; }
    bool ShowCustomCursor { get; set; }
    void ActivateAllMonitorsScanning(IReadOnlyList<MonitorInfoDto> monitors, int primaryFocusIndex, bool readOnlyObserver = false);
    void ActivateSingleMonitor(MonitorInfoDto monitor, string actionText, bool readOnlyObserver = false);
    void ShowPausedForUser(MonitorInfoDto monitor, string reason);
    void UpdateActionStatus(string actionText);
    void DeactivateAll();
    void FlashEscAborted();
    void ShowClickRipple(int screenX, int screenY, string label);
    void ShowHighlightBox(int screenX, int screenY, int screenW, int screenH, string? label, int durationMs = 1100);
    void ShowDragPath(int fromX, int fromY, int toX, int toY);
}

public interface ISafetyHooks : IDisposable
{
    bool EscInstalled { get; }
    bool MouseInstalled { get; }
    bool EscArmed { get; set; }
    bool TakeoverArmed { get; set; }
    bool TakeoverEnabled { get; set; }
    event Action<string>? SynchronousStopSignaled;
    event Action? EscTriggered;
    event Action<string>? UserTakeoverTriggered;
}

public sealed class LiveSafetyHooks : ISafetyHooks
{
    private readonly EscKillSwitch _esc;
    private readonly UserTakeoverMonitor _mouse;

    public bool EscInstalled { get; }
    public bool MouseInstalled { get; }
    public event Action<string>? SynchronousStopSignaled;
    public event Action? EscTriggered;
    public event Action<string>? UserTakeoverTriggered;

    public LiveSafetyHooks(bool takeoverEnabled, InputEngine? bindInputEngine = null)
    {
        _esc = new EscKillSwitch(
            onEscTriggered: () => EscTriggered?.Invoke(),
            onTypingTakeover: reason => UserTakeoverTriggered?.Invoke(reason),
            onSyncStopSignal: sig => SynchronousStopSignaled?.Invoke(sig))
        {
            TypingTakeoverEnabled = takeoverEnabled
        };
        EscInstalled = _esc.Install();

        _mouse = new UserTakeoverMonitor(
            onUserTakeover: reason => UserTakeoverTriggered?.Invoke(reason),
            onSyncStopSignal: sig => SynchronousStopSignaled?.Invoke(sig))
        {
            Enabled = takeoverEnabled
        };
        MouseInstalled = _mouse.Install();
        if (bindInputEngine != null)
        {
            bindInputEngine.OnSyntheticCursorMove = (x, y) => _mouse.NotifySyntheticPosition(x, y);
        }
    }

    public bool EscArmed
    {
        get => _esc.IsArmed;
        set => _esc.IsArmed = value;
    }

    public bool TakeoverArmed
    {
        get => _mouse.IsArmed;
        set
        {
            _mouse.IsArmed = value;
            _esc.TypingTakeoverArmed = value;
        }
    }

    public bool TakeoverEnabled
    {
        get => _mouse.Enabled;
        set
        {
            _mouse.Enabled = value;
            _esc.TypingTakeoverEnabled = value;
        }
    }

    public void Dispose()
    {
        _mouse.Dispose();
        _esc.Dispose();
    }
}

public interface ISettingsStore
{
    AppSettings Settings { get; }
    void Save();
}

public sealed class FileSettingsStore : ISettingsStore
{
    public AppSettings Settings { get; }

    public FileSettingsStore(AppSettings? initial = null)
    {
        Settings = initial ?? AppSettings.Load();
    }

    public void Save() => Settings.Save();
}

public interface IIpcWireChannel : IDisposable
{
    bool IsConnected { get; }
    Task WriteLineAsync(string line, CancellationToken ct);
    Task<string?> ReadLineAsync(CancellationToken ct);
}

public interface IIpcWireConnector
{
    Task<IIpcWireChannel> ConnectAsync(int timeoutMs, CancellationToken ct);
}

public interface IIpcClientTransport : IDisposable
{
    string ClientId { get; }
    Task<IpcResponse> SendAsync(IpcRequest request, CancellationToken ct = default);
    Task CancelRequestAsync(string requestId, CancellationToken ct = default);
    Task DisconnectAsync();
}
