using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using GeminiDesktop.Automation;
using GeminiDesktop.Models;
using GeminiDesktop.Native;
using GeminiDesktop.Overlay;

namespace GeminiDesktop.Host;

public sealed class SessionController : IDisposable
{
    private readonly IMonotonicClock _clock;
    private readonly IDisplayProvider _monitors;
    private readonly IDesktopInspectionProvider _inspection;
    private readonly IDesktopInputProvider _input;
    private readonly IOverlayFeedback _overlay;
    private readonly ISafetyHooks _hooks;
    private readonly ISettingsStore _settingsStore;
    private AppSettings _settings => _settingsStore.Settings;
    private readonly SemaphoreSlim _execLock = new(1, 1);
    private readonly SemaphoreSlim _clipboardPasteLock = new(1, 1);
    private readonly object _stateLock = new();

    private CancellationTokenSource _sessionCts = new();
    private CancellationTokenSource _mutationCts = new();
    private SessionState _state = SessionState.Idle;
    private int _selectedMonitorIndex;
    private bool _isAllMonitorsLit;
    private long _lastEscTimeMs = -100_000;
    private long _lastTakeoverTimeMs = -100_000;
    private bool _pausedByUserTakeover;
    private bool _pausedForCredentialHandoff;
    // Synchronous atomic stop signal set directly on low-level hook threads: 0 = Clear, 1 = Takeover, 2 = Esc
    private int _syncStopSignal;

    // P3: Host instance identity, session owner & generation tracking, lock-free request cancellation, and bounded deduplication
    private readonly string _hostInstanceId = Guid.NewGuid().ToString("N");
    private string? _sessionOwnerClientId;
    private long _sessionGeneration = 1;
    private long _mutationGeneration = 1;
    private bool _clientDisconnectedStop;
    private readonly Dictionary<string, int> _clientStreamCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<(string ClientId, string RequestId), RequestLedgerEntry> _requestLedger = new();
    private readonly Queue<(string ClientId, string RequestId)> _completedLedgerOrder = new();
    private readonly HashSet<(string ClientId, string RequestId)> _preCancelledRequests = new();
    private readonly Queue<(string ClientId, string RequestId)> _preCancelledOrder = new();
    private readonly AsyncLocal<ExecutionScope?> _currentScope = new();

    private sealed class RequestLedgerEntry
    {
        public required string ClientId { get; init; }
        public required string RequestId { get; init; }
        public required string Command { get; init; }
        public CancellationTokenSource RequestCts { get; } = new();
        public TaskCompletionSource<IpcResponse> CompletionTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsInFlight { get; set; } = true;
        public bool ResultOk { get; set; }
        public string SanitizedSummary { get; set; } = string.Empty;
    }

    private sealed record ExecutionScope(
        string ClientId,
        string? RequestId,
        long SessionGeneration,
        long MutationGeneration,
        bool IsMutating,
        CancellationToken Token,
        long? WallDeadlineTickMs = null,
        Func<bool>? IsConnectionAlive = null);

    private sealed class SafetyAbortException : Exception
    {
        public IpcResponse Response { get; }
        public SafetyAbortException(IpcResponse response) : base(response.Error ?? "Aborted by safety guard.")
        {
            Response = response;
        }
    }

    // Separate image capture vs UI-only capture so desktop_read_ui never corrupts pixel (x,y) scaling!
    private ScreenCaptureResult? _lastImageCapture;
    private ScreenCaptureResult? _lastUiCapture;
    private long _lastUiCaptureMs = -100_000;
    private long _lastOcrCaptureMs = -100_000;
    private List<OcrLineInfo> _lastOcrLines = new();
    private int _lastOcrMonitorIndex;
    private (int ScreenX, int ScreenY)? _lastClickScreenPoint;
    private string _currentTaskLabel = "Watching desktop";

    private sealed record ScopedChangesBaseline(
        long SessionId,
        int MonitorIndex,
        (int X, int Y, int W, int H) Geometry,
        long ForegroundHandle,
        ScreenCaptureResult Ui,
        List<OcrLineInfo> Ocr);

    private ScopedChangesBaseline? _changesBaseline;
    private (string TaskPrefix, int StepNum, int TotalSteps)? _activeBatchHudContext;
    private ResolvedTargetIdentity? _lastResolvedTargetIdentity;
    private bool? _activeBatchOcrOverride;
    private ScreenCaptureResult? _stepPrefetchedUiSnapshot;
    private ScreenCaptureResult? _lastBatchVerifiedUiSnapshot;
    private long _screenMutationVersion;
    private long _lastImageSessionId;
    private long _lastImageMutationVersion;
    private (int Index, int X, int Y, int W, int H)? _lastImageMonitorGeometry;
    private long _lastImageWindowHandle;

    private sealed record BatchObservationPlan(
        bool ScreenshotAfter,
        bool IncludeImage,
        bool ChangesOnly,
        bool? ExplicitOcr,
        bool OcrPermitted,
        bool NeedsPreBatchVisualBaseline,
        bool NeedsPreBatchOcrSnapshot,
        bool NeedsPostBatchOcr,
        bool NeedsTrailingVisualSettle,
        bool IsUiaOnlyBatch);

    private bool IsOcrPermitted(bool? explicitOverride = null) =>
        (explicitOverride ?? _activeBatchOcrOverride ?? true) && EnableNativeOcr && _inspection.NativeOcrAvailable;

    private ScreenCaptureResult ConsumePrefetchedOrCaptureUi(MonitorInfoDto mon)
    {
        var pref = _stepPrefetchedUiSnapshot;
        _stepPrefetchedUiSnapshot = null;
        if (pref != null && pref.Monitor.Index == mon.Index)
            return pref;
        return _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
    }

    private void RegisterImageCapture(ScreenCaptureResult cap, MonitorInfoDto mon, bool registerUiIds)
    {
        if (registerUiIds)
            RegisterUiSnapshotGeneration(cap, mon);
        else
            InvalidateActiveGeneration(clearImageTransform: false);

        _lastImageCapture = cap;
        _lastImageSessionId = _currentSessionId;
        _lastImageMutationVersion = _screenMutationVersion;
        _lastImageMonitorGeometry = (mon.Index, mon.X, mon.Y, mon.Width, mon.Height);
        _lastImageWindowHandle = cap.ForegroundWindow?.Handle ?? _inspection.GetForegroundWindowHandle();
    }

    private bool IsLastImageValidForCurrentScope(MonitorInfoDto mon)
    {
        if (_lastImageCapture == null)
            return false;
        var curGeom = (mon.Index, mon.X, mon.Y, mon.Width, mon.Height);
        if (_lastImageSessionId != _currentSessionId || _lastImageMonitorGeometry != curGeom)
            return false;
        if (_lastImageCapture.IsCropped)
        {
            if (_lastImageMutationVersion != _screenMutationVersion)
                return false;
            long curFg = _inspection.GetForegroundWindowHandle();
            if (_lastImageWindowHandle != 0 && curFg != 0 && curFg != _lastImageWindowHandle)
                return false;
        }
        return true;
    }

    private enum TargetRelocationStatus
    {
        Matched,
        Missing,
        Ambiguous,
        Stale,
        ScopeChanged
    }

    private sealed record AnchorEvidence(
        string Source,
        string QueryText,
        long WindowHandle,
        int ScreenX,
        int ScreenY,
        int ScreenW,
        int ScreenH,
        string? ControlType = null,
        string? Name = null,
        string? AutomationId = null,
        string? RuntimeId = null)
    {
        public int CenterScreenX => ScreenX + ScreenW / 2;
        public int CenterScreenY => ScreenY + ScreenH / 2;
        public (int ScreenX, int ScreenY, int ScreenW, int ScreenH) Rect => (ScreenX, ScreenY, ScreenW, ScreenH);
    }

    private sealed record ResolvedTargetIdentity(
        long SessionId,
        int MonitorIndex,
        long OwningWindowHandle,
        Win32.RECT? OwningWindowBounds,
        UiElementInfo Element,
        string? RequestedName,
        string? RequestedAutomationId,
        string? RequestedControlType,
        string? RequestedNearText,
        (int ScreenX, int ScreenY, int ScreenW, int ScreenH)? OriginalAnchorRect,
        bool SiblingsSharedLabel,
        bool UsedExplicitMatchIndex,
        int? ExplicitMatchIndex,
        AnchorEvidence? PreDispatchAnchor = null)
    {
        public bool HasStrongUniqueIdentity =>
            !string.IsNullOrWhiteSpace(Element.AutomationId) ||
            !string.IsNullOrWhiteSpace(Element.RuntimeId);
    }

    private readonly NextStepTargetPredictor _predictor = new();
    private bool _stepUsedPredictionHint;
    private long _lastBrokerObservedGen;
    public bool EnableNextStepPrediction { get; set; } = true;
    public NextStepTargetPredictor Predictor => _predictor;
    // P1: Monotonic session/generation tracking & non-recycled element_id registry
    private long _currentSessionId = 1;
    private long _currentGeneration;
    private long _activeUiGeneration = -1;
    private int _nextElementId = 1;
    private (int Index, int X, int Y, int W, int H)? _activeMonitorGeometry;
    private long _activeWindowHandle;
    private readonly Dictionary<int, UiElementInfo> _issuedElementsById = new();
    private readonly Queue<int> _issuedElementOrder = new();

    public bool RestrictToFramedMonitor
    {
        get => _settings.RestrictToFramedMonitor;
        set { if (_settings.RestrictToFramedMonitor != value) { _settings.RestrictToFramedMonitor = value; SaveAndNotifySettings(); } }
    }

    public bool RequireManualResumeAfterEsc
    {
        get => _settings.RequireManualResumeAfterEsc;
        set { if (_settings.RequireManualResumeAfterEsc != value) { _settings.RequireManualResumeAfterEsc = value; SaveAndNotifySettings(); } }
    }

    public bool SmoothCursorGlide
    {
        get => _input.SmoothCursorGlide;
        set { if (_input.SmoothCursorGlide != value) { _input.SmoothCursorGlide = value; _settings.SmoothCursorGlide = value; SaveAndNotifySettings(); } }
    }

    public SpeedProfile SpeedProfile
    {
        get => _input.SpeedProfile;
        set
        {
            if (_input.SpeedProfile == value) return;
            _input.SpeedProfile = value;
            _settings.SetSpeedProfile(value);
            SaveAndNotifySettings();
            Log("SPEED", $"Speed profile set to {value}");
        }
    }

    public bool TurboMode
    {
        get => _input.SpeedProfile == SpeedProfile.Hyperdrive;
        set => SpeedProfile = value ? SpeedProfile.Hyperdrive : SpeedProfile.Standard;
    }

    public bool YieldOnMouseMove
    {
        get => _settings.YieldOnMouseMove;
        set
        {
            if (_settings.YieldOnMouseMove == value) return;
            lock (_stateLock)
            {
                _settings.YieldOnMouseMove = value;
                _hooks.TakeoverEnabled = value;
                _hooks.TakeoverArmed = _state == SessionState.Active && value && !_settings.ReadOnlyObserverMode;
            }
            SaveAndNotifySettings();
            Log("SAFETY", value
                ? "Physical Mouse Takeover ENABLED: moving/clicking your mouse pauses DeepLink immediately."
                : "Physical Mouse Takeover DISABLED: use ESC to stop.");
        }
    }

    public bool EnableNativeOcr
    {
        get => _settings.EnableNativeOcr;
        set
        {
            if (_settings.EnableNativeOcr == value) return;
            _settings.EnableNativeOcr = value;
            SaveAndNotifySettings();
            Log("OCR", value ? "Windows Native OCR enabled for browsers & remote screens." : "Windows Native OCR disabled.");
        }
    }

    public bool ShowCustomCursor
    {
        get => _overlay.ShowCustomCursor;
        set { if (_overlay.ShowCustomCursor != value) { _overlay.ShowCustomCursor = value; _settings.ShowCustomCursor = value; SaveAndNotifySettings(); } }
    }

    public bool ReadOnlyObserverMode
    {
        get => _settings.ReadOnlyObserverMode;
        set
        {
            if (_settings.ReadOnlyObserverMode == value) return;
            lock (_stateLock)
            {
                _settings.ReadOnlyObserverMode = value;
                if (value)
                {
                    _mutationGeneration++;
                    _hooks.TakeoverArmed = false;
                    try { _mutationCts.Cancel(); } catch { }
                }
                else if (_state == SessionState.Active && _settings.YieldOnMouseMove)
                {
                    _hooks.TakeoverArmed = true;
                }
            }
            SaveAndNotifySettings();
            Log("SAFETY", value
                ? "Read-Only Observer Mode ENABLED: all clicks, keys, and app launches are locked."
                : "Read-Only Observer Mode DISABLED: interactive control allowed.");
            if (State == SessionState.Active)
            {
                var mon = GetCurrentMonitor();
                if (_isAllMonitorsLit)
                    _overlay.ActivateAllMonitorsScanning(ListMonitors(), mon.Index, readOnlyObserver: value);
                else
                    _overlay.ActivateSingleMonitor(mon, _currentTaskLabel, readOnlyObserver: value);
                StateChanged?.Invoke(State, mon);
            }
        }
    }

    public SessionState State
    {
        get { lock (_stateLock) return _state; }
    }

    public event Action<SessionState, MonitorInfoDto>? StateChanged;
    public event Action<ActionLogEntry>? ActionLogged;
    public event Action<int>? MonitorSelectionChanged;
    public event Action? SettingsChanged;
    public event Action? ShowControlPanelRequested;

    public SessionController(FrameOverlayWindow overlay)
        : this(CreateLiveDependencies(overlay))
    {
    }

    private static (
        IMonotonicClock Clock,
        IDisplayProvider Monitors,
        IDesktopInspectionProvider Inspection,
        IDesktopInputProvider Input,
        IOverlayFeedback Overlay,
        ISafetyHooks Hooks,
        ISettingsStore Settings) CreateLiveDependencies(FrameOverlayWindow overlayWindow)
    {
        var settingsStore = new FileSettingsStore();
        var monitors = new MonitorManager();
        var uia = new UiAutomationService(monitors);
        var capture = new ScreenCaptureService(uia);
        var rawInput = new InputEngine();
        var input = new LiveDesktopInputProvider(rawInput);
        var overlay = new MultiMonitorOverlayManager(overlayWindow);
        var hooks = new LiveSafetyHooks(settingsStore.Settings.YieldOnMouseMove, rawInput);
        return (new SystemMonotonicClock(), monitors, new LiveDesktopInspectionProvider(monitors, uia, capture), input, overlay, hooks, settingsStore);
    }

    private SessionController((
        IMonotonicClock Clock,
        IDisplayProvider Monitors,
        IDesktopInspectionProvider Inspection,
        IDesktopInputProvider Input,
        IOverlayFeedback Overlay,
        ISafetyHooks Hooks,
        ISettingsStore Settings) deps)
        : this(deps.Clock, deps.Monitors, deps.Inspection, deps.Input, deps.Overlay, deps.Hooks, deps.Settings)
    {
    }

    public SessionController(
        IMonotonicClock clock,
        IDisplayProvider monitors,
        IDesktopInspectionProvider inspection,
        IDesktopInputProvider input,
        IOverlayFeedback overlay,
        ISafetyHooks hooks,
        ISettingsStore settingsStore)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _monitors = monitors ?? throw new ArgumentNullException(nameof(monitors));
        _inspection = inspection ?? throw new ArgumentNullException(nameof(inspection));
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _overlay = overlay ?? throw new ArgumentNullException(nameof(overlay));
        _hooks = hooks ?? throw new ArgumentNullException(nameof(hooks));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));

        _input.SmoothCursorGlide = _settings.SmoothCursorGlide;
        _input.SpeedProfile = _settings.GetSpeedProfile();
        _input.IsStopSignaled = () => Volatile.Read(ref _syncStopSignal) != 0;
        _overlay.ShowCustomCursor = _settings.ShowCustomCursor;

        int monCount = _monitors.GetMonitors().Count;
        _selectedMonitorIndex = (_settings.TargetMonitorIndex >= 1 && _settings.TargetMonitorIndex <= monCount)
            ? _settings.TargetMonitorIndex
            : _monitors.GetPrimaryMonitor().Index;

        _hooks.SynchronousStopSignaled += OnSynchronousHookStopSignaled;
        _hooks.EscTriggered += () => TriggerEmergencyStop("Physical ESC key");
        _hooks.UserTakeoverTriggered += TriggerUserMouseTakeover;
        _hooks.TakeoverEnabled = _settings.YieldOnMouseMove;

        string ocrNote = _inspection.NativeOcrAvailable ? "OCR ready" : "OCR unavailable";
        Log("SYSTEM",
            $"DeepLink v1.7.1 ready on Monitor {_selectedMonitorIndex} ({SpeedProfile} · {_inspection.UiaBackendName} · {ocrNote}" +
            $"{(ReadOnlyObserverMode ? " · Read-Only" : "")}). " +
            $"ESC hook: {(_hooks.EscInstalled ? "OK" : "OFF")}, Mouse takeover: {(_hooks.MouseInstalled && YieldOnMouseMove ? "ON" : "OFF")}.");
    }

    private void SaveAndNotifySettings()
    {
        _settingsStore.Save();
        SettingsChanged?.Invoke();
    }

    public List<MonitorInfoDto> ListMonitors() => _monitors.GetMonitors(_selectedMonitorIndex);

    public MonitorInfoDto GetCurrentMonitor() => _monitors.GetMonitorByIndex(_selectedMonitorIndex);

    public void SetTargetMonitor(int monitorIndex)
    {
        var mon = _monitors.GetMonitorByIndex(monitorIndex);
        bool changed;
        SessionState curState;
        lock (_stateLock)
        {
            changed = _selectedMonitorIndex != mon.Index;
            _selectedMonitorIndex = mon.Index;
            curState = _state;
        }

        if (changed)
        {
            InvalidateActiveGeneration(clearImageTransform: true);
            _settings.TargetMonitorIndex = mon.Index;
            _settingsStore.Save();
            Log("MONITOR", $"Target monitor set to {mon.Label}");
            MonitorSelectionChanged?.Invoke(mon.Index);
        }

        if (curState == SessionState.Active)
        {
            _isAllMonitorsLit = false;
            _overlay.ActivateSingleMonitor(mon, _currentTaskLabel, readOnlyObserver: ReadOnlyObserverMode);
            StateChanged?.Invoke(curState, mon);
        }
    }

    public async Task PreviewFrameAsync(int durationMs = 2600)
    {
        if (State == SessionState.Active) return;
        var mon = GetCurrentMonitor();
        Log("FRAME", $"Previewing glowing frame & custom cursor on Monitor {mon.Index}");
        _overlay.ActivateSingleMonitor(mon, "Frame Preview: DeepLink will work inside this monitor", readOnlyObserver: ReadOnlyObserverMode);
        await Task.Delay(durationMs);
        if (State != SessionState.Active)
            _overlay.DeactivateAll();
    }

    public async Task PreviewAllMonitorsAsync(int durationMs = 2600)
    {
        if (State == SessionState.Active) return;
        var all = ListMonitors();
        Log("FRAME", $"Previewing glowing frames across all {all.Count} monitors");
        _overlay.ActivateAllMonitorsScanning(all, _selectedMonitorIndex, readOnlyObserver: ReadOnlyObserverMode);
        await Task.Delay(durationMs);
        if (State != SessionState.Active)
            _overlay.DeactivateAll();
    }

    private void OnSynchronousHookStopSignaled(string kind)
    {
        if (string.Equals(kind, "esc", StringComparison.OrdinalIgnoreCase))
        {
            Volatile.Write(ref _syncStopSignal, 2);
        }
        else
        {
            // Set takeover (1) only if ESC (2) hasn't already taken priority
            Interlocked.CompareExchange(ref _syncStopSignal, 1, 0);
        }
    }

    public void TriggerEmergencyStop(string source)
    {
        Volatile.Write(ref _syncStopSignal, 2);
        MonitorInfoDto mon;
        lock (_stateLock)
        {
            _lastEscTimeMs = _clock.ElapsedMs;
            _pausedByUserTakeover = false;
            _pausedForCredentialHandoff = false;
            _clientDisconnectedStop = false;
            _state = SessionState.AbortedByEsc;
            _isAllMonitorsLit = false;
            _hooks.EscArmed = false;
            _hooks.TakeoverArmed = false;
            _currentSessionId++;
            _sessionGeneration++;
            _mutationGeneration++;
            InvalidateActiveGeneration(clearImageTransform: false);
            CancelActiveTokensLocked();
            mon = GetCurrentMonitor();
        }

        _inspection.ObservationBroker.StopAllScopes();
        _predictor.Clear();
        _input.SetHighResolutionTiming(false);
        _input.RestoreSystemCursors();
        _input.ReleaseAllStuckInputs();
        _overlay.FlashEscAborted();
        Log("ABORT", $"EMERGENCY STOP triggered by {source}! All actions halted.");
        StateChanged?.Invoke(SessionState.AbortedByEsc, mon);
    }

    private void TriggerUserMouseTakeover(string reason)
    {
        Interlocked.CompareExchange(ref _syncStopSignal, 1, 0);
        MonitorInfoDto mon;
        lock (_stateLock)
        {
            if (_state == SessionState.AbortedByEsc) return;
            if (_state != SessionState.Active && !_pausedByUserTakeover) return;
            _lastTakeoverTimeMs = _clock.ElapsedMs;
            _pausedByUserTakeover = true;
            _pausedForCredentialHandoff = false;
            _clientDisconnectedStop = false;
            _state = SessionState.PausedForUser;
            _isAllMonitorsLit = false;
            _hooks.EscArmed = false;
            _hooks.TakeoverArmed = false;
            _currentSessionId++;
            _sessionGeneration++;
            _mutationGeneration++;
            InvalidateActiveGeneration(clearImageTransform: false);
            CancelActiveTokensLocked();
            mon = GetCurrentMonitor();
        }

        _inspection.ObservationBroker.StopAllScopes();
        _predictor.Clear();
        _input.SetHighResolutionTiming(false);
        _input.RestoreSystemCursors();
        _input.ReleaseAllStuckInputs();
        _overlay.ShowPausedForUser(mon, $"{reason} (Your Turn)");
        Log("TAKEOVER", $"Yielded control to user ({reason}) on Monitor {mon.Index}.");
        StateChanged?.Invoke(SessionState.PausedForUser, mon);
    }

    /// <summary>
    /// Shared explicit user resume handler wired to both the System Tray and Control Panel Resume buttons.
    /// Clears ESC stop, latched physical takeover, and credential handoff with completely fresh state,
    /// discarding all prior element IDs, cached snapshots, and pending actions.
    /// </summary>
    public void ResumeUserControl(string source)
    {
        MonitorInfoDto mon;
        lock (_stateLock)
        {
            if (_state != SessionState.AbortedByEsc &&
                _state != SessionState.PausedForUser &&
                !_pausedByUserTakeover &&
                !_pausedForCredentialHandoff &&
                Volatile.Read(ref _syncStopSignal) == 0)
            {
                return;
            }

            Volatile.Write(ref _syncStopSignal, 0);
            _state = SessionState.Idle;
            _pausedByUserTakeover = false;
            _pausedForCredentialHandoff = false;
            _clientDisconnectedStop = false;
            _sessionOwnerClientId = null;
            _hooks.EscArmed = false;
            _hooks.TakeoverArmed = false;
            _isAllMonitorsLit = false;
            _currentSessionId++;
            _sessionGeneration++;
            _mutationGeneration++;
            _issuedElementsById.Clear();
            _issuedElementOrder.Clear();
            _lastOcrLines.Clear();
            InvalidateActiveGeneration(clearImageTransform: true);
            CancelActiveTokensLocked();
            mon = GetCurrentMonitor();
        }

        _inspection.ObservationBroker.StopAllScopes();
        _predictor.Clear();
        _input.SetHighResolutionTiming(false);
        _input.RestoreSystemCursors();
        _input.ReleaseAllStuckInputs();
        _overlay.DeactivateAll();
        Log("SYSTEM", $"User resumed control ({source}) with fresh state. Ready for next session.");
        StateChanged?.Invoke(SessionState.Idle, mon);
    }

    public void ClearEscAbort(string source) => ResumeUserControl(source);

    public void RegisterClientStream(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return;
        lock (_stateLock)
        {
            _clientStreamCounts.TryGetValue(clientId, out int count);
            _clientStreamCounts[clientId] = count + 1;
        }
    }

    public void UnregisterClientStream(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return;
        bool shouldDisconnect = false;
        lock (_stateLock)
        {
            if (_clientStreamCounts.TryGetValue(clientId, out int count))
            {
                if (count <= 1)
                {
                    _clientStreamCounts.Remove(clientId);
                    shouldDisconnect = true;
                }
                else
                {
                    _clientStreamCounts[clientId] = count - 1;
                }
            }
        }

        if (shouldDisconnect)
            HandleClientDisconnected(clientId);
    }

    public void CancelClientInFlightRequests(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return;
        lock (_stateLock)
        {
            foreach (var entry in _requestLedger.Values)
            {
                if (entry.IsInFlight && string.Equals(entry.ClientId, clientId, StringComparison.Ordinal))
                {
                    try { entry.RequestCts.Cancel(); } catch { }
                }
            }
        }
    }

    public void HandleClientDisconnected(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return;
        MonitorInfoDto? deactivatedMon = null;

        lock (_stateLock)
        {
            _clientStreamCounts.Remove(clientId);

            foreach (var entry in _requestLedger.Values)
            {
                if (entry.IsInFlight && string.Equals(entry.ClientId, clientId, StringComparison.Ordinal))
                {
                    try { entry.RequestCts.Cancel(); } catch { }
                }
            }

            if (string.Equals(_sessionOwnerClientId, clientId, StringComparison.Ordinal))
            {
                _sessionGeneration++;
                _mutationGeneration++;
                _clientDisconnectedStop = true;
                CancelActiveTokensLocked();

                // Release active/non-safety-locked session on owner disconnect, while preserving ESC, physical takeover, AND credential handoff pauses across reconnects!
                if (_state != SessionState.AbortedByEsc && !_pausedByUserTakeover && !_pausedForCredentialHandoff)
                {
                    _hooks.EscArmed = false;
                    _hooks.TakeoverArmed = false;
                    _pausedForCredentialHandoff = false;
                    _isAllMonitorsLit = false;
                    _state = SessionState.Idle;
                    _sessionOwnerClientId = null;
                    _currentSessionId++;
                    InvalidateActiveGeneration(clearImageTransform: true);
                    deactivatedMon = GetCurrentMonitor();
                }
                else if (_pausedByUserTakeover || _pausedForCredentialHandoff)
                {
                    // Even if the original client disconnected, physical takeover and credential handoff pauses remain latched across reconnects!
                    _sessionOwnerClientId = null;
                }
            }
        }

        if (deactivatedMon != null)
        {
            _inspection.ObservationBroker.StopAllScopes();
            _predictor.Clear();
            _input.SetHighResolutionTiming(false);
            _input.RestoreSystemCursors();
            _input.ReleaseAllStuckInputs();
            _overlay.DeactivateAll();
            Log("SESSION", $"Owner client disconnected; active work cancelled and session ended cleanly.");
            StateChanged?.Invoke(SessionState.Idle, deactivatedMon);
        }
    }

    private void CancelActiveTokensLocked()
    {
        try { _sessionCts.Cancel(); } catch { }
        try { _mutationCts.Cancel(); } catch { }
    }

    public static string NormalizeWindowAction(JsonElement? args)
    {
        string raw = GetString(args, "window_action")
            ?? GetString(args, "operation")
            ?? GetString(args, "action_type")
            ?? GetString(args, "action")
            ?? "list";

        string norm = raw.Trim().ToLowerInvariant();
        if (norm is "" or "windows" or "window")
            return "list";
        if (norm == "restore")
            return "focus";
        return norm;
    }

    public static bool IsMutatingBatchStep(string normalizedAction, JsonElement step)
    {
        if (normalizedAction is "wait_for" or "wait" or "highlight")
            return false;
        if (normalizedAction is "windows" or "window")
            return NormalizeWindowAction(step) != "list";
        return true;
    }

    public static bool IsMutatingCommand(string? command, JsonElement? args)
    {
        string cmd = (command ?? string.Empty).Trim().ToLowerInvariant();
        return cmd switch
        {
            "click" or "move_or_drag" or "scroll" or "type" or "press_keys" or "launch_app" => true,
            "windows" => NormalizeWindowAction(args) != "list",
            "clipboard" => !(GetString(args, "action") ?? "read").Trim().Equals("read", StringComparison.OrdinalIgnoreCase),
            "run_actions" => HasAnyMutatingBatchStep(args),
            _ => false
        };
    }

    private static bool HasAnyMutatingBatchStep(JsonElement? args)
    {
        if (!args.HasValue || args.Value.ValueKind != JsonValueKind.Object ||
            !args.Value.TryGetProperty("steps", out var stepsEl) || stepsEl.ValueKind != JsonValueKind.Array)
        {
            return true;
        }

        foreach (var step in stepsEl.EnumerateArray())
        {
            string act = (GetString(step, "action") ?? string.Empty).Trim().ToLowerInvariant();
            if (IsMutatingBatchStep(act, step))
                return true;
        }
        return false;
    }

    public async Task<IpcResponse> HandleCommandAsync(
        IpcRequest req,
        CancellationToken externalCt = default,
        Func<bool>? isConnectionAlive = null)
    {
        string cmd = (req.Command ?? string.Empty).Trim().ToLowerInvariant();
        string callerId = string.IsNullOrWhiteSpace(req.ClientId) ? "local-default" : req.ClientId!;
        string? reqId = string.IsNullOrWhiteSpace(req.RequestId) ? null : req.RequestId;

        // 1. Lock-free control plane: never waits on _execLock!
        switch (cmd)
        {
            case "hello":
                return StampResponse(OkResponse("hello"), reqId);

            case "ping":
                return StampResponse(OkResponse("pong"), reqId);

            case "show_panel":
                ShowControlPanelRequested?.Invoke();
                return StampResponse(OkResponse("Control panel opened."), reqId);

            case "list_monitors":
                return StampResponse(HandleListMonitors(), reqId);

            case "cancel_request":
                return StampResponse(HandleCancelRequestControl(callerId, req.CancelRequestId), reqId);

            case "client_disconnect":
                HandleClientDisconnected(callerId);
                return StampResponse(OkResponse("Disconnected."), reqId);

            case "query_request":
                return StampResponse(HandleQueryRequestControl(callerId, reqId), reqId);
        }

        // 2. Bounded per-session deduplication for in-flight and completed operations
        RequestLedgerEntry? ledgerEntry = null;
        if (reqId != null)
        {
            Task<IpcResponse>? inFlightTask = null;
            IpcResponse? cachedCompleted = null;

            lock (_stateLock)
            {
                var key = (callerId, reqId);
                if (_preCancelledRequests.Remove(key))
                {
                    return StampResponse(ErrorResponse("REQUEST_CANCELLED: Operation was cancelled before dispatch."), reqId);
                }

                if (_requestLedger.TryGetValue(key, out var existing))
                {
                    if (existing.IsInFlight)
                    {
                        inFlightTask = existing.CompletionTcs.Task;
                    }
                    else
                    {
                        cachedCompleted = new IpcResponse
                        {
                            Ok = existing.ResultOk,
                            KnownCompleted = true,
                            Text = existing.ResultOk ? existing.SanitizedSummary : null,
                            Error = existing.ResultOk ? null : existing.SanitizedSummary
                        };
                    }
                }
                else
                {
                    ledgerEntry = new RequestLedgerEntry
                    {
                        ClientId = callerId,
                        RequestId = reqId,
                        Command = cmd
                    };
                    _requestLedger[key] = ledgerEntry;
                }
            }

            if (cachedCompleted != null)
                return StampResponse(cachedCompleted, reqId);

            if (inFlightTask != null)
                return StampResponse(await inFlightTask, reqId);
        }

        int? hostTimeoutMs = req.TimeoutMs is > 0 ? Math.Clamp(req.TimeoutMs.Value, 50, 300_000) : null;
        long? wallDeadlineTickMs = hostTimeoutMs.HasValue ? Environment.TickCount64 + hostTimeoutMs.Value : null;

        using var timeoutCts = new CancellationTokenSource();
        if (hostTimeoutMs.HasValue)
            timeoutCts.CancelAfter(hostTimeoutMs.Value);

        var linkedTokens = new List<CancellationToken>(3) { timeoutCts.Token };
        if (externalCt.CanBeCanceled) linkedTokens.Add(externalCt);
        if (ledgerEntry != null) linkedTokens.Add(ledgerEntry.RequestCts.Token);
        using var combinedReqCts = CancellationTokenSource.CreateLinkedTokenSource(linkedTokens.ToArray());
        CancellationToken reqCt = combinedReqCts.Token;
        IpcResponse finalResp;

        try
        {
            var args = req.Args;
            bool isMutating = IsMutatingCommand(cmd, args);

            finalResp = cmd switch
            {
                "start_session" => await HandleStartSessionAsync(args, callerId, reqCt),
                "pause_for_user" => await HandlePauseForUserAsync(args, callerId),
                "end_session" => await HandleEndSessionAsync(callerId),
                "see_screen" => await DispatchSeeScreenCommandAsync(args, callerId, reqId, reqCt, wallDeadlineTickMs, externalCt, isConnectionAlive),
                "read_ui" => await RunGuardedAsync("Scanning UI tree…", isMutating: false, allMonitorsScan: false, callerId, reqId, reqCt, ct => HandleReadUiAsync(ct), wallDeadlineTickMs, externalCt, isConnectionAlive),
                "read_text" => await RunGuardedAsync("Reading screen text (OCR)…", isMutating: false, allMonitorsScan: false, callerId, reqId, reqCt, ct => HandleReadTextAsync(ct), wallDeadlineTickMs, externalCt, isConnectionAlive),
                "wait_for" => await RunGuardedAsync("Waiting for UI…", isMutating: false, allMonitorsScan: false, callerId, reqId, reqCt, ct => HandleWaitForAsync(args, ct), wallDeadlineTickMs, externalCt, isConnectionAlive),
                "click" => await RunGuardedAsync("Clicking…", isMutating: true, allMonitorsScan: false, callerId, reqId, reqCt, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleClickAsync(args, ct), recordClickMarker: true), wallDeadlineTickMs, externalCt, isConnectionAlive),
                "move_or_drag" => await RunGuardedAsync("Moving cursor…", isMutating: true, allMonitorsScan: false, callerId, reqId, reqCt, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleMoveOrDragAsync(args, ct), recordClickMarker: false), wallDeadlineTickMs, externalCt, isConnectionAlive),
                "scroll" => await RunGuardedAsync("Scrolling…", isMutating: true, allMonitorsScan: false, callerId, reqId, reqCt, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleScrollAsync(args, ct), recordClickMarker: false), wallDeadlineTickMs, externalCt, isConnectionAlive),
                "type" => await RunGuardedAsync("Typing text…", isMutating: true, allMonitorsScan: false, callerId, reqId, reqCt, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleTypeAsync(args, ct, evaluateExpect: true), recordClickMarker: false), wallDeadlineTickMs, externalCt, isConnectionAlive),
                "press_keys" => await RunGuardedAsync("Pressing keys…", isMutating: true, allMonitorsScan: false, callerId, reqId, reqCt, ct => WithOptionalSeeAfterAsync(args, ct, () => HandlePressKeysAsync(args, ct), recordClickMarker: false), wallDeadlineTickMs, externalCt, isConnectionAlive),
                "run_actions" => await RunGuardedAsync("Running action batch…", isMutating: isMutating, allMonitorsScan: false, callerId, reqId, reqCt, ct => HandleRunActionsAsync(args, ct), wallDeadlineTickMs, externalCt, isConnectionAlive),
                "windows" => await RunGuardedAsync("Managing windows…", isMutating: isMutating, allMonitorsScan: false, callerId, reqId, reqCt, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleWindowsAsync(args, ct), recordClickMarker: false), wallDeadlineTickMs, externalCt, isConnectionAlive),
                "launch_app" => await RunGuardedAsync("Launching app…", isMutating: true, allMonitorsScan: false, callerId, reqId, reqCt, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleLaunchAppAsync(args, ct), recordClickMarker: false), wallDeadlineTickMs, externalCt, isConnectionAlive),
                "clipboard" => await RunGuardedAsync("Accessing clipboard…", isMutating: isMutating, allMonitorsScan: false, callerId, reqId, reqCt, ct => HandleClipboardAsync(args, ct), wallDeadlineTickMs, externalCt, isConnectionAlive),
                "highlight" => await RunGuardedAsync("Highlighting screen…", isMutating: false, allMonitorsScan: false, callerId, reqId, reqCt, ct => HandleHighlightAsync(args, ct), wallDeadlineTickMs, externalCt, isConnectionAlive),
                _ => ErrorResponse($"Unknown command: '{cmd}'.")
            };
        }
        catch (SafetyAbortException sae)
        {
            finalResp = sae.Response;
        }
        catch (OperationCanceledException)
        {
            finalResp = BuildCancellationResponse(reqCt, wallDeadlineTickMs, externalCt.IsCancellationRequested || (isConnectionAlive != null && !isConnectionAlive()));
        }
        catch (Exception ex)
        {
            Log("ERROR", ex.Message);
            finalResp = ErrorResponse(ex.Message);
        }
        finally
        {
            if (ledgerEntry != null)
            {
                try { ledgerEntry.RequestCts.Dispose(); } catch { }
            }
        }

        var stamped = StampResponse(finalResp, reqId);

        if (ledgerEntry != null)
        {
            lock (_stateLock)
            {
                ledgerEntry.IsInFlight = false;
                ledgerEntry.ResultOk = stamped.Ok;
                ledgerEntry.SanitizedSummary = SanitizeLedgerOutcome(cmd, stamped);

                var key = (ledgerEntry.ClientId, ledgerEntry.RequestId);
                _completedLedgerOrder.Enqueue(key);
                while (_completedLedgerOrder.Count > 256)
                {
                    var oldKey = _completedLedgerOrder.Dequeue();
                    if (_requestLedger.TryGetValue(oldKey, out var oldEntry) && !oldEntry.IsInFlight)
                        _requestLedger.Remove(oldKey);
                }
            }
            ledgerEntry.CompletionTcs.TrySetResult(stamped);
        }

        return stamped;
    }

    private Task<IpcResponse> DispatchSeeScreenCommandAsync(
        JsonElement? args,
        string callerId,
        string? reqId,
        CancellationToken reqCt,
        long? wallDeadlineTickMs,
        CancellationToken externalCt,
        Func<bool>? isConnectionAlive = null)
    {
        bool allMon = GetBool(args, "all_monitors") ?? false;
        return RunGuardedAsync(
            allMon ? "Scanning all monitors…" : "Reading screen…",
            isMutating: false,
            allMonitorsScan: allMon,
            callerId,
            reqId,
            reqCt,
            ct => HandleSeeScreenAsync(args, ct, skipWaitStable: false, lastClickMarker: null, isFollowUpCapture: false),
            wallDeadlineTickMs,
            externalCt,
            isConnectionAlive);
    }

    private IpcResponse HandleCancelRequestControl(string callerId, string? targetRequestId)
    {
        if (string.IsNullOrWhiteSpace(targetRequestId))
            return ErrorResponse("Missing cancelRequestId.");

        lock (_stateLock)
        {
            var key = (callerId, targetRequestId!);
            if (_requestLedger.TryGetValue(key, out var entry) && entry.IsInFlight)
            {
                try { entry.RequestCts.Cancel(); } catch { }
                return OkResponse($"Cancelled in-flight request '{targetRequestId}'.");
            }

            if (_preCancelledRequests.Add(key))
            {
                _preCancelledOrder.Enqueue(key);
                while (_preCancelledOrder.Count > 128)
                    _preCancelledRequests.Remove(_preCancelledOrder.Dequeue());
            }
        }

        return OkResponse($"Recorded cancellation for '{targetRequestId}'.");
    }

    private IpcResponse HandleQueryRequestControl(string callerId, string? queryRequestId)
    {
        if (string.IsNullOrWhiteSpace(queryRequestId))
            return new IpcResponse { Ok = false, KnownCompleted = false, Error = "OUTCOME_UNKNOWN: Missing requestId." };

        lock (_stateLock)
        {
            var key = (callerId, queryRequestId!);
            if (_requestLedger.TryGetValue(key, out var entry) && !entry.IsInFlight)
            {
                return new IpcResponse
                {
                    Ok = entry.ResultOk,
                    KnownCompleted = true,
                    Text = entry.ResultOk ? entry.SanitizedSummary : null,
                    Error = entry.ResultOk ? null : entry.SanitizedSummary
                };
            }
        }

        return new IpcResponse
        {
            Ok = false,
            KnownCompleted = false,
            Error = $"OUTCOME_UNKNOWN: Request '{queryRequestId}' has no verified completion record on this host instance."
        };
    }

    private static string SanitizeLedgerOutcome(string cmd, IpcResponse resp)
    {
        // Never persist raw typed text, clipboard contents, or screenshot data in the deduplication ledger!
        if (cmd == "clipboard")
        {
            return resp.Ok ? "Clipboard operation completed." : (resp.Error ?? "Clipboard operation failed.");
        }

        string raw = resp.Ok ? (resp.Text ?? "OK") : (resp.Error ?? "Failed");
        int splitIdx = raw.IndexOf("\n---\n", StringComparison.Ordinal);
        if (splitIdx >= 0)
            raw = raw[..splitIdx];
        if (raw.Length > 280)
            raw = raw[..280] + "…";
        return raw;
    }

    private IpcResponse StampResponse(IpcResponse resp, string? requestId)
    {
        resp.ProtocolVersion = IpcProtocol.CurrentSafetyProtocolVersion;
        resp.HostInstanceId = _hostInstanceId;
        resp.RequestId = requestId;
        lock (_stateLock)
        {
            resp.SessionId = _currentSessionId;
        }
        return resp;
    }

    private IpcResponse BuildCancellationResponse(
        CancellationToken reqCt,
        long? wallDeadlineTickMs = null,
        bool externalDisconnected = false)
    {
        int syncCode = Volatile.Read(ref _syncStopSignal);
        if (syncCode == 2) return AbortedResponse();
        if (syncCode == 1) return TakeoverPausedResponse();

        lock (_stateLock)
        {
            if (_state == SessionState.AbortedByEsc)
                return AbortedResponse();
            if (_pausedByUserTakeover)
                return TakeoverPausedResponse();
            if (_pausedForCredentialHandoff)
                return CredentialHandoffPausedResponse();
            if (ReadOnlyObserverMode)
                return ObserverBlockedResponse();
            if (wallDeadlineTickMs.HasValue && Environment.TickCount64 >= wallDeadlineTickMs.Value)
                return ErrorResponse("REQUEST_TIMEOUT: Operation exceeded host deadline and was cancelled.");
            if (externalDisconnected || _clientDisconnectedStop)
                return ErrorResponse("CLIENT_DISCONNECTED: Session owner disconnected; active work halted.");
            if (reqCt.IsCancellationRequested)
                return ErrorResponse("REQUEST_CANCELLED: Operation cancelled by client.");
            return ErrorResponse("SESSION_STOPPED: Operation cancelled due to session pause or end.");
        }
    }

    private static IpcResponse CredentialHandoffPausedResponse() => ErrorResponse(
        "PAUSED_FOR_USER_HANDOFF: Desktop observation and automation are suspended during user credential/approval handoff so sensitive input is never captured. " +
        "Wait for the user to confirm completion, then call desktop_start_session (or ask the user to click Resume) to start with fresh state.");

    private static IpcResponse ObserverBlockedResponse() => ErrorResponse(
        "READ_ONLY_OBSERVER_MODE: Read-Only Observer Mode is currently enabled in DeepLink. " +
        "All clicks, typing, shortcuts, clipboard writes, window changes, direct UIA writes, and app launches are locked. " +
        "You may inspect screens (desktop_see_screen, desktop_read_ui, desktop_read_text, desktop_windows list) " +
        "and visually guide the user with desktop_highlight, or ask the user to turn off Read-Only Observer Mode.");

    private static IpcResponse WrongOwnerResponse() => ErrorResponse(
        "SESSION_OWNED_BY_ANOTHER_CLIENT: Desktop session is currently owned by another active client and cannot be stolen or modified.");

    private IpcResponse? CheckCallerOwnershipLocked(string callerId)
    {
        if (_sessionOwnerClientId != null &&
            !string.Equals(_sessionOwnerClientId, callerId, StringComparison.Ordinal) &&
            (_state != SessionState.Idle || _pausedByUserTakeover))
        {
            return WrongOwnerResponse();
        }
        return null;
    }

    private void EnsureSideEffectAuthorized(bool requireWrite)
    {
        int syncCode = Volatile.Read(ref _syncStopSignal);
        if (syncCode == 2)
            throw new SafetyAbortException(AbortedResponse());
        if (syncCode == 1)
            throw new SafetyAbortException(TakeoverPausedResponse());

        var scope = _currentScope.Value;
        if (scope?.WallDeadlineTickMs is long wallDeadline && Environment.TickCount64 >= wallDeadline)
            throw new SafetyAbortException(ErrorResponse("REQUEST_TIMEOUT: Request deadline expired on host; aborted before further work."));
        if (scope?.IsConnectionAlive != null && !scope.IsConnectionAlive())
            throw new SafetyAbortException(ErrorResponse("CLIENT_DISCONNECTED: Client pipe disconnected before dispatch; aborted without side effects."));
        scope?.Token.ThrowIfCancellationRequested();

        lock (_stateLock)
        {
            if (_state == SessionState.AbortedByEsc)
                throw new SafetyAbortException(AbortedResponse());

            if (_pausedByUserTakeover)
                throw new SafetyAbortException(TakeoverPausedResponse());

            if (_pausedForCredentialHandoff)
                throw new SafetyAbortException(CredentialHandoffPausedResponse());

            if (requireWrite && ReadOnlyObserverMode)
                throw new SafetyAbortException(ObserverBlockedResponse());

            if (scope != null)
            {
                if (_state != SessionState.Active)
                    throw new SafetyAbortException(ErrorResponse("SESSION_STOPPED: Session is no longer active."));

                if (_sessionOwnerClientId != null && !string.Equals(_sessionOwnerClientId, scope.ClientId, StringComparison.Ordinal))
                    throw new SafetyAbortException(WrongOwnerResponse());

                if (_sessionGeneration != scope.SessionGeneration)
                    throw new SafetyAbortException(ErrorResponse("SESSION_GENERATION_CHANGED: Session transitioned; stale action aborted."));

                if (requireWrite && _mutationGeneration != scope.MutationGeneration)
                    throw new SafetyAbortException(ObserverBlockedResponse());
            }
        }
    }

    private async Task<IpcResponse> WithOptionalSeeAfterAsync(
        JsonElement? args,
        CancellationToken ct,
        Func<Task<IpcResponse>> innerAction,
        bool recordClickMarker)
    {
        bool seeAfter = GetBool(args, "see_after") ?? false;
        bool includeImage = GetBool(args, "include_image") ?? true;
        bool changesOnly = seeAfter && (GetBool(args, "changes_only") ?? false);
        bool? explicitOcr = GetBool(args, "ocr");
        bool allowOcr = IsOcrPermitted(explicitOcr);
        int? explicitSettle = GetInt(args, "settle_ms");
        bool? explicitWaitStable = GetBool(args, "wait_stable");
        bool needBaseline = seeAfter && (includeImage || explicitWaitStable == true || (explicitWaitStable == null && !explicitSettle.HasValue));

        var preMon = GetCurrentMonitor();
        SettleBaseline? baseline = needBaseline ? _inspection.CaptureSettleBaseline(preMon) : null;
        ScreenCaptureResult? preUi = changesOnly
            ? _inspection.CaptureUiOnly(preMon, 1280, SpeedProfile, startingElementId: 1)
            : null;
        List<OcrLineInfo> preOcr = new();
        if (changesOnly && allowOcr)
        {
            var preOcrRes = await _inspection.CaptureOcrOnlyAsync(preMon, ct);
            if (preOcrRes.Completeness == OcrCompleteness.Complete)
                preOcr = preOcrRes.Lines;
        }

        if (!recordClickMarker)
            _lastClickScreenPoint = null;

        var res = await innerAction();
        var verifiedAfter = _lastBatchVerifiedUiSnapshot;
        InvalidateLiveCachesAfterMutation();

        if (!res.Ok) return res;
        if (!seeAfter) return res;

        bool waitStable = explicitWaitStable ?? !explicitSettle.HasValue;

        if (waitStable)
        {
            verifiedAfter = null;
            int minWait = explicitSettle.HasValue
                ? Math.Clamp(explicitSettle.Value, 20, 1500)
                : (SpeedProfile == SpeedProfile.Hyperdrive ? 25 : 45);
            int defaultMax = SpeedProfile == SpeedProfile.Hyperdrive ? 750 : 1100;
            int maxWait = Math.Clamp(GetInt(args, "wait_stable_ms") ?? defaultMax, 200, 6000);
            await _inspection.WaitForVisualStabilityAsync(GetCurrentMonitor(), minWait, maxWait, ct, baseline, SpeedProfile);
        }
        else
        {
            int settleMs = explicitSettle ?? (SpeedProfile == SpeedProfile.Hyperdrive ? 25 : 55);
            if (settleMs > 0)
            {
                verifiedAfter = null;
                await _clock.DelayAsync(Math.Clamp(settleMs, 15, 4000), ct);
            }
        }

        if (changesOnly && !includeImage)
        {
            string diffText = await BuildCompactChangesOnlySummaryAsync(
                GetCurrentMonitor(), preUi, preOcr, allowOcr, verifiedAfter, ct);
            return OkResponse($"{res.Text}\n---\n{diffText}".TrimEnd());
        }

        // Single final observation builds image + annotations + IDs + optional compact diff together!
        var screen = await HandleSeeScreenAsync(
            args,
            ct,
            skipWaitStable: true,
            lastClickMarker: recordClickMarker ? _lastClickScreenPoint : null,
            isFollowUpCapture: true,
            followUpChangesOnlyBaseline: changesOnly ? (preUi, preOcr) : null);
        if (screen.Ok)
        {
            screen.Text = $"{res.Text}\n---\n{screen.Text}";
        }
        return screen;
    }

    private void InvalidateLiveCachesAfterMutation()
    {
        _screenMutationVersion++;
        _lastBatchVerifiedUiSnapshot = null;
        _stepPrefetchedUiSnapshot = null;
        _stepUsedPredictionHint = false;
        _predictor.Clear();
        InvalidateActiveGeneration(clearImageTransform: false);
    }

    private void InvalidateActiveGeneration(bool clearImageTransform)
    {
        _currentGeneration++;
        _activeUiGeneration = -1;
        _lastUiCapture = null;
        _lastUiCaptureMs = -100_000;
        _lastOcrCaptureMs = -100_000;
        if (clearImageTransform)
        {
            if (_lastImageCapture != null && _lastImageCapture.IsCropped)
            {
                // Retain stale crop marker so follow-up crop coordinates are rejected as TARGET_STALE rather than falling back to raw monitor coords!
                _lastImageSessionId = -1;
            }
            else
            {
                _lastImageCapture = null;
            }
            _changesBaseline = null;
        }
    }

    private int ReserveStartingElementId() => Math.Max(1, _nextElementId);

    private void RegisterUiSnapshotGeneration(ScreenCaptureResult cap, MonitorInfoDto mon)
    {
        _currentGeneration++;
        _activeUiGeneration = _currentGeneration;
        _activeMonitorGeometry = (mon.Index, mon.X, mon.Y, mon.Width, mon.Height);
        _activeWindowHandle = cap.ForegroundWindow?.Handle ?? _inspection.GetForegroundWindowHandle();
        _lastUiCapture = cap;
        _lastUiCaptureMs = _clock.ElapsedMs;

        int maxSeenId = _nextElementId - 1;
        foreach (var el in cap.Elements)
        {
            el.CaptureSessionId = _currentSessionId;
            el.CaptureGeneration = _currentGeneration;
            el.MonitorIndex = mon.Index;
            if (el.Id > maxSeenId) maxSeenId = el.Id;

            if (!_issuedElementsById.ContainsKey(el.Id))
                _issuedElementOrder.Enqueue(el.Id);
            _issuedElementsById[el.Id] = el;
        }
        _nextElementId = Math.Max(_nextElementId + 1, maxSeenId + 1);

        while (_issuedElementOrder.Count > 4096)
        {
            int evict = _issuedElementOrder.Dequeue();
            _issuedElementsById.Remove(evict);
        }
    }

    private IpcResponse HandleListMonitors()
    {
        var list = ListMonitors();
        var sb = new StringBuilder();
        sb.AppendLine($"Available monitors ({list.Count}), currently targeted: Monitor {_selectedMonitorIndex} (Speed: {SpeedProfile}, UIA: {_inspection.UiaBackendName}, OCR: {(_inspection.NativeOcrAvailable && EnableNativeOcr ? "ON" : "OFF")}):");
        foreach (var m in list)
        {
            sb.AppendLine($"- [{m.Index}] {m.Label} | Bounds: ({m.X}, {m.Y}, {m.Width}x{m.Height}){(m.IsSelected ? " [TARGET]" : "")}");
        }
        return new IpcResponse { Ok = true, Text = sb.ToString().TrimEnd(), Data = list };
    }

    private async Task<IpcResponse> HandleStartSessionAsync(JsonElement? args, string callerId, CancellationToken reqCt)
    {
        int? requestedMon = GetInt(args, "monitor_index");
        string taskLabel = GetString(args, "task_label") ?? "Active computer-use session";

        lock (_stateLock)
        {
            var ownerErr = CheckCallerOwnershipLocked(callerId);
            if (ownerErr != null) return ownerErr;

            if (_pausedByUserTakeover || Volatile.Read(ref _syncStopSignal) == 1)
                return TakeoverPausedResponse();

            if (_state == SessionState.AbortedByEsc || Volatile.Read(ref _syncStopSignal) == 2)
            {
                if (RequireManualResumeAfterEsc)
                {
                    return new IpcResponse
                    {
                        Ok = false,
                        AbortedByEsc = true,
                        Error = "LOCKED_AFTER_ESC: The user pressed ESC and 'Require clicking Resume after ESC' is enabled. Ask the user to click 'Resume / Clear ESC' in Gemini Desktop before trying again."
                    };
                }

                if ((_clock.ElapsedMs - _lastEscTimeMs) < 3000)
                    return AbortedResponse();
            }

            // Signal cancellation to any active work of this owner before draining _execLock
            if (_state == SessionState.Active)
            {
                _sessionGeneration++;
                CancelActiveTokensLocked();
            }
        }

        // Drain any old active work before replacing token sources and starting the new generation
        await _execLock.WaitAsync(reqCt);
        MonitorInfoDto mon;
        try
        {
            lock (_stateLock)
            {
                var ownerErr = CheckCallerOwnershipLocked(callerId);
                if (ownerErr != null) return ownerErr;

                if (_pausedByUserTakeover || Volatile.Read(ref _syncStopSignal) == 1)
                    return TakeoverPausedResponse();

                if (_state == SessionState.AbortedByEsc)
                {
                    if (RequireManualResumeAfterEsc || (_clock.ElapsedMs - _lastEscTimeMs) < 3000)
                        return RequireManualResumeAfterEsc
                            ? new IpcResponse
                            {
                                Ok = false,
                                AbortedByEsc = true,
                                Error = "LOCKED_AFTER_ESC: The user pressed ESC and 'Require clicking Resume after ESC' is enabled. Ask the user to click 'Resume / Clear ESC' in Gemini Desktop before trying again."
                            }
                            : AbortedResponse();
                }

                bool resumingFromHandoff = _pausedForCredentialHandoff;
                Volatile.Write(ref _syncStopSignal, 0);

                if (requestedMon.HasValue && requestedMon.Value >= 1)
                {
                    var target = _monitors.GetMonitorByIndex(requestedMon.Value);
                    _selectedMonitorIndex = target.Index;
                    _settings.TargetMonitorIndex = target.Index;
                    _settingsStore.Save();
                    MonitorSelectionChanged?.Invoke(target.Index);
                }

                ReplaceTokenSourcesAfterDrainLocked();
                _sessionOwnerClientId = callerId;
                _state = SessionState.Active;
                _pausedByUserTakeover = false;
                _pausedForCredentialHandoff = false;
                _clientDisconnectedStop = false;
                _isAllMonitorsLit = false;
                _currentTaskLabel = taskLabel;
                _hooks.EscArmed = true;
                _hooks.TakeoverArmed = YieldOnMouseMove && !ReadOnlyObserverMode;
                _currentSessionId++;
                _sessionGeneration++;
                _mutationGeneration++;
                if (resumingFromHandoff)
                {
                    _issuedElementsById.Clear();
                    _issuedElementOrder.Clear();
                    _lastOcrLines.Clear();
                }
                InvalidateActiveGeneration(clearImageTransform: requestedMon.HasValue || resumingFromHandoff);
                mon = GetCurrentMonitor();
            }
        }
        finally
        {
            _execLock.Release();
        }

        _input.SetHighResolutionTiming(true);
        _overlay.ActivateSingleMonitor(mon, taskLabel, readOnlyObserver: ReadOnlyObserverMode);
        Log("SESSION", $"Started on Monitor {mon.Index} ({mon.Width}×{mon.Height}, {SpeedProfile}{(ReadOnlyObserverMode ? " · Read-Only" : "")}): {taskLabel}");
        StateChanged?.Invoke(SessionState.Active, mon);

        string observerNote = ReadOnlyObserverMode
            ? " READ-ONLY OBSERVER MODE IS ON (you may inspect screens and highlight items, but clicks/keys are locked)."
            : "";

        return OkResponse(
            $"DeepLink session ACTIVE on {mon.Label} (Speed: {SpeedProfile}, UIA: {_inspection.UiaBackendName}, Native OCR: {(_inspection.NativeOcrAvailable && EnableNativeOcr ? "ON" : "OFF")}).{observerNote} " +
            $"Glowing frame is visible and ESC cancel is armed.");
    }

    private async Task<IpcResponse> HandlePauseForUserAsync(JsonElement? args, string callerId)
    {
        string reason = GetString(args, "reason") ?? "Waiting for your input or approval…";
        MonitorInfoDto mon;

        lock (_stateLock)
        {
            var ownerErr = CheckCallerOwnershipLocked(callerId);
            if (ownerErr != null) return ownerErr;

            if (_state == SessionState.AbortedByEsc)
                return AbortedResponse();

            if (_pausedByUserTakeover)
                return TakeoverPausedResponse();

            _hooks.EscArmed = false;
            _hooks.TakeoverArmed = false;
            _pausedByUserTakeover = false;
            _pausedForCredentialHandoff = true;
            _clientDisconnectedStop = false;
            _isAllMonitorsLit = false;
            _state = SessionState.PausedForUser;
            _currentSessionId++;
            _sessionGeneration++;
            _mutationGeneration++;
            _issuedElementsById.Clear();
            _issuedElementOrder.Clear();
            _lastOcrLines.Clear();
            InvalidateActiveGeneration(clearImageTransform: true);
            CancelActiveTokensLocked();
            mon = GetCurrentMonitor();
        }

        // Drain any cancelled active/queued work before returning paused confirmation
        await _execLock.WaitAsync();
        _execLock.Release();

        _inspection.ObservationBroker.StopAllScopes();
        _predictor.Clear();
        _input.SetHighResolutionTiming(false);
        _input.RestoreSystemCursors();
        _input.ReleaseAllStuckInputs();
        _overlay.ShowPausedForUser(mon, reason);
        Log("PAUSE", $"Handed control to user on Monitor {mon.Index}: {reason}");
        StateChanged?.Invoke(SessionState.PausedForUser, mon);

        return OkResponse(
            $"DeepLink PAUSED on Monitor {mon.Index} (amber frame active, custom cursor hidden, ESC disarmed so user can freely type/click). " +
            $"Ask the user your question or let them perform the step, then resume seamlessly once they respond.");
    }

    private async Task<IpcResponse> HandleEndSessionAsync(string callerId)
    {
        MonitorInfoDto mon;
        lock (_stateLock)
        {
            var ownerErr = CheckCallerOwnershipLocked(callerId);
            if (ownerErr != null) return ownerErr;

            if (_state == SessionState.AbortedByEsc)
            {
                _isAllMonitorsLit = false;
                _hooks.TakeoverArmed = false;
                _overlay.DeactivateAll();
                _input.SetHighResolutionTiming(false);
                return AbortedResponse();
            }

            if (_pausedByUserTakeover)
            {
                return TakeoverPausedResponse();
            }

            _hooks.EscArmed = false;
            _hooks.TakeoverArmed = false;
            _pausedByUserTakeover = false;
            _pausedForCredentialHandoff = false;
            _clientDisconnectedStop = false;
            _isAllMonitorsLit = false;
            _state = SessionState.Idle;
            _sessionOwnerClientId = null;
            _currentSessionId++;
            _sessionGeneration++;
            _mutationGeneration++;
            InvalidateActiveGeneration(clearImageTransform: true);
            CancelActiveTokensLocked();
            mon = GetCurrentMonitor();
        }

        // Drain any cancelled active/queued work before completing session end
        await _execLock.WaitAsync();
        _execLock.Release();

        _inspection.ObservationBroker.StopAllScopes();
        _predictor.Clear();
        _input.SetHighResolutionTiming(false);
        _input.RestoreSystemCursors();
        _input.ReleaseAllStuckInputs();
        _overlay.DeactivateAll();
        Log("SESSION", "Ended cleanly; frame & cursor hidden.");
        StateChanged?.Invoke(SessionState.Idle, mon);
        return OkResponse("Desktop session ended and monitor frame hidden.");
    }

    private void ReplaceTokenSourcesAfterDrainLocked()
    {
        if (_sessionCts.IsCancellationRequested)
        {
            try { _sessionCts.Dispose(); } catch { }
            _sessionCts = new CancellationTokenSource();
        }
        if (_mutationCts.IsCancellationRequested)
        {
            try { _mutationCts.Dispose(); } catch { }
            _mutationCts = new CancellationTokenSource();
        }
    }

    private async Task<IpcResponse> RunGuardedAsync(
        string hudStatus,
        bool isMutating,
        bool allMonitorsScan,
        string callerId,
        string? requestId,
        CancellationToken requestCt,
        Func<CancellationToken, Task<IpcResponse>> action,
        long? wallDeadlineTickMs = null,
        CancellationToken externalCt = default,
        Func<bool>? isConnectionAlive = null)
    {
        // Pre-lock authorization & queue cancellation token setup
        CancellationTokenSource? preLockLinkedCts = null;
        lock (_stateLock)
        {
            var ownerErr = CheckCallerOwnershipLocked(callerId);
            if (ownerErr != null) return ownerErr;

            if (_state == SessionState.AbortedByEsc || Volatile.Read(ref _syncStopSignal) == 2)
                return AbortedResponse();

            // P4.3: Keep physical takeover latched across reads, retries, elapsed time, and client reconnects!
            if (_pausedByUserTakeover || Volatile.Read(ref _syncStopSignal) == 1)
                return TakeoverPausedResponse();

            // P4.3: Prevent background screen/UI/OCR/clipboard observation during credential handoff!
            if (_pausedForCredentialHandoff)
                return CredentialHandoffPausedResponse();

            if (isMutating && ReadOnlyObserverMode)
            {
                Log("BLOCKED", $"Blocked mutating action '{hudStatus}' (Read-Only Observer Mode is ON)");
                return ObserverBlockedResponse();
            }

            if (_state == SessionState.Active)
            {
                preLockLinkedCts = isMutating
                    ? CancellationTokenSource.CreateLinkedTokenSource(requestCt, _sessionCts.Token, _mutationCts.Token)
                    : CancellationTokenSource.CreateLinkedTokenSource(requestCt, _sessionCts.Token);
            }
            else
            {
                preLockLinkedCts = isMutating
                    ? CancellationTokenSource.CreateLinkedTokenSource(requestCt)
                    : CancellationTokenSource.CreateLinkedTokenSource(requestCt);
            }
        }

        // Wait for single serialized desktop writer lock (cancels immediately while queued if Observer Mode, ESC, pause, end, or disconnect fires!)
        try
        {
            await _execLock.WaitAsync(preLockLinkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            preLockLinkedCts.Dispose();
            return BuildCancellationResponse(requestCt, wallDeadlineTickMs, externalCt.IsCancellationRequested);
        }
        finally
        {
            // Disposed inside try/catch or right after acquiring lock below
        }
        preLockLinkedCts.Dispose();

        CancellationTokenSource? execLinkedCts = null;
        try
        {
            requestCt.ThrowIfCancellationRequested();

            long expectedSessionGen;
            long expectedMutationGen;
            MonitorInfoDto? activatedMon = null;
            bool wasPaused = false;

            // Post-lock recheck: old work has now completely drained! Safe to replace drained CTS if transitioning from Idle/Paused -> Active.
            lock (_stateLock)
            {
                var ownerErr = CheckCallerOwnershipLocked(callerId);
                if (ownerErr != null) return ownerErr;

                if (_state == SessionState.AbortedByEsc || Volatile.Read(ref _syncStopSignal) == 2)
                    return AbortedResponse();

                if (_pausedByUserTakeover || Volatile.Read(ref _syncStopSignal) == 1)
                    return TakeoverPausedResponse();

                if (_pausedForCredentialHandoff)
                    return CredentialHandoffPausedResponse();

                if (isMutating && ReadOnlyObserverMode)
                {
                    Log("BLOCKED", $"Blocked queued mutating action '{hudStatus}' (Read-Only Observer Mode activated)");
                    return ObserverBlockedResponse();
                }

                if (_state == SessionState.Idle || _state == SessionState.PausedForUser)
                {
                    wasPaused = _state == SessionState.PausedForUser;
                    ReplaceTokenSourcesAfterDrainLocked();
                    _sessionOwnerClientId = callerId;
                    _state = SessionState.Active;
                    _pausedByUserTakeover = false;
                    _pausedForCredentialHandoff = false;
                    _clientDisconnectedStop = false;
                    _currentTaskLabel = hudStatus;
                    _hooks.EscArmed = true;
                    _hooks.TakeoverArmed = YieldOnMouseMove && !ReadOnlyObserverMode;
                    _currentSessionId++;
                    _sessionGeneration++;
                    _mutationGeneration++;
                    InvalidateActiveGeneration(clearImageTransform: !wasPaused);
                    activatedMon = GetCurrentMonitor();
                }
                else
                {
                    ReplaceTokenSourcesAfterDrainLocked();
                    _hooks.TakeoverArmed = YieldOnMouseMove && !ReadOnlyObserverMode;
                    var curMon = GetCurrentMonitor();
                    if (!allMonitorsScan && _isAllMonitorsLit)
                    {
                        _isAllMonitorsLit = false;
                        _overlay.ActivateSingleMonitor(curMon, hudStatus, readOnlyObserver: ReadOnlyObserverMode);
                    }
                }

                expectedSessionGen = _sessionGeneration;
                expectedMutationGen = _mutationGeneration;
                execLinkedCts = isMutating
                    ? CancellationTokenSource.CreateLinkedTokenSource(requestCt, _sessionCts.Token, _mutationCts.Token)
                    : CancellationTokenSource.CreateLinkedTokenSource(requestCt, _sessionCts.Token);
            }

            if (activatedMon != null)
            {
                if (allMonitorsScan)
                {
                    var all = ListMonitors();
                    _isAllMonitorsLit = all.Count > 1;
                    if (_isAllMonitorsLit)
                        _overlay.ActivateAllMonitorsScanning(all, activatedMon.Index, readOnlyObserver: ReadOnlyObserverMode);
                    else
                        _overlay.ActivateSingleMonitor(activatedMon, hudStatus, readOnlyObserver: ReadOnlyObserverMode);
                }
                else
                {
                    _isAllMonitorsLit = false;
                    _overlay.ActivateSingleMonitor(activatedMon, hudStatus, readOnlyObserver: ReadOnlyObserverMode);
                }

                StateChanged?.Invoke(SessionState.Active, activatedMon);
                Log("SESSION", wasPaused ? $"Resumed on Monitor {activatedMon.Index}" : (allMonitorsScan ? "Auto-started (scanning all monitors)" : $"Auto-started on Monitor {activatedMon.Index}"));
            }

            _input.SetHighResolutionTiming(true);

            var scope = new ExecutionScope(callerId, requestId, expectedSessionGen, expectedMutationGen, isMutating, execLinkedCts.Token, wallDeadlineTickMs, isConnectionAlive);
            _currentScope.Value = scope;

            EnsureSideEffectAuthorized(requireWrite: isMutating);

            _overlay.UpdateActionStatus(hudStatus);
            return await action(execLinkedCts.Token);
        }
        catch (SafetyAbortException sae)
        {
            return sae.Response;
        }
        catch (OperationCanceledException)
        {
            return BuildCancellationResponse(requestCt, wallDeadlineTickMs, externalCt.IsCancellationRequested || (isConnectionAlive != null && !isConnectionAlive()));
        }
        finally
        {
            _currentScope.Value = null;
            lock (_stateLock)
            {
                _hooks.TakeoverArmed = _state == SessionState.Active && YieldOnMouseMove && !ReadOnlyObserverMode;
            }
            execLinkedCts?.Dispose();
            _execLock.Release();
        }
    }

    private async Task<IpcResponse> HandleReadUiAsync(CancellationToken ct)
    {
        var mon = GetCurrentMonitor();
        int startId = ReserveStartingElementId();
        var sw = Stopwatch.StartNew();
        var cap = await Task.Run(() => _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startId), ct);
        sw.Stop();

        // Update UI capture ONLY so _lastImageCapture scale/crop is preserved for subsequent pixel coordinates!
        RegisterUiSnapshotGeneration(cap, mon);

        Log("UI", $"Fast {_inspection.UiaBackendName} scan on Monitor {mon.Index}: {cap.Elements.Count} elements in {sw.ElapsedMilliseconds}ms");
        return OkResponse(FormatScreenMetadata(cap, includeUiTree: true, includeImageInfo: false, sw.ElapsedMilliseconds));
    }

    private async Task<IpcResponse> HandleReadTextAsync(CancellationToken ct)
    {
        var mon = GetCurrentMonitor();
        if (!_inspection.NativeOcrAvailable)
            return ErrorResponse("Windows Native OCR (Windows.Media.Ocr) is not available on this system.");

        var (lines, ocrMs, backend, completeness) = await _inspection.CaptureOcrOnlyAsync(mon, ct);
        if (completeness != OcrCompleteness.Complete)
        {
            Log("OCR", $"Zero-image OCR failed on Monitor {mon.Index} ({backend}, status={completeness})");
            return ErrorResponse($"OCR_FAILED: Windows Native OCR did not complete cleanly on Monitor {mon.Index} (backend={backend}, status={completeness}).");
        }
        _lastOcrLines = lines;
        _lastOcrMonitorIndex = mon.Index;
        _lastOcrCaptureMs = _clock.ElapsedMs;

        Log("OCR", $"Zero-image OCR on Monitor {mon.Index} ({backend}): {lines.Count} lines in {ocrMs}ms");

        var sb = new StringBuilder();
        sb.AppendLine($"Monitor {mon.Index} OCR text ({lines.Count} lines via {backend} in {ocrMs}ms). Click any text directly via text=\"...\":");
        if (lines.Count == 0)
        {
            sb.AppendLine("(no readable text detected)");
        }
        else
        {
            foreach (var line in lines.Take(120))
            {
                sb.AppendLine($"  \"{line.Text}\" @screen({line.CenterScreenX},{line.CenterScreenY})");
            }
        }
        return OkResponse(sb.ToString().TrimEnd());
    }

    private async Task<IpcResponse> HandleWaitForAsync(JsonElement? args, CancellationToken ct)
    {
        string? windowTitle = GetString(args, "window_title");
        string? processName = GetString(args, "process_name");
        string? elementName = GetString(args, "element_name");
        string? automationId = GetString(args, "automation_id");
        string? controlType = GetString(args, "control_type");
        string? textQuery = GetString(args, "text");
        string? nearText = GetString(args, "near_text");
        bool visualChange = GetBool(args, "visual_change") ?? false;
        int timeoutMs = Math.Clamp(GetInt(args, "timeout_ms") ?? 5000, 200, 20000);
        bool seeAfter = GetBool(args, "see_after") ?? true;

        var (matched, statusMsg) = await WaitForConditionCoreAsync(
            windowTitle, processName, elementName, automationId, controlType,
            textQuery, nearText, visualChange, timeoutMs, preCapturedBaseline: null, ct);
        Log("WAIT", statusMsg);

        if (seeAfter)
        {
            JsonElement? captureArgs = BuildWaitSeeAfterCaptureArgs(args);
            var screen = await HandleSeeScreenAsync(captureArgs, ct, skipWaitStable: true, lastClickMarker: null, isFollowUpCapture: true);
            if (matched)
            {
                if (screen.Ok)
                    screen.Text = $"{statusMsg}\n---\n{screen.Text}";
                return screen;
            }

            string recoveryText = screen.Ok ? (screen.Text ?? string.Empty) : (screen.Error ?? string.Empty);
            return new IpcResponse
            {
                Ok = false,
                Error = string.IsNullOrEmpty(recoveryText) ? statusMsg : $"{statusMsg}\n---\n{recoveryText}",
                ImageBase64 = screen.ImageBase64,
                ImageMimeType = screen.ImageMimeType
            };
        }

        return matched ? OkResponse(statusMsg) : ErrorResponse(statusMsg);
    }

    private static JsonElement? BuildWaitSeeAfterCaptureArgs(JsonElement? args)
    {
        if (!args.HasValue || args.Value.ValueKind != JsonValueKind.Object)
            return null;

        var dict = new Dictionary<string, object?>();
        bool? includeImage = GetBool(args, "include_image");
        bool? annotate = GetBool(args, "annotate");
        bool? grid = GetBool(args, "grid");
        bool? includeUiTree = GetBool(args, "include_ui_tree");
        bool? ocr = GetBool(args, "ocr");
        bool? fullRes = GetBool(args, "full_resolution");

        if (includeImage.HasValue) dict["include_image"] = includeImage.Value;
        if (annotate.HasValue) dict["annotate"] = annotate.Value;
        if (grid.HasValue) dict["grid"] = grid.Value;
        if (includeUiTree.HasValue) dict["include_ui_tree"] = includeUiTree.Value;
        if (ocr.HasValue) dict["ocr"] = ocr.Value;
        if (fullRes.HasValue) dict["full_resolution"] = fullRes.Value;

        return dict.Count == 0 ? null : JsonSerializer.SerializeToElement(dict);
    }

    private async Task<(bool Matched, string Message)> WaitForConditionCoreAsync(
        string? windowTitle,
        string? processName,
        string? elementName,
        string? automationId,
        string? controlType,
        string? textQuery,
        string? nearText,
        bool visualChange,
        int timeoutMs,
        SettleBaseline? preCapturedBaseline,
        CancellationToken ct)
    {
        bool hasWindowCond = !string.IsNullOrWhiteSpace(windowTitle) || !string.IsNullOrWhiteSpace(processName);
        bool hasElementCond = !string.IsNullOrWhiteSpace(elementName) ||
                              !string.IsNullOrWhiteSpace(automationId) ||
                              !string.IsNullOrWhiteSpace(controlType);
        bool hasTextCond = !string.IsNullOrWhiteSpace(textQuery);

        if (!visualChange && !hasWindowCond && !hasElementCond && !hasTextCond)
        {
            return (false, "INVALID_WAIT_CONDITION: Specify at least one of window_title, process_name, element_name, automation_id, control_type, text, or visual_change=true.");
        }

        if (hasTextCond && !IsOcrPermitted())
        {
            return (false, "OCR_UNAVAILABLE: Windows Native OCR is disabled or unavailable; cannot satisfy text wait.");
        }

        var mon = GetCurrentMonitor();
        string desc = BuildWaitConditionDescription(windowTitle, processName, elementName, automationId, controlType, textQuery, nearText, visualChange);
        _overlay.UpdateActionStatus($"Waiting for {desc}…");

        long startMs = _clock.ElapsedMs;
        long deadlineMs = startMs + timeoutMs;

        // 1. Explicit visual-change requirement (shares the single monotonic deadline budget)
        if (visualChange)
        {
            var baseline = preCapturedBaseline ?? _inspection.CaptureSettleBaseline(mon);
            int remainingBudget = (int)Math.Max(0, deadlineMs - _clock.ElapsedMs);
            var (changed, visElapsed) = await _inspection.WaitForExplicitVisualChangeAsync(
                mon, remainingBudget, _clock, ct, baseline, SpeedProfile);

            if (!changed || _clock.ElapsedMs > deadlineMs)
            {
                return (false, $"WAIT_TIMEOUT: No visual change detected within {Math.Max(visElapsed, (int)(_clock.ElapsedMs - startMs))}ms (timeout {timeoutMs}ms waiting for {desc}).");
            }

            if (!hasWindowCond && !hasElementCond && !hasTextCond)
            {
                ct.ThrowIfCancellationRequested();
                EnsureSideEffectAuthorized(requireWrite: false);
                return (true, $"Visual update settled in {visElapsed}ms.");
            }
        }

        // 2. Semantic window / element / text constraints (evaluated jointly on the same target scope)
        int pollMs = SpeedProfile == SpeedProfile.Hyperdrive ? 60 : 90;
        using var dispScope = _inspection.ObservationBroker.SubscribeScoped(
            mon.Index,
            active => { if (active) _overlay.UpdateActionStatus($"Observing Mon {mon.Index}: {desc}"); });
        using var uiaSub = _inspection.SubscribeUiaChanges(mon);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            EnsureSideEffectAuthorized(requireWrite: false);

            if (_clock.ElapsedMs > deadlineMs)
                break;

            var (satisfied, matchMsg) = await TryEvaluateSemanticWaitOnceAsync(
                mon, windowTitle, processName, elementName, automationId, controlType,
                textQuery, nearText, hasWindowCond, hasElementCond, hasTextCond, startMs, ct);

            ct.ThrowIfCancellationRequested();
            EnsureSideEffectAuthorized(requireWrite: false);

            if (satisfied && _clock.ElapsedMs <= deadlineMs)
                return (true, matchMsg);

            long remainingMs = deadlineMs - _clock.ElapsedMs;
            if (remainingMs <= 0)
                break;

            await CoalescedChangeSubscription.WaitForAnySignalOrPollSliceAsync(
                _clock, uiaSub, dispScope, (int)Math.Min(pollMs, remainingMs), ct);
        }

        return (false, $"WAIT_TIMEOUT: Timed out after {_clock.ElapsedMs - startMs}ms waiting for {desc}.");
    }

    private static string BuildWaitConditionDescription(
        string? windowTitle,
        string? processName,
        string? elementName,
        string? automationId,
        string? controlType,
        string? textQuery,
        string? nearText,
        bool visualChange)
    {
        var parts = new List<string>(4);
        if (visualChange) parts.Add("visual change");
        if (!string.IsNullOrWhiteSpace(windowTitle)) parts.Add($"window \"{windowTitle}\"");
        else if (!string.IsNullOrWhiteSpace(processName)) parts.Add($"process \"{processName}\"");
        if (!string.IsNullOrWhiteSpace(elementName)) parts.Add($"element \"{elementName}\"");
        else if (!string.IsNullOrWhiteSpace(automationId)) parts.Add($"automation_id \"{automationId}\"");
        else if (!string.IsNullOrWhiteSpace(controlType)) parts.Add($"control_type \"{controlType}\"");
        if (!string.IsNullOrWhiteSpace(textQuery)) parts.Add($"text \"{textQuery}\"");
        if (!string.IsNullOrWhiteSpace(nearText)) parts.Add($"near \"{nearText}\"");
        return parts.Count > 0 ? string.Join(" + ", parts) : "UI condition";
    }

    private async Task<(bool Satisfied, string Message)> TryEvaluateSemanticWaitOnceAsync(
        MonitorInfoDto framedMon,
        string? windowTitle,
        string? processName,
        string? elementName,
        string? automationId,
        string? controlType,
        string? textQuery,
        string? nearText,
        bool hasWindowCond,
        bool hasElementCond,
        bool hasTextCond,
        long startMs,
        CancellationToken ct)
    {
        List<WindowInfoDto> matchedWindows = new();
        if (hasWindowCond)
        {
            matchedWindows = _inspection.ListWindows()
                .Where(w =>
                    !w.IsMinimized &&
                    TargetResolutionEngine.WindowTitleMatchesExpected(w.Title, windowTitle) &&
                    TargetResolutionEngine.ProcessNameMatchesExpected(w.ProcessName, processName))
                .OrderBy(w => w.MonitorIndex == framedMon.Index ? 0 : 1)
                .ThenByDescending(w => w.IsForeground)
                .ThenBy(w => w.ZOrder)
                .ToList();

            if (matchedWindows.Count == 0)
                return (false, string.Empty);

            if (!hasElementCond && !hasTextCond)
            {
                var w = matchedWindows[0];
                if (RestrictToFramedMonitor && w.MonitorIndex != framedMon.Index)
                    return (false, string.Empty);

                return (true, $"Window \"{w.Title}\" ({w.ProcessName}) matched on Monitor {w.MonitorIndex} in {_clock.ElapsedMs - startMs}ms.");
            }
        }

        List<MonitorInfoDto> monitorsToInspect;
        if (!hasWindowCond || RestrictToFramedMonitor)
        {
            if (hasWindowCond && !matchedWindows.Any(w => w.MonitorIndex == framedMon.Index))
                return (false, string.Empty);
            monitorsToInspect = new List<MonitorInfoDto> { framedMon };
        }
        else
        {
            monitorsToInspect = matchedWindows
                .Select(w => w.MonitorIndex)
                .Distinct()
                .Select(idx => _monitors.GetMonitorByIndex(idx))
                .ToList();
        }

        foreach (var inspectMon in monitorsToInspect)
        {
            bool needUi = hasElementCond || !string.IsNullOrWhiteSpace(nearText);
            ScreenCaptureResult? ui = needUi
                ? _inspection.CaptureUiOnly(inspectMon, 1280, SpeedProfile, startingElementId: 1)
                : null;

            bool needOcr = hasTextCond;
            if (!needOcr && !string.IsNullOrWhiteSpace(nearText) && IsOcrPermitted())
            {
                var uiaAnchors = CollectScopedAnchors(ui?.Elements ?? (IReadOnlyList<UiElementInfo>)Array.Empty<UiElementInfo>(), Array.Empty<OcrLineInfo>(), nearText!, null, null);
                needOcr = uiaAnchors.Count == 0;
            }

            List<OcrLineInfo> ocrLines = new();
            bool ocrCanCache = false;
            if (needOcr)
            {
                var delta = _inspection.ObservationBroker.ReadChangesSince(inspectMon, _lastBrokerObservedGen);
                if (delta.HasChanges) _lastBrokerObservedGen = delta.LatestGeneration;

                Func<IReadOnlyList<OcrLineInfo>, bool>? roiAccept = null;
                if (hasTextCond && !string.IsNullOrWhiteSpace(textQuery))
                {
                    string q = textQuery!;
                    roiAccept = lines => TargetResolutionEngine.FindStrictOcrMatches(lines, q).Count > 0;
                }

                var ocrRes = await _inspection.CaptureOcrRegionOrFullAsync(inspectMon, delta.UnionDirtyRect, roiAccept, ct);
                if (ocrRes.Completeness is OcrCompleteness.Failed or OcrCompleteness.Unavailable)
                {
                    if (hasTextCond)
                        continue;
                }
                else
                {
                    ocrLines = ocrRes.Lines;
                    ocrCanCache = ocrRes.Completeness is OcrCompleteness.Complete or OcrCompleteness.Partial;
                }
            }

            var scopes = new List<(long? Handle, Win32.RECT? Bounds, WindowInfoDto? Win)>();
            if (hasWindowCond)
            {
                foreach (var w in matchedWindows.Where(x => x.MonitorIndex == inspectMon.Index))
                {
                    scopes.Add((w.Handle, ToWindowRect(w), w));
                }
            }
            else if (hasElementCond && hasTextCond && ui != null && ui.Windows.Any(w => !w.IsMinimized))
            {
                foreach (var w in ui.Windows.Where(x => !x.IsMinimized))
                {
                    scopes.Add((w.Handle, ToWindowRect(w), w));
                }
            }
            else
            {
                scopes.Add((null, null, null));
            }

            foreach (var scope in scopes)
            {
                (int ScreenX, int ScreenY, int ScreenW, int ScreenH)? uniqueAnchor = null;
                if (!string.IsNullOrWhiteSpace(nearText))
                {
                    var uiaForAnchor = (IReadOnlyList<UiElementInfo>)(ui?.Elements ?? new List<UiElementInfo>());
                    var anchors = CollectScopedAnchors(uiaForAnchor, ocrLines, nearText, scope.Handle, scope.Bounds);
                    if (anchors.Count != 1)
                        continue;
                    uniqueAnchor = anchors[0];
                }

                UiElementInfo? matchedEl = null;
                if (hasElementCond)
                {
                    var elMatches = TargetResolutionEngine.FindStrictUiaMatches(
                        ui!.Elements,
                        elementName,
                        automationId,
                        controlType,
                        requiredWindowHandle: scope.Handle,
                        windowBounds: scope.Bounds,
                        matchElementValue: true);

                    if (uniqueAnchor.HasValue)
                    {
                        elMatches = TargetResolutionEngine.FilterByAnchorRowOrContainer(
                            elMatches,
                            uniqueAnchor.Value,
                            e => (e.CenterScreenX, e.CenterScreenY, e.ScreenH));
                    }

                    if (elMatches.Count == 0)
                        continue;

                    matchedEl = elMatches[0];
                }

                OcrPhraseSpan? matchedPhrase = null;
                if (hasTextCond)
                {
                    var txtMatches = TargetResolutionEngine.FindStrictOcrMatches(
                        ocrLines,
                        textQuery!,
                        windowBounds: scope.Bounds);

                    if (uniqueAnchor.HasValue)
                    {
                        txtMatches = TargetResolutionEngine.FilterByAnchorRowOrContainer(
                            txtMatches,
                            uniqueAnchor.Value,
                            m => (m.CenterScreenX, m.CenterScreenY, m.ScreenH));
                    }

                    if (txtMatches.Count == 0)
                        continue;

                    matchedPhrase = txtMatches[0];
                }

                // All specified constraints hold on the same target scope!
                if (ui != null && inspectMon.Index == framedMon.Index)
                {
                    int nextId = ReserveStartingElementId();
                    foreach (var el in ui.Elements)
                        el.Id = nextId++;
                    RegisterUiSnapshotGeneration(ui, inspectMon);
                }

                if (needOcr && ocrCanCache && inspectMon.Index == framedMon.Index)
                {
                    _lastOcrLines = ocrLines;
                    _lastOcrMonitorIndex = inspectMon.Index;
                    _lastOcrCaptureMs = _clock.ElapsedMs;
                }

                long elapsed = _clock.ElapsedMs - startMs;
                var summaryParts = new List<string>(3);
                if (scope.Win != null && hasWindowCond)
                    summaryParts.Add($"Window \"{scope.Win.Title}\" ({scope.Win.ProcessName})");
                if (matchedEl != null)
                    summaryParts.Add($"Element [{matchedEl.Id}] {matchedEl.ControlType} \"{(!string.IsNullOrEmpty(matchedEl.Name) ? matchedEl.Name : matchedEl.Value)}\"");
                if (matchedPhrase != null)
                    summaryParts.Add($"Text \"{matchedPhrase.Text}\"");

                return (true, $"{string.Join(" + ", summaryParts)} matched on Monitor {inspectMon.Index} in {elapsed}ms.");
            }
        }

        return (false, string.Empty);
    }

    private static Win32.RECT ToWindowRect(WindowInfoDto w) => new()
    {
        Left = w.X,
        Top = w.Y,
        Right = w.X + w.Width,
        Bottom = w.Y + w.Height
    };

    private static bool IsExcludedTargetUiaAnchor(UiElementInfo candidate, UiElementInfo excludeTarget)
    {
        if (ReferenceEquals(candidate, excludeTarget))
            return true;

        if (!string.IsNullOrWhiteSpace(excludeTarget.RuntimeId) &&
            string.Equals(candidate.RuntimeId, excludeTarget.RuntimeId, StringComparison.Ordinal))
            return true;

        bool sameWindow = excludeTarget.WindowHandle == 0 ||
                          candidate.WindowHandle == 0 ||
                          candidate.WindowHandle == excludeTarget.WindowHandle;
        if (!sameWindow)
            return false;

        int ix = Math.Max(0, Math.Min(candidate.ScreenX + candidate.ScreenW, excludeTarget.ScreenX + excludeTarget.ScreenW + 4) -
                             Math.Max(candidate.ScreenX, excludeTarget.ScreenX - 4));
        int iy = Math.Max(0, Math.Min(candidate.ScreenY + candidate.ScreenH, excludeTarget.ScreenY + excludeTarget.ScreenH + 4) -
                             Math.Max(candidate.ScreenY, excludeTarget.ScreenY - 4));
        bool overlaps = ix > 0 && iy > 0;

        // Exclude the target control itself (including an identical-signature replacement at overlapping bounds)
        if (overlaps && ElementsHaveCompatibleIdentity(excludeTarget, candidate))
            return true;

        // Exclude inner sub-labels contained inside the target control's own bounds (while keeping outer row/ListItem containers!)
        bool containedInsideTarget =
            candidate.ScreenX >= excludeTarget.ScreenX - 4 &&
            candidate.ScreenY >= excludeTarget.ScreenY - 4 &&
            candidate.ScreenX + candidate.ScreenW <= excludeTarget.ScreenX + excludeTarget.ScreenW + 4 &&
            candidate.ScreenY + candidate.ScreenH <= excludeTarget.ScreenY + excludeTarget.ScreenH + 4;
        return containedInsideTarget;
    }

    private static bool IsExcludedTargetOcrAnchor(OcrPhraseSpan ph, UiElementInfo excludeTarget)
    {
        int tLeft = excludeTarget.ScreenX - 4;
        int tTop = excludeTarget.ScreenY - 4;
        int tRight = excludeTarget.ScreenX + excludeTarget.ScreenW + 4;
        int tBottom = excludeTarget.ScreenY + excludeTarget.ScreenH + 4;

        bool centerInside = ph.CenterScreenX >= tLeft && ph.CenterScreenX <= tRight &&
                            ph.CenterScreenY >= tTop && ph.CenterScreenY <= tBottom;
        if (centerInside)
            return true;

        int ix = Math.Max(0, Math.Min(ph.ScreenX + ph.ScreenW, tRight) - Math.Max(ph.ScreenX, tLeft));
        int iy = Math.Max(0, Math.Min(ph.ScreenY + ph.ScreenH, tBottom) - Math.Max(ph.ScreenY, tTop));
        long interArea = (long)ix * iy;
        long phArea = Math.Max(1L, (long)ph.ScreenW * ph.ScreenH);
        return interArea * 2 >= phArea;
    }

    private static bool AnchorMatchesPreDispatch(AnchorEvidence pre, AnchorEvidence live)
    {
        if (!string.Equals(pre.Source, live.Source, StringComparison.Ordinal))
            return false;

        if (pre.WindowHandle != 0 && live.WindowHandle != 0 && pre.WindowHandle != live.WindowHandle)
            return false;

        if (string.Equals(pre.Source, "UIA", StringComparison.Ordinal))
        {
            if (!string.Equals(pre.ControlType, live.ControlType, StringComparison.OrdinalIgnoreCase))
                return false;
            if (TargetResolutionEngine.NormalizeSemanticLabel(pre.Name) != TargetResolutionEngine.NormalizeSemanticLabel(live.Name))
                return false;
            if (TargetResolutionEngine.NormalizeSemanticLabel(pre.AutomationId) != TargetResolutionEngine.NormalizeSemanticLabel(live.AutomationId))
                return false;
            if (!string.IsNullOrWhiteSpace(pre.RuntimeId) || !string.IsNullOrWhiteSpace(live.RuntimeId))
            {
                if (!string.Equals(pre.RuntimeId, live.RuntimeId, StringComparison.Ordinal))
                    return false;
            }
        }

        return Math.Abs(live.ScreenX - pre.ScreenX) <= 16 &&
               Math.Abs(live.ScreenY - pre.ScreenY) <= 16;
    }

    private static List<AnchorEvidence> CollectScopedAnchorEvidence(
        IReadOnlyList<UiElementInfo> uia,
        IReadOnlyList<OcrLineInfo> ocr,
        string nearText,
        long? requiredHandle,
        Win32.RECT? bounds,
        UiElementInfo? excludeTarget = null)
    {
        var raw = new List<AnchorEvidence>();

        foreach (var el in TargetResolutionEngine.FindStrictUiaMatches(uia, nearText, null, null, requiredHandle, bounds, matchElementValue: true))
        {
            if (excludeTarget != null && IsExcludedTargetUiaAnchor(el, excludeTarget))
                continue;

            raw.Add(new AnchorEvidence(
                Source: "UIA",
                QueryText: nearText,
                WindowHandle: el.WindowHandle != 0 ? el.WindowHandle : (requiredHandle ?? 0),
                ScreenX: el.ScreenX,
                ScreenY: el.ScreenY,
                ScreenW: el.ScreenW,
                ScreenH: el.ScreenH,
                ControlType: el.ControlType,
                Name: el.Name,
                AutomationId: el.AutomationId,
                RuntimeId: el.RuntimeId));
        }

        foreach (var ph in TargetResolutionEngine.FindStrictOcrMatches(ocr, nearText, bounds))
        {
            if (excludeTarget != null && IsExcludedTargetOcrAnchor(ph, excludeTarget))
                continue;

            raw.Add(new AnchorEvidence(
                Source: "OCR",
                QueryText: nearText,
                WindowHandle: requiredHandle ?? 0,
                ScreenX: ph.ScreenX,
                ScreenY: ph.ScreenY,
                ScreenW: ph.ScreenW,
                ScreenH: ph.ScreenH,
                Name: ph.Text));
        }

        // Deduplicate same-spot anchors, preferring UIA over OCR when both cover the same label
        var deduped = new List<AnchorEvidence>();
        foreach (var item in raw.OrderBy(r => r.Source == "UIA" ? 0 : 1).ThenBy(r => r.ScreenY).ThenBy(r => r.ScreenX))
        {
            bool sameSpot = deduped.Any(d =>
                Math.Abs(d.CenterScreenX - item.CenterScreenX) <= 64 &&
                Math.Abs(d.CenterScreenY - item.CenterScreenY) <= 24);
            if (!sameSpot)
                deduped.Add(item);
        }

        return deduped;
    }

    private static List<(int ScreenX, int ScreenY, int ScreenW, int ScreenH)> CollectScopedAnchors(
        IReadOnlyList<UiElementInfo> uia,
        IReadOnlyList<OcrLineInfo> ocr,
        string nearText,
        long? requiredHandle,
        Win32.RECT? bounds,
        UiElementInfo? excludeTarget = null) =>
        CollectScopedAnchorEvidence(uia, ocr, nearText, requiredHandle, bounds, excludeTarget)
            .Select(a => a.Rect)
            .ToList();

    private static AnchorEvidence? ResolveUniqueIndependentAnchor(
        IReadOnlyList<UiElementInfo> uia,
        IReadOnlyList<OcrLineInfo> ocr,
        string nearText,
        long ownerHandle,
        Win32.RECT? ownerBounds,
        UiElementInfo targetEl)
    {
        long? reqHandle = ownerHandle != 0 ? ownerHandle : null;
        var anchors = CollectScopedAnchorEvidence(uia, ocr, nearText, reqHandle, ownerBounds, excludeTarget: targetEl);
        if (anchors.Count != 1)
            return null;

        var aligned = TargetResolutionEngine.FilterByAnchorRowOrContainer(
            new[] { targetEl },
            anchors[0].Rect,
            e => (e.CenterScreenX, e.CenterScreenY, e.ScreenH));
        return aligned.Count == 1 ? anchors[0] : null;
    }

    private async Task<AnchorEvidence?> CapturePreDispatchAnchorFromSnapshotAsync(
        MonitorInfoDto mon,
        ScreenCaptureResult? reusableUi,
        ResolvedTargetIdentity identity,
        string anchorQuery,
        bool? explicitOcr,
        CancellationToken ct)
    {
        var ui = (reusableUi != null && reusableUi.Monitor.Index == mon.Index)
            ? reusableUi
            : _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
        long ownerHandle = identity.OwningWindowHandle != 0
            ? identity.OwningWindowHandle
            : (ui.ForegroundWindow?.Handle ?? 0);
        var ownerBounds = ResolveWindowRect(ui, ownerHandle) ?? identity.OwningWindowBounds;

        // UIA first (zero extra OCR when row label is exposed via UIA)
        var uiaOnly = ResolveUniqueIndependentAnchor(ui.Elements, Array.Empty<OcrLineInfo>(), anchorQuery, ownerHandle, ownerBounds, identity.Element);
        if (uiaOnly != null)
            return uiaOnly;

        if (!IsOcrPermitted(explicitOcr))
            return null;

        // Fall back to OCR only when UIA did not contain the independent row anchor and OCR is permitted
        var (lines, _, _, completeness) = await _inspection.CaptureOcrOnlyAsync(mon, ct);
        if (completeness != OcrCompleteness.Complete)
            return null;

        _lastOcrLines = lines;
        _lastOcrMonitorIndex = mon.Index;
        _lastOcrCaptureMs = _clock.ElapsedMs;
        return ResolveUniqueIndependentAnchor(ui.Elements, lines, anchorQuery, ownerHandle, ownerBounds, identity.Element);
    }

    private static bool IsToggleOrSelectionControl(UiElementInfo? el)
    {
        if (el == null) return false;
        if (!string.IsNullOrWhiteSpace(el.ToggleState) || el.IsSelected.HasValue)
            return true;
        return el.ControlType.Equals("CheckBox", StringComparison.OrdinalIgnoreCase) ||
               el.ControlType.Equals("RadioButton", StringComparison.OrdinalIgnoreCase) ||
               el.ControlType.Equals("ToggleButton", StringComparison.OrdinalIgnoreCase) ||
               el.ControlType.Equals("TabItem", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasControlStateExpectation(JsonElement exp) =>
        GetBool(exp, "checked").HasValue ||
        !string.IsNullOrWhiteSpace(GetString(exp, "toggle_state")) ||
        GetBool(exp, "selected").HasValue ||
        GetBool(exp, "expanded").HasValue ||
        !string.IsNullOrWhiteSpace(GetString(exp, "expand_state")) ||
        HasExplicitProperty(exp, "value") ||
        !string.IsNullOrWhiteSpace(GetString(exp, "value_contains"));

    private async Task<IpcResponse> HandleSeeScreenAsync(
        JsonElement? args,
        CancellationToken ct,
        bool skipWaitStable = false,
        (int ScreenX, int ScreenY)? lastClickMarker = null,
        bool isFollowUpCapture = false,
        (ScreenCaptureResult? PreUi, IReadOnlyList<OcrLineInfo> PreOcr)? followUpChangesOnlyBaseline = null)
    {
        EnsureSideEffectAuthorized(requireWrite: false);

        bool allMonitors = !isFollowUpCapture && (GetBool(args, "all_monitors") ?? false);
        int? requestedMon = isFollowUpCapture ? null : GetInt(args, "monitor_index");
        string? autoWindowTitle = isFollowUpCapture ? null : GetString(args, "window_title");
        string? autoProcessName = isFollowUpCapture ? null : GetString(args, "process_name");
        bool focusMatchedWindow = !isFollowUpCapture && (GetBool(args, "focus_window") ?? true);

        // 1-turn smart monitor auto-targeting when the agent names a window/process!
        if (!allMonitors && (!string.IsNullOrWhiteSpace(autoWindowTitle) || !string.IsNullOrWhiteSpace(autoProcessName)))
        {
            var matchedWin = FindMatchingWindowStrict(autoWindowTitle, autoProcessName);
            if (matchedWin == null)
            {
                return ErrorResponse(
                    $"WINDOW_NOT_FOUND: No open window matched window_title='{autoWindowTitle}' process_name='{autoProcessName}'.");
            }

            if (ReadOnlyObserverMode)
            {
                // P3.4: Never focus, restore, or move windows during Read-Only Observer Mode!
                if (matchedWin.IsMinimized)
                {
                    return ErrorResponse(
                        $"READ_ONLY_OBSERVER_MODE: Window \"{matchedWin.Title}\" ({matchedWin.ProcessName}) is minimized and cannot be restored during Read-Only Observer Mode.");
                }
                requestedMon = matchedWin.MonitorIndex;
            }
            else
            {
                if (focusMatchedWindow)
                {
                    EnsureSideEffectAuthorized(requireWrite: false);
                    if (ReadOnlyObserverMode)
                        return ObserverBlockedResponse();

                    _inspection.FocusWindow(matchedWin.Handle);
                    await _clock.DelayAsync(SpeedProfile == SpeedProfile.Hyperdrive ? 30 : 55, ct);
                }
                // If window was minimized, re-read its restored monitor instead of defaulting to Primary!
                requestedMon = matchedWin.IsMinimized
                    ? (_inspection.GetWindowMonitorIndex(matchedWin.Handle) ?? matchedWin.MonitorIndex)
                    : matchedWin.MonitorIndex;
            }
        }

        bool includeImage = GetBool(args, "include_image") ?? true;

        if (allMonitors)
        {
            var monitors = ListMonitors();
            if (monitors.Count > 1)
            {
                if (!_isAllMonitorsLit)
                {
                    _isAllMonitorsLit = true;
                    _overlay.ActivateAllMonitorsScanning(monitors, _selectedMonitorIndex, readOnlyObserver: ReadOnlyObserverMode);
                }

                // P6.4: Respect include_image: false even on multi-monitor overviews (zero pixel capture, zero disk writes)!
                if (!includeImage)
                {
                    var swFast = Stopwatch.StartNew();
                    var allWins = _inspection.ListWindows();
                    swFast.Stop();

                    var sbNoImg = new StringBuilder();
                    sbNoImg.AppendLine($"All-Monitors Overview (text-only, no image encoded): {monitors.Count} displays scanned in {swFast.ElapsedMilliseconds}ms");
                    sbNoImg.AppendLine("Displays & open windows:");
                    foreach (var m in monitors)
                    {
                        string tag = m.IsSelected ? " [CURRENTLY FRAMED]" : "";
                        sbNoImg.AppendLine($"  Monitor {m.Index}: {m.Label}{tag}");
                        var mWins = allWins.Where(w => w.MonitorIndex == m.Index && !w.IsMinimized).Take(8).ToList();
                        if (mWins.Count == 0)
                        {
                            sbNoImg.AppendLine("    (desktop / no visible app windows)");
                        }
                        else
                        {
                            foreach (var w in mWins)
                            {
                                string fg = w.IsForeground ? " [FOREGROUND]" : "";
                                string elev = (w.IsElevated && !Win32.CurrentProcessIsElevated) ? " [ADMIN/UIPI]" : "";
                                sbNoImg.AppendLine($"    - \"{w.Title}\" ({w.ProcessName}){fg}{elev}");
                            }
                        }
                    }
                    sbNoImg.AppendLine("Next step: Call desktop_see_screen(monitor_index=N) (or pass window_title/process_name directly) to focus & interact.");

                    return OkResponse(sbNoImg.ToString().TrimEnd());
                }

                var swAll = Stopwatch.StartNew();

                bool tempHideAll = !_overlay.IsAllExcludedFromCapture;
                if (tempHideAll)
                {
                    _overlay.DeactivateAll();
                    await _clock.DelayAsync(25, ct);
                }

                (string ImageBase64, string SavedPath, int Width, int Height, List<WindowInfoDto> AllWindows) overview;
                try
                {
                    overview = await Task.Run(() => _inspection.CaptureAllMonitorsOverview(monitors, SpeedProfile), ct);
                }
                finally
                {
                    if (tempHideAll && State == SessionState.Active)
                        _overlay.ActivateAllMonitorsScanning(monitors, _selectedMonitorIndex, readOnlyObserver: ReadOnlyObserverMode);
                }
                swAll.Stop();

                Log("SEE", $"Captured ALL {monitors.Count} monitors ({overview.Width}×{overview.Height}) in {swAll.ElapsedMilliseconds}ms");

                var sb = new StringBuilder();
                sb.AppendLine($"All-Monitors Overview: {monitors.Count} displays captured in {swAll.ElapsedMilliseconds}ms (image: {overview.Width}x{overview.Height})");
                sb.AppendLine($"Saved overview path: {overview.SavedPath}");
                sb.AppendLine("Displays & open windows:");
                foreach (var m in monitors)
                {
                    string tag = m.IsSelected ? " [CURRENTLY FRAMED]" : "";
                    sb.AppendLine($"  Monitor {m.Index}: {m.Label}{tag}");
                    var mWins = overview.AllWindows.Where(w => w.MonitorIndex == m.Index && !w.IsMinimized).Take(8).ToList();
                    if (mWins.Count == 0)
                    {
                        sb.AppendLine("    (desktop / no visible app windows)");
                    }
                    else
                    {
                        foreach (var w in mWins)
                        {
                            string fg = w.IsForeground ? " [FOREGROUND]" : "";
                            string elev = (w.IsElevated && !Win32.CurrentProcessIsElevated) ? " [ADMIN/UIPI]" : "";
                            sb.AppendLine($"    - \"{w.Title}\" ({w.ProcessName}){fg}{elev}");
                        }
                    }
                }
                sb.AppendLine("Next step: Call desktop_see_screen(monitor_index=N) (or pass window_title/process_name directly) to focus & interact.");

                return new IpcResponse
                {
                    Ok = true,
                    Text = sb.ToString().TrimEnd(),
                    ImageBase64 = overview.ImageBase64,
                    ImageMimeType = "image/jpeg"
                };
            }
        }

        if (requestedMon.HasValue && requestedMon.Value >= 1)
        {
            if (requestedMon.Value != _selectedMonitorIndex && !ReadOnlyObserverMode)
            {
                SetTargetMonitor(requestedMon.Value);
            }
            else if (_isAllMonitorsLit && !ReadOnlyObserverMode)
            {
                _isAllMonitorsLit = false;
                _overlay.ActivateSingleMonitor(GetCurrentMonitor(), "Reading screen…", readOnlyObserver: ReadOnlyObserverMode);
            }
        }
        else if (_isAllMonitorsLit)
        {
            _isAllMonitorsLit = false;
            _overlay.ActivateSingleMonitor(GetCurrentMonitor(), "Reading screen…", readOnlyObserver: ReadOnlyObserverMode);
        }

        MonitorInfoDto? overrideObserveMon = (ReadOnlyObserverMode && requestedMon.HasValue && requestedMon.Value >= 1)
            ? _monitors.GetMonitorByIndex(requestedMon.Value)
            : null;

        bool? annotate = GetBool(args, "annotate");
        bool includeUiTree = GetBool(args, "include_ui_tree") ?? true;
        bool fullRes = GetBool(args, "full_resolution") ?? false;
        bool? showGrid = GetBool(args, "grid");
        bool? runOcr = GetBool(args, "ocr");

        int? rx = null, ry = null, rw = null, rh = null;
        if (args.HasValue && args.Value.ValueKind == JsonValueKind.Object &&
            args.Value.TryGetProperty("region", out var reg) && reg.ValueKind == JsonValueKind.Object)
        {
            rx = GetInt(reg, "x");
            ry = GetInt(reg, "y");
            rw = GetInt(reg, "width");
            rh = GetInt(reg, "height");
        }

        var mon = overrideObserveMon ?? GetCurrentMonitor();
        ct.ThrowIfCancellationRequested();

        if (!skipWaitStable && GetBool(args, "wait_stable") == true)
        {
            int maxWait = Math.Clamp(GetInt(args, "wait_stable_ms") ?? (SpeedProfile == SpeedProfile.Hyperdrive ? 800 : 1400), 200, 6000);
            await _inspection.WaitForVisualStabilityAsync(mon, SpeedProfile == SpeedProfile.Hyperdrive ? 25 : 60, maxWait, ct, baseline: null, SpeedProfile);
        }

        bool tempHide = includeImage && !_overlay.IsAllExcludedFromCapture;
        if (tempHide)
        {
            _overlay.DeactivateAll();
            await _clock.DelayAsync(25, ct);
        }

        int startId = ReserveStartingElementId();
        var sw = Stopwatch.StartNew();
        ScreenCaptureResult cap;
        try
        {
            cap = await _inspection.CaptureMonitorAsync(
                mon,
                annotate: annotate,
                includeUiTree: includeUiTree,
                includeImage: includeImage,
                fullResolution: fullRes,
                profile: SpeedProfile,
                showGrid: showGrid,
                runOcr: runOcr ?? _activeBatchOcrOverride,
                enableAutoOcr: EnableNativeOcr,
                regionX: rx, regionY: ry, regionW: rw, regionH: rh,
                previousImageCapture: IsLastImageValidForCurrentScope(mon) ? _lastImageCapture : null,
                lastClickMarker: lastClickMarker,
                startingElementId: startId,
                ct: ct);
        }
        finally
        {
            if (tempHide && State == SessionState.Active)
            {
                _overlay.ActivateSingleMonitor(mon, "Screen captured", readOnlyObserver: ReadOnlyObserverMode);
            }
        }
        sw.Stop();

        bool changesOnly = followUpChangesOnlyBaseline.HasValue || (!isFollowUpCapture && (GetBool(args, "changes_only") ?? false));
        var priorBaseline = _changesBaseline;

        if (includeImage)
            RegisterImageCapture(cap, mon, registerUiIds: includeUiTree);
        else if (includeUiTree)
            RegisterUiSnapshotGeneration(cap, mon);
        else
            InvalidateActiveGeneration(clearImageTransform: false);

        if (cap.OcrRan && cap.OcrCompleteness == OcrCompleteness.Complete)
        {
            _lastOcrLines = cap.OcrLines;
            _lastOcrMonitorIndex = mon.Index;
            _lastOcrCaptureMs = _clock.ElapsedMs;
        }

        var curGeom = (mon.X, mon.Y, mon.Width, mon.Height);
        if (includeUiTree && !cap.IsCropped)
        {
            _changesBaseline = new ScopedChangesBaseline(
                _currentSessionId,
                mon.Index,
                curGeom,
                cap.ForegroundWindow?.Handle ?? 0,
                cap,
                cap.OcrRan ? cap.OcrLines : new List<OcrLineInfo>());
        }

        Log("SEE",
            $"Captured Mon {mon.Index} ({(includeImage ? $"{cap.ImageWidth}×{cap.ImageHeight}, " : "text-only, ")}{cap.CaptureBackend} {cap.CaptureMs}ms, " +
            $"{cap.UiaBackend} {cap.UiaMs}ms/{cap.Elements.Count} el" +
            $"{(cap.OcrRan ? $", OCR {cap.OcrMs}ms/{cap.OcrLines.Count} ln" : "")}) in {sw.ElapsedMilliseconds}ms");

        string formattedText;
        if (followUpChangesOnlyBaseline.HasValue)
        {
            var (preUi, preOcr) = followUpChangesOnlyBaseline.Value;
            bool validFollowUpBaseline = preUi != null && preUi.Monitor.Index == mon.Index && !cap.IsCropped && includeUiTree;
            formattedText = validFollowUpBaseline
                ? FormatChangesOnlyDiff(cap, cap.OcrRan ? cap.OcrLines : Array.Empty<OcrLineInfo>(), preUi!, preOcr, includeImage, sw.ElapsedMilliseconds)
                : FormatCompactFreshSnapshot(cap, includeUiTree, includeImage, sw.ElapsedMilliseconds,
                    "monitor or baseline scope changed, returning fresh compact baseline");
        }
        else if (changesOnly)
        {
            bool validBaseline = priorBaseline != null &&
                                 priorBaseline.SessionId == _currentSessionId &&
                                 priorBaseline.MonitorIndex == mon.Index &&
                                 priorBaseline.Geometry == curGeom &&
                                 !cap.IsCropped &&
                                 includeUiTree;
            formattedText = validBaseline
                ? FormatChangesOnlyDiff(cap, cap.OcrRan ? cap.OcrLines : new List<OcrLineInfo>(), priorBaseline!.Ui, priorBaseline.Ocr, includeImage, sw.ElapsedMilliseconds)
                : FormatCompactFreshSnapshot(cap, includeUiTree, includeImage, sw.ElapsedMilliseconds,
                    cap.IsCropped ? "region crop requested, returning fresh compact baseline" : "no valid scoped baseline on this monitor, returning fresh compact baseline");
        }
        else
        {
            formattedText = FormatScreenMetadata(cap, includeUiTree, includeImageInfo: includeImage, sw.ElapsedMilliseconds);
        }

        return new IpcResponse
        {
            Ok = true,
            Text = formattedText,
            ImageBase64 = includeImage ? cap.ImageBase64 : null,
            ImageMimeType = includeImage ? cap.ImageMimeType : null
        };
    }

    private static string FormatScreenMetadata(ScreenCaptureResult cap, bool includeUiTree, bool includeImageInfo, long elapsedMs)
    {
        var sb = new StringBuilder();
        string timing = includeImageInfo
            ? $"{elapsedMs}ms [{cap.CaptureBackend} {cap.CaptureMs}ms | {cap.UiaBackend} {cap.UiaMs}ms{(cap.OcrRan ? $" | OCR {cap.OcrMs}ms" : "")}]"
            : $"{elapsedMs}ms [{cap.UiaBackend} {cap.UiaMs}ms{(cap.OcrRan ? $" | OCR {cap.OcrMs}ms" : "")}]";
        sb.AppendLine($"Monitor: {cap.Monitor.Label} (captured in {timing})");

        if (!string.IsNullOrEmpty(cap.ElevatedForegroundWarning))
        {
            sb.AppendLine($"WARNING: {cap.ElevatedForegroundWarning}");
        }

        if (includeImageInfo)
        {
            string gridNote = cap.GridOverlayDrawn ? $" | {cap.GridSpacingPx}px dual-contrast ruler grid: ON" : "";
            string cropNote = cap.IsCropped ? " | [ZOOMED REGION CROP]" : "";
            sb.AppendLine($"Screenshot image size: {cap.ImageWidth}x{cap.ImageHeight} (pass x in 0..{cap.ImageWidth}, y in 0..{cap.ImageHeight}, normalized 0..1000, element_id, element_name, or text){gridNote}{cropNote}");
            if (cap.LastClickImageX.HasValue && cap.LastClickImageY.HasValue)
            {
                sb.AppendLine($"Last click marker (magenta crosshair in image only): @({cap.LastClickImageX.Value},{cap.LastClickImageY.Value})");
            }
            sb.AppendLine($"Saved screenshot path: {cap.SavedPath}");
        }
        else
        {
            sb.AppendLine($"Text/UI-only scan (no image encoded). Interact directly via element_id, element_name, or OCR text=\"...\" (add near_text=\"...\" for repeated labels).");
        }

        if (cap.ForegroundWindow != null)
        {
            string elevTag = (cap.ForegroundWindow.IsElevated && !Win32.CurrentProcessIsElevated) ? " [ADMIN/UIPI]" : "";
            sb.AppendLine($"Active window on monitor: \"{cap.ForegroundWindow.Title}\" ({cap.ForegroundWindow.ProcessName}){elevTag}");
        }

        if (cap.Windows.Count > 0)
        {
            sb.AppendLine("Open windows on this monitor:");
            foreach (var w in cap.Windows.Take(10))
            {
                string fgTag = w.IsForeground ? " [FOREGROUND]" : "";
                string stateTag = w.IsMinimized ? " [minimized]" : w.IsMaximized ? " [maximized]" : "";
                string elevTag = (w.IsElevated && !Win32.CurrentProcessIsElevated) ? " [ADMIN/UIPI]" : "";
                sb.AppendLine($"  - \"{w.Title}\" ({w.ProcessName}){fgTag}{stateTag}{elevTag}");
            }
        }

        if (includeUiTree)
        {
            if (cap.Elements.Count > 0)
            {
                sb.AppendLine($"Interactive UI elements ({cap.Elements.Count}):");
                foreach (var el in cap.Elements)
                {
                    string namePart = !string.IsNullOrEmpty(el.Name) ? $" \"{el.Name}\"" : "";
                    string valPart = !string.IsNullOrEmpty(el.Value) ? $" value=\"{el.Value}\"" : "";
                    string aidPart = !string.IsNullOrEmpty(el.AutomationId) && !string.Equals(el.AutomationId, el.Name, StringComparison.OrdinalIgnoreCase)
                        ? $" aid={el.AutomationId}"
                        : "";
                    string statePart = FormatElementStates(el);
                    sb.AppendLine($"  [{el.Id}] {el.ControlType}{namePart}{valPart}{statePart}{aidPart} @({el.CenterImageX},{el.CenterImageY})");
                }
            }
            else
            {
                sb.AppendLine("Interactive UI elements: (none exposed via UIA; use OCR text=\"...\" or visual grid coordinates x, y)");
            }
        }

        if (cap.OcrRan && cap.OcrLines.Count > 0)
        {
            // Deduplicate OCR lines that exactly duplicate a named UIA element at the same position,
            // keeping 100% of custom-drawn controls, headings, settings labels, and elevated modal dialogs!
            var uniqueOcr = FilterRedundantOcrLines(cap.OcrLines, cap.Elements);
            int maxLines = cap.Elements.Count < 10 ? 90 : 75;
            string dedupNote = uniqueOcr.Count < cap.OcrLines.Count
                ? $"{uniqueOcr.Count} unique of {cap.OcrLines.Count} lines"
                : $"{cap.OcrLines.Count} lines";
            sb.AppendLine($"OCR visible text ({dedupNote}, ALL clickable via text=\"...\" + optional near_text=\"...\"):");
            foreach (var line in uniqueOcr.Take(maxLines))
            {
                string txt = line.Text.Length > 100 ? line.Text[..100] + "…" : line.Text;
                sb.AppendLine($"  \"{txt}\" @({line.CenterImageX},{line.CenterImageY})");
            }
            if (uniqueOcr.Count > maxLines)
            {
                sb.AppendLine($"  … (+{uniqueOcr.Count - maxLines} more OCR lines; use text=\"...\" or desktop_read_text to access all)");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static List<OcrLineInfo> FilterRedundantOcrLines(List<OcrLineInfo> ocrLines, List<UiElementInfo> elements)
    {
        if (elements.Count == 0) return ocrLines;
        var kept = new List<OcrLineInfo>(ocrLines.Count);
        foreach (var line in ocrLines)
        {
            bool duplicatedByUia = false;
            for (int i = 0; i < elements.Count; i++)
            {
                var el = elements[i];
                if (string.IsNullOrEmpty(el.Name)) continue;
                if (Math.Abs(el.CenterScreenY - line.CenterScreenY) <= 22 &&
                    Math.Abs(el.CenterScreenX - line.CenterScreenX) <= 65 &&
                    el.Name.Equals(line.Text, StringComparison.OrdinalIgnoreCase))
                {
                    duplicatedByUia = true;
                    break;
                }
            }
            if (!duplicatedByUia)
                kept.Add(line);
        }
        return kept;
    }

    private static string FormatElementStates(UiElementInfo el)
    {
        var flags = new List<string>(4);
        if (el.HasFocus) flags.Add("focused");
        if (!string.IsNullOrEmpty(el.ToggleState)) flags.Add(el.ToggleState);
        if (el.IsSelected == true) flags.Add("selected");
        if (!string.IsNullOrEmpty(el.ExpandState)) flags.Add(el.ExpandState);
        if (el.IsReadOnly) flags.Add("readonly");
        return flags.Count > 0 ? $" [{string.Join(',', flags)}]" : string.Empty;
    }

    private async Task<IpcResponse> HandleClickAsync(JsonElement? args, CancellationToken ct)
    {
        if (TryGetExpectObject(args, out var clickExpectValidation))
        {
            string? expErr = ValidateExpectObject(clickExpectValidation, 1);
            if (expErr != null)
                return ErrorResponse(expErr);
            bool? explicitOcr = GetBool(args, "ocr") ?? _activeBatchOcrOverride;
            if (explicitOcr == false &&
                (!string.IsNullOrWhiteSpace(GetString(clickExpectValidation, "text")) ||
                 !string.IsNullOrWhiteSpace(GetString(clickExpectValidation, "text_absent"))))
            {
                return ErrorResponse("INVALID_EXPECT: 'expect' requires OCR text verification, which conflicts with explicit ocr=false.");
            }
        }
        else if (args.HasValue && args.Value.ValueKind == JsonValueKind.Object &&
                 args.Value.TryGetProperty("expect", out var rawClickExp) &&
                 rawClickExp.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            return ErrorResponse("INVALID_EXPECT: 'expect' must be a JSON object.");
        }

        var mon = GetCurrentMonitor();
        _lastResolvedTargetIdentity = null;
        var preUi = ConsumePrefetchedOrCaptureUi(mon);
        var (sx, sy, targetDesc, highlightRect) = await ResolveTargetPointAsync(args, ct, prefetchedUi: preUi);
        var resolvedIdentity = _lastResolvedTargetIdentity;
        var preTargetEl = resolvedIdentity?.Element ?? FindClosestElementAtPoint(preUi.Elements, sx, sy);

        // Capture independent pre-dispatch row/container evidence if expect.near_text will be used to corroborate control identity
        if (resolvedIdentity != null &&
            resolvedIdentity.PreDispatchAnchor == null &&
            TryGetExpectObject(args, out var preExpectForAnchor) &&
            HasControlStateExpectation(preExpectForAnchor))
        {
            string? expNearPre = GetString(preExpectForAnchor, "near_text");
            if (!string.IsNullOrWhiteSpace(expNearPre))
            {
                var capturedPreAnchor = await CapturePreDispatchAnchorFromSnapshotAsync(
                    mon, preUi, resolvedIdentity, expNearPre!, GetBool(args, "ocr"), ct);
                if (capturedPreAnchor != null)
                {
                    resolvedIdentity = resolvedIdentity with
                    {
                        PreDispatchAnchor = capturedPreAnchor,
                        OriginalAnchorRect = resolvedIdentity.OriginalAnchorRect ?? capturedPreAnchor.Rect
                    };
                }
            }
        }

        // Pre-action goal check when an explicit control-state expect is already satisfied
        if (TryGetExpectObject(args, out var preExpectObj) &&
            IsControlStateOnlyExpectation(preExpectObj) &&
            (string.IsNullOrWhiteSpace(GetString(preExpectObj, "near_text")) || resolvedIdentity?.PreDispatchAnchor != null) &&
            preTargetEl != null &&
            MatchesControlStateExpectation(preTargetEl, preExpectObj))
        {
            if (!_stepUsedPredictionHint)
                return OkResponse($"[skipped_already_satisfied] {targetDesc} already satisfies expected state.");

            // Revalidate live before skipping on a predicted snapshot!
            var liveVerifyUi = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
            var livePre = resolvedIdentity != null
                ? (RelocateIdentityInSnapshot(mon, liveVerifyUi, Array.Empty<OcrLineInfo>(), resolvedIdentity, requireForegroundMatch: false) is { Status: TargetRelocationStatus.Matched, Element: var matched } ? matched : null)
                : FindMatchingIdentityInLiveSnapshot(preTargetEl, liveVerifyUi.Elements);
            if (livePre != null && MatchesControlStateExpectation(livePre, preExpectObj))
            {
                _lastBatchVerifiedUiSnapshot = liveVerifyUi;
                return OkResponse($"[skipped_already_satisfied] {targetDesc} already satisfies expected state.");
            }
        }

        string button = GetString(args, "button") ?? "left";
        int clicks = GetInt(args, "clicks") ?? 1;
        string? customLabel = GetString(args, "label");
        var modifiers = GetStringArray(args, "modifiers");
        bool directUia = GetBool(args, "direct_uia") ?? false;

        string actionName = clicks == 2 ? "Double-click" : clicks == 3 ? "Triple-click" :
            button.Equals("right", StringComparison.OrdinalIgnoreCase) ? "Right-click" : "Click";
        string label = !string.IsNullOrWhiteSpace(customLabel) ? customLabel : $"{actionName} {targetDesc}";

        _lastClickScreenPoint = (sx, sy);
        if (highlightRect.HasValue)
            _lastFocalTargetRect = highlightRect.Value;
        else
            _lastFocalTargetRect = (sx - 40, sy - 20, 80, 40);

        UpdateHudStatusRespectingBatch(label);
        if (highlightRect.HasValue)
        {
            var r = highlightRect.Value;
            _overlay.ShowHighlightBox(r.X, r.Y, r.W, r.H, label, 750);
        }

        EnsureSideEffectAuthorized(requireWrite: true);

        bool isUiaSemanticOrIdClick = GetInt(args, "element_id").HasValue ||
                                      !string.IsNullOrWhiteSpace(GetString(args, "element_name")) ||
                                      !string.IsNullOrWhiteSpace(GetString(args, "automation_id")) ||
                                      !string.IsNullOrWhiteSpace(GetString(args, "control_type"));
        long expectedWinHandle = resolvedIdentity?.OwningWindowHandle is > 0
            ? resolvedIdentity.OwningWindowHandle
            : (preTargetEl?.WindowHandle is > 0
                ? preTargetEl.WindowHandle
                : (preUi.ForegroundWindow?.Handle ?? _inspection.GetForegroundWindowHandle()));

        (int Width, int Height)? targetSize = highlightRect.HasValue ? (highlightRect.Value.W, highlightRect.Value.H) : null;
        var recheckBeforeDown = BuildPreMouseDownTargetRecheck(
            mon,
            expectedWinHandle,
            isUiaSemanticOrIdClick ? resolvedIdentity : null,
            isUiaSemanticOrIdClick ? preTargetEl : null,
            sx,
            sy,
            targetDesc);

        // Stage 3: Subscribe to BOTH display and UIA changes BEFORE dispatch when verifying an explicit expect!
        bool hasExpect = TryGetExpectObject(args, out _);
        using var dispScope = hasExpect ? _inspection.ObservationBroker.SubscribeScoped(mon.Index) : null;
        using var uiaSub = hasExpect ? _inspection.SubscribeUiaChanges(mon, expectedWinHandle != 0 ? expectedWinHandle : null) : null;

        string dispatchSummary;
        // Optional direct native UIA3 Invoke/Toggle/Select execution (instant, zero mouse travel, ALWAYS live-revalidated first)
        if (directUia && clicks == 1 && button.Equals("left", StringComparison.OrdinalIgnoreCase) && (modifiers == null || modifiers.Count == 0))
        {
            EnsureSideEffectAuthorized(requireWrite: true);
            var (recheckedX, recheckedY) = recheckBeforeDown();
            sx = recheckedX;
            sy = recheckedY;
            EnsureSideEffectAuthorized(requireWrite: true);
            if (_inspection.TryDirectInvoke(sx, sy, out string pattern))
            {
                _overlay.ShowClickRipple(sx, sy, label);
                Log("UIA", $"Direct UIA3 {pattern} on {label} ({sx},{sy})");
                dispatchSummary = $"Executed direct UIA3 {pattern} on {label}.";
                return await VerifyActionPostconditionAsync(args, mon, preUi, preTargetEl, resolvedIdentity, expectedWinHandle, sx, sy, dispatchSummary, ct, dispScope, uiaSub);
            }
        }

        EnsureSideEffectAuthorized(requireWrite: true);
        Log("CLICK", $"{label} at screen ({sx}, {sy})");
        await _input.ClickAsync(sx, sy, button, clicks, modifiers, ct, targetSize, recheckBeforeDown);
        if (_lastClickScreenPoint.HasValue)
        {
            sx = _lastClickScreenPoint.Value.ScreenX;
            sy = _lastClickScreenPoint.Value.ScreenY;
        }
        _overlay.ShowClickRipple(sx, sy, label);
        dispatchSummary = $"Executed {label}.";

        return await VerifyActionPostconditionAsync(args, mon, preUi, preTargetEl, resolvedIdentity, expectedWinHandle, sx, sy, dispatchSummary, ct, dispScope, uiaSub);
    }

    private async Task<IpcResponse> HandleMoveOrDragAsync(JsonElement? args, CancellationToken ct)
    {
        bool isDrag = GetBool(args, "drag") ?? false;
        string button = GetString(args, "button") ?? "left";

        var (x1, y1, desc1, _) = await ResolveTargetPointAsync(args, ct, "element_id", "x", "y");
        if (isDrag || (args.HasValue && (args.Value.TryGetProperty("to_x", out _) || args.Value.TryGetProperty("to_element_id", out _) || args.Value.TryGetProperty("to_element_name", out _) || args.Value.TryGetProperty("to_text", out _))))
        {
            var (x2, y2, desc2, _) = await ResolveTargetPointAsync(args, ct, "to_element_id", "to_x", "to_y", "to_element_name", "to_automation_id", "to_text", "to_near_text");
            string label = $"Drag {desc1} → {desc2}";
            _overlay.UpdateActionStatus(label);
            _overlay.ShowDragPath(x1, y1, x2, y2);
            _overlay.ShowClickRipple(x1, y1, "Drag start");
            EnsureSideEffectAuthorized(requireWrite: true);
            Log("DRAG", $"{label} ({x1},{y1}) -> ({x2},{y2})");
            await _input.DragAsync(x1, y1, x2, y2, button, ct);
            _overlay.ShowClickRipple(x2, y2, "Drop");
            return OkResponse($"Executed {label}.");
        }
        else
        {
            string label = $"Hover {desc1}";
            _overlay.UpdateActionStatus(label);
            EnsureSideEffectAuthorized(requireWrite: true);
            Log("MOVE", $"{label} ({x1},{y1})");
            await _input.MoveCursorAsync(x1, y1, ct);
            _overlay.ShowClickRipple(x1, y1, label);
            return OkResponse($"Moved cursor to {desc1}.");
        }
    }

    private async Task<IpcResponse> HandleScrollAsync(JsonElement? args, CancellationToken ct)
    {
        int rawDeltaY = GetInt(args, "delta_y") ?? 0;
        int rawDeltaX = GetInt(args, "delta_x") ?? 0;
        int deltaY = NormalizeScrollNotches(rawDeltaY, out bool yConverted);
        int deltaX = NormalizeScrollNotches(rawDeltaX, out bool xConverted);

        int? sx = null, sy = null;
        if (HasTargetPoint(args))
        {
            var pt = await ResolveTargetPointAsync(args, ct);
            sx = pt.ScreenX;
            sy = pt.ScreenY;
        }

        string dir = deltaY > 0
            ? $"up {deltaY} notch{(deltaY == 1 ? "" : "es")}{(yConverted ? $" (from {rawDeltaY}px)" : "")}"
            : deltaY < 0
                ? $"down {-deltaY} notch{(-deltaY == 1 ? "" : "es")}{(yConverted ? $" (from {rawDeltaY}px)" : "")}"
                : $"horiz {deltaX} notch{(Math.Abs(deltaX) == 1 ? "" : "es")}{(xConverted ? $" (from {rawDeltaX}px)" : "")}";
        _overlay.UpdateActionStatus($"Scrolling {dir}…");
        if (sx.HasValue && sy.HasValue) _overlay.ShowClickRipple(sx.Value, sy.Value, $"Scroll {dir}");
        EnsureSideEffectAuthorized(requireWrite: true);
        Log("SCROLL", $"Scroll {dir}");
        await _input.ScrollAsync(sx, sy, deltaY, deltaX, ct);
        return OkResponse($"Scrolled {dir}.");
    }

    private static int NormalizeScrollNotches(int raw, out bool convertedFromPixels)
    {
        convertedFromPixels = false;
        if (raw == 0) return 0;
        if (Math.Abs(raw) > 50)
        {
            convertedFromPixels = true;
            return Math.Sign(raw) * Math.Clamp((int)Math.Round(Math.Abs(raw) / 100.0), 1, 25);
        }
        return Math.Clamp(raw, -25, 25);
    }

    private async Task<IpcResponse> HandleTypeAsync(JsonElement? args, CancellationToken ct, bool evaluateExpect = true)
    {
        bool hasStandaloneExpect = false;
        JsonElement standaloneExpect = default;
        bool? explicitOcr = GetBool(args, "ocr") ?? _activeBatchOcrOverride;
        if (evaluateExpect)
        {
            if (TryGetExpectObject(args, out standaloneExpect))
            {
                hasStandaloneExpect = true;
                string? expErr = ValidateExpectObject(standaloneExpect, 1);
                if (expErr != null)
                    return ErrorResponse(expErr);
                if (explicitOcr == false &&
                    (!string.IsNullOrWhiteSpace(GetString(standaloneExpect, "text")) ||
                     !string.IsNullOrWhiteSpace(GetString(standaloneExpect, "text_absent"))))
                {
                    return ErrorResponse("INVALID_EXPECT: 'expect' requires OCR text verification, which conflicts with explicit ocr=false.");
                }
            }
            else if (args.HasValue && args.Value.ValueKind == JsonValueKind.Object &&
                     args.Value.TryGetProperty("expect", out var rawTypeExp) &&
                     rawTypeExp.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                return ErrorResponse("INVALID_EXPECT: 'expect' must be a JSON object.");
            }
        }

        string text = GetString(args, "text_to_type") ?? GetString(args, "text") ?? string.Empty;
        bool clearFirst = GetBool(args, "clear_first") ?? false;
        bool pressEnter = GetBool(args, "press_enter") ?? false;
        bool directUia = GetBool(args, "direct_uia") ?? false;

        var mon = GetCurrentMonitor();
        long expectedWindowHandle = _inspection.GetForegroundWindowHandle();
        int? targetSx = null, targetSy = null;
        ResolvedTargetIdentity? resolvedFieldIdentity = null;
        UiElementInfo? expectedFieldEl = null;

        if (HasTypeTargetPoint(args))
        {
            _lastResolvedTargetIdentity = null;
            var preUi = ConsumePrefetchedOrCaptureUi(mon);
            var (sx, sy, desc, rect) = await ResolveTargetPointAsync(
                args, ct,
                elementKey: "element_id", xKey: "x", yKey: "y",
                nameKey: "element_name", autoIdKey: "automation_id", textKey: "target_text",
                prefetchedUi: preUi);
            targetSx = sx;
            targetSy = sy;
            resolvedFieldIdentity = _lastResolvedTargetIdentity;
            expectedFieldEl = resolvedFieldIdentity?.Element ?? FindClosestElementAtPoint(preUi.Elements, sx, sy);
            if (hasStandaloneExpect &&
                resolvedFieldIdentity != null &&
                resolvedFieldIdentity.PreDispatchAnchor == null &&
                HasControlStateExpectation(standaloneExpect))
            {
                string? expNearPre = GetString(standaloneExpect, "near_text");
                if (!string.IsNullOrWhiteSpace(expNearPre))
                {
                    var capturedPreAnchor = await CapturePreDispatchAnchorFromSnapshotAsync(
                        mon, preUi, resolvedFieldIdentity, expNearPre!, explicitOcr, ct);
                    if (capturedPreAnchor != null)
                    {
                        resolvedFieldIdentity = resolvedFieldIdentity with
                        {
                            PreDispatchAnchor = capturedPreAnchor,
                            OriginalAnchorRect = resolvedFieldIdentity.OriginalAnchorRect ?? capturedPreAnchor.Rect
                        };
                    }
                }
            }
            expectedWindowHandle = resolvedFieldIdentity?.OwningWindowHandle is > 0
                ? resolvedFieldIdentity.OwningWindowHandle
                : (expectedFieldEl?.WindowHandle is > 0
                    ? expectedFieldEl.WindowHandle
                    : ResolveExpectedWindowHandleAtPoint(mon, sx, sy, expectedWindowHandle));
            if (rect.HasValue)
            {
                _lastFocalTargetRect = rect.Value;
                _overlay.ShowHighlightBox(rect.Value.X, rect.Value.Y, rect.Value.W, rect.Value.H, $"Focus {desc}", 700);
            }
            else if (expectedFieldEl != null)
            {
                _lastFocalTargetRect = (expectedFieldEl.ScreenX, expectedFieldEl.ScreenY, expectedFieldEl.ScreenW, expectedFieldEl.ScreenH);
            }

            using var standaloneDispScope = hasStandaloneExpect ? _inspection.ObservationBroker.SubscribeScoped(mon.Index) : null;
            using var standaloneUiaSub = hasStandaloneExpect ? _inspection.SubscribeUiaChanges(mon, expectedWindowHandle != 0 ? expectedWindowHandle : null) : null;

            EnsureSideEffectAuthorized(requireWrite: true);
            if (directUia && !clearFirst && _inspection.TryDirectSetValue(sx, sy, text))
            {
                _overlay.ShowClickRipple(sx, sy, $"Set value on {desc}");
                Log("UIA", $"Direct UIA3 SetValue ({text.Length} chars) on {desc}");
                VerifyDirectSetValueStateIfObservable(mon, sx, sy, text);
                if (pressEnter)
                {
                    await _clock.DelayAsync(16, ct);
                    EnsureSideEffectAuthorized(requireWrite: true);
                    VerifyTypingFocusOrThrow(mon, expectedWindowHandle, targetSx, targetSy, resolvedFieldIdentity, expectedFieldEl, "pressing Enter after direct UIA3 SetValue");
                    await _input.PressKeysAsync("Enter", ct);
                }
                string directSummary = $"Set {text.Length} characters via direct UIA3{(pressEnter ? " and pressed Enter" : "")}.";
                if (hasStandaloneExpect)
                {
                    var (okExp, detailExp) = await WaitForExpectPostconditionAsync(
                        standaloneExpect, mon, sx, sy, expectedFieldEl, resolvedFieldIdentity, expectedWindowHandle, ct,
                        allowOcrOverride: explicitOcr,
                        existingDispScope: standaloneDispScope,
                        existingUiaSub: standaloneUiaSub);
                    if (!okExp)
                        return ErrorResponse($"POSTCONDITION_FAILED: {directSummary} {detailExp}");
                    return OkResponse($"[verified] {directSummary} ({detailExp})");
                }
                return OkResponse(directSummary);
            }

            EnsureSideEffectAuthorized(requireWrite: true);
            var fieldSize = rect.HasValue ? ((int Width, int Height)?)(rect.Value.W, rect.Value.H) : null;
            bool isUiaSemanticOrIdTarget = GetInt(args, "element_id").HasValue ||
                                           !string.IsNullOrWhiteSpace(GetString(args, "element_name")) ||
                                           !string.IsNullOrWhiteSpace(GetString(args, "automation_id")) ||
                                           !string.IsNullOrWhiteSpace(GetString(args, "control_type"));
            await _input.ClickAsync(sx, sy, "left", 1, null, ct, fieldSize,
                BuildPreMouseDownTargetRecheck(
                    mon,
                    expectedWindowHandle,
                    isUiaSemanticOrIdTarget ? resolvedFieldIdentity : null,
                    isUiaSemanticOrIdTarget ? expectedFieldEl : null,
                    sx,
                    sy,
                    desc));
            _overlay.ShowClickRipple(sx, sy, $"Focus {desc}");
            await _clock.DelayAsync(SpeedProfile == SpeedProfile.Hyperdrive ? 15 : 28, ct);
            // Preserve original expectedWindowHandle, resolvedFieldIdentity, and expectedFieldEl across the focus click!
            // Never overwrite expectedWindowHandle from whatever popped up at (sx, sy) after the click.

            return await CompleteTypingAfterFocusAsync(
                args, mon, text, clearFirst, pressEnter,
                expectedWindowHandle, targetSx, targetSy, resolvedFieldIdentity, expectedFieldEl,
                hasStandaloneExpect, standaloneExpect, explicitOcr, standaloneDispScope, standaloneUiaSub, ct);
        }
        else
        {
            var preUi = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
            if (expectedWindowHandle == 0)
                expectedWindowHandle = preUi.ForegroundWindow?.Handle ?? 0;
            expectedFieldEl = preUi.Elements.FirstOrDefault(e => e.HasFocus);
            using var standaloneDispScope = hasStandaloneExpect ? _inspection.ObservationBroker.SubscribeScoped(mon.Index) : null;
            using var standaloneUiaSub = hasStandaloneExpect ? _inspection.SubscribeUiaChanges(mon, expectedWindowHandle != 0 ? expectedWindowHandle : null) : null;

            return await CompleteTypingAfterFocusAsync(
                args, mon, text, clearFirst, pressEnter,
                expectedWindowHandle, targetSx, targetSy, resolvedFieldIdentity, expectedFieldEl,
                hasStandaloneExpect, standaloneExpect, explicitOcr, standaloneDispScope, standaloneUiaSub, ct);
        }
    }

    private async Task<IpcResponse> CompleteTypingAfterFocusAsync(
        JsonElement? args,
        MonitorInfoDto mon,
        string text,
        bool clearFirst,
        bool pressEnter,
        long expectedWindowHandle,
        int? targetSx,
        int? targetSy,
        ResolvedTargetIdentity? resolvedFieldIdentity,
        UiElementInfo? expectedFieldEl,
        bool hasStandaloneExpect,
        JsonElement standaloneExpect,
        bool? explicitOcr,
        CoalescedChangeSubscription? standaloneDispScope,
        CoalescedChangeSubscription? standaloneUiaSub,
        CancellationToken ct)
    {
        // Verify positive foreground window AND original field focus identity before clearing, typing, pasting, or submitting Enter!
        VerifyTypingFocusOrThrow(mon, expectedWindowHandle, targetSx, targetSy, resolvedFieldIdentity, expectedFieldEl, "typing");

        // Detect active terminal process so we never auto-send Ctrl+V (prints ^V in conhost)
        string fgProc = _inspection.GetForegroundProcessName();
        bool isTerminal = InputEngine.TerminalProcesses.Contains(fgProc);
        bool isRemote = ScreenCaptureService.IsRemoteCanvasProcess(fgProc);

        if (clearFirst)
        {
            EnsureSideEffectAuthorized(requireWrite: true);
            VerifyTypingFocusOrThrow(mon, expectedWindowHandle, targetSx, targetSy, resolvedFieldIdentity, expectedFieldEl, "clearing field");
            await _input.PressKeysAsync("Ctrl+A", ct);
            await _clock.DelayAsync(SpeedProfile == SpeedProfile.Hyperdrive ? 10 : 18, ct);
            EnsureSideEffectAuthorized(requireWrite: true);
            VerifyTypingFocusOrThrow(mon, expectedWindowHandle, targetSx, targetSy, resolvedFieldIdentity, expectedFieldEl, "deleting selection");
            await _input.PressKeysAsync("Backspace", ct);
            await _clock.DelayAsync(SpeedProfile == SpeedProfile.Hyperdrive ? 10 : 18, ct);
        }

        int pasteThreshold = SpeedProfile == SpeedProfile.Hyperdrive ? 40 : 60;
        bool? explicitClip = GetBool(args, "use_clipboard");
        bool preferClipboard = explicitClip ?? (!isTerminal && !isRemote && text.Length > pasteThreshold);

        // P7 privacy invariant: NEVER display raw typed text, passwords, tokens, or clipboard contents on the overlay HUD!
        UpdateHudStatusRespectingBatch($"Typing into field ({text.Length} chars)…");

        bool pastedViaClipboard = false;
        EnsureSideEffectAuthorized(requireWrite: true);

        if (preferClipboard && text.Length > 0)
        {
            pastedViaClipboard = await TrySerializedSafeClipboardPasteAsync(
                mon, expectedWindowHandle, targetSx, targetSy, resolvedFieldIdentity, expectedFieldEl, text, ct);
        }

        if (!pastedViaClipboard && text.Length > 0)
        {
            EnsureSideEffectAuthorized(requireWrite: true);
            VerifyTypingFocusOrThrow(mon, expectedWindowHandle, targetSx, targetSy, resolvedFieldIdentity, expectedFieldEl, "direct typing");
            await _input.TypeTextAsync(text, ct);
        }

        Log("TYPE", $"Typed {text.Length} chars{(pastedViaClipboard ? " (verified paste)" : " (burst)")}{(pressEnter ? " + Enter" : "")}");

        if (pressEnter)
        {
            await _clock.DelayAsync(SpeedProfile == SpeedProfile.Hyperdrive ? 12 : 20, ct);
            EnsureSideEffectAuthorized(requireWrite: true);
            VerifyTypingFocusOrThrow(mon, expectedWindowHandle, targetSx, targetSy, resolvedFieldIdentity, expectedFieldEl, "pressing Enter");
            await _input.PressKeysAsync("Enter", ct);
        }

        string summaryMsg = $"Typed {text.Length} characters{(pressEnter ? " and pressed Enter" : "")}.";
        if (hasStandaloneExpect)
        {
            int cx = targetSx ?? (mon.X + mon.Width / 2);
            int cy = targetSy ?? (mon.Y + mon.Height / 2);
            var (okExp, detailExp) = await WaitForExpectPostconditionAsync(
                standaloneExpect, mon, cx, cy, expectedFieldEl, resolvedFieldIdentity, expectedWindowHandle, ct,
                allowOcrOverride: explicitOcr,
                existingDispScope: standaloneDispScope,
                existingUiaSub: standaloneUiaSub);
            if (!okExp)
                return ErrorResponse($"POSTCONDITION_FAILED: {summaryMsg} {detailExp}");
            return OkResponse($"[verified] {summaryMsg} ({detailExp})");
        }

        return OkResponse(summaryMsg);
    }

    private long ResolveExpectedWindowHandleAtPoint(MonitorInfoDto mon, int sx, int sy, long fallbackFgHandle)
    {
        var ui = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
        var hitEl = ui.Elements
            .Where(e => sx >= e.ScreenX - 8 && sx <= e.ScreenX + e.ScreenW + 8 &&
                        sy >= e.ScreenY - 8 && sy <= e.ScreenY + e.ScreenH + 8 &&
                        e.WindowHandle != 0)
            .OrderBy(e => e.ScreenW * e.ScreenH)
            .FirstOrDefault();
        if (hitEl != null)
            return hitEl.WindowHandle;

        var hitWin = ui.Windows
            .Where(w => !w.IsMinimized && sx >= w.X && sx < w.X + w.Width && sy >= w.Y && sy < w.Y + w.Height)
            .OrderByDescending(w => w.IsForeground)
            .ThenBy(w => w.ZOrder)
            .FirstOrDefault();
        if (hitWin != null)
            return hitWin.Handle;

        return fallbackFgHandle;
    }

    private void VerifyTypingFocusOrThrow(
        MonitorInfoDto mon,
        long expectedWindowHandle,
        int? targetSx,
        int? targetSy,
        ResolvedTargetIdentity? targetIdentity,
        UiElementInfo? expectedFieldEl,
        string phase)
    {
        long actualFg = _inspection.GetForegroundWindowHandle();
        if (expectedWindowHandle != 0 && actualFg != expectedWindowHandle)
        {
            throw new SafetyAbortException(ErrorResponse(
                $"FOCUS_STOLEN: Foreground window changed from handle={expectedWindowHandle} to handle={actualFg} before {phase}; aborted to prevent unintended input or submission."));
        }

        var liveUi = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
        if (expectedWindowHandle != 0)
        {
            if (liveUi.ForegroundWindow == null || liveUi.ForegroundWindow.Handle != expectedWindowHandle)
            {
                string fgDesc = liveUi.ForegroundWindow != null
                    ? $"\"{liveUi.ForegroundWindow.Title}\" ({liveUi.ForegroundWindow.ProcessName}, handle={liveUi.ForegroundWindow.Handle})"
                    : "none";
                throw new SafetyAbortException(ErrorResponse(
                    $"FOCUS_STOLEN: Active window is now {fgDesc} instead of expected window handle={expectedWindowHandle} before {phase}; aborted."));
            }

            if (targetSx.HasValue && targetSy.HasValue)
            {
                var expWin = liveUi.Windows.FirstOrDefault(w => w.Handle == expectedWindowHandle && !w.IsMinimized);
                if (expWin == null)
                {
                    throw new SafetyAbortException(ErrorResponse(
                        $"FOCUS_STOLEN: Original target window handle={expectedWindowHandle} is no longer visible before {phase}; aborted."));
                }

                var coveringWin = liveUi.Windows
                    .Where(w => !w.IsMinimized && w.Handle != expectedWindowHandle &&
                                targetSx.Value >= w.X && targetSx.Value < w.X + w.Width &&
                                targetSy.Value >= w.Y && targetSy.Value < w.Y + w.Height &&
                                (w.IsForeground || w.ZOrder < expWin.ZOrder))
                    .FirstOrDefault();
                if (coveringWin != null)
                {
                    throw new SafetyAbortException(ErrorResponse(
                        $"FOCUS_STOLEN: Covering popup \"{coveringWin.Title}\" (handle={coveringWin.Handle}) obscured target field before {phase}; aborted."));
                }
            }
        }

        var focusedElements = liveUi.Elements.Where(e => e.HasFocus).ToList();
        foreach (var fe in focusedElements)
        {
            if (expectedWindowHandle != 0 && fe.WindowHandle != 0 && fe.WindowHandle != expectedWindowHandle)
            {
                throw new SafetyAbortException(ErrorResponse(
                    $"FOCUS_STOLEN: Focused control {fe.ControlType} \"{fe.Name}\" belongs to window handle={fe.WindowHandle} instead of expected handle={expectedWindowHandle} before {phase}; aborted."));
            }
        }

        // Positive field identity & focus check: when targeting a UIA field, relocate THAT exact original field
        // and confirm it positively holds keyboard focus (no +/-48px slop and no silent skip when unfocused!).
        if (targetIdentity != null || expectedFieldEl != null)
        {
            UiElementInfo? liveOriginal = null;
            string relocReason = "original target field no longer exists with matching identity";

            if (targetIdentity != null)
            {
                IReadOnlyList<OcrLineInfo> ocrForAnchor = Array.Empty<OcrLineInfo>();
                if (!string.IsNullOrWhiteSpace(targetIdentity.RequestedNearText) &&
                    _lastOcrMonitorIndex == mon.Index && _lastOcrLines.Count > 0)
                {
                    ocrForAnchor = _lastOcrLines;
                }

                var (rStatus, rEl, rReason) = RelocateIdentityInSnapshot(
                    mon, liveUi, ocrForAnchor, targetIdentity, requireForegroundMatch: true);
                if (rStatus == TargetRelocationStatus.Matched)
                    liveOriginal = rEl;
                else
                    relocReason = rReason;
            }
            else if (expectedFieldEl != null)
            {
                liveOriginal = FindMatchingIdentityInLiveSnapshot(expectedFieldEl, liveUi.Elements);
            }

            if (liveOriginal == null)
            {
                throw new SafetyAbortException(ErrorResponse(
                    $"FOCUS_MISMATCH: Original target field could not be verified before {phase} ({relocReason}); aborted."));
            }

            if (!liveOriginal.HasFocus)
            {
                var actualFocused = focusedElements.FirstOrDefault();
                string actualDesc = actualFocused != null
                    ? $"{actualFocused.ControlType} \"{actualFocused.Name}\" @({actualFocused.ScreenX},{actualFocused.ScreenY})"
                    : "none";
                throw new SafetyAbortException(ErrorResponse(
                    $"FOCUS_MISMATCH: Original field {liveOriginal.ControlType} \"{liveOriginal.Name}\" does not hold keyboard focus before {phase} (focused: {actualDesc}); aborted."));
            }
            return;
        }

        // Coordinate-only or non-UIA target: require strict bounds containment if any UIA element reports focus (NO +/-48px slop!)
        if (targetSx.HasValue && targetSy.HasValue && focusedElements.Count > 0)
        {
            int sx = targetSx.Value;
            int sy = targetSy.Value;
            bool insideAnyFocused = focusedElements.Any(focusedEl =>
                sx >= focusedEl.ScreenX &&
                sx <= focusedEl.ScreenX + focusedEl.ScreenW &&
                sy >= focusedEl.ScreenY &&
                sy <= focusedEl.ScreenY + focusedEl.ScreenH);
            if (!insideAnyFocused)
            {
                var focusedEl = focusedElements[0];
                throw new SafetyAbortException(ErrorResponse(
                    $"FOCUS_MISMATCH: Target point ({sx},{sy}) lies outside focused control {focusedEl.ControlType} \"{focusedEl.Name}\" ({focusedEl.ScreenX},{focusedEl.ScreenY} {focusedEl.ScreenW}x{focusedEl.ScreenH}) before {phase}; aborted."));
            }
        }
    }

    private void VerifyDirectSetValueStateIfObservable(MonitorInfoDto mon, int sx, int sy, string expectedText)
    {
        var liveUi = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
        var hit = liveUi.Elements
            .Where(e => sx >= e.ScreenX - 12 && sx <= e.ScreenX + e.ScreenW + 12 &&
                        sy >= e.ScreenY - 12 && sy <= e.ScreenY + e.ScreenH + 12)
            .OrderBy(e => e.ScreenW * e.ScreenH)
            .FirstOrDefault();

        if (hit != null &&
            hit.Value != null &&
            !string.Equals(hit.Value, "[password]", StringComparison.OrdinalIgnoreCase) &&
            hit.Value.Length > 0 &&
            !string.Equals(hit.Value, expectedText, StringComparison.Ordinal))
        {
            throw new SafetyAbortException(ErrorResponse(
                $"VALUE_VERIFICATION_FAILED: Direct UIA3 SetValue reported dispatch, but field \"{hit.Name}\" value did not match expected text."));
        }
    }

    /// <summary>
    /// Serializes temporary clipboard pastes: snapshots prior user clipboard (falling back to direct typing
    /// when non-text or locked clipboard content cannot be preserved), confirms write readback before Ctrl+V,
    /// rechecks ownership immediately before Ctrl+V after the settle delay,
    /// and restores prior content ONLY if the clipboard is still owned by this paste operation.
    /// </summary>
    private async Task<bool> TrySerializedSafeClipboardPasteAsync(
        MonitorInfoDto mon,
        long expectedWindowHandle,
        int? targetSx,
        int? targetSy,
        ResolvedTargetIdentity? targetIdentity,
        UiElementInfo? expectedFieldEl,
        string text,
        CancellationToken ct)
    {
        await _clipboardPasteLock.WaitAsync(ct);
        try
        {
            var prior = _input.CaptureClipboardSnapshot();
            if (!prior.Succeeded || !prior.CanPreserve)
            {
                // Prior clipboard contains non-text data (image/files) or is locked -> preserve user content by falling back to direct typing!
                return false;
            }

            EnsureSideEffectAuthorized(requireWrite: true);
            VerifyTypingFocusOrThrow(mon, expectedWindowHandle, targetSx, targetSy, targetIdentity, expectedFieldEl, "writing paste buffer");

            if (!_input.TryWriteClipboardAndConfirm(text, out uint ownedSequence))
            {
                // Clipboard contention or failed readback -> NEVER press Ctrl+V (prevents pasting stale user clipboard)!
                return false;
            }

            try
            {
                await _clock.DelayAsync(18, ct);
                EnsureSideEffectAuthorized(requireWrite: true);
                VerifyTypingFocusOrThrow(mon, expectedWindowHandle, targetSx, targetSy, targetIdentity, expectedFieldEl, "pasting via Ctrl+V");
                if (!_input.IsClipboardOwned(text, ownedSequence))
                {
                    throw new SafetyAbortException(ErrorResponse(
                        "CLIPBOARD_OWNERSHIP_LOST: Clipboard contents changed during paste delay; aborted without sending Ctrl+V or Enter."));
                }
                await _input.PressKeysAsync("Ctrl+V", ct);
                await _clock.DelayAsync(SpeedProfile == SpeedProfile.Hyperdrive ? 28 : 45, ct);
                return true;
            }
            finally
            {
                _input.TryRestoreClipboardIfOwned(prior, text, ownedSequence);
            }
        }
        finally
        {
            _clipboardPasteLock.Release();
        }
    }

    private async Task<IpcResponse> HandlePressKeysAsync(JsonElement? args, CancellationToken ct)
    {
        EnsureSideEffectAuthorized(requireWrite: true);
        string keys = GetString(args, "keys") ?? throw new ArgumentException("Missing 'keys' parameter.");
        UpdateHudStatusRespectingBatch($"Keys: {keys}");
        Log("KEYS", $"Pressed {keys}");
        await _input.PressKeysAsync(keys, ct);
        return OkResponse($"Pressed {keys}.");
    }

    private (int X, int Y, int W, int H)? _lastFocalTargetRect;

    private static string SanitizeBatchTaskPrefix(string? taskLabel)
    {
        if (string.IsNullOrWhiteSpace(taskLabel) ||
            taskLabel.Equals("Running action batch…", StringComparison.OrdinalIgnoreCase) ||
            taskLabel.Equals("Watching desktop", StringComparison.OrdinalIgnoreCase))
        {
            return "Batch";
        }
        return taskLabel.Length > 36 ? taskLabel[..36] + "…" : taskLabel;
    }

    private static string DescribeBatchStepSafe(string action) => action switch
    {
        "ensure_checked" => "Checking state…",
        "click" => "Clicking…",
        "type" => "Typing into field…",
        "press_keys" or "keys" => "Pressing keys…",
        "scroll" => "Scrolling…",
        "move" => "Moving cursor…",
        "drag" => "Dragging…",
        "launch_app" => "Launching app…",
        "windows" or "window" => "Managing window…",
        "highlight" => "Highlighting…",
        "wait_for" or "wait" => "Waiting…",
        _ => action
    };

    private void UpdateHudStatusRespectingBatch(string actionText)
    {
        if (_activeBatchHudContext is { } ctx)
            _overlay.UpdateActionStatus($"{ctx.TaskPrefix} · Step {ctx.StepNum} of {ctx.TotalSteps}: {actionText}");
        else
            _overlay.UpdateActionStatus(actionText);
    }

    private void UpdateBatchVerificationHudIfActive()
    {
        if (_activeBatchHudContext is { } ctx)
            _overlay.UpdateActionStatus($"{ctx.TaskPrefix} · Verifying {ctx.StepNum} of {ctx.TotalSteps}");
    }

    private Func<(int ScreenX, int ScreenY)> BuildPreMouseDownTargetRecheck(
        MonitorInfoDto mon,
        long expectedWindowHandle,
        ResolvedTargetIdentity? targetIdentity,
        UiElementInfo? expectedElement,
        int initialSx,
        int initialSy,
        string targetDesc)
    {
        return () =>
        {
            EnsureSideEffectAuthorized(requireWrite: true);

            long actualFg = _inspection.GetForegroundWindowHandle();
            if (expectedWindowHandle != 0 && actualFg != 0 && actualFg != expectedWindowHandle)
            {
                throw new SafetyAbortException(ErrorResponse(
                    $"FOCUS_STOLEN: Foreground window changed from handle={expectedWindowHandle} to handle={actualFg} before mouse-down on {targetDesc}; aborted click."));
            }

            if (targetIdentity == null && expectedElement == null)
            {
                EnsurePointInsideAuthorizedScope(mon, initialSx, initialSy, targetDesc);
                return (initialSx, initialSy);
            }

            var effectiveIdentity = targetIdentity ?? new ResolvedTargetIdentity(
                SessionId: _currentSessionId,
                MonitorIndex: mon.Index,
                OwningWindowHandle: expectedElement!.WindowHandle != 0 ? expectedElement.WindowHandle : expectedWindowHandle,
                OwningWindowBounds: null,
                Element: expectedElement,
                RequestedName: expectedElement.Name,
                RequestedAutomationId: expectedElement.AutomationId,
                RequestedControlType: expectedElement.ControlType,
                RequestedNearText: null,
                OriginalAnchorRect: null,
                SiblingsSharedLabel: false,
                UsedExplicitMatchIndex: false,
                ExplicitMatchIndex: null);

            // Allow one bounded read-only refresh BEFORE input if the target moved or transiently disappeared,
            // never crossing a focus change, password prompt, or approval boundary.
            TargetRelocationStatus lastStatus = TargetRelocationStatus.Missing;
            string lastReason = "control not found";

            for (int attempt = 0; attempt < 2; attempt++)
            {
                EnsureSideEffectAuthorized(requireWrite: true);

                long fgNow = _inspection.GetForegroundWindowHandle();
                if (expectedWindowHandle != 0 && fgNow != 0 && fgNow != expectedWindowHandle)
                {
                    throw new SafetyAbortException(ErrorResponse(
                        $"FOCUS_STOLEN: Foreground window changed from handle={expectedWindowHandle} to handle={fgNow} before mouse-down on {targetDesc}; aborted click."));
                }

                var ui = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
                EnsureSideEffectAuthorized(requireWrite: true);
                if (expectedWindowHandle != 0 && ui.ForegroundWindow != null && ui.ForegroundWindow.Handle != expectedWindowHandle)
                {
                    throw new SafetyAbortException(ErrorResponse(
                        $"FOCUS_STOLEN: Active window changed to \"{ui.ForegroundWindow.Title}\" ({ui.ForegroundWindow.ProcessName}) before mouse-down on {targetDesc}; aborted click."));
                }

                if (ui.ForegroundWindow is { IsElevated: true } && !Win32.CurrentProcessIsElevated)
                {
                    throw new SafetyAbortException(ErrorResponse(
                        $"UNEXPECTED_ELEVATED_PROMPT: Foreground window \"{ui.ForegroundWindow.Title}\" became elevated before mouse-down; aborted click."));
                }

                if (ui.Elements.Any(e => string.Equals(e.Value, "[password]", StringComparison.OrdinalIgnoreCase)) &&
                    !string.Equals(effectiveIdentity.Element.Value, "[password]", StringComparison.OrdinalIgnoreCase))
                {
                    throw new SafetyAbortException(ErrorResponse(
                        $"UNEXPECTED_CREDENTIAL_PROMPT: Password prompt appeared before mouse-down on {targetDesc}; aborted click."));
                }

                IReadOnlyList<OcrLineInfo> ocrForAnchor = Array.Empty<OcrLineInfo>();
                if (!string.IsNullOrWhiteSpace(effectiveIdentity.RequestedNearText))
                {
                    var winRect = ResolveWindowRect(ui, effectiveIdentity.OwningWindowHandle);
                    var uiaAnchors = CollectScopedAnchors(ui.Elements, Array.Empty<OcrLineInfo>(), effectiveIdentity.RequestedNearText!,
                        effectiveIdentity.OwningWindowHandle != 0 ? effectiveIdentity.OwningWindowHandle : null, winRect);
                    if (uiaAnchors.Count == 0 && _lastOcrMonitorIndex == mon.Index && _lastOcrLines.Count > 0)
                        ocrForAnchor = _lastOcrLines;
                }

                var (status, liveMatch, reason) = RelocateIdentityInSnapshot(mon, ui, ocrForAnchor, effectiveIdentity, requireForegroundMatch: true);
                lastStatus = status;
                lastReason = reason;

                if (status == TargetRelocationStatus.Matched && liveMatch != null)
                {
                    int updatedX = liveMatch.CenterScreenX;
                    int updatedY = liveMatch.CenterScreenY;
                    EnsurePointInsideAuthorizedScope(mon, updatedX, updatedY, targetDesc);
                    EnsureSideEffectAuthorized(requireWrite: true);
                    _lastClickScreenPoint = (updatedX, updatedY);
                    _lastFocalTargetRect = (liveMatch.ScreenX, liveMatch.ScreenY, liveMatch.ScreenW, liveMatch.ScreenH);
                    return (updatedX, updatedY);
                }

                if (status is TargetRelocationStatus.Ambiguous or TargetRelocationStatus.ScopeChanged)
                    break;
            }

            TargetFailureKind failKind = lastStatus == TargetRelocationStatus.Ambiguous
                ? TargetFailureKind.Ambiguous
                : TargetFailureKind.Stale;
            throw new TargetResolutionException(
                failKind,
                $"Pre-mouse-down recheck aborted click on {targetDesc}: {lastReason}");
        };
    }

    private BatchObservationPlan BuildBatchObservationPlan(JsonElement? args, IReadOnlyList<JsonElement> steps)
    {
        bool screenshotAfter = GetBool(args, "screenshot_after") ?? true;
        bool includeImage = GetBool(args, "include_image") ?? true;
        bool changesOnly = GetBool(args, "changes_only") ?? false;
        bool? explicitOcr = GetBool(args, "ocr");
        bool? explicitWaitStable = GetBool(args, "wait_stable");
        bool ocrPermitted = explicitOcr != false && EnableNativeOcr && _inspection.NativeOcrAvailable;

        bool anyStepNeedsOcr = false;
        bool anyStepVisualChange = false;

        for (int i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            string act = (GetString(step, "action") ?? string.Empty).Trim().ToLowerInvariant();
            if (act == "wait_for")
            {
                if (!string.IsNullOrWhiteSpace(GetString(step, "text")))
                    anyStepNeedsOcr = true;
                if (GetBool(step, "visual_change") ?? false)
                    anyStepVisualChange = true;
            }
            else if (act is "click" or "highlight" or "move" or "drag")
            {
                bool hasUiaSel = GetInt(step, "element_id").HasValue ||
                                 !string.IsNullOrWhiteSpace(GetString(step, "element_name")) ||
                                 !string.IsNullOrWhiteSpace(GetString(step, "automation_id")) ||
                                 !string.IsNullOrWhiteSpace(GetString(step, "control_type"));
                if (!hasUiaSel && (!string.IsNullOrWhiteSpace(GetString(step, "text")) || !string.IsNullOrWhiteSpace(GetString(step, "to_text"))))
                    anyStepNeedsOcr = true;
            }
            else if (act == "type")
            {
                bool hasUiaSel = GetInt(step, "element_id").HasValue ||
                                 !string.IsNullOrWhiteSpace(GetString(step, "element_name")) ||
                                 !string.IsNullOrWhiteSpace(GetString(step, "automation_id")) ||
                                 !string.IsNullOrWhiteSpace(GetString(step, "control_type"));
                if (!hasUiaSel && !string.IsNullOrWhiteSpace(GetString(step, "target_text")))
                    anyStepNeedsOcr = true;
            }

            if (TryGetExpectObject(step, out var exp))
            {
                if (!string.IsNullOrWhiteSpace(GetString(exp, "text")) ||
                    !string.IsNullOrWhiteSpace(GetString(exp, "text_absent")))
                {
                    anyStepNeedsOcr = true;
                }
            }
        }

        bool isUiaOnlyBatch = !includeImage && explicitOcr != true && !anyStepNeedsOcr && !anyStepVisualChange;
        bool needsPreBatchVisualBaseline = screenshotAfter && (includeImage || explicitWaitStable == true);
        bool needsPreBatchOcrSnapshot = screenshotAfter && changesOnly && ocrPermitted && (explicitOcr == true || includeImage || anyStepNeedsOcr);
        bool needsPostBatchOcr = ocrPermitted && (explicitOcr == true || includeImage || anyStepNeedsOcr);
        bool needsTrailingVisualSettle = screenshotAfter && (explicitWaitStable ?? (includeImage || !isUiaOnlyBatch));

        return new BatchObservationPlan(
            ScreenshotAfter: screenshotAfter,
            IncludeImage: includeImage,
            ChangesOnly: changesOnly,
            ExplicitOcr: explicitOcr,
            OcrPermitted: ocrPermitted,
            NeedsPreBatchVisualBaseline: needsPreBatchVisualBaseline,
            NeedsPreBatchOcrSnapshot: needsPreBatchOcrSnapshot,
            NeedsPostBatchOcr: needsPostBatchOcr,
            NeedsTrailingVisualSettle: needsTrailingVisualSettle,
            IsUiaOnlyBatch: isUiaOnlyBatch);
    }

    private async Task<IpcResponse> HandleRunActionsAsync(JsonElement? args, CancellationToken ct)
    {
        if (!args.HasValue || !args.Value.TryGetProperty("steps", out var stepsEl) || stepsEl.ValueKind != JsonValueKind.Array)
            return ErrorResponse("BATCH_INVALID: Missing 'steps' array.");

        var stepList = stepsEl.EnumerateArray().ToList();
        bool? explicitOcr = GetBool(args, "ocr");

        // P5.1 + P9 Stage 2: Validate the ENTIRE batch's structure, required fields, allowed operations, and option conflicts BEFORE Step 1!
        string? validationError = ValidateBatchBeforeDispatch(stepList, explicitOcr);
        if (validationError != null)
            return ErrorResponse(validationError);

        var plan = BuildBatchObservationPlan(args, stepList);
        int stepDelay = SpeedProfile == SpeedProfile.Hyperdrive ? 12 : 22;

        var startMon = GetCurrentMonitor();
        SettleBaseline? baseline = plan.NeedsPreBatchVisualBaseline ? _inspection.CaptureSettleBaseline(startMon) : null;
        ScreenCaptureResult? preBatchUiSnapshot = stepList.Count > 0
            ? _inspection.CaptureUiOnly(startMon, 1280, SpeedProfile, startingElementId: 1)
            : null;
        List<OcrLineInfo> preBatchOcrSnapshot = new();
        if (plan.NeedsPreBatchOcrSnapshot)
        {
            var preOcrRes = await _inspection.CaptureOcrOnlyAsync(startMon, ct);
            if (preOcrRes.Completeness == OcrCompleteness.Complete)
                preBatchOcrSnapshot = preOcrRes.Lines;
        }

        long workingWindowHandle = preBatchUiSnapshot?.ForegroundWindow?.Handle ?? _inspection.GetForegroundWindowHandle();
        bool baselineHadPassword = preBatchUiSnapshot?.Elements.Any(e => string.Equals(e.Value, "[password]", StringComparison.OrdinalIgnoreCase)) ?? false;

        SettleBaseline? pendingVisualWaitBaseline = null;
        int pendingVisualWaitMonitorIndex = -1;
        _lastClickScreenPoint = null;
        _lastFocalTargetRect = null;
        _lastBatchVerifiedUiSnapshot = null;

        int executed = 0;
        var completedNums = new List<int>(stepList.Count);
        var summary = new StringBuilder();
        bool anyClickInBatch = false;
        string batchTaskPrefix = SanitizeBatchTaskPrefix(GetString(args, "task_label") ?? _currentTaskLabel);

        _activeBatchOcrOverride = plan.ExplicitOcr;
        _predictor.Clear();
        try
        {
            for (int i = 0; i < stepList.Count; i++)
            {
                var step = stepList[i];
                int stepNum = i + 1;
                ct.ThrowIfCancellationRequested();
                if (State == SessionState.AbortedByEsc) return AbortedResponse();

                string action = (GetString(step, "action") ?? string.Empty).Trim().ToLowerInvariant();
                bool stepIsMutating = IsMutatingBatchStep(action, step);
                EnsureSideEffectAuthorized(requireWrite: stepIsMutating);

                _activeBatchHudContext = (batchTaskPrefix, stepNum, stepList.Count);
                _overlay.UpdateActionStatus($"{batchTaskPrefix} · Step {stepNum} of {stepList.Count}: {DescribeBatchStepSafe(action)}");

                // Stage 3: Consume valid read-only next-step prediction hint when all session, generation,
                // mutation, broker, monitor, and focus checks pass (always revalidated live before any write!).
                ScreenCaptureResult? stepPrefetch = i == 0 ? preBatchUiSnapshot : null;
                bool usedPredictionHint = false;
                if (i > 0)
                {
                    var curMonForPred = GetCurrentMonitor();
                    long liveFgForPred = _inspection.GetForegroundWindowHandle();
                    long brokerGenForPred = _inspection.ObservationBroker.GetLatestGeneration(curMonForPred.Index);
                    if (_predictor.TryTakeValidPrediction(
                            _currentSessionId,
                            _currentGeneration,
                            curMonForPred.Index,
                            liveFgForPred,
                            stepIndex: i,
                            out var predEntry,
                            currentMutationVersion: _screenMutationVersion,
                            currentBrokerGeneration: brokerGenForPred) &&
                        EnableNextStepPrediction &&
                        predEntry != null &&
                        predEntry.SourceSnapshot != null &&
                        predEntry.PrecomputedUiaCandidates.Count == 1 &&
                        action is "click" or "ensure_checked" or "type" or "highlight")
                    {
                        stepPrefetch = predEntry.SourceSnapshot;
                        usedPredictionHint = true;
                    }
                }

                // P5.4: Stop before any unexpected modal, login, approval, or elevated prompt!
                var promptBlock = CheckUnexpectedModalOrPromptBeforeStep(
                    stepIndex: i,
                    action: action,
                    step: step,
                    workingWindowHandle: workingWindowHandle,
                    baselineHadPassword: baselineHadPassword,
                    prefetchedUi: stepPrefetch);

                if (promptBlock != null)
                {
                    _activeBatchHudContext = null;
                    var blockedResp = await BuildStructuredBatchFailureAsync(
                        args,
                        stepIndex: i,
                        totalSteps: stepList.Count,
                        action: action,
                        completedNums: completedNums,
                        completedSummary: summary.ToString(),
                        reason: promptBlock.Value.Reason,
                        safeNextAction: promptBlock.Value.SafeNextAction,
                        focalRect: promptBlock.Value.FocalRect,
                        screenshotAfter: plan.ScreenshotAfter,
                        includeImage: plan.IncludeImage && !promptBlock.Value.SuppressImage,
                        anyClickInBatch: anyClickInBatch,
                        ct: ct);
                    _overlay.UpdateActionStatus($"{batchTaskPrefix} · Stopped at {stepNum} of {stepList.Count} ({action})");
                    return blockedResp;
                }

                string? nextAction = i + 1 < stepList.Count
                    ? (GetString(stepList[i + 1], "action") ?? string.Empty).Trim().ToLowerInvariant()
                    : null;
                bool needPostScrollSettle = action == "scroll" && nextAction is "click" or "ensure_checked" or "type" or "move" or "drag" or "highlight";
                SettleBaseline? scrollBaseline = needPostScrollSettle ? _inspection.CaptureSettleBaseline(GetCurrentMonitor()) : null;

                SettleBaseline? stepWaitBaseline = null;
                if (action == "wait_for")
                {
                    if (pendingVisualWaitBaseline != null && pendingVisualWaitMonitorIndex == GetCurrentMonitor().Index)
                        stepWaitBaseline = pendingVisualWaitBaseline;
                    pendingVisualWaitBaseline = null;
                    pendingVisualWaitMonitorIndex = -1;
                }
                else if (nextAction == "wait_for" && (GetBool(stepList[i + 1], "visual_change") ?? false))
                {
                    var curMon = GetCurrentMonitor();
                    pendingVisualWaitBaseline = _inspection.CaptureSettleBaseline(curMon);
                    pendingVisualWaitMonitorIndex = curMon.Index;
                }
                else
                {
                    pendingVisualWaitBaseline = null;
                    pendingVisualWaitMonitorIndex = -1;
                }

                _lastFocalTargetRect = null;
                _lastBatchVerifiedUiSnapshot = null;
                _stepPrefetchedUiSnapshot = stepPrefetch;
                _stepUsedPredictionHint = usedPredictionHint;
                EnsureSideEffectAuthorized(requireWrite: stepIsMutating);
                IpcResponse res;
                try
                {
                    res = action switch
                    {
                        "ensure_checked" => await HandleEnsureCheckedAsync(step, ct),
                        "click" => await HandleClickAsync(step, ct),
                        "move" or "drag" => await ExecuteAndTagStepAsync(step, () => HandleMoveOrDragAsync(step, ct), defaultTag: "executed_unverified", ct),
                        "scroll" => await ExecuteAndTagStepAsync(step, () => HandleScrollAsync(step, ct), defaultTag: "executed_unverified", ct),
                        "type" => await ExecuteAndVerifyTypeInBatchAsync(step, ct),
                        "press_keys" or "keys" => await ExecuteAndTagStepAsync(step, () => HandlePressKeysAsync(step, ct), defaultTag: "executed_unverified", ct),
                        "launch_app" => await ExecuteAndTagStepAsync(step, () => HandleLaunchAppAsync(step, ct),
                            defaultTag: (GetBool(step, "move_to_framed_monitor") ?? true) ? "verified" : "executed_unverified", ct),
                        "windows" or "window" => await ExecuteAndVerifyWindowsInBatchAsync(step, ct),
                        "highlight" => await HandleHighlightAsync(step, ct),
                        "wait_for" => await HandleWaitForInBatchAsync(step, stepWaitBaseline, ct),
                        "wait" => await HandleWaitStepAsync(step, ct),
                        _ => ErrorResponse($"BATCH_INVALID: Unknown batch action '{action}'.")
                    };
                }
                catch (SafetyAbortException)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    res = ErrorResponse(ex.Message);
                }
                finally
                {
                    _stepPrefetchedUiSnapshot = null;
                    _stepUsedPredictionHint = false;
                }

                if ((action == "click" || action == "ensure_checked") && res.Ok && _lastClickScreenPoint.HasValue)
                    anyClickInBatch = true;

                var stepVerifiedUi = res.Ok ? _lastBatchVerifiedUiSnapshot : null;
                if (action is not ("wait_for" or "wait" or "highlight"))
                    InvalidateLiveCachesAfterMutation();
                if (res.Ok)
                    _lastBatchVerifiedUiSnapshot = stepVerifiedUi;

                if (!res.Ok)
                {
                    _activeBatchHudContext = null;
                    string safeNext = (res.Error ?? string.Empty).Contains("POSTCONDITION", StringComparison.OrdinalIgnoreCase)
                        ? "Inspect the observed state and recovery crop before acting; do not blindly replay completed steps."
                        : "Review the observed UI candidates and target constraints before retrying the failed step.";

                    var failResp = await BuildStructuredBatchFailureAsync(
                        args,
                        stepIndex: i,
                        totalSteps: stepList.Count,
                        action: action,
                        completedNums: completedNums,
                        completedSummary: summary.ToString(),
                        reason: res.Error ?? "Step failed.",
                        safeNextAction: safeNext,
                        focalRect: _lastFocalTargetRect,
                        screenshotAfter: plan.ScreenshotAfter,
                        includeImage: plan.IncludeImage,
                        anyClickInBatch: anyClickInBatch,
                        ct: ct);
                    _overlay.UpdateActionStatus($"{batchTaskPrefix} · Stopped at {stepNum} of {stepList.Count} ({action})");
                    return failResp;
                }

                // Update authorized working window after intentional window-changing steps
                if (action is "launch_app" or "windows" or "window" ||
                    (action == "wait_for" && (!string.IsNullOrWhiteSpace(GetString(step, "window_title")) || !string.IsNullOrWhiteSpace(GetString(step, "process_name")))))
                {
                    long newFg = _inspection.GetForegroundWindowHandle();
                    if (newFg != 0)
                        workingWindowHandle = newFg;
                }

                executed++;
                completedNums.Add(stepNum);
                summary.AppendLine($"- Step {executed} ({action}): {res.Text}");

                // Stage 3: Precompute next-step hint ONLY when it can safely survive into step i+1
                // (skip speculative work after scroll/window/launch/unverified steps or for non-UIA next steps!).
                if (EnableNextStepPrediction && i + 1 < stepList.Count && !needPostScrollSettle && nextAction != "wait_for")
                {
                    TryPrecomputeSafeNextStepHint(
                        completedAction: action,
                        nextStepIndex: i + 1,
                        nextStep: stepList[i + 1],
                        nextAction: nextAction,
                        workingWindowHandle: workingWindowHandle,
                        freshPostStepUi: stepVerifiedUi ?? (action is "wait_for" or "highlight" ? _lastUiCapture : null));
                }

                // Skip inter-step delay after the final step or immediately before an explicit wait_for
                if (i + 1 < stepList.Count && nextAction != "wait_for")
                {
                    EnsureSideEffectAuthorized(requireWrite: false);
                    _lastBatchVerifiedUiSnapshot = null;
                    if (needPostScrollSettle)
                    {
                        await _inspection.WaitForVisualStabilityAsync(
                            GetCurrentMonitor(),
                            minWaitMs: SpeedProfile == SpeedProfile.Hyperdrive ? 45 : 70,
                            maxWaitMs: SpeedProfile == SpeedProfile.Hyperdrive ? 380 : 500,
                            ct,
                            scrollBaseline,
                            SpeedProfile);
                    }
                    else
                    {
                        await _clock.DelayAsync(stepDelay, ct);
                    }
                    EnsureSideEffectAuthorized(requireWrite: false);
                }
            }

            _overlay.UpdateActionStatus($"{batchTaskPrefix} · Completed {stepList.Count} of {stepList.Count}");

            if (plan.ScreenshotAfter)
            {
                if (plan.NeedsTrailingVisualSettle)
                {
                    _lastBatchVerifiedUiSnapshot = null;
                    int minWait = SpeedProfile == SpeedProfile.Hyperdrive ? 25 : 45;
                    int defaultMax = SpeedProfile == SpeedProfile.Hyperdrive ? 750 : 1100;
                    int maxWait = Math.Clamp(GetInt(args, "wait_stable_ms") ?? defaultMax, 200, 6000);
                    await _inspection.WaitForVisualStabilityAsync(GetCurrentMonitor(), minWait, maxWait, ct, baseline, SpeedProfile);
                }
                else if (plan.IncludeImage || (!plan.IsUiaOnlyBatch && _lastBatchVerifiedUiSnapshot == null))
                {
                    _lastBatchVerifiedUiSnapshot = null;
                    await _clock.DelayAsync(SpeedProfile == SpeedProfile.Hyperdrive ? 25 : 55, ct);
                }

                if (plan.ChangesOnly && !plan.IncludeImage)
                {
                    string diffText = await BuildCompactChangesOnlySummaryAsync(
                        GetCurrentMonitor(),
                        preBatchUiSnapshot,
                        preBatchOcrSnapshot,
                        allowOcr: plan.NeedsPostBatchOcr,
                        reusableFreshUi: _lastBatchVerifiedUiSnapshot,
                        ct: ct);
                    return OkResponse($"Completed {executed} batched actions:\n{summary}\n---\n{diffText}".TrimEnd());
                }

                // Single final observation builds image + annotations + IDs + optional compact diff together!
                var screen = await HandleSeeScreenAsync(
                    args,
                    ct,
                    skipWaitStable: true,
                    lastClickMarker: anyClickInBatch ? _lastClickScreenPoint : null,
                    isFollowUpCapture: true,
                    followUpChangesOnlyBaseline: plan.ChangesOnly ? (preBatchUiSnapshot, preBatchOcrSnapshot) : null);
                if (screen.Ok)
                {
                    screen.Text = $"Completed {executed} batched actions:\n{summary}\n---\n{screen.Text}";
                }
                return screen;
            }

            return OkResponse($"Completed {executed} batched actions:\n{summary}".TrimEnd());
        }
        finally
        {
            _activeBatchHudContext = null;
            _activeBatchOcrOverride = null;
            _stepPrefetchedUiSnapshot = null;
            _stepUsedPredictionHint = false;
            _lastBatchVerifiedUiSnapshot = null;
            _predictor.Clear();
        }
    }

    private void TryPrecomputeSafeNextStepHint(
        string completedAction,
        int nextStepIndex,
        JsonElement nextStep,
        string? nextAction,
        long workingWindowHandle,
        ScreenCaptureResult? freshPostStepUi)
    {
        if (freshPostStepUi == null || State != SessionState.Active)
            return;

        if (completedAction is "scroll" or "windows" or "window" or "launch_app" or "press_keys" or "keys" or "move" or "drag" or "wait")
            return;

        if (nextAction is not ("click" or "ensure_checked" or "type" or "highlight"))
            return;

        if (GetInt(nextStep, "element_id").HasValue)
            return;

        string? nextElName = GetString(nextStep, "element_name");
        string? nextAutoId = GetString(nextStep, "automation_id");
        string? nextCtrlType = GetString(nextStep, "control_type");
        if (string.IsNullOrWhiteSpace(nextElName) &&
            string.IsNullOrWhiteSpace(nextAutoId) &&
            string.IsNullOrWhiteSpace(nextCtrlType))
        {
            return;
        }

        var curMon = GetCurrentMonitor();
        if (freshPostStepUi.Monitor.Index != curMon.Index)
            return;

        // Never precompute over elevated, password, or unexpected-modal snapshots!
        var fg = freshPostStepUi.ForegroundWindow;
        if (fg != null && fg.IsElevated && !Win32.CurrentProcessIsElevated)
            return;
        if (workingWindowHandle != 0 && fg != null && fg.Handle != workingWindowHandle)
            return;
        if (freshPostStepUi.Elements.Any(e => string.Equals(e.Value, "[password]", StringComparison.OrdinalIgnoreCase)))
            return;
        if (fg != null && CredentialOrApprovalTitleCues.Any(cue => fg.Title.Contains(cue, StringComparison.OrdinalIgnoreCase)))
            return;

        string? nextNearText = GetString(nextStep, "near_text");
        if (!string.IsNullOrWhiteSpace(nextNearText))
        {
            var fgBounds = fg != null ? ToWindowRect(fg) : _inspection.GetForegroundBoundsOnMonitor(curMon);
            var uiaAnchors = CollectStrictAnchors(freshPostStepUi.Elements, Array.Empty<OcrLineInfo>(), nextNearText!, workingWindowHandle, fgBounds);
            if (uiaAnchors.Count != 1)
                return;
        }

        _predictor.PrecomputeForNextStepOnly(
            sessionId: _currentSessionId,
            uiGeneration: _currentGeneration,
            monitorIndex: curMon.Index,
            fgWindowHandle: workingWindowHandle,
            nextStepIndex: nextStepIndex,
            elementName: nextElName,
            automationId: nextAutoId,
            controlType: nextCtrlType,
            textQuery: null,
            authorizedUia: freshPostStepUi.Elements,
            authorizedOcr: Array.Empty<OcrLineInfo>(),
            mutationVersion: _screenMutationVersion,
            brokerGeneration: _inspection.ObservationBroker.GetLatestGeneration(curMon.Index),
            sourceSnapshot: freshPostStepUi);
    }

    private string? ValidateBatchBeforeDispatch(IReadOnlyList<JsonElement> steps, bool? explicitOcr = null)
    {
        if (steps.Count == 0)
            return "BATCH_INVALID: 'steps' array must contain at least one step.";

        for (int i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            int num = i + 1;
            if (step.ValueKind != JsonValueKind.Object)
                return $"BATCH_INVALID: Step {num} must be a JSON object.";

            string action = (GetString(step, "action") ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(action))
                return $"BATCH_INVALID: Step {num} is missing required string field 'action'.";

            if (ReadOnlyObserverMode && IsMutatingBatchStep(action, step))
            {
                return $"READ_ONLY_OBSERVER_MODE: Step {num} ('{action}') is mutating and cannot run while Read-Only Observer Mode is enabled.";
            }

            if (TryGetExpectObject(step, out var expectEl))
            {
                string? expErr = ValidateExpectObject(expectEl, num);
                if (expErr != null) return expErr;

                if (explicitOcr == false &&
                    (!string.IsNullOrWhiteSpace(GetString(expectEl, "text")) ||
                     !string.IsNullOrWhiteSpace(GetString(expectEl, "text_absent"))))
                {
                    return $"BATCH_INVALID: Step {num} 'expect' requires OCR text verification, which conflicts with explicit ocr=false.";
                }
            }
            else if (step.TryGetProperty("expect", out var rawExp) && rawExp.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                return $"BATCH_INVALID: Step {num} 'expect' must be a JSON object.";
            }

            bool hasX = HasExplicitProperty(step, "x");
            bool hasY = HasExplicitProperty(step, "y");
            if (hasX != hasY)
                return $"BATCH_INVALID: Step {num} ('{action}') must provide both 'x' and 'y' when using coordinates.";

            switch (action)
            {
                case "ensure_checked":
                {
                    bool? desired = GetBool(step, "checked");
                    if (!desired.HasValue)
                        return $"BATCH_INVALID: Step {num} ('ensure_checked') requires boolean field 'checked' (true or false).";

                    bool hasControlSelector = GetInt(step, "element_id") is > 0 ||
                                              !string.IsNullOrWhiteSpace(GetString(step, "element_name")) ||
                                              !string.IsNullOrWhiteSpace(GetString(step, "automation_id")) ||
                                              !string.IsNullOrWhiteSpace(GetString(step, "control_type"));
                    if (!hasControlSelector)
                        return $"BATCH_INVALID: Step {num} ('ensure_checked') requires a UIA control selector (element_name, element_id, automation_id, or control_type).";
                    if (HasExplicitProperty(step, "match_index") && (GetInt(step, "match_index") is null or < 0))
                        return $"BATCH_INVALID: Step {num} ('ensure_checked') 'match_index' must be a non-negative integer.";
                    break;
                }

                case "click":
                case "highlight":
                {
                    if (!HasTargetPoint(step))
                        return $"BATCH_INVALID: Step {num} ('{action}') requires a non-empty target (element_id, element_name, automation_id, control_type, text, or x+y).";
                    if (HasExplicitProperty(step, "element_id") && (GetInt(step, "element_id") is null or <= 0))
                        return $"BATCH_INVALID: Step {num} ('{action}') 'element_id' must be a positive integer.";
                    if (HasExplicitProperty(step, "match_index") && (GetInt(step, "match_index") is null or < 0))
                        return $"BATCH_INVALID: Step {num} ('{action}') 'match_index' must be a non-negative integer.";
                    int? clicks = GetInt(step, "clicks");
                    if (clicks.HasValue && (clicks.Value < 1 || clicks.Value > 3))
                        return $"BATCH_INVALID: Step {num} ('click') 'clicks' must be 1, 2, or 3.";
                    string? btn = GetString(step, "button");
                    if (!string.IsNullOrWhiteSpace(btn) &&
                        !btn.Equals("left", StringComparison.OrdinalIgnoreCase) &&
                        !btn.Equals("right", StringComparison.OrdinalIgnoreCase) &&
                        !btn.Equals("middle", StringComparison.OrdinalIgnoreCase))
                    {
                        return $"BATCH_INVALID: Step {num} ('click') unknown button '{btn}'.";
                    }
                    break;
                }

                case "move":
                case "drag":
                {
                    if (!HasTargetPoint(step))
                        return $"BATCH_INVALID: Step {num} ('{action}') requires a non-empty start target.";
                    bool isDrag = action == "drag" || (GetBool(step, "drag") ?? false) ||
                                  HasExplicitProperty(step, "to_x") || HasExplicitProperty(step, "to_y") ||
                                  HasExplicitProperty(step, "to_element_id") ||
                                  !string.IsNullOrWhiteSpace(GetString(step, "to_element_name")) ||
                                  !string.IsNullOrWhiteSpace(GetString(step, "to_text"));
                    if (isDrag)
                    {
                        bool hasToX = HasExplicitProperty(step, "to_x");
                        bool hasToY = HasExplicitProperty(step, "to_y");
                        if (hasToX != hasToY)
                            return $"BATCH_INVALID: Step {num} ('{action}') must provide both 'to_x' and 'to_y'.";
                        bool hasDest = GetInt(step, "to_element_id") is > 0 ||
                                       !string.IsNullOrWhiteSpace(GetString(step, "to_element_name")) ||
                                       !string.IsNullOrWhiteSpace(GetString(step, "to_automation_id")) ||
                                       !string.IsNullOrWhiteSpace(GetString(step, "to_text")) ||
                                       (GetInt(step, "to_x").HasValue && GetInt(step, "to_y").HasValue);
                        if (!hasDest)
                            return $"BATCH_INVALID: Step {num} ('drag') requires a non-empty destination target (to_element_id, to_element_name, to_text, or to_x+to_y).";
                    }
                    break;
                }

                case "type":
                {
                    bool hasTextProp = (step.TryGetProperty("text", out var t1) && t1.ValueKind == JsonValueKind.String) ||
                                       (step.TryGetProperty("text_to_type", out var t2) && t2.ValueKind == JsonValueKind.String);
                    if (!hasTextProp)
                        return $"BATCH_INVALID: Step {num} ('type') requires string field 'text'.";
                    foreach (string selKey in new[] { "element_name", "automation_id", "target_text", "control_type" })
                    {
                        if (step.TryGetProperty(selKey, out var sv) && sv.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(sv.GetString()))
                            return $"BATCH_INVALID: Step {num} ('type') has empty selector '{selKey}'.";
                    }
                    if (HasExplicitProperty(step, "element_id") && (GetInt(step, "element_id") is null or <= 0))
                        return $"BATCH_INVALID: Step {num} ('type') 'element_id' must be a positive integer.";
                    break;
                }

                case "press_keys":
                case "keys":
                {
                    string? chord = GetString(step, "keys");
                    if (!InputEngine.TryValidateChord(chord, out string? badKey))
                        return $"BATCH_INVALID: Step {num} ('{action}') has invalid or missing key '{badKey}' in 'keys'.";
                    break;
                }

                case "scroll":
                {
                    int dy = GetInt(step, "delta_y") ?? 0;
                    int dx = GetInt(step, "delta_x") ?? 0;
                    if (dy == 0 && dx == 0)
                        return $"BATCH_INVALID: Step {num} ('scroll') requires non-zero 'delta_y' or 'delta_x'.";
                    break;
                }

                case "launch_app":
                {
                    if (string.IsNullOrWhiteSpace(GetString(step, "target")))
                        return $"BATCH_INVALID: Step {num} ('launch_app') requires non-empty 'target'.";
                    break;
                }

                case "windows":
                case "window":
                {
                    string winAct = NormalizeWindowAction(step);
                    if (winAct is not ("list" or "focus" or "maximize" or "minimize" or "move_to_framed_monitor"))
                        return $"BATCH_INVALID: Step {num} ('windows') unknown window_action '{winAct}'.";
                    if (winAct != "list" &&
                        string.IsNullOrWhiteSpace(GetString(step, "title")) &&
                        string.IsNullOrWhiteSpace(GetString(step, "process_name")) &&
                        !GetLong(step, "handle").HasValue)
                    {
                        return $"BATCH_INVALID: Step {num} ('windows:{winAct}') requires 'title', 'process_name', or 'handle'.";
                    }
                    break;
                }

                case "wait_for":
                {
                    string? waitText = GetString(step, "text");
                    bool hasCond = !string.IsNullOrWhiteSpace(GetString(step, "window_title")) ||
                                   !string.IsNullOrWhiteSpace(GetString(step, "process_name")) ||
                                   !string.IsNullOrWhiteSpace(GetString(step, "element_name")) ||
                                   !string.IsNullOrWhiteSpace(GetString(step, "automation_id")) ||
                                   !string.IsNullOrWhiteSpace(GetString(step, "control_type")) ||
                                   !string.IsNullOrWhiteSpace(waitText) ||
                                   (GetBool(step, "visual_change") ?? false);
                    if (!hasCond)
                        return $"BATCH_INVALID: Step {num} ('wait_for') requires at least one wait condition.";
                    if (explicitOcr == false && !string.IsNullOrWhiteSpace(waitText))
                        return $"BATCH_INVALID: Step {num} ('wait_for') requires OCR text matching, which conflicts with explicit ocr=false.";
                    break;
                }

                case "wait":
                {
                    int? ms = GetInt(step, "ms");
                    if (ms.HasValue && ms.Value <= 0)
                        return $"BATCH_INVALID: Step {num} ('wait') 'ms' must be positive.";
                    break;
                }

                default:
                    return $"BATCH_INVALID: Step {num} has unknown batch action '{action}'.";
            }
        }

        return null;
    }

    private static bool TryGetExpectObject(JsonElement? el, out JsonElement expectObj)
    {
        if (el.HasValue && el.Value.ValueKind == JsonValueKind.Object &&
            el.Value.TryGetProperty("expect", out var exp) && exp.ValueKind == JsonValueKind.Object)
        {
            expectObj = exp;
            return true;
        }
        expectObj = default;
        return false;
    }

    private static string? ValidateExpectObject(JsonElement exp, int stepNum)
    {
        bool anyKnown =
            GetBool(exp, "checked").HasValue ||
            !string.IsNullOrWhiteSpace(GetString(exp, "toggle_state")) ||
            GetBool(exp, "selected").HasValue ||
            GetBool(exp, "expanded").HasValue ||
            !string.IsNullOrWhiteSpace(GetString(exp, "expand_state")) ||
            HasExplicitProperty(exp, "value") ||
            !string.IsNullOrWhiteSpace(GetString(exp, "value_contains")) ||
            !string.IsNullOrWhiteSpace(GetString(exp, "element_name")) ||
            !string.IsNullOrWhiteSpace(GetString(exp, "element_absent")) ||
            !string.IsNullOrWhiteSpace(GetString(exp, "text")) ||
            !string.IsNullOrWhiteSpace(GetString(exp, "text_absent")) ||
            !string.IsNullOrWhiteSpace(GetString(exp, "window_title"));

        if (!anyKnown)
            return $"BATCH_INVALID: Step {stepNum} 'expect' must specify at least one condition (checked, toggle_state, selected, expanded, value, value_contains, element_name, element_absent, text, text_absent, or window_title).";

        return null;
    }

    private static bool IsControlStateOnlyExpectation(JsonElement exp)
    {
        bool hasTargetState = GetBool(exp, "checked").HasValue ||
                              !string.IsNullOrWhiteSpace(GetString(exp, "toggle_state")) ||
                              GetBool(exp, "selected").HasValue ||
                              GetBool(exp, "expanded").HasValue ||
                              !string.IsNullOrWhiteSpace(GetString(exp, "expand_state")) ||
                              HasExplicitProperty(exp, "value");

        bool hasExternal = !string.IsNullOrWhiteSpace(GetString(exp, "element_name")) ||
                           !string.IsNullOrWhiteSpace(GetString(exp, "element_absent")) ||
                           !string.IsNullOrWhiteSpace(GetString(exp, "text")) ||
                           !string.IsNullOrWhiteSpace(GetString(exp, "text_absent")) ||
                           !string.IsNullOrWhiteSpace(GetString(exp, "window_title"));

        return hasTargetState && !hasExternal;
    }

    private static bool MatchesControlStateExpectation(UiElementInfo el, JsonElement exp)
    {
        bool? expChecked = GetBool(exp, "checked");
        if (expChecked.HasValue)
        {
            if (!TryReadKnownCheckedState(el, out bool curChecked, out _))
                return false;
            if (curChecked != expChecked.Value)
                return false;
        }

        string? expToggle = GetString(exp, "toggle_state");
        if (!string.IsNullOrWhiteSpace(expToggle) &&
            !string.Equals(el.ToggleState, expToggle.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool? expSel = GetBool(exp, "selected");
        if (expSel.HasValue && el.IsSelected != expSel.Value)
            return false;

        bool? expExpanded = GetBool(exp, "expanded");
        if (expExpanded.HasValue)
        {
            string want = expExpanded.Value ? "expanded" : "collapsed";
            if (!string.Equals(el.ExpandState, want, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        string? expExpandState = GetString(exp, "expand_state");
        if (!string.IsNullOrWhiteSpace(expExpandState) &&
            !string.Equals(el.ExpandState, expExpandState.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (HasExplicitProperty(exp, "value"))
        {
            string wantVal = GetString(exp, "value") ?? string.Empty;
            if (el.Value == null || string.Equals(el.Value, "[password]", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(el.Value, wantVal, StringComparison.Ordinal))
            {
                return false;
            }
        }

        string? wantSub = GetString(exp, "value_contains");
        if (!string.IsNullOrWhiteSpace(wantSub))
        {
            if (el.Value == null || string.Equals(el.Value, "[password]", StringComparison.OrdinalIgnoreCase) ||
                !el.Value.Contains(wantSub, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryReadKnownCheckedState(UiElementInfo el, out bool isChecked, out bool isIndeterminate)
    {
        isChecked = false;
        isIndeterminate = false;

        if (!string.IsNullOrWhiteSpace(el.ToggleState))
        {
            if (el.ToggleState.Equals("checked", StringComparison.OrdinalIgnoreCase))
            {
                isChecked = true;
                return true;
            }
            if (el.ToggleState.Equals("unchecked", StringComparison.OrdinalIgnoreCase))
            {
                isChecked = false;
                return true;
            }
            if (el.ToggleState.Equals("indeterminate", StringComparison.OrdinalIgnoreCase))
            {
                isIndeterminate = true;
                return false;
            }
        }

        if (el.IsSelected.HasValue)
        {
            isChecked = el.IsSelected.Value;
            return true;
        }

        return false;
    }

    private async Task<IpcResponse> HandleEnsureCheckedAsync(JsonElement step, CancellationToken ct)
    {
        bool desiredChecked = GetBool(step, "checked") ?? throw new ArgumentException("BATCH_INVALID: Missing boolean 'checked'.");
        int timeoutMs = Math.Clamp(GetInt(step, "timeout_ms") ?? 1800, 100, 20000);
        bool directUia = GetBool(step, "direct_uia") ?? false;
        var mon = GetCurrentMonitor();

        // 1. Resolve unique UIA control with full original scope & sibling metadata (allowing 1 bounded read-only refresh if initially missing)
        var (targetIdentity, resolvedSnap) = await ResolveUniqueUiaControlForEnsureAsync(mon, step, ct);
        var targetEl = targetIdentity.Element;
        _lastResolvedTargetIdentity = targetIdentity;
        _lastFocalTargetRect = (targetEl.ScreenX, targetEl.ScreenY, targetEl.ScreenW, targetEl.ScreenH);
        string controlLabel = $"{targetEl.ControlType} \"{targetEl.Name}\"";

        if (!TryReadKnownCheckedState(targetEl, out bool initialChecked, out bool initialIndet))
        {
            if (initialIndet)
            {
                return ErrorResponse(
                    $"INDETERMINATE_TOGGLE_STATE: {controlLabel} has indeterminate toggle state; stopped without clicking.");
            }
            return ErrorResponse(
                $"UNKNOWN_TOGGLE_STATE: {controlLabel} does not expose a known UIA ToggleState or SelectionItem state; stopped without clicking.");
        }

        // 2. Skip already-satisfied goal with ZERO clicks (live-revalidating first if resolved from a prediction hint!)
        if (initialChecked == desiredChecked)
        {
            if (_stepUsedPredictionHint)
            {
                var (liveStat, liveEl, liveUi, _) = await RelocateTargetInLiveSnapshotAsync(
                    mon, targetIdentity, allowOcrForAnchor: IsOcrPermitted(), requireForegroundMatch: true, ct);
                if (liveStat == TargetRelocationStatus.Matched && liveEl != null &&
                    TryReadKnownCheckedState(liveEl, out bool liveChecked, out bool liveIndet) && !liveIndet)
                {
                    resolvedSnap = liveUi;
                    targetEl = liveEl;
                    targetIdentity = targetIdentity with { Element = liveEl };
                    initialChecked = liveChecked;
                }
                else
                {
                    initialChecked = !desiredChecked; // Fall through to live recheck / toggle or fail cleanly
                }
            }

            if (initialChecked == desiredChecked)
            {
                _lastBatchVerifiedUiSnapshot = resolvedSnap;
                UpdateBatchVerificationHudIfActive();
                string stateWord = desiredChecked ? "checked" : "unchecked";
                Log("VERIFY", $"Skipped {controlLabel} (already {stateWord})");
                return OkResponse($"[skipped_already_satisfied] {controlLabel} is already {stateWord}.");
            }
        }

        // 3. Subscribe to UIA & display changes BEFORE dispatch, apply ONE permitted action, immediately recheck, then wait with bounded polling fallback!
        EnsureSideEffectAuthorized(requireWrite: true);
        EnsurePointInsideAuthorizedScope(mon, targetEl.CenterScreenX, targetEl.CenterScreenY, controlLabel);

        using var dispScope = _inspection.ObservationBroker.SubscribeScoped(mon.Index);
        using var uiaSub = _inspection.SubscribeUiaChanges(mon, targetIdentity.OwningWindowHandle != 0 ? targetIdentity.OwningWindowHandle : null);

        int sx = targetEl.CenterScreenX;
        int sy = targetEl.CenterScreenY;
        _lastClickScreenPoint = (sx, sy);
        UpdateHudStatusRespectingBatch($"Set {controlLabel} → {(desiredChecked ? "checked" : "unchecked")}");
        _overlay.ShowHighlightBox(targetEl.ScreenX, targetEl.ScreenY, targetEl.ScreenW, targetEl.ScreenH, controlLabel, 700);

        var ensureRecheck = BuildPreMouseDownTargetRecheck(mon, targetIdentity.OwningWindowHandle, targetIdentity, targetEl, sx, sy, controlLabel);
        bool invokedDirect = false;
        if (directUia)
        {
            EnsureSideEffectAuthorized(requireWrite: true);
            var (rx, ry) = ensureRecheck();
            sx = rx;
            sy = ry;
            EnsureSideEffectAuthorized(requireWrite: true);
            if (_inspection.TryDirectInvoke(sx, sy, out string pat))
            {
                invokedDirect = true;
                _overlay.ShowClickRipple(sx, sy, $"{pat} {controlLabel}");
                Log("UIA", $"Direct UIA3 {pat} on {controlLabel} ({sx},{sy})");
            }
        }

        if (!invokedDirect)
        {
            EnsureSideEffectAuthorized(requireWrite: true);
            Log("CLICK", $"Toggle {controlLabel} at screen ({sx},{sy})");
            await _input.ClickAsync(
                sx,
                sy,
                "left",
                1,
                null,
                ct,
                targetSize: (targetEl.ScreenW, targetEl.ScreenH),
                preMouseDownRecheck: ensureRecheck);
            if (_lastClickScreenPoint.HasValue)
            {
                sx = _lastClickScreenPoint.Value.ScreenX;
                sy = _lastClickScreenPoint.Value.ScreenY;
            }
            _overlay.ShowClickRipple(sx, sy, $"Toggle {controlLabel}");
        }

        InvalidateLiveCachesAfterMutation();
        UpdateBatchVerificationHudIfActive();

        // 4. After possible dispatch, ONLY observe: verify the SAME control in the original scope + row anchor (NEVER re-click or switch rows!)
        long startMs = _clock.ElapsedMs;
        long deadlineMs = startMs + timeoutMs;
        int pollMs = SpeedProfile == SpeedProfile.Hyperdrive ? 40 : 65;
        string lastObservedState = targetEl.ToggleState ?? (targetEl.IsSelected?.ToString() ?? "unknown");
        TargetRelocationStatus lastRelocStatus = TargetRelocationStatus.Matched;
        bool allowAnchorOcr = IsOcrPermitted();

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            EnsureSideEffectAuthorized(requireWrite: false);

            var (relocStatus, refreshed, refreshedUi, relocReason) = await RelocateTargetInLiveSnapshotAsync(
                mon, targetIdentity, allowOcrForAnchor: allowAnchorOcr, requireForegroundMatch: false, ct,
                requireCorroborationWhenNoIds: true);
            lastRelocStatus = relocStatus;

            if (relocStatus == TargetRelocationStatus.Matched && refreshed != null)
            {
                _lastFocalTargetRect = (refreshed.ScreenX, refreshed.ScreenY, refreshed.ScreenW, refreshed.ScreenH);
                lastObservedState = refreshed.ToggleState ?? (refreshed.IsSelected.HasValue ? (refreshed.IsSelected.Value ? "selected" : "unselected") : "unknown");

                if (TryReadKnownCheckedState(refreshed, out bool nowChecked, out bool nowIndet))
                {
                    if (nowChecked == desiredChecked && _clock.ElapsedMs <= deadlineMs)
                    {
                        ct.ThrowIfCancellationRequested();
                        EnsureSideEffectAuthorized(requireWrite: false);
                        _lastBatchVerifiedUiSnapshot = refreshedUi;
                        string wantWord = desiredChecked ? "checked" : "unchecked";
                        return OkResponse(
                            $"[verified] {controlLabel} verified {wantWord} in {_clock.ElapsedMs - startMs}ms ({(invokedDirect ? "direct UIA3" : "1 click")}).");
                    }
                }
                else if (nowIndet)
                {
                    return ErrorResponse(
                        $"POSTCONDITION_FAILED: {controlLabel} became indeterminate instead of {(desiredChecked ? "checked" : "unchecked")} after 1 action.");
                }
            }
            else
            {
                lastObservedState = relocReason;
            }

            long rem = deadlineMs - _clock.ElapsedMs;
            if (rem <= 0) break;
            await CoalescedChangeSubscription.WaitForAnySignalOrPollSliceAsync(
                _clock, uiaSub, dispScope, (int)Math.Min(pollMs, rem), ct);
        }

        string code = lastRelocStatus switch
        {
            TargetRelocationStatus.Ambiguous => "TARGET_AMBIGUOUS",
            TargetRelocationStatus.Stale or TargetRelocationStatus.ScopeChanged => "TARGET_STALE",
            _ => "POSTCONDITION_FAILED"
        };
        return ErrorResponse(
            $"{code}: {controlLabel} could not be verified as {(desiredChecked ? "checked" : "unchecked")} within {timeoutMs}ms after 1 action (observed: {lastObservedState}). Did NOT click a second time.");
    }

    private async Task<(ResolvedTargetIdentity Identity, ScreenCaptureResult Snapshot)> ResolveUniqueUiaControlForEnsureAsync(MonitorInfoDto mon, JsonElement step, CancellationToken ct)
    {
        int? elId = GetInt(step, "element_id");
        if (elId.HasValue)
        {
            var (sx, sy, _, _) = await ResolveAndVerifyElementIdAsync(mon, elId.Value, ct);
            var live = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
            if (_lastResolvedTargetIdentity != null)
                return (_lastResolvedTargetIdentity, live);
            var found = FindClosestElementAtPoint(live.Elements, sx, sy);
            if (found == null)
                throw new TargetResolutionException(TargetFailureKind.Stale, $"Element ID [{elId.Value}] could not be matched to a live UIA control.");
            long ownerHandle = found.WindowHandle != 0 ? found.WindowHandle : (live.ForegroundWindow?.Handle ?? 0);
            int sibCount = CountSameLabelSiblings(live.Elements, found, ownerHandle);
            return (new ResolvedTargetIdentity(
                _currentSessionId, mon.Index, ownerHandle, ResolveWindowRect(live, ownerHandle),
                found, found.Name, found.AutomationId, found.ControlType, null, null,
                SiblingsSharedLabel: sibCount > 1, UsedExplicitMatchIndex: false, ExplicitMatchIndex: null), live);
        }

        string? elName = GetString(step, "element_name");
        string? autoId = GetString(step, "automation_id");
        string? controlType = GetString(step, "control_type");
        string? nearText = GetString(step, "near_text");
        bool hasExplicitMatchIdx = HasExplicitProperty(step, "match_index");
        int? explicitMatchIdx = hasExplicitMatchIdx ? GetInt(step, "match_index") : null;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var ui = attempt == 0
                ? ConsumePrefetchedOrCaptureUi(mon)
                : _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
            long fgHandle = ui.ForegroundWindow?.Handle ?? _inspection.GetForegroundWindowHandle();
            var fgBounds = _inspection.GetForegroundBoundsOnMonitor(mon);

            IReadOnlyList<OcrLineInfo> ocr = Array.Empty<OcrLineInfo>();
            (int ScreenX, int ScreenY, int ScreenW, int ScreenH)? uniqueAnchor = null;

            if (!string.IsNullOrWhiteSpace(nearText))
            {
                // UIA first for row anchor; invoke OCR only when UIA does not locate the anchor and OCR is permitted
                var anchors = CollectStrictAnchors(ui.Elements, Array.Empty<OcrLineInfo>(), nearText, fgHandle, fgBounds);
                if (anchors.Count == 0 && IsOcrPermitted())
                {
                    var ocrRes = await _inspection.CaptureOcrOnlyAsync(mon, ct);
                    if (ocrRes.Completeness == OcrCompleteness.Complete)
                    {
                        ocr = ocrRes.Lines;
                        _lastOcrLines = ocr.ToList();
                        _lastOcrMonitorIndex = mon.Index;
                        _lastOcrCaptureMs = _clock.ElapsedMs;
                        anchors = CollectStrictAnchors(ui.Elements, ocr, nearText, fgHandle, fgBounds);
                    }
                }

                if (anchors.Count == 0)
                {
                    if (attempt == 0) { await _clock.DelayAsync(15, ct); continue; }
                    string safe = TargetResolutionEngine.FormatSafeCandidates(ui.Elements, ocr, nearText, null, null);
                    throw new TargetResolutionException(TargetFailureKind.NotFound, $"Anchor near_text=\"{nearText}\" was not found on Monitor {mon.Index}. {safe}");
                }
                if (anchors.Count > 1)
                {
                    _lastFocalTargetRect = ComputeUnionRect(anchors.Select(a => (a.ScreenX, a.ScreenY, a.ScreenW, a.ScreenH)));
                    throw new TargetResolutionException(TargetFailureKind.Ambiguous, $"Anchor near_text=\"{nearText}\" matched {anchors.Count} rows on Monitor {mon.Index}.");
                }
                uniqueAnchor = anchors[0];
            }

            var allWindowMatches = TargetResolutionEngine.FindStrictUiaMatches(ui.Elements, elName, autoId, controlType);
            var matches = allWindowMatches;
            if (!uniqueAnchor.HasValue && matches.Count > 1)
            {
                var inFg = matches.Where(e => (fgHandle != 0 && e.WindowHandle == fgHandle) || IsInsideRect(e.CenterScreenX, e.CenterScreenY, fgBounds)).ToList();
                if (inFg.Count > 0) matches = inFg;
            }

            if (uniqueAnchor.HasValue)
            {
                matches = TargetResolutionEngine.FilterByAnchorRowOrContainer(
                    matches, uniqueAnchor.Value, e => (e.CenterScreenX, e.CenterScreenY, e.ScreenH));
            }

            if (matches.Count == 0)
            {
                if (attempt == 0) { await _clock.DelayAsync(15, ct); continue; }
                string safe = TargetResolutionEngine.FormatSafeCandidates(ui.Elements, ocr, elName, autoId, controlType);
                throw new TargetResolutionException(TargetFailureKind.NotFound, $"No UIA control matched name='{elName}' automation_id='{autoId}' control_type='{controlType}'. {safe}");
            }

            UiElementInfo chosen;
            if (explicitMatchIdx.HasValue)
            {
                if (explicitMatchIdx.Value < 0 || explicitMatchIdx.Value >= matches.Count)
                    throw new TargetResolutionException(TargetFailureKind.NotFound, $"match_index={explicitMatchIdx.Value} is out of range for {matches.Count} candidate(s).");
                chosen = matches[explicitMatchIdx.Value];
            }
            else
            {
                if (matches.Count > 1)
                {
                    _lastFocalTargetRect = ComputeUnionRect(matches.Select(m => (m.ScreenX, m.ScreenY, m.ScreenW, m.ScreenH)));
                    throw new TargetResolutionException(TargetFailureKind.Ambiguous, $"Matched {matches.Count} duplicate UIA controls for '{elName ?? controlType}'. Supply a unique near_text anchor, automation_id, or explicit match_index.");
                }
                chosen = matches[0];
            }

            long ownerHandle = chosen.WindowHandle != 0 ? chosen.WindowHandle : fgHandle;
            var ownerBounds = ResolveWindowRect(ui, ownerHandle) ?? fgBounds;
            AnchorEvidence? preDispatchAnchor = null;
            if (!string.IsNullOrWhiteSpace(nearText))
            {
                preDispatchAnchor = ResolveUniqueIndependentAnchor(ui.Elements, ocr, nearText!, ownerHandle, ownerBounds, chosen);
                if (preDispatchAnchor == null)
                {
                    throw new TargetResolutionException(
                        TargetFailureKind.Ambiguous,
                        $"Anchor near_text=\"{nearText}\" only matched target control {chosen.ControlType} \"{chosen.Name}\" itself (or did not independently align with its row); supply an independent row/container label.");
                }
            }

            int siblingCount = CountSameLabelSiblings(ui.Elements, chosen, ownerHandle);
            return (new ResolvedTargetIdentity(
                SessionId: _currentSessionId,
                MonitorIndex: mon.Index,
                OwningWindowHandle: ownerHandle,
                OwningWindowBounds: ownerBounds,
                Element: chosen,
                RequestedName: elName,
                RequestedAutomationId: autoId,
                RequestedControlType: controlType,
                RequestedNearText: nearText,
                OriginalAnchorRect: preDispatchAnchor?.Rect ?? uniqueAnchor,
                SiblingsSharedLabel: siblingCount > 1 || allWindowMatches.Count > 1,
                UsedExplicitMatchIndex: explicitMatchIdx.HasValue,
                ExplicitMatchIndex: explicitMatchIdx,
                PreDispatchAnchor: preDispatchAnchor), ui);
        }

        throw new TargetResolutionException(TargetFailureKind.NotFound, "Control could not be resolved.");
    }

    private static (int X, int Y, int W, int H)? ComputeUnionRect(IEnumerable<(int X, int Y, int W, int H)> rects)
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        bool any = false;
        foreach (var r in rects)
        {
            any = true;
            if (r.X < minX) minX = r.X;
            if (r.Y < minY) minY = r.Y;
            int rx = r.X + Math.Max(1, r.W);
            int ry = r.Y + Math.Max(1, r.H);
            if (rx > maxX) maxX = rx;
            if (ry > maxY) maxY = ry;
        }
        return any ? (minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY)) : null;
    }

    private static int CountSameLabelSiblings(IReadOnlyList<UiElementInfo> elements, UiElementInfo target, long owningWindowHandle)
    {
        string normName = TargetResolutionEngine.NormalizeSemanticLabel(target.Name);
        return elements.Count(e =>
            e.ControlType.Equals(target.ControlType, StringComparison.OrdinalIgnoreCase) &&
            (owningWindowHandle == 0 || e.WindowHandle == 0 || e.WindowHandle == owningWindowHandle) &&
            TargetResolutionEngine.NormalizeSemanticLabel(e.Name) == normName);
    }

    private static Win32.RECT? ResolveWindowRect(ScreenCaptureResult ui, long windowHandle)
    {
        if (windowHandle != 0)
        {
            var win = ui.Windows.FirstOrDefault(w => w.Handle == windowHandle && !w.IsMinimized);
            if (win != null) return ToWindowRect(win);
            if (ui.ForegroundWindow != null && ui.ForegroundWindow.Handle == windowHandle && !ui.ForegroundWindow.IsMinimized)
                return ToWindowRect(ui.ForegroundWindow);
        }
        return ui.ForegroundWindow != null && !ui.ForegroundWindow.IsMinimized
            ? ToWindowRect(ui.ForegroundWindow)
            : null;
    }

    private static bool ElementsHaveCompatibleIdentity(
        UiElementInfo expected,
        UiElementInfo candidate,
        string? reqName = null,
        string? reqAid = null,
        string? reqControlType = null)
    {
        if (!candidate.ControlType.Equals(expected.ControlType, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(reqControlType) &&
            !candidate.ControlType.Equals(reqControlType.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;

        if (expected.WindowHandle != 0 && candidate.WindowHandle != expected.WindowHandle)
            return false;

        string expName = TargetResolutionEngine.NormalizeSemanticLabel(expected.Name);
        string candName = TargetResolutionEngine.NormalizeSemanticLabel(candidate.Name);
        if (candName != expName)
            return false;
        if (!string.IsNullOrWhiteSpace(reqName) && candName != TargetResolutionEngine.NormalizeSemanticLabel(reqName))
            return false;

        // Bidirectional exact AutomationId match rejects same-name replacements whose AutomationId changed or appeared/disappeared
        string expAid = TargetResolutionEngine.NormalizeSemanticLabel(expected.AutomationId);
        string candAid = TargetResolutionEngine.NormalizeSemanticLabel(candidate.AutomationId);
        if (candAid != expAid)
            return false;
        if (!string.IsNullOrWhiteSpace(reqAid) && candAid != TargetResolutionEngine.NormalizeSemanticLabel(reqAid))
            return false;

        // Bidirectional exact RuntimeId match rejects same-name replacements at identical coordinates
        if (!string.IsNullOrWhiteSpace(expected.RuntimeId) || !string.IsNullOrWhiteSpace(candidate.RuntimeId))
        {
            if (!string.Equals(expected.RuntimeId, candidate.RuntimeId, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private async Task<(TargetRelocationStatus Status, UiElementInfo? Element, ScreenCaptureResult Ui, string Reason)> RelocateTargetInLiveSnapshotAsync(
        MonitorInfoDto mon,
        ResolvedTargetIdentity target,
        bool allowOcrForAnchor,
        bool requireForegroundMatch,
        CancellationToken ct,
        bool requireCorroborationWhenNoIds = false)
    {
        var ui = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);

        IReadOnlyList<OcrLineInfo> ocr = Array.Empty<OcrLineInfo>();
        if (!string.IsNullOrWhiteSpace(target.RequestedNearText))
        {
            var winRect = ResolveWindowRect(ui, target.OwningWindowHandle);
            long? reqHandle = target.OwningWindowHandle != 0 ? target.OwningWindowHandle : null;
            var uiaAnchors = CollectScopedAnchors(ui.Elements, Array.Empty<OcrLineInfo>(), target.RequestedNearText!, reqHandle, winRect);
            if (uiaAnchors.Count == 0 && allowOcrForAnchor && EnableNativeOcr && _inspection.NativeOcrAvailable)
            {
                var (lines, _, backend, completeness) = await _inspection.CaptureOcrOnlyAsync(mon, ct);
                if (completeness == OcrCompleteness.Complete &&
                    !string.Equals(backend, "OCR-Failed", StringComparison.OrdinalIgnoreCase))
                {
                    ocr = lines;
                    _lastOcrLines = lines;
                    _lastOcrMonitorIndex = mon.Index;
                    _lastOcrCaptureMs = _clock.ElapsedMs;
                }
            }
        }

        var (status, matched, reason) = RelocateIdentityInSnapshot(
            mon, ui, ocr, target, requireForegroundMatch, requireCorroborationWhenNoIds);
        return (status, matched, ui, reason);
    }

    private (TargetRelocationStatus Status, UiElementInfo? Element, string Reason) RelocateIdentityInSnapshot(
        MonitorInfoDto mon,
        ScreenCaptureResult ui,
        IReadOnlyList<OcrLineInfo> ocr,
        ResolvedTargetIdentity target,
        bool requireForegroundMatch,
        bool requireCorroborationWhenNoIds = false)
    {
        if (target.SessionId != _currentSessionId || target.MonitorIndex != mon.Index)
            return (TargetRelocationStatus.ScopeChanged, null, "session or monitor changed");

        Win32.RECT? ownerRect = null;
        if (target.OwningWindowHandle != 0)
        {
            var ownerWin = ui.Windows.FirstOrDefault(w => w.Handle == target.OwningWindowHandle && !w.IsMinimized);
            if (ownerWin == null)
                return (TargetRelocationStatus.ScopeChanged, null, $"owning window handle={target.OwningWindowHandle} is no longer visible on Monitor {mon.Index}");

            if (requireForegroundMatch)
            {
                long fgNow = ui.ForegroundWindow?.Handle ?? _inspection.GetForegroundWindowHandle();
                if (fgNow != 0 && fgNow != target.OwningWindowHandle)
                    return (TargetRelocationStatus.ScopeChanged, null, $"foreground window changed from handle={target.OwningWindowHandle} to handle={fgNow}");
            }

            ownerRect = ToWindowRect(ownerWin);
        }

        bool originalWasInsideOwnerBounds = target.OwningWindowBounds.HasValue &&
            IsInsideRect(target.Element.CenterScreenX, target.Element.CenterScreenY, target.OwningWindowBounds);

        // Strict identity filtering inside the original owning window
        var matches = ui.Elements
            .Where(e => ElementsHaveCompatibleIdentity(
                target.Element, e, target.RequestedName, target.RequestedAutomationId, target.RequestedControlType))
            .Where(e => target.OwningWindowHandle == 0 ||
                        e.WindowHandle == target.OwningWindowHandle ||
                        (target.Element.WindowHandle == 0 && e.WindowHandle == 0 &&
                         (!originalWasInsideOwnerBounds || !ownerRect.HasValue || IsInsideRect(e.CenterScreenX, e.CenterScreenY, ownerRect))))
            .ToList();

        // Preserve requested row anchor through lookup, pre-input check, and postcondition verification!
        if (!string.IsNullOrWhiteSpace(target.RequestedNearText))
        {
            long? reqWin = target.OwningWindowHandle != 0 ? target.OwningWindowHandle : null;
            var anchors = CollectScopedAnchorEvidence(ui.Elements, ocr, target.RequestedNearText!, reqWin, ownerRect, excludeTarget: target.Element);
            if (anchors.Count == 0)
                return (TargetRelocationStatus.Stale, null, $"independent row anchor near_text=\"{target.RequestedNearText}\" vanished or only matched target control itself");
            if (anchors.Count > 1)
                return (TargetRelocationStatus.Ambiguous, null, $"requested row anchor near_text=\"{target.RequestedNearText}\" became ambiguous ({anchors.Count} matches)");

            var liveAnchor = anchors[0];
            if (requireCorroborationWhenNoIds && string.IsNullOrWhiteSpace(target.Element.RuntimeId))
            {
                if (target.PreDispatchAnchor == null)
                {
                    return (TargetRelocationStatus.Ambiguous, null,
                        $"row anchor near_text=\"{target.RequestedNearText}\" was not independently established before dispatch; a self-label or post-click label cannot prove pre-click control identity without RuntimeId");
                }

                if (!AnchorMatchesPreDispatch(target.PreDispatchAnchor, liveAnchor))
                {
                    return (TargetRelocationStatus.Stale, null,
                        $"row anchor near_text=\"{target.RequestedNearText}\" changed source, identity, or row position across mutation");
                }
            }

            matches = TargetResolutionEngine.FilterByAnchorRowOrContainer(
                matches, liveAnchor.Rect, e => (e.CenterScreenX, e.CenterScreenY, e.ScreenH));

            if (matches.Count == 0)
                return (TargetRelocationStatus.Stale, null, $"control \"{target.Element.Name}\" disappeared from row \"{target.RequestedNearText}\"");
            if (matches.Count > 1)
                return (TargetRelocationStatus.Ambiguous, null, $"multiple controls matched \"{target.Element.Name}\" in row \"{target.RequestedNearText}\"");

            var anchoredMatch = matches[0];
            if (requireCorroborationWhenNoIds && string.IsNullOrWhiteSpace(target.Element.RuntimeId))
            {
                bool boundsContinuous = Math.Abs(anchoredMatch.ScreenX - target.Element.ScreenX) <= 12 &&
                                        Math.Abs(anchoredMatch.ScreenY - target.Element.ScreenY) <= 12 &&
                                        Math.Abs(anchoredMatch.ScreenW - target.Element.ScreenW) <= 8 &&
                                        Math.Abs(anchoredMatch.ScreenH - target.Element.ScreenH) <= 8;
                if (!boundsContinuous)
                    return (TargetRelocationStatus.Ambiguous, null, $"control \"{target.Element.Name}\" lacks RuntimeId and shifted unexpectedly inside row \"{target.RequestedNearText}\"");
            }

            return (TargetRelocationStatus.Matched, anchoredMatch, "verified by control identity and independent pre-dispatch row anchor");
        }

        if (matches.Count == 0)
            return (TargetRelocationStatus.Missing, null, $"control {target.Element.ControlType} \"{target.Element.Name}\" no longer exists with matching identity in owning window");

        if (matches.Count > 1)
            return (TargetRelocationStatus.Ambiguous, null, $"matched {matches.Count} controls with identical signature for \"{target.Element.Name}\" without unique row anchor");

        // Single surviving match: if siblings originally shared this label and control lacks strong unique identity (AutomationId/RuntimeId),
        // a single surviving sibling or nearby coordinate CANNOT prove identity by itself!
        if (target.SiblingsSharedLabel && !target.HasStrongUniqueIdentity)
            return (TargetRelocationStatus.Stale, null, $"siblings shared label \"{target.Element.Name}\" without strong unique identity; single surviving match cannot establish identity");

        var matchedEl = matches[0];
        if (requireCorroborationWhenNoIds && string.IsNullOrWhiteSpace(target.Element.RuntimeId))
        {
            // Without UIA RuntimeId AND without an independent row/container anchor (near_text),
            // a reused AutomationId, label, and rectangle cannot distinguish the original control from a replacement!
            return (TargetRelocationStatus.Ambiguous, null,
                $"control {target.Element.ControlType} \"{target.Element.Name}\" has no UIA RuntimeId and no independent row/container anchor (near_text); AutomationId and bounds alone cannot confirm post-mutation identity");
        }

        return (TargetRelocationStatus.Matched, matchedEl, "verified uniquely by control identity in owning window");
    }

    private static UiElementInfo? FindClosestElementAtPoint(IReadOnlyList<UiElementInfo> elements, int sx, int sy)
    {
        return elements
            .Where(e => sx >= e.ScreenX - 10 && sx <= e.ScreenX + e.ScreenW + 10 &&
                        sy >= e.ScreenY - 10 && sy <= e.ScreenY + e.ScreenH + 10)
            .OrderBy(e => double.Hypot(e.CenterScreenX - sx, e.CenterScreenY - sy))
            .ThenBy(e => e.ScreenW * e.ScreenH)
            .FirstOrDefault();
    }

    private async Task<IpcResponse> VerifyActionPostconditionAsync(
        JsonElement? args,
        MonitorInfoDto mon,
        ScreenCaptureResult preUi,
        UiElementInfo? preTargetEl,
        ResolvedTargetIdentity? targetIdentity,
        long expectedWindowHandle,
        int sx,
        int sy,
        string dispatchSummary,
        CancellationToken ct,
        CoalescedChangeSubscription? preSubscribedDisp = null,
        CoalescedChangeSubscription? preSubscribedUia = null)
    {
        UpdateBatchVerificationHudIfActive();
        if (TryGetExpectObject(args, out var expectObj))
        {
            var (ok, detail) = await WaitForExpectPostconditionAsync(
                expectObj, mon, sx, sy, preTargetEl, targetIdentity, expectedWindowHandle, ct,
                existingDispScope: preSubscribedDisp, existingUiaSub: preSubscribedUia);
            if (!ok)
                return ErrorResponse($"POSTCONDITION_FAILED: {dispatchSummary} {detail}");
            return OkResponse($"[verified] {dispatchSummary} ({detail})");
        }

        // Natural UIA state transition check (toggle, selection, expand/collapse, or intentional dialog transition)
        // Uses the EXACT same post-mutation identity rule as ensure_checked and explicit expect!
        var postUi = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
        _lastBatchVerifiedUiSnapshot = postUi;

        bool isStateControlTarget = IsToggleOrSelectionControl(targetIdentity?.Element ?? preTargetEl);
        bool controlStateChanged = false;
        if (targetIdentity != null)
        {
            IReadOnlyList<OcrLineInfo> postOcr = Array.Empty<OcrLineInfo>();
            if (!string.IsNullOrWhiteSpace(targetIdentity.RequestedNearText) &&
                string.Equals(targetIdentity.PreDispatchAnchor?.Source, "OCR", StringComparison.Ordinal) &&
                IsOcrPermitted(GetBool(args, "ocr")))
            {
                var ocrRes = await _inspection.CaptureOcrOnlyAsync(mon, ct);
                if (ocrRes.Completeness == OcrCompleteness.Complete)
                    postOcr = ocrRes.Lines;
            }

            var (status, postEl, _) = RelocateIdentityInSnapshot(
                mon, postUi, postOcr, targetIdentity, requireForegroundMatch: false, requireCorroborationWhenNoIds: true);
            if (status == TargetRelocationStatus.Matched && postEl != null)
            {
                controlStateChanged =
                    !string.Equals(targetIdentity.Element.ToggleState, postEl.ToggleState, StringComparison.OrdinalIgnoreCase) ||
                    targetIdentity.Element.IsSelected != postEl.IsSelected ||
                    !string.Equals(targetIdentity.Element.ExpandState, postEl.ExpandState, StringComparison.OrdinalIgnoreCase);
            }
        }
        else if (preTargetEl != null && !string.IsNullOrWhiteSpace(preTargetEl.RuntimeId))
        {
            var postEl = FindMatchingIdentityInLiveSnapshot(preTargetEl, postUi.Elements);
            if (postEl != null)
            {
                controlStateChanged =
                    !string.Equals(preTargetEl.ToggleState, postEl.ToggleState, StringComparison.OrdinalIgnoreCase) ||
                    preTargetEl.IsSelected != postEl.IsSelected ||
                    !string.Equals(preTargetEl.ExpandState, postEl.ExpandState, StringComparison.OrdinalIgnoreCase);
            }
        }

        // Never turn an unrelated window change into proof of a checkbox/toggle/selection transition!
        bool foregroundWindowChanged = (preUi.ForegroundWindow?.Handle ?? 0) != (postUi.ForegroundWindow?.Handle ?? 0);
        bool windowTransitionProvesClick = !isStateControlTarget && foregroundWindowChanged;

        if (controlStateChanged || windowTransitionProvesClick)
            return OkResponse($"[verified] {dispatchSummary}");

        return OkResponse($"[executed_unverified] {dispatchSummary}");
    }

    private async Task<IpcResponse> ExecuteAndVerifyTypeInBatchAsync(JsonElement step, CancellationToken ct)
    {
        var mon = GetCurrentMonitor();
        string desiredText = GetString(step, "text_to_type") ?? GetString(step, "text") ?? string.Empty;
        bool clearFirst = GetBool(step, "clear_first") ?? false;
        bool directUia = GetBool(step, "direct_uia") ?? false;
        bool pressEnter = GetBool(step, "press_enter") ?? false;

        UiElementInfo? preEl = null;
        ResolvedTargetIdentity? preIdentity = null;
        long expectedWinHandle = _inspection.GetForegroundWindowHandle();
        if (HasTypeTargetPoint(step))
        {
            try
            {
                _lastResolvedTargetIdentity = null;
                var (sx, sy, desc, rect) = await ResolveTargetPointAsync(
                    step, ct, "element_id", "x", "y", "element_name", "automation_id", "target_text");
                if (rect.HasValue) _lastFocalTargetRect = rect.Value;
                preIdentity = _lastResolvedTargetIdentity;
                var preUi = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
                preEl = preIdentity?.Element ?? FindClosestElementAtPoint(preUi.Elements, sx, sy);
                expectedWinHandle = preIdentity?.OwningWindowHandle is > 0
                    ? preIdentity.OwningWindowHandle
                    : (preEl?.WindowHandle is > 0 ? preEl.WindowHandle : expectedWinHandle);

                if (preIdentity != null &&
                    preIdentity.PreDispatchAnchor == null &&
                    TryGetExpectObject(step, out var typeExpForAnchor) &&
                    HasControlStateExpectation(typeExpForAnchor))
                {
                    string? expNearPre = GetString(typeExpForAnchor, "near_text");
                    if (!string.IsNullOrWhiteSpace(expNearPre))
                    {
                        var capturedPreAnchor = await CapturePreDispatchAnchorFromSnapshotAsync(
                            mon, preUi, preIdentity, expNearPre!, GetBool(step, "ocr"), ct);
                        if (capturedPreAnchor != null)
                        {
                            preIdentity = preIdentity with
                            {
                                PreDispatchAnchor = capturedPreAnchor,
                                OriginalAnchorRect = preIdentity.OriginalAnchorRect ?? capturedPreAnchor.Rect
                            };
                        }
                    }
                }

                if (!pressEnter && (clearFirst || directUia) && preEl?.Value != null &&
                    !string.Equals(preEl.Value, "[password]", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(preEl.Value, desiredText, StringComparison.Ordinal) &&
                    (!TryGetExpectObject(step, out var preExp) || (IsControlStateOnlyExpectation(preExp) && (string.IsNullOrWhiteSpace(GetString(preExp, "near_text")) || preIdentity?.PreDispatchAnchor != null) && MatchesControlStateExpectation(preEl, preExp))))
                {
                    return OkResponse($"[skipped_already_satisfied] {desc} already has expected value.");
                }
            }
            catch
            {
                // Let HandleTypeAsync report target resolution error cleanly
            }
        }

        bool hasExpect = TryGetExpectObject(step, out var typeExpectObj);
        using var dispScope = hasExpect ? _inspection.ObservationBroker.SubscribeScoped(mon.Index) : null;
        using var uiaSub = hasExpect ? _inspection.SubscribeUiaChanges(mon, expectedWinHandle != 0 ? expectedWinHandle : null) : null;

        var res = await HandleTypeAsync(step, ct, evaluateExpect: false);
        if (!res.Ok) return res;
        UpdateBatchVerificationHudIfActive();

        if (hasExpect)
        {
            int cx = _lastFocalTargetRect.HasValue ? _lastFocalTargetRect.Value.X + _lastFocalTargetRect.Value.W / 2 : mon.X + mon.Width / 2;
            int cy = _lastFocalTargetRect.HasValue ? _lastFocalTargetRect.Value.Y + _lastFocalTargetRect.Value.H / 2 : mon.Y + mon.Height / 2;
            var (ok, detail) = await WaitForExpectPostconditionAsync(
                typeExpectObj, mon, cx, cy, preEl, preIdentity, expectedWinHandle, ct,
                existingDispScope: dispScope, existingUiaSub: uiaSub);
            if (!ok)
                return ErrorResponse($"POSTCONDITION_FAILED: {res.Text} {detail}");
            return OkResponse($"[verified] {res.Text} ({detail})");
        }

        if (!pressEnter && preEl != null)
        {
            var postUi = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
            _lastBatchVerifiedUiSnapshot = postUi;
            UiElementInfo? postEl = preIdentity != null
                ? (RelocateIdentityInSnapshot(mon, postUi, Array.Empty<OcrLineInfo>(), preIdentity, requireForegroundMatch: false, requireCorroborationWhenNoIds: true) is { Status: TargetRelocationStatus.Matched, Element: var matched } ? matched : null)
                : (!string.IsNullOrWhiteSpace(preEl.RuntimeId) ? FindMatchingIdentityInLiveSnapshot(preEl, postUi.Elements) : null);
            if (postEl?.Value != null &&
                !string.Equals(postEl.Value, "[password]", StringComparison.OrdinalIgnoreCase) &&
                ((clearFirst || directUia)
                    ? string.Equals(postEl.Value, desiredText, StringComparison.Ordinal)
                    : !string.Equals(postEl.Value, preEl.Value, StringComparison.Ordinal)))
            {
                return OkResponse($"[verified] {res.Text}");
            }
        }

        return OkResponse($"[executed_unverified] {res.Text}");
    }

    private async Task<IpcResponse> ExecuteAndVerifyWindowsInBatchAsync(JsonElement step, CancellationToken ct)
    {
        string winAct = NormalizeWindowAction(step);
        if (winAct != "list")
        {
            var targetWin = FindMatchingWindowStrict(GetString(step, "title"), GetString(step, "process_name"), GetLong(step, "handle"));
            if (targetWin != null)
            {
                var mon = GetCurrentMonitor();
                bool alreadySatisfied = winAct switch
                {
                    "focus" => targetWin.IsForeground && !targetWin.IsMinimized,
                    "maximize" => targetWin.IsMaximized && !targetWin.IsMinimized,
                    "minimize" => targetWin.IsMinimized,
                    "move_to_framed_monitor" => targetWin.MonitorIndex == mon.Index && !targetWin.IsMinimized &&
                                                (!(GetBool(step, "maximize") ?? false) || targetWin.IsMaximized),
                    _ => false
                };
                if (alreadySatisfied)
                    return OkResponse($"[skipped_already_satisfied] Window \"{targetWin.Title}\" already satisfies '{winAct}'.");
            }
        }

        var res = await HandleWindowsAsync(step, ct);
        if (!res.Ok || winAct == "list") return res;

        if (TryGetExpectObject(step, out var expectObj))
        {
            var mon = GetCurrentMonitor();
            long fg = _inspection.GetForegroundWindowHandle();
            var (ok, detail) = await WaitForExpectPostconditionAsync(expectObj, mon, mon.X + mon.Width / 2, mon.Y + mon.Height / 2, null, null, fg, ct);
            if (!ok)
                return ErrorResponse($"POSTCONDITION_FAILED: {res.Text} {detail}");
            return OkResponse($"[verified] {res.Text} ({detail})");
        }

        return OkResponse($"[verified] {res.Text}");
    }

    private async Task<IpcResponse> ExecuteAndTagStepAsync(
        JsonElement step,
        Func<Task<IpcResponse>> runner,
        string defaultTag,
        CancellationToken ct)
    {
        bool hasExpect = TryGetExpectObject(step, out var expectObj);
        var preMon = GetCurrentMonitor();
        long preFg = _inspection.GetForegroundWindowHandle();
        using var dispScope = hasExpect ? _inspection.ObservationBroker.SubscribeScoped(preMon.Index) : null;
        using var uiaSub = hasExpect ? _inspection.SubscribeUiaChanges(preMon, preFg != 0 ? preFg : null) : null;

        var res = await runner();
        if (!res.Ok) return res;
        UpdateBatchVerificationHudIfActive();

        if (hasExpect)
        {
            var mon = GetCurrentMonitor();
            int cx = _lastFocalTargetRect.HasValue ? _lastFocalTargetRect.Value.X + _lastFocalTargetRect.Value.W / 2 : mon.X + mon.Width / 2;
            int cy = _lastFocalTargetRect.HasValue ? _lastFocalTargetRect.Value.Y + _lastFocalTargetRect.Value.H / 2 : mon.Y + mon.Height / 2;
            long fg = _inspection.GetForegroundWindowHandle();
            var (ok, detail) = await WaitForExpectPostconditionAsync(
                expectObj, mon, cx, cy, null, null, fg, ct,
                existingDispScope: mon.Index == preMon.Index ? dispScope : null,
                existingUiaSub: mon.Index == preMon.Index ? uiaSub : null);
            if (!ok)
                return ErrorResponse($"POSTCONDITION_FAILED: {res.Text} {detail}");
            return OkResponse($"[verified] {res.Text} ({detail})");
        }

        string txt = res.Text ?? "OK";
        if (txt.StartsWith("[", StringComparison.Ordinal))
            return res;

        return OkResponse($"[{defaultTag}] {txt}");
    }

    private async Task<(bool Satisfied, string Detail)> WaitForExpectPostconditionAsync(
        JsonElement exp,
        MonitorInfoDto mon,
        int targetSx,
        int targetSy,
        UiElementInfo? referenceElement,
        ResolvedTargetIdentity? targetIdentity,
        long expectedWindowHandle,
        CancellationToken ct,
        bool? allowOcrOverride = null,
        CoalescedChangeSubscription? existingDispScope = null,
        CoalescedChangeSubscription? existingUiaSub = null)
    {
        int timeoutMs = Math.Clamp(GetInt(exp, "timeout_ms") ?? 1500, 100, 20000);
        long startMs = _clock.ElapsedMs;
        long deadlineMs = startMs + timeoutMs;
        int pollMs = SpeedProfile == SpeedProfile.Hyperdrive ? 45 : 70;
        string lastReason = "postcondition not yet met";

        string? expWindowTitle = GetString(exp, "window_title");
        string? expElementName = GetString(exp, "element_name");
        string? expElementAbsent = GetString(exp, "element_absent");
        string? expControlType = GetString(exp, "control_type");
        string? expAutoId = GetString(exp, "automation_id");
        string? expText = GetString(exp, "text");
        string? expTextAbsent = GetString(exp, "text_absent");
        string? expNearText = GetString(exp, "near_text") ?? targetIdentity?.RequestedNearText;

        bool needsControlCheck =
            GetBool(exp, "checked").HasValue ||
            !string.IsNullOrWhiteSpace(GetString(exp, "toggle_state")) ||
            GetBool(exp, "selected").HasValue ||
            GetBool(exp, "expanded").HasValue ||
            !string.IsNullOrWhiteSpace(GetString(exp, "expand_state")) ||
            HasExplicitProperty(exp, "value") ||
            !string.IsNullOrWhiteSpace(GetString(exp, "value_contains"));

        bool ocrAllowed = IsOcrPermitted(allowOcrOverride);
        bool requiresOcrText = !string.IsNullOrWhiteSpace(expText) || !string.IsNullOrWhiteSpace(expTextAbsent);

        // Missing, disabled, partial, or failed OCR cannot prove text presence or text_absent!
        if (!string.IsNullOrWhiteSpace(expTextAbsent) && !ocrAllowed)
            return (false, "OCR_UNAVAILABLE: Missing or disabled OCR cannot prove text_absent.");

        using var ownedDispScope = existingDispScope == null ? _inspection.ObservationBroker.SubscribeScoped(mon.Index) : null;
        using var ownedUiaSub = existingUiaSub == null ? _inspection.SubscribeUiaChanges(mon, expectedWindowHandle != 0 ? expectedWindowHandle : null) : null;
        var dispScope = existingDispScope ?? ownedDispScope;
        var uiaSub = existingUiaSub ?? ownedUiaSub;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            EnsureSideEffectAuthorized(requireWrite: false);

            bool ok = true;
            var details = new List<string>(4);

            var ui = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);

            // 1. Resolve target window scope so unrelated background windows cannot satisfy window/row/control/text expectations!
            long? scopedWinHandle = null;
            Win32.RECT? scopedWinBounds = null;
            if (!string.IsNullOrWhiteSpace(expWindowTitle))
            {
                var win = ui.Windows.FirstOrDefault(w => !w.IsMinimized && TargetResolutionEngine.WindowTitleMatchesExpected(w.Title, expWindowTitle));
                if (win == null)
                {
                    ok = false;
                    lastReason = $"expected window \"{expWindowTitle}\" not visible";
                }
                else
                {
                    scopedWinHandle = win.Handle;
                    scopedWinBounds = ToWindowRect(win);
                    details.Add($"window=\"{win.Title}\"");
                }
            }
            else
            {
                long preferHandle = targetIdentity?.OwningWindowHandle is > 0
                    ? targetIdentity.OwningWindowHandle
                    : (expectedWindowHandle != 0 ? expectedWindowHandle : (ui.ForegroundWindow?.Handle ?? 0));
                if (preferHandle != 0)
                {
                    var win = ui.Windows.FirstOrDefault(w => w.Handle == preferHandle && !w.IsMinimized) ?? ui.ForegroundWindow;
                    if (win != null && !win.IsMinimized)
                    {
                        scopedWinHandle = win.Handle;
                        scopedWinBounds = ToWindowRect(win);
                    }
                }
            }

            // 2. Gather OCR ONLY when required and permitted (checking for OCR failure before trusting absence)
            List<OcrLineInfo> ocr = new();
            bool ocrCompleteAndValid = false;
            UiElementInfo? anchorExcludeTarget = needsControlCheck ? (targetIdentity?.Element ?? referenceElement) : null;
            bool needOcrForAnchor = ok && !string.IsNullOrWhiteSpace(expNearText) &&
                                    CollectScopedAnchors(ui.Elements, Array.Empty<OcrLineInfo>(), expNearText!, scopedWinHandle, scopedWinBounds, excludeTarget: anchorExcludeTarget).Count == 0;

            if (ok && (requiresOcrText || needOcrForAnchor))
            {
                if (!ocrAllowed)
                {
                    if (!string.IsNullOrWhiteSpace(expTextAbsent))
                    {
                        ok = false;
                        lastReason = "OCR_UNAVAILABLE: Disabled or unavailable OCR cannot prove text_absent";
                    }
                    else if (!string.IsNullOrWhiteSpace(expText))
                    {
                        ok = false;
                        lastReason = $"OCR_UNAVAILABLE: Cannot verify expected OCR text \"{expText}\" while OCR is disabled";
                    }
                }
                else
                {
                    var (lines, _, backend, ocrCompleteness) = await _inspection.CaptureOcrOnlyAsync(mon, ct);
                    if (ocrCompleteness != OcrCompleteness.Complete ||
                        string.Equals(backend, "OCR-Failed", StringComparison.OrdinalIgnoreCase))
                    {
                        ocrCompleteAndValid = false;
                        string failPrefix = ocrCompleteness switch
                        {
                            OcrCompleteness.Partial => "OCR_PARTIAL: Partial OCR cannot prove",
                            OcrCompleteness.Unavailable => "OCR_UNAVAILABLE: Unavailable OCR cannot prove",
                            _ => "OCR_FAILED: Failed OCR cannot prove"
                        };
                        if (!string.IsNullOrWhiteSpace(expTextAbsent))
                        {
                            ok = false;
                            lastReason = $"{failPrefix} text_absent (backend={backend}, completeness={ocrCompleteness})";
                        }
                        else if (!string.IsNullOrWhiteSpace(expText))
                        {
                            ok = false;
                            lastReason = $"{failPrefix} text \"{expText}\" (backend={backend}, completeness={ocrCompleteness})";
                        }
                    }
                    else
                    {
                        ocr = lines;
                        ocrCompleteAndValid = true;
                        _lastOcrLines = lines;
                        _lastOcrMonitorIndex = mon.Index;
                        _lastOcrCaptureMs = _clock.ElapsedMs;
                    }
                }
            }

            // 3. Resolve row anchor inside scoped window if near_text is active
            (int ScreenX, int ScreenY, int ScreenW, int ScreenH)? liveAnchor = null;
            if (ok && !string.IsNullOrWhiteSpace(expNearText))
            {
                var anchors = CollectScopedAnchors(ui.Elements, ocr, expNearText!, scopedWinHandle, scopedWinBounds, excludeTarget: anchorExcludeTarget);
                if (anchors.Count == 0)
                {
                    ok = false;
                    lastReason = $"expected independent row anchor \"{expNearText}\" not visible in target window";
                }
                else if (anchors.Count > 1)
                {
                    ok = false;
                    lastReason = $"row anchor \"{expNearText}\" is ambiguous ({anchors.Count} matches) in target window";
                }
                else
                {
                    liveAnchor = anchors[0];
                }
            }

            // 4. Verify target control state strictly by preserved identity (never falling back to an unrelated control at coordinates!)
            if (ok && needsControlCheck)
            {
                UiElementInfo? liveCtrl = null;
                string relocFail = "target control no longer present with matching identity";
                if (targetIdentity != null)
                {
                    var effectiveTargetIdentity = (!string.IsNullOrWhiteSpace(expNearText) && string.IsNullOrWhiteSpace(targetIdentity.RequestedNearText))
                        ? targetIdentity with { RequestedNearText = expNearText }
                        : targetIdentity;
                    var (rStatus, rEl, rReason) = RelocateIdentityInSnapshot(
                        mon, ui, ocr, effectiveTargetIdentity, requireForegroundMatch: false, requireCorroborationWhenNoIds: true);
                    if (rStatus == TargetRelocationStatus.Matched) liveCtrl = rEl;
                    else relocFail = rReason;
                }
                else if (referenceElement != null)
                {
                    if (!string.IsNullOrWhiteSpace(referenceElement.RuntimeId))
                        liveCtrl = FindMatchingIdentityInLiveSnapshot(referenceElement, ui.Elements);
                    else
                        relocFail = $"control {referenceElement.ControlType} \"{referenceElement.Name}\" has no UIA RuntimeId or pre-dispatch anchor";
                }
                else
                {
                    relocFail = "target control identity was not established before dispatch";
                }

                if (liveCtrl == null || !MatchesControlStateExpectation(liveCtrl, exp))
                {
                    ok = false;
                    lastReason = liveCtrl == null
                        ? relocFail
                        : $"control \"{liveCtrl.Name}\" state (toggle={liveCtrl.ToggleState ?? "n/a"}, selected={liveCtrl.IsSelected?.ToString() ?? "n/a"}, valueLen={liveCtrl.Value?.Length ?? 0}) did not match expect";
                }
                else
                {
                    details.Add($"control \"{liveCtrl.Name}\" state matched");
                }
            }

            // 5. Evaluate element_name, element_absent, text, text_absent jointly within the SAME window + row scope!
            if (ok && !string.IsNullOrWhiteSpace(expElementName))
            {
                var matches = TargetResolutionEngine.FindStrictUiaMatches(ui.Elements, expElementName, expAutoId, expControlType, scopedWinHandle, scopedWinBounds, matchElementValue: true);
                if (liveAnchor.HasValue)
                    matches = TargetResolutionEngine.FilterByAnchorRowOrContainer(matches, liveAnchor.Value, e => (e.CenterScreenX, e.CenterScreenY, e.ScreenH));
                if (matches.Count == 0) { ok = false; lastReason = $"expected element \"{expElementName}\" not found in target scope"; }
                else details.Add($"element \"{expElementName}\" present");
            }

            if (ok && !string.IsNullOrWhiteSpace(expElementAbsent))
            {
                var matches = TargetResolutionEngine.FindStrictUiaMatches(ui.Elements, expElementAbsent, null, null, scopedWinHandle, scopedWinBounds, matchElementValue: true);
                if (liveAnchor.HasValue)
                    matches = TargetResolutionEngine.FilterByAnchorRowOrContainer(matches, liveAnchor.Value, e => (e.CenterScreenX, e.CenterScreenY, e.ScreenH));
                if (matches.Count > 0) { ok = false; lastReason = $"element \"{expElementAbsent}\" is still present in target scope"; }
                else details.Add($"element \"{expElementAbsent}\" absent");
            }

            if (ok && !string.IsNullOrWhiteSpace(expText))
            {
                var txtMatches = TargetResolutionEngine.FindStrictOcrMatches(ocr, expText, scopedWinBounds);
                if (liveAnchor.HasValue)
                    txtMatches = TargetResolutionEngine.FilterByAnchorRowOrContainer(txtMatches, liveAnchor.Value, m => (m.CenterScreenX, m.CenterScreenY, m.ScreenH));
                if (txtMatches.Count == 0) { ok = false; lastReason = $"expected OCR text \"{expText}\" not visible in target window"; }
                else details.Add($"text \"{expText}\" visible");
            }

            if (ok && !string.IsNullOrWhiteSpace(expTextAbsent))
            {
                if (!ocrCompleteAndValid)
                {
                    ok = false;
                    lastReason = "OCR_UNAVAILABLE: Missing, disabled, partial, or failed OCR cannot prove text_absent";
                }
                else
                {
                    var txtMatches = TargetResolutionEngine.FindStrictOcrMatches(ocr, expTextAbsent, scopedWinBounds);
                    if (liveAnchor.HasValue)
                        txtMatches = TargetResolutionEngine.FilterByAnchorRowOrContainer(txtMatches, liveAnchor.Value, m => (m.CenterScreenX, m.CenterScreenY, m.ScreenH));
                    if (txtMatches.Count > 0) { ok = false; lastReason = $"OCR text \"{expTextAbsent}\" is still visible in target window"; }
                    else details.Add($"text \"{expTextAbsent}\" absent");
                }
            }

            if (ok && _clock.ElapsedMs <= deadlineMs)
            {
                ct.ThrowIfCancellationRequested();
                EnsureSideEffectAuthorized(requireWrite: false);
                _lastBatchVerifiedUiSnapshot = ui;
                return (true, string.Join(", ", details));
            }

            // Recheck deadline immediately after every observation
            long rem = deadlineMs - _clock.ElapsedMs;
            if (rem <= 0) break;
            await CoalescedChangeSubscription.WaitForAnySignalOrPollSliceAsync(
                _clock, uiaSub, dispScope, (int)Math.Min(pollMs, rem), ct);
        }

        return (false, $"Unmet expect after {timeoutMs}ms: {lastReason}.");
    }

    private static readonly string[] CredentialOrApprovalTitleCues =
    {
        "windows security", "user account control", "sign in", "log in", "login",
        "authentication", "two-factor", "2fa", "mfa", "verification code", "enter pin",
        "enter password", "administrator approval", "permission required"
    };

    private (string Reason, string SafeNextAction, (int X, int Y, int W, int H)? FocalRect, bool SuppressImage)? CheckUnexpectedModalOrPromptBeforeStep(
        int stepIndex,
        string action,
        JsonElement step,
        long workingWindowHandle,
        bool baselineHadPassword,
        ScreenCaptureResult? prefetchedUi = null)
    {
        if (action is "wait" or "highlight")
            return null;

        var mon = GetCurrentMonitor();
        var ui = (prefetchedUi != null && prefetchedUi.Monitor.Index == mon.Index)
            ? prefetchedUi
            : _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
        var fg = ui.ForegroundWindow;

        // 1. Elevated / UIPI window check
        if (fg != null && fg.IsElevated && !Win32.CurrentProcessIsElevated && IsMutatingBatchStep(action, step))
        {
            return (
                $"UNEXPECTED_ELEVATED_PROMPT: Active window \"{fg.Title}\" ({fg.ProcessName}) is running elevated (Admin/UIPI); blocked remaining batch steps.",
                "Call desktop_pause_for_user and ask the user to review or complete the elevated prompt.",
                (fg.X, fg.Y, fg.Width, fg.Height),
                SuppressImage: true);
        }

        // 2. Newly surfaced password / credential / MFA prompt check
        bool hasPasswordControl = ui.Elements.Any(e => string.Equals(e.Value, "[password]", StringComparison.OrdinalIgnoreCase));
        bool fgHasCredentialCue = fg != null && CredentialOrApprovalTitleCues.Any(cue => fg.Title.Contains(cue, StringComparison.OrdinalIgnoreCase));

        if ((hasPasswordControl && (!baselineHadPassword || stepIndex > 0)) || (stepIndex > 0 && fgHasCredentialCue))
        {
            string winDesc = fg != null ? $"\"{fg.Title}\" ({fg.ProcessName})" : "active screen";
            return (
                $"UNEXPECTED_CREDENTIAL_PROMPT: Credential, login, MFA, or security approval prompt detected on {winDesc}; blocked remaining batch steps.",
                "Call desktop_pause_for_user so the user can enter credentials or approve directly.",
                fg != null ? (fg.X, fg.Y, fg.Width, fg.Height) : null,
                SuppressImage: true);
        }

        // 3. Unexpected foreground modal window mid-batch
        if (stepIndex > 0 && fg != null && workingWindowHandle != 0 && fg.Handle != workingWindowHandle)
        {
            string? explicitStepWin = GetString(step, "window_title") ?? GetString(step, "title");
            string? explicitStepProc = GetString(step, "process_name");
            long? explicitStepHandle = GetLong(step, "handle");

            bool stepExplicitlyTargetsFg =
                (explicitStepHandle.HasValue && explicitStepHandle.Value == fg.Handle) ||
                (!string.IsNullOrWhiteSpace(explicitStepWin) && TargetResolutionEngine.WindowTitleMatchesExpected(fg.Title, explicitStepWin)) ||
                (!string.IsNullOrWhiteSpace(explicitStepProc) && action is "windows" or "window" or "wait_for" && TargetResolutionEngine.ProcessNameMatchesExpected(fg.ProcessName, explicitStepProc));

            if (!stepExplicitlyTargetsFg)
            {
                return (
                    $"UNEXPECTED_MODAL: Foreground changed unexpectedly to \"{fg.Title}\" ({fg.ProcessName}, handle={fg.Handle}) while batch expected handle={workingWindowHandle}; blocked remaining steps.",
                    "Inspect the unexpected dialog/modal (or call desktop_pause_for_user if it requires user confirmation) before continuing.",
                    (fg.X, fg.Y, fg.Width, fg.Height),
                    SuppressImage: hasPasswordControl || fgHasCredentialCue);
            }
        }

        return null;
    }

    private bool IsSessionAuthorizedForRecoveryCapture()
    {
        if (Volatile.Read(ref _syncStopSignal) != 0)
            return false;

        lock (_stateLock)
        {
            return _state == SessionState.Active &&
                   !_pausedByUserTakeover &&
                   !_pausedForCredentialHandoff &&
                   !_clientDisconnectedStop;
        }
    }

    private async Task<IpcResponse> BuildStructuredBatchFailureAsync(
        JsonElement? batchArgs,
        int stepIndex,
        int totalSteps,
        string action,
        IReadOnlyList<int> completedNums,
        string completedSummary,
        string reason,
        string safeNextAction,
        (int X, int Y, int W, int H)? focalRect,
        bool screenshotAfter,
        bool includeImage,
        bool anyClickInBatch,
        CancellationToken ct)
    {
        var mon = GetCurrentMonitor();
        var liveUi = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
        string fgSummary = liveUi.ForegroundWindow != null
            ? $"Active window: \"{liveUi.ForegroundWindow.Title}\" ({liveUi.ForegroundWindow.ProcessName}, handle={liveUi.ForegroundWindow.Handle})"
            : "Active window: (none)";

        var topControls = liveUi.Elements.Take(6)
            .Select(e => $"{e.ControlType} \"{e.Name}\"{FormatElementStates(e)}")
            .ToList();
        string observedState = topControls.Count > 0
            ? $"{fgSummary}; visible controls ({liveUi.Elements.Count} total): {string.Join(", ", topControls)}"
            : $"{fgSummary}; visible UIA controls: 0";

        string legacyLead = completedNums.Count > 0
            ? $"Batch stopped at step {stepIndex + 1} ({action}): {reason}"
            : $"Batch failed at step 1 ({action}): {reason}";

        var sb = new StringBuilder();
        sb.AppendLine(legacyLead);
        sb.AppendLine($"Failed step: Step {stepIndex + 1} of {totalSteps} ({action})");
        sb.AppendLine($"Completed steps: {(completedNums.Count > 0 ? string.Join(", ", completedNums) : "none")}");
        if (!string.IsNullOrWhiteSpace(completedSummary))
        {
            sb.Append(completedSummary.TrimEnd());
            sb.AppendLine();
        }
        sb.AppendLine($"Reason: {reason}");
        sb.AppendLine($"Observed state: {observedState}");
        sb.AppendLine($"Safe next action: {safeNextAction}");

        bool hasSensitiveScreen =
            liveUi.Elements.Any(e => string.Equals(e.Value, "[password]", StringComparison.OrdinalIgnoreCase)) ||
            (liveUi.ForegroundWindow != null &&
             CredentialOrApprovalTitleCues.Any(cue => liveUi.ForegroundWindow.Title.Contains(cue, StringComparison.OrdinalIgnoreCase))) ||
            reason.Contains("CREDENTIAL", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("PAUSED_FOR_USER_HANDOFF", StringComparison.OrdinalIgnoreCase);

        bool canAttachImage = screenshotAfter && includeImage && !hasSensitiveScreen && IsSessionAuthorizedForRecoveryCapture();
        if (!screenshotAfter || !IsSessionAuthorizedForRecoveryCapture())
        {
            return ErrorResponse(sb.ToString().TrimEnd());
        }

        if (canAttachImage && focalRect.HasValue)
        {
            var r = focalRect.Value;
            int pad = 180;
            int cropL = Math.Clamp(r.X - mon.X - pad, 0, Math.Max(0, mon.Width - 200));
            int cropT = Math.Clamp(r.Y - mon.Y - pad, 0, Math.Max(0, mon.Height - 160));
            int cropR = Math.Clamp(r.X - mon.X + Math.Max(40, r.W) + pad, cropL + 160, mon.Width);
            int cropB = Math.Clamp(r.Y - mon.Y + Math.Max(30, r.H) + pad, cropT + 120, mon.Height);
            int cropW = cropR - cropL;
            int cropH = cropB - cropT;

            if (cropW >= 120 && cropH >= 100 && (cropW < mon.Width || cropH < mon.Height))
            {
                int startId = ReserveStartingElementId();
                var cropCap = await _inspection.CaptureMonitorAsync(
                    mon,
                    annotate: GetBool(batchArgs, "annotate"),
                    includeUiTree: true,
                    includeImage: true,
                    fullResolution: false,
                    profile: SpeedProfile,
                    showGrid: true,
                    runOcr: GetBool(batchArgs, "ocr") ?? _activeBatchOcrOverride,
                    enableAutoOcr: EnableNativeOcr,
                    regionX: cropL,
                    regionY: cropT,
                    regionW: cropW,
                    regionH: cropH,
                    previousImageCapture: null,
                    lastClickMarker: anyClickInBatch ? _lastClickScreenPoint : null,
                    startingElementId: startId,
                    ct: ct);

                // Stage 2: Register crop origin, scale, monitor, and IDs together BEFORE returning it!
                RegisterImageCapture(cropCap, mon, registerUiIds: true);
                if (cropCap.OcrRan)
                {
                    _lastOcrLines = cropCap.OcrLines;
                    _lastOcrMonitorIndex = mon.Index;
                    _lastOcrCaptureMs = _clock.ElapsedMs;
                }

                string cropMeta = FormatScreenMetadata(cropCap, includeUiTree: true, includeImageInfo: true, cropCap.CaptureMs);
                return new IpcResponse
                {
                    Ok = false,
                    Error = $"{sb.ToString().TrimEnd()}\n---\n{cropMeta}",
                    ImageBase64 = cropCap.ImageBase64,
                    ImageMimeType = cropCap.ImageMimeType
                };
            }
        }

        if (!canAttachImage && !IsOcrPermitted(GetBool(batchArgs, "ocr")))
        {
            int nextId = ReserveStartingElementId();
            foreach (var el in liveUi.Elements) el.Id = nextId++;
            RegisterUiSnapshotGeneration(liveUi, mon);
            string uiOnlyMeta = FormatScreenMetadata(liveUi, includeUiTree: true, includeImageInfo: false, liveUi.UiaMs);
            return ErrorResponse($"{sb.ToString().TrimEnd()}\n---\n{uiOnlyMeta}");
        }

        var safeDict = new Dictionary<string, object?> { ["include_image"] = canAttachImage };
        bool? batchOcr = GetBool(batchArgs, "ocr") ?? _activeBatchOcrOverride;
        if (batchOcr.HasValue) safeDict["ocr"] = batchOcr.Value;
        bool? batchAnn = GetBool(batchArgs, "annotate");
        if (batchAnn.HasValue) safeDict["annotate"] = batchAnn.Value;
        bool? batchGrid = GetBool(batchArgs, "grid");
        if (batchGrid.HasValue) safeDict["grid"] = batchGrid.Value;
        JsonElement? safeArgs = JsonSerializer.SerializeToElement(safeDict);

        var recovery = await HandleSeeScreenAsync(safeArgs, ct, skipWaitStable: true, lastClickMarker: anyClickInBatch ? _lastClickScreenPoint : null, isFollowUpCapture: true);
        return new IpcResponse
        {
            Ok = false,
            Error = $"{sb.ToString().TrimEnd()}\n---\n{recovery.Text}",
            ImageBase64 = canAttachImage ? recovery.ImageBase64 : null,
            ImageMimeType = canAttachImage ? recovery.ImageMimeType : null
        };
    }

    private async Task<string> BuildCompactChangesOnlySummaryAsync(
        MonitorInfoDto mon,
        ScreenCaptureResult? preUi,
        IReadOnlyList<OcrLineInfo> preOcr,
        bool allowOcr,
        ScreenCaptureResult? reusableFreshUi,
        CancellationToken ct)
    {
        int startId = ReserveStartingElementId();
        ScreenCaptureResult postUi;
        if (reusableFreshUi != null && reusableFreshUi.Monitor.Index == mon.Index)
        {
            postUi = reusableFreshUi;
            int idCursor = startId;
            foreach (var el in postUi.Elements)
                el.Id = idCursor++;
        }
        else
        {
            postUi = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startId);
        }
        RegisterUiSnapshotGeneration(postUi, mon);

        List<OcrLineInfo> postOcr = new();
        bool postOcrComplete = false;
        if (allowOcr && EnableNativeOcr && _inspection.NativeOcrAvailable)
        {
            var postOcrRes = await _inspection.CaptureOcrOnlyAsync(mon, ct);
            if (postOcrRes.Completeness == OcrCompleteness.Complete)
            {
                postOcr = postOcrRes.Lines;
                postOcrComplete = true;
            }
        }
        if (postOcrComplete && postOcr.Count > 0)
        {
            _lastOcrLines = postOcr;
            _lastOcrMonitorIndex = mon.Index;
            _lastOcrCaptureMs = _clock.ElapsedMs;
        }
        postUi.OcrRan = postOcrComplete && postOcr.Count > 0;
        postUi.OcrCompleteness = postOcrComplete ? OcrCompleteness.Complete : (allowOcr ? OcrCompleteness.Failed : OcrCompleteness.Unavailable);
        postUi.OcrLines = postOcr;

        var curGeom = (mon.X, mon.Y, mon.Width, mon.Height);
        _changesBaseline = new ScopedChangesBaseline(
            _currentSessionId,
            mon.Index,
            curGeom,
            postUi.ForegroundWindow?.Handle ?? 0,
            postUi,
            postOcr);

        if (preUi == null || preUi.Monitor.Index != mon.Index)
        {
            return FormatCompactFreshSnapshot(postUi, includeUiTree: true, includeImageInfo: false, postUi.UiaMs,
                "monitor or baseline scope changed, returning fresh compact baseline");
        }

        return FormatChangesOnlyDiff(postUi, postOcr, preUi, preOcr, includeImageInfo: false, postUi.UiaMs);
    }

    private static string FormatCompactFreshSnapshot(
        ScreenCaptureResult cap,
        bool includeUiTree,
        bool includeImageInfo,
        long elapsedMs,
        string fallbackReason)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Compact snapshot on {cap.Monitor.Label} ({fallbackReason}; {elapsedMs}ms):");

        string? warning = !string.IsNullOrEmpty(cap.ElevatedForegroundWarning)
            ? cap.ElevatedForegroundWarning
            : (cap.ForegroundWindow is { IsElevated: true } && !Win32.CurrentProcessIsElevated
                ? $"ELEVATED WINDOW (UIPI): Active window \"{cap.ForegroundWindow.Title}\" ({cap.ForegroundWindow.ProcessName}) is running as Administrator."
                : null);
        if (!string.IsNullOrEmpty(warning))
            sb.AppendLine($"WARNING: {warning}");

        if (includeImageInfo)
            sb.AppendLine($"Screenshot image size: {cap.ImageWidth}x{cap.ImageHeight}");

        if (cap.ForegroundWindow != null)
        {
            string elevTag = (cap.ForegroundWindow.IsElevated && !Win32.CurrentProcessIsElevated) ? " [ADMIN/UIPI]" : "";
            sb.AppendLine($"Active window: \"{cap.ForegroundWindow.Title}\" ({cap.ForegroundWindow.ProcessName}){elevTag}");
        }

        if (includeUiTree)
        {
            if (cap.Elements.Count > 0)
            {
                int takeEls = Math.Min(30, cap.Elements.Count);
                sb.AppendLine($"UI elements ({takeEls} of {cap.Elements.Count}):");
                foreach (var el in cap.Elements.Take(takeEls))
                {
                    string namePart = !string.IsNullOrEmpty(el.Name) ? $" \"{el.Name}\"" : "";
                    string statePart = FormatElementStates(el);
                    sb.AppendLine($"  [{el.Id}] {el.ControlType}{namePart}{statePart} @({el.CenterImageX},{el.CenterImageY})");
                }
            }
            else
            {
                sb.AppendLine("UI elements: (none exposed via UIA)");
            }
        }

        if (cap.OcrRan && cap.OcrLines.Count > 0)
        {
            var uniqueOcr = FilterRedundantOcrLines(cap.OcrLines, cap.Elements);
            int takeOcr = Math.Min(30, uniqueOcr.Count);
            sb.AppendLine($"OCR lines ({takeOcr} of {uniqueOcr.Count}):");
            foreach (var line in uniqueOcr.Take(takeOcr))
            {
                string txt = line.Text.Length > 90 ? line.Text[..90] + "…" : line.Text;
                sb.AppendLine($"  \"{txt}\" @({line.CenterImageX},{line.CenterImageY})");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string FormatChangesOnlyDiff(
        ScreenCaptureResult postUi,
        IReadOnlyList<OcrLineInfo> postOcr,
        ScreenCaptureResult preUi,
        IReadOnlyList<OcrLineInfo> preOcr,
        bool includeImageInfo,
        long elapsedMs)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Changes-only summary on {postUi.Monitor.Label} ({elapsedMs}ms):");

        string? warning = !string.IsNullOrEmpty(postUi.ElevatedForegroundWarning)
            ? postUi.ElevatedForegroundWarning
            : (postUi.ForegroundWindow is { IsElevated: true } && !Win32.CurrentProcessIsElevated
                ? $"ELEVATED WINDOW (UIPI): Active window \"{postUi.ForegroundWindow.Title}\" ({postUi.ForegroundWindow.ProcessName}) is running as Administrator."
                : null);
        if (!string.IsNullOrEmpty(warning))
            sb.AppendLine($"WARNING: {warning}");

        if (includeImageInfo)
        {
            string gridNote = postUi.GridOverlayDrawn ? $" | {postUi.GridSpacingPx}px dual-contrast ruler grid: ON" : "";
            string cropNote = postUi.IsCropped ? " | [ZOOMED REGION CROP]" : "";
            sb.AppendLine($"Screenshot image size: {postUi.ImageWidth}x{postUi.ImageHeight}{gridNote}{cropNote}");
        }

        string prevFg = preUi.ForegroundWindow != null ? $"\"{preUi.ForegroundWindow.Title}\" ({preUi.ForegroundWindow.ProcessName})" : "(none)";
        string currFg = postUi.ForegroundWindow != null ? $"\"{postUi.ForegroundWindow.Title}\" ({postUi.ForegroundWindow.ProcessName})" : "(none)";
        bool fgHandleChanged = (preUi.ForegroundWindow?.Handle ?? 0) != (postUi.ForegroundWindow?.Handle ?? 0);
        if (!string.Equals(prevFg, currFg, StringComparison.Ordinal) || fgHandleChanged)
            sb.AppendLine($"Active window changed: {prevFg} -> {currFg}");
        else
            sb.AppendLine($"Active window: {currFg} (unchanged)");

        // Track opened / closed windows on this monitor
        static string WinSig(WindowInfoDto w) => $"{w.Handle}|{w.Title}|{w.ProcessName}|{w.IsMinimized}";
        var preWinSet = preUi.Windows.Select(WinSig).ToHashSet(StringComparer.Ordinal);
        var postWinSet = postUi.Windows.Select(WinSig).ToHashSet(StringComparer.Ordinal);
        var openedWins = postUi.Windows.Where(w => !preWinSet.Contains(WinSig(w)) && w.Handle != (postUi.ForegroundWindow?.Handle ?? 0)).Take(5).ToList();
        var closedWins = preUi.Windows.Where(w => !postWinSet.Contains(WinSig(w)) && w.Handle != (preUi.ForegroundWindow?.Handle ?? 0)).Take(5).ToList();
        if (openedWins.Count > 0)
            sb.AppendLine($"Opened/updated windows: {string.Join(", ", openedWins.Select(w => $"\"{w.Title}\" ({w.ProcessName})"))}");
        if (closedWins.Count > 0)
            sb.AppendLine($"Closed windows: {string.Join(", ", closedWins.Select(w => $"\"{w.Title}\" ({w.ProcessName})"))}");

        // Scoped control identity + multiset matching preserves duplicate rows, state changes, and duplicate-row removals!
        static string SafeVal(UiElementInfo e) =>
            string.Equals(e.Value, "[password]", StringComparison.OrdinalIgnoreCase) ? "[password]" : (e.Value ?? string.Empty);
        static string ExactStateKey(UiElementInfo e) =>
            $"{e.WindowHandle}|{e.ControlType}|{e.Name}|{e.AutomationId}|{e.RuntimeId}|{SafeVal(e)}|{FormatElementStates(e)}";
        static string IdentityKey(UiElementInfo e) =>
            $"{e.WindowHandle}|{e.ControlType}|{e.Name}|{e.AutomationId}|{e.RuntimeId}";

        var preBuckets = new Dictionary<string, List<UiElementInfo>>(StringComparer.Ordinal);
        foreach (var preEl in preUi.Elements)
        {
            string key = ExactStateKey(preEl);
            if (!preBuckets.TryGetValue(key, out var list))
            {
                list = new List<UiElementInfo>(2);
                preBuckets[key] = list;
            }
            list.Add(preEl);
        }

        var unmatchedPost = new List<UiElementInfo>();
        foreach (var postEl in postUi.Elements)
        {
            string key = ExactStateKey(postEl);
            if (preBuckets.TryGetValue(key, out var list) && list.Count > 0)
            {
                int bestIdx = 0;
                double bestDist = double.MaxValue;
                for (int idx = 0; idx < list.Count; idx++)
                {
                    double d = double.Hypot(list[idx].CenterScreenX - postEl.CenterScreenX, list[idx].CenterScreenY - postEl.CenterScreenY);
                    if (d < bestDist) { bestDist = d; bestIdx = idx; }
                }
                list.RemoveAt(bestIdx);
            }
            else
            {
                unmatchedPost.Add(postEl);
            }
        }

        var unmatchedPre = new List<UiElementInfo>();
        foreach (var kv in preBuckets)
            unmatchedPre.AddRange(kv.Value);

        // Pair state-changed controls with their own pre-element by scoped identity so state changes aren't double-counted as removals
        var changedDescriptions = new List<(UiElementInfo El, string? PriorState)>(unmatchedPost.Count);
        foreach (var postEl in unmatchedPost)
        {
            string idKey = IdentityKey(postEl);
            int bestIdx = -1;
            double bestDist = double.MaxValue;
            for (int idx = 0; idx < unmatchedPre.Count; idx++)
            {
                if (!string.Equals(IdentityKey(unmatchedPre[idx]), idKey, StringComparison.Ordinal))
                    continue;
                double d = double.Hypot(unmatchedPre[idx].CenterScreenX - postEl.CenterScreenX, unmatchedPre[idx].CenterScreenY - postEl.CenterScreenY);
                if (d < bestDist) { bestDist = d; bestIdx = idx; }
            }

            if (bestIdx >= 0)
            {
                var prior = unmatchedPre[bestIdx];
                unmatchedPre.RemoveAt(bestIdx);
                string prevSt = FormatElementStates(prior);
                changedDescriptions.Add((postEl, string.IsNullOrEmpty(prevSt) ? null : prevSt.Trim()));
            }
            else
            {
                changedDescriptions.Add((postEl, null));
            }
        }

        if (changedDescriptions.Count > 0)
        {
            sb.AppendLine($"Added/changed UI elements ({changedDescriptions.Count}):");
            foreach (var (el, priorSt) in changedDescriptions.Take(25))
            {
                string valPart = !string.IsNullOrEmpty(el.Value) ? $" value=\"{SafeVal(el)}\"" : "";
                string wasPart = !string.IsNullOrEmpty(priorSt) ? $" (was {priorSt})" : "";
                sb.AppendLine($"  [{el.Id}] {el.ControlType} \"{el.Name}\"{valPart}{FormatElementStates(el)}{wasPart} @({el.CenterImageX},{el.CenterImageY})");
            }
        }
        else
        {
            sb.AppendLine("Added/changed UI elements: (none)");
        }

        if (unmatchedPre.Count > 0)
        {
            sb.AppendLine($"Removed UI elements ({unmatchedPre.Count}):");
            foreach (var rem in unmatchedPre.Take(15))
            {
                sb.AppendLine($"  - {rem.ControlType} \"{rem.Name}\"{FormatElementStates(rem)} @({rem.CenterImageX},{rem.CenterImageY})");
            }
        }

        // Multiset diff for OCR lines when OCR ran
        if (postOcr.Count > 0 || preOcr.Count > 0)
        {
            var preOcrBuckets = new Dictionary<string, List<OcrLineInfo>>(StringComparer.Ordinal);
            foreach (var l in preOcr)
            {
                if (!preOcrBuckets.TryGetValue(l.Text, out var list))
                {
                    list = new List<OcrLineInfo>(2);
                    preOcrBuckets[l.Text] = list;
                }
                list.Add(l);
            }

            var addedOcr = new List<OcrLineInfo>();
            foreach (var l in postOcr)
            {
                if (preOcrBuckets.TryGetValue(l.Text, out var list) && list.Count > 0)
                {
                    int bestIdx = 0;
                    double bestDist = double.MaxValue;
                    for (int idx = 0; idx < list.Count; idx++)
                    {
                        double d = double.Hypot(list[idx].CenterScreenX - l.CenterScreenX, list[idx].CenterScreenY - l.CenterScreenY);
                        if (d < bestDist) { bestDist = d; bestIdx = idx; }
                    }
                    list.RemoveAt(bestIdx);
                }
                else
                {
                    addedOcr.Add(l);
                }
            }

            var removedOcr = new List<OcrLineInfo>();
            foreach (var kv in preOcrBuckets)
                removedOcr.AddRange(kv.Value);

            if (addedOcr.Count > 0)
            {
                sb.AppendLine($"Added/changed OCR lines ({addedOcr.Count}):");
                foreach (var l in addedOcr.Take(20))
                    sb.AppendLine($"  \"{l.Text}\" @({l.CenterImageX},{l.CenterImageY})");
            }

            if (removedOcr.Count > 0)
            {
                sb.AppendLine($"Removed OCR lines ({removedOcr.Count}):");
                foreach (var l in removedOcr.Take(10))
                    sb.AppendLine($"  - \"{l.Text}\" @({l.CenterImageX},{l.CenterImageY})");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private async Task<IpcResponse> HandleWaitForInBatchAsync(JsonElement step, SettleBaseline? preCapturedBaseline, CancellationToken ct)
    {
        string? windowTitle = GetString(step, "window_title");
        string? processName = GetString(step, "process_name");
        string? elementName = GetString(step, "element_name");
        string? automationId = GetString(step, "automation_id");
        string? controlType = GetString(step, "control_type");
        string? textQuery = GetString(step, "text");
        string? nearText = GetString(step, "near_text");
        bool visualChange = GetBool(step, "visual_change") ?? false;
        int timeoutMs = Math.Clamp(GetInt(step, "timeout_ms") ?? 5000, 200, 20000);

        var (matched, msg) = await WaitForConditionCoreAsync(
            windowTitle, processName, elementName, automationId, controlType,
            textQuery, nearText, visualChange, timeoutMs, preCapturedBaseline, ct);
        return matched ? OkResponse(msg) : ErrorResponse(msg);
    }

    private async Task<IpcResponse> HandleWaitStepAsync(JsonElement step, CancellationToken ct)
    {
        int ms = Math.Clamp(GetInt(step, "ms") ?? 250, 15, 10000);
        _overlay.UpdateActionStatus($"Waiting {ms}ms…");
        await _clock.DelayAsync(ms, ct);
        return OkResponse($"Waited {ms}ms.");
    }

    private WindowInfoDto? FindMatchingWindowStrict(string? titleQuery, string? processQuery, long? handle = null)
    {
        var all = _inspection.ListWindows();
        if (handle.HasValue && handle.Value != 0)
            return all.FirstOrDefault(w => w.Handle == handle.Value);

        return all
            .Where(w =>
                TargetResolutionEngine.WindowTitleMatchesExpected(w.Title, titleQuery) &&
                TargetResolutionEngine.ProcessNameMatchesExpected(w.ProcessName, processQuery))
            .OrderBy(w => w.IsMinimized ? 1 : 0)
            .ThenByDescending(w => w.IsForeground)
            .ThenBy(w => w.ZOrder)
            .FirstOrDefault();
    }

    private Task<IpcResponse> HandleWindowsAsync(JsonElement? args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string action = NormalizeWindowAction(args);
        string? title = GetString(args, "title");
        string? proc = GetString(args, "process_name");
        long? handle = GetLong(args, "handle");

        if (action == "list")
        {
            EnsureSideEffectAuthorized(requireWrite: false);
            var all = _inspection.ListWindows();
            var sb = new StringBuilder();
            sb.AppendLine($"Open windows ({all.Count}):");
            foreach (var w in all)
            {
                string fg = w.IsForeground ? " [FOREGROUND]" : "";
                string st = w.IsMinimized ? " [minimized]" : w.IsMaximized ? " [maximized]" : "";
                string elev = (w.IsElevated && !Win32.CurrentProcessIsElevated) ? " [ADMIN/UIPI]" : "";
                sb.AppendLine($"- [Mon {w.MonitorIndex}] \"{w.Title}\" ({w.ProcessName}, handle={w.Handle}){fg}{st}{elev}");
            }
            return Task.FromResult(OkResponse(sb.ToString().TrimEnd()));
        }

        EnsureSideEffectAuthorized(requireWrite: true);

        var win = FindMatchingWindowStrict(title, proc, handle);
        if (win == null)
            return Task.FromResult(ErrorResponse($"WINDOW_NOT_FOUND: No open window matched title='{title}' process='{proc}' handle='{handle}'."));

        var mon = GetCurrentMonitor();
        bool ok = action switch
        {
            "focus" => _inspection.FocusWindow(win.Handle),
            "maximize" => _inspection.MaximizeWindow(win.Handle),
            "minimize" => _inspection.MinimizeWindow(win.Handle),
            "move_to_framed_monitor" => _inspection.MoveWindowToMonitor(win.Handle, mon, GetBool(args, "maximize") ?? false),
            _ => throw new ArgumentException($"Unknown windows action '{action}'.")
        };

        if (ok) InvalidateLiveCachesAfterMutation();

        Log("WINDOW", $"{action} -> \"{win.Title}\" ({win.ProcessName})");
        return Task.FromResult(ok
            ? OkResponse($"Executed {action} on \"{win.Title}\" ({win.ProcessName}).")
            : ErrorResponse($"Failed to {action} window \"{win.Title}\"."));
    }

    private static string FormatSafeLaunchLabel(string target)
    {
        string trimmed = (target ?? string.Empty).Trim().Trim('"');
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            // Omit URL query parameters and fragments from HUD/logs so tokens in URLs are never exposed
            return $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath}";
        }

        string fileName = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(fileName) ? trimmed : fileName;
    }

    private async Task<IpcResponse> HandleLaunchAppAsync(JsonElement? args, CancellationToken ct)
    {
        EnsureSideEffectAuthorized(requireWrite: true);
        string target = GetString(args, "target") ?? throw new ArgumentException("Missing 'target' parameter.");
        string? arguments = GetString(args, "arguments");
        bool moveToFramed = GetBool(args, "move_to_framed_monitor") ?? true;

        string safeLabel = FormatSafeLaunchLabel(target);
        UpdateHudStatusRespectingBatch($"Launching {safeLabel}…");
        Log("LAUNCH", string.IsNullOrWhiteSpace(arguments) ? safeLabel : $"{safeLabel} (+args)");

        var beforeHandles = _inspection.ListWindows().Select(w => w.Handle).ToHashSet();
        int pid = _input.LaunchTarget(target, arguments);
        bool isUrl = target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     target.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        string expectedProc = isUrl ? string.Empty : Path.GetFileNameWithoutExtension(target.Trim().Trim('"'));

        if (moveToFramed)
        {
            var mon = GetCurrentMonitor();
            long startMs = _clock.ElapsedMs;
            while (_clock.ElapsedMs - startMs < 2800)
            {
                await _clock.DelayAsync(55, ct);
                EnsureSideEffectAuthorized(requireWrite: true);
                var current = _inspection.ListWindows();
                var matchedWin = current
                    .Where(w => !w.IsMinimized && MatchesLaunchedAppIdentity(w, pid, isUrl, expectedProc, beforeHandles))
                    .OrderBy(w => !beforeHandles.Contains(w.Handle) ? 0 : 1)
                    .ThenByDescending(w => w.IsForeground)
                    .ThenBy(w => w.ZOrder)
                    .FirstOrDefault();

                if (matchedWin != null)
                {
                    if (matchedWin.MonitorIndex != mon.Index)
                        _inspection.MoveWindowToMonitor(matchedWin.Handle, mon, maximize: false);
                    else
                        _inspection.FocusWindow(matchedWin.Handle);

                    InvalidateLiveCachesAfterMutation();
                    return OkResponse($"Launched '{target}' and focused \"{matchedWin.Title}\" ({matchedWin.ProcessName}) on Monitor {mon.Index} in {_clock.ElapsedMs - startMs}ms.");
                }
            }

            return ErrorResponse(
                $"LAUNCH_WINDOW_UNVERIFIED: Launched '{target}' (pid={pid}), but no window matching the intended application identity appeared within 2800ms.");
        }

        return OkResponse($"Launched '{target}'.");
    }

    private static bool MatchesLaunchedAppIdentity(
        WindowInfoDto w,
        int launchedPid,
        bool isUrl,
        string expectedProc,
        HashSet<long> beforeHandles)
    {
        if (launchedPid > 0 && w.ProcessId == launchedPid)
            return true;

        bool isNewWindow = !beforeHandles.Contains(w.Handle);
        if (isUrl)
        {
            return isNewWindow && ScreenCaptureService.IsBrowserOrCanvasProcess(w.ProcessName);
        }

        if (!string.IsNullOrWhiteSpace(expectedProc))
        {
            if (isNewWindow &&
                (TargetResolutionEngine.ProcessNameMatchesExpected(w.ProcessName, expectedProc) ||
                 TargetResolutionEngine.WindowTitleMatchesExpected(w.Title, expectedProc)))
            {
                return true;
            }

            if (w.IsForeground && TargetResolutionEngine.ProcessNameMatchesExpected(w.ProcessName, expectedProc))
                return true;
        }

        return false;
    }

    private Task<IpcResponse> HandleClipboardAsync(JsonElement? args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string action = (GetString(args, "action") ?? "read").Trim().ToLowerInvariant();
        if (action == "read")
        {
            EnsureSideEffectAuthorized(requireWrite: false);
            string text = _input.GetClipboardText();
            Log("CLIP", $"Read {text.Length} chars from clipboard");
            return Task.FromResult(OkResponse(string.IsNullOrEmpty(text) ? "(clipboard is empty)" : text));
        }

        EnsureSideEffectAuthorized(requireWrite: true);
        if (action != "write")
            throw new ArgumentException($"Unknown clipboard action '{action}'. Use 'read' or 'write'.");

        string writeText = GetString(args, "text") ?? string.Empty;
        _input.SetClipboardText(writeText);
        Log("CLIP", $"Wrote {writeText.Length} chars to clipboard");
        return Task.FromResult(OkResponse($"Copied {writeText.Length} characters to clipboard."));
    }

    private async Task<IpcResponse> HandleHighlightAsync(JsonElement? args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? label = GetString(args, "label") ?? "DeepLink Pointer";
        int durationMs = GetInt(args, "duration_ms") ?? 2500;

        var (sx, sy, desc, rect) = await ResolveTargetPointAsync(args, ct);
        if (rect.HasValue)
        {
            var r = rect.Value;
            _overlay.ShowHighlightBox(r.X, r.Y, r.W, r.H, label, durationMs);
            Log("POINT", $"Highlighted {desc}: {label}");
            return OkResponse($"Highlighted {desc}.");
        }

        int w = GetInt(args, "width") ?? 120;
        int h = GetInt(args, "height") ?? 50;
        double scaleX = _lastImageCapture?.ScaleX ?? 1.0;
        double scaleY = _lastImageCapture?.ScaleY ?? 1.0;
        int physW = Math.Max(16, (int)Math.Round(w * scaleX));
        int physH = Math.Max(16, (int)Math.Round(h * scaleY));

        _overlay.ShowHighlightBox(sx - physW / 2, sy - physH / 2, physW, physH, label, durationMs);
        Log("POINT", $"Highlighted ({sx},{sy}): {label}");
        return OkResponse($"Displayed highlight '{label}' centered at ({sx},{sy}) on framed monitor.");
    }

    private static bool HasTargetPoint(JsonElement? args)
    {
        if (!args.HasValue || args.Value.ValueKind != JsonValueKind.Object) return false;
        return GetInt(args, "element_id") is > 0 ||
               !string.IsNullOrWhiteSpace(GetString(args, "element_name")) ||
               !string.IsNullOrWhiteSpace(GetString(args, "automation_id")) ||
               !string.IsNullOrWhiteSpace(GetString(args, "control_type")) ||
               !string.IsNullOrWhiteSpace(GetString(args, "text")) ||
               (GetInt(args, "x").HasValue && GetInt(args, "y").HasValue);
    }

    private static bool HasTypeTargetPoint(JsonElement? args)
    {
        if (!args.HasValue || args.Value.ValueKind != JsonValueKind.Object) return false;
        return GetInt(args, "element_id") is > 0 ||
               !string.IsNullOrWhiteSpace(GetString(args, "element_name")) ||
               !string.IsNullOrWhiteSpace(GetString(args, "automation_id")) ||
               !string.IsNullOrWhiteSpace(GetString(args, "control_type")) ||
               !string.IsNullOrWhiteSpace(GetString(args, "target_text")) ||
               (GetInt(args, "x").HasValue && GetInt(args, "y").HasValue);
    }

    /// <summary>
    /// Strict execution-safe target resolver (P1):
    /// 1) Generation-scoped, non-recycled element_id with pre-invocation live identity & visibility recheck (never falls back to older images).
    /// 2) Exact normalized semantic UIA3 / OCR resolution preserving negations, numbers, punctuation, control_type, automation_id, window, and unique near_text row/container constraints.
    /// 3) Rejects missing, ambiguous (omitted match_index on duplicates), stale, and out-of-scope targets without clamping to monitor edges.
    /// </summary>
    private async Task<(int ScreenX, int ScreenY, string Description, (int X, int Y, int W, int H)? HighlightRect)> ResolveTargetPointAsync(
        JsonElement? args,
        CancellationToken ct,
        string elementKey = "element_id",
        string xKey = "x",
        string yKey = "y",
        string nameKey = "element_name",
        string autoIdKey = "automation_id",
        string textKey = "text",
        string nearTextKey = "near_text",
        ScreenCaptureResult? prefetchedUi = null)
    {
        var mon = GetCurrentMonitor();
        bool hasExplicitMatchIdx = HasExplicitProperty(args, "match_index");
        int? explicitMatchIndex = hasExplicitMatchIdx ? GetInt(args, "match_index") : null;
        if (hasExplicitMatchIdx && (!explicitMatchIndex.HasValue || explicitMatchIndex.Value < 0))
        {
            throw new TargetResolutionException(TargetFailureKind.NotFound, "match_index must be a non-negative integer.");
        }

        // 1. Explicit element_id (strictly generation/session/monitor/window bound + pre-invocation live identity recheck)
        int? elId = GetInt(args, elementKey);
        if (elId.HasValue)
        {
            return await ResolveAndVerifyElementIdAsync(mon, elId.Value, ct);
        }

        string? elName = GetString(args, nameKey);
        string? autoId = GetString(args, autoIdKey);
        string? controlType = GetString(args, "control_type");
        string? textTarget = GetString(args, textKey);
        string? nearText = GetString(args, nearTextKey);

        // 2 & 3. Semantic UIA3 / OCR target resolution with 1 bounded re-read on transient uncertainty
        if (!string.IsNullOrWhiteSpace(elName) || !string.IsNullOrWhiteSpace(autoId) ||
            !string.IsNullOrWhiteSpace(textTarget) || !string.IsNullOrWhiteSpace(controlType))
        {
            return await ResolveAndVerifySemanticTargetAsync(
                mon, elName, autoId, controlType, textTarget, nearText, explicitMatchIndex, ct, prefetchedUi);
        }

        // 4. Pixel or normalized 0..1000 coordinates (always mapped against valid _lastImageCapture; rejects stale crops and out-of-scope!)
        int? rawX = GetInt(args, xKey);
        int? rawY = GetInt(args, yKey);
        if (!rawX.HasValue || !rawY.HasValue)
            throw new ArgumentException($"Provide '{elementKey}', '{nameKey}', '{textKey}', or both '{xKey}' and '{yKey}'.");

        if (_lastImageCapture != null && _lastImageCapture.IsCropped && !IsLastImageValidForCurrentScope(mon))
        {
            throw new TargetResolutionException(
                TargetFailureKind.Stale,
                "Last cropped image frame is stale after a mutation, window focus change, monitor switch, or session change. Capture a fresh screen/crop before clicking crop coordinates.");
        }

        bool validImageTransform = _lastImageCapture != null &&
                                   _lastImageCapture.Monitor.Index == mon.Index &&
                                   IsLastImageValidForCurrentScope(mon);

        var activeImg = validImageTransform ? _lastImageCapture : null;
        bool normalized = GetBool(args, "normalized") ?? false;
        int physX, physY;
        if (normalized)
        {
            if (rawX.Value < 0 || rawX.Value > 1000 || rawY.Value < 0 || rawY.Value > 1000)
            {
                throw new TargetResolutionException(
                    TargetFailureKind.OutOfScope,
                    $"Normalized coordinate ({rawX.Value}, {rawY.Value}) is outside valid 0..1000 bounds.");
            }

            if (activeImg != null && activeImg.CropPhysicalWidth > 0)
            {
                physX = mon.X + activeImg.CropOffsetMonitorX +
                    (int)Math.Round(rawX.Value / 1000.0 * activeImg.CropPhysicalWidth);
                physY = mon.Y + activeImg.CropOffsetMonitorY +
                    (int)Math.Round(rawY.Value / 1000.0 * activeImg.CropPhysicalHeight);
            }
            else
            {
                physX = mon.X + (int)Math.Round(rawX.Value / 1000.0 * mon.Width);
                physY = mon.Y + (int)Math.Round(rawY.Value / 1000.0 * mon.Height);
            }
        }
        else if (activeImg != null)
        {
            if (rawX.Value < 0 || rawX.Value >= activeImg.ImageWidth ||
                rawY.Value < 0 || rawY.Value >= activeImg.ImageHeight)
            {
                throw new TargetResolutionException(
                    TargetFailureKind.OutOfScope,
                    $"Coordinate ({rawX.Value}, {rawY.Value}) is outside captured image bounds 0..{activeImg.ImageWidth - 1} x 0..{activeImg.ImageHeight - 1}.");
            }

            physX = mon.X + activeImg.CropOffsetMonitorX + (int)Math.Round(rawX.Value * activeImg.ScaleX);
            physY = mon.Y + activeImg.CropOffsetMonitorY + (int)Math.Round(rawY.Value * activeImg.ScaleY);
        }
        else
        {
            if (rawX.Value < 0 || rawX.Value >= mon.Width || rawY.Value < 0 || rawY.Value >= mon.Height)
            {
                throw new TargetResolutionException(
                    TargetFailureKind.OutOfScope,
                    $"Coordinate ({rawX.Value}, {rawY.Value}) is outside Monitor {mon.Index} dimensions {mon.Width}x{mon.Height}.");
            }

            physX = mon.X + rawX.Value;
            physY = mon.Y + rawY.Value;
        }

        EnsurePointInsideAuthorizedScope(mon, physX, physY, $"({rawX.Value}, {rawY.Value})");
        return (physX, physY, $"({rawX.Value}, {rawY.Value})", null);
    }

    private void EnsurePointInsideAuthorizedScope(MonitorInfoDto mon, int screenX, int screenY, string targetLabel)
    {
        if (RestrictToFramedMonitor && !_monitors.IsInsideMonitor(mon, screenX, screenY))
        {
            throw new TargetResolutionException(
                TargetFailureKind.OutOfScope,
                $"Target {targetLabel} at screen ({screenX}, {screenY}) lies outside framed Monitor {mon.Index} bounds ({mon.X},{mon.Y} {mon.Width}x{mon.Height}).");
        }
    }

    private static bool HasExplicitProperty(JsonElement? el, string prop) =>
        el.HasValue && el.Value.ValueKind == JsonValueKind.Object &&
        el.Value.TryGetProperty(prop, out var v) && v.ValueKind != JsonValueKind.Null && v.ValueKind != JsonValueKind.Undefined;

    private async Task<(int ScreenX, int ScreenY, string Description, (int X, int Y, int W, int H)? HighlightRect)> ResolveAndVerifyElementIdAsync(
        MonitorInfoDto mon,
        int elId,
        CancellationToken ct)
    {
        if (!_issuedElementsById.TryGetValue(elId, out var recorded))
        {
            if (_lastUiCapture == null && _issuedElementsById.Count == 0)
            {
                throw new TargetResolutionException(
                    TargetFailureKind.NotFound,
                    "No UI snapshot is active. Call desktop_see_screen or desktop_read_ui first, or target semantically via element_name or text.");
            }

            throw new TargetResolutionException(
                TargetFailureKind.NotFound,
                $"Element ID [{elId}] was never issued in this session.");
        }

        if (recorded.CaptureSessionId != _currentSessionId)
        {
            throw new TargetResolutionException(
                TargetFailureKind.Stale,
                $"Element ID [{elId}] belongs to a prior or paused session. Re-read the screen before acting.");
        }

        if (_lastUiCapture == null || _activeUiGeneration != _currentGeneration || recorded.CaptureGeneration != _activeUiGeneration)
        {
            throw new TargetResolutionException(
                TargetFailureKind.Stale,
                $"Element ID [{elId}] (generation {recorded.CaptureGeneration}) is stale after a subsequent mutation, scroll, refresh, or monitor/session change. Re-read the screen or target semantically.");
        }

        var curGeom = (mon.Index, mon.X, mon.Y, mon.Width, mon.Height);
        if (recorded.MonitorIndex != mon.Index || _activeMonitorGeometry != curGeom)
        {
            throw new TargetResolutionException(
                TargetFailureKind.Stale,
                $"Element ID [{elId}] was captured on Monitor {recorded.MonitorIndex} and cannot be used on Monitor {mon.Index} or after a display change.");
        }

        long curFg = _inspection.GetForegroundWindowHandle();
        if (_activeWindowHandle != 0 && curFg != 0 && curFg != _activeWindowHandle)
        {
            throw new TargetResolutionException(
                TargetFailureKind.Stale,
                $"Foreground window changed since Element ID [{elId}] was captured. Re-read the screen to avoid acting on the wrong window.");
        }

        // Pre-invocation live identity & visibility recheck (with 1 bounded re-read on transient uncertainty)
        int recordedSibCount = _lastUiCapture != null
            ? CountSameLabelSiblings(_lastUiCapture.Elements, recorded, recorded.WindowHandle)
            : 1;
        bool siblingsShared = recordedSibCount > 1;

        ScreenCaptureResult? lastLive = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            lastLive = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
            var verified = FindMatchingIdentityInLiveSnapshot(recorded, lastLive.Elements, siblingsShared);
            if (verified != null)
            {
                int sx = verified.CenterScreenX;
                int sy = verified.CenterScreenY;
                EnsurePointInsideAuthorizedScope(mon, sx, sy, $"[{elId}] \"{recorded.Name}\"");
                long ownerHandle = verified.WindowHandle != 0 ? verified.WindowHandle : (lastLive.ForegroundWindow?.Handle ?? 0);
                _lastResolvedTargetIdentity = new ResolvedTargetIdentity(
                    _currentSessionId, mon.Index, ownerHandle, ResolveWindowRect(lastLive, ownerHandle),
                    verified, verified.Name, verified.AutomationId, verified.ControlType, null, null,
                    SiblingsSharedLabel: siblingsShared, UsedExplicitMatchIndex: false, ExplicitMatchIndex: null);
                string desc = !string.IsNullOrEmpty(verified.Name) ? $"[{elId}] \"{verified.Name}\"" : $"[{elId}] {verified.ControlType}";
                return (sx, sy, desc, (verified.ScreenX, verified.ScreenY, verified.ScreenW, verified.ScreenH));
            }

            if (attempt == 0)
                await _clock.DelayAsync(15, ct);
        }

        string observed = TargetResolutionEngine.FormatSafeCandidates(
            lastLive?.Elements ?? new List<UiElementInfo>(),
            _lastOcrLines,
            recorded.Name,
            recorded.AutomationId,
            recorded.ControlType);

        throw new TargetResolutionException(
            TargetFailureKind.Stale,
            $"Pre-invocation verification failed for Element ID [{elId}] ({recorded.ControlType} \"{recorded.Name}\"): control moved, vanished, or changed identity. {observed}");
    }

    private static UiElementInfo? FindMatchingIdentityInLiveSnapshot(
        UiElementInfo expected,
        IReadOnlyList<UiElementInfo> liveElements,
        bool siblingsSharedLabel = false)
    {
        var sameIdentity = liveElements
            .Where(e => ElementsHaveCompatibleIdentity(expected, e))
            .Select(e => (El: e, Dist: double.Hypot(e.CenterScreenX - expected.CenterScreenX, e.CenterScreenY - expected.CenterScreenY)))
            .OrderBy(x => x.Dist)
            .ToList();

        if (sameIdentity.Count == 0)
            return null;

        bool hasStrongId = !string.IsNullOrWhiteSpace(expected.AutomationId) || !string.IsNullOrWhiteSpace(expected.RuntimeId);

        if (sameIdentity.Count == 1)
        {
            // A single surviving match cannot establish identity when siblings originally shared this label and no strong unique ID exists!
            if (siblingsSharedLabel && !hasStrongId)
                return null;
            return sameIdentity[0].El;
        }

        // Multiple identical-signature siblings without a row anchor cannot be safely disambiguated by proximity alone
        return null;
    }

    private sealed record ResolvedCandidate(
        string Source,
        string Description,
        int ScreenX,
        int ScreenY,
        int ScreenW,
        int ScreenH,
        int CenterScreenX,
        int CenterScreenY,
        UiElementInfo? Element = null);

    private async Task<(int ScreenX, int ScreenY, string Description, (int X, int Y, int W, int H)? HighlightRect)> ResolveAndVerifySemanticTargetAsync(
        MonitorInfoDto mon,
        string? elName,
        string? autoId,
        string? controlType,
        string? textTarget,
        string? nearText,
        int? explicitMatchIndex,
        CancellationToken ct,
        ScreenCaptureResult? prefetchedUi = null)
    {
        bool ocrPermitted = IsOcrPermitted();
        bool allowOcr = ocrPermitted &&
                        string.IsNullOrWhiteSpace(autoId) &&
                        string.IsNullOrWhiteSpace(controlType);

        IReadOnlyList<UiElementInfo> liveUia = Array.Empty<UiElementInfo>();
        IReadOnlyList<OcrLineInfo> liveOcr = Array.Empty<OcrLineInfo>();

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var uiSnap = (attempt == 0 && prefetchedUi != null && prefetchedUi.Monitor.Index == mon.Index)
                ? prefetchedUi
                : _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
            liveUia = uiSnap.Elements;
            liveOcr = Array.Empty<OcrLineInfo>();
            bool ocrFetchedThisAttempt = false;

            var fgBounds = _inspection.GetForegroundBoundsOnMonitor(mon);
            long fgHandle = uiSnap.ForegroundWindow?.Handle ?? _inspection.GetForegroundWindowHandle();

            Win32.RECT? fgMonitorRelRoi = fgBounds.HasValue
                ? new Win32.RECT
                {
                    Left = Math.Clamp(fgBounds.Value.Left - mon.X, 0, mon.Width),
                    Top = Math.Clamp(fgBounds.Value.Top - mon.Y, 0, mon.Height),
                    Right = Math.Clamp(fgBounds.Value.Right - mon.X, 0, mon.Width),
                    Bottom = Math.Clamp(fgBounds.Value.Bottom - mon.Y, 0, mon.Height)
                }
                : null;

            async Task FetchOcrAsync(Win32.RECT? preferredRoi, Func<IReadOnlyList<OcrLineInfo>, bool>? roiAccept)
            {
                if (ocrFetchedThisAttempt) return;
                ocrFetchedThisAttempt = true;
                OcrCompleteness completeness;
                if (preferredRoi.HasValue)
                {
                    var res = await _inspection.CaptureOcrRegionOrFullAsync(mon, preferredRoi, roiAccept, ct);
                    liveOcr = res.Completeness is OcrCompleteness.Failed or OcrCompleteness.Unavailable
                        ? Array.Empty<OcrLineInfo>()
                        : res.Lines;
                    completeness = res.Completeness;
                }
                else
                {
                    var (lines, _, _, comp) = await _inspection.CaptureOcrOnlyAsync(mon, ct);
                    liveOcr = comp == OcrCompleteness.Complete ? lines : Array.Empty<OcrLineInfo>();
                    completeness = comp;
                }
                if (completeness is OcrCompleteness.Complete or OcrCompleteness.Partial)
                {
                    _lastOcrLines = liveOcr.ToList();
                    _lastOcrMonitorIndex = mon.Index;
                    _lastOcrCaptureMs = _clock.ElapsedMs;
                }
            }

            // A. Resolve unique near_text anchor if requested: UIA FIRST, then OCR only if UIA had 0 anchors and OCR is permitted!
            (int ScreenX, int ScreenY, int ScreenW, int ScreenH)? uniqueAnchor = null;
            if (!string.IsNullOrWhiteSpace(nearText))
            {
                var anchors = CollectStrictAnchors(liveUia, Array.Empty<OcrLineInfo>(), nearText, fgHandle, fgBounds);
                if (anchors.Count == 0 && ocrPermitted)
                {
                    string qAnchor = nearText!;
                    await FetchOcrAsync(fgMonitorRelRoi, lines => TargetResolutionEngine.FindStrictOcrMatches(lines, qAnchor).Count > 0);
                    anchors = CollectStrictAnchors(liveUia, liveOcr, nearText, fgHandle, fgBounds);
                }

                if (anchors.Count == 0)
                {
                    if (attempt == 0)
                    {
                        await _clock.DelayAsync(15, ct);
                        continue;
                    }
                    string safe = TargetResolutionEngine.FormatSafeCandidates(liveUia, liveOcr, nearText, null, null);
                    throw new TargetResolutionException(
                        TargetFailureKind.NotFound,
                        $"Anchor near_text=\"{nearText}\" was not found on Monitor {mon.Index}. {safe}");
                }

                if (anchors.Count > 1)
                {
                    _lastFocalTargetRect = ComputeUnionRect(anchors.Select(a => (a.ScreenX, a.ScreenY, a.ScreenW, a.ScreenH)));
                    string locs = string.Join("; ", anchors.Take(4).Select(a => $"\"{nearText}\" @screen({a.ScreenX + a.ScreenW / 2},{a.ScreenY + a.ScreenH / 2})"));
                    throw new TargetResolutionException(
                        TargetFailureKind.Ambiguous,
                        $"Anchor near_text=\"{nearText}\" matched {anchors.Count} distinct rows/locations on Monitor {mon.Index} ({locs}). Specify a unique row identifier.");
                }

                uniqueAnchor = anchors[0];
            }

            // B. Start with UIA for named native controls; skip OCR whenever UIA satisfies constraints!
            bool preferOcrFirst = !string.IsNullOrWhiteSpace(textTarget) &&
                                  string.IsNullOrWhiteSpace(elName) &&
                                  string.IsNullOrWhiteSpace(autoId) &&
                                  string.IsNullOrWhiteSpace(controlType);

            List<ResolvedCandidate> candidates;
            if (preferOcrFirst && allowOcr)
            {
                Win32.RECT? targetRoi = uniqueAnchor.HasValue
                    ? new Win32.RECT
                    {
                        Left = fgMonitorRelRoi?.Left ?? 0,
                        Top = Math.Clamp(uniqueAnchor.Value.ScreenY - mon.Y - 120, 0, mon.Height),
                        Right = fgMonitorRelRoi?.Right ?? mon.Width,
                        Bottom = Math.Clamp(uniqueAnchor.Value.ScreenY + uniqueAnchor.Value.ScreenH - mon.Y + 120, 0, mon.Height)
                    }
                    : fgMonitorRelRoi;
                string qText = textTarget!;
                await FetchOcrAsync(targetRoi, lines => TargetResolutionEngine.FindStrictOcrMatches(lines, qText).Count > 0);
                candidates = BuildOcrCandidates(liveOcr, textTarget!, fgBounds, uniqueAnchor);
                if (candidates.Count == 0)
                    candidates = BuildUiaCandidates(liveUia, textTarget, null, null, fgHandle, fgBounds, uniqueAnchor);
            }
            else
            {
                string? effectiveName = !string.IsNullOrWhiteSpace(elName) ? elName : textTarget;
                candidates = BuildUiaCandidates(liveUia, effectiveName, autoId, controlType, fgHandle, fgBounds, uniqueAnchor);
                if (candidates.Count == 0 && allowOcr && !string.IsNullOrWhiteSpace(effectiveName))
                {
                    Win32.RECT? targetRoi = uniqueAnchor.HasValue
                        ? new Win32.RECT
                        {
                            Left = fgMonitorRelRoi?.Left ?? 0,
                            Top = Math.Clamp(uniqueAnchor.Value.ScreenY - mon.Y - 120, 0, mon.Height),
                            Right = fgMonitorRelRoi?.Right ?? mon.Width,
                            Bottom = Math.Clamp(uniqueAnchor.Value.ScreenY + uniqueAnchor.Value.ScreenH - mon.Y + 120, 0, mon.Height)
                        }
                        : fgMonitorRelRoi;
                    string qName = effectiveName!;
                    await FetchOcrAsync(targetRoi, lines => TargetResolutionEngine.FindStrictOcrMatches(lines, qName).Count > 0);
                    candidates = BuildOcrCandidates(liveOcr, effectiveName!, fgBounds, uniqueAnchor);
                }
            }

            if (candidates.Count == 0)
            {
                if (attempt == 0)
                {
                    await _clock.DelayAsync(15, ct);
                    continue;
                }

                string? primaryQuery = elName ?? textTarget;
                string safe = TargetResolutionEngine.FormatSafeCandidates(liveUia, liveOcr, primaryQuery, autoId, controlType);
                throw new TargetResolutionException(
                    TargetFailureKind.NotFound,
                    $"No exact target matched name='{elName}' text='{textTarget}' automation_id='{autoId}' control_type='{controlType}' on Monitor {mon.Index}. {safe}");
            }

            // C. Enforce uniqueness or explicit match_index within the filtered candidate set
            ResolvedCandidate chosen;
            if (explicitMatchIndex.HasValue)
            {
                if (explicitMatchIndex.Value < 0 || explicitMatchIndex.Value >= candidates.Count)
                {
                    string list = string.Join("; ", candidates.Take(5).Select((c, idx) => $"[{idx}] {c.Description} @screen({c.CenterScreenX},{c.CenterScreenY})"));
                    throw new TargetResolutionException(
                        TargetFailureKind.NotFound,
                        $"match_index={explicitMatchIndex.Value} is out of range for {candidates.Count} matched candidate(s): {list}");
                }
                chosen = candidates[explicitMatchIndex.Value];
            }
            else
            {
                if (candidates.Count > 1)
                {
                    _lastFocalTargetRect = ComputeUnionRect(candidates.Select(c => (c.ScreenX, c.ScreenY, c.ScreenW, c.ScreenH)));
                    string list = string.Join("; ", candidates.Take(5).Select((c, idx) => $"[{idx}] {c.Description} @screen({c.CenterScreenX},{c.CenterScreenY})"));
                    throw new TargetResolutionException(
                        TargetFailureKind.Ambiguous,
                        $"Target matched {candidates.Count} duplicate controls in scope ({list}). Supply a unique near_text anchor, automation_id, or explicit match_index.");
                }
                chosen = candidates[0];
            }

            EnsurePointInsideAuthorizedScope(mon, chosen.CenterScreenX, chosen.CenterScreenY, chosen.Description);
            if (chosen.Element != null)
            {
                long ownerHandle = chosen.Element.WindowHandle != 0 ? chosen.Element.WindowHandle : fgHandle;
                var ownerBounds = ResolveWindowRect(uiSnap, ownerHandle) ?? fgBounds;
                AnchorEvidence? preDispatchAnchor = !string.IsNullOrWhiteSpace(nearText)
                    ? ResolveUniqueIndependentAnchor(liveUia, liveOcr, nearText!, ownerHandle, ownerBounds, chosen.Element)
                    : null;
                int sibCount = CountSameLabelSiblings(liveUia, chosen.Element, ownerHandle);
                _lastResolvedTargetIdentity = new ResolvedTargetIdentity(
                    SessionId: _currentSessionId,
                    MonitorIndex: mon.Index,
                    OwningWindowHandle: ownerHandle,
                    OwningWindowBounds: ownerBounds,
                    Element: chosen.Element,
                    RequestedName: elName,
                    RequestedAutomationId: autoId,
                    RequestedControlType: controlType,
                    RequestedNearText: nearText,
                    OriginalAnchorRect: preDispatchAnchor?.Rect ?? uniqueAnchor,
                    SiblingsSharedLabel: sibCount > 1,
                    UsedExplicitMatchIndex: explicitMatchIndex.HasValue,
                    ExplicitMatchIndex: explicitMatchIndex,
                    PreDispatchAnchor: preDispatchAnchor);
            }
            return (chosen.CenterScreenX, chosen.CenterScreenY, chosen.Description, (chosen.ScreenX, chosen.ScreenY, chosen.ScreenW, chosen.ScreenH));
        }

        throw new TargetResolutionException(TargetFailureKind.NotFound, "Target could not be resolved.");
    }

    private static List<(int ScreenX, int ScreenY, int ScreenW, int ScreenH)> CollectStrictAnchors(
        IReadOnlyList<UiElementInfo> uia,
        IReadOnlyList<OcrLineInfo> ocr,
        string nearText,
        long fgHandle,
        Win32.RECT? fgBounds)
    {
        var raw = new List<(int X, int Y, int W, int H, bool InFg)>();

        foreach (var el in TargetResolutionEngine.FindStrictUiaMatches(uia, nearText, null, null))
        {
            bool inFg = (fgHandle != 0 && el.WindowHandle == fgHandle) || IsInsideRect(el.CenterScreenX, el.CenterScreenY, fgBounds);
            raw.Add((el.ScreenX, el.ScreenY, el.ScreenW, el.ScreenH, inFg));
        }

        foreach (var ph in TargetResolutionEngine.FindStrictOcrMatches(ocr, nearText))
        {
            bool inFg = IsInsideRect(ph.CenterScreenX, ph.CenterScreenY, fgBounds);
            raw.Add((ph.ScreenX, ph.ScreenY, ph.ScreenW, ph.ScreenH, inFg));
        }

        if (raw.Any(r => r.InFg))
            raw = raw.Where(r => r.InFg).ToList();

        var deduped = new List<(int ScreenX, int ScreenY, int ScreenW, int ScreenH)>();
        foreach (var item in raw.OrderBy(r => r.Y).ThenBy(r => r.X))
        {
            int cx = item.X + item.W / 2;
            int cy = item.Y + item.H / 2;
            bool sameSpot = deduped.Any(d =>
                Math.Abs((d.ScreenX + d.ScreenW / 2) - cx) <= 64 &&
                Math.Abs((d.ScreenY + d.ScreenH / 2) - cy) <= 24);
            if (!sameSpot)
                deduped.Add((item.X, item.Y, item.W, item.H));
        }

        return deduped;
    }

    private static List<ResolvedCandidate> CollectStrictCandidates(
        IReadOnlyList<UiElementInfo> uia,
        IReadOnlyList<OcrLineInfo> ocr,
        string? elName,
        string? autoId,
        string? controlType,
        string? textTarget,
        bool allowOcr,
        long fgHandle,
        Win32.RECT? fgBounds,
        (int ScreenX, int ScreenY, int ScreenW, int ScreenH)? uniqueAnchor)
    {
        bool preferOcrFirst = !string.IsNullOrWhiteSpace(textTarget) &&
                              string.IsNullOrWhiteSpace(elName) &&
                              string.IsNullOrWhiteSpace(autoId) &&
                              string.IsNullOrWhiteSpace(controlType);

        if (preferOcrFirst && allowOcr)
        {
            var ocrCands = BuildOcrCandidates(ocr, textTarget!, fgBounds, uniqueAnchor);
            if (ocrCands.Count > 0)
                return ocrCands;

            return BuildUiaCandidates(uia, textTarget, null, null, fgHandle, fgBounds, uniqueAnchor);
        }

        string? effectiveName = !string.IsNullOrWhiteSpace(elName) ? elName : textTarget;
        var uiaCands = BuildUiaCandidates(uia, effectiveName, autoId, controlType, fgHandle, fgBounds, uniqueAnchor);
        if (uiaCands.Count > 0)
            return uiaCands;

        if (allowOcr && !string.IsNullOrWhiteSpace(effectiveName))
            return BuildOcrCandidates(ocr, effectiveName!, fgBounds, uniqueAnchor);

        return new List<ResolvedCandidate>();
    }

    private static List<ResolvedCandidate> BuildUiaCandidates(
        IReadOnlyList<UiElementInfo> uia,
        string? name,
        string? autoId,
        string? controlType,
        long fgHandle,
        Win32.RECT? fgBounds,
        (int ScreenX, int ScreenY, int ScreenW, int ScreenH)? uniqueAnchor)
    {
        var matches = TargetResolutionEngine.FindStrictUiaMatches(uia, name, autoId, controlType);
        if (!uniqueAnchor.HasValue && matches.Count > 1)
        {
            var inFg = matches.Where(e =>
                (fgHandle != 0 && e.WindowHandle == fgHandle) ||
                IsInsideRect(e.CenterScreenX, e.CenterScreenY, fgBounds)).ToList();
            if (inFg.Count > 0)
                matches = inFg;
        }

        if (uniqueAnchor.HasValue)
        {
            matches = TargetResolutionEngine.FilterByAnchorRowOrContainer(
                matches,
                uniqueAnchor.Value,
                e => (e.CenterScreenX, e.CenterScreenY, e.ScreenH));
        }

        return matches.Select(m => new ResolvedCandidate(
            "uia",
            !string.IsNullOrEmpty(m.Name) ? $"UIA \"{m.Name}\" ({m.ControlType})" : $"UIA {m.ControlType}",
            m.ScreenX, m.ScreenY, m.ScreenW, m.ScreenH,
            m.CenterScreenX, m.CenterScreenY, m)).ToList();
    }

    private static List<ResolvedCandidate> BuildOcrCandidates(
        IReadOnlyList<OcrLineInfo> ocr,
        string query,
        Win32.RECT? fgBounds,
        (int ScreenX, int ScreenY, int ScreenW, int ScreenH)? uniqueAnchor)
    {
        var matches = TargetResolutionEngine.FindStrictOcrMatches(ocr, query);
        if (!uniqueAnchor.HasValue && matches.Count > 1 && fgBounds.HasValue)
        {
            var inFg = matches.Where(m => IsInsideRect(m.CenterScreenX, m.CenterScreenY, fgBounds)).ToList();
            if (inFg.Count > 0)
                matches = inFg;
        }

        if (uniqueAnchor.HasValue)
        {
            matches = TargetResolutionEngine.FilterByAnchorRowOrContainer(
                matches,
                uniqueAnchor.Value,
                m => (m.CenterScreenX, m.CenterScreenY, m.ScreenH));
        }

        var deduped = new List<OcrPhraseSpan>();
        foreach (var m in matches)
        {
            bool dup = deduped.Any(d =>
                Math.Abs(d.CenterScreenX - m.CenterScreenX) <= 12 &&
                Math.Abs(d.CenterScreenY - m.CenterScreenY) <= 10);
            if (!dup) deduped.Add(m);
        }

        return deduped.Select(m => new ResolvedCandidate(
            "ocr",
            $"OCR \"{m.Text}\"",
            m.ScreenX, m.ScreenY, m.ScreenW, m.ScreenH,
            m.CenterScreenX, m.CenterScreenY)).ToList();
    }

    private static bool IsInsideRect(int x, int y, Win32.RECT? rect) =>
        rect.HasValue && x >= rect.Value.Left && x < rect.Value.Right && y >= rect.Value.Top && y < rect.Value.Bottom;

    private void Log(string category, string summary)
    {
        ActionLogged?.Invoke(new ActionLogEntry
        {
            Timestamp = DateTime.Now,
            Category = category,
            Summary = summary
        });
    }

    private static IpcResponse OkResponse(string text) => new() { Ok = true, Text = text };

    private static IpcResponse ErrorResponse(string error) => new() { Ok = false, Error = error };

    private static IpcResponse AbortedResponse() => new()
    {
        Ok = false,
        AbortedByEsc = true,
        Error = "ABORTED_BY_ESC: The user pressed ESC to immediately cease Gemini desktop actions. STOP ALL DESKTOP ACTIONS NOW, do NOT retry, and inform the user you have stopped."
    };

    private static IpcResponse TakeoverPausedResponse() => new()
    {
        Ok = false,
        Error = "PAUSED_USER_TAKEOVER: The user physically moved or clicked their mouse to take control (frame switched to amber 'Your Turn'). Stop immediately, do not fight the user's cursor, and ask how they want to proceed."
    };

    private static string? GetString(JsonElement? el, string prop)
    {
        if (!el.HasValue || el.Value.ValueKind != JsonValueKind.Object) return null;
        if (el.Value.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String)
            return v.GetString();
        return null;
    }

    private static int? GetInt(JsonElement? el, string prop)
    {
        if (!el.HasValue || el.Value.ValueKind != JsonValueKind.Object) return null;
        if (!el.Value.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i)) return i;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)) return (int)Math.Round(d);
        return null;
    }

    private static long? GetLong(JsonElement? el, string prop)
    {
        if (!el.HasValue || el.Value.ValueKind != JsonValueKind.Object) return null;
        if (el.Value.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long l))
            return l;
        return null;
    }

    private static bool? GetBool(JsonElement? el, string prop)
    {
        if (!el.HasValue || el.Value.ValueKind != JsonValueKind.Object) return null;
        if (!el.Value.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.True) return true;
        if (v.ValueKind == JsonValueKind.False) return false;
        return null;
    }

    private static List<string>? GetStringArray(JsonElement? el, string prop)
    {
        if (!el.HasValue || el.Value.ValueKind != JsonValueKind.Object) return null;
        if (!el.Value.TryGetProperty(prop, out var v) || v.ValueKind != JsonValueKind.Array) return null;
        var list = new List<string>();
        foreach (var item in v.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is string s)
                list.Add(s);
        }
        return list;
    }

    public void Dispose()
    {
        _predictor.Clear();
        _input.Dispose();
        _input.RestoreSystemCursors();
        _hooks.Dispose();
        _overlay.Dispose();
        _inspection.Dispose();
        try { _sessionCts.Dispose(); } catch { }
        try { _mutationCts.Dispose(); } catch { }
        _clipboardPasteLock.Dispose();
        _execLock.Dispose();
    }
}
