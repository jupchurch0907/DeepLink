using System.Diagnostics;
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
    private readonly AppSettings _settings;
    private readonly SemaphoreSlim _execLock = new(1, 1);
    private readonly object _stateLock = new();

    private CancellationTokenSource _sessionCts = new();
    private SessionState _state = SessionState.Idle;
    private int _selectedMonitorIndex;
    private bool _isAllMonitorsLit;
    private DateTime _lastEscTimeUtc = DateTime.MinValue;
    private ScreenCaptureResult? _lastCapture;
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

    public bool TurboMode
    {
        get => _input.TurboMode;
        set { if (_input.TurboMode != value) { _input.TurboMode = value; _settings.TurboMode = value; SaveAndNotifySettings(); } }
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
        _input.TurboMode = _settings.TurboMode;
        _overlay.ShowCustomCursor = _settings.ShowCustomCursor;

        int monCount = _monitors.GetMonitors().Count;
        _selectedMonitorIndex = (_settings.TargetMonitorIndex >= 1 && _settings.TargetMonitorIndex <= monCount)
            ? _settings.TargetMonitorIndex
            : _monitors.GetPrimaryMonitor().Index;

        _escHook = new EscKillSwitch(() => TriggerEmergencyStop("Physical ESC key"));
        bool hooked = _escHook.Install();
        Log("SYSTEM", hooked
            ? $"DeepLink ready on Monitor {_selectedMonitorIndex} ({(TurboMode ? "Turbo" : "Balanced")}{(ReadOnlyObserverMode ? " · Read-Only" : "")}). Global ESC kill-switch armed on session start."
            : "DeepLink ready (warning: global ESC hook could not be installed).");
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
        {
            _overlay.DeactivateAll();
        }
    }

    public async Task PreviewAllMonitorsAsync(int durationMs = 2600)
    {
        if (State == SessionState.Active) return;
        var all = ListMonitors();
        Log("FRAME", $"Previewing glowing frames across all {all.Count} monitors");
        _overlay.ActivateAllMonitorsScanning(all, _selectedMonitorIndex, readOnlyObserver: ReadOnlyObserverMode);
        await Task.Delay(durationMs);
        if (State != SessionState.Active)
        {
            _overlay.DeactivateAll();
        }
    }

    public void TriggerEmergencyStop(string source)
    {
        MonitorInfoDto mon;
        lock (_stateLock)
        {
            _lastEscTimeUtc = DateTime.UtcNow;
            _state = SessionState.AbortedByEsc;
            _isAllMonitorsLit = false;
            _escHook.IsArmed = false;
            try { _sessionCts.Cancel(); } catch { }
            mon = GetCurrentMonitor();
        }

        NativeCursorManager.RestoreSystemCursors();
        _input.ReleaseAllStuckInputs();
        _overlay.FlashEscAborted();
        Log("ABORT", $"EMERGENCY STOP triggered by {source}! All actions halted.");
        StateChanged?.Invoke(SessionState.AbortedByEsc, mon);
    }

    public void ClearEscAbort(string source)
    {
        MonitorInfoDto mon;
        lock (_stateLock)
        {
            if (_state != SessionState.AbortedByEsc) return;
            _state = SessionState.Idle;
            _sessionCts.Dispose();
            _sessionCts = new CancellationTokenSource();
            mon = GetCurrentMonitor();
        }
        Log("SYSTEM", $"ESC abort lock cleared ({source}). Ready for next session.");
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

                case "wait_for":
                    return await RunGuardedAsync("Waiting for UI…", isMutating: false, ct => HandleWaitForAsync(args, ct));

                case "click":
                    return await RunGuardedAsync("Clicking…", isMutating: true, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleClickAsync(args, ct)));

                case "move_or_drag":
                    return await RunGuardedAsync("Moving cursor…", isMutating: true, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleMoveOrDragAsync(args, ct)));

                case "scroll":
                    return await RunGuardedAsync("Scrolling…", isMutating: true, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleScrollAsync(args, ct)));

                case "type":
                    return await RunGuardedAsync("Typing text…", isMutating: true, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleTypeAsync(args, ct)));

                case "press_keys":
                    return await RunGuardedAsync("Pressing keys…", isMutating: true, ct => WithOptionalSeeAfterAsync(args, ct, () => HandlePressKeysAsync(args, ct)));

                case "run_actions":
                    return await RunGuardedAsync("Running action batch…", isMutating: true, ct => HandleRunActionsAsync(args, ct));

                case "windows":
                {
                    bool mutatingWin = !(GetString(args, "action") ?? "list").Equals("list", StringComparison.OrdinalIgnoreCase);
                    return await RunGuardedAsync("Managing windows…", isMutating: mutatingWin, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleWindowsAsync(args, ct)));
                }

                case "launch_app":
                    return await RunGuardedAsync("Launching app…", isMutating: true, ct => WithOptionalSeeAfterAsync(args, ct, () => HandleLaunchAppAsync(args, ct)));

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
            return AbortedResponse();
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
        Func<Task<IpcResponse>> innerAction)
    {
        var res = await innerAction();
        if (!res.Ok) return res;

        bool seeAfter = GetBool(args, "see_after") ?? false;
        if (!seeAfter) return res;

        int? explicitSettle = GetInt(args, "settle_ms");
        bool waitStable = GetBool(args, "wait_stable") ?? !explicitSettle.HasValue;

        if (waitStable)
        {
            int minWait = explicitSettle.HasValue ? Math.Clamp(explicitSettle.Value, 30, 1500) : (TurboMode ? 65 : 110);
            int maxWait = Math.Clamp(GetInt(args, "wait_stable_ms") ?? (TurboMode ? 1200 : 1800), 250, 6000);
            await _capture.WaitForVisualStabilityAsync(GetCurrentMonitor(), minWait, maxWait, ct);
        }
        else
        {
            int settleMs = explicitSettle ?? (TurboMode ? 75 : 130);
            if (settleMs > 0)
                await Task.Delay(Math.Clamp(settleMs, 20, 4000), ct);
        }

        var screen = await HandleSeeScreenAsync(args, ct);
        if (screen.Ok)
        {
            screen.Text = $"{res.Text}\n---\n{screen.Text}";
        }
        return screen;
    }

    private IpcResponse HandleListMonitors()
    {
        var list = ListMonitors();
        var sb = new StringBuilder();
        sb.AppendLine($"Available monitors ({list.Count}), currently targeted: Monitor {_selectedMonitorIndex}:");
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

                double secs = (DateTime.UtcNow - _lastEscTimeUtc).TotalSeconds;
                if (secs < 3.0)
                {
                    return AbortedResponse();
                }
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
            _isAllMonitorsLit = false;
            _currentTaskLabel = taskLabel;
            _escHook.IsArmed = true;
            mon = GetCurrentMonitor();
        }

        _overlay.ActivateSingleMonitor(mon, taskLabel, readOnlyObserver: ReadOnlyObserverMode);
        Log("SESSION", $"Started on Monitor {mon.Index} ({mon.Width}×{mon.Height}, {(TurboMode ? "Turbo" : "Balanced")}{(ReadOnlyObserverMode ? " · Read-Only" : "")}): {taskLabel}");
        StateChanged?.Invoke(SessionState.Active, mon);

        string observerNote = ReadOnlyObserverMode
            ? " READ-ONLY OBSERVER MODE IS ON (you may inspect screens and highlight items, but clicks/keys are locked)."
            : "";

        return OkResponse(
            $"DeepLink session ACTIVE on {mon.Label} (Speed: {(TurboMode ? "Turbo" : "Balanced")}).{observerNote} " +
            $"Glowing frame is visible and ESC cancel is armed. Call desktop_see_screen next, use desktop_pause_for_user if you need user input/credentials/approval, and call desktop_end_session when finished.");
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
            _isAllMonitorsLit = false;
            _state = SessionState.PausedForUser;
            mon = GetCurrentMonitor();
        }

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
                _overlay.DeactivateAll();
                return OkResponse("Session was already stopped by ESC.");
            }

            _escHook.IsArmed = false;
            _isAllMonitorsLit = false;
            _state = SessionState.Idle;
            mon = GetCurrentMonitor();
        }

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
                "All clicks, typing, shortcuts, and app launches are locked. You may inspect screens (desktop_see_screen, desktop_read_ui, desktop_windows list) " +
                "and visually guide the user with desktop_highlight, or ask the user to turn off Read-Only Observer Mode when they are ready for hands-on changes.");
        }

        CancellationToken ct;
        MonitorInfoDto mon;

        lock (_stateLock)
        {
            if (_state == SessionState.AbortedByEsc)
                return AbortedResponse();

            if (_state == SessionState.Idle || _state == SessionState.PausedForUser)
            {
                bool wasPaused = _state == SessionState.PausedForUser;
                _sessionCts.Dispose();
                _sessionCts = new CancellationTokenSource();
                _state = SessionState.Active;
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
                // Narrow from all-monitor glow down to focused monitor on any non-scan action
                if (!allMonitorsScan && _isAllMonitorsLit)
                {
                    _isAllMonitorsLit = false;
                    _overlay.ActivateSingleMonitor(mon, hudStatus, readOnlyObserver: ReadOnlyObserverMode);
                }
            }

            ct = _sessionCts.Token;
        }

        await _execLock.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (State == SessionState.AbortedByEsc)
                return AbortedResponse();

            _overlay.UpdateActionStatus(hudStatus);
            return await action(ct);
        }
        catch (OperationCanceledException)
        {
            return AbortedResponse();
        }
        finally
        {
            _execLock.Release();
        }
    }

    private async Task<IpcResponse> HandleReadUiAsync(CancellationToken ct)
    {
        var mon = GetCurrentMonitor();
        var sw = Stopwatch.StartNew();
        var cap = await Task.Run(() => _capture.CaptureUiOnly(mon, TurboMode ? 1024 : 1280), ct);
        sw.Stop();

        _lastCapture = cap;
        Log("UI", $"Fast UI scan on Monitor {mon.Index}: {cap.Elements.Count} elements in {sw.ElapsedMilliseconds}ms");
        return OkResponse(FormatScreenMetadata(cap, includeUiTree: true, includeImageInfo: false, sw.ElapsedMilliseconds));
    }

    private async Task<IpcResponse> HandleWaitForAsync(JsonElement? args, CancellationToken ct)
    {
        string? windowTitle = GetString(args, "window_title");
        string? processName = GetString(args, "process_name");
        string? elementName = GetString(args, "element_name");
        int timeoutMs = Math.Clamp(GetInt(args, "timeout_ms") ?? 5000, 200, 20000);
        bool seeAfter = GetBool(args, "see_after") ?? true;

        var mon = GetCurrentMonitor();
        var sw = Stopwatch.StartNew();
        string desc = !string.IsNullOrWhiteSpace(elementName) ? $"element \"{elementName}\""
            : !string.IsNullOrWhiteSpace(windowTitle) ? $"window \"{windowTitle}\""
            : !string.IsNullOrWhiteSpace(processName) ? $"process \"{processName}\""
            : "UI change";

        _overlay.UpdateActionStatus($"Waiting for {desc}…");

        bool matched = false;
        string matchDetail = string.Empty;

        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();

            if (!string.IsNullOrWhiteSpace(windowTitle) || !string.IsNullOrWhiteSpace(processName))
            {
                var w = _uia.FindWindow(windowTitle, processName);
                if (w != null)
                {
                    matched = true;
                    matchDetail = $"Window \"{w.Title}\" ({w.ProcessName}) appeared on Monitor {w.MonitorIndex} in {sw.ElapsedMilliseconds}ms.";
                    break;
                }
            }

            if (!string.IsNullOrWhiteSpace(elementName))
            {
                var ui = _capture.CaptureUiOnly(mon, TurboMode ? 1024 : 1280);
                var el = ui.Elements.FirstOrDefault(e =>
                    e.Name.Contains(elementName, StringComparison.OrdinalIgnoreCase) ||
                    (e.Value != null && e.Value.Contains(elementName, StringComparison.OrdinalIgnoreCase)));
                if (el != null)
                {
                    _lastCapture = ui;
                    matched = true;
                    matchDetail = $"Element [{el.Id}] {el.ControlType} \"{el.Name}\" appeared in {sw.ElapsedMilliseconds}ms.";
                    break;
                }
            }

            await Task.Delay(100, ct);
        }

        string statusMsg = matched
            ? matchDetail
            : $"Timed out after {timeoutMs}ms waiting for {desc}.";

        Log("WAIT", statusMsg);

        if (seeAfter)
        {
            var screen = await HandleSeeScreenAsync(args, ct);
            if (screen.Ok)
                screen.Text = $"{statusMsg}\n---\n{screen.Text}";
            return screen;
        }

        return matched ? OkResponse(statusMsg) : ErrorResponse(statusMsg);
    }

    private async Task<IpcResponse> HandleSeeScreenAsync(JsonElement? args, CancellationToken ct)
    {
        bool allMonitors = GetBool(args, "all_monitors") ?? false;
        int? requestedMon = GetInt(args, "monitor_index");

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
                    await Task.Delay(30, ct);
                }

                (string ImageBase64, string SavedPath, int Width, int Height, List<WindowInfoDto> AllWindows) overview;
                try
                {
                    overview = await Task.Run(() => _capture.CaptureAllMonitorsOverview(monitors, TurboMode), ct);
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
                            sb.AppendLine($"    - \"{w.Title}\" ({w.ProcessName}){fg}");
                        }
                    }
                }
                sb.AppendLine("Next step: To inspect UI elements closely or interact/highlight on a specific display, call desktop_see_screen(monitor_index=N) (or desktop_start_session(monitor_index=N)) — the glowing DeepLink frame will switch automatically onto that monitor.");

                return new IpcResponse
                {
                    Ok = true,
                    Text = sb.ToString().TrimEnd(),
                    ImageBase64 = overview.ImageBase64,
                    ImageMimeType = "image/jpeg"
                };
            }
        }

        // Allow seamless one-step monitor switching (and narrow-down from all-monitor scan) via desktop_see_screen(monitor_index=N)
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

        bool annotate = GetBool(args, "annotate") ?? true;
        bool includeUiTree = GetBool(args, "include_ui_tree") ?? true;
        bool fullRes = GetBool(args, "full_resolution") ?? false;
        bool? showGrid = GetBool(args, "grid");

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

        if (GetBool(args, "wait_stable") == true)
        {
            int maxWait = Math.Clamp(GetInt(args, "wait_stable_ms") ?? (TurboMode ? 1400 : 2000), 250, 6000);
            await _capture.WaitForVisualStabilityAsync(mon, TurboMode ? 60 : 100, maxWait, ct);
        }

        bool tempHide = !_overlay.IsAllExcludedFromCapture;
        if (tempHide)
        {
            _overlay.DeactivateAll();
            await Task.Delay(30, ct);
        }

        var sw = Stopwatch.StartNew();
        ScreenCaptureResult cap;
        try
        {
            cap = await Task.Run(() => _capture.CaptureMonitor(
                mon,
                annotate,
                includeUiTree,
                fullRes,
                TurboMode,
                showGrid,
                rx, ry, rw, rh,
                _lastCapture?.ImageWidth,
                _lastCapture?.ImageHeight), ct);
        }
        finally
        {
            if (tempHide && State == SessionState.Active)
            {
                _overlay.ActivateSingleMonitor(mon, "Screen captured", readOnlyObserver: ReadOnlyObserverMode);
            }
        }
        sw.Stop();

        _lastCapture = cap;
        Log("SEE", $"Captured Monitor {mon.Index} ({cap.ImageWidth}×{cap.ImageHeight}{(cap.GridOverlayDrawn ? ", grid" : "")}, {cap.Elements.Count} UI elements) in {sw.ElapsedMilliseconds}ms");

        return new IpcResponse
        {
            Ok = true,
            Text = FormatScreenMetadata(cap, includeUiTree, includeImageInfo: true, sw.ElapsedMilliseconds),
            ImageBase64 = cap.ImageBase64,
            ImageMimeType = cap.ImageMimeType
        };
    }

    private static string FormatScreenMetadata(ScreenCaptureResult cap, bool includeUiTree, bool includeImageInfo, long elapsedMs)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Monitor: {cap.Monitor.Label} (captured in {elapsedMs}ms)");
        if (includeImageInfo)
        {
            string gridNote = cap.GridOverlayDrawn ? " | 100px coordinate ruler grid: ON" : "";
            sb.AppendLine($"Screenshot image size: {cap.ImageWidth}x{cap.ImageHeight} (pass x in 0..{cap.ImageWidth}, y in 0..{cap.ImageHeight}, or pass element_id below){gridNote}");
            sb.AppendLine($"Saved screenshot path: {cap.SavedPath}");
        }
        else
        {
            sb.AppendLine($"UI-only scan (no image sent). Coordinate scale: {cap.ImageWidth}x{cap.ImageHeight}. Use element_id below to click directly.");
        }

        if (cap.ForegroundWindow != null)
        {
            sb.AppendLine($"Active window on monitor: \"{cap.ForegroundWindow.Title}\" ({cap.ForegroundWindow.ProcessName})");
        }

        if (cap.Windows.Count > 0)
        {
            sb.AppendLine("Open windows on this monitor:");
            foreach (var w in cap.Windows.Take(12))
            {
                string fgTag = w.IsForeground ? " [FOREGROUND]" : "";
                string stateTag = w.IsMinimized ? " [minimized]" : w.IsMaximized ? " [maximized]" : "";
                sb.AppendLine($"  - \"{w.Title}\" ({w.ProcessName}){fgTag}{stateTag}");
            }
        }

        if (includeUiTree)
        {
            if (cap.Elements.Count > 0)
            {
                sb.AppendLine($"Interactive UI elements ({cap.Elements.Count}):");
                foreach (var el in cap.Elements)
                {
                    string valPart = !string.IsNullOrEmpty(el.Value) ? $" value=\"{el.Value}\"" : "";
                    string namePart = !string.IsNullOrEmpty(el.Name) ? $" \"{el.Name}\"" : "";
                    sb.AppendLine($"  [{el.Id}] {el.ControlType}{namePart}{valPart} @({el.CenterImageX},{el.CenterImageY})");
                }
            }
            else
            {
                sb.AppendLine("Interactive UI elements: (none exposed via UIA — use visual screenshot coordinates x, y)");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private async Task<IpcResponse> HandleClickAsync(JsonElement? args, CancellationToken ct)
    {
        var (sx, sy, targetDesc, highlightRect) = ResolveTargetPoint(args);
        string button = GetString(args, "button") ?? "left";
        int clicks = GetInt(args, "clicks") ?? 1;
        string? customLabel = GetString(args, "label");
        var modifiers = GetStringArray(args, "modifiers");

        string actionName = clicks == 2 ? "Double-click" : clicks == 3 ? "Triple-click" :
            button.Equals("right", StringComparison.OrdinalIgnoreCase) ? "Right-click" : "Click";
        string label = !string.IsNullOrWhiteSpace(customLabel) ? customLabel : $"{actionName} {targetDesc}";

        _overlay.UpdateActionStatus(label);
        if (highlightRect.HasValue)
        {
            var r = highlightRect.Value;
            _overlay.ShowHighlightBox(r.X, r.Y, r.W, r.H, label, 850);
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

        var (x1, y1, desc1, _) = ResolveTargetPoint(args, "element_id", "x", "y");
        if (isDrag || (args.HasValue && (args.Value.TryGetProperty("to_x", out _) || args.Value.TryGetProperty("to_element_id", out _))))
        {
            var (x2, y2, desc2, _) = ResolveTargetPoint(args, "to_element_id", "to_x", "to_y");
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
        int deltaY = GetInt(args, "delta_y") ?? 0;
        int deltaX = GetInt(args, "delta_x") ?? 0;

        int? sx = null, sy = null;
        if (HasTargetPoint(args))
        {
            var pt = ResolveTargetPoint(args);
            sx = pt.ScreenX;
            sy = pt.ScreenY;
        }

        string dir = deltaY > 0 ? $"up {deltaY}" : deltaY < 0 ? $"down {-deltaY}" : $"horiz {deltaX}";
        _overlay.UpdateActionStatus($"Scrolling {dir}…");
        if (sx.HasValue && sy.HasValue) _overlay.ShowClickRipple(sx.Value, sy.Value, $"Scroll {dir}");
        Log("SCROLL", $"Scroll {dir}");
        await _input.ScrollAsync(sx, sy, deltaY, deltaX, ct);
        return OkResponse($"Scrolled {dir}.");
    }

    private async Task<IpcResponse> HandleTypeAsync(JsonElement? args, CancellationToken ct)
    {
        string text = GetString(args, "text") ?? string.Empty;
        bool clearFirst = GetBool(args, "clear_first") ?? false;
        bool pressEnter = GetBool(args, "press_enter") ?? false;
        int pasteThreshold = TurboMode ? 12 : 35;
        bool useClipboard = GetBool(args, "use_clipboard") ?? (text.Length > pasteThreshold);

        if (HasTargetPoint(args))
        {
            var (sx, sy, desc, rect) = ResolveTargetPoint(args);
            if (rect.HasValue) _overlay.ShowHighlightBox(rect.Value.X, rect.Value.Y, rect.Value.W, rect.Value.H, $"Focus {desc}", 800);
            await _input.ClickAsync(sx, sy, "left", 1, null, ct);
            _overlay.ShowClickRipple(sx, sy, $"Focus {desc}");
            await Task.Delay(TurboMode ? 25 : 45, ct);
        }

        if (clearFirst)
        {
            await _input.PressKeysAsync("Ctrl+A", ct);
            await Task.Delay(TurboMode ? 15 : 28, ct);
            await _input.PressKeysAsync("Backspace", ct);
            await Task.Delay(TurboMode ? 15 : 28, ct);
        }

        string preview = text.Replace("\r", "").Replace("\n", "↵");
        if (preview.Length > 34) preview = preview[..34] + "…";
        _overlay.UpdateActionStatus($"Typing \"{preview}\"");
        Log("TYPE", $"Typed {text.Length} chars{(useClipboard ? " (fast paste)" : "")}{(pressEnter ? " + Enter" : "")}");

        if (useClipboard && text.Length > 0)
        {
            string prevClip = InputEngine.GetClipboardText();
            InputEngine.SetClipboardText(text);
            await Task.Delay(20, ct);
            await _input.PressKeysAsync("Ctrl+V", ct);
            await Task.Delay(TurboMode ? 30 : 45, ct);
            if (!string.IsNullOrEmpty(prevClip))
                InputEngine.SetClipboardText(prevClip);
        }
        else
        {
            await _input.TypeTextAsync(text, ct);
        }

        if (pressEnter)
        {
            await Task.Delay(TurboMode ? 18 : 28, ct);
            await _input.PressKeysAsync("Enter", ct);
        }

        return OkResponse($"Typed {text.Length} characters{(pressEnter ? " and pressed Enter" : "")}.");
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

        bool screenshotAfter = GetBool(args, "screenshot_after") ?? true;
        int stepDelay = TurboMode ? 22 : 45;
        int executed = 0;
        var summary = new StringBuilder();

        foreach (var step in stepsEl.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (State == SessionState.AbortedByEsc) return AbortedResponse();

            string action = (GetString(step, "action") ?? string.Empty).ToLowerInvariant();
            IpcResponse res = action switch
            {
                "click" => await HandleClickAsync(step, ct),
                "move" or "drag" => await HandleMoveOrDragAsync(step, ct),
                "scroll" => await HandleScrollAsync(step, ct),
                "type" => await HandleTypeAsync(step, ct),
                "press_keys" or "keys" => await HandlePressKeysAsync(step, ct),
                "launch_app" => await HandleLaunchAppAsync(step, ct),
                "windows" or "window" => await HandleWindowsAsync(step, ct),
                "wait_for" => await HandleWaitForInBatchAsync(step, ct),
                "wait" => await HandleWaitStepAsync(step, ct),
                _ => ErrorResponse($"Unknown batch action '{action}'.")
            };

            if (!res.Ok) return res;
            executed++;
            summary.AppendLine($"- Step {executed} ({action}): {res.Text}");
            await Task.Delay(stepDelay, ct);
        }

        if (screenshotAfter)
        {
            bool waitStable = GetBool(args, "wait_stable") ?? true;
            if (waitStable)
            {
                int maxWait = Math.Clamp(GetInt(args, "wait_stable_ms") ?? (TurboMode ? 1200 : 1800), 250, 6000);
                await _capture.WaitForVisualStabilityAsync(GetCurrentMonitor(), TurboMode ? 65 : 110, maxWait, ct);
            }
            else
            {
                await Task.Delay(TurboMode ? 70 : 120, ct);
            }
            var screen = await HandleSeeScreenAsync(args, ct);
            screen.Text = $"Completed {executed} batched actions:\n{summary}\n---\n{screen.Text}";
            return screen;
        }

        return OkResponse($"Completed {executed} batched actions:\n{summary}".TrimEnd());
    }

    private async Task<IpcResponse> HandleWaitForInBatchAsync(JsonElement step, CancellationToken ct)
    {
        // Same as HandleWaitForAsync but never attaches an intermediate screenshot inside a batch
        string? windowTitle = GetString(step, "window_title");
        string? processName = GetString(step, "process_name");
        string? elementName = GetString(step, "element_name");
        int timeoutMs = Math.Clamp(GetInt(step, "timeout_ms") ?? 5000, 200, 20000);
        var mon = GetCurrentMonitor();
        var sw = Stopwatch.StartNew();

        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(windowTitle) || !string.IsNullOrWhiteSpace(processName))
            {
                var w = _uia.FindWindow(windowTitle, processName);
                if (w != null)
                    return OkResponse($"Window \"{w.Title}\" appeared in {sw.ElapsedMilliseconds}ms.");
            }
            if (!string.IsNullOrWhiteSpace(elementName))
            {
                var ui = _capture.CaptureUiOnly(mon, TurboMode ? 1024 : 1280);
                var el = ui.Elements.FirstOrDefault(e =>
                    e.Name.Contains(elementName, StringComparison.OrdinalIgnoreCase));
                if (el != null)
                {
                    _lastCapture = ui;
                    return OkResponse($"Element [{el.Id}] \"{el.Name}\" appeared in {sw.ElapsedMilliseconds}ms.");
                }
            }
            await Task.Delay(100, ct);
        }

        return ErrorResponse($"Timed out after {timeoutMs}ms waiting for target UI.");
    }

    private async Task<IpcResponse> HandleWaitStepAsync(JsonElement step, CancellationToken ct)
    {
        int ms = Math.Clamp(GetInt(step, "ms") ?? 300, 30, 10000);
        _overlay.UpdateActionStatus($"Waiting {ms}ms…");
        await Task.Delay(ms, ct);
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
                sb.AppendLine($"- [Mon {w.MonitorIndex}] \"{w.Title}\" ({w.ProcessName}, handle={w.Handle}){fg}{st}");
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

        if (moveToFramed)
        {
            var mon = GetCurrentMonitor();
            for (int i = 0; i < 20; i++)
            {
                await Task.Delay(90, ct);
                var current = _uia.ListWindows();
                var newWin = current.FirstOrDefault(w => (pid > 0 && w.ProcessId == pid) || !beforeHandles.Contains(w.Handle));
                if (newWin != null)
                {
                    if (newWin.MonitorIndex != mon.Index)
                        _uia.MoveWindowToMonitor(newWin.Handle, mon, maximize: false);
                    else
                        _uia.FocusWindow(newWin.Handle);

                    return OkResponse($"Launched '{target}' and focused \"{newWin.Title}\" on Monitor {mon.Index}.");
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

    private Task<IpcResponse> HandleHighlightAsync(JsonElement? args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? label = GetString(args, "label") ?? "DeepLink Pointer";
        int durationMs = GetInt(args, "duration_ms") ?? 2500;

        int? elId = GetInt(args, "element_id");
        if (elId.HasValue && _lastCapture != null)
        {
            var el = _lastCapture.Elements.FirstOrDefault(e => e.Id == elId.Value);
            if (el != null)
            {
                _overlay.ShowHighlightBox(el.ScreenX, el.ScreenY, el.ScreenW, el.ScreenH, label, durationMs);
                return Task.FromResult(OkResponse($"Highlighted element [{el.Id}] \"{el.Name}\"."));
            }
        }

        var (sx, sy, _, _) = ResolveTargetPoint(args);
        int w = GetInt(args, "width") ?? 120;
        int h = GetInt(args, "height") ?? 50;
        double scaleX = _lastCapture?.ScaleX ?? 1.0;
        double scaleY = _lastCapture?.ScaleY ?? 1.0;
        int physW = Math.Max(16, (int)Math.Round(w * scaleX));
        int physH = Math.Max(16, (int)Math.Round(h * scaleY));

        // Center the highlight box cleanly on the target (x, y) point
        _overlay.ShowHighlightBox(sx - physW / 2, sy - physH / 2, physW, physH, label, durationMs);
        Log("POINT", $"Highlighted ({sx},{sy}): {label}");
        return Task.FromResult(OkResponse($"Displayed highlight '{label}' centered at ({sx},{sy}) on framed monitor."));
    }

    private bool HasTargetPoint(JsonElement? args)
    {
        if (!args.HasValue || args.Value.ValueKind != JsonValueKind.Object) return false;
        return args.Value.TryGetProperty("element_id", out _) ||
               (args.Value.TryGetProperty("x", out _) && args.Value.TryGetProperty("y", out _));
    }

    private (int ScreenX, int ScreenY, string Description, (int X, int Y, int W, int H)? HighlightRect) ResolveTargetPoint(
        JsonElement? args,
        string elementKey = "element_id",
        string xKey = "x",
        string yKey = "y")
    {
        var mon = GetCurrentMonitor();
        int? elId = GetInt(args, elementKey);
        if (elId.HasValue)
        {
            if (_lastCapture == null)
                throw new InvalidOperationException("No UI captured yet. Call desktop_see_screen or desktop_read_ui first before using element_id.");

            var el = _lastCapture.Elements.FirstOrDefault(e => e.Id == elId.Value)
                ?? throw new ArgumentException($"Element ID [{elId.Value}] not found in latest capture. Call desktop_see_screen or desktop_read_ui again.");

            int sx = el.CenterScreenX;
            int sy = el.CenterScreenY;
            if (RestrictToFramedMonitor) (sx, sy) = _monitors.ClampToMonitor(mon, sx, sy);

            string desc = !string.IsNullOrEmpty(el.Name) ? $"[{el.Id}] \"{el.Name}\"" : $"[{el.Id}] {el.ControlType}";
            return (sx, sy, desc, (el.ScreenX, el.ScreenY, el.ScreenW, el.ScreenH));
        }

        int? rawX = GetInt(args, xKey);
        int? rawY = GetInt(args, yKey);
        if (!rawX.HasValue || !rawY.HasValue)
            throw new ArgumentException($"Provide either '{elementKey}' or both '{xKey}' and '{yKey}'.");

        bool normalized = GetBool(args, "normalized") ?? false;
        int physX, physY;
        if (normalized)
        {
            physX = mon.X + (int)Math.Round(Math.Clamp(rawX.Value, 0, 1000) / 1000.0 * mon.Width);
            physY = mon.Y + (int)Math.Round(Math.Clamp(rawY.Value, 0, 1000) / 1000.0 * mon.Height);
        }
        else if (_lastCapture != null && _lastCapture.Monitor.Index == mon.Index)
        {
            physX = mon.X + _lastCapture.CropOffsetMonitorX + (int)Math.Round(rawX.Value * _lastCapture.ScaleX);
            physY = mon.Y + _lastCapture.CropOffsetMonitorY + (int)Math.Round(rawY.Value * _lastCapture.ScaleY);
        }
        else
        {
            physX = mon.X + rawX.Value;
            physY = mon.Y + rawY.Value;
        }

        if (RestrictToFramedMonitor) (physX, physY) = _monitors.ClampToMonitor(mon, physX, physY);
        return (physX, physY, $"({rawX.Value}, {rawY.Value})", null);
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
        NativeCursorManager.RestoreSystemCursors();
        _overlay.Dispose();
        _escHook.Dispose();
        _sessionCts.Dispose();
        _execLock.Dispose();
    }
}
