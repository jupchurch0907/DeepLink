using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using GeminiDesktop.Automation;
using GeminiDesktop.Host;
using GeminiDesktop.Mcp;
using GeminiDesktop.Models;
using GeminiDesktop.Native;

namespace DeepLink.Tests;

internal sealed class FakeColdStartWireConnector : IIpcWireConnector
{
    public bool HostOnline { get; set; }
    public int LaunchCalls { get; private set; }
    public readonly List<int> PreLaunchTimeouts = new();
    public readonly List<int> PostLaunchTimeouts = new();
    public bool BecomeOnlineAfterLaunch { get; set; } = true;
    public int PostLaunchPollsBeforeReady { get; set; } = 1;

    private int _postLaunchPolls;

    public bool SimulateHostLaunch()
    {
        LaunchCalls++;
        _postLaunchPolls = 0;
        return true;
    }

    public Task<IIpcWireChannel> ConnectAsync(int timeoutMs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (LaunchCalls == 0)
            PreLaunchTimeouts.Add(timeoutMs);
        else
            PostLaunchTimeouts.Add(timeoutMs);

        if (!HostOnline)
        {
            if (LaunchCalls > 0 && BecomeOnlineAfterLaunch)
            {
                _postLaunchPolls++;
                if (_postLaunchPolls >= PostLaunchPollsBeforeReady)
                {
                    HostOnline = true;
                    return Task.FromResult<IIpcWireChannel>(new ReadyChannel());
                }
            }
            throw new TimeoutException("Simulated offline named pipe.");
        }

        return Task.FromResult<IIpcWireChannel>(new ReadyChannel());
    }

    private sealed class ReadyChannel : IIpcWireChannel
    {
        private readonly Queue<string> _replies = new();
        public bool IsConnected { get; private set; } = true;

        public Task WriteLineAsync(string line, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            using var doc = JsonDocument.Parse(line);
            string cmd = doc.RootElement.TryGetProperty("command", out var c) ? (c.GetString() ?? "") : "";
            _replies.Enqueue(JsonSerializer.Serialize(new
            {
                ok = true,
                text = cmd == "hello" ? "hello" : "Monitors listed OK",
                protocolVersion = IpcProtocol.CurrentSafetyProtocolVersion,
                hostInstanceId = "cold-start-host-1",
                sessionId = 1
            }));
            return Task.CompletedTask;
        }

        public Task<string?> ReadLineAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<string?>(_replies.Count > 0 ? _replies.Dequeue() : null);
        }

        public void Dispose() => IsConnected = false;
    }
}

internal static class P7InteractionAndTurnsTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return ("P7.1_ChangesOnlyCompactReplies_ScopedBaseline_InvalidFallback_AndAlwaysSurfacesWarningsAndEvidence",
            ChangesOnlyCompactReplies_ScopedBaseline_InvalidFallback_AndAlwaysSurfacesWarningsAndEvidenceAsync);
        yield return ("P7.2_ColdStartOptimization_SingleShortProbe_AtMostOneLaunch_AndBoundedReadinessWait",
            ColdStartOptimization_SingleShortProbe_AtMostOneLaunch_AndBoundedReadinessWaitAsync);
        yield return ("P7.3_AdaptiveCursorGlide_TargetSizeDistanceProfiles_DisabledSmoothing_DeliberateDrag_TakeoverMidGlide_AndPreMouseDownRecheck",
            AdaptiveCursorGlide_TargetSizeDistanceProfiles_DisabledSmoothing_DeliberateDrag_TakeoverMidGlide_AndPreMouseDownRecheckAsync);
        yield return ("P7.4_OverlayTaskStepProgress_FailedFinalProgress_AndZeroSecretOrClipboardLeakage",
            OverlayTaskStepProgress_FailedFinalProgress_AndZeroSecretOrClipboardLeakageAsync);
        yield return ("P7.5_DirectVsDelegatedTurnComparison_AndRuntimePromptAlignment",
            DirectVsDelegatedTurnComparison_AndRuntimePromptAlignmentAsync);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "plugin.json")) &&
                File.Exists(Path.Combine(dir.FullName, "rules", "AGENTS.md")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private static async Task ChangesOnlyCompactReplies_ScopedBaseline_InvalidFallback_AndAlwaysSurfacesWarningsAndEvidenceAsync()
    {
        // 1. Verify schema advertises optional 'changes_only' on see_screen, click, type, scroll, press_keys, and run_actions
        var tools = McpStdioServer.BuildToolDefinitions();
        foreach (string toolName in new[] { "desktop_see_screen", "desktop_click", "desktop_type", "desktop_scroll", "desktop_press_keys", "desktop_run_actions" })
        {
            var tool = tools.FirstOrDefault(t => t?["name"]?.GetValue<string>() == toolName);
            AssertEx.True(tool != null, $"Expected tool {toolName}");
            var props = tool!["inputSchema"]?["properties"] as JsonObject;
            AssertEx.True(props != null && props.ContainsKey("changes_only"), $"Tool '{toolName}' must expose optional 'changes_only' boolean parameter");
        }

        var mon1 = new MonitorInfoDto
        {
            Index = 1, DeviceName = @"\\.\DISPLAY1", Label = "Mon 1 1920x1080", IsPrimary = true,
            X = 0, Y = 0, Width = 1920, Height = 1080, WorkX = 0, WorkY = 0, WorkWidth = 1920, WorkHeight = 1040
        };
        var mon2 = new MonitorInfoDto
        {
            Index = 2, DeviceName = @"\\.\DISPLAY2", Label = "Mon 2 1920x1080", IsPrimary = false,
            X = 1920, Y = 0, Width = 1920, Height = 1080, WorkX = 1920, WorkY = 0, WorkWidth = 1920, WorkHeight = 1040
        };

        using var rig = new HeadlessTestRig(mon1, mon2);
        for (int i = 1; i <= 12; i++)
        {
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = i, WindowHandle = 1001, ControlType = "Button", Name = $"StaticBtn{i}",
                ScreenX = 100 + (i * 80), ScreenY = 200, ScreenW = 70, ScreenH = 32,
                ClickScreenX = 135 + (i * 80), ClickScreenY = 216
            });
            rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine($"StaticLine{i}", 100, 300 + i * 24));
        }

        // 2. First see_screen(changes_only: true) has NO valid baseline yet -> must return compact fresh snapshot noting baseline fallback!
        var firstCompact = await rig.CallMcpToolAsync("desktop_see_screen", new { include_image = false, changes_only = true });
        AssertEx.False(firstCompact.IsError, $"First changes_only see_screen should succeed: {firstCompact.Text}");
        AssertEx.Contains("baseline", firstCompact.Text, "Invalid/initial baseline must explicitly note fresh compact snapshot fallback");
        AssertEx.Contains("StaticBtn1", firstCompact.Text, "Fresh snapshot must include initial controls");

        // 3. Default response (changes_only omitted) still returns standard full FormatScreenMetadata
        var standardFull = await rig.CallMcpToolAsync("desktop_see_screen", new { include_image = false });
        AssertEx.Contains("Interactive UI elements", standardFull.Text, "Default see_screen must preserve standard full output");

        // 4. Add 1 new button + 1 OCR line on same monitor/window -> changes_only:true returns compact diff omitting static elements!
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 99, WindowHandle = 1001, ControlType = "Button", Name = "ApplyChangesNow",
            ScreenX = 500, ScreenY = 600, ScreenW = 140, ScreenH = 36, ClickScreenX = 570, ClickScreenY = 618
        });
        rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Toast: Ready to apply", 500, 660));

        var diffReply = await rig.CallMcpToolAsync("desktop_see_screen", new { include_image = false, changes_only = true });
        AssertEx.False(diffReply.IsError, "Diff reply should succeed");
        AssertEx.Contains("Changes-only summary", diffReply.Text, "Valid scoped baseline must return Changes-only summary");
        AssertEx.Contains("ApplyChangesNow", diffReply.Text, "Diff must surface added control");
        AssertEx.Contains("Toast: Ready to apply", diffReply.Text, "Diff must surface added OCR line");
        AssertEx.False(diffReply.Text.Contains("StaticBtn1", StringComparison.Ordinal), "Diff must omit unchanged baseline controls");
        AssertEx.True(diffReply.Text.Length < standardFull.Text.Length / 2, "Compact diff must be >50% smaller than full snapshot");

        // 5. Switching to Monitor 2 invalidates Monitor 1 baseline -> falls back to compact fresh snapshot on Monitor 2!
        rig.Inspection.Windows.Add(new WindowInfoDto
        {
            Handle = 2002, Title = "Secondary Console", ProcessName = "console2", ProcessId = 2222,
            MonitorIndex = 2, IsForeground = false, X = 2000, Y = 80, Width = 1000, Height = 700
        });
        var mon2Compact = await rig.CallMcpToolAsync("desktop_see_screen", new { monitor_index = 2, include_image = false, changes_only = true });
        AssertEx.False(mon2Compact.IsError, "Monitor 2 changes_only should succeed");
        AssertEx.Contains("baseline", mon2Compact.Text, "Monitor switch must treat prior monitor baseline as invalid and return fresh compact snapshot");

        // 6. Switch back to Monitor 1 and execute desktop_click(see_after:true, changes_only:true) that surfaces an elevated window ->
        // MUST surface verification tag AND elevated/UIPI warning!
        await rig.CallMcpToolAsync("desktop_see_screen", new { monitor_index = 1, include_image = false });
        rig.Input.OnAction = act =>
        {
            if (act.Kind == "click")
            {
                foreach (var w in rig.Inspection.Windows) w.IsForeground = false;
                rig.Inspection.Windows.Add(new WindowInfoDto
                {
                    Handle = 9999, Title = "Elevated Setup", ProcessName = "setup", ProcessId = 999,
                    MonitorIndex = 1, IsForeground = true, IsElevated = true,
                    X = 300, Y = 200, Width = 600, Height = 400
                });
            }
        };

        var clickCompact = await rig.CallMcpToolAsync("desktop_click", new
        {
            element_name = "ApplyChangesNow",
            control_type = "Button",
            see_after = true,
            include_image = false,
            changes_only = true
        });
        AssertEx.False(clickCompact.IsError, $"Click with changes_only should succeed: {clickCompact.Text}");
        AssertEx.Contains("[verified]", clickCompact.Text, "changes_only must always preserve verification evidence");
        AssertEx.Contains("WARNING", clickCompact.Text, "changes_only must always surface elevated/UIPI warnings");
    }

    private static async Task ColdStartOptimization_SingleShortProbe_AtMostOneLaunch_AndBoundedReadinessWaitAsync()
    {
        // Case A: Offline host -> 1 short probe (<=120ms), 1 launch, connects cleanly on readiness
        var coldConn = new FakeColdStartWireConnector
        {
            HostOnline = false,
            BecomeOnlineAfterLaunch = true,
            PostLaunchPollsBeforeReady = 2
        };

        using (var transport = new NamedPipeIpcClientTransport(
            "GeminiDesktop.IPC.Test.ColdStartA",
            allowAutoStart: true,
            connectTimeoutMs: 400,
            connector: coldConn,
            hostLauncher: coldConn.SimulateHostLaunch,
            coldStartReadinessTimeoutMs: 1200))
        {
            var resp = await transport.SendAsync(new IpcRequest { Command = "list_monitors" });
            AssertEx.True(resp.Ok, $"Expected cold-start launch + connect to succeed: {resp.Error}");
            AssertEx.Equal(1, coldConn.PreLaunchTimeouts.Count, "Cold start must perform ONLY ONE short connection probe before launching");
            AssertEx.True(coldConn.PreLaunchTimeouts[0] <= 120, $"Initial cold-start probe timeout ({coldConn.PreLaunchTimeouts[0]}ms) must be <= 120ms");
            AssertEx.Equal(1, coldConn.LaunchCalls, "Cold start must launch the GUI host AT MOST ONCE");
        }

        // Case B: Host launches once, never becomes ready -> bounded readiness wait fails promptly with 1 launch
        var deadConn = new FakeColdStartWireConnector
        {
            HostOnline = false,
            BecomeOnlineAfterLaunch = false
        };

        using (var transportFail = new NamedPipeIpcClientTransport(
            "GeminiDesktop.IPC.Test.ColdStartB",
            allowAutoStart: true,
            connectTimeoutMs: 400,
            connector: deadConn,
            hostLauncher: deadConn.SimulateHostLaunch,
            coldStartReadinessTimeoutMs: 160))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var failResp = await transportFail.SendAsync(new IpcRequest { Command = "list_monitors" });
            sw.Stop();

            AssertEx.False(failResp.Ok, "Expected bounded readiness failure when host never opens pipe");
            AssertEx.Equal(1, deadConn.LaunchCalls, "Must NOT launch host more than once on readiness timeout");
            AssertEx.True(sw.ElapsedMilliseconds < 1500, $"Readiness wait must stay bounded (took {sw.ElapsedMilliseconds}ms)");
        }
    }

    private static async Task AdaptiveCursorGlide_TargetSizeDistanceProfiles_DisabledSmoothing_DeliberateDrag_TakeoverMidGlide_AndPreMouseDownRecheckAsync()
    {
        // 1. Adaptive glide duration adapts to distance, target size, and SpeedProfile (Standard vs Hyperdrive)
        int shortLargeStd = InputEngine.ComputeAdaptiveGlideDurationMs(80, 220, 56, SpeedProfile.Standard, smoothCursorGlide: true);
        int longLargeStd = InputEngine.ComputeAdaptiveGlideDurationMs(950, 220, 56, SpeedProfile.Standard, smoothCursorGlide: true);
        int longTinyStd = InputEngine.ComputeAdaptiveGlideDurationMs(950, 14, 14, SpeedProfile.Standard, smoothCursorGlide: true);

        AssertEx.True(longLargeStd > shortLargeStd,
            $"Long travel (950px -> {longLargeStd}ms) must glide longer than short hop (80px -> {shortLargeStd}ms)");
        AssertEx.True(longTinyStd > longLargeStd,
            $"Small 14x14 target ({longTinyStd}ms) must use a slower, finer approach than large 220x56 target ({longLargeStd}ms)");

        int hyperdriveDur = InputEngine.ComputeAdaptiveGlideDurationMs(600, 24, 24, SpeedProfile.Hyperdrive, smoothCursorGlide: true);
        int standardDur = InputEngine.ComputeAdaptiveGlideDurationMs(600, 24, 24, SpeedProfile.Standard, smoothCursorGlide: true);
        AssertEx.True(standardDur > hyperdriveDur && hyperdriveDur > 0,
            $"Expected Standard ({standardDur}ms) > Hyperdrive ({hyperdriveDur}ms) > 0");
        AssertEx.Equal(0, InputEngine.ComputeAdaptiveGlideDurationMs(600, 24, 24, SpeedProfile.Standard, smoothCursorGlide: false),
            "Disabled smoothing must return 0ms glide");

        // Legacy settings migration check (Hyper -> Hyperdrive, Turbo/Balanced -> Standard)
        AssertEx.Equal(SpeedProfile.Hyperdrive, new AppSettings { SpeedProfileName = "Hyper" }.GetSpeedProfile(), "Legacy Hyper must map to Hyperdrive");
        AssertEx.Equal(SpeedProfile.Hyperdrive, new AppSettings { SpeedProfileName = "Hyperdrive" }.GetSpeedProfile(), "Hyperdrive must parse cleanly");
        AssertEx.Equal(SpeedProfile.Standard, new AppSettings { SpeedProfileName = "Turbo" }.GetSpeedProfile(), "Legacy Turbo must map to Standard");
        AssertEx.Equal(SpeedProfile.Standard, new AppSettings { SpeedProfileName = "Balanced" }.GetSpeedProfile(), "Legacy Balanced must map to Standard");

        // 2. Disabled smoothing dispatches 1 direct move & lands on exact small-target center; deliberate drag is preserved
        var clock = new FakeMonotonicClock();
        var rawEvents = new List<uint>();
        using var engine = new InputEngine
        {
            ClockOverride = clock,
            SpeedProfile = SpeedProfile.Standard,
            SmoothCursorGlide = false,
            RawSendInputOverride = inputs =>
            {
                foreach (var inp in inputs)
                {
                    if (inp.type == Win32.INPUT_MOUSE)
                        rawEvents.Add(inp.U.mi.dwFlags);
                }
                return (uint)inputs.Length;
            }
        };

        long tBeforeNoSmooth = clock.ElapsedMs;
        await engine.MoveCursorAsync(777, 444, CancellationToken.None, targetSize: (14, 14));
        AssertEx.Equal(1, rawEvents.Count, "Disabled smoothing must emit exactly 1 direct MoveAbsolute event");
        AssertEx.Equal(0L, clock.ElapsedMs - tBeforeNoSmooth, "Disabled smoothing must add 0ms glide delay");
        AssertEx.Equal((777, 444), engine.LastSyntheticCursor, "Must land on exact target pixel");

        // Small target landing with smoothing ON lands precisely on (123, 456)
        rawEvents.Clear();
        engine.SmoothCursorGlide = true;
        await engine.MoveCursorAsync(123, 456, CancellationToken.None, targetSize: (12, 12));
        AssertEx.True(rawEvents.Count >= 4, "Smoothed small-target glide must perform multi-step deceleration");
        AssertEx.Equal((123, 456), engine.LastSyntheticCursor, "Final smoothed landing must hit exact small-target center");

        // Deliberate drag timing preserved (approach -> LEFTDOWN -> multi-step drag -> LEFTUP)
        rawEvents.Clear();
        long tDrag0 = clock.ElapsedMs;
        await engine.DragAsync(120, 450, 620, 450, "left", CancellationToken.None);
        long dragDuration = clock.ElapsedMs - tDrag0;
        int downIdx = rawEvents.FindIndex(f => (f & Win32.MOUSEEVENTF_LEFTDOWN) != 0);
        int upIdx = rawEvents.FindIndex(f => (f & Win32.MOUSEEVENTF_LEFTUP) != 0);
        AssertEx.True(downIdx >= 1 && upIdx > downIdx + 2, "Drag must move between LEFTDOWN and LEFTUP");
        AssertEx.True(dragDuration >= 100, $"Deliberate drag timing must be preserved (got {dragDuration}ms)");

        // 3. Takeover mid-glide stops immediately with ZERO MOUSEEVENTF_LEFTDOWN
        rawEvents.Clear();
        bool takeoverMidGlide = false;
        int moveCount = 0;
        engine.IsStopSignaled = () => takeoverMidGlide;
        engine.OnSyntheticCursorMove = (_, _) =>
        {
            moveCount++;
            if (moveCount == 2)
                takeoverMidGlide = true; // User grabs physical mouse mid-glide!
        };

        bool threwCancel = false;
        try
        {
            await engine.ClickAsync(900, 800, "left", 1, null, CancellationToken.None, targetSize: (24, 24));
        }
        catch (OperationCanceledException)
        {
            threwCancel = true;
        }
        AssertEx.True(threwCancel, "Takeover mid-glide must abort ClickAsync immediately");
        AssertEx.False(rawEvents.Any(f => (f & Win32.MOUSEEVENTF_LEFTDOWN) != 0),
            "Takeover mid-glide must dispatch ZERO mouse-down events");

        // 4. Pre-mouse-down target recheck inside SessionController:
        //    (a) Small layout shift (+10px) of SAME control snaps to updated center before mouse-down
        //    (b) Target replaced by different button ('Delete') during glide aborts BEFORE mouse-down with ZERO click!
        using var rig = new HeadlessTestRig();
        var saveBtn = new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Save", AutomationId = "btnSave",
            ScreenX = 400, ScreenY = 300, ScreenW = 80, ScreenH = 32, ClickScreenX = 440, ClickScreenY = 316
        };
        rig.Inspection.Elements.Add(saveBtn);

        // (a) Shift +10px during glide before mouse-down
        rig.Input.BeforeMouseDownHook = () =>
        {
            saveBtn.ScreenX = 410;
            saveBtn.ClickScreenX = 450;
        };
        var shiftedClick = await rig.CallMcpToolAsync("desktop_click", new { element_name = "Save", control_type = "Button" });
        AssertEx.False(shiftedClick.IsError, $"Small same-identity shift before mouse-down should micro-correct: {shiftedClick.Text}");
        AssertEx.Equal(1, rig.Input.Actions.Count(a => a.Kind == "click"), "Expected 1 click");
        AssertEx.Equal(450, rig.Input.Actions.Last(a => a.Kind == "click").X, "Pre-mouse-down recheck must land on updated center X=450");

        // (b) Replaced by 'Delete' during glide before mouse-down -> ZERO click!
        rig.Input.Actions.Clear();
        rig.Input.BeforeMouseDownHook = () =>
        {
            saveBtn.Name = "Delete";
            saveBtn.AutomationId = "btnDelete";
        };
        var replacedClick = await rig.CallMcpToolAsync("desktop_click", new { element_name = "Save", control_type = "Button" });
        AssertEx.True(replacedClick.IsError, "Target mutating into 'Delete' before mouse-down must abort");
        AssertEx.Equal(0, rig.Input.Actions.Count(a => a.Kind == "click"), "Zero clicks allowed when pre-mouse-down recheck detects changed control identity");
    }

    private static async Task OverlayTaskStepProgress_FailedFinalProgress_AndZeroSecretOrClipboardLeakageAsync()
    {
        using var rig = new HeadlessTestRig();
        var tokenBox = new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "Edit", Name = "ApiTokenField", Value = "",
            HasFocus = true, ScreenX = 250, ScreenY = 200, ScreenW = 240, ScreenH = 30, ClickScreenX = 370, ClickScreenY = 215
        };
        var chk = new UiElementInfo
        {
            Id = 2, WindowHandle = 1001, ControlType = "CheckBox", Name = "EnableSync", ToggleState = "unchecked",
            ScreenX = 250, ScreenY = 270, ScreenW = 120, ScreenH = 28, ClickScreenX = 310, ClickScreenY = 284
        };
        rig.Inspection.Elements.Add(tokenBox);
        rig.Inspection.Elements.Add(chk);

        const string TypedSecret = "sk-live-SUPER-SECRET-99887766554433221100";
        const string ClipboardSecret = "CLIP-SECRET-4455-DO-NOT-SHOW";
        const string LaunchArgSecret = "--api-key=ARG-SECRET-1122";

        rig.Input.OnAction = act =>
        {
            if (act.Kind == "click" && act.Y == 284)
                chk.ToggleState = "checked";
            if (act.Kind == "type")
                tokenBox.Value = TypedSecret;
        };

        var loggedEntries = new List<string>();
        rig.Controller.ActionLogged += entry => loggedEntries.Add($"{entry.Category}: {entry.Summary}");

        await rig.CallMcpToolAsync("desktop_start_session", new { task_label = "Configure Sync" });

        // 1. Run 2-step successful batch and check overlay task + step/total + state transitions
        var okBatch = await rig.CallMcpToolAsync("desktop_run_actions", new
        {
            screenshot_after = false,
            steps = new object[]
            {
                new { action = "type", element_name = "ApiTokenField", control_type = "Edit", text = TypedSecret, use_clipboard = false },
                new { action = "ensure_checked", element_name = "EnableSync", control_type = "CheckBox", @checked = true }
            }
        });
        AssertEx.False(okBatch.IsError, $"Expected 2-step batch to succeed: {okBatch.Text}");

        AssertEx.True(rig.Overlay.StatusHistory.Any(s => s.Contains("Configure Sync", StringComparison.Ordinal) && s.Contains("1 of 2", StringComparison.Ordinal)),
            $"Overlay must display task label + '1 of 2' progress. Saw: {string.Join(" | ", rig.Overlay.StatusHistory)}");
        AssertEx.True(rig.Overlay.StatusHistory.Any(s => s.Contains("Verifying 2 of 2", StringComparison.Ordinal)),
            $"Overlay must display 'Verifying 2 of 2' state. Saw: {string.Join(" | ", rig.Overlay.StatusHistory)}");

        // 2. Run 3-step batch that fails at step 2 -> final overlay status must reflect failed progress ('2 of 3')!
        rig.Overlay.StatusHistory.Clear();
        var failBatch = await rig.CallMcpToolAsync("desktop_run_actions", new
        {
            screenshot_after = false,
            steps = new object[]
            {
                new { action = "ensure_checked", element_name = "EnableSync", control_type = "CheckBox", @checked = true },
                new { action = "click", element_name = "NonExistentSubmitButton", control_type = "Button" },
                new { action = "press_keys", keys = "Enter" }
            }
        });
        AssertEx.True(failBatch.IsError, "Expected step 2 to fail");
        string finalStatus = rig.Overlay.StatusHistory.LastOrDefault() ?? string.Empty;
        AssertEx.Contains("2 of 3", finalStatus, $"Final overlay status after failed step 2 must accurately show '2 of 3' failed/stopped progress (got '{finalStatus}')");
        AssertEx.False(finalStatus.Contains("Completed", StringComparison.OrdinalIgnoreCase), "Failed batch must not leave Completed status on overlay");

        // 3. Also exercise standalone clipboard write and launch_app with secret argument
        await rig.CallMcpToolAsync("desktop_clipboard", new { action = "write", text = ClipboardSecret });
        rig.Inspection.Windows.Add(new WindowInfoDto
        {
            Handle = 4242, Title = "Tool Window", ProcessName = "tool", ProcessId = 4242,
            MonitorIndex = 1, IsForeground = true, X = 100, Y = 100, Width = 800, Height = 600
        });
        await rig.CallMcpToolAsync("desktop_launch_app", new { target = "tool.exe", arguments = LaunchArgSecret, move_to_framed_monitor = false });

        // 4. Assert ZERO raw typed text, secrets, clipboard text, or raw launch arguments appear anywhere in overlay or diagnostics!
        var allSurfaces = rig.Overlay.StatusHistory
            .Concat(rig.Overlay.RippleLabels)
            .Concat(rig.Overlay.HighlightLabels)
            .Concat(loggedEntries)
            .ToList();

        foreach (string surface in allSurfaces)
        {
            AssertEx.False(surface.Contains("SUPER-SECRET", StringComparison.OrdinalIgnoreCase),
                $"Leaked raw typed text into overlay/log surface: '{surface}'");
            AssertEx.False(surface.Contains("CLIP-SECRET", StringComparison.OrdinalIgnoreCase),
                $"Leaked clipboard content into overlay/log surface: '{surface}'");
            AssertEx.False(surface.Contains("ARG-SECRET", StringComparison.OrdinalIgnoreCase),
                $"Leaked raw launch argument into overlay/log surface: '{surface}'");
        }
    }

    private static async Task DirectVsDelegatedTurnComparison_AndRuntimePromptAlignmentAsync()
    {
        // 1. Compare deterministic 3-step task on the exact same synthetic fixture:
        //    Path A (Delegated / multi-turn step-by-step): see_screen -> click Tab -> ensure_checked -> click Apply (4 MCP tool turns)
        //    Path B (Direct verified batch): single desktop_run_actions(changes_only: true, include_image: false) (1 MCP tool turn)
        static HeadlessTestRig BuildIdenticalTaskFixture(out UiElementInfo alertsChk, out bool appliedFlag)
        {
            var rig = new HeadlessTestRig();
            var tab = new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "TabItem", Name = "Notifications", IsSelected = false,
                ScreenX = 180, ScreenY = 120, ScreenW = 120, ScreenH = 32, ClickScreenX = 240, ClickScreenY = 136
            };
            var chk = new UiElementInfo
            {
                Id = 2, WindowHandle = 1001, ControlType = "CheckBox", Name = "CriticalAlerts", ToggleState = "unchecked",
                ScreenX = 200, ScreenY = 220, ScreenW = 140, ScreenH = 28, ClickScreenX = 270, ClickScreenY = 234
            };
            var apply = new UiElementInfo
            {
                Id = 3, WindowHandle = 1001, ControlType = "Button", Name = "Apply",
                ScreenX = 420, ScreenY = 500, ScreenW = 90, ScreenH = 34, ClickScreenX = 465, ClickScreenY = 517
            };
            rig.Inspection.Elements.AddRange(new[] { tab, chk, apply });
            alertsChk = chk;
            appliedFlag = false;
            return rig;
        }

        // Multi-turn step-by-step baseline (4 tool calls)
        bool multiApplied = false;
        int multiTurns = 0;
        using (var multiRig = BuildIdenticalTaskFixture(out var multiChk, out _))
        {
            multiRig.Input.OnAction = act =>
            {
                if (act.Kind == "click" && act.Y == 136) multiRig.Inspection.Elements[0].IsSelected = true;
                if (act.Kind == "click" && act.Y == 234) multiChk.ToggleState = "checked";
                if (act.Kind == "click" && act.Y == 517)
                {
                    multiApplied = true;
                    multiRig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Settings saved", 200, 560));
                }
            };

            await multiRig.CallMcpToolAsync("desktop_see_screen", new { include_image = false }); multiTurns++;
            await multiRig.CallMcpToolAsync("desktop_click", new { element_name = "Notifications", control_type = "TabItem" }); multiTurns++;
            await multiRig.CallMcpToolAsync("desktop_click", new { element_name = "CriticalAlerts", control_type = "CheckBox" }); multiTurns++;
            await multiRig.CallMcpToolAsync("desktop_click", new { element_name = "Apply", control_type = "Button", see_after = true, include_image = false }); multiTurns++;
        }

        // Direct verified batch (1 tool call)
        bool directApplied = false;
        int directTurns = 0;
        using (var directRig = BuildIdenticalTaskFixture(out var directChk, out _))
        {
            directRig.Input.OnAction = act =>
            {
                if (act.Kind == "click" && act.Y == 136) directRig.Inspection.Elements[0].IsSelected = true;
                if (act.Kind == "click" && act.Y == 234) directChk.ToggleState = "checked";
                if (act.Kind == "click" && act.Y == 517)
                {
                    directApplied = true;
                    directRig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Settings saved", 200, 560));
                }
            };

            var batchRes = await directRig.CallMcpToolAsync("desktop_run_actions", new
            {
                include_image = false,
                changes_only = true,
                steps = new object[]
                {
                    new { action = "click", element_name = "Notifications", control_type = "TabItem", expect = new { selected = true } },
                    new { action = "ensure_checked", element_name = "CriticalAlerts", control_type = "CheckBox", @checked = true },
                    new { action = "click", element_name = "Apply", control_type = "Button", expect = new { text = "Settings saved" } }
                }
            });
            directTurns++;

            AssertEx.False(batchRes.IsError, $"Direct verified batch must succeed: {batchRes.Text}");
            AssertEx.Contains("Settings saved", batchRes.Text, "Expected verified postcondition");
            AssertEx.Equal("checked", directChk.ToggleState, "Checkbox must be checked");
            AssertEx.True(directApplied && multiApplied, "Both paths must achieve identical verified end state");
            AssertEx.True(directTurns < multiTurns, $"Direct verified batch ({directTurns} turn) must use fewer model turns than step-by-step ({multiTurns} turns)");
        }

        // 2. Runtime prompt alignment across rules/AGENTS.md, agents/deeplink-operator.md, skills/windows-computer-use/SKILL.md, and MCP initialize
        string root = FindRepoRoot();
        string ruleMd = File.ReadAllText(Path.Combine(root, "rules", "AGENTS.md"));
        string agentMd = File.ReadAllText(Path.Combine(root, "agents", "deeplink-operator.md"));
        string skillMd = File.ReadAllText(Path.Combine(root, "skills", "windows-computer-use", "SKILL.md"));

        using var dummyRig = new HeadlessTestRig();
        var initNode = await McpStdioServer.ProcessJsonRpcLineAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-11-25\"}}",
            dummyRig.Transport);
        string mcpInstructions = initNode?["result"]?["instructions"]?.GetValue<string>() ?? string.Empty;

        // Primary agent can execute short unambiguous sequences directly in one verified batch; operator is for exploratory workflows
        AssertEx.Contains("desktop_run_actions", ruleMd, "rules/AGENTS.md must allow direct verified desktop_run_actions batches for short unambiguous sequences");
        AssertEx.Contains("exploratory", ruleMd, "rules/AGENTS.md must reserve deeplink-operator for exploratory multi-turn visual workflows");
        AssertEx.Contains("concurrent", ruleMd, "rules/AGENTS.md must forbid concurrent desktop operators");
        AssertEx.Contains("concurrent", skillMd, "SKILL.md must forbid concurrent desktop operators");
        AssertEx.Contains("recursive", agentMd, "deeplink-operator.md must forbid recursive operator delegation");

        // All prompts aligned on stop codes (ABORTED_BY_ESC, LOCKED_AFTER_ESC, PAUSED_USER_TAKEOVER, OUTCOME_UNKNOWN, READ_ONLY_OBSERVER_MODE)
        foreach (var (docName, content) in new[]
        {
            ("rules/AGENTS.md", ruleMd),
            ("agents/deeplink-operator.md", agentMd),
            ("skills/windows-computer-use/SKILL.md", skillMd),
            ("MCP initialize instructions", mcpInstructions)
        })
        {
            foreach (string requiredCode in new[] { "ABORTED_BY_ESC", "LOCKED_AFTER_ESC", "PAUSED_USER_TAKEOVER", "OUTCOME_UNKNOWN", "READ_ONLY_OBSERVER_MODE" })
            {
                AssertEx.Contains(requiredCode, content, $"{docName} must align on stop/safety code '{requiredCode}'");
            }
        }
    }
}
