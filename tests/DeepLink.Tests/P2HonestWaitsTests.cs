using System.Text.Json.Nodes;
using GeminiDesktop.Models;

namespace DeepLink.Tests;

internal static class P2HonestWaitsTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return ("P2.1_SavedFailsAgainstUnsavedAndNotSaved_AcrossUiaOcrAndWindowTitle", SavedFailsAgainstUnsavedAndNotSaved_AcrossUiaOcrAndWindowTitleAsync);
        yield return ("P2.2_SyntheticVisualChangeAt1s_And7500ms_SucceedsAcrossProfilesAndBackends", SyntheticVisualChangeAt1s_And7500ms_SucceedsAcrossProfilesAndBackendsAsync);
        yield return ("P2.3_NoVisualChangeFailsAtExactDeadline_BothSeeAfter_AllProfiles_BothBackends", NoVisualChangeFailsAtExactDeadline_BothSeeAfter_AllProfiles_BothBackendsAsync);
        yield return ("P2.4_CombinedWindowElementTextAndVisualConstraints_RequireUnifiedSatisfaction", CombinedWindowElementTextAndVisualConstraints_RequireUnifiedSatisfactionAsync);
        yield return ("P2.5_BatchPreActionSamplingCatchesFastChange_AndFailedBatchWaitBlocksSubsequentAction", BatchPreActionSamplingCatchesFastChange_AndFailedBatchWaitBlocksSubsequentActionAsync);
    }

    private static bool HasImageContent(JsonNode rawRpcResponse)
    {
        if (rawRpcResponse["result"]?["content"] is not JsonArray arr)
            return false;

        foreach (var item in arr)
        {
            if (item?["type"]?.GetValue<string>() == "image" &&
                !string.IsNullOrEmpty(item["data"]?.GetValue<string>()))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task SavedFailsAgainstUnsavedAndNotSaved_AcrossUiaOcrAndWindowTitleAsync()
    {
        // 1. "Unsaved" must never satisfy waiting for "Saved" (UIA name/value, OCR text, or window title)
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.Windows[0].Title = "Unsaved - Document Editor";
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Text", Name = "Unsaved", Value = "Unsaved",
                ScreenX = 200, ScreenY = 180, ScreenW = 90, ScreenH = 24, ClickScreenX = 245, ClickScreenY = 192
            });
            rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Unsaved", 200, 180));

            long t0 = rig.Clock.ElapsedMs;
            var rEl = await rig.CallMcpToolAsync("desktop_wait_for", new { element_name = "Saved", timeout_ms = 600, see_after = false });
            AssertEx.True(rEl.IsError, $"UIA wait_for('Saved') must fail against 'Unsaved': {rEl.Text}");
            AssertEx.Contains("WAIT_TIMEOUT", rEl.Text, "Expected WAIT_TIMEOUT for UIA 'Unsaved'");
            AssertEx.Equal(600L, rig.Clock.ElapsedMs - t0, "Expected exact 600ms monotonic budget for UIA 'Unsaved'");

            long t1 = rig.Clock.ElapsedMs;
            var rTxt = await rig.CallMcpToolAsync("desktop_wait_for", new { text = "Saved", timeout_ms = 600, see_after = false });
            AssertEx.True(rTxt.IsError, $"OCR wait_for('Saved') must fail against 'Unsaved': {rTxt.Text}");
            AssertEx.Contains("WAIT_TIMEOUT", rTxt.Text, "Expected WAIT_TIMEOUT for OCR 'Unsaved'");
            AssertEx.Equal(600L, rig.Clock.ElapsedMs - t1, "Expected exact 600ms monotonic budget for OCR 'Unsaved'");

            long t2 = rig.Clock.ElapsedMs;
            var rWin = await rig.CallMcpToolAsync("desktop_wait_for", new { window_title = "Saved", timeout_ms = 600, see_after = false });
            AssertEx.True(rWin.IsError, $"Window wait_for('Saved') must fail against 'Unsaved - Document Editor': {rWin.Text}");
            AssertEx.Contains("WAIT_TIMEOUT", rWin.Text, "Expected WAIT_TIMEOUT for Window 'Unsaved'");
            AssertEx.Equal(600L, rig.Clock.ElapsedMs - t2, "Expected exact 600ms monotonic budget for Window 'Unsaved'");
        }

        // 2. "Not saved" must never satisfy waiting for "Saved" (including when see_after = true!)
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.Windows[0].Title = "Report.xlsx - Not saved";
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Text", Name = "Status", Value = "Not saved",
                ScreenX = 200, ScreenY = 180, ScreenW = 110, ScreenH = 24, ClickScreenX = 255, ClickScreenY = 192
            });
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 2, WindowHandle = 1001, ControlType = "Text", Name = "Not saved",
                ScreenX = 200, ScreenY = 220, ScreenW = 110, ScreenH = 24, ClickScreenX = 255, ClickScreenY = 232
            });
            rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Not saved", 200, 220));

            long t0 = rig.Clock.ElapsedMs;
            var rEl = await rig.CallMcpToolAsync("desktop_wait_for", new { element_name = "Saved", timeout_ms = 600, see_after = true });
            AssertEx.True(rEl.IsError, $"UIA wait_for('Saved', see_after=true) must return isError=true against 'Not saved': {rEl.Text}");
            AssertEx.Contains("WAIT_TIMEOUT", rEl.Text, "Expected WAIT_TIMEOUT in Error text when see_after=true");
            AssertEx.True(HasImageContent(rEl.Raw), "Expected recovery image attached on see_after=true failure");
            AssertEx.Equal(600L, rig.Clock.ElapsedMs - t0, "Expected exact 600ms monotonic budget for UIA 'Not saved'");

            long t1 = rig.Clock.ElapsedMs;
            var rTxt = await rig.CallMcpToolAsync("desktop_wait_for", new { text = "Saved", timeout_ms = 600, see_after = true });
            AssertEx.True(rTxt.IsError, $"OCR wait_for('Saved', see_after=true) must return isError=true against 'Not saved': {rTxt.Text}");
            AssertEx.Contains("WAIT_TIMEOUT", rTxt.Text, "Expected WAIT_TIMEOUT for OCR 'Not saved'");
            AssertEx.True(HasImageContent(rTxt.Raw), "Expected recovery image attached on OCR see_after=true failure");
            AssertEx.Equal(600L, rig.Clock.ElapsedMs - t1, "Expected exact 600ms monotonic budget for OCR 'Not saved'");

            long t2 = rig.Clock.ElapsedMs;
            var rWin = await rig.CallMcpToolAsync("desktop_wait_for", new { window_title = "Saved", timeout_ms = 600, see_after = false });
            AssertEx.True(rWin.IsError, $"Window wait_for('Saved') must fail against 'Report.xlsx - Not saved': {rWin.Text}");
            AssertEx.Contains("WAIT_TIMEOUT", rWin.Text, "Expected WAIT_TIMEOUT for Window 'Not saved'");
            AssertEx.Equal(600L, rig.Clock.ElapsedMs - t2, "Expected exact 600ms monotonic budget for Window 'Not saved'");

            // 3. Positive control: transitioning from "Not saved" to "Saved" at +800ms succeeds within 2500ms
            long t3 = rig.Clock.ElapsedMs;
            rig.Clock.ScheduleAt(t3 + 800, () =>
            {
                rig.Inspection.OcrLines.Clear();
                rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Saved", 200, 220));
            });

            var rOk = await rig.CallMcpToolAsync("desktop_wait_for", new { text = "Saved", timeout_ms = 2500, see_after = true });
            AssertEx.False(rOk.IsError, $"Expected wait_for('Saved') to succeed once state becomes 'Saved': {rOk.Text}");
            long elapsedOk = rig.Clock.ElapsedMs - t3;
            AssertEx.True(elapsedOk >= 800 && elapsedOk < 1200, $"Expected completion shortly after 800ms, got {elapsedOk}ms");
        }
    }

    private static async Task SyntheticVisualChangeAt1s_And7500ms_SucceedsAcrossProfilesAndBackendsAsync()
    {
        var profiles = new[] { SpeedProfile.Balanced, SpeedProfile.Turbo, SpeedProfile.Hyper };
        var backends = new[] { "DXGI", "GDI" };

        foreach (var profile in profiles)
        {
            foreach (var backend in backends)
            {
                using var rig = new HeadlessTestRig();
                rig.Controller.SpeedProfile = profile;
                rig.Inspection.CaptureBackendName = backend;

                // Change at 1000ms with 5000ms deadline (survives old 175/280/400ms short-settle cutoffs!)
                long start = rig.Clock.ElapsedMs;
                rig.Clock.ScheduleAt(start + 1000, () => rig.Inspection.VisualRevision++);

                var res = await rig.CallMcpToolAsync("desktop_wait_for", new
                {
                    visual_change = true,
                    timeout_ms = 5000,
                    see_after = false
                });

                long elapsed = rig.Clock.ElapsedMs - start;
                AssertEx.False(res.IsError, $"[{profile}/{backend}] 1s synthetic change must succeed within 5s deadline: {res.Text}");
                AssertEx.True(elapsed >= 1000 && elapsed < 1600,
                    $"[{profile}/{backend}] Expected wait to complete after 1000ms change + quiet settle (<1600ms), got {elapsed}ms");
            }
        }

        // Also verify survival past the settling helper's 6-second ceiling (change at 7500ms with 10000ms deadline)
        foreach (var backend in backends)
        {
            using var rig = new HeadlessTestRig();
            rig.Controller.SpeedProfile = SpeedProfile.Turbo;
            rig.Inspection.CaptureBackendName = backend;

            long start = rig.Clock.ElapsedMs;
            rig.Clock.ScheduleAt(start + 7500, () => rig.Inspection.VisualRevision++);

            var res = await rig.CallMcpToolAsync("desktop_wait_for", new
            {
                visual_change = true,
                timeout_ms = 10000,
                see_after = true
            });

            long elapsed = rig.Clock.ElapsedMs - start;
            AssertEx.False(res.IsError, $"[{backend}] 7.5s synthetic change must survive 6s settle ceiling with 10s deadline: {res.Text}");
            AssertEx.True(elapsed >= 7500 && elapsed < 8200, $"[{backend}] Expected completion around 7500..8200ms, got {elapsed}ms");
            AssertEx.True(HasImageContent(res.Raw), $"[{backend}] Expected see_after image on success");
        }
    }

    private static async Task NoVisualChangeFailsAtExactDeadline_BothSeeAfter_AllProfiles_BothBackendsAsync()
    {
        var profiles = new[] { SpeedProfile.Balanced, SpeedProfile.Turbo, SpeedProfile.Hyper };
        var backends = new[] { "DXGI", "GDI" };
        var seeAfterValues = new[] { false, true };

        foreach (var profile in profiles)
        {
            foreach (var backend in backends)
            {
                foreach (bool seeAfter in seeAfterValues)
                {
                    using var rig = new HeadlessTestRig();
                    rig.Controller.SpeedProfile = profile;
                    rig.Inspection.CaptureBackendName = backend;

                    long start = rig.Clock.ElapsedMs;
                    var res = await rig.CallMcpToolAsync("desktop_wait_for", new
                    {
                        visual_change = true,
                        timeout_ms = 5000,
                        see_after = seeAfter
                    });

                    long elapsed = rig.Clock.ElapsedMs - start;
                    string tag = $"[{profile}/{backend}/see_after={seeAfter}]";
                    AssertEx.True(res.IsError, $"{tag} No change must return MCP isError=true: {res.Text}");
                    AssertEx.Contains("WAIT_TIMEOUT", res.Text, $"{tag} Expected WAIT_TIMEOUT failure code in MCP text");
                    AssertEx.Equal(5000L, elapsed, $"{tag} Expected failure at exact 5000ms monotonic deadline");

                    if (seeAfter)
                    {
                        AssertEx.True(HasImageContent(res.Raw), $"{tag} Expected recovery image attached when see_after=true");
                        AssertEx.Contains("Monitor:", res.Text, $"{tag} Expected screen recovery metadata appended to Error");
                    }
                    else
                    {
                        AssertEx.False(HasImageContent(res.Raw), $"{tag} Expected no image when see_after=false");
                    }
                }
            }
        }
    }

    private static async Task CombinedWindowElementTextAndVisualConstraints_RequireUnifiedSatisfactionAsync()
    {
        // A. Pixels changing alone must NOT satisfy a wait that also requires app-specific text="Saved"
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Unsaved", 240, 200));
            rig.Clock.ScheduleAt(400, () => rig.Inspection.VisualRevision++);

            long start = rig.Clock.ElapsedMs;
            var res = await rig.CallMcpToolAsync("desktop_wait_for", new
            {
                visual_change = true,
                text = "Saved",
                timeout_ms = 1200,
                see_after = false
            });

            AssertEx.True(res.IsError, $"Pixel change alone must not satisfy visual_change+text='Saved': {res.Text}");
            AssertEx.Contains("WAIT_TIMEOUT", res.Text, "Expected WAIT_TIMEOUT when text remained 'Unsaved'");
            AssertEx.Equal(1200L, rig.Clock.ElapsedMs - start, "Expected unified 1200ms monotonic budget");
        }

        // B. Window, element, and text constraints must hold on the SAME target window, not scattered across unrelated windows
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.Windows.Clear();
            rig.Inspection.Windows.Add(new WindowInfoDto
            {
                Handle = 1001, Title = "Background Build Log", ProcessName = "logger", ProcessId = 111,
                MonitorIndex = 1, IsForeground = false, X = 40, Y = 40, Width = 550, Height = 800, ZOrder = 1
            });
            rig.Inspection.Windows.Add(new WindowInfoDto
            {
                Handle = 1002, Title = "Invoice Editor", ProcessName = "editor", ProcessId = 222,
                MonitorIndex = 1, IsForeground = true, X = 650, Y = 40, Width = 700, Height = 800, ZOrder = 0
            });

            // "Saved" exists in Background Build Log (handle 1001), while Invoice Editor (handle 1002) still says "Unsaved"!
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Text", Name = "Saved",
                ScreenX = 120, ScreenY = 150, ScreenW = 80, ScreenH = 24, ClickScreenX = 160, ClickScreenY = 162
            });
            rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Saved", 120, 190));

            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 2, WindowHandle = 1002, ControlType = "Text", Name = "Unsaved",
                ScreenX = 760, ScreenY = 150, ScreenW = 90, ScreenH = 24, ClickScreenX = 805, ClickScreenY = 162
            });
            rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Unsaved", 760, 190));

            long start = rig.Clock.ElapsedMs;
            var failCrossWin = await rig.CallMcpToolAsync("desktop_wait_for", new
            {
                window_title = "Invoice Editor",
                element_name = "Saved",
                text = "Saved",
                timeout_ms = 800,
                see_after = false
            });

            AssertEx.True(failCrossWin.IsError, $"Element/text in another window must not satisfy window_title='Invoice Editor': {failCrossWin.Text}");
            AssertEx.Contains("WAIT_TIMEOUT", failCrossWin.Text, "Expected WAIT_TIMEOUT on cross-window mismatch");
            AssertEx.Equal(800L, rig.Clock.ElapsedMs - start, "Expected unified 800ms budget");

            // Now schedule visual change at +400ms AND Invoice Editor updating to "Saved" at +1300ms within one 4000ms budget
            long start2 = rig.Clock.ElapsedMs;
            rig.Clock.ScheduleAt(start2 + 400, () => rig.Inspection.VisualRevision++);
            rig.Clock.ScheduleAt(start2 + 1300, () =>
            {
                rig.Inspection.Elements[1].Name = "Saved";
                rig.Inspection.OcrLines[1] = FakeDesktopInspectionProvider.MakeOcrLine("Saved", 760, 190);
            });

            var okUnified = await rig.CallMcpToolAsync("desktop_wait_for", new
            {
                window_title = "Invoice Editor",
                element_name = "Saved",
                text = "Saved",
                visual_change = true,
                timeout_ms = 4000,
                see_after = false
            });

            long elapsed2 = rig.Clock.ElapsedMs - start2;
            AssertEx.False(okUnified.IsError, $"Combined constraints on same window should succeed once all hold: {okUnified.Text}");
            AssertEx.True(elapsed2 >= 1300 && elapsed2 < 1800, $"Expected completion shortly after 1300ms, got {elapsed2}ms");
        }
    }

    private static async Task BatchPreActionSamplingCatchesFastChange_AndFailedBatchWaitBlocksSubsequentActionAsync()
    {
        using var rig = new HeadlessTestRig();
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Save",
            ScreenX = 300, ScreenY = 260, ScreenW = 90, ScreenH = 32, ClickScreenX = 345, ClickScreenY = 276
        });
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 2, WindowHandle = 1001, ControlType = "Button", Name = "Close",
            ScreenX = 430, ScreenY = 260, ScreenW = 90, ScreenH = 32, ClickScreenX = 475, ClickScreenY = 276
        });
        rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Unsaved", 300, 210));

        // 1. Fast synchronous visual change occurs DURING Step 1 click dispatch (before Step 2 wait_for begins)
        rig.Input.OnAction = act =>
        {
            if (act.Kind == "click" && act.X == 345)
                rig.Inspection.VisualRevision++;
        };

        long t0 = rig.Clock.ElapsedMs;
        var fastBatch = await rig.CallMcpToolAsync("desktop_run_actions", new
        {
            screenshot_after = false,
            steps = new object[]
            {
                new { action = "click", element_name = "Save" },
                new { action = "wait_for", visual_change = true, timeout_ms = 2000 },
                new { action = "click", element_name = "Close" }
            }
        });

        AssertEx.False(fastBatch.IsError, $"Batch pre-action baseline must observe synchronous visual change from Step 1: {fastBatch.Text}");
        AssertEx.Equal(2, rig.Input.Actions.Count, "Expected both Save and Close clicks to execute");
        AssertEx.True(rig.Clock.ElapsedMs - t0 < 500, $"Expected fast settle (<500ms) instead of 2000ms timeout, got {rig.Clock.ElapsedMs - t0}ms");

        // 2. Standalone visual wait starts from its OWN baseline (does not reuse stale pre-click baseline)
        long t1 = rig.Clock.ElapsedMs;
        var standaloneWait = await rig.CallMcpToolAsync("desktop_wait_for", new
        {
            visual_change = true,
            timeout_ms = 1000,
            see_after = false
        });
        AssertEx.True(standaloneWait.IsError, "Standalone visual wait with no new change must time out from its own baseline");
        AssertEx.Equal(1000L, rig.Clock.ElapsedMs - t1, "Standalone visual wait must honor its 1000ms budget");

        // 3. Failed batch wait MUST block the next action and surface WAIT_TIMEOUT + recovery capture
        rig.Input.Actions.Clear();
        rig.Input.OnAction = null;

        var failedBatch = await rig.CallMcpToolAsync("desktop_run_actions", new
        {
            screenshot_after = true,
            steps = new object[]
            {
                new { action = "click", element_name = "Save" },
                new { action = "wait_for", text = "Saved", timeout_ms = 700 },
                new { action = "click", element_name = "Close" }
            }
        });

        AssertEx.True(failedBatch.IsError, $"Failed batch wait_for must return MCP isError=true: {failedBatch.Text}");
        AssertEx.Contains("Batch stopped at step 2 (wait_for)", failedBatch.Text, "Expected failed step 2 identification");
        AssertEx.Contains("WAIT_TIMEOUT", failedBatch.Text, "Expected WAIT_TIMEOUT code");
        AssertEx.True(HasImageContent(failedBatch.Raw), "Expected recovery image attached on batch failure");
        AssertEx.Equal(1, rig.Input.Actions.Count, "Step 3 ('Close') MUST be blocked when Step 2 wait_for fails");
        AssertEx.Equal(345, rig.Input.Actions[0].X, "Only Step 1 ('Save') should have executed");
    }
}
