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
        CancellationToken Token);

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

    private readonly NextStepTargetPredictor _predictor = new();
    private long _lastBrokerObservedGen;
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
        get => _input.SpeedProfile != SpeedProfile.Balanced;
        set => SpeedProfile = value ? (SpeedProfile == SpeedProfile.Hyper ? SpeedProfile.Hyper : SpeedProfile.Turbo) : SpeedProfile.Balanced;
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
                ? "Physical Mouse Takeover ENABLED — moving/clicking your mouse pauses DeepLink immediately."
                : "Physical Mouse Takeover DISABLED — use ESC to stop.");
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
                ? "Read-Only Observer Mode ENABLED — all clicks, keys, and app launches are locked."
                : "Read-Only Observer Mode DISABLED — interactive control allowed.");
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
            $"DeepLink v1.7 ready on Monitor {_selectedMonitorIndex} ({SpeedProfile} · {_inspection.UiaBackendName} · {ocrNote}" +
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
        _overlay.ActivateSingleMonitor(mon, "Frame Preview — DeepLink will work inside this monitor", readOnlyObserver: ReadOnlyObserverMode);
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
        _overlay.ShowPausedForUser(mon, $"{reason} — Your Turn");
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

                // Release active/non-safety-locked session on owner disconnect, while preserving ESC / physical takeover locks!
                if (_state != SessionState.AbortedByEsc && !_pausedByUserTakeover)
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
                else if (_pausedByUserTakeover)
                {
                    // Even if the original client disconnected, physical takeover remains latched across reconnects!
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

    public async Task<IpcResponse> HandleCommandAsync(IpcRequest req)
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

        CancellationToken reqCt = ledgerEntry?.RequestCts.Token ?? CancellationToken.None;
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
                "see_screen" => await DispatchSeeScreenCommandAsync(args, callerId, reqId, reqCt),
                "read_ui" => await RunGuardedAsync("Scanning UI tree…", isMutating: false, allMonitorsScan: false, callerId, reqId, reqCt, ct => HandleReadUiAsync(ct)),
                "read_text" => await RunGuardedAsync("Reading screen text (OCR)…", isMutating: false, allMonitorsScan: false, callerId, reqId, reqCt, ct => HandleReadTextAsync(ct)),
                "wait_for" => await RunGuardedAsync("Waiting for UI…", isMutating: false, allMonitorsScan: false, callerId, reqId, reqCt, ct => HandleWaitForAsync(args, ct)),
                "click" => await RunGuardedAsync("Clicking…", isMutating: true, allMonitorsScan: false, callerId, reqId, reqCt, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleClickAsync(args, ct), recordClickMarker: true)),
                "move_or_drag" => await RunGuardedAsync("Moving cursor…", isMutating: true, allMonitorsScan: false, callerId, reqId, reqCt, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleMoveOrDragAsync(args, ct), recordClickMarker: false)),
                "scroll" => await RunGuardedAsync("Scrolling…", isMutating: true, allMonitorsScan: false, callerId, reqId, reqCt, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleScrollAsync(args, ct), recordClickMarker: false)),
                "type" => await RunGuardedAsync("Typing text…", isMutating: true, allMonitorsScan: false, callerId, reqId, reqCt, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleTypeAsync(args, ct), recordClickMarker: false)),
                "press_keys" => await RunGuardedAsync("Pressing keys…", isMutating: true, allMonitorsScan: false, callerId, reqId, reqCt, ct => WithOptionalSeeAfterAsync(args, ct, () => HandlePressKeysAsync(args, ct), recordClickMarker: false)),
                "run_actions" => await RunGuardedAsync("Running action batch…", isMutating: isMutating, allMonitorsScan: false, callerId, reqId, reqCt, ct => HandleRunActionsAsync(args, ct)),
                "windows" => await RunGuardedAsync("Managing windows…", isMutating: isMutating, allMonitorsScan: false, callerId, reqId, reqCt, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleWindowsAsync(args, ct), recordClickMarker: false)),
                "launch_app" => await RunGuardedAsync("Launching app…", isMutating: true, allMonitorsScan: false, callerId, reqId, reqCt, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleLaunchAppAsync(args, ct), recordClickMarker: false)),
                "clipboard" => await RunGuardedAsync("Accessing clipboard…", isMutating: isMutating, allMonitorsScan: false, callerId, reqId, reqCt, ct => HandleClipboardAsync(args, ct)),
                "highlight" => await RunGuardedAsync("Highlighting screen…", isMutating: false, allMonitorsScan: false, callerId, reqId, reqCt, ct => HandleHighlightAsync(args, ct)),
                _ => ErrorResponse($"Unknown command: '{cmd}'.")
            };
        }
        catch (SafetyAbortException sae)
        {
            finalResp = sae.Response;
        }
        catch (OperationCanceledException)
        {
            finalResp = BuildCancellationResponse(reqCt);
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

    private Task<IpcResponse> DispatchSeeScreenCommandAsync(JsonElement? args, string callerId, string? reqId, CancellationToken reqCt)
    {
        bool allMon = GetBool(args, "all_monitors") ?? false;
        return RunGuardedAsync(
            allMon ? "Scanning all monitors…" : "Reading screen…",
            isMutating: false,
            allMonitorsScan: allMon,
            callerId,
            reqId,
            reqCt,
            ct => HandleSeeScreenAsync(args, ct, skipWaitStable: false, lastClickMarker: null, isFollowUpCapture: false));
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

    private IpcResponse BuildCancellationResponse(CancellationToken reqCt)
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
            if (reqCt.IsCancellationRequested)
                return ErrorResponse("REQUEST_CANCELLED: Operation cancelled by client.");
            if (_clientDisconnectedStop)
                return ErrorResponse("CLIENT_DISCONNECTED: Session owner disconnected; active work halted.");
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
        bool changesOnly = seeAfter && (GetBool(args, "changes_only") ?? false);
        var preMon = GetCurrentMonitor();
        SettleBaseline? baseline = seeAfter ? _inspection.CaptureSettleBaseline(preMon) : null;
        ScreenCaptureResult? preUi = changesOnly
            ? _inspection.CaptureUiOnly(preMon, 1280, SpeedProfile, startingElementId: 1)
            : null;
        List<OcrLineInfo> preOcr = (changesOnly && EnableNativeOcr && _inspection.NativeOcrAvailable)
            ? (await _inspection.CaptureOcrOnlyAsync(preMon, ct)).Lines
            : new List<OcrLineInfo>();

        if (!recordClickMarker)
            _lastClickScreenPoint = null;

        var res = await innerAction();
        InvalidateLiveCachesAfterMutation();

        if (!res.Ok) return res;
        if (!seeAfter) return res;

        int? explicitSettle = GetInt(args, "settle_ms");
        bool waitStable = GetBool(args, "wait_stable") ?? !explicitSettle.HasValue;

        if (waitStable)
        {
            int minWait = explicitSettle.HasValue
                ? Math.Clamp(explicitSettle.Value, 20, 1500)
                : (SpeedProfile == SpeedProfile.Hyper ? 25 : SpeedProfile == SpeedProfile.Turbo ? 45 : 80);
            int defaultMax = SpeedProfile == SpeedProfile.Hyper ? 750 : SpeedProfile == SpeedProfile.Turbo ? 1100 : 1500;
            int maxWait = Math.Clamp(GetInt(args, "wait_stable_ms") ?? defaultMax, 200, 6000);
            await _inspection.WaitForVisualStabilityAsync(GetCurrentMonitor(), minWait, maxWait, ct, baseline, SpeedProfile);
        }
        else
        {
            int settleMs = explicitSettle ?? (SpeedProfile == SpeedProfile.Hyper ? 25 : SpeedProfile == SpeedProfile.Turbo ? 55 : 95);
            if (settleMs > 0)
                await _clock.DelayAsync(Math.Clamp(settleMs, 15, 4000), ct);
        }

        bool includeImage = GetBool(args, "include_image") ?? true;
        if (changesOnly && !includeImage)
        {
            string diffText = await BuildCompactChangesOnlySummaryAsync(GetCurrentMonitor(), preUi, preOcr, ct);
            return OkResponse($"{res.Text}\n---\n{diffText}".TrimEnd());
        }

        // skipWaitStable: true fixes the double visual-settle bug when caller passed wait_stable: true!
        var screen = await HandleSeeScreenAsync(args, ct, skipWaitStable: true, lastClickMarker: recordClickMarker ? _lastClickScreenPoint : null, isFollowUpCapture: true);
        if (changesOnly && screen.Ok)
        {
            string diffText = await BuildCompactChangesOnlySummaryAsync(GetCurrentMonitor(), preUi, preOcr, ct);
            screen.Text = $"{res.Text}\n---\n{diffText}";
        }
        else if (screen.Ok)
        {
            screen.Text = $"{res.Text}\n---\n{screen.Text}";
        }
        return screen;
    }

    private void InvalidateLiveCachesAfterMutation()
    {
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
            _lastImageCapture = null;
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
        Func<CancellationToken, Task<IpcResponse>> action)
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
            return BuildCancellationResponse(requestCt);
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

            var scope = new ExecutionScope(callerId, requestId, expectedSessionGen, expectedMutationGen, isMutating, execLinkedCts.Token);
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
            return BuildCancellationResponse(requestCt);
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

        // Update UI capture ONLY — preserves _lastImageCapture scale/crop for subsequent pixel coordinates!
        RegisterUiSnapshotGeneration(cap, mon);

        Log("UI", $"Fast {_inspection.UiaBackendName} scan on Monitor {mon.Index}: {cap.Elements.Count} elements in {sw.ElapsedMilliseconds}ms");
        return OkResponse(FormatScreenMetadata(cap, includeUiTree: true, includeImageInfo: false, sw.ElapsedMilliseconds));
    }

    private async Task<IpcResponse> HandleReadTextAsync(CancellationToken ct)
    {
        var mon = GetCurrentMonitor();
        if (!_inspection.NativeOcrAvailable)
            return ErrorResponse("Windows Native OCR (Windows.Media.Ocr) is not available on this system.");

        var (lines, ocrMs, backend) = await _inspection.CaptureOcrOnlyAsync(mon, ct);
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

        if (hasTextCond && (!_inspection.NativeOcrAvailable || !EnableNativeOcr))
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

            if (!changed)
            {
                return (false, $"WAIT_TIMEOUT: No visual change detected within {visElapsed}ms (timeout {timeoutMs}ms waiting for {desc}).");
            }

            if (!hasWindowCond && !hasElementCond && !hasTextCond)
            {
                return (true, $"Visual update settled in {visElapsed}ms.");
            }
        }

        // 2. Semantic window / element / text constraints (evaluated jointly on the same target scope)
        int pollMs = SpeedProfile == SpeedProfile.Hyper ? 60 : 90;
        using var dispScope = _inspection.ObservationBroker.SubscribeScoped(
            mon.Index,
            active => { if (active) _overlay.UpdateActionStatus($"Observing Mon {mon.Index}: {desc}"); });
        using var uiaSub = _inspection.SubscribeUiaChanges(mon);

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var (satisfied, matchMsg) = await TryEvaluateSemanticWaitOnceAsync(
                mon, windowTitle, processName, elementName, automationId, controlType,
                textQuery, nearText, hasWindowCond, hasElementCond, hasTextCond, startMs, ct);

            if (satisfied)
                return (true, matchMsg);

            long remainingMs = deadlineMs - _clock.ElapsedMs;
            if (remainingMs <= 0)
                break;

            await uiaSub.WaitForSignalOrPollSliceAsync(_clock, (int)Math.Min(pollMs, remainingMs), ct);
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
            bool needOcr = hasTextCond || (!string.IsNullOrWhiteSpace(nearText) && EnableNativeOcr && _inspection.NativeOcrAvailable);

            ScreenCaptureResult? ui = needUi
                ? _inspection.CaptureUiOnly(inspectMon, 1280, SpeedProfile, startingElementId: 1)
                : null;

            List<OcrLineInfo> ocrLines = new();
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
                ocrLines = ocrRes.Lines;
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

                if (needOcr && inspectMon.Index == framedMon.Index)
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

    private static List<(int ScreenX, int ScreenY, int ScreenW, int ScreenH)> CollectScopedAnchors(
        IReadOnlyList<UiElementInfo> uia,
        IReadOnlyList<OcrLineInfo> ocr,
        string nearText,
        long? requiredHandle,
        Win32.RECT? bounds)
    {
        var raw = new List<(int X, int Y, int W, int H)>();

        foreach (var el in TargetResolutionEngine.FindStrictUiaMatches(uia, nearText, null, null, requiredHandle, bounds, matchElementValue: true))
            raw.Add((el.ScreenX, el.ScreenY, el.ScreenW, el.ScreenH));

        foreach (var ph in TargetResolutionEngine.FindStrictOcrMatches(ocr, nearText, bounds))
            raw.Add((ph.ScreenX, ph.ScreenY, ph.ScreenW, ph.ScreenH));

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

    private async Task<IpcResponse> HandleSeeScreenAsync(
        JsonElement? args,
        CancellationToken ct,
        bool skipWaitStable = false,
        (int ScreenX, int ScreenY)? lastClickMarker = null,
        bool isFollowUpCapture = false)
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
                    await _clock.DelayAsync(SpeedProfile == SpeedProfile.Hyper ? 30 : 55, ct);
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
            int maxWait = Math.Clamp(GetInt(args, "wait_stable_ms") ?? (SpeedProfile == SpeedProfile.Hyper ? 800 : 1400), 200, 6000);
            await _inspection.WaitForVisualStabilityAsync(mon, SpeedProfile == SpeedProfile.Hyper ? 25 : 60, maxWait, ct, baseline: null, SpeedProfile);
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
                runOcr: runOcr,
                enableAutoOcr: EnableNativeOcr,
                regionX: rx, regionY: ry, regionW: rw, regionH: rh,
                previousImageCapture: _lastImageCapture,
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

        bool changesOnly = !isFollowUpCapture && (GetBool(args, "changes_only") ?? false);
        var priorBaseline = _changesBaseline;

        if (includeImage)
            _lastImageCapture = cap;
        if (includeUiTree)
            RegisterUiSnapshotGeneration(cap, mon);
        else
            InvalidateActiveGeneration(clearImageTransform: false);

        if (cap.OcrRan)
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
        if (changesOnly)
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
                    cap.IsCropped ? "region crop requested — returning fresh compact baseline" : "no valid scoped baseline on this monitor — returning fresh compact baseline");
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
                sb.AppendLine("Interactive UI elements: (none exposed via UIA — use OCR text=\"...\" or visual grid coordinates x, y)");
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
            sb.AppendLine($"OCR visible text ({dedupNote} — ALL clickable via text=\"...\" + optional near_text=\"...\"):");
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
        var mon = GetCurrentMonitor();
        var preUi = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
        var (sx, sy, targetDesc, highlightRect) = await ResolveTargetPointAsync(args, ct);
        var preTargetEl = FindClosestElementAtPoint(preUi.Elements, sx, sy);

        // Pre-action goal check when an explicit control-state expect is already satisfied
        if (TryGetExpectObject(args, out var preExpectObj) &&
            IsControlStateOnlyExpectation(preExpectObj) &&
            preTargetEl != null &&
            MatchesControlStateExpectation(preTargetEl, preExpectObj))
        {
            return OkResponse($"[skipped_already_satisfied] {targetDesc} already satisfies expected state.");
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

        string dispatchSummary;
        // Optional direct native UIA3 Invoke/Toggle/Select execution (instant, zero mouse travel)
        if (directUia && clicks == 1 && button.Equals("left", StringComparison.OrdinalIgnoreCase) && (modifiers == null || modifiers.Count == 0))
        {
            EnsureSideEffectAuthorized(requireWrite: true);
            if (_inspection.TryDirectInvoke(sx, sy, out string pattern))
            {
                _overlay.ShowClickRipple(sx, sy, label);
                Log("UIA", $"Direct UIA3 {pattern} on {label} ({sx},{sy})");
                dispatchSummary = $"Executed direct UIA3 {pattern} on {label}.";
                return await VerifyActionPostconditionAsync(args, mon, preUi, preTargetEl, sx, sy, dispatchSummary, ct);
            }
        }

        bool isUiaSemanticOrIdClick = GetInt(args, "element_id").HasValue ||
                                      !string.IsNullOrWhiteSpace(GetString(args, "element_name")) ||
                                      !string.IsNullOrWhiteSpace(GetString(args, "automation_id")) ||
                                      !string.IsNullOrWhiteSpace(GetString(args, "control_type"));
        long expectedWinHandle = preTargetEl?.WindowHandle is > 0
            ? preTargetEl.WindowHandle
            : (preUi.ForegroundWindow?.Handle ?? _inspection.GetForegroundWindowHandle());
        (int Width, int Height)? targetSize = highlightRect.HasValue ? (highlightRect.Value.W, highlightRect.Value.H) : null;
        var recheckBeforeDown = BuildPreMouseDownTargetRecheck(
            mon,
            expectedWinHandle,
            isUiaSemanticOrIdClick ? preTargetEl : null,
            sx,
            sy,
            targetDesc);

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

        return await VerifyActionPostconditionAsync(args, mon, preUi, preTargetEl, sx, sy, dispatchSummary, ct);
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

    private async Task<IpcResponse> HandleTypeAsync(JsonElement? args, CancellationToken ct)
    {
        string text = GetString(args, "text_to_type") ?? GetString(args, "text") ?? string.Empty;
        bool clearFirst = GetBool(args, "clear_first") ?? false;
        bool pressEnter = GetBool(args, "press_enter") ?? false;
        bool directUia = GetBool(args, "direct_uia") ?? false;

        var mon = GetCurrentMonitor();
        long expectedWindowHandle = _inspection.GetForegroundWindowHandle();
        int? targetSx = null, targetSy = null;

        if (HasTypeTargetPoint(args))
        {
            var (sx, sy, desc, rect) = await ResolveTargetPointAsync(
                args, ct,
                elementKey: "element_id", xKey: "x", yKey: "y",
                nameKey: "element_name", autoIdKey: "automation_id", textKey: "target_text");
            targetSx = sx;
            targetSy = sy;
            expectedWindowHandle = ResolveExpectedWindowHandleAtPoint(mon, sx, sy, expectedWindowHandle);
            if (rect.HasValue) _overlay.ShowHighlightBox(rect.Value.X, rect.Value.Y, rect.Value.W, rect.Value.H, $"Focus {desc}", 700);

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
                    VerifyTypingFocusOrThrow(mon, expectedWindowHandle, targetSx, targetSy, "pressing Enter after direct UIA3 SetValue");
                    await _input.PressKeysAsync("Enter", ct);
                }
                return OkResponse($"Set {text.Length} characters via direct UIA3{(pressEnter ? " and pressed Enter" : "")}.");
            }

            EnsureSideEffectAuthorized(requireWrite: true);
            var fieldSize = rect.HasValue ? ((int Width, int Height)?)(rect.Value.W, rect.Value.H) : null;
            await _input.ClickAsync(sx, sy, "left", 1, null, ct, fieldSize,
                BuildPreMouseDownTargetRecheck(mon, expectedWindowHandle, null, sx, sy, desc));
            _overlay.ShowClickRipple(sx, sy, $"Focus {desc}");
            await _clock.DelayAsync(SpeedProfile == SpeedProfile.Hyper ? 15 : 28, ct);
            expectedWindowHandle = ResolveExpectedWindowHandleAtPoint(mon, sx, sy, expectedWindowHandle);
        }

        // Verify actual foreground window and focused field before clearing, typing, pasting, or submitting Enter!
        VerifyTypingFocusOrThrow(mon, expectedWindowHandle, targetSx, targetSy, "typing");

        // Detect active terminal process so we never auto-send Ctrl+V (prints ^V in conhost)
        string fgProc = _inspection.GetForegroundProcessName();
        bool isTerminal = InputEngine.TerminalProcesses.Contains(fgProc);
        bool isRemote = ScreenCaptureService.IsRemoteCanvasProcess(fgProc);

        if (clearFirst)
        {
            EnsureSideEffectAuthorized(requireWrite: true);
            VerifyTypingFocusOrThrow(mon, expectedWindowHandle, targetSx, targetSy, "clearing field");
            await _input.PressKeysAsync("Ctrl+A", ct);
            await _clock.DelayAsync(SpeedProfile == SpeedProfile.Hyper ? 10 : 18, ct);
            EnsureSideEffectAuthorized(requireWrite: true);
            VerifyTypingFocusOrThrow(mon, expectedWindowHandle, targetSx, targetSy, "deleting selection");
            await _input.PressKeysAsync("Backspace", ct);
            await _clock.DelayAsync(SpeedProfile == SpeedProfile.Hyper ? 10 : 18, ct);
        }

        int pasteThreshold = SpeedProfile == SpeedProfile.Hyper ? 40 : 60;
        bool? explicitClip = GetBool(args, "use_clipboard");
        bool preferClipboard = explicitClip ?? (!isTerminal && !isRemote && text.Length > pasteThreshold);

        // P7 privacy invariant: NEVER display raw typed text, passwords, tokens, or clipboard contents on the overlay HUD!
        UpdateHudStatusRespectingBatch($"Typing into field ({text.Length} chars)…");

        bool pastedViaClipboard = false;
        EnsureSideEffectAuthorized(requireWrite: true);

        if (preferClipboard && text.Length > 0)
        {
            pastedViaClipboard = await TrySerializedSafeClipboardPasteAsync(mon, expectedWindowHandle, targetSx, targetSy, text, ct);
        }

        if (!pastedViaClipboard && text.Length > 0)
        {
            EnsureSideEffectAuthorized(requireWrite: true);
            VerifyTypingFocusOrThrow(mon, expectedWindowHandle, targetSx, targetSy, "direct typing");
            await _input.TypeTextAsync(text, ct);
        }

        Log("TYPE", $"Typed {text.Length} chars{(pastedViaClipboard ? " (verified paste)" : " (burst)")}{(pressEnter ? " + Enter" : "")}");

        if (pressEnter)
        {
            await _clock.DelayAsync(SpeedProfile == SpeedProfile.Hyper ? 12 : 20, ct);
            EnsureSideEffectAuthorized(requireWrite: true);
            VerifyTypingFocusOrThrow(mon, expectedWindowHandle, targetSx, targetSy, "pressing Enter");
            await _input.PressKeysAsync("Enter", ct);
        }

        return OkResponse($"Typed {text.Length} characters{(pressEnter ? " and pressed Enter" : "")}.");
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

    private void VerifyTypingFocusOrThrow(MonitorInfoDto mon, long expectedWindowHandle, int? targetSx, int? targetSy, string phase)
    {
        long actualFg = _inspection.GetForegroundWindowHandle();
        if (expectedWindowHandle != 0 && actualFg != 0 && actualFg != expectedWindowHandle)
        {
            throw new SafetyAbortException(ErrorResponse(
                $"FOCUS_STOLEN: Foreground window changed from handle={expectedWindowHandle} to handle={actualFg} before {phase}; aborted to prevent unintended input or submission."));
        }

        var liveUi = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
        if (expectedWindowHandle != 0 && liveUi.ForegroundWindow != null && liveUi.ForegroundWindow.Handle != expectedWindowHandle)
        {
            throw new SafetyAbortException(ErrorResponse(
                $"FOCUS_STOLEN: Active window is now \"{liveUi.ForegroundWindow.Title}\" ({liveUi.ForegroundWindow.ProcessName}) instead of expected window handle={expectedWindowHandle} before {phase}; aborted."));
        }

        var focusedEl = liveUi.Elements.FirstOrDefault(e => e.HasFocus);
        if (focusedEl != null)
        {
            if (expectedWindowHandle != 0 && focusedEl.WindowHandle != 0 && focusedEl.WindowHandle != expectedWindowHandle)
            {
                throw new SafetyAbortException(ErrorResponse(
                    $"FOCUS_STOLEN: Focused control {focusedEl.ControlType} \"{focusedEl.Name}\" belongs to window handle={focusedEl.WindowHandle} instead of expected handle={expectedWindowHandle} before {phase}; aborted."));
            }

            if (targetSx.HasValue && targetSy.HasValue)
            {
                int sx = targetSx.Value;
                int sy = targetSy.Value;
                bool insideFocused = sx >= focusedEl.ScreenX - 48 &&
                                     sx <= focusedEl.ScreenX + focusedEl.ScreenW + 48 &&
                                     sy >= focusedEl.ScreenY - 48 &&
                                     sy <= focusedEl.ScreenY + focusedEl.ScreenH + 48;
                if (!insideFocused)
                {
                    throw new SafetyAbortException(ErrorResponse(
                        $"FOCUS_MISMATCH: Target field at ({sx},{sy}) does not hold keyboard focus (focused control is {focusedEl.ControlType} \"{focusedEl.Name}\") before {phase}; aborted."));
                }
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
    /// and restores prior content ONLY if the clipboard is still owned by this paste operation.
    /// </summary>
    private async Task<bool> TrySerializedSafeClipboardPasteAsync(
        MonitorInfoDto mon,
        long expectedWindowHandle,
        int? targetSx,
        int? targetSy,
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
            VerifyTypingFocusOrThrow(mon, expectedWindowHandle, targetSx, targetSy, "writing paste buffer");

            if (!_input.TryWriteClipboardAndConfirm(text, out uint ownedSequence))
            {
                // Clipboard contention or failed readback -> NEVER press Ctrl+V (prevents pasting stale user clipboard)!
                return false;
            }

            try
            {
                await _clock.DelayAsync(18, ct);
                EnsureSideEffectAuthorized(requireWrite: true);
                VerifyTypingFocusOrThrow(mon, expectedWindowHandle, targetSx, targetSy, "pasting via Ctrl+V");
                await _input.PressKeysAsync("Ctrl+V", ct);
                await _clock.DelayAsync(SpeedProfile == SpeedProfile.Hyper ? 28 : 45, ct);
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

            if (expectedElement == null)
            {
                EnsurePointInsideAuthorizedScope(mon, initialSx, initialSy, targetDesc);
                return (initialSx, initialSy);
            }

            var liveUi = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
            if (expectedWindowHandle != 0 && liveUi.ForegroundWindow != null && liveUi.ForegroundWindow.Handle != expectedWindowHandle)
            {
                throw new SafetyAbortException(ErrorResponse(
                    $"FOCUS_STOLEN: Active window changed to \"{liveUi.ForegroundWindow.Title}\" ({liveUi.ForegroundWindow.ProcessName}) before mouse-down on {targetDesc}; aborted click."));
            }

            var liveMatch = FindMatchingIdentityInLiveSnapshot(expectedElement, liveUi.Elements);
            if (liveMatch == null || double.Hypot(liveMatch.CenterScreenX - initialSx, liveMatch.CenterScreenY - initialSy) > 32.0)
            {
                throw new TargetResolutionException(
                    TargetFailureKind.Stale,
                    $"Pre-mouse-down recheck aborted click: target {targetDesc} moved or changed identity during cursor approach.");
            }

            int updatedX = liveMatch.CenterScreenX;
            int updatedY = liveMatch.CenterScreenY;
            EnsurePointInsideAuthorizedScope(mon, updatedX, updatedY, targetDesc);
            _lastClickScreenPoint = (updatedX, updatedY);
            _lastFocalTargetRect = (liveMatch.ScreenX, liveMatch.ScreenY, liveMatch.ScreenW, liveMatch.ScreenH);
            return (updatedX, updatedY);
        };
    }

    private async Task<IpcResponse> HandleRunActionsAsync(JsonElement? args, CancellationToken ct)
    {
        if (!args.HasValue || !args.Value.TryGetProperty("steps", out var stepsEl) || stepsEl.ValueKind != JsonValueKind.Array)
            return ErrorResponse("BATCH_INVALID: Missing 'steps' array.");

        var stepList = stepsEl.EnumerateArray().ToList();

        // P5.1: Validate the ENTIRE batch's structure, required fields, and allowed operations BEFORE Step 1!
        string? validationError = ValidateBatchBeforeDispatch(stepList);
        if (validationError != null)
            return ErrorResponse(validationError);

        bool screenshotAfter = GetBool(args, "screenshot_after") ?? true;
        bool includeImage = GetBool(args, "include_image") ?? true;
        bool changesOnly = GetBool(args, "changes_only") ?? false;
        int stepDelay = SpeedProfile switch
        {
            SpeedProfile.Hyper => 12,
            SpeedProfile.Turbo => 22,
            _ => 38
        };

        var startMon = GetCurrentMonitor();
        SettleBaseline? baseline = screenshotAfter ? _inspection.CaptureSettleBaseline(startMon) : null;
        ScreenCaptureResult? preBatchUiSnapshot = (changesOnly || stepList.Count > 0)
            ? _inspection.CaptureUiOnly(startMon, 1280, SpeedProfile, startingElementId: 1)
            : null;
        List<OcrLineInfo> preBatchOcrSnapshot = (changesOnly && EnableNativeOcr && _inspection.NativeOcrAvailable)
            ? (await _inspection.CaptureOcrOnlyAsync(startMon, ct)).Lines
            : new List<OcrLineInfo>();

        long workingWindowHandle = preBatchUiSnapshot?.ForegroundWindow?.Handle ?? _inspection.GetForegroundWindowHandle();
        bool baselineHadPassword = preBatchUiSnapshot?.Elements.Any(e => string.Equals(e.Value, "[password]", StringComparison.OrdinalIgnoreCase)) ?? false;

        SettleBaseline? pendingVisualWaitBaseline = null;
        int pendingVisualWaitMonitorIndex = -1;
        _lastClickScreenPoint = null;
        _lastFocalTargetRect = null;

        int executed = 0;
        var completedNums = new List<int>(stepList.Count);
        var summary = new StringBuilder();
        bool anyClickInBatch = false;
        string batchTaskPrefix = SanitizeBatchTaskPrefix(GetString(args, "task_label") ?? _currentTaskLabel);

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

                // P5.4: Stop before any unexpected modal, login, approval, or elevated prompt!
                var promptBlock = CheckUnexpectedModalOrPromptBeforeStep(
                    stepIndex: i,
                    action: action,
                    step: step,
                    workingWindowHandle: workingWindowHandle,
                    baselineHadPassword: baselineHadPassword);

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
                        screenshotAfter: screenshotAfter,
                        includeImage: includeImage && !promptBlock.Value.SuppressImage,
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

                if ((action == "click" || action == "ensure_checked") && res.Ok && _lastClickScreenPoint.HasValue)
                    anyClickInBatch = true;

                if (action is not ("wait_for" or "wait" or "highlight"))
                    InvalidateLiveCachesAfterMutation();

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
                        screenshotAfter: screenshotAfter,
                        includeImage: includeImage,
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

                // P6.5: Read-only next-step prediction for step i+1 only (discarded automatically on generation/scope change)
                if (i + 1 < stepList.Count && _lastUiCapture != null)
                {
                    var nextStep = stepList[i + 1];
                    _predictor.PrecomputeForNextStepOnly(
                        sessionId: _currentSessionId,
                        uiGeneration: _currentGeneration,
                        monitorIndex: GetCurrentMonitor().Index,
                        fgWindowHandle: workingWindowHandle,
                        nextStepIndex: i + 1,
                        elementName: GetString(nextStep, "element_name"),
                        automationId: GetString(nextStep, "automation_id"),
                        controlType: GetString(nextStep, "control_type"),
                        textQuery: GetString(nextStep, "text") ?? GetString(nextStep, "target_text"),
                        authorizedUia: _lastUiCapture.Elements,
                        authorizedOcr: _lastOcrLines);
                }

                // Skip inter-step delay after the final step or immediately before an explicit wait_for
                if (i + 1 < stepList.Count && nextAction != "wait_for")
                {
                    if (needPostScrollSettle)
                    {
                        await _inspection.WaitForVisualStabilityAsync(
                            GetCurrentMonitor(),
                            minWaitMs: SpeedProfile == SpeedProfile.Hyper ? 45 : 70,
                            maxWaitMs: SpeedProfile == SpeedProfile.Hyper ? 380 : 500,
                            ct,
                            scrollBaseline,
                            SpeedProfile);
                    }
                    else
                    {
                        await _clock.DelayAsync(stepDelay, ct);
                    }
                }
            }
        }
        finally
        {
            _activeBatchHudContext = null;
        }

        _overlay.UpdateActionStatus($"{batchTaskPrefix} · Completed {stepList.Count} of {stepList.Count}");

        if (screenshotAfter)
        {
            bool waitStable = GetBool(args, "wait_stable") ?? true;
            if (waitStable)
            {
                int minWait = SpeedProfile == SpeedProfile.Hyper ? 25 : SpeedProfile == SpeedProfile.Turbo ? 45 : 80;
                int defaultMax = SpeedProfile == SpeedProfile.Hyper ? 750 : SpeedProfile == SpeedProfile.Turbo ? 1100 : 1500;
                int maxWait = Math.Clamp(GetInt(args, "wait_stable_ms") ?? defaultMax, 200, 6000);
                await _inspection.WaitForVisualStabilityAsync(GetCurrentMonitor(), minWait, maxWait, ct, baseline, SpeedProfile);
            }
            else
            {
                await _clock.DelayAsync(SpeedProfile == SpeedProfile.Hyper ? 25 : 55, ct);
            }

            if (changesOnly && !includeImage)
            {
                string diffText = await BuildCompactChangesOnlySummaryAsync(GetCurrentMonitor(), preBatchUiSnapshot, preBatchOcrSnapshot, ct);
                return OkResponse($"Completed {executed} batched actions:\n{summary}\n---\n{diffText}".TrimEnd());
            }

            var screen = await HandleSeeScreenAsync(args, ct, skipWaitStable: true, lastClickMarker: anyClickInBatch ? _lastClickScreenPoint : null, isFollowUpCapture: true);
            if (changesOnly && screen.Ok)
            {
                string diffText = await BuildCompactChangesOnlySummaryAsync(GetCurrentMonitor(), preBatchUiSnapshot, preBatchOcrSnapshot, ct);
                screen.Text = $"Completed {executed} batched actions:\n{summary}\n---\n{diffText}";
            }
            else if (screen.Ok)
            {
                screen.Text = $"Completed {executed} batched actions:\n{summary}\n---\n{screen.Text}";
            }
            return screen;
        }

        return OkResponse($"Completed {executed} batched actions:\n{summary}".TrimEnd());
    }

    private string? ValidateBatchBeforeDispatch(IReadOnlyList<JsonElement> steps)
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

                    bool hasControlSelector = GetInt(step, "element_id").HasValue ||
                                              !string.IsNullOrWhiteSpace(GetString(step, "element_name")) ||
                                              !string.IsNullOrWhiteSpace(GetString(step, "automation_id")) ||
                                              !string.IsNullOrWhiteSpace(GetString(step, "control_type"));
                    if (!hasControlSelector)
                        return $"BATCH_INVALID: Step {num} ('ensure_checked') requires a UIA control selector (element_name, element_id, automation_id, or control_type).";
                    break;
                }

                case "click":
                case "highlight":
                {
                    if (!HasTargetPoint(step))
                        return $"BATCH_INVALID: Step {num} ('{action}') requires a target (element_id, element_name, automation_id, control_type, text, or x+y).";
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
                        return $"BATCH_INVALID: Step {num} ('{action}') requires a start target.";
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
                        bool hasDest = GetInt(step, "to_element_id").HasValue ||
                                       !string.IsNullOrWhiteSpace(GetString(step, "to_element_name")) ||
                                       !string.IsNullOrWhiteSpace(GetString(step, "to_automation_id")) ||
                                       !string.IsNullOrWhiteSpace(GetString(step, "to_text")) ||
                                       (hasToX && hasToY);
                        if (!hasDest)
                            return $"BATCH_INVALID: Step {num} ('drag') requires a destination target (to_element_id, to_element_name, to_text, or to_x+to_y).";
                    }
                    break;
                }

                case "type":
                {
                    bool hasTextProp = (step.TryGetProperty("text", out var t1) && t1.ValueKind == JsonValueKind.String) ||
                                       (step.TryGetProperty("text_to_type", out var t2) && t2.ValueKind == JsonValueKind.String);
                    if (!hasTextProp)
                        return $"BATCH_INVALID: Step {num} ('type') requires string field 'text'.";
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
                    bool hasCond = !string.IsNullOrWhiteSpace(GetString(step, "window_title")) ||
                                   !string.IsNullOrWhiteSpace(GetString(step, "process_name")) ||
                                   !string.IsNullOrWhiteSpace(GetString(step, "element_name")) ||
                                   !string.IsNullOrWhiteSpace(GetString(step, "automation_id")) ||
                                   !string.IsNullOrWhiteSpace(GetString(step, "control_type")) ||
                                   !string.IsNullOrWhiteSpace(GetString(step, "text")) ||
                                   (GetBool(step, "visual_change") ?? false);
                    if (!hasCond)
                        return $"BATCH_INVALID: Step {num} ('wait_for') requires at least one wait condition.";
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

        // 1. Resolve unique UIA control in scope (allowing 1 bounded read-only refresh if initially missing)
        var targetEl = await ResolveUniqueUiaControlForEnsureAsync(mon, step, ct);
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

        // 2. Skip already-satisfied goal with ZERO clicks!
        if (initialChecked == desiredChecked)
        {
            UpdateBatchVerificationHudIfActive();
            string stateWord = desiredChecked ? "checked" : "unchecked";
            Log("VERIFY", $"Skipped {controlLabel} (already {stateWord})");
            return OkResponse($"[skipped_already_satisfied] {controlLabel} is already {stateWord}.");
        }

        // 3. Subscribe to UIA & display changes BEFORE dispatch, apply ONE permitted action, immediately recheck, then wait with bounded polling fallback!
        EnsureSideEffectAuthorized(requireWrite: true);
        EnsurePointInsideAuthorizedScope(mon, targetEl.CenterScreenX, targetEl.CenterScreenY, controlLabel);

        using var dispScope = _inspection.ObservationBroker.SubscribeScoped(mon.Index);
        using var uiaSub = _inspection.SubscribeUiaChanges(mon, targetEl.WindowHandle != 0 ? targetEl.WindowHandle : null);

        int sx = targetEl.CenterScreenX;
        int sy = targetEl.CenterScreenY;
        _lastClickScreenPoint = (sx, sy);
        UpdateHudStatusRespectingBatch($"Set {controlLabel} → {(desiredChecked ? "checked" : "unchecked")}");
        _overlay.ShowHighlightBox(targetEl.ScreenX, targetEl.ScreenY, targetEl.ScreenW, targetEl.ScreenH, controlLabel, 700);

        bool invokedDirect = false;
        if (directUia && _inspection.TryDirectInvoke(sx, sy, out string pat))
        {
            invokedDirect = true;
            _overlay.ShowClickRipple(sx, sy, $"{pat} {controlLabel}");
            Log("UIA", $"Direct UIA3 {pat} on {controlLabel} ({sx},{sy})");
        }
        else
        {
            Log("CLICK", $"Toggle {controlLabel} at screen ({sx},{sy})");
            long expectedWin = targetEl.WindowHandle != 0 ? targetEl.WindowHandle : _inspection.GetForegroundWindowHandle();
            await _input.ClickAsync(
                sx,
                sy,
                "left",
                1,
                null,
                ct,
                targetSize: (targetEl.ScreenW, targetEl.ScreenH),
                preMouseDownRecheck: BuildPreMouseDownTargetRecheck(mon, expectedWin, targetEl, sx, sy, controlLabel));
            if (_lastClickScreenPoint.HasValue)
            {
                sx = _lastClickScreenPoint.Value.ScreenX;
                sy = _lastClickScreenPoint.Value.ScreenY;
            }
            _overlay.ShowClickRipple(sx, sy, $"Toggle {controlLabel}");
        }

        InvalidateLiveCachesAfterMutation();
        UpdateBatchVerificationHudIfActive();

        // 4. Immediate state recheck + coalesced event/polling wait within timeout_ms (NEVER re-clicking!)
        long startMs = _clock.ElapsedMs;
        long deadlineMs = startMs + timeoutMs;
        int pollMs = SpeedProfile == SpeedProfile.Hyper ? 40 : 65;
        string lastObservedState = targetEl.ToggleState ?? (targetEl.IsSelected?.ToString() ?? "unknown");

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var refreshed = TryRelocateSameUiaControlInScope(mon, step, targetEl, out var liveOcr);
            _ = liveOcr;

            if (refreshed != null)
            {
                _lastFocalTargetRect = (refreshed.ScreenX, refreshed.ScreenY, refreshed.ScreenW, refreshed.ScreenH);
                lastObservedState = refreshed.ToggleState ?? (refreshed.IsSelected.HasValue ? (refreshed.IsSelected.Value ? "selected" : "unselected") : "unknown");

                if (TryReadKnownCheckedState(refreshed, out bool nowChecked, out bool nowIndet))
                {
                    if (nowChecked == desiredChecked)
                    {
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
                lastObservedState = "control disappeared or moved out of scope";
            }

            long rem = deadlineMs - _clock.ElapsedMs;
            if (rem <= 0) break;
            await uiaSub.WaitForSignalOrPollSliceAsync(_clock, (int)Math.Min(pollMs, rem), ct);
        }

        return ErrorResponse(
            $"POSTCONDITION_FAILED: {controlLabel} did not transition to {(desiredChecked ? "checked" : "unchecked")} within {timeoutMs}ms after 1 action (observed state: {lastObservedState}). Did NOT click a second time.");
    }

    private async Task<UiElementInfo> ResolveUniqueUiaControlForEnsureAsync(MonitorInfoDto mon, JsonElement step, CancellationToken ct)
    {
        int? elId = GetInt(step, "element_id");
        if (elId.HasValue)
        {
            var (sx, sy, _, _) = await ResolveAndVerifyElementIdAsync(mon, elId.Value, ct);
            var live = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
            var found = FindClosestElementAtPoint(live.Elements, sx, sy);
            if (found == null)
                throw new TargetResolutionException(TargetFailureKind.Stale, $"Element ID [{elId.Value}] could not be matched to a live UIA control.");
            return found;
        }

        string? elName = GetString(step, "element_name");
        string? autoId = GetString(step, "automation_id");
        string? controlType = GetString(step, "control_type");
        string? nearText = GetString(step, "near_text");
        bool hasExplicitMatchIdx = HasExplicitProperty(step, "match_index");
        int? explicitMatchIdx = hasExplicitMatchIdx ? GetInt(step, "match_index") : null;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var ui = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
            IReadOnlyList<OcrLineInfo> ocr = Array.Empty<OcrLineInfo>();
            if (!string.IsNullOrWhiteSpace(nearText) && EnableNativeOcr && _inspection.NativeOcrAvailable)
            {
                ocr = (await _inspection.CaptureOcrOnlyAsync(mon, ct)).Lines;
            }

            long fgHandle = ui.ForegroundWindow?.Handle ?? _inspection.GetForegroundWindowHandle();
            var fgBounds = _inspection.GetForegroundBoundsOnMonitor(mon);

            (int ScreenX, int ScreenY, int ScreenW, int ScreenH)? uniqueAnchor = null;
            if (!string.IsNullOrWhiteSpace(nearText))
            {
                var anchors = CollectStrictAnchors(ui.Elements, ocr, nearText, fgHandle, fgBounds);
                if (anchors.Count == 0)
                {
                    if (attempt == 0) { await _clock.DelayAsync(15, ct); continue; }
                    string safe = TargetResolutionEngine.FormatSafeCandidates(ui.Elements, ocr, nearText, null, null);
                    throw new TargetResolutionException(TargetFailureKind.NotFound, $"Anchor near_text=\"{nearText}\" was not found on Monitor {mon.Index}. {safe}");
                }
                if (anchors.Count > 1)
                {
                    throw new TargetResolutionException(TargetFailureKind.Ambiguous, $"Anchor near_text=\"{nearText}\" matched {anchors.Count} rows on Monitor {mon.Index}.");
                }
                uniqueAnchor = anchors[0];
            }

            var matches = TargetResolutionEngine.FindStrictUiaMatches(ui.Elements, elName, autoId, controlType);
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

            if (explicitMatchIdx.HasValue)
            {
                if (explicitMatchIdx.Value < 0 || explicitMatchIdx.Value >= matches.Count)
                    throw new TargetResolutionException(TargetFailureKind.NotFound, $"match_index={explicitMatchIdx.Value} is out of range for {matches.Count} candidate(s).");
                return matches[explicitMatchIdx.Value];
            }

            if (matches.Count > 1)
            {
                throw new TargetResolutionException(TargetFailureKind.Ambiguous, $"Matched {matches.Count} duplicate UIA controls for '{elName ?? controlType}'. Supply a unique near_text anchor, automation_id, or explicit match_index.");
            }

            return matches[0];
        }

        throw new TargetResolutionException(TargetFailureKind.NotFound, "Control could not be resolved.");
    }

    private UiElementInfo? TryRelocateSameUiaControlInScope(
        MonitorInfoDto mon,
        JsonElement step,
        UiElementInfo original,
        out List<UiElementInfo> liveElements)
    {
        var ui = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
        liveElements = ui.Elements;

        var byIdentity = FindMatchingIdentityInLiveSnapshot(original, ui.Elements);
        if (byIdentity != null)
            return byIdentity;

        string? elName = GetString(step, "element_name") ?? original.Name;
        string? autoId = GetString(step, "automation_id") ?? original.AutomationId;
        string? controlType = GetString(step, "control_type") ?? original.ControlType;
        var matches = TargetResolutionEngine.FindStrictUiaMatches(ui.Elements, elName, autoId, controlType, original.WindowHandle != 0 ? original.WindowHandle : null);
        if (matches.Count == 1)
            return matches[0];

        return matches
            .OrderBy(m => double.Hypot(m.CenterScreenX - original.CenterScreenX, m.CenterScreenY - original.CenterScreenY))
            .FirstOrDefault(m => double.Hypot(m.CenterScreenX - original.CenterScreenX, m.CenterScreenY - original.CenterScreenY) <= 64.0);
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
        int sx,
        int sy,
        string dispatchSummary,
        CancellationToken ct)
    {
        UpdateBatchVerificationHudIfActive();
        if (TryGetExpectObject(args, out var expectObj))
        {
            var (ok, detail) = await WaitForExpectPostconditionAsync(expectObj, mon, sx, sy, preTargetEl, ct);
            if (!ok)
                return ErrorResponse($"POSTCONDITION_FAILED: {dispatchSummary} {detail}");
            return OkResponse($"[verified] {dispatchSummary} ({detail})");
        }

        // Natural UIA state transition check (toggle, selection, expand/collapse, or dialog open/close)
        var postUi = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
        bool windowChanged = (preUi.ForegroundWindow?.Handle ?? 0) != (postUi.ForegroundWindow?.Handle ?? 0) ||
                             preUi.Windows.Count != postUi.Windows.Count;

        bool controlStateChanged = false;
        if (preTargetEl != null)
        {
            var postEl = FindMatchingIdentityInLiveSnapshot(preTargetEl, postUi.Elements) ?? FindClosestElementAtPoint(postUi.Elements, sx, sy);
            if (postEl != null)
            {
                controlStateChanged =
                    !string.Equals(preTargetEl.ToggleState, postEl.ToggleState, StringComparison.OrdinalIgnoreCase) ||
                    preTargetEl.IsSelected != postEl.IsSelected ||
                    !string.Equals(preTargetEl.ExpandState, postEl.ExpandState, StringComparison.OrdinalIgnoreCase);
            }
        }

        if (controlStateChanged || windowChanged)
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
        if (HasTypeTargetPoint(step))
        {
            try
            {
                var (sx, sy, desc, rect) = await ResolveTargetPointAsync(
                    step, ct, "element_id", "x", "y", "element_name", "automation_id", "target_text");
                if (rect.HasValue) _lastFocalTargetRect = rect.Value;
                var preUi = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
                preEl = FindClosestElementAtPoint(preUi.Elements, sx, sy);

                if (!pressEnter && (clearFirst || directUia) && preEl?.Value != null &&
                    !string.Equals(preEl.Value, "[password]", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(preEl.Value, desiredText, StringComparison.Ordinal) &&
                    (!TryGetExpectObject(step, out var preExp) || (IsControlStateOnlyExpectation(preExp) && MatchesControlStateExpectation(preEl, preExp))))
                {
                    return OkResponse($"[skipped_already_satisfied] {desc} already has expected value.");
                }
            }
            catch
            {
                // Let HandleTypeAsync report target resolution error cleanly
            }
        }

        var res = await HandleTypeAsync(step, ct);
        if (!res.Ok) return res;
        UpdateBatchVerificationHudIfActive();

        if (TryGetExpectObject(step, out var expectObj))
        {
            int cx = _lastFocalTargetRect.HasValue ? _lastFocalTargetRect.Value.X + _lastFocalTargetRect.Value.W / 2 : mon.X + mon.Width / 2;
            int cy = _lastFocalTargetRect.HasValue ? _lastFocalTargetRect.Value.Y + _lastFocalTargetRect.Value.H / 2 : mon.Y + mon.Height / 2;
            var (ok, detail) = await WaitForExpectPostconditionAsync(expectObj, mon, cx, cy, preEl, ct);
            if (!ok)
                return ErrorResponse($"POSTCONDITION_FAILED: {res.Text} {detail}");
            return OkResponse($"[verified] {res.Text} ({detail})");
        }

        if (!pressEnter && preEl != null)
        {
            var postUi = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
            var postEl = FindMatchingIdentityInLiveSnapshot(preEl, postUi.Elements) ??
                         FindClosestElementAtPoint(postUi.Elements, preEl.CenterScreenX, preEl.CenterScreenY);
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
            var (ok, detail) = await WaitForExpectPostconditionAsync(expectObj, mon, mon.X + mon.Width / 2, mon.Y + mon.Height / 2, null, ct);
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
        var res = await runner();
        if (!res.Ok) return res;
        UpdateBatchVerificationHudIfActive();

        if (TryGetExpectObject(step, out var expectObj))
        {
            var mon = GetCurrentMonitor();
            int cx = _lastFocalTargetRect.HasValue ? _lastFocalTargetRect.Value.X + _lastFocalTargetRect.Value.W / 2 : mon.X + mon.Width / 2;
            int cy = _lastFocalTargetRect.HasValue ? _lastFocalTargetRect.Value.Y + _lastFocalTargetRect.Value.H / 2 : mon.Y + mon.Height / 2;
            var (ok, detail) = await WaitForExpectPostconditionAsync(expectObj, mon, cx, cy, null, ct);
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
        CancellationToken ct)
    {
        int timeoutMs = Math.Clamp(GetInt(exp, "timeout_ms") ?? 1500, 100, 20000);
        long startMs = _clock.ElapsedMs;
        long deadlineMs = startMs + timeoutMs;
        int pollMs = SpeedProfile == SpeedProfile.Hyper ? 45 : 70;
        string lastReason = "postcondition not yet met";

        string? expWindowTitle = GetString(exp, "window_title");
        string? expElementName = GetString(exp, "element_name");
        string? expElementAbsent = GetString(exp, "element_absent");
        string? expControlType = GetString(exp, "control_type");
        string? expAutoId = GetString(exp, "automation_id");
        string? expText = GetString(exp, "text");
        string? expTextAbsent = GetString(exp, "text_absent");
        string? expNearText = GetString(exp, "near_text");

        bool needsControlCheck =
            GetBool(exp, "checked").HasValue ||
            !string.IsNullOrWhiteSpace(GetString(exp, "toggle_state")) ||
            GetBool(exp, "selected").HasValue ||
            GetBool(exp, "expanded").HasValue ||
            !string.IsNullOrWhiteSpace(GetString(exp, "expand_state")) ||
            HasExplicitProperty(exp, "value") ||
            !string.IsNullOrWhiteSpace(GetString(exp, "value_contains"));

        bool needsOcr = (!string.IsNullOrWhiteSpace(expText) || !string.IsNullOrWhiteSpace(expTextAbsent) || !string.IsNullOrWhiteSpace(expNearText)) &&
                        EnableNativeOcr && _inspection.NativeOcrAvailable;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            bool ok = true;
            var details = new List<string>(3);

            var ui = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
            List<OcrLineInfo> ocr = needsOcr
                ? (await _inspection.CaptureOcrOnlyAsync(mon, ct)).Lines
                : new List<OcrLineInfo>();

            if (!string.IsNullOrWhiteSpace(expWindowTitle))
            {
                var win = ui.Windows.FirstOrDefault(w => !w.IsMinimized && TargetResolutionEngine.WindowTitleMatchesExpected(w.Title, expWindowTitle));
                if (win == null) { ok = false; lastReason = $"expected window \"{expWindowTitle}\" not visible"; }
                else details.Add($"window=\"{win.Title}\"");
            }

            if (ok && needsControlCheck)
            {
                UiElementInfo? liveCtrl = referenceElement != null
                    ? (FindMatchingIdentityInLiveSnapshot(referenceElement, ui.Elements) ?? FindClosestElementAtPoint(ui.Elements, targetSx, targetSy))
                    : FindClosestElementAtPoint(ui.Elements, targetSx, targetSy);

                if (liveCtrl == null || !MatchesControlStateExpectation(liveCtrl, exp))
                {
                    ok = false;
                    lastReason = liveCtrl == null
                        ? "target control no longer present"
                        : $"control \"{liveCtrl.Name}\" state (toggle={liveCtrl.ToggleState ?? "n/a"}, selected={liveCtrl.IsSelected?.ToString() ?? "n/a"}, valueLen={liveCtrl.Value?.Length ?? 0}) did not match expect";
                }
                else
                {
                    details.Add($"control \"{liveCtrl.Name}\" state matched");
                }
            }

            if (ok && !string.IsNullOrWhiteSpace(expElementName))
            {
                var matches = TargetResolutionEngine.FindStrictUiaMatches(ui.Elements, expElementName, expAutoId, expControlType, matchElementValue: true);
                if (matches.Count == 0) { ok = false; lastReason = $"expected element \"{expElementName}\" not found"; }
                else details.Add($"element \"{expElementName}\" present");
            }

            if (ok && !string.IsNullOrWhiteSpace(expElementAbsent))
            {
                var matches = TargetResolutionEngine.FindStrictUiaMatches(ui.Elements, expElementAbsent, null, null, matchElementValue: true);
                if (matches.Count > 0) { ok = false; lastReason = $"element \"{expElementAbsent}\" is still present"; }
                else details.Add($"element \"{expElementAbsent}\" absent");
            }

            if (ok && !string.IsNullOrWhiteSpace(expText))
            {
                var txtMatches = TargetResolutionEngine.FindStrictOcrMatches(ocr, expText);
                if (txtMatches.Count == 0) { ok = false; lastReason = $"expected OCR text \"{expText}\" not visible"; }
                else details.Add($"text \"{expText}\" visible");
            }

            if (ok && !string.IsNullOrWhiteSpace(expTextAbsent))
            {
                var txtMatches = TargetResolutionEngine.FindStrictOcrMatches(ocr, expTextAbsent);
                if (txtMatches.Count > 0) { ok = false; lastReason = $"OCR text \"{expTextAbsent}\" is still visible"; }
                else details.Add($"text \"{expTextAbsent}\" absent");
            }

            if (ok)
                return (true, string.Join(", ", details));

            long rem = deadlineMs - _clock.ElapsedMs;
            if (rem <= 0) break;
            await _clock.DelayAsync((int)Math.Min(pollMs, rem), ct);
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
        bool baselineHadPassword)
    {
        if (action is "wait" or "highlight")
            return null;

        var mon = GetCurrentMonitor();
        var ui = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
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

        bool canAttachImage = screenshotAfter && includeImage && IsSessionAuthorizedForRecoveryCapture();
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
                    runOcr: GetBool(batchArgs, "ocr"),
                    enableAutoOcr: EnableNativeOcr,
                    regionX: cropL,
                    regionY: cropT,
                    regionW: cropW,
                    regionH: cropH,
                    previousImageCapture: null,
                    lastClickMarker: anyClickInBatch ? _lastClickScreenPoint : null,
                    startingElementId: startId,
                    ct: ct);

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

        JsonElement? safeArgs = BuildWaitSeeAfterCaptureArgs(batchArgs);
        if (!canAttachImage)
        {
            safeArgs = JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["include_image"] = false });
        }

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
        CancellationToken ct)
    {
        int startId = ReserveStartingElementId();
        var postUi = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startId);
        RegisterUiSnapshotGeneration(postUi, mon);

        List<OcrLineInfo> postOcr = (EnableNativeOcr && _inspection.NativeOcrAvailable)
            ? (await _inspection.CaptureOcrOnlyAsync(mon, ct)).Lines
            : new List<OcrLineInfo>();
        if (postOcr.Count > 0)
        {
            _lastOcrLines = postOcr;
            _lastOcrMonitorIndex = mon.Index;
            _lastOcrCaptureMs = _clock.ElapsedMs;
        }
        postUi.OcrRan = postOcr.Count > 0;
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
                "monitor or baseline scope changed — returning fresh compact baseline");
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
            sb.AppendLine($"Screenshot image size: {postUi.ImageWidth}x{postUi.ImageHeight}");

        string prevFg = preUi.ForegroundWindow != null ? $"\"{preUi.ForegroundWindow.Title}\" ({preUi.ForegroundWindow.ProcessName})" : "(none)";
        string currFg = postUi.ForegroundWindow != null ? $"\"{postUi.ForegroundWindow.Title}\" ({postUi.ForegroundWindow.ProcessName})" : "(none)";
        if (!string.Equals(prevFg, currFg, StringComparison.Ordinal))
            sb.AppendLine($"Active window changed: {prevFg} -> {currFg}");
        else
            sb.AppendLine($"Active window: {currFg} (unchanged)");

        static string ElSig(UiElementInfo e) =>
            $"{e.ControlType}|{e.Name}|{(string.Equals(e.Value, "[password]", StringComparison.OrdinalIgnoreCase) ? "[password]" : e.Value)}|{FormatElementStates(e)}";

        var preSigs = preUi.Elements.Select(ElSig).ToHashSet(StringComparer.Ordinal);
        var postSigs = postUi.Elements.Select(ElSig).ToHashSet(StringComparer.Ordinal);

        var changedEls = postUi.Elements
            .Where(e => !preSigs.Contains(ElSig(e)))
            .Take(25)
            .ToList();
        int removedCount = preUi.Elements.Count(e => !postSigs.Contains(ElSig(e)));

        if (changedEls.Count > 0)
        {
            sb.AppendLine($"Added/changed UI elements ({changedEls.Count}):");
            foreach (var el in changedEls)
            {
                string valPart = !string.IsNullOrEmpty(el.Value) ? $" value=\"{el.Value}\"" : "";
                sb.AppendLine($"  [{el.Id}] {el.ControlType} \"{el.Name}\"{valPart}{FormatElementStates(el)} @({el.CenterImageX},{el.CenterImageY})");
            }
        }
        else
        {
            sb.AppendLine("Added/changed UI elements: (none)");
        }

        if (removedCount > 0)
            sb.AppendLine($"Removed UI elements: {removedCount}");

        var preOcrSet = preOcr.Select(l => l.Text).ToHashSet(StringComparer.Ordinal);
        var addedOcr = postOcr.Where(l => !preOcrSet.Contains(l.Text)).Take(20).ToList();
        if (addedOcr.Count > 0)
        {
            sb.AppendLine($"Added/changed OCR lines ({addedOcr.Count}):");
            foreach (var l in addedOcr)
                sb.AppendLine($"  \"{l.Text}\" @({l.CenterImageX},{l.CenterImageY})");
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
        var a = args.Value;
        return a.TryGetProperty("element_id", out _) ||
               a.TryGetProperty("element_name", out _) ||
               a.TryGetProperty("automation_id", out _) ||
               a.TryGetProperty("text", out _) ||
               (a.TryGetProperty("x", out _) && a.TryGetProperty("y", out _));
    }

    private static bool HasTypeTargetPoint(JsonElement? args)
    {
        if (!args.HasValue || args.Value.ValueKind != JsonValueKind.Object) return false;
        var a = args.Value;
        return a.TryGetProperty("element_id", out _) ||
               a.TryGetProperty("element_name", out _) ||
               a.TryGetProperty("automation_id", out _) ||
               a.TryGetProperty("target_text", out _) ||
               (a.TryGetProperty("x", out _) && a.TryGetProperty("y", out _));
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
        string nearTextKey = "near_text")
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
                mon, elName, autoId, controlType, textTarget, nearText, explicitMatchIndex, ct);
        }

        // 4. Pixel or normalized 0..1000 coordinates (always mapped against _lastImageCapture; rejects out-of-scope instead of clamping!)
        int? rawX = GetInt(args, xKey);
        int? rawY = GetInt(args, yKey);
        if (!rawX.HasValue || !rawY.HasValue)
            throw new ArgumentException($"Provide '{elementKey}', '{nameKey}', '{textKey}', or both '{xKey}' and '{yKey}'.");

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

            if (_lastImageCapture != null && _lastImageCapture.Monitor.Index == mon.Index && _lastImageCapture.CropPhysicalWidth > 0)
            {
                physX = mon.X + _lastImageCapture.CropOffsetMonitorX +
                    (int)Math.Round(rawX.Value / 1000.0 * _lastImageCapture.CropPhysicalWidth);
                physY = mon.Y + _lastImageCapture.CropOffsetMonitorY +
                    (int)Math.Round(rawY.Value / 1000.0 * _lastImageCapture.CropPhysicalHeight);
            }
            else
            {
                physX = mon.X + (int)Math.Round(rawX.Value / 1000.0 * mon.Width);
                physY = mon.Y + (int)Math.Round(rawY.Value / 1000.0 * mon.Height);
            }
        }
        else if (_lastImageCapture != null && _lastImageCapture.Monitor.Index == mon.Index)
        {
            if (rawX.Value < 0 || rawX.Value >= _lastImageCapture.ImageWidth ||
                rawY.Value < 0 || rawY.Value >= _lastImageCapture.ImageHeight)
            {
                throw new TargetResolutionException(
                    TargetFailureKind.OutOfScope,
                    $"Coordinate ({rawX.Value}, {rawY.Value}) is outside captured image bounds 0..{_lastImageCapture.ImageWidth - 1} x 0..{_lastImageCapture.ImageHeight - 1}.");
            }

            physX = mon.X + _lastImageCapture.CropOffsetMonitorX + (int)Math.Round(rawX.Value * _lastImageCapture.ScaleX);
            physY = mon.Y + _lastImageCapture.CropOffsetMonitorY + (int)Math.Round(rawY.Value * _lastImageCapture.ScaleY);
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
        ScreenCaptureResult? lastLive = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            lastLive = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
            var verified = FindMatchingIdentityInLiveSnapshot(recorded, lastLive.Elements);
            if (verified != null)
            {
                int sx = verified.CenterScreenX;
                int sy = verified.CenterScreenY;
                EnsurePointInsideAuthorizedScope(mon, sx, sy, $"[{elId}] \"{recorded.Name}\"");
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

    private static UiElementInfo? FindMatchingIdentityInLiveSnapshot(UiElementInfo expected, IReadOnlyList<UiElementInfo> liveElements)
    {
        string expName = TargetResolutionEngine.NormalizeSemanticLabel(expected.Name);
        string expAid = TargetResolutionEngine.NormalizeSemanticLabel(expected.AutomationId);

        var sameIdentity = liveElements
            .Where(e =>
                e.ControlType.Equals(expected.ControlType, StringComparison.OrdinalIgnoreCase) &&
                (expected.WindowHandle == 0 || e.WindowHandle == 0 || e.WindowHandle == expected.WindowHandle) &&
                TargetResolutionEngine.NormalizeSemanticLabel(e.Name) == expName &&
                (expAid.Length == 0 || TargetResolutionEngine.NormalizeSemanticLabel(e.AutomationId) == expAid))
            .Select(e => (El: e, Dist: double.Hypot(e.CenterScreenX - expected.CenterScreenX, e.CenterScreenY - expected.CenterScreenY)))
            .OrderBy(x => x.Dist)
            .ToList();

        if (sameIdentity.Count == 0)
            return null;

        if (sameIdentity[0].Dist <= 48.0 || sameIdentity.Count == 1)
            return sameIdentity[0].El;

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
        int CenterScreenY);

    private async Task<(int ScreenX, int ScreenY, string Description, (int X, int Y, int W, int H)? HighlightRect)> ResolveAndVerifySemanticTargetAsync(
        MonitorInfoDto mon,
        string? elName,
        string? autoId,
        string? controlType,
        string? textTarget,
        string? nearText,
        int? explicitMatchIndex,
        CancellationToken ct)
    {
        bool allowOcr = EnableNativeOcr &&
                        _inspection.NativeOcrAvailable &&
                        string.IsNullOrWhiteSpace(autoId) &&
                        string.IsNullOrWhiteSpace(controlType);

        IReadOnlyList<UiElementInfo> liveUia = Array.Empty<UiElementInfo>();
        IReadOnlyList<OcrLineInfo> liveOcr = Array.Empty<OcrLineInfo>();

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var uiSnap = _inspection.CaptureUiOnly(mon, 1280, SpeedProfile, startingElementId: 1);
            liveUia = uiSnap.Elements;

            bool needOcr = !string.IsNullOrWhiteSpace(nearText)
                ? (EnableNativeOcr && _inspection.NativeOcrAvailable)
                : (allowOcr && (!string.IsNullOrWhiteSpace(textTarget) || !string.IsNullOrWhiteSpace(elName)));

            if (needOcr)
            {
                var (lines, _, _) = await _inspection.CaptureOcrOnlyAsync(mon, ct);
                liveOcr = lines;
                _lastOcrLines = lines;
                _lastOcrMonitorIndex = mon.Index;
                _lastOcrCaptureMs = _clock.ElapsedMs;
            }

            var fgBounds = _inspection.GetForegroundBoundsOnMonitor(mon);
            long fgHandle = uiSnap.ForegroundWindow?.Handle ?? _inspection.GetForegroundWindowHandle();

            // A. Resolve unique near_text anchor if requested
            (int ScreenX, int ScreenY, int ScreenW, int ScreenH)? uniqueAnchor = null;
            if (!string.IsNullOrWhiteSpace(nearText))
            {
                var anchors = CollectStrictAnchors(liveUia, liveOcr, nearText, fgHandle, fgBounds);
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
                    string locs = string.Join("; ", anchors.Take(4).Select(a => $"\"{nearText}\" @screen({a.ScreenX + a.ScreenW / 2},{a.ScreenY + a.ScreenH / 2})"));
                    throw new TargetResolutionException(
                        TargetFailureKind.Ambiguous,
                        $"Anchor near_text=\"{nearText}\" matched {anchors.Count} distinct rows/locations on Monitor {mon.Index} ({locs}). Specify a unique row identifier.");
                }

                uniqueAnchor = anchors[0];
            }

            // B. Collect strict candidates preserving all explicit constraints
            var candidates = CollectStrictCandidates(
                liveUia, liveOcr, elName, autoId, controlType, textTarget, allowOcr, fgHandle, fgBounds, uniqueAnchor);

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
                    string list = string.Join("; ", candidates.Take(5).Select((c, idx) => $"[{idx}] {c.Description} @screen({c.CenterScreenX},{c.CenterScreenY})"));
                    throw new TargetResolutionException(
                        TargetFailureKind.Ambiguous,
                        $"Target matched {candidates.Count} duplicate controls in scope ({list}). Supply a unique near_text anchor, automation_id, or explicit match_index.");
                }
                chosen = candidates[0];
            }

            EnsurePointInsideAuthorizedScope(mon, chosen.CenterScreenX, chosen.CenterScreenY, chosen.Description);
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
            m.CenterScreenX, m.CenterScreenY)).ToList();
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
