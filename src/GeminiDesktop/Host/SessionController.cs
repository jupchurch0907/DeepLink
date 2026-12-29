using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using GeminiDesktop.Automation;
using GeminiDesktop.Models;
using GeminiDesktop.Native;
using GeminiDesktop.Overlay;

namespace GeminiDesktop.Host;

public sealed class SessionController : IDisposable
{
    private readonly MonitorManager _monitors = new();
    private readonly UiAutomationService _uia;
    private readonly ScreenCaptureService _capture;
    private readonly InputEngine _input = new();
    private readonly MultiMonitorOverlayManager _overlay;
    private readonly EscKillSwitch _escHook;
    private readonly UserTakeoverMonitor _takeoverMonitor;
    private readonly AppSettings _settings;
    private readonly SemaphoreSlim _execLock = new(1, 1);
    private readonly object _stateLock = new();

    private CancellationTokenSource _sessionCts = new();
    private SessionState _state = SessionState.Idle;
    private int _selectedMonitorIndex;
    private bool _isAllMonitorsLit;
    private DateTime _lastEscTimeUtc = DateTime.MinValue;
    private DateTime _lastTakeoverTimeUtc = DateTime.MinValue;
    private bool _pausedByUserTakeover;

    // Separate image capture vs UI-only capture so desktop_read_ui never corrupts pixel (x,y) scaling!
    private ScreenCaptureResult? _lastImageCapture;
    private ScreenCaptureResult? _lastUiCapture;
    private DateTime _lastUiCaptureUtc = DateTime.MinValue;
    private DateTime _lastOcrCaptureUtc = DateTime.MinValue;
    private List<OcrLineInfo> _lastOcrLines = new();
    private int _lastOcrMonitorIndex;
    private (int ScreenX, int ScreenY)? _lastClickScreenPoint;
    private string _currentTaskLabel = "Watching desktop";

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
            _settings.YieldOnMouseMove = value;
            _takeoverMonitor.Enabled = value;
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
            _settings.ReadOnlyObserverMode = value;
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
    {
        _overlay = new MultiMonitorOverlayManager(overlay);
        _uia = new UiAutomationService(_monitors);
        _capture = new ScreenCaptureService(_uia);
        _settings = AppSettings.Load();

        _input.SmoothCursorGlide = _settings.SmoothCursorGlide;
        _input.SpeedProfile = _settings.GetSpeedProfile();
        _overlay.ShowCustomCursor = _settings.ShowCustomCursor;

        int monCount = _monitors.GetMonitors().Count;
        _selectedMonitorIndex = (_settings.TargetMonitorIndex >= 1 && _settings.TargetMonitorIndex <= monCount)
            ? _settings.TargetMonitorIndex
            : _monitors.GetPrimaryMonitor().Index;

        _escHook = new EscKillSwitch(() => TriggerEmergencyStop("Physical ESC key"));
        bool hooked = _escHook.Install();

        _takeoverMonitor = new UserTakeoverMonitor(TriggerUserMouseTakeover);
        _takeoverMonitor.Enabled = _settings.YieldOnMouseMove;
        bool mouseHooked = _takeoverMonitor.Install();
        _input.OnSyntheticCursorMove = (x, y) => _takeoverMonitor.NotifySyntheticPosition(x, y);

        string ocrNote = _capture.NativeOcrAvailable ? "OCR ready" : "OCR unavailable";
        Log("SYSTEM",
            $"DeepLink v1.6 ready on Monitor {_selectedMonitorIndex} ({SpeedProfile} · {_uia.BackendName} · {ocrNote}" +
            $"{(ReadOnlyObserverMode ? " · Read-Only" : "")}). " +
            $"ESC hook: {(hooked ? "OK" : "OFF")}, Mouse takeover: {(mouseHooked && YieldOnMouseMove ? "ON" : "OFF")}.");
    }

    private void SaveAndNotifySettings()
    {
        _settings.Save();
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
            _settings.TargetMonitorIndex = mon.Index;
            _settings.Save();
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

    public void TriggerEmergencyStop(string source)
    {
        MonitorInfoDto mon;
        lock (_stateLock)
        {
            _lastEscTimeUtc = DateTime.UtcNow;
            _pausedByUserTakeover = false;
            _state = SessionState.AbortedByEsc;
            _isAllMonitorsLit = false;
            _escHook.IsArmed = false;
            _takeoverMonitor.IsArmed = false;
            try { _sessionCts.Cancel(); } catch { }
            mon = GetCurrentMonitor();
        }

        _input.SetHighResolutionTiming(false);
        NativeCursorManager.RestoreSystemCursors();
        _input.ReleaseAllStuckInputs();
        _overlay.FlashEscAborted();
        Log("ABORT", $"EMERGENCY STOP triggered by {source}! All actions halted.");
        StateChanged?.Invoke(SessionState.AbortedByEsc, mon);
    }

    private void TriggerUserMouseTakeover(string reason)
    {
        MonitorInfoDto mon;
        lock (_stateLock)
        {
            if (_state != SessionState.Active) return;
            _lastTakeoverTimeUtc = DateTime.UtcNow;
            _pausedByUserTakeover = true;
            _state = SessionState.PausedForUser;
            _isAllMonitorsLit = false;
            _escHook.IsArmed = false;
            _takeoverMonitor.IsArmed = false;
            try { _sessionCts.Cancel(); } catch { }
            mon = GetCurrentMonitor();
        }

        _input.SetHighResolutionTiming(false);
        NativeCursorManager.RestoreSystemCursors();
        _input.ReleaseAllStuckInputs();
        _overlay.ShowPausedForUser(mon, $"{reason} — Your Turn");
        Log("TAKEOVER", $"Yielded control to user ({reason}) on Monitor {mon.Index}.");
        StateChanged?.Invoke(SessionState.PausedForUser, mon);
    }

    public void ClearEscAbort(string source)
    {
        MonitorInfoDto mon;
        lock (_stateLock)
        {
            if (_state != SessionState.AbortedByEsc && !_pausedByUserTakeover) return;
            _state = SessionState.Idle;
            _pausedByUserTakeover = false;
            _sessionCts.Dispose();
            _sessionCts = new CancellationTokenSource();
            mon = GetCurrentMonitor();
        }
        _overlay.DeactivateAll();
        Log("SYSTEM", $"Session lock cleared ({source}). Ready for next session.");
        StateChanged?.Invoke(SessionState.Idle, mon);
    }

    public async Task<IpcResponse> HandleCommandAsync(IpcRequest req)
    {
        try
        {
            string cmd = (req.Command ?? string.Empty).Trim().ToLowerInvariant();
            var args = req.Args;

            switch (cmd)
            {
                case "ping":
                    return OkResponse("pong");

                case "show_panel":
                    ShowControlPanelRequested?.Invoke();
                    return OkResponse("Control panel opened.");

                case "list_monitors":
                    return HandleListMonitors();

                case "start_session":
                    return HandleStartSession(args);

                case "pause_for_user":
                    return HandlePauseForUser(args);

                case "end_session":
                    return HandleEndSession();

                case "see_screen":
                {
                    bool allMon = GetBool(args, "all_monitors") ?? false;
                    return await RunGuardedAsync(
                        allMon ? "Scanning all monitors…" : "Reading screen…",
                        isMutating: false,
                        allMonitorsScan: allMon,
                        ct => HandleSeeScreenAsync(args, ct));
                }

                case "read_ui":
                    return await RunGuardedAsync("Scanning UI tree…", isMutating: false, ct => HandleReadUiAsync(ct));

                case "read_text":
                    return await RunGuardedAsync("Reading screen text (OCR)…", isMutating: false, ct => HandleReadTextAsync(ct));

                case "wait_for":
                    return await RunGuardedAsync("Waiting for UI…", isMutating: false, ct => HandleWaitForAsync(args, ct));

                case "click":
                    return await RunGuardedAsync("Clicking…", isMutating: true, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleClickAsync(args, ct), recordClickMarker: true));

                case "move_or_drag":
                    return await RunGuardedAsync("Moving cursor…", isMutating: true, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleMoveOrDragAsync(args, ct), recordClickMarker: false));

                case "scroll":
                    return await RunGuardedAsync("Scrolling…", isMutating: true, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleScrollAsync(args, ct), recordClickMarker: false));

                case "type":
                    return await RunGuardedAsync("Typing text…", isMutating: true, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleTypeAsync(args, ct), recordClickMarker: false));

                case "press_keys":
                    return await RunGuardedAsync("Pressing keys…", isMutating: true, ct => WithOptionalSeeAfterAsync(args, ct, () => HandlePressKeysAsync(args, ct), recordClickMarker: false));

                case "run_actions":
                    return await RunGuardedAsync("Running action batch…", isMutating: true, ct => HandleRunActionsAsync(args, ct));

                case "windows":
                {
                    bool mutatingWin = !(GetString(args, "action") ?? "list").Equals("list", StringComparison.OrdinalIgnoreCase);
                    return await RunGuardedAsync("Managing windows…", isMutating: mutatingWin, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleWindowsAsync(args, ct), recordClickMarker: false));
                }

                case "launch_app":
                    return await RunGuardedAsync("Launching app…", isMutating: true, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleLaunchAppAsync(args, ct), recordClickMarker: false));

                case "clipboard":
                {
                    bool mutatingClip = (GetString(args, "action") ?? "read").Equals("write", StringComparison.OrdinalIgnoreCase);
                    return await RunGuardedAsync("Accessing clipboard…", isMutating: mutatingClip, ct => HandleClipboardAsync(args, ct));
                }

                case "highlight":
                    return await RunGuardedAsync("Highlighting screen…", isMutating: false, ct => HandleHighlightAsync(args, ct));

                default:
                    return ErrorResponse($"Unknown command: '{cmd}'.");
            }
        }
        catch (OperationCanceledException)
        {
            return _pausedByUserTakeover ? TakeoverPausedResponse() : AbortedResponse();
        }
        catch (Exception ex)
        {
            Log("ERROR", ex.Message);
            return ErrorResponse(ex.Message);
        }
    }

    private async Task<IpcResponse> WithOptionalSeeAfterAsync(
        JsonElement? args,
        CancellationToken ct,
        Func<Task<IpcResponse>> innerAction,
        bool recordClickMarker)
    {
        bool seeAfter = GetBool(args, "see_after") ?? false;
        SettleBaseline? baseline = seeAfter ? _capture.CaptureSettleBaseline(GetCurrentMonitor()) : null;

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
            await _capture.WaitForVisualStabilityAsync(GetCurrentMonitor(), minWait, maxWait, ct, baseline, SpeedProfile);
        }
        else
        {
            int settleMs = explicitSettle ?? (SpeedProfile == SpeedProfile.Hyper ? 25 : SpeedProfile == SpeedProfile.Turbo ? 55 : 95);
            if (settleMs > 0)
                await InputEngine.PreciseDelayAsync(Math.Clamp(settleMs, 15, 4000), ct);
        }

        // skipWaitStable: true fixes the double visual-settle bug when caller passed wait_stable: true!
        var screen = await HandleSeeScreenAsync(args, ct, skipWaitStable: true, lastClickMarker: recordClickMarker ? _lastClickScreenPoint : null);
        if (screen.Ok)
        {
            screen.Text = $"{res.Text}\n---\n{screen.Text}";
        }
        return screen;
    }

    private void InvalidateLiveCachesAfterMutation()
    {
        _lastUiCaptureUtc = DateTime.MinValue;
        _lastOcrCaptureUtc = DateTime.MinValue;
    }

    private IpcResponse HandleListMonitors()
    {
        var list = ListMonitors();
        var sb = new StringBuilder();
        sb.AppendLine($"Available monitors ({list.Count}), currently targeted: Monitor {_selectedMonitorIndex} (Speed: {SpeedProfile}, UIA: {_uia.BackendName}, OCR: {(_capture.NativeOcrAvailable && EnableNativeOcr ? "ON" : "OFF")}):");
        foreach (var m in list)
        {
            sb.AppendLine($"- [{m.Index}] {m.Label} | Bounds: ({m.X}, {m.Y}, {m.Width}x{m.Height}){(m.IsSelected ? " [TARGET]" : "")}");
        }
        return new IpcResponse { Ok = true, Text = sb.ToString().TrimEnd(), Data = list };
    }

    private IpcResponse HandleStartSession(JsonElement? args)
    {
        int? requestedMon = GetInt(args, "monitor_index");
        string taskLabel = GetString(args, "task_label") ?? "Active computer-use session";

        MonitorInfoDto mon;
        lock (_stateLock)
        {
            if (_state == SessionState.AbortedByEsc)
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

                if ((DateTime.UtcNow - _lastEscTimeUtc).TotalSeconds < 3.0)
                    return AbortedResponse();
            }

            if (requestedMon.HasValue && requestedMon.Value >= 1)
            {
                var target = _monitors.GetMonitorByIndex(requestedMon.Value);
                _selectedMonitorIndex = target.Index;
                _settings.TargetMonitorIndex = target.Index;
                _settings.Save();
                MonitorSelectionChanged?.Invoke(target.Index);
            }

            _sessionCts.Dispose();
            _sessionCts = new CancellationTokenSource();
            _state = SessionState.Active;
            _pausedByUserTakeover = false;
            _isAllMonitorsLit = false;
            _currentTaskLabel = taskLabel;
            _escHook.IsArmed = true;
            mon = GetCurrentMonitor();
        }

        _input.SetHighResolutionTiming(true);
        _overlay.ActivateSingleMonitor(mon, taskLabel, readOnlyObserver: ReadOnlyObserverMode);
        Log("SESSION", $"Started on Monitor {mon.Index} ({mon.Width}×{mon.Height}, {SpeedProfile}{(ReadOnlyObserverMode ? " · Read-Only" : "")}): {taskLabel}");
        StateChanged?.Invoke(SessionState.Active, mon);

        string observerNote = ReadOnlyObserverMode
            ? " READ-ONLY OBSERVER MODE IS ON (you may inspect screens and highlight items, but clicks/keys are locked)."
            : "";

        return OkResponse(
            $"DeepLink session ACTIVE on {mon.Label} (Speed: {SpeedProfile}, UIA: {_uia.BackendName}, Native OCR: {(_capture.NativeOcrAvailable && EnableNativeOcr ? "ON" : "OFF")}).{observerNote} " +
            $"Glowing frame is visible and ESC cancel is armed.");
    }

    private IpcResponse HandlePauseForUser(JsonElement? args)
    {
        string reason = GetString(args, "reason") ?? "Waiting for your input or approval…";
        MonitorInfoDto mon;

        lock (_stateLock)
        {
            if (_state == SessionState.AbortedByEsc)
                return AbortedResponse();

            _escHook.IsArmed = false;
            _takeoverMonitor.IsArmed = false;
            _pausedByUserTakeover = false;
            _isAllMonitorsLit = false;
            _state = SessionState.PausedForUser;
            mon = GetCurrentMonitor();
        }

        _input.SetHighResolutionTiming(false);
        NativeCursorManager.RestoreSystemCursors();
        _input.ReleaseAllStuckInputs();
        _overlay.ShowPausedForUser(mon, reason);
        Log("PAUSE", $"Handed control to user on Monitor {mon.Index}: {reason}");
        StateChanged?.Invoke(SessionState.PausedForUser, mon);

        return OkResponse(
            $"DeepLink PAUSED on Monitor {mon.Index} (amber frame active, custom cursor hidden, ESC disarmed so user can freely type/click). " +
            $"Ask the user your question or let them perform the step, then resume seamlessly once they respond.");
    }

    private IpcResponse HandleEndSession()
    {
        MonitorInfoDto mon;
        lock (_stateLock)
        {
            if (_state == SessionState.AbortedByEsc)
            {
                _isAllMonitorsLit = false;
                _pausedByUserTakeover = false;
                _takeoverMonitor.IsArmed = false;
                _overlay.DeactivateAll();
                _input.SetHighResolutionTiming(false);
                return OkResponse("Session was already stopped by ESC.");
            }

            _escHook.IsArmed = false;
            _takeoverMonitor.IsArmed = false;
            _pausedByUserTakeover = false;
            _isAllMonitorsLit = false;
            _state = SessionState.Idle;
            mon = GetCurrentMonitor();
        }

        _input.SetHighResolutionTiming(false);
        NativeCursorManager.RestoreSystemCursors();
        _input.ReleaseAllStuckInputs();
        _overlay.DeactivateAll();
        Log("SESSION", "Ended cleanly; frame & cursor hidden.");
        StateChanged?.Invoke(SessionState.Idle, mon);
        return OkResponse("Desktop session ended and monitor frame hidden.");
    }

    private async Task<IpcResponse> RunGuardedAsync(string hudStatus, bool isMutating, Func<CancellationToken, Task<IpcResponse>> action) =>
        await RunGuardedAsync(hudStatus, isMutating, allMonitorsScan: false, action);

    private async Task<IpcResponse> RunGuardedAsync(string hudStatus, bool isMutating, bool allMonitorsScan, Func<CancellationToken, Task<IpcResponse>> action)
    {
        if (isMutating && ReadOnlyObserverMode)
        {
            Log("BLOCKED", $"Blocked mutating action '{hudStatus}' (Read-Only Observer Mode is ON)");
            return ErrorResponse(
                "READ_ONLY_OBSERVER_MODE: Read-Only Observer Mode is currently enabled in DeepLink. " +
                "All clicks, typing, shortcuts, and app launches are locked. You may inspect screens (desktop_see_screen, desktop_read_ui, desktop_read_text, desktop_windows list) " +
                "and visually guide the user with desktop_highlight, or ask the user to turn off Read-Only Observer Mode when they are ready for hands-on changes.");
        }

        CancellationToken ct;
        MonitorInfoDto mon;

        lock (_stateLock)
        {
            if (_state == SessionState.AbortedByEsc)
                return AbortedResponse();

            // If user just took over with their physical mouse, yield cleanly for a 4s cooldown
            // so back-to-back calls stop immediately while allowing natural chat resumption afterwards.
            if (_pausedByUserTakeover && isMutating && (DateTime.UtcNow - _lastTakeoverTimeUtc).TotalSeconds < 4.0)
                return TakeoverPausedResponse();

            if (_state == SessionState.Idle || _state == SessionState.PausedForUser)
            {
                bool wasPaused = _state == SessionState.PausedForUser;
                _sessionCts.Dispose();
                _sessionCts = new CancellationTokenSource();
                _state = SessionState.Active;
                _pausedByUserTakeover = false;
                _currentTaskLabel = hudStatus;
                _escHook.IsArmed = true;
                mon = GetCurrentMonitor();

                if (allMonitorsScan)
                {
                    var all = ListMonitors();
                    _isAllMonitorsLit = all.Count > 1;
                    if (_isAllMonitorsLit)
                        _overlay.ActivateAllMonitorsScanning(all, mon.Index, readOnlyObserver: ReadOnlyObserverMode);
                    else
                        _overlay.ActivateSingleMonitor(mon, hudStatus, readOnlyObserver: ReadOnlyObserverMode);
                }
                else
                {
                    _isAllMonitorsLit = false;
                    _overlay.ActivateSingleMonitor(mon, hudStatus, readOnlyObserver: ReadOnlyObserverMode);
                }

                StateChanged?.Invoke(SessionState.Active, mon);
                Log("SESSION", wasPaused ? $"Resumed on Monitor {mon.Index}" : (allMonitorsScan ? "Auto-started (scanning all monitors)" : $"Auto-started on Monitor {mon.Index}"));
            }
            else
            {
                mon = GetCurrentMonitor();
                if (!allMonitorsScan && _isAllMonitorsLit)
                {
                    _isAllMonitorsLit = false;
                    _overlay.ActivateSingleMonitor(mon, hudStatus, readOnlyObserver: ReadOnlyObserverMode);
                }
            }

            ct = _sessionCts.Token;
        }

        _input.SetHighResolutionTiming(true);

        await _execLock.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (State == SessionState.AbortedByEsc)
                return AbortedResponse();

            // Arm physical mouse takeover monitoring while actively performing mutating desktop control
            if (isMutating && YieldOnMouseMove && !ReadOnlyObserverMode)
                _takeoverMonitor.IsArmed = true;

            _overlay.UpdateActionStatus(hudStatus);
            return await action(ct);
        }
        catch (OperationCanceledException)
        {
            return _pausedByUserTakeover ? TakeoverPausedResponse() : AbortedResponse();
        }
        finally
        {
            _takeoverMonitor.IsArmed = false;
            _execLock.Release();
        }
    }

    private async Task<IpcResponse> HandleReadUiAsync(CancellationToken ct)
    {
        var mon = GetCurrentMonitor();
        var sw = Stopwatch.StartNew();
        var cap = await Task.Run(() => _capture.CaptureUiOnly(mon, 1280, SpeedProfile), ct);
        sw.Stop();

        // Update UI capture ONLY — preserves _lastImageCapture scale/crop for subsequent pixel coordinates!
        _lastUiCapture = cap;
        _lastUiCaptureUtc = DateTime.UtcNow;

        Log("UI", $"Fast {_uia.BackendName} scan on Monitor {mon.Index}: {cap.Elements.Count} elements in {sw.ElapsedMilliseconds}ms");
        return OkResponse(FormatScreenMetadata(cap, includeUiTree: true, includeImageInfo: false, sw.ElapsedMilliseconds));
    }

    private async Task<IpcResponse> HandleReadTextAsync(CancellationToken ct)
    {
        var mon = GetCurrentMonitor();
        if (!_capture.NativeOcrAvailable)
            return ErrorResponse("Windows Native OCR (Windows.Media.Ocr) is not available on this system.");

        var (lines, ocrMs, backend) = await _capture.CaptureOcrOnlyAsync(mon, ct);
        _lastOcrLines = lines;
        _lastOcrMonitorIndex = mon.Index;
        _lastOcrCaptureUtc = DateTime.UtcNow;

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
        string? textQuery = GetString(args, "text");
        bool visualChange = GetBool(args, "visual_change") ?? false;
        int timeoutMs = Math.Clamp(GetInt(args, "timeout_ms") ?? 5000, 200, 20000);
        bool seeAfter = GetBool(args, "see_after") ?? true;

        var (matched, statusMsg) = await WaitForConditionCoreAsync(windowTitle, processName, elementName, textQuery, visualChange, timeoutMs, ct);
        Log("WAIT", statusMsg);

        if (seeAfter)
        {
            var screen = await HandleSeeScreenAsync(args, ct, skipWaitStable: true);
            if (screen.Ok)
                screen.Text = $"{statusMsg}\n---\n{screen.Text}";
            return screen;
        }

        return matched ? OkResponse(statusMsg) : ErrorResponse(statusMsg);
    }

    private async Task<(bool Matched, string Message)> WaitForConditionCoreAsync(
        string? windowTitle,
        string? processName,
        string? elementName,
        string? textQuery,
        bool visualChange,
        int timeoutMs,
        CancellationToken ct)
    {
        var mon = GetCurrentMonitor();
        var sw = Stopwatch.StartNew();
        string desc = !string.IsNullOrWhiteSpace(textQuery) ? $"text \"{textQuery}\""
            : !string.IsNullOrWhiteSpace(elementName) ? $"element \"{elementName}\""
            : !string.IsNullOrWhiteSpace(windowTitle) ? $"window \"{windowTitle}\""
            : !string.IsNullOrWhiteSpace(processName) ? $"process \"{processName}\""
            : visualChange ? "visual change"
            : "UI change";

        _overlay.UpdateActionStatus($"Waiting for {desc}…");

        if (visualChange)
        {
            var baseline = _capture.CaptureSettleBaseline(mon);
            var (elapsed, changed) = await _capture.WaitForVisualStabilityAsync(mon, 40, timeoutMs, ct, baseline, SpeedProfile);
            return changed
                ? (true, $"Visual update settled in {elapsed}ms.")
                : (false, $"No visual change detected within {elapsed}ms.");
        }

        int pollMs = SpeedProfile == SpeedProfile.Hyper ? 60 : 90;

        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();

            if (!string.IsNullOrWhiteSpace(windowTitle) || !string.IsNullOrWhiteSpace(processName))
            {
                var w = _uia.FindWindow(windowTitle, processName);
                if (w != null)
                {
                    return (true, $"Window \"{w.Title}\" ({w.ProcessName}) appeared on Monitor {w.MonitorIndex} in {sw.ElapsedMilliseconds}ms.");
                }
            }

            if (!string.IsNullOrWhiteSpace(elementName))
            {
                var ui = _capture.CaptureUiOnly(mon, 1280, SpeedProfile);
                var matches = UiAutomationService.FindMatchingElements(ui.Elements, elementName);
                if (matches.Count > 0)
                {
                    _lastUiCapture = ui;
                    _lastUiCaptureUtc = DateTime.UtcNow;
                    var el = matches[0];
                    return (true, $"Element [{el.Id}] {el.ControlType} \"{el.Name}\" appeared in {sw.ElapsedMilliseconds}ms.");
                }
            }

            if (!string.IsNullOrWhiteSpace(textQuery))
            {
                var (lines, _, _) = await _capture.CaptureOcrOnlyAsync(mon, ct);
                var matches = NativeOcrService.FindMatches(lines, textQuery);
                if (matches.Count > 0)
                {
                    _lastOcrLines = lines;
                    _lastOcrMonitorIndex = mon.Index;
                    _lastOcrCaptureUtc = DateTime.UtcNow;
                    return (true, $"Text \"{matches[0].Text}\" appeared on Monitor {mon.Index} in {sw.ElapsedMilliseconds}ms.");
                }
            }

            await InputEngine.PreciseDelayAsync(pollMs, ct);
        }

        return (false, $"Timed out after {timeoutMs}ms waiting for {desc}.");
    }

    private async Task<IpcResponse> HandleSeeScreenAsync(
        JsonElement? args,
        CancellationToken ct,
        bool skipWaitStable = false,
        (int ScreenX, int ScreenY)? lastClickMarker = null)
    {
        bool allMonitors = GetBool(args, "all_monitors") ?? false;
        int? requestedMon = GetInt(args, "monitor_index");
        string? autoWindowTitle = GetString(args, "window_title");
        string? autoProcessName = GetString(args, "process_name");
        bool focusMatchedWindow = GetBool(args, "focus_window") ?? true;

        // 1-turn smart monitor auto-targeting when the agent names a window/process!
        if (!allMonitors && (!string.IsNullOrWhiteSpace(autoWindowTitle) || !string.IsNullOrWhiteSpace(autoProcessName)))
        {
            var matchedWin = _uia.FindWindow(autoWindowTitle, autoProcessName);
            if (matchedWin != null)
            {
                if (focusMatchedWindow)
                {
                    _uia.FocusWindow(matchedWin.Handle);
                    await InputEngine.PreciseDelayAsync(SpeedProfile == SpeedProfile.Hyper ? 30 : 55, ct);
                }
                // If window was minimized, re-read its restored monitor instead of defaulting to Primary!
                requestedMon = matchedWin.IsMinimized
                    ? (_uia.GetWindowMonitorIndex(matchedWin.Handle) ?? matchedWin.MonitorIndex)
                    : matchedWin.MonitorIndex;
            }
        }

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

                var swAll = Stopwatch.StartNew();

                bool tempHideAll = !_overlay.IsAllExcludedFromCapture;
                if (tempHideAll)
                {
                    _overlay.DeactivateAll();
                    await InputEngine.PreciseDelayAsync(25, ct);
                }

                (string ImageBase64, string SavedPath, int Width, int Height, List<WindowInfoDto> AllWindows) overview;
                try
                {
                    overview = await Task.Run(() => _capture.CaptureAllMonitorsOverview(monitors, SpeedProfile), ct);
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
            if (requestedMon.Value != _selectedMonitorIndex)
            {
                SetTargetMonitor(requestedMon.Value);
            }
            else if (_isAllMonitorsLit)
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

        bool? annotate = GetBool(args, "annotate");
        bool includeUiTree = GetBool(args, "include_ui_tree") ?? true;
        bool includeImage = GetBool(args, "include_image") ?? true;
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

        var mon = GetCurrentMonitor();
        ct.ThrowIfCancellationRequested();

        if (!skipWaitStable && GetBool(args, "wait_stable") == true)
        {
            int maxWait = Math.Clamp(GetInt(args, "wait_stable_ms") ?? (SpeedProfile == SpeedProfile.Hyper ? 800 : 1400), 200, 6000);
            await _capture.WaitForVisualStabilityAsync(mon, SpeedProfile == SpeedProfile.Hyper ? 25 : 60, maxWait, ct, baseline: null, SpeedProfile);
        }

        bool tempHide = includeImage && !_overlay.IsAllExcludedFromCapture;
        if (tempHide)
        {
            _overlay.DeactivateAll();
            await InputEngine.PreciseDelayAsync(25, ct);
        }

        var sw = Stopwatch.StartNew();
        ScreenCaptureResult cap;
        try
        {
            cap = await _capture.CaptureMonitorAsync(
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

        if (includeImage)
            _lastImageCapture = cap;
        _lastUiCapture = cap;
        _lastUiCaptureUtc = DateTime.UtcNow;
        if (cap.OcrRan)
        {
            _lastOcrLines = cap.OcrLines;
            _lastOcrMonitorIndex = mon.Index;
            _lastOcrCaptureUtc = DateTime.UtcNow;
        }

        Log("SEE",
            $"Captured Mon {mon.Index} ({(includeImage ? $"{cap.ImageWidth}×{cap.ImageHeight}, " : "text-only, ")}{cap.CaptureBackend} {cap.CaptureMs}ms, " +
            $"{cap.UiaBackend} {cap.UiaMs}ms/{cap.Elements.Count} el" +
            $"{(cap.OcrRan ? $", OCR {cap.OcrMs}ms/{cap.OcrLines.Count} ln" : "")}) in {sw.ElapsedMilliseconds}ms");

        return new IpcResponse
        {
            Ok = true,
            Text = FormatScreenMetadata(cap, includeUiTree, includeImageInfo: includeImage, sw.ElapsedMilliseconds),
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
        var (sx, sy, targetDesc, highlightRect) = await ResolveTargetPointAsync(args, ct);
        string button = GetString(args, "button") ?? "left";
        int clicks = GetInt(args, "clicks") ?? 1;
        string? customLabel = GetString(args, "label");
        var modifiers = GetStringArray(args, "modifiers");
        bool directUia = GetBool(args, "direct_uia") ?? false;

        string actionName = clicks == 2 ? "Double-click" : clicks == 3 ? "Triple-click" :
            button.Equals("right", StringComparison.OrdinalIgnoreCase) ? "Right-click" : "Click";
        string label = !string.IsNullOrWhiteSpace(customLabel) ? customLabel : $"{actionName} {targetDesc}";

        _lastClickScreenPoint = (sx, sy);
        _overlay.UpdateActionStatus(label);
        if (highlightRect.HasValue)
        {
            var r = highlightRect.Value;
            _overlay.ShowHighlightBox(r.X, r.Y, r.W, r.H, label, 750);
        }

        // Optional direct native UIA3 Invoke/Toggle/Select execution (instant, zero mouse travel)
        if (directUia && clicks == 1 && button.Equals("left", StringComparison.OrdinalIgnoreCase) && (modifiers == null || modifiers.Count == 0))
        {
            if (_uia.TryDirectInvoke(sx, sy, out string pattern))
            {
                _overlay.ShowClickRipple(sx, sy, label);
                Log("UIA", $"Direct UIA3 {pattern} on {label} ({sx},{sy})");
                return OkResponse($"Executed direct UIA3 {pattern} on {label}.");
            }
        }

        Log("CLICK", $"{label} at screen ({sx}, {sy})");
        await _input.ClickAsync(sx, sy, button, clicks, modifiers, ct);
        _overlay.ShowClickRipple(sx, sy, label);
        return OkResponse($"Executed {label}.");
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
            Log("DRAG", $"{label} ({x1},{y1}) -> ({x2},{y2})");
            await _input.DragAsync(x1, y1, x2, y2, button, ct);
            _overlay.ShowClickRipple(x2, y2, "Drop");
            return OkResponse($"Executed {label}.");
        }
        else
        {
            string label = $"Hover {desc1}";
            _overlay.UpdateActionStatus(label);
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
        // Disambiguate: when both target_text and text are used, or when text is the content to type
        bool clearFirst = GetBool(args, "clear_first") ?? false;
        bool pressEnter = GetBool(args, "press_enter") ?? false;
        bool directUia = GetBool(args, "direct_uia") ?? false;

        int? targetSx = null, targetSy = null;
        if (HasTypeTargetPoint(args))
        {
            var (sx, sy, desc, rect) = await ResolveTargetPointAsync(
                args, ct,
                elementKey: "element_id", xKey: "x", yKey: "y",
                nameKey: "element_name", autoIdKey: "automation_id", textKey: "target_text");
            targetSx = sx;
            targetSy = sy;
            if (rect.HasValue) _overlay.ShowHighlightBox(rect.Value.X, rect.Value.Y, rect.Value.W, rect.Value.H, $"Focus {desc}", 700);

            if (directUia && !clearFirst && _uia.TryDirectSetValue(sx, sy, text))
            {
                _overlay.ShowClickRipple(sx, sy, $"Set value on {desc}");
                Log("UIA", $"Direct UIA3 SetValue ({text.Length} chars) on {desc}");
                if (pressEnter)
                {
                    await InputEngine.PreciseDelayAsync(16, ct);
                    await _input.PressKeysAsync("Enter", ct);
                }
                return OkResponse($"Set {text.Length} characters via direct UIA3{(pressEnter ? " and pressed Enter" : "")}.");
            }

            await _input.ClickAsync(sx, sy, "left", 1, null, ct);
            _overlay.ShowClickRipple(sx, sy, $"Focus {desc}");
            await InputEngine.PreciseDelayAsync(SpeedProfile == SpeedProfile.Hyper ? 15 : 28, ct);
        }

        // Detect active terminal process so we never auto-send Ctrl+V (prints ^V in conhost)
        string fgProc = GetForegroundProcessName();
        bool isTerminal = InputEngine.TerminalProcesses.Contains(fgProc);
        bool isRemote = ScreenCaptureService.IsRemoteCanvasProcess(fgProc);

        if (clearFirst)
        {
            await _input.PressKeysAsync("Ctrl+A", ct);
            await InputEngine.PreciseDelayAsync(SpeedProfile == SpeedProfile.Hyper ? 10 : 18, ct);
            await _input.PressKeysAsync("Backspace", ct);
            await InputEngine.PreciseDelayAsync(SpeedProfile == SpeedProfile.Hyper ? 10 : 18, ct);
        }

        // Prefer chunked SendInput Unicode bursts for short/medium text, terminals, and remote desktops;
        // use safe clipboard paste for long multi-line text in standard desktop apps.
        int pasteThreshold = SpeedProfile == SpeedProfile.Hyper ? 40 : 60;
        bool? explicitClip = GetBool(args, "use_clipboard");
        bool useClipboard = explicitClip ?? (!isTerminal && !isRemote && text.Length > pasteThreshold);

        string preview = text.Replace("\r", "").Replace("\n", "↵");
        if (preview.Length > 34) preview = preview[..34] + "…";
        _overlay.UpdateActionStatus($"Typing \"{preview}\"");
        Log("TYPE", $"Typed {text.Length} chars{(useClipboard ? " (safe paste)" : " (burst)")}{(pressEnter ? " + Enter" : "")}");

        if (useClipboard && text.Length > 0)
        {
            string prevClip = InputEngine.GetClipboardText();
            InputEngine.SetClipboardText(text);
            await InputEngine.PreciseDelayAsync(18, ct);
            await _input.PressKeysAsync("Ctrl+V", ct);
            await InputEngine.PreciseDelayAsync(SpeedProfile == SpeedProfile.Hyper ? 28 : 45, ct);

            // Restore prior clipboard asynchronously AFTER 180ms (only if clipboard still holds our pasted text)
            // so slow Electron/Chromium/Office apps never read back stale user clipboard data!
            if (!string.IsNullOrEmpty(prevClip))
            {
                string pastedSnapshot = text;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(180);
                    try
                    {
                        if (InputEngine.GetClipboardText() == pastedSnapshot)
                            InputEngine.SetClipboardText(prevClip);
                    }
                    catch { }
                });
            }
        }
        else
        {
            await _input.TypeTextAsync(text, ct);
        }

        if (pressEnter)
        {
            await InputEngine.PreciseDelayAsync(SpeedProfile == SpeedProfile.Hyper ? 12 : 20, ct);
            await _input.PressKeysAsync("Enter", ct);
        }

        return OkResponse($"Typed {text.Length} characters{(pressEnter ? " and pressed Enter" : "")}.");
    }

    private static string GetForegroundProcessName()
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero) return string.Empty;
        Win32.GetWindowThreadProcessId(fg, out uint pid);
        return pid != 0 ? Win32.QueryProcessInfoFast(pid).ProcessName : string.Empty;
    }

    private async Task<IpcResponse> HandlePressKeysAsync(JsonElement? args, CancellationToken ct)
    {
        string keys = GetString(args, "keys") ?? throw new ArgumentException("Missing 'keys' parameter.");
        _overlay.UpdateActionStatus($"Keys: {keys}");
        Log("KEYS", $"Pressed {keys}");
        await _input.PressKeysAsync(keys, ct);
        return OkResponse($"Pressed {keys}.");
    }

    private async Task<IpcResponse> HandleRunActionsAsync(JsonElement? args, CancellationToken ct)
    {
        if (!args.HasValue || !args.Value.TryGetProperty("steps", out var stepsEl) || stepsEl.ValueKind != JsonValueKind.Array)
            return ErrorResponse("Missing 'steps' array.");

        var stepList = stepsEl.EnumerateArray().ToList();
        bool screenshotAfter = GetBool(args, "screenshot_after") ?? true;
        int stepDelay = SpeedProfile switch
        {
            SpeedProfile.Hyper => 12,
            SpeedProfile.Turbo => 22,
            _ => 38
        };

        SettleBaseline? baseline = screenshotAfter ? _capture.CaptureSettleBaseline(GetCurrentMonitor()) : null;
        _lastClickScreenPoint = null;

        int executed = 0;
        var summary = new StringBuilder();
        bool anyClickInBatch = false;

        for (int i = 0; i < stepList.Count; i++)
        {
            var step = stepList[i];
            ct.ThrowIfCancellationRequested();
            if (State == SessionState.AbortedByEsc) return AbortedResponse();

            string action = (GetString(step, "action") ?? string.Empty).ToLowerInvariant();
            string? nextAction = i + 1 < stepList.Count
                ? (GetString(stepList[i + 1], "action") ?? string.Empty).ToLowerInvariant()
                : null;
            bool needPostScrollSettle = action == "scroll" && nextAction is "click" or "type" or "move" or "drag" or "highlight";
            SettleBaseline? scrollBaseline = needPostScrollSettle ? _capture.CaptureSettleBaseline(GetCurrentMonitor()) : null;

            IpcResponse res;
            try
            {
                res = action switch
                {
                    "click" => await HandleClickAsync(step, ct),
                    "move" or "drag" => await HandleMoveOrDragAsync(step, ct),
                    "scroll" => await HandleScrollAsync(step, ct),
                    "type" => await HandleTypeAsync(step, ct),
                    "press_keys" or "keys" => await HandlePressKeysAsync(step, ct),
                    "launch_app" => await HandleLaunchAppAsync(step, ct),
                    "windows" or "window" => await HandleWindowsAsync(step, ct),
                    "highlight" => await HandleHighlightAsync(step, ct),
                    "wait_for" => await HandleWaitForInBatchAsync(step, ct),
                    "wait" => await HandleWaitStepAsync(step, ct),
                    _ => ErrorResponse($"Unknown batch action '{action}'.")
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                res = ErrorResponse(ex.Message);
            }

            if (action == "click" && res.Ok)
                anyClickInBatch = true;

            if (action is not ("wait_for" or "wait" or "highlight"))
                InvalidateLiveCachesAfterMutation();

            if (!res.Ok)
            {
                // Mid-batch failure: return completed steps + error + LIVE recovery screenshot in 1 turn!
                string failureHeader = executed > 0
                    ? $"Batch stopped at step {i + 1} ({action}): {res.Error}\nCompleted before failure:\n{summary}"
                    : $"Batch failed at step 1 ({action}): {res.Error}";

                if (screenshotAfter)
                {
                    var recovery = await HandleSeeScreenAsync(args, ct, skipWaitStable: true, lastClickMarker: anyClickInBatch ? _lastClickScreenPoint : null);
                    return new IpcResponse
                    {
                        Ok = false,
                        Error = $"{failureHeader}\n---\n{recovery.Text}",
                        ImageBase64 = recovery.ImageBase64,
                        ImageMimeType = recovery.ImageMimeType
                    };
                }
                return ErrorResponse(failureHeader.TrimEnd());
            }

            executed++;
            summary.AppendLine($"- Step {executed} ({action}): {res.Text}");

            // Skip inter-step delay after the final step (settle handles post-batch timing)
            if (i + 1 < stepList.Count)
            {
                if (needPostScrollSettle)
                {
                    // Let browser/app smooth-scroll animations finish before resolving the next click/type target
                    await _capture.WaitForVisualStabilityAsync(
                        GetCurrentMonitor(),
                        minWaitMs: SpeedProfile == SpeedProfile.Hyper ? 45 : 70,
                        maxWaitMs: SpeedProfile == SpeedProfile.Hyper ? 380 : 500,
                        ct,
                        scrollBaseline,
                        SpeedProfile);
                }
                else
                {
                    await InputEngine.PreciseDelayAsync(stepDelay, ct);
                }
            }
        }

        if (screenshotAfter)
        {
            bool waitStable = GetBool(args, "wait_stable") ?? true;
            if (waitStable)
            {
                int minWait = SpeedProfile == SpeedProfile.Hyper ? 25 : SpeedProfile == SpeedProfile.Turbo ? 45 : 80;
                int defaultMax = SpeedProfile == SpeedProfile.Hyper ? 750 : SpeedProfile == SpeedProfile.Turbo ? 1100 : 1500;
                int maxWait = Math.Clamp(GetInt(args, "wait_stable_ms") ?? defaultMax, 200, 6000);
                await _capture.WaitForVisualStabilityAsync(GetCurrentMonitor(), minWait, maxWait, ct, baseline, SpeedProfile);
            }
            else
            {
                await InputEngine.PreciseDelayAsync(SpeedProfile == SpeedProfile.Hyper ? 25 : 55, ct);
            }

            // skipWaitStable: true prevents double-waiting when wait_stable was passed on run_actions!
            var screen = await HandleSeeScreenAsync(args, ct, skipWaitStable: true, lastClickMarker: anyClickInBatch ? _lastClickScreenPoint : null);
            screen.Text = $"Completed {executed} batched actions:\n{summary}\n---\n{screen.Text}";
            return screen;
        }

        return OkResponse($"Completed {executed} batched actions:\n{summary}".TrimEnd());
    }

    private async Task<IpcResponse> HandleWaitForInBatchAsync(JsonElement step, CancellationToken ct)
    {
        string? windowTitle = GetString(step, "window_title");
        string? processName = GetString(step, "process_name");
        string? elementName = GetString(step, "element_name");
        string? textQuery = GetString(step, "text");
        bool visualChange = GetBool(step, "visual_change") ?? false;
        int timeoutMs = Math.Clamp(GetInt(step, "timeout_ms") ?? 5000, 200, 20000);

        var (matched, msg) = await WaitForConditionCoreAsync(windowTitle, processName, elementName, textQuery, visualChange, timeoutMs, ct);
        return matched ? OkResponse(msg) : ErrorResponse(msg);
    }

    private async Task<IpcResponse> HandleWaitStepAsync(JsonElement step, CancellationToken ct)
    {
        int ms = Math.Clamp(GetInt(step, "ms") ?? 250, 15, 10000);
        _overlay.UpdateActionStatus($"Waiting {ms}ms…");
        await InputEngine.PreciseDelayAsync(ms, ct);
        return OkResponse($"Waited {ms}ms.");
    }

    private Task<IpcResponse> HandleWindowsAsync(JsonElement? args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string rawAction = GetString(args, "window_action")
            ?? GetString(args, "operation")
            ?? GetString(args, "action_type")
            ?? GetString(args, "action")
            ?? "list";
        string action = rawAction.ToLowerInvariant();
        if (action is "windows" or "window") action = "list";
        string? title = GetString(args, "title");
        string? proc = GetString(args, "process_name");
        long? handle = GetLong(args, "handle");

        if (action == "list")
        {
            var all = _uia.ListWindows();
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

        var win = _uia.FindWindow(title, proc, handle);
        if (win == null)
            return Task.FromResult(ErrorResponse($"No visible window matched title='{title}' process='{proc}'."));

        var mon = GetCurrentMonitor();
        bool ok = action switch
        {
            "focus" => _uia.FocusWindow(win.Handle),
            "maximize" => _uia.MaximizeWindow(win.Handle),
            "minimize" => _uia.MinimizeWindow(win.Handle),
            "move_to_framed_monitor" => _uia.MoveWindowToMonitor(win.Handle, mon, GetBool(args, "maximize") ?? false),
            _ => throw new ArgumentException($"Unknown windows action '{action}'.")
        };

        Log("WINDOW", $"{action} -> \"{win.Title}\" ({win.ProcessName})");
        return Task.FromResult(ok
            ? OkResponse($"Executed {action} on \"{win.Title}\" ({win.ProcessName}).")
            : ErrorResponse($"Failed to {action} window \"{win.Title}\"."));
    }

    private async Task<IpcResponse> HandleLaunchAppAsync(JsonElement? args, CancellationToken ct)
    {
        string target = GetString(args, "target") ?? throw new ArgumentException("Missing 'target' parameter.");
        string? arguments = GetString(args, "arguments");
        bool moveToFramed = GetBool(args, "move_to_framed_monitor") ?? true;

        _overlay.UpdateActionStatus($"Launching {target}…");
        Log("LAUNCH", $"{target} {arguments}".Trim());

        var beforeHandles = _uia.ListWindows().Select(w => w.Handle).ToHashSet();
        int pid = InputEngine.LaunchTarget(target, arguments);
        string expectedProc = Path.GetFileNameWithoutExtension(target);

        if (moveToFramed)
        {
            var mon = GetCurrentMonitor();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 2800)
            {
                await InputEngine.PreciseDelayAsync(55, ct);
                var current = _uia.ListWindows();
                var newWin = current.FirstOrDefault(w => (pid > 0 && w.ProcessId == pid) || !beforeHandles.Contains(w.Handle))
                    ?? (!string.IsNullOrWhiteSpace(expectedProc)
                        ? current.FirstOrDefault(w => w.ProcessName.Equals(expectedProc, StringComparison.OrdinalIgnoreCase) && w.IsForeground)
                        : null);

                if (newWin != null)
                {
                    if (newWin.MonitorIndex != mon.Index)
                        _uia.MoveWindowToMonitor(newWin.Handle, mon, maximize: false);
                    else
                        _uia.FocusWindow(newWin.Handle);

                    return OkResponse($"Launched '{target}' and focused \"{newWin.Title}\" on Monitor {mon.Index} in {sw.ElapsedMilliseconds}ms.");
                }
            }
        }

        return OkResponse($"Launched '{target}'.");
    }

    private Task<IpcResponse> HandleClipboardAsync(JsonElement? args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string action = (GetString(args, "action") ?? "read").ToLowerInvariant();
        if (action == "write")
        {
            string text = GetString(args, "text") ?? string.Empty;
            InputEngine.SetClipboardText(text);
            Log("CLIP", $"Wrote {text.Length} chars to clipboard");
            return Task.FromResult(OkResponse($"Copied {text.Length} characters to clipboard."));
        }
        else
        {
            string text = InputEngine.GetClipboardText();
            Log("CLIP", $"Read {text.Length} chars from clipboard");
            return Task.FromResult(OkResponse(string.IsNullOrEmpty(text) ? "(clipboard is empty)" : text));
        }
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
    /// Universal high-precision target resolver supporting:
    /// 1) element_id (from latest UIA3 tree)
    /// 2) element_name / automation_id / control_type (live UIA3 lookup with automatic OCR fallback!)
    /// 3) text (built-in Windows Native OCR word/phrase bounding box lookup with UIA3 fallback!)
    /// 4) (x, y) screenshot coordinates or normalized 0..1000 coordinates (properly handling zoomed region crops!)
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
        int matchIndex = Math.Max(0, GetInt(args, "match_index") ?? 0);

        // Optional spatial anchor (near_text="Use Ferry") to disambiguate repeated buttons like "Turn on" or "Edit"
        (int ScreenX, int ScreenY)? nearAnchor = null;
        string? nearText = GetString(args, nearTextKey);
        if (!string.IsNullOrWhiteSpace(nearText))
        {
            nearAnchor = await ResolveAnchorPointAsync(mon, nearText, ct);
        }

        // 1. Explicit element_id
        int? elId = GetInt(args, elementKey);
        if (elId.HasValue)
        {
            var uiSrc = _lastUiCapture ?? _lastImageCapture;
            if (uiSrc == null)
                throw new InvalidOperationException("No UI captured yet. Call desktop_see_screen or desktop_read_ui first, or target directly via element_name or text.");

            var el = uiSrc.Elements.FirstOrDefault(e => e.Id == elId.Value)
                ?? _lastImageCapture?.Elements.FirstOrDefault(e => e.Id == elId.Value)
                ?? throw new ArgumentException($"Element ID [{elId.Value}] not found in latest capture. Call desktop_see_screen/desktop_read_ui or pass element_name/text.");

            int sx = el.CenterScreenX;
            int sy = el.CenterScreenY;
            if (RestrictToFramedMonitor) (sx, sy) = _monitors.ClampToMonitor(mon, sx, sy);

            string desc = !string.IsNullOrEmpty(el.Name) ? $"[{el.Id}] \"{el.Name}\"" : $"[{el.Id}] {el.ControlType}";
            return (sx, sy, desc, (el.ScreenX, el.ScreenY, el.ScreenW, el.ScreenH));
        }

        // 2. Semantic UIA3 target (element_name / automation_id / control_type) with live refresh + OCR fallback
        string? elName = GetString(args, nameKey);
        string? autoId = GetString(args, autoIdKey);
        string? controlType = GetString(args, "control_type");

        if (!string.IsNullOrWhiteSpace(elName) || !string.IsNullOrWhiteSpace(autoId))
        {
            var match = FindInCachedOrLiveUi(mon, elName, autoId, controlType, matchIndex, nearAnchor);
            if (match != null)
            {
                int sx = match.CenterScreenX;
                int sy = match.CenterScreenY;
                if (RestrictToFramedMonitor) (sx, sy) = _monitors.ClampToMonitor(mon, sx, sy);
                string desc = !string.IsNullOrEmpty(match.Name) ? $"UIA \"{match.Name}\" ({match.ControlType})" : $"UIA {match.ControlType}";
                return (sx, sy, desc, (match.ScreenX, match.ScreenY, match.ScreenW, match.ScreenH));
            }

            // Fallback to Native OCR if element_name wasn't in UIA (e.g. web page or remote desktop canvas!)
            if (!string.IsNullOrWhiteSpace(elName) && EnableNativeOcr && _capture.NativeOcrAvailable)
            {
                var ocrMatch = await FindInCachedOrLiveOcrAsync(mon, elName, matchIndex, ct, nearAnchor);
                if (ocrMatch != null)
                {
                    int sx = ocrMatch.CenterScreenX;
                    int sy = ocrMatch.CenterScreenY;
                    if (RestrictToFramedMonitor) (sx, sy) = _monitors.ClampToMonitor(mon, sx, sy);
                    return (sx, sy, $"OCR \"{ocrMatch.Text}\"", (ocrMatch.ScreenX, ocrMatch.ScreenY, ocrMatch.ScreenW, ocrMatch.ScreenH));
                }
            }

            throw new ArgumentException($"No visible UI element matched name='{elName}' automation_id='{autoId}' control_type='{controlType}' on Monitor {mon.Index}.");
        }

        // 3. Semantic OCR text target (works inside Chrome, Edge, Electron, RDP, BeyondTrust, VMs!)
        string? textTarget = GetString(args, textKey);
        if (!string.IsNullOrWhiteSpace(textTarget))
        {
            if (EnableNativeOcr && _capture.NativeOcrAvailable)
            {
                var ocrMatch = await FindInCachedOrLiveOcrAsync(mon, textTarget, matchIndex, ct, nearAnchor);
                if (ocrMatch != null)
                {
                    int sx = ocrMatch.CenterScreenX;
                    int sy = ocrMatch.CenterScreenY;
                    if (RestrictToFramedMonitor) (sx, sy) = _monitors.ClampToMonitor(mon, sx, sy);
                    return (sx, sy, $"OCR \"{ocrMatch.Text}\"", (ocrMatch.ScreenX, ocrMatch.ScreenY, ocrMatch.ScreenW, ocrMatch.ScreenH));
                }
            }

            // Fallback to UIA3 element_name if text wasn't visible via OCR (e.g. icon button with aria-label)
            var uiaFallback = FindInCachedOrLiveUi(mon, textTarget, null, controlType, matchIndex, nearAnchor);
            if (uiaFallback != null)
            {
                int sx = uiaFallback.CenterScreenX;
                int sy = uiaFallback.CenterScreenY;
                if (RestrictToFramedMonitor) (sx, sy) = _monitors.ClampToMonitor(mon, sx, sy);
                return (sx, sy, $"UIA \"{uiaFallback.Name}\"", (uiaFallback.ScreenX, uiaFallback.ScreenY, uiaFallback.ScreenW, uiaFallback.ScreenH));
            }

            throw new ArgumentException($"No visible text \"{textTarget}\" found via OCR or UIA on Monitor {mon.Index}.");
        }

        // 4. Pixel or normalized 0..1000 coordinates (always mapped against _lastImageCapture, never clobbered by read_ui!)
        int? rawX = GetInt(args, xKey);
        int? rawY = GetInt(args, yKey);
        if (!rawX.HasValue || !rawY.HasValue)
            throw new ArgumentException($"Provide '{elementKey}', '{nameKey}', '{textKey}', or both '{xKey}' and '{yKey}'.");

        bool normalized = GetBool(args, "normalized") ?? false;
        int physX, physY;
        if (normalized)
        {
            if (_lastImageCapture != null && _lastImageCapture.Monitor.Index == mon.Index && _lastImageCapture.CropPhysicalWidth > 0)
            {
                physX = mon.X + _lastImageCapture.CropOffsetMonitorX +
                    (int)Math.Round(Math.Clamp(rawX.Value, 0, 1000) / 1000.0 * _lastImageCapture.CropPhysicalWidth);
                physY = mon.Y + _lastImageCapture.CropOffsetMonitorY +
                    (int)Math.Round(Math.Clamp(rawY.Value, 0, 1000) / 1000.0 * _lastImageCapture.CropPhysicalHeight);
            }
            else
            {
                physX = mon.X + (int)Math.Round(Math.Clamp(rawX.Value, 0, 1000) / 1000.0 * mon.Width);
                physY = mon.Y + (int)Math.Round(Math.Clamp(rawY.Value, 0, 1000) / 1000.0 * mon.Height);
            }
        }
        else if (_lastImageCapture != null && _lastImageCapture.Monitor.Index == mon.Index)
        {
            physX = mon.X + _lastImageCapture.CropOffsetMonitorX + (int)Math.Round(rawX.Value * _lastImageCapture.ScaleX);
            physY = mon.Y + _lastImageCapture.CropOffsetMonitorY + (int)Math.Round(rawY.Value * _lastImageCapture.ScaleY);
        }
        else
        {
            physX = mon.X + rawX.Value;
            physY = mon.Y + rawY.Value;
        }

        if (RestrictToFramedMonitor) (physX, physY) = _monitors.ClampToMonitor(mon, physX, physY);
        return (physX, physY, $"({rawX.Value}, {rawY.Value})", null);
    }

    private async Task<(int ScreenX, int ScreenY)?> ResolveAnchorPointAsync(MonitorInfoDto mon, string anchorText, CancellationToken ct)
    {
        if (EnableNativeOcr && _capture.NativeOcrAvailable)
        {
            var ocrAnchor = await FindInCachedOrLiveOcrAsync(mon, anchorText, 0, ct, nearScreenPoint: null);
            if (ocrAnchor != null)
                return (ocrAnchor.CenterScreenX, ocrAnchor.CenterScreenY);
        }

        var uiAnchor = FindInCachedOrLiveUi(mon, anchorText, null, null, 0, nearScreenPoint: null);
        if (uiAnchor != null)
            return (uiAnchor.CenterScreenX, uiAnchor.CenterScreenY);

        return null;
    }

    private UiElementInfo? FindInCachedOrLiveUi(
        MonitorInfoDto mon,
        string? name,
        string? autoId,
        string? controlType,
        int matchIndex,
        (int ScreenX, int ScreenY)? nearScreenPoint = null)
    {
        bool cacheFresh = _lastUiCapture != null &&
                          _lastUiCapture.Monitor.Index == mon.Index &&
                          (DateTime.UtcNow - _lastUiCaptureUtc).TotalMilliseconds < 1200;

        if (cacheFresh && _lastUiCapture != null)
        {
            var cachedMatches = UiAutomationService.FindMatchingElements(_lastUiCapture.Elements, name, autoId, controlType, nearScreenPoint);
            if (matchIndex < cachedMatches.Count)
                return cachedMatches[matchIndex];
        }

        // Live UIA3 refresh (~15-40ms on native Windows apps)
        var live = _capture.CaptureUiOnly(mon, 1280, SpeedProfile);
        _lastUiCapture = live;
        _lastUiCaptureUtc = DateTime.UtcNow;

        var liveMatches = UiAutomationService.FindMatchingElements(live.Elements, name, autoId, controlType, nearScreenPoint);
        return matchIndex < liveMatches.Count ? liveMatches[matchIndex] : null;
    }

    private async Task<OcrTextMatch?> FindInCachedOrLiveOcrAsync(
        MonitorInfoDto mon,
        string query,
        int matchIndex,
        CancellationToken ct,
        (int ScreenX, int ScreenY)? nearScreenPoint = null)
    {
        var preferredBounds = GetForegroundBoundsOnMonitor(mon);

        bool cacheFresh = _lastOcrMonitorIndex == mon.Index &&
                          _lastOcrLines.Count > 0 &&
                          (DateTime.UtcNow - _lastOcrCaptureUtc).TotalMilliseconds < 1200;

        if (cacheFresh)
        {
            var cached = NativeOcrService.FindMatches(_lastOcrLines, query, nearScreenPoint, preferredBounds);
            if (matchIndex < cached.Count)
                return cached[matchIndex];
        }

        var (lines, ocrMs, _) = await _capture.CaptureOcrOnlyAsync(mon, ct);
        _lastOcrLines = lines;
        _lastOcrMonitorIndex = mon.Index;
        _lastOcrCaptureUtc = DateTime.UtcNow;

        var liveMatches = NativeOcrService.FindMatches(lines, query, nearScreenPoint, preferredBounds);
        if (matchIndex < liveMatches.Count)
        {
            Log("OCR", $"Matched \"{liveMatches[matchIndex].Text}\" in {ocrMs}ms @({liveMatches[matchIndex].CenterScreenX},{liveMatches[matchIndex].CenterScreenY})");
            return liveMatches[matchIndex];
        }
        return null;
    }

    private Win32.RECT? GetForegroundBoundsOnMonitor(MonitorInfoDto mon)
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero || Win32.IsIconic(fg)) return null;
        if (!Win32.GetWindowRect(fg, out var rect) || rect.Width < 40 || rect.Height < 30) return null;
        if (_monitors.FindMonitorIndexForRect(rect.Left, rect.Top, rect.Width, rect.Height) != mon.Index) return null;

        // Trim invisible maximized DWM border overhang so the Windows taskbar stays outside foreground bounds
        int workBottom = mon.WorkY + mon.WorkHeight;
        if (Win32.IsZoomed(fg) && rect.Bottom > workBottom && rect.Bottom <= workBottom + 16)
        {
            rect.Bottom = workBottom;
        }
        return rect;
    }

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
        _input.Dispose();
        NativeCursorManager.RestoreSystemCursors();
        _takeoverMonitor.Dispose();
        _overlay.Dispose();
        _escHook.Dispose();
        _capture.Dispose();
        _uia.Dispose();
        _sessionCts.Dispose();
        _execLock.Dispose();
    }
}
