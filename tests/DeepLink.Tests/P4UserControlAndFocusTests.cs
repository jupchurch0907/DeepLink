using GeminiDesktop.Automation;
using GeminiDesktop.Models;
using GeminiDesktop.Native;

namespace DeepLink.Tests;

internal static class P4UserControlAndFocusTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return ("P4.1_PhysicalClickAndTypingTakeoverAt0_10_100ms_NoSelfCancel_AndEscPriority",
            PhysicalClickAndTypingTakeoverAt0_10_100ms_NoSelfCancel_AndEscPriorityAsync);
        yield return ("P4.2_SynchronousStopBetweenBatchSteps_AndHostOwnedInputCleanupOnly",
            SynchronousStopBetweenBatchSteps_AndHostOwnedInputCleanupOnlyAsync);
        yield return ("P4.3_TakeoverPersistsAcrossReadsElapsedTimeAndReconnects_UntilSharedUserResume_AndCredentialHandoffBlocksObservation",
            TakeoverPersistsAcrossReadsElapsedTimeAndReconnects_UntilSharedUserResume_AndCredentialHandoffBlocksObservationAsync);
        yield return ("P4.4_LaunchedWindowMatchesIntendedAppIdentity_StolenFocusAndPartialInputBlockSubmission",
            LaunchedWindowMatchesIntendedAppIdentity_StolenFocusAndPartialInputBlockSubmissionAsync);
        yield return ("P4.5_SerializedClipboardPastes_ContentionFallback_AndUserClipboardPreservation",
            SerializedClipboardPastes_ContentionFallback_AndUserClipboardPreservationAsync);
    }

    private static Task PhysicalClickAndTypingTakeoverAt0_10_100ms_NoSelfCancel_AndEscPriorityAsync()
    {
        // 1. Physical click at 0 ms, 10 ms, and 100 ms MUST trigger takeover immediately (jitter filter applies ONLY to movement)
        foreach (long offsetMs in new[] { 0L, 10L, 100L })
        {
            string? reason = null;
            string? syncFlag = null;
            using var mouse = new UserTakeoverMonitor(r => reason = r);
            mouse.ArmForTest(500, 500, armTimeMs: 1000);

            // Injected click & injected 400px move must NEVER self-cancel
            AssertEx.False(mouse.ProcessMouseEvent(Win32.WM_LBUTTONDOWN, 500, 500, Win32.LLMHF_INJECTED, 1000 + offsetMs),
                $"Injected click at +{offsetMs}ms must not self-cancel");
            AssertEx.False(mouse.ProcessMouseEvent(Win32.WM_MOUSEMOVE, 900, 900, Win32.LLMHF_LOWER_IL_INJECTED, 1000 + offsetMs),
                $"Lower-IL injected move at +{offsetMs}ms must not self-cancel");

            // Small 10px physical movement jitter from updated anchor (900,900) must NOT trigger
            AssertEx.False(mouse.ProcessMouseEvent(Win32.WM_MOUSEMOVE, 908, 906, 0, 1000 + offsetMs),
                $"Small 10px jitter at +{offsetMs}ms must not trigger");

            // Physical click at 0ms / 10ms / 100ms MUST trigger immediately!
            bool triggered = mouse.ProcessMouseEvent(Win32.WM_LBUTTONDOWN, 908, 906, 0, 1000 + offsetMs);
            AssertEx.True(triggered, $"Physical click at +{offsetMs}ms after arming must trigger takeover immediately");
            _ = syncFlag;
            _ = reason;
        }

        // 2. Physical keyboard typing signals takeover WITHOUT capturing characters or consuming user keystrokes; ESC keeps priority & consumes
        string? syncStop = null;
        using var kbd = new EscKillSwitch(
            onEscTriggered: () => { },
            onTypingTakeover: _ => { },
            onSyncStopSignal: s => syncStop = s)
        {
            IsArmed = true,
            TypingTakeoverArmed = true,
            TypingTakeoverEnabled = true
        };

        // Injected typing & injected ESC must NOT self-cancel
        var injType = kbd.ProcessKeyEvent(Win32.WM_KEYDOWN, 0x41, Win32.LLKHF_INJECTED);
        AssertEx.True(injType.Signal == null && !injType.Consumed, "Injected typing must be ignored");
        var injEsc = kbd.ProcessKeyEvent(Win32.WM_KEYDOWN, Win32.VK_ESCAPE, Win32.LLKHF_LOWER_IL_INJECTED);
        AssertEx.True(injEsc.Signal == null && !injEsc.Consumed, "Injected ESC must be ignored");

        // Physical typing ('A') signals takeover synchronously without consuming the user's key
        var physType = kbd.ProcessKeyEvent(Win32.WM_KEYDOWN, 0x41, 0);
        AssertEx.Equal("takeover", physType.Signal, "Physical typing must trigger takeover");
        AssertEx.False(physType.Consumed, "Physical typing must NEVER suppress/consume the user's keystroke");
        AssertEx.Equal("takeover", syncStop, "Expected synchronous stop signal on hook thread before ThreadPool");

        // ESC still takes priority even after typing takeover armed state was cleared (while EscArmed was active)
        kbd.IsArmed = true;
        kbd.TypingTakeoverArmed = true;
        var physEsc = kbd.ProcessKeyEvent(Win32.WM_KEYDOWN, Win32.VK_ESCAPE, 0);
        AssertEx.Equal("esc", physEsc.Signal, "Physical ESC must trigger emergency stop");
        AssertEx.True(physEsc.Consumed, "Physical ESC must be consumed");
        AssertEx.Equal("esc", syncStop, "ESC must upgrade synchronous stop signal");

        return Task.CompletedTask;
    }

    private static async Task SynchronousStopBetweenBatchSteps_AndHostOwnedInputCleanupOnlyAsync()
    {
        // 1. Physical takeover between batch steps stops all subsequent writes immediately
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "First",
                ScreenX = 200, ScreenY = 200, ScreenW = 80, ScreenH = 30, ClickScreenX = 240, ClickScreenY = 215
            });
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 2, WindowHandle = 1001, ControlType = "Button", Name = "Second",
                ScreenX = 350, ScreenY = 200, ScreenW = 80, ScreenH = 30, ClickScreenX = 390, ClickScreenY = 215
            });

            rig.Input.OnAction = act =>
            {
                if (act.Kind == "click" && act.X == 240)
                {
                    rig.Hooks.TriggerTakeover("User typed on physical keyboard");
                }
            };

            var batch = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "click", element_name = "First" },
                    new { action = "click", element_name = "Second" }
                }
            });

            AssertEx.True(batch.IsError, $"Takeover between batch steps must abort batch: {batch.Text}");
            AssertEx.Contains("PAUSED_USER_TAKEOVER", batch.Text, "Expected PAUSED_USER_TAKEOVER");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Second step must NOT execute after takeover");
        }

        // 2. Cleanup releases ONLY host-owned keys and mouse buttons (never blind LEFTUP/RIGHTUP/GetAsyncKeyState release!)
        {
            var sent = new List<Win32.INPUT>();
            using var engine = new InputEngine { SmoothCursorGlide = false };
            engine.RawSendInputOverride = inputs =>
            {
                sent.AddRange(inputs);
                return (uint)inputs.Length;
            };

            // When host owns zero held keys/buttons, cleanup must emit ZERO events!
            engine.ReleaseAllStuckInputs();
            AssertEx.Equal(0, sent.Count, "ReleaseAllStuckInputs must emit zero input events when host holds no keys or buttons");

            // Now simulate an interrupted Ctrl+Click so host holds Ctrl (0x11) and LEFTDOWN, then verify ONLY those 2 are released!
            bool stopNow = false;
            engine.IsStopSignaled = () => stopNow;
            engine.RawSendInputOverride = inputs =>
            {
                sent.AddRange(inputs);
                if (inputs.Length == 1 && inputs[0].type == Win32.INPUT_MOUSE &&
                    (inputs[0].U.mi.dwFlags & Win32.MOUSEEVENTF_LEFTDOWN) != 0)
                {
                    stopNow = true; // User took over the instant LEFTDOWN went down!
                }
                return (uint)inputs.Length;
            };

            try
            {
                await engine.ClickAsync(300, 300, "left", 1, new[] { "ctrl" }, CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
            }

            // Confirm LEFTUP and Ctrl KEYUP were released, and ZERO RIGHTUP/MIDDLEUP/Shift/Alt/Win events were emitted!
            AssertEx.True(sent.Any(i => i.type == Win32.INPUT_MOUSE && (i.U.mi.dwFlags & Win32.MOUSEEVENTF_LEFTUP) != 0),
                "Host-owned LEFTDOWN must be released with LEFTUP");
            AssertEx.True(sent.Any(i => i.type == Win32.INPUT_KEYBOARD && i.U.ki.wVk == 0x11 && (i.U.ki.dwFlags & Win32.KEYEVENTF_KEYUP) != 0),
                "Host-owned Ctrl modifier must be released");
            AssertEx.False(sent.Any(i => i.type == Win32.INPUT_MOUSE && (i.U.mi.dwFlags & (Win32.MOUSEEVENTF_RIGHTUP | Win32.MOUSEEVENTF_MIDDLEUP)) != 0),
                "Must NEVER emit RIGHTUP or MIDDLEUP for unheld mouse buttons");

            // And also verify SessionController blocks trailing Enter when TypeTextAsync reports partial SendInput delivery!
            using var rigPartial = new HeadlessTestRig();
            rigPartial.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Edit", Name = "QueryBox", HasFocus = true,
                ScreenX = 300, ScreenY = 200, ScreenW = 200, ScreenH = 30, ClickScreenX = 400, ClickScreenY = 215
            });
            rigPartial.Input.SimulatePartialTypingFailure = true;
            var partialRes = await rigPartial.CallMcpToolAsync("desktop_type", new
            {
                element_name = "QueryBox",
                text = "search term",
                press_enter = true,
                see_after = false
            });
            AssertEx.True(partialRes.IsError, "Partial typing delivery must fail honestly");
            AssertEx.Contains("PARTIAL_INPUT_UNCERTAIN", partialRes.Text, "Expected PARTIAL_INPUT_UNCERTAIN");
            AssertEx.False(rigPartial.Input.Actions.Any(a => a.Kind == "keys" && a.Text == "Enter"),
                "Trailing Enter MUST NOT be sent after partial input delivery");
        }
    }

    private static async Task TakeoverPersistsAcrossReadsElapsedTimeAndReconnects_UntilSharedUserResume_AndCredentialHandoffBlocksObservationAsync()
    {
        using var rig = new HeadlessTestRig();
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Save",
            ScreenX = 300, ScreenY = 300, ScreenW = 90, ScreenH = 32, ClickScreenX = 345, ClickScreenY = 316
        });

        // Start session & issue an element_id before takeover
        var uiBefore = await rig.CallMcpToolAsync("desktop_read_ui", new { });
        AssertEx.False(uiBefore.IsError, "Initial read_ui should succeed");

        // Trigger physical takeover!
        rig.Hooks.TriggerTakeover("User clicked physical mouse");
        AssertEx.Equal(SessionState.PausedForUser, rig.Controller.State, "Expected PausedForUser on takeover");

        // Perform a read, then advance 5000ms (> old 4000ms cooldown!), then attempt a write: MUST STILL FAIL!
        _ = await rig.CallMcpToolAsync("desktop_read_ui", new { });
        rig.Clock.Advance(5000);

        var writeAfterReadAnd5s = await rig.CallMcpToolAsync("desktop_click", new { element_name = "Save", see_after = false });
        AssertEx.True(writeAfterReadAnd5s.IsError, $"Read followed by write after 5s MUST NOT resume control: {writeAfterReadAnd5s.Text}");
        AssertEx.Contains("PAUSED_USER_TAKEOVER", writeAfterReadAnd5s.Text, "Expected PAUSED_USER_TAKEOVER after 5s");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Zero clicks allowed while takeover is latched");

        // Disconnect client & reconnect as new client -> takeover MUST STILL persist!
        await rig.Transport.DisconnectAsync();
        var reconnectedClient = rig.CreateClientTransport("client-reconnected");
        var startAfterReconnect = await HeadlessTestRig.CallMcpToolWithTransportAsync(reconnectedClient, "desktop_start_session", new { });
        AssertEx.True(startAfterReconnect.IsError, "Client reconnect + start_session must NOT clear user takeover");
        AssertEx.Contains("PAUSED_USER_TAKEOVER", startAfterReconnect.Text, "Expected PAUSED_USER_TAKEOVER on reconnect");

        // Explicit user resume via shared ResumeUserControl handler clears takeover with FRESH state
        rig.Controller.ResumeUserControl("Tray / Control Panel shared resume");
        AssertEx.Equal(SessionState.Idle, rig.Controller.State, "Expected Idle after explicit user resume");

        // Old element_id [1] from before takeover must be invalid/stale after resume, while semantic click succeeds
        var staleClick = await HeadlessTestRig.CallMcpToolWithTransportAsync(reconnectedClient, "desktop_click", new { element_id = 1, see_after = false });
        AssertEx.True(staleClick.IsError, "Prior element_id must be discarded on resume");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Zero dispatch on discarded pre-takeover element_id");

        var freshClick = await HeadlessTestRig.CallMcpToolWithTransportAsync(reconnectedClient, "desktop_click", new { element_name = "Save", see_after = false });
        AssertEx.False(freshClick.IsError, $"Semantic click after explicit user resume should succeed: {freshClick.Text}");
        AssertEx.Equal(1, rig.Input.Actions.Count, "Expected 1 click after user resume");

        // Credential handoff (desktop_pause_for_user) is separate and MUST prevent background observation during it!
        var pauseHandoff = await HeadlessTestRig.CallMcpToolWithTransportAsync(reconnectedClient, "desktop_pause_for_user", new { reason = "Enter MFA code" });
        AssertEx.False(pauseHandoff.IsError, "desktop_pause_for_user should succeed");

        var spySee = await HeadlessTestRig.CallMcpToolWithTransportAsync(reconnectedClient, "desktop_see_screen", new { include_image = false });
        AssertEx.True(spySee.IsError, $"Background screen observation must be blocked during credential handoff: {spySee.Text}");

        var spyClip = await HeadlessTestRig.CallMcpToolWithTransportAsync(reconnectedClient, "desktop_clipboard", new { action = "read" });
        AssertEx.True(spyClip.IsError, $"Background clipboard observation must be blocked during credential handoff: {spyClip.Text}");
    }

    private static async Task LaunchedWindowMatchesIntendedAppIdentity_StolenFocusAndPartialInputBlockSubmissionAsync()
    {
        // 1. Launched window must match intended app identity — unrelated new window is insufficient!
        {
            using var rig = new HeadlessTestRig();
            rig.Input.NextLaunchPid = 8888;
            rig.Input.OnAction = act =>
            {
                if (act.Kind == "launch")
                {
                    // An UNRELATED popup window opens instead of notepad!
                    rig.Inspection.Windows.Add(new WindowInfoDto
                    {
                        Handle = 5050,
                        Title = "Incoming Chat Toast",
                        ProcessName = "messenger",
                        ProcessId = 9999,
                        MonitorIndex = 1,
                        IsForeground = false,
                        X = 100, Y = 100, Width = 400, Height = 200
                    });
                }
            };

            var badLaunch = await rig.CallMcpToolAsync("desktop_launch_app", new { target = "notepad.exe" });
            AssertEx.True(badLaunch.IsError, $"Launch must NOT treat an unrelated new window as notepad.exe: {badLaunch.Text}");
            AssertEx.False(rig.Inspection.Windows.First(w => w.Handle == 5050).IsForeground, "Unrelated popup must NOT be focused");
        }

        // 2. Stolen focus before typing/clearing/Enter MUST abort without typing or submitting Enter!
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Edit", Name = "Username", HasFocus = false,
                ScreenX = 300, ScreenY = 200, ScreenW = 200, ScreenH = 30, ClickScreenX = 400, ClickScreenY = 215
            });

            // When DeepLink clicks Username to focus it, a popup window steals foreground focus!
            rig.Input.OnAction = act =>
            {
                if (act.Kind == "click")
                {
                    foreach (var w in rig.Inspection.Windows) w.IsForeground = false;
                    rig.Inspection.Windows.Add(new WindowInfoDto
                    {
                        Handle = 9009, Title = "System Update Prompt", ProcessName = "updater",
                        ProcessId = 333, MonitorIndex = 1, IsForeground = true,
                        X = 250, Y = 150, Width = 500, Height = 300
                    });
                }
            };

            var stolenType = await rig.CallMcpToolAsync("desktop_type", new
            {
                element_name = "Username",
                text = "alice",
                clear_first = true,
                press_enter = true,
                see_after = false
            });

            AssertEx.True(stolenType.IsError, $"Stolen focus must abort desktop_type: {stolenType.Text}");
            AssertEx.False(rig.Input.Actions.Any(a => a.Kind == "type" || a.Kind == "keys"),
                "Zero clear/type/Enter keystrokes may be sent after focus is stolen");
        }

        // 3. Partial SendInput delivery must be treated as uncertain and block trailing Enter!
        {
            using var engine = new InputEngine { SmoothCursorGlide = false };
            engine.RawSendInputOverride = inputs => (uint)Math.Max(0, inputs.Length - 1); // Always partial!

            bool threwPartial = false;
            try
            {
                await engine.TypeTextAsync("hello", CancellationToken.None);
            }
            catch (InputDeliveryException ex)
            {
                threwPartial = ex.Message.Contains("PARTIAL_INPUT", StringComparison.OrdinalIgnoreCase);
            }
            AssertEx.True(threwPartial, "InputEngine must throw InputDeliveryException(PARTIAL_INPUT_UNCERTAIN) when SendInput returns < expected");
        }
    }

    private static async Task SerializedClipboardPastes_ContentionFallback_AndUserClipboardPreservationAsync()
    {
        using var rig = new HeadlessTestRig();
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "Edit", Name = "Notes", HasFocus = true,
            ScreenX = 300, ScreenY = 200, ScreenW = 400, ScreenH = 120, ClickScreenX = 500, ClickScreenY = 260
        });

        string longText1 = new string('A', 75);
        string longText2 = new string('B', 75);

        // 1. Non-text user clipboard (e.g. copied image/files) cannot be preserved via plain text -> MUST fall back to direct typing without touching clipboard!
        rig.Input.ClipboardText = "image-placeholder";
        rig.Input.ClipboardHasNonTextObject = true;

        var nonTextPaste = await rig.CallMcpToolAsync("desktop_type", new
        {
            element_name = "Notes",
            text = longText1,
            see_after = false
        });
        AssertEx.False(nonTextPaste.IsError, $"Should fall back cleanly to direct typing when non-text clipboard cannot be preserved: {nonTextPaste.Text}");
        AssertEx.Equal("image-placeholder", rig.Input.ClipboardText, "Non-text user clipboard must remain completely untouched");
        AssertEx.False(rig.Input.Actions.Any(a => a.Kind == "keys" && a.Text == "Ctrl+V"), "Must NOT send Ctrl+V when clipboard was skipped");
        AssertEx.True(rig.Input.Actions.Any(a => a.Kind == "type" && a.Text == longText1), "Expected direct TypeTextAsync fallback");

        // 2. Clipboard write contention -> MUST NOT send Ctrl+V (which would paste stale user clipboard!) -> falls back to direct typing!
        rig.Input.Actions.Clear();
        rig.Input.ClipboardHasNonTextObject = false;
        rig.Input.ClipboardText = "UserStaleSecret";
        rig.Input.SimulateClipboardWriteFailure = true;

        var contendedPaste = await rig.CallMcpToolAsync("desktop_type", new
        {
            element_name = "Notes",
            text = longText1,
            see_after = false
        });
        AssertEx.False(contendedPaste.IsError, $"Clipboard write contention should fall back to direct typing: {contendedPaste.Text}");
        AssertEx.False(rig.Input.Actions.Any(a => a.Kind == "keys" && a.Text == "Ctrl+V"), "NEVER press Ctrl+V when clipboard write failed");
        AssertEx.Equal("UserStaleSecret", rig.Input.ClipboardText, "User clipboard must remain intact");

        // 3. Two rapid consecutive pastes preserve original user clipboard (no fire-and-forget restore clobber!)
        rig.Input.Actions.Clear();
        rig.Input.SimulateClipboardWriteFailure = false;
        rig.Input.ClipboardText = "UserOriginalText";

        var p1 = await rig.CallMcpToolAsync("desktop_type", new { element_name = "Notes", text = longText1, use_clipboard = true, see_after = false });
        var p2 = await rig.CallMcpToolAsync("desktop_type", new { element_name = "Notes", text = longText2, use_clipboard = true, see_after = false });
        AssertEx.False(p1.IsError || p2.IsError, "Two rapid pastes should both succeed");
        AssertEx.Equal("UserOriginalText", rig.Input.ClipboardText, "Original user clipboard must be preserved across rapid pastes");

        // 4. User changes clipboard before restore -> restore must NOT overwrite user's newly copied text!
        rig.Input.Actions.Clear();
        rig.Input.ClipboardText = "BeforePaste";
        rig.Input.OnAfterClipboardPasteKeystroke = () =>
        {
            rig.Input.ClipboardText = "BrandNewUserCopy";
        };

        var p3 = await rig.CallMcpToolAsync("desktop_type", new { element_name = "Notes", text = longText1, use_clipboard = true, see_after = false });
        AssertEx.False(p3.IsError, "Paste should succeed when user subsequently copies new content");
        AssertEx.Equal("BrandNewUserCopy", rig.Input.ClipboardText, "Restore must NOT overwrite user clipboard change made after paste");
    }
}
