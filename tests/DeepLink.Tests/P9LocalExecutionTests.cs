using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeminiDesktop.Automation;
using GeminiDesktop.Host;
using GeminiDesktop.Mcp;
using GeminiDesktop.Models;
using GeminiDesktop.Native;

namespace DeepLink.Tests;

internal static class P9LocalExecutionTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return ("P9.1_CompactUiOnlyBatch", Compact);
        yield return ("P9.2_RowMustSurviveVerification", RowIdentity);
        yield return ("P9.3_Stage1_SameNameReplacement_MovedControlBeforeInput_UnrelatedWindow_AndCredentialReconnect",
            Stage1_SameNameReplacement_MovedControlBeforeInput_UnrelatedWindow_AndCredentialReconnectAsync);
        yield return ("P9.4_Stage2_AnnotatedCompactIdClick_RecoveryCropTransformAndStale_OcrConflict_AndDuplicateRowDiff",
            Stage2_AnnotatedCompactIdClick_RecoveryCropTransformAndStale_OcrConflict_AndDuplicateRowDiffAsync);
        yield return ("P9.5_Stage3_DirtyRectBrokerAllPaths_SameThreadHooks_PredictionHitVsDisabled_StaleReject_NoWastedSpeculation_AndCleanUnsubscribe",
            Stage3_DirtyRectBrokerAllPaths_SameThreadHooks_PredictionHitVsDisabled_StaleReject_NoWastedSpeculation_AndCleanUnsubscribeAsync);
        yield return ("P9.6_Stage4_PromptToolDefaultsAndBatchExampleAlignment",
            Stage4_PromptToolDefaultsAndBatchExampleAlignmentAsync);
        yield return ("P9.7_IsolatedPipeTimeout_AndLostConnection_NeverDispatchLaterStep_WithValidSuccessCase",
            IsolatedPipeTimeout_AndLostConnection_NeverDispatchLaterStep_WithValidSuccessCaseAsync);
        yield return ("P9.8_TypingAfterFocusChange_CoveringPopup_AndField40pxLower_StopAfterOneClick_WithValidSuccessCase",
            TypingAfterFocusChange_CoveringPopup_AndField40pxLower_StopAfterOneClick_WithValidSuccessCaseAsync);
        yield return ("P9.9_ReplacementCheckbox_IdenticalAutomationId_AndAbsentIds_BlockEnter_WithStableControlPositiveCase",
            ReplacementCheckbox_IdenticalAutomationId_AndAbsentIds_BlockEnter_WithStableControlPositiveCaseAsync);
        yield return ("P9.10_OcrFailureAfterSuccessfulDxgiCapture_BlocksTextAbsent_WithCompleteOcrPositiveCase",
            OcrFailureAfterSuccessfulDxgiCapture_BlocksTextAbsent_WithCompleteOcrPositiveCaseAsync);
        yield return ("P9.11_ClipboardReplacedDuringDelay_AndRejectedKeyUpRetry_WithValidPositiveCases",
            ClipboardReplacedDuringDelay_AndRejectedKeyUpRetry_WithValidPositiveCasesAsync);
        yield return ("P9.12_StandaloneTypeExpect_EmptyClickTargetPreflight_AndSemanticWaitDeadline_WithValidPositiveCases",
            StandaloneTypeExpect_EmptyClickTargetPreflight_AndSemanticWaitDeadline_WithValidPositiveCasesAsync);
        yield return ("P9.13_DropDuringLookup", DropDuringLookup);
        yield return ("P9.14_ReusedIdWithoutRuntimeId", ReusedIdWithoutRuntimeId);
        yield return ("P9.15_AnchoredStableControlWithoutRuntimeId_VerifiesAndContinues",
            AnchoredStableControlWithoutRuntimeId_VerifiesAndContinuesAsync);
        foreach (string mode in new[] { "stable", "self", "implicit", "expect-self", "late" })
            yield return ($"P9.16_{mode}", () => VerifyIndependentEvidence(mode));
        yield return ("P9.17_OcrSelfLabelExcluded_SeparateSameTextLabelAllowed_AndUnrelatedWindowDoesNotVerifyCheckbox",
            OcrSelfLabelExcluded_SeparateSameTextLabelAllowed_AndUnrelatedWindowDoesNotVerifyCheckboxAsync);
        yield return ("P9.18_DenseRowAnchor42px_ResolvesUniqueRow_AndRejectsSameRowDuplicates",
            DenseRowAnchor42px_ResolvesUniqueRow_AndRejectsSameRowDuplicatesAsync);
    }

    static UiElementInfo Box(int id, int y, string state) => new()
    {
        Id = id, WindowHandle = 1001, ControlType = "CheckBox",
        Name = "Alerts", ToggleState = state,
        ScreenX = 420, ScreenY = y, ScreenW = 90, ScreenH = 26,
        ClickScreenX = 465, ClickScreenY = y + 13
    };

    static async Task Compact()
    {
        using var r = new HeadlessTestRig();
        r.Controller.EnableNativeOcr = true;
        var box = Box(1, 196, "unchecked");
        r.Inspection.Elements.Add(box);
        r.Input.OnAction = a =>
        {
            if (a.Kind == "click" && a.X == 465 && a.Y == 209)
                box.ToggleState = "checked";
        };
        r.Inspection.ResetTelemetry();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await r.CallMcpToolAsync("desktop_run_actions", new
        {
            screenshot_after = true, include_image = false,
            changes_only = true, ocr = false,
            steps = new object[] {
                new { action = "ensure_checked", element_name = "Alerts",
                      control_type = "CheckBox", @checked = true }
            }
        });
        sw.Stop();
        long pixels = r.Inspection.OcrAreaEvaluatedPx;
        long bytes = r.Inspection.CpuReadbackBytes;
        Console.WriteLine($"P9.1 ms={sw.Elapsed.TotalMilliseconds:F2} OCR_px={pixels} read_B={bytes}");
        AssertEx.False(result.IsError, result.Text);
        AssertEx.Contains("[verified]", result.Text, "Require confirmation");
        AssertEx.Equal("checked", box.ToggleState, "Actual state");
        AssertEx.Equal(1, r.Input.Actions.Count, "Exactly one input");
        var content = result.Raw["result"]!["content"]!.AsArray();
        AssertEx.False(content.Any(x => x?["type"]?.ToString() == "image"), "No image");
        AssertEx.Equal(0L, pixels, "UIA alone should suffice");
        AssertEx.Equal(0L, bytes, "No fake pixel readback");
    }

    static async Task RowIdentity()
    {
        foreach (bool vanish in new[] { false, true })
        {
            using var r = new HeadlessTestRig();
            var one = Box(1, 196, "checked");
            var two = Box(2, 276, "unchecked");
            r.Inspection.Elements.AddRange(new[] { one, two });
            for (int i = 0; i < 2; i++)
                r.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine(
                    $"Warehouse {i + 1}", 140, 200 + 80 * i));
            r.Input.OnAction = a =>
            {
                if (a.Kind != "click" || a.X != 465 || a.Y != 289) return;
                if (!vanish) { two.ToggleState = "checked"; return; }
                r.Inspection.Elements.Remove(two);
                r.Inspection.OcrLines.RemoveAt(1);
            };
            var result = await r.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[] {
                    new { action = "ensure_checked", element_name = "Alerts",
                          control_type = "CheckBox", near_text = "Warehouse 2",
                          @checked = true, timeout_ms = 500 },
                    new { action = "press_keys", keys = "Enter" }
                }
            });
            var log = r.Input.Actions;
            Console.WriteLine($"P9.2 vanished={vanish} error={result.IsError} inputs={log.Count}");
            AssertEx.True(log.Count > 0 && log[0].Kind == "click" &&
                log[0].X == 465 && log[0].Y == 289, "Only row 2 may be clicked");
            AssertEx.Equal("checked", one.ToggleState, "Row 1 unchanged");
            AssertEx.Equal(vanish, result.IsError, result.Text);
            AssertEx.Equal(vanish ? 1 : 2, log.Count, "Stop when identity is lost");
            if (vanish)
                AssertEx.False(result.Text.Contains("[verified]"), "False confirmation");
            else
            {
                AssertEx.Equal("checked", two.ToggleState, "Actual row 2 state");
                AssertEx.Contains("[verified]", result.Text, "Row 2 confirmed");
                AssertEx.True(log[1].Kind == "keys" && log[1].Text == "Enter", "Continue once");
            }
        }
    }

    static async Task Stage1_SameNameReplacement_MovedControlBeforeInput_UnrelatedWindow_AndCredentialReconnectAsync()
    {
        // A. Same-name replacement BEFORE input (same coordinates & label, different AutomationId / RuntimeId) -> 0 clicks!
        {
            using var rig = new HeadlessTestRig();
            var origBtn = new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Save", AutomationId = "btnSaveOrig", RuntimeId = "rt-orig",
                ScreenX = 400, ScreenY = 300, ScreenW = 90, ScreenH = 32, ClickScreenX = 445, ClickScreenY = 316
            };
            rig.Inspection.Elements.Add(origBtn);
            rig.Input.BeforeMouseDownHook = () =>
            {
                rig.Inspection.Elements.Clear();
                rig.Inspection.Elements.Add(new UiElementInfo
                {
                    Id = 2, WindowHandle = 1001, ControlType = "Button", Name = "Save", AutomationId = "btnSaveOther", RuntimeId = "rt-other",
                    ScreenX = 400, ScreenY = 300, ScreenW = 90, ScreenH = 32, ClickScreenX = 445, ClickScreenY = 316
                });
            };

            var res = await rig.CallMcpToolAsync("desktop_click", new { element_name = "Save", control_type = "Button" });
            AssertEx.True(res.IsError, $"Same-name replacement before mouse-down must abort: {res.Text}");
            AssertEx.Equal(0, rig.Input.Actions.Count, "Zero clicks allowed when control was replaced by same-name impostor");
        }

        // B. Same-name replacement AFTER input during ensure_checked -> fails verification, zero second click, blocks Step 2!
        {
            using var rig = new HeadlessTestRig();
            var origChk = new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", AutomationId = "chkOrig", ToggleState = "unchecked",
                ScreenX = 420, ScreenY = 200, ScreenW = 90, ScreenH = 26, ClickScreenX = 465, ClickScreenY = 213
            };
            rig.Inspection.Elements.Add(origChk);
            rig.Input.OnAction = a =>
            {
                if (a.Kind == "click")
                {
                    rig.Inspection.Elements.Clear();
                    rig.Inspection.Elements.Add(new UiElementInfo
                    {
                        Id = 9, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", AutomationId = "chkReplacement", ToggleState = "checked",
                        ScreenX = 420, ScreenY = 200, ScreenW = 90, ScreenH = 26, ClickScreenX = 465, ClickScreenY = 213
                    });
                }
            };

            var res = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "ensure_checked", element_name = "Alerts", control_type = "CheckBox", @checked = true, timeout_ms = 250 },
                    new { action = "press_keys", keys = "Enter" }
                }
            });
            AssertEx.True(res.IsError, $"Same-name replacement after click must NOT falsely confirm: {res.Text}");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Must stop after 1 click and never press Enter");
            AssertEx.False(res.Text.Contains("[verified]"), "Must not report [verified]");
        }

        // C. Uniquely identifiable control moves (+140px, +60px) inside the SAME owning window BEFORE input -> refreshes and clicks new location!
        {
            using var rig = new HeadlessTestRig();
            var applyBtn = new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Apply", AutomationId = "btnApplyUnique",
                ScreenX = 400, ScreenY = 300, ScreenW = 90, ScreenH = 32, ClickScreenX = 445, ClickScreenY = 316
            };
            rig.Inspection.Elements.Add(applyBtn);
            rig.Input.BeforeMouseDownHook = () =>
            {
                applyBtn.ScreenX = 540;
                applyBtn.ScreenY = 360;
                applyBtn.ClickScreenX = 585;
                applyBtn.ClickScreenY = 376;
            };

            var res = await rig.CallMcpToolAsync("desktop_click", new { element_name = "Apply", automation_id = "btnApplyUnique", control_type = "Button" });
            AssertEx.False(res.IsError, $"Uniquely identifiable moved control in same owning window should succeed: {res.Text}");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Expected exactly 1 click");
            AssertEx.Equal(585, rig.Input.Actions[0].X, "Must hit moved X=585");
            AssertEx.Equal(376, rig.Input.Actions[0].Y, "Must hit moved Y=376");
        }

        // D. Unrelated background window showing expected text MUST NOT verify foreground action!
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.Windows[0].X = 50;
            rig.Inspection.Windows[0].Y = 50;
            rig.Inspection.Windows[0].Width = 700;
            rig.Inspection.Windows[0].Height = 600;
            rig.Inspection.Windows.Add(new WindowInfoDto
            {
                Handle = 2002, Title = "Unrelated Notes", ProcessName = "notes", ProcessId = 2002,
                MonitorIndex = 1, IsForeground = false, X = 900, Y = 50, Width = 700, Height = 600, ZOrder = 1
            });
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Apply",
                ScreenX = 200, ScreenY = 200, ScreenW = 90, ScreenH = 32, ClickScreenX = 245, ClickScreenY = 216
            });
            // Expected text 'Saved' exists ONLY inside unrelated Window 2 (X=1050)!
            rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Saved", 1050, 220));

            var res = await rig.CallMcpToolAsync("desktop_click", new
            {
                element_name = "Apply",
                control_type = "Button",
                expect = new { text = "Saved", timeout_ms = 250 }
            });
            AssertEx.True(res.IsError, $"Unrelated window text 'Saved' must NOT satisfy expect on target window: {res.Text}");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Expected exactly 1 click");
        }

        // E. Missing/disabled/failed OCR cannot prove text_absent!
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Submit",
                ScreenX = 200, ScreenY = 200, ScreenW = 90, ScreenH = 32, ClickScreenX = 245, ClickScreenY = 216
            });
            rig.Inspection.FailOcr = true;
            var res = await rig.CallMcpToolAsync("desktop_click", new
            {
                element_name = "Submit",
                control_type = "Button",
                expect = new { text_absent = "Loading...", timeout_ms = 200 }
            });
            AssertEx.True(res.IsError, $"Failed OCR must NOT prove text_absent: {res.Text}");
            AssertEx.Contains("OCR", res.Text, "Expected OCR inability explanation");
        }

        // F. Credential handoff pause persists across client disconnect and reconnect!
        {
            using var rig = new HeadlessTestRig();
            var pauseRes = await rig.CallMcpToolAsync("desktop_pause_for_user", new { reason = "Enter password" });
            AssertEx.False(pauseRes.IsError, "pause_for_user should succeed");

            await rig.Transport.DisconnectAsync();
            var reconnected = rig.CreateClientTransport("client-after-reconnect");
            var spySee = await HeadlessTestRig.CallMcpToolWithTransportAsync(reconnected, "desktop_see_screen", new { include_image = false });
            AssertEx.True(spySee.IsError, $"Credential pause must stay latched across reconnect: {spySee.Text}");
            AssertEx.Contains("PAUSED_FOR_USER_HANDOFF", spySee.Text, "Expected PAUSED_FOR_USER_HANDOFF after reconnect");
        }
    }

    static async Task Stage2_AnnotatedCompactIdClick_RecoveryCropTransformAndStale_OcrConflict_AndDuplicateRowDiffAsync()
    {
        // A. Conflict between explicit ocr=false and required expect.text / wait_for.text must fail BEFORE Step 1 (0 clicks)!
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Save",
                ScreenX = 300, ScreenY = 300, ScreenW = 90, ScreenH = 32, ClickScreenX = 345, ClickScreenY = 316
            });

            var rExpectConflict = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                ocr = false,
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "click", element_name = "Save", control_type = "Button" },
                    new { action = "click", element_name = "Save", control_type = "Button", expect = new { text = "Saved!" } }
                }
            });
            AssertEx.True(rExpectConflict.IsError, "ocr=false with required expect.text must be rejected upfront");
            AssertEx.Contains("BATCH_INVALID", rExpectConflict.Text, "Expected BATCH_INVALID upfront rejection");
            AssertEx.Equal(0, rig.Input.Actions.Count, "Conflict rejection must dispatch ZERO earlier writes");

            var rWaitConflict = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                ocr = false,
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "click", element_name = "Save", control_type = "Button" },
                    new { action = "wait_for", text = "Completed" }
                }
            });
            AssertEx.True(rWaitConflict.IsError, "ocr=false with required wait_for.text must be rejected upfront");
            AssertEx.Equal(0, rig.Input.Actions.Count, "Wait OCR conflict must dispatch ZERO earlier writes");
        }

        // B. Annotated compact image (screenshot_after=true, include_image=true, changes_only=true, annotate=true)
        //    builds summary + image + annotations + IDs from ONE final observation so following up with element_id click succeeds!
        {
            using var rig = new HeadlessTestRig();
            var alerts = Box(1, 196, "unchecked");
            var applyBtn = new UiElementInfo
            {
                Id = 2, WindowHandle = 1001, ControlType = "Button", Name = "Apply", AutomationId = "btnApply",
                ScreenX = 620, ScreenY = 400, ScreenW = 90, ScreenH = 32, ClickScreenX = 665, ClickScreenY = 416
            };
            rig.Inspection.Elements.Add(alerts);
            rig.Input.OnAction = a =>
            {
                if (a.Kind == "click" && a.Y == 209)
                {
                    alerts.ToggleState = "checked";
                    if (!rig.Inspection.Elements.Contains(applyBtn))
                        rig.Inspection.Elements.Add(applyBtn);
                }
            };

            var batch = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = true,
                include_image = true,
                changes_only = true,
                annotate = true,
                ocr = false,
                steps = new object[]
                {
                    new { action = "ensure_checked", element_name = "Alerts", control_type = "CheckBox", @checked = true }
                }
            });
            AssertEx.False(batch.IsError, $"Annotated compact batch should succeed: {batch.Text}");
            var content = batch.Raw["result"]!["content"]!.AsArray();
            AssertEx.True(content.Any(x => x?["type"]?.ToString() == "image"), "Expected image attached");
            AssertEx.Contains("Changes-only summary", batch.Text, "Expected compact changes-only summary");

            var m = Regex.Match(batch.Text, @"\[(\d+)\]\s+Button\s+""Apply""");
            AssertEx.True(m.Success, $"Expected newly surfaced Apply button ID in compact diff:\n{batch.Text}");
            int applyId = int.Parse(m.Groups[1].Value);

            rig.Input.Actions.Clear();
            var idClick = await rig.CallMcpToolAsync("desktop_click", new { element_id = applyId, see_after = false });
            AssertEx.False(idClick.IsError, $"ID click from annotated compact image must NOT be stale: {idClick.Text}");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Expected exactly 1 click on Apply");
            AssertEx.Equal(665, rig.Input.Actions[0].X, "Apply X");
            AssertEx.Equal(416, rig.Input.Actions[0].Y, "Apply Y");
        }

        // C. Recovery crop with origin (240, 120) at 1x scale:
        //    (1) Fresh follow-up click at crop (235, 194) MUST reach physical (475, 314)!
        //    (2) Stale crop (after mutation/scroll or focus change) MUST reject crop (235, 194) as TARGET_STALE with 0 clicks!
        {
            using var rig = new HeadlessTestRig();
            var syncChk = new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "CheckBox", Name = "EnableSync", ToggleState = "unchecked",
                ScreenX = 420, ScreenY = 300, ScreenW = 110, ScreenH = 28, ClickScreenX = 475, ClickScreenY = 314
            };
            rig.Inspection.Elements.Add(syncChk);
            // Click does not confirm -> triggers focused recovery crop around (420, 300, 110, 28) with pad=180 => origin (240, 120), 1x scale!
            var failed = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = true,
                include_image = true,
                ocr = false,
                steps = new object[]
                {
                    new { action = "ensure_checked", element_name = "EnableSync", control_type = "CheckBox", @checked = true, timeout_ms = 200 }
                }
            });
            AssertEx.True(failed.IsError, "Unconfirmed checkbox should fail and return recovery crop");
            AssertEx.Contains("[ZOOMED REGION CROP]", failed.Text, "Expected zoomed recovery crop metadata");
            var failContent = failed.Raw["result"]!["content"]!.AsArray();
            AssertEx.True(failContent.Any(x => x?["type"]?.ToString() == "image"), "Expected recovery crop image");

            // (1) Follow-up click at crop (235, 194) must hit physical (240+235=475, 120+194=314)!
            rig.Input.Actions.Clear();
            var freshCropClick = await rig.CallMcpToolAsync("desktop_click", new { x = 235, y = 194, see_after = false });
            AssertEx.False(freshCropClick.IsError, $"Fresh recovery crop click should succeed: {freshCropClick.Text}");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Expected exactly 1 click on recovery crop");
            AssertEx.Equal(475, rig.Input.Actions[0].X, "Crop X=235 on origin 240 must hit physical X=475");
            AssertEx.Equal(314, rig.Input.Actions[0].Y, "Crop Y=194 on origin 120 must hit physical Y=314");

            // (2) After that click mutated the screen, the recovery crop is now STALE -> clicking (235, 194) again must reject as TARGET_STALE with 0 clicks!
            rig.Input.Actions.Clear();
            var staleCropClick = await rig.CallMcpToolAsync("desktop_click", new { x = 235, y = 194, see_after = false });
            AssertEx.True(staleCropClick.IsError, $"Stale recovery crop click must be rejected: {staleCropClick.Text}");
            AssertEx.Contains("TARGET_STALE", staleCropClick.Text, "Expected TARGET_STALE on stale recovery crop");
            AssertEx.Equal(0, rig.Input.Actions.Count, "Zero clicks allowed on stale recovery crop");
        }

        // D. Duplicate-row changes_only diff preserves both duplicate-row state transition AND duplicate-row removal,
        //    and UIA-only batch skips pixel baselines + visual settling + OCR!
        {
            using var rig = new HeadlessTestRig();
            var row1 = Box(1, 196, "checked");
            var row2 = Box(2, 276, "unchecked");
            rig.Inspection.Elements.AddRange(new[] { row1, row2 });
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 3, WindowHandle = 1001, ControlType = "Text", Name = "Warehouse 1",
                ScreenX = 140, ScreenY = 196, ScreenW = 120, ScreenH = 24, ClickScreenX = 200, ClickScreenY = 208
            });
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 4, WindowHandle = 1001, ControlType = "Text", Name = "Warehouse 2",
                ScreenX = 140, ScreenY = 276, ScreenW = 120, ScreenH = 24, ClickScreenX = 200, ClickScreenY = 288
            });
            rig.Input.OnAction = a =>
            {
                if (a.Kind == "click" && a.Y == 289)
                    row2.ToggleState = "checked";
            };
            rig.Inspection.ResetTelemetry();

            // Even with row1 ALREADY checked, checking row2 must show up as changed in duplicate-row diff with 0 OCR & 0 pixel baselines!
            var dupStateDiff = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = true,
                include_image = false,
                changes_only = true,
                steps = new object[]
                {
                    new { action = "ensure_checked", element_name = "Alerts", control_type = "CheckBox", near_text = "Warehouse 2", @checked = true }
                }
            });
            AssertEx.False(dupStateDiff.IsError, $"UIA-anchored duplicate row check should succeed: {dupStateDiff.Text}");
            AssertEx.Contains("Added/changed UI elements (1)", dupStateDiff.Text, $"Duplicate row transition must be detected even when sibling was already checked:\n{dupStateDiff.Text}");
            AssertEx.Equal(0L, rig.Inspection.OcrAreaEvaluatedPx, "UIA row anchor + UIA checkbox must use 0 OCR pixels");
            AssertEx.Equal(0L, rig.Inspection.CpuReadbackBytes, "UIA-only batch must use 0 readback bytes");
            AssertEx.Equal(0, rig.Inspection.PixelBaselineCount, "UIA-only batch must skip pixel baselines");
            AssertEx.Equal(0, rig.Inspection.VisualStabilityCallCount, "UIA-only batch must skip visual settling");

            // Now remove row2 (one of two identical checked Alerts rows) -> see_screen(changes_only: true, include_image: false, ocr: false) must report Removed UI elements (1)!
            rig.Inspection.Elements.Remove(row2);
            var dupRemoveDiff = await rig.CallMcpToolAsync("desktop_see_screen", new { include_image = false, changes_only = true, ocr = false });
            AssertEx.False(dupRemoveDiff.IsError, dupRemoveDiff.Text);
            AssertEx.Contains("Removed UI elements (1)", dupRemoveDiff.Text, $"Duplicate row removal must be reported:\n{dupRemoveDiff.Text}");
        }
    }

    private sealed class RecordingWinEventHookApi : IWinEventHookApi
    {
        private int _nextHandle = 100;
        public readonly List<(IntPtr Handle, int ManagedThreadId)> SetCalls = new();
        public readonly List<(IntPtr Handle, int ManagedThreadId)> UnhookCalls = new();

        public IntPtr SetHook(uint eventMin, uint eventMax, Win32.WinEventDelegate callback, uint processId, uint flags)
        {
            IntPtr h = new(Interlocked.Increment(ref _nextHandle));
            lock (SetCalls) SetCalls.Add((h, Environment.CurrentManagedThreadId));
            return h;
        }

        public bool Unhook(IntPtr hookHandle)
        {
            lock (UnhookCalls) UnhookCalls.Add((hookHandle, Environment.CurrentManagedThreadId));
            return true;
        }
    }

    static async Task Stage3_DirtyRectBrokerAllPaths_SameThreadHooks_PredictionHitVsDisabled_StaleReject_NoWastedSpeculation_AndCleanUnsubscribeAsync()
    {
        // A. Valid prediction reuse hit vs prediction disabled -> lower UIA scan count + live revalidation before dispatch!
        async Task<(int Scans, int Hits, int Precomputes, int FinalClickX)> RunTwoStepBatchAsync(bool enablePrediction, bool moveApplyBeforeMouseDown)
        {
            using var rig = new HeadlessTestRig();
            rig.Controller.EnableNextStepPrediction = enablePrediction;
            var alerts = Box(1, 196, "unchecked");
            var apply = new UiElementInfo
            {
                Id = 2, WindowHandle = 1001, ControlType = "Button", Name = "Apply", AutomationId = "btnApply",
                ScreenX = 500, ScreenY = 380, ScreenW = 90, ScreenH = 32, ClickScreenX = 545, ClickScreenY = 396
            };
            rig.Inspection.Elements.AddRange(new[] { alerts, apply });
            int clickNum = 0;
            rig.Input.OnAction = a =>
            {
                if (a.Kind == "click")
                {
                    clickNum++;
                    if (a.Y == 209) alerts.ToggleState = "checked";
                }
            };
            rig.Input.BeforeMouseDownHook = () =>
            {
                if (moveApplyBeforeMouseDown && clickNum == 1)
                {
                    // Move Apply +25px right before Step 2's mouse-down to prove live revalidation still runs on a predicted hit!
                    apply.ScreenX = 525;
                    apply.ClickScreenX = 570;
                }
            };
            rig.Inspection.ResetTelemetry();

            var res = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = true,
                include_image = false,
                changes_only = true,
                ocr = false,
                steps = new object[]
                {
                    new { action = "ensure_checked", element_name = "Alerts", control_type = "CheckBox", @checked = true },
                    new { action = "click", element_name = "Apply", control_type = "Button" }
                }
            });
            AssertEx.False(res.IsError, $"2-step batch (pred={enablePrediction}) should succeed: {res.Text}");
            AssertEx.Equal(2, rig.Input.Actions.Count, "Expected exactly 2 clicks");
            AssertEx.Equal(0, rig.Inspection.ActiveUiaSubscriptionCount, "Zero active UIA subscriptions on completion");
            AssertEx.False(rig.Inspection.ObservationBroker.IsObserving(1), "Zero active broker scopes on completion");
            return (rig.Inspection.UiaScanCount, rig.Controller.Predictor.CacheHitCount, rig.Controller.Predictor.PrecomputeCount, rig.Input.Actions[1].X ?? 0);
        }

        var withoutPred = await RunTwoStepBatchAsync(enablePrediction: false, moveApplyBeforeMouseDown: false);
        var withPred = await RunTwoStepBatchAsync(enablePrediction: true, moveApplyBeforeMouseDown: true);
        Console.WriteLine($"P9.5 scans: disabled={withoutPred.Scans}, enabled={withPred.Scans} (hits={withPred.Hits}, movedClickX={withPred.FinalClickX})");

        AssertEx.Equal(0, withoutPred.Hits, "Prediction disabled must have 0 hits");
        AssertEx.Equal(0, withoutPred.Precomputes, "Prediction disabled must do 0 precomputations");
        AssertEx.True(withPred.Hits >= 1, "Prediction enabled must record a valid reuse hit");
        AssertEx.True(withPred.Scans < withoutPred.Scans, $"Prediction enabled ({withPred.Scans} scans) must use fewer UIA scans than disabled ({withoutPred.Scans} scans)");
        AssertEx.Equal(570, withPred.FinalClickX, "Predicted step must still revalidate live before dispatch and hit moved Apply at X=570");

        // B. Stale prediction rejection when broker dirty rect arrives during inter-step delay!
        {
            using var rig = new HeadlessTestRig();
            rig.Controller.EnableNextStepPrediction = true;
            var alerts = Box(1, 196, "unchecked");
            var apply = new UiElementInfo
            {
                Id = 2, WindowHandle = 1001, ControlType = "Button", Name = "Apply", AutomationId = "btnApply",
                ScreenX = 500, ScreenY = 380, ScreenW = 90, ScreenH = 32, ClickScreenX = 545, ClickScreenY = 396
            };
            rig.Inspection.Elements.AddRange(new[] { alerts, apply });
            rig.Input.OnAction = a =>
            {
                if (a.Kind == "click" && a.Y == 209)
                    alerts.ToggleState = "checked";
            };
            bool injectedDirty = false;
            rig.Clock.AsyncDelayHook = (_, _) =>
            {
                if (!injectedDirty && rig.Controller.Predictor.PrecomputeCount > 0)
                {
                    injectedDirty = true;
                    rig.Inspection.PublishDirtyRegion(rig.Displays.GetMonitorByIndex(1),
                        new Win32.RECT { Left = 480, Top = 360, Right = 620, Bottom = 430 });
                }
                return Task.CompletedTask;
            };

            var res = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                ocr = false,
                steps = new object[]
                {
                    new { action = "ensure_checked", element_name = "Alerts", control_type = "CheckBox", @checked = true },
                    new { action = "click", element_name = "Apply", control_type = "Button" }
                }
            });
            AssertEx.False(res.IsError, $"Stale rejection should safely fall back to live lookup: {res.Text}");
            AssertEx.Equal(0, rig.Controller.Predictor.CacheHitCount, "Stale prediction must NOT be reused after display change");
            AssertEx.True(rig.Controller.Predictor.DiscardedStaleCount >= 1, "Expected stale discard count >= 1");
        }

        // C. Zero wasted speculation when no safe hit is possible (scroll -> click, ensure_checked -> press_keys)!
        {
            using var rig = new HeadlessTestRig();
            rig.Controller.EnableNextStepPrediction = true;
            var alerts = Box(1, 196, "unchecked");
            var apply = new UiElementInfo
            {
                Id = 2, WindowHandle = 1001, ControlType = "Button", Name = "Apply",
                ScreenX = 500, ScreenY = 380, ScreenW = 90, ScreenH = 32, ClickScreenX = 545, ClickScreenY = 396
            };
            rig.Inspection.Elements.AddRange(new[] { alerts, apply });
            rig.Input.OnAction = a => { if (a.Kind == "click" && a.Y == 209) alerts.ToggleState = "checked"; };

            var scrollBatch = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                ocr = false,
                steps = new object[]
                {
                    new { action = "scroll", delta_y = -3 },
                    new { action = "click", element_name = "Apply", control_type = "Button" }
                }
            });
            AssertEx.False(scrollBatch.IsError, scrollBatch.Text);
            AssertEx.Equal(0, rig.Controller.Predictor.PrecomputeCount, "Scroll followed by click must NOT perform wasted speculation");

            var keyBatch = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                ocr = false,
                steps = new object[]
                {
                    new { action = "ensure_checked", element_name = "Alerts", control_type = "CheckBox", @checked = true },
                    new { action = "press_keys", keys = "Enter" }
                }
            });
            AssertEx.False(keyBatch.IsError, keyBatch.Text);
            AssertEx.Equal(0, rig.Controller.Predictor.PrecomputeCount, "Non-UIA next step (press_keys) must NOT perform wasted speculation");
        }

        // D. Missed UIA event recovers by bounded polling AND clean unsubscribe on ESC stop!
        {
            using var rig = new HeadlessTestRig();
            var chk = Box(1, 196, "unchecked");
            rig.Inspection.Elements.Add(chk);
            rig.Inspection.SuppressUiaEvents = true;
            rig.Input.OnAction = a =>
            {
                if (a.Kind == "click")
                    rig.Clock.ScheduleAt(rig.Clock.ElapsedMs + 130, () => chk.ToggleState = "checked");
            };

            var res = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                ocr = false,
                steps = new object[]
                {
                    new { action = "ensure_checked", element_name = "Alerts", control_type = "CheckBox", @checked = true, timeout_ms = 1000 }
                }
            });
            AssertEx.False(res.IsError, $"Missed event must recover by polling: {res.Text}");
            AssertEx.Equal(0, rig.Inspection.ActiveUiaSubscriptionCount, "Zero UIA subscriptions after polling recovery");
            AssertEx.False(rig.Inspection.ObservationBroker.IsObserving(1), "Zero broker scopes after polling recovery");

            // Trigger ESC during a wait -> must unsubscribe immediately!
            rig.Clock.ScheduleAt(rig.Clock.ElapsedMs + 80, () => rig.Hooks.TriggerEsc());
            var aborted = await rig.CallMcpToolAsync("desktop_wait_for", new { element_name = "NeverAppears", timeout_ms = 2000, see_after = false });
            AssertEx.True(aborted.IsError, "ESC must abort wait");
            AssertEx.Equal(0, rig.Inspection.ActiveUiaSubscriptionCount, "Zero UIA subscriptions after ESC stop");
            AssertEx.False(rig.Inspection.ObservationBroker.IsObserving(1), "Zero broker scopes after ESC stop");
        }

        // E. DisplayObservationBroker receives actual dirty rectangles from capture, settling, AND explicit visual waits!
        {
            var clock = new FakeMonotonicClock();
            var mon = new MonitorInfoDto
            {
                Index = 1, DeviceName = @"\\.\DISPLAY_BROKER_TEST", Label = "Test 640x360", IsPrimary = true,
                X = 0, Y = 0, Width = 640, Height = 360, WorkX = 0, WorkY = 0, WorkWidth = 640, WorkHeight = 360
            };
            var adapter = new FakeDxgiLowLevelAdapter();
            using var dupl = new DxgiDesktopDuplicator(adapter);
            using var broker = new DisplayObservationBroker(clock);

            // 1. Capture publishes actual dirty rect
            adapter.NextAcquireHr = 0;
            adapter.NextPresentTime = 100;
            adapter.NextDirtyRect = new Win32.RECT { Left = 100, Top = 80, Right = 300, Bottom = 200 };
            bool capOk = ScreenCaptureService.TryCaptureDxgiCropAndPublish(dupl, broker, mon, 0, 0, 640, 360, out var bmp);
            bmp?.Dispose();
            AssertEx.True(capOk, "Capture should succeed");
            var r1 = broker.ReadChangesSince(mon, 0);
            AssertEx.True(r1.HasChanges && r1.UnionDirtyRect.HasValue, "Capture must publish dirty rect to broker");
            AssertEx.Equal(100, r1.UnionDirtyRect!.Value.Left, "Capture dirty rect Left");
            long gen1 = r1.LatestGeneration;

            // 2. Settling (WaitForVisualStabilityCoreAsync) publishes actual dirty rect
            adapter.NextAcquireHr = 0;
            adapter.NextPresentTime = 200;
            adapter.NextDirtyRect = new Win32.RECT { Left = 40, Top = 50, Right = 240, Bottom = 190 };
            var settle = await ScreenCaptureService.WaitForVisualStabilityCoreAsync(
                mon, 20, 300, clock, baseline: null, SpeedProfile.Hyperdrive,
                (MonitorInfoDto m, int waitMs, out long area, out bool upd, out Win32.RECT uRect) =>
                    dupl.TryPollDirtyRects(m, waitMs, out area, out _, out upd, out uRect),
                _ => null,
                broker,
                CancellationToken.None);
            AssertEx.True(settle.SawVisualChange, "Settling should see visual change");
            var r2 = broker.ReadChangesSince(mon, gen1);
            AssertEx.True(r2.HasChanges && r2.UnionDirtyRect.HasValue, "Settling must publish dirty rect to broker");
            AssertEx.Equal(40, r2.UnionDirtyRect!.Value.Left, "Settling dirty rect Left");
            long gen2 = r2.LatestGeneration;

            // 3. Explicit visual wait (WaitForExplicitVisualChangeCoreAsync) publishes actual dirty rect
            adapter.NextAcquireHr = 0;
            adapter.NextPresentTime = 300;
            adapter.NextDirtyRect = new Win32.RECT { Left = 220, Top = 110, Right = 520, Bottom = 310 };
            var expWait = await ScreenCaptureService.WaitForExplicitVisualChangeCoreAsync(
                mon, 400, clock, new SettleBaseline { DxgiActive = true }, SpeedProfile.Hyperdrive,
                (MonitorInfoDto m, int waitMs, out long area, out bool upd, out Win32.RECT uRect) =>
                    dupl.TryPollDirtyRects(m, waitMs, out area, out _, out upd, out uRect),
                _ => null,
                broker,
                CancellationToken.None);
            AssertEx.True(expWait.Changed, "Explicit visual wait should see visual change");
            var r3 = broker.ReadChangesSince(mon, gen2);
            AssertEx.True(r3.HasChanges && r3.UnionDirtyRect.HasValue, "Explicit visual wait must publish dirty rect to broker");
            AssertEx.Equal(220, r3.UnionDirtyRect!.Value.Left, "Explicit wait dirty rect Left");

            // 4. Coalesce updates with same sourceGeneration & enforce bounded in-memory ring capacity
            broker.PublishChange(mon, 2000, new Win32.RECT { Left = 10, Top = 10, Right = 60, Bottom = 50 }, "DXGI", sourceGeneration: 99);
            long genCoalesce = broker.GetLatestGeneration(mon.Index);
            broker.PublishChange(mon, 2000, new Win32.RECT { Left = 100, Top = 100, Right = 160, Bottom = 140 }, "DXGI", sourceGeneration: 99);
            AssertEx.Equal(genCoalesce, broker.GetLatestGeneration(mon.Index), "Same sourceGeneration must coalesce without bumping generation");
            for (int k = 0; k < 40; k++)
                broker.PublishChange(mon, 1000, new Win32.RECT { Left = 0, Top = 0, Right = 50, Bottom = 20 }, "DXGI");
            AssertEx.True(broker.GetBufferedEventCount(mon.Index) <= DisplayObservationBroker.RingCapacity, "Ring buffer must stay bounded");
        }

        // F. WinEventHookMessageLoop registers and removes native hooks on the EXACT SAME message-loop thread!
        {
            var fakeApi = new RecordingWinEventHookApi();
            using var loop = new WinEventHookMessageLoop(fakeApi);
            var sub = loop.Subscribe(targetPid: 1234);
            AssertEx.Equal(1, loop.ActiveSubscriptionCount, "Expected 1 active subscription");
            AssertEx.Equal(2, fakeApi.SetCalls.Count, "Expected object + foreground hooks registered");

            // Dispose from a different thread pool thread -> Unhook MUST still execute on the exact same message-loop thread!
            await Task.Run(() => sub.Dispose());

            AssertEx.Equal(0, loop.ActiveSubscriptionCount, "Zero active hook subscriptions after Dispose");
            AssertEx.Equal(2, fakeApi.UnhookCalls.Count, "Both hooks must be unhooked");
            int loopTid = loop.LoopManagedThreadId;
            AssertEx.True(loopTid != 0, "Expected live loop managed thread ID");
            foreach (var c in fakeApi.SetCalls)
                AssertEx.Equal(loopTid, c.ManagedThreadId, "SetHook must run on message-loop thread");
            foreach (var c in fakeApi.UnhookCalls)
                AssertEx.Equal(loopTid, c.ManagedThreadId, "Unhook must run on the exact same message-loop thread");
        }
    }

    static async Task Stage4_PromptToolDefaultsAndBatchExampleAlignmentAsync()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "plugin.json")))
            dir = dir.Parent;
        AssertEx.True(dir != null, "Could not locate repository root");
        string root = dir!.FullName;

        string ruleMd = File.ReadAllText(Path.Combine(root, "rules", "AGENTS.md"));
        string agentMd = File.ReadAllText(Path.Combine(root, "agents", "deeplink-operator.md"));
        string skillMd = File.ReadAllText(Path.Combine(root, "skills", "windows-computer-use", "SKILL.md"));

        using var rig = new HeadlessTestRig();
        var initNode = await McpStdioServer.ProcessJsonRpcLineAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-11-25\"}}",
            rig.Transport);
        string mcpInstructions = initNode?["result"]?["instructions"]?.GetValue<string>() ?? string.Empty;

        var tools = McpStdioServer.BuildToolDefinitions();
        var runActions = tools.First(t => t?["name"]?.GetValue<string>() == "desktop_run_actions")!;
        string runActionsDesc = runActions["description"]?.GetValue<string>() ?? string.Empty;
        string ocrPropDesc = runActions["inputSchema"]?["properties"]?["ocr"]?["description"]?.GetValue<string>() ?? string.Empty;

        // Verify all 4 prompt surfaces teach skipping discovery screenshot for known native controls, desktop_read_ui discovery, and ocr:false batching
        foreach (var (docName, content) in new[]
        {
            ("rules/AGENTS.md", ruleMd),
            ("agents/deeplink-operator.md", agentMd),
            ("skills/windows-computer-use/SKILL.md", skillMd),
            ("MCP initialize instructions", mcpInstructions)
        })
        {
            AssertEx.Contains("desktop_read_ui", content, $"{docName} must guide desktop_read_ui for UIA discovery");
            AssertEx.Contains("desktop_run_actions", content, $"{docName} must guide single verified desktop_run_actions batch");
            AssertEx.Contains("changes_only", content, $"{docName} must document changes_only");
            AssertEx.Contains("include_image", content, $"{docName} must document include_image");
            AssertEx.Contains("ocr", content, $"{docName} must document ocr=false for UIA-only batches");
        }

        // Exact Stage 4 known-native-checkbox JSON example present in SKILL.md and deeplink-operator.md
        foreach (var (docName, content) in new[]
        {
            ("skills/windows-computer-use/SKILL.md", skillMd),
            ("agents/deeplink-operator.md", agentMd)
        })
        {
            AssertEx.Contains("\"action\":\"ensure_checked\",\"element_name\":\"Alerts\",\"control_type\":\"CheckBox\",\"checked\":true", content,
                $"{docName} must include exact known-native-checkbox batch step example");
            AssertEx.Contains("\"ocr\":false", content, $"{docName} example must include ocr:false");
        }

        // MCP tool description matches P9 Stage 2/4 behavior
        AssertEx.Contains("UIA-first", runActionsDesc, "desktop_run_actions description must describe UIA-first resolution");
        AssertEx.Contains("recovery crop", runActionsDesc, "desktop_run_actions description must describe registered recovery crop");
        AssertEx.Contains("rejected before Step 1", ocrPropDesc, "desktop_run_actions.ocr description must document upfront conflict rejection");

        // Verify release.yml and install.ps1 exclude ANTIGRAVITY_LOCAL_EXECUTION.md and tests/
        string releaseYml = File.ReadAllText(Path.Combine(root, ".github", "workflows", "release.yml"));
        AssertEx.False(releaseYml.Contains("ANTIGRAVITY_LOCAL_EXECUTION", StringComparison.OrdinalIgnoreCase),
            "release.yml must never bundle ANTIGRAVITY_LOCAL_EXECUTION.md");
    }

    static async Task IsolatedPipeTimeout_AndLostConnection_NeverDispatchLaterStep_WithValidSuccessCaseAsync()
    {
        // A. 400ms client response timeout on an isolated real NamedPipeServer while wait_for is held (even if hook ignores ct):
        //    releasing the held wait AFTER client timeout MUST NEVER dispatch trailing Enter!
        {
            string pipeName = $"GeminiDesktop.IPC.Test.P9TimeoutHold.{Guid.NewGuid():N}";
            using var rig = new HeadlessTestRig();
            var holdTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var waitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            rig.Clock.AsyncDelayHook = async (_, _) =>
            {
                waitEntered.TrySetResult();
                await holdTcs.Task;
            };

            using var server = new NamedPipeServer(rig.Controller, pipeName);
            server.Start();
            using var transport = new NamedPipeIpcClientTransport(
                pipeName,
                allowAutoStart: false,
                connectTimeoutMs: 1500,
                responseTimeoutMs: 400);

            var res = await HeadlessTestRig.CallMcpToolWithTransportAsync(transport, "desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "wait_for", element_name = "ReadyBanner", timeout_ms = 10000 },
                    new { action = "press_keys", keys = "Enter" }
                }
            });

            AssertEx.True(res.IsError, $"400ms client timeout must return error: {res.Text}");
            AssertEx.True(
                res.Text.Contains("OUTCOME_UNKNOWN", StringComparison.Ordinal) ||
                res.Text.Contains("REQUEST_TIMEOUT", StringComparison.Ordinal) ||
                res.Text.Contains("REQUEST_CANCELLED", StringComparison.Ordinal),
                $"Expected OUTCOME_UNKNOWN or host timeout/cancel error, got: {res.Text}");

            // Now satisfy the waited element AND release the held wait AFTER timeout!
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 10, WindowHandle = 1001, ControlType = "Text", Name = "ReadyBanner",
                ScreenX = 200, ScreenY = 200, ScreenW = 140, ScreenH = 26, ClickScreenX = 270, ClickScreenY = 213
            });
            holdTcs.TrySetResult();
            await Task.Delay(150);

            AssertEx.Equal(0, rig.Input.Actions.Count,
                $"ZERO later actions (Enter) may dispatch after 400ms timeout expired; saw {rig.Input.Actions.Count}");
        }

        // B. 400ms timeout when wait_for honors ct -> host deadline cancels immediately without waiting for release!
        {
            string pipeName = $"GeminiDesktop.IPC.Test.P9TimeoutHostDeadline.{Guid.NewGuid():N}";
            using var rig = new HeadlessTestRig();
            var holdTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool hostObservedCancellation = false;

            rig.Clock.AsyncDelayHook = async (_, ct) =>
            {
                try
                {
                    await holdTcs.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    hostObservedCancellation = true;
                    throw;
                }
            };

            using var server = new NamedPipeServer(rig.Controller, pipeName);
            server.Start();
            using var transport = new NamedPipeIpcClientTransport(
                pipeName,
                allowAutoStart: false,
                connectTimeoutMs: 1500,
                responseTimeoutMs: 400);

            var res = await HeadlessTestRig.CallMcpToolWithTransportAsync(transport, "desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "wait_for", element_name = "ReadyBanner", timeout_ms = 10000 },
                    new { action = "press_keys", keys = "Enter" }
                }
            });

            AssertEx.True(res.IsError, $"Host deadline timeout must return error: {res.Text}");
            await Task.Delay(120);
            AssertEx.True(hostObservedCancellation, "Host in-flight wait must receive cancellation on timeout");

            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 10, WindowHandle = 1001, ControlType = "Text", Name = "ReadyBanner",
                ScreenX = 200, ScreenY = 200, ScreenW = 140, ScreenH = 26, ClickScreenX = 270, ClickScreenY = 213
            });
            holdTcs.TrySetResult();
            await Task.Delay(100);
            AssertEx.Equal(0, rig.Input.Actions.Count, "ZERO Enter keystrokes allowed after host deadline cancellation");
        }

        // C. Abruptly lost pipe connection (even with a long 15s timeoutMs) cancels in-flight wait via PeekNamedPipe!
        {
            string pipeName = $"GeminiDesktop.IPC.Test.P9PipeDrop.{Guid.NewGuid():N}";
            using var rig = new HeadlessTestRig();
            var holdTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var waitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool cancelledOnDrop = false;

            rig.Clock.AsyncDelayHook = async (_, ct) =>
            {
                waitEntered.TrySetResult();
                try
                {
                    await holdTcs.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    cancelledOnDrop = true;
                    throw;
                }
            };

            using var server = new NamedPipeServer(rig.Controller, pipeName);
            server.Start();

            using (var rawClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await rawClient.ConnectAsync(1500);
                using var writer = new StreamWriter(rawClient, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                var payload = JsonSerializer.Serialize(new IpcRequest
                {
                    ProtocolVersion = IpcProtocol.CurrentSafetyProtocolVersion,
                    ClientId = "raw-drop-client",
                    RequestId = "req-drop-1",
                    TimeoutMs = 15000,
                    Command = "run_actions",
                    Args = JsonSerializer.SerializeToElement(new
                    {
                        screenshot_after = false,
                        steps = new object[]
                        {
                            new { action = "wait_for", element_name = "ReadyBanner", timeout_ms = 10000 },
                            new { action = "press_keys", keys = "Enter" }
                        }
                    })
                });
                await writer.WriteLineAsync(payload);
                await waitEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                // Abruptly close client pipe without sending cancel_request!
            }

            // Wait up to 800ms for PeekNamedPipe watcher to cancel host task
            var swDrop = System.Diagnostics.Stopwatch.StartNew();
            while (!cancelledOnDrop && swDrop.ElapsedMilliseconds < 800)
                await Task.Delay(25);

            AssertEx.True(cancelledOnDrop, "Closing client pipe must cancel in-flight host wait even with a long timeoutMs");
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 10, WindowHandle = 1001, ControlType = "Text", Name = "ReadyBanner",
                ScreenX = 200, ScreenY = 200, ScreenW = 140, ScreenH = 26, ClickScreenX = 270, ClickScreenY = 213
            });
            holdTcs.TrySetResult();
            await Task.Delay(100);
            AssertEx.Equal(0, rig.Input.Actions.Count, "ZERO Enter keystrokes allowed after lost pipe connection");
        }

        // D. Valid success positive control over the exact same real NamedPipeServer (condition arrives before deadline -> delivers Enter once!)
        {
            string pipeName = $"GeminiDesktop.IPC.Test.P9PipeValid.{Guid.NewGuid():N}";
            using var rig = new HeadlessTestRig();
            bool released = false;
            rig.Clock.AsyncDelayHook = async (_, ct) =>
            {
                if (!released)
                {
                    released = true;
                    await Task.Delay(40, ct);
                    rig.Inspection.Elements.Add(new UiElementInfo
                    {
                        Id = 10, WindowHandle = 1001, ControlType = "Text", Name = "ReadyBanner",
                        ScreenX = 200, ScreenY = 200, ScreenW = 140, ScreenH = 26, ClickScreenX = 270, ClickScreenY = 213
                    });
                }
            };

            using var server = new NamedPipeServer(rig.Controller, pipeName);
            server.Start();
            using var transport = new NamedPipeIpcClientTransport(
                pipeName,
                allowAutoStart: false,
                connectTimeoutMs: 1500,
                responseTimeoutMs: 3000);

            var okRes = await HeadlessTestRig.CallMcpToolWithTransportAsync(transport, "desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "wait_for", element_name = "ReadyBanner", timeout_ms = 5000 },
                    new { action = "press_keys", keys = "Enter" }
                }
            });

            AssertEx.False(okRes.IsError, $"Valid isolated-pipe wait + Enter must succeed: {okRes.Text}");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Valid case must dispatch exactly 1 Enter");
            AssertEx.True(rig.Input.Actions[0].Kind == "keys" && rig.Input.Actions[0].Text == "Enter", "Expected Enter keystroke");
        }
    }

    static async Task TypingAfterFocusChange_CoveringPopup_AndField40pxLower_StopAfterOneClick_WithValidSuccessCaseAsync()
    {
        // A. Covering foreground popup replaces the original field after the focus click -> MUST stop after 1 click!
        {
            using var rig = new HeadlessTestRig();
            var origEdit = new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Edit", Name = "Username", HasFocus = false,
                ScreenX = 300, ScreenY = 200, ScreenW = 220, ScreenH = 30, ClickScreenX = 410, ClickScreenY = 215
            };
            rig.Inspection.Elements.Add(origEdit);

            rig.Input.OnAction = act =>
            {
                if (act.Kind == "click")
                {
                    foreach (var w in rig.Inspection.Windows) w.IsForeground = false;
                    rig.Inspection.Windows.Add(new WindowInfoDto
                    {
                        Handle = 9050, Title = "Security Prompt", ProcessName = "popup", ProcessId = 9050,
                        MonitorIndex = 1, IsForeground = true, ZOrder = 0,
                        X = 240, Y = 140, Width = 420, Height = 260
                    });
                    rig.Inspection.Elements.Clear();
                    rig.Inspection.Elements.Add(new UiElementInfo
                    {
                        Id = 99, WindowHandle = 9050, ControlType = "Edit", Name = "Username", HasFocus = true,
                        ScreenX = 300, ScreenY = 200, ScreenW = 220, ScreenH = 30, ClickScreenX = 410, ClickScreenY = 215
                    });
                }
            };

            var res = await rig.CallMcpToolAsync("desktop_type", new
            {
                element_name = "Username",
                control_type = "Edit",
                text = "alice",
                clear_first = true,
                press_enter = true,
                use_clipboard = false,
                see_after = false
            });

            AssertEx.True(res.IsError, $"Covering foreground popup after focus click must abort typing: {res.Text}");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Covering popup case must stop after exactly 1 click (0 Ctrl+A/Backspace/type/Enter)");
            AssertEx.Equal("click", rig.Input.Actions[0].Kind, "Only the initial focus click is allowed");
        }

        // B. Focus lands on another field 40 pixels lower in the same window -> MUST stop after 1 click!
        {
            using var rig = new HeadlessTestRig();
            var firstField = new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Edit", Name = "FirstName", HasFocus = false,
                ScreenX = 300, ScreenY = 200, ScreenW = 220, ScreenH = 30, ClickScreenX = 410, ClickScreenY = 215
            };
            var lowerField = new UiElementInfo
            {
                Id = 2, WindowHandle = 1001, ControlType = "Edit", Name = "LastName", HasFocus = false,
                ScreenX = 300, ScreenY = 240, ScreenW = 220, ScreenH = 30, ClickScreenX = 410, ClickScreenY = 255
            };
            rig.Inspection.Elements.AddRange(new[] { firstField, lowerField });

            rig.Input.OnAction = act =>
            {
                if (act.Kind == "click")
                {
                    firstField.HasFocus = false;
                    lowerField.HasFocus = true; // Another field 40px lower received focus!
                }
            };

            var res = await rig.CallMcpToolAsync("desktop_type", new
            {
                element_name = "FirstName",
                control_type = "Edit",
                text = "Alice",
                clear_first = true,
                press_enter = true,
                use_clipboard = false,
                see_after = false
            });

            AssertEx.True(res.IsError, $"Focusing another field 40px lower must abort typing: {res.Text}");
            AssertEx.Contains("FOCUS_MISMATCH", res.Text, "Expected FOCUS_MISMATCH error");
            AssertEx.Equal(1, rig.Input.Actions.Count, "40px lower focus case must stop after exactly 1 click (0 Ctrl+A/Backspace/type/Enter)");
            AssertEx.Equal("click", rig.Input.Actions[0].Kind, "Only the initial focus click is allowed");
        }

        // C. Coordinate-only click when another field 40px lower gets focus (regression check that +/-48px slop is removed!)
        {
            using var rig = new HeadlessTestRig();
            var lowerField = new UiElementInfo
            {
                Id = 2, WindowHandle = 1001, ControlType = "Edit", Name = "LowerField", HasFocus = false,
                ScreenX = 300, ScreenY = 240, ScreenW = 220, ScreenH = 30, ClickScreenX = 410, ClickScreenY = 255
            };
            rig.Inspection.Elements.Add(lowerField);
            rig.Input.OnAction = act =>
            {
                if (act.Kind == "click")
                    lowerField.HasFocus = true;
            };

            var res = await rig.CallMcpToolAsync("desktop_type", new
            {
                x = 410,
                y = 215,
                text = "Alice",
                clear_first = true,
                press_enter = true,
                use_clipboard = false,
                see_after = false
            });

            AssertEx.True(res.IsError, $"Coordinate target outside focused field 40px lower must abort: {res.Text}");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Coordinate focus mismatch must stop after 1 click");
        }

        // D. Valid success positive control: clicking original field focuses THAT field -> completes Ctrl+A, Backspace, typing, Enter!
        {
            using var rig = new HeadlessTestRig();
            var firstField = new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Edit", Name = "FirstName", HasFocus = false,
                ScreenX = 300, ScreenY = 200, ScreenW = 220, ScreenH = 30, ClickScreenX = 410, ClickScreenY = 215
            };
            var lowerField = new UiElementInfo
            {
                Id = 2, WindowHandle = 1001, ControlType = "Edit", Name = "LastName", HasFocus = false,
                ScreenX = 300, ScreenY = 240, ScreenW = 220, ScreenH = 30, ClickScreenX = 410, ClickScreenY = 255
            };
            rig.Inspection.Elements.AddRange(new[] { firstField, lowerField });
            rig.Input.OnAction = act =>
            {
                if (act.Kind == "click" && act.Y == 215)
                {
                    firstField.HasFocus = true;
                    lowerField.HasFocus = false;
                }
            };

            var okRes = await rig.CallMcpToolAsync("desktop_type", new
            {
                element_name = "FirstName",
                control_type = "Edit",
                text = "Alice",
                clear_first = true,
                press_enter = true,
                use_clipboard = false,
                see_after = false
            });

            AssertEx.False(okRes.IsError, $"Valid typing into focused original field must succeed: {okRes.Text}");
            AssertEx.True(rig.Input.Actions.Any(a => a.Kind == "keys" && a.Text == "Ctrl+A"), "Expected Ctrl+A");
            AssertEx.True(rig.Input.Actions.Any(a => a.Kind == "keys" && a.Text == "Backspace"), "Expected Backspace");
            AssertEx.True(rig.Input.Actions.Any(a => a.Kind == "type" && a.Text == "Alice"), "Expected typed text");
            AssertEx.True(rig.Input.Actions.Any(a => a.Kind == "keys" && a.Text == "Enter"), "Expected Enter");
        }
    }

    static async Task ReplacementCheckbox_IdenticalAutomationId_AndAbsentIds_BlockEnter_WithStableControlPositiveCaseAsync()
    {
        // A. Replacement checkbox with IDENTICAL Name, bounds, AND AutomationId (no manually supplied RuntimeId) -> blocked, 0 Enter!
        {
            using var rig = new HeadlessTestRig();
            var origChk = new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", AutomationId = "chkSame", ToggleState = "unchecked",
                ScreenX = 420, ScreenY = 200, ScreenW = 90, ScreenH = 26, ClickScreenX = 465, ClickScreenY = 213
            };
            rig.Inspection.Elements.Add(origChk);
            rig.Input.OnAction = a =>
            {
                if (a.Kind == "click")
                {
                    rig.Inspection.Elements.Clear();
                    rig.Inspection.Elements.Add(new UiElementInfo
                    {
                        Id = 9, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", AutomationId = "chkSame", ToggleState = "checked",
                        ScreenX = 420, ScreenY = 200, ScreenW = 90, ScreenH = 26, ClickScreenX = 465, ClickScreenY = 213
                    });
                }
            };

            var res = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "ensure_checked", element_name = "Alerts", control_type = "CheckBox", @checked = true, timeout_ms = 250 },
                    new { action = "press_keys", keys = "Enter" }
                }
            });
            AssertEx.True(res.IsError, $"Replacement checkbox with identical AutomationId must fail verification: {res.Text}");
            AssertEx.False(res.Text.Contains("[verified]"), "Must not report [verified]");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Must stop after 1 click and never press Enter");
        }

        // B. Replacement checkbox with BOTH AutomationId and manual RuntimeId absent -> blocked, 0 Enter!
        {
            using var rig = new HeadlessTestRig();
            var origChk = new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", ToggleState = "unchecked",
                ScreenX = 420, ScreenY = 200, ScreenW = 90, ScreenH = 26, ClickScreenX = 465, ClickScreenY = 213
            };
            rig.Inspection.Elements.Add(origChk);
            rig.Input.OnAction = a =>
            {
                if (a.Kind == "click")
                {
                    rig.Inspection.Elements.Clear();
                    rig.Inspection.Elements.Add(new UiElementInfo
                    {
                        Id = 9, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", ToggleState = "checked",
                        ScreenX = 420, ScreenY = 200, ScreenW = 90, ScreenH = 26, ClickScreenX = 465, ClickScreenY = 213
                    });
                }
            };

            var res = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "ensure_checked", element_name = "Alerts", control_type = "CheckBox", @checked = true, timeout_ms = 250 },
                    new { action = "press_keys", keys = "Enter" }
                }
            });
            AssertEx.True(res.IsError, $"Replacement checkbox with both IDs absent must fail verification: {res.Text}");
            AssertEx.False(res.Text.Contains("[verified]"), "Must not report [verified]");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Must stop after 1 click and never press Enter");
        }

        // C. Provider omits RuntimeId completely (AssignSyntheticRuntimeIds = false) AND AutomationId is absent without corroborating near_text -> blocked as TARGET_AMBIGUOUS!
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.AssignSyntheticRuntimeIds = false;
            var origChk = new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", ToggleState = "unchecked",
                ScreenX = 420, ScreenY = 200, ScreenW = 90, ScreenH = 26, ClickScreenX = 465, ClickScreenY = 213
            };
            rig.Inspection.Elements.Add(origChk);
            rig.Input.OnAction = a =>
            {
                if (a.Kind == "click")
                {
                    rig.Inspection.Elements.Clear();
                    rig.Inspection.Elements.Add(new UiElementInfo
                    {
                        Id = 9, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", ToggleState = "checked",
                        ScreenX = 420, ScreenY = 200, ScreenW = 90, ScreenH = 26, ClickScreenX = 465, ClickScreenY = 213
                    });
                }
            };

            var res = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "ensure_checked", element_name = "Alerts", control_type = "CheckBox", @checked = true, timeout_ms = 250 },
                    new { action = "press_keys", keys = "Enter" }
                }
            });
            AssertEx.True(res.IsError, $"Uncorroborated ID-less control must not falsely confirm: {res.Text}");
            AssertEx.Contains("TARGET_AMBIGUOUS", res.Text, "Expected TARGET_AMBIGUOUS when both RuntimeId and AutomationId are absent");
            AssertEx.False(res.Text.Contains("[verified]"), "Must not report [verified]");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Must stop after 1 click and never press Enter");
        }

        // D. Valid stable-control positive control: same control toggles to checked -> verified and presses Enter once!
        {
            using var rig = new HeadlessTestRig();
            var stableChk = new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", AutomationId = "chkSame", ToggleState = "unchecked",
                ScreenX = 420, ScreenY = 200, ScreenW = 90, ScreenH = 26, ClickScreenX = 465, ClickScreenY = 213
            };
            rig.Inspection.Elements.Add(stableChk);
            rig.Input.OnAction = a =>
            {
                if (a.Kind == "click")
                    stableChk.ToggleState = "checked";
            };

            var okRes = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "ensure_checked", element_name = "Alerts", control_type = "CheckBox", @checked = true, timeout_ms = 250 },
                    new { action = "press_keys", keys = "Enter" }
                }
            });
            AssertEx.False(okRes.IsError, $"Stable control toggling in place must succeed: {okRes.Text}");
            AssertEx.Contains("[verified]", okRes.Text, "Stable control must report [verified]");
            AssertEx.Equal(2, rig.Input.Actions.Count, "Stable control must click once and press Enter once");
            AssertEx.True(rig.Input.Actions[1].Kind == "keys" && rig.Input.Actions[1].Text == "Enter", "Expected Enter after verified toggle");
        }
    }

    static async Task OcrFailureAfterSuccessfulDxgiCapture_BlocksTextAbsent_WithCompleteOcrPositiveCaseAsync()
    {
        // A. OCR recognition failure AFTER successful "DXGI" capture -> text_absent MUST fail and stop batch (0 Enter)!
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.CaptureBackendName = "DXGI";
            rig.Inspection.FailOcr = false;
            rig.Inspection.SimulatedOcrCompleteness = OcrCompleteness.Failed;
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Submit",
                ScreenX = 200, ScreenY = 200, ScreenW = 90, ScreenH = 32, ClickScreenX = 245, ClickScreenY = 216
            });
            rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Loading...", 220, 260));

            var res = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "click", element_name = "Submit", control_type = "Button", expect = new { text_absent = "Loading...", timeout_ms = 200 } },
                    new { action = "press_keys", keys = "Enter" }
                }
            });

            AssertEx.True(res.IsError, $"OCR recognition failure with DXGI backend must NOT prove text_absent: {res.Text}");
            AssertEx.Contains("OCR_FAILED", res.Text, "Expected explicit OCR_FAILED explanation");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Must stop batch after failed text_absent and never press Enter");
        }

        // B. Partial OCR after successful "DXGI" capture -> text_absent MUST fail and stop batch (0 Enter)!
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.CaptureBackendName = "DXGI";
            rig.Inspection.SimulatedOcrCompleteness = OcrCompleteness.Partial;
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Submit",
                ScreenX = 200, ScreenY = 200, ScreenW = 90, ScreenH = 32, ClickScreenX = 245, ClickScreenY = 216
            });

            var res = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "click", element_name = "Submit", control_type = "Button", expect = new { text_absent = "Loading...", timeout_ms = 200 } },
                    new { action = "press_keys", keys = "Enter" }
                }
            });

            AssertEx.True(res.IsError, $"Partial OCR must NOT prove text_absent: {res.Text}");
            AssertEx.Contains("OCR_PARTIAL", res.Text, "Expected explicit OCR_PARTIAL explanation");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Must stop batch after partial OCR and never press Enter");
        }

        // C. Valid positive control: Complete OCR with DXGI backend where "Loading..." genuinely disappears -> verifies and presses Enter!
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.CaptureBackendName = "DXGI";
            rig.Inspection.SimulatedOcrCompleteness = null; // Complete
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Submit",
                ScreenX = 200, ScreenY = 200, ScreenW = 90, ScreenH = 32, ClickScreenX = 245, ClickScreenY = 216
            });
            rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Loading...", 220, 260));
            rig.Input.OnAction = a =>
            {
                if (a.Kind == "click")
                    rig.Inspection.OcrLines.Clear();
            };

            var okRes = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "click", element_name = "Submit", control_type = "Button", expect = new { text_absent = "Loading...", timeout_ms = 250 } },
                    new { action = "press_keys", keys = "Enter" }
                }
            });

            AssertEx.False(okRes.IsError, $"Complete OCR proving text_absent should succeed: {okRes.Text}");
            AssertEx.Contains("[verified]", okRes.Text, "Expected [verified]");
            AssertEx.Equal(2, rig.Input.Actions.Count, "Expected 1 click + 1 Enter");
        }
    }

    static async Task ClipboardReplacedDuringDelay_AndRejectedKeyUpRetry_WithValidPositiveCasesAsync()
    {
        // A. Clipboard replaced during the 18ms paste delay -> aborts WITHOUT Ctrl+V, WITHOUT Enter, leaving replacement clipboard untouched!
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Edit", Name = "Notes", HasFocus = true,
                ScreenX = 300, ScreenY = 200, ScreenW = 400, ScreenH = 120, ClickScreenX = 500, ClickScreenY = 260
            });
            rig.Input.ClipboardText = "OriginalUserClip";
            string payload = new string('Z', 64);

            rig.Clock.AsyncDelayHook = (ms, _) =>
            {
                if (ms == 18 && rig.Input.ClipboardText == payload)
                    rig.Input.ClipboardText = "ExternalReplacementClip";
                return Task.CompletedTask;
            };

            var res = await rig.CallMcpToolAsync("desktop_type", new
            {
                element_name = "Notes",
                text = payload,
                use_clipboard = true,
                press_enter = true,
                see_after = false
            });

            AssertEx.True(res.IsError, $"Mid-delay clipboard replacement must abort paste: {res.Text}");
            AssertEx.Contains("CLIPBOARD_OWNERSHIP_LOST", res.Text, "Expected CLIPBOARD_OWNERSHIP_LOST");
            AssertEx.False(rig.Input.Actions.Any(a => a.Kind == "keys" && a.Text == "Ctrl+V"), "Must NOT dispatch Ctrl+V after clipboard ownership lost");
            AssertEx.False(rig.Input.Actions.Any(a => a.Kind == "keys" && a.Text == "Enter"), "Must NOT dispatch Enter after clipboard ownership lost");
            AssertEx.False(rig.Input.Actions.Any(a => a.Kind == "type"), "Must NOT fall back to direct typing after clipboard abort");
            AssertEx.Equal("ExternalReplacementClip", rig.Input.ClipboardText, "External replacement clipboard must remain untouched");
        }

        // B. Valid clipboard paste positive control (no mid-delay replacement -> Ctrl+V + Enter + prior clipboard restored!)
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Edit", Name = "Notes", HasFocus = true,
                ScreenX = 300, ScreenY = 200, ScreenW = 400, ScreenH = 120, ClickScreenX = 500, ClickScreenY = 260
            });
            rig.Input.ClipboardText = "OriginalUserClip";
            string payload = new string('Z', 64);

            var okRes = await rig.CallMcpToolAsync("desktop_type", new
            {
                element_name = "Notes",
                text = payload,
                use_clipboard = true,
                press_enter = true,
                see_after = false
            });

            AssertEx.False(okRes.IsError, $"Valid clipboard paste must succeed: {okRes.Text}");
            AssertEx.True(rig.Input.Actions.Any(a => a.Kind == "keys" && a.Text == "Ctrl+V"), "Expected Ctrl+V");
            AssertEx.True(rig.Input.Actions.Any(a => a.Kind == "keys" && a.Text == "Enter"), "Expected Enter");
            AssertEx.Equal("OriginalUserClip", rig.Input.ClipboardText, "Prior user clipboard must be restored");
        }

        // C. Rejected KEYEVENTF_KEYUP fails PressKeysAsync honestly AND keeps stuck keys tracked so subsequent ReleaseAllStuckInputs() retries them!
        {
            using var engine = new InputEngine { SmoothCursorGlide = false };
            bool rejectKeyUps = true;
            var acceptedKeyUpVks = new List<ushort>();
            int rejectedKeyUpAttempts = 0;

            engine.RawSendInputOverride = inputs =>
            {
                uint sentCount = 0;
                foreach (var inp in inputs)
                {
                    if (inp.type == Win32.INPUT_KEYBOARD && (inp.U.ki.dwFlags & Win32.KEYEVENTF_KEYUP) != 0)
                    {
                        if (rejectKeyUps)
                        {
                            rejectedKeyUpAttempts++;
                            return 0; // Simulate OS/UIPI rejecting key-up!
                        }
                        acceptedKeyUpVks.Add(inp.U.ki.wVk);
                    }
                    sentCount++;
                }
                return sentCount;
            };

            bool threwOnRejectedKeyUp = false;
            try
            {
                await engine.PressKeysAsync("Ctrl+A", CancellationToken.None);
            }
            catch (InputDeliveryException)
            {
                threwOnRejectedKeyUp = true;
            }

            AssertEx.True(threwOnRejectedKeyUp, "Rejected key-up MUST throw InputDeliveryException instead of returning success");
            AssertEx.True(rejectedKeyUpAttempts >= 2, "Expected rejected key-up attempts during release + finally cleanup");
            AssertEx.Equal(0, acceptedKeyUpVks.Count, "No key-ups should have succeeded while rejected");

            // Now allow key-ups and call ReleaseAllStuckInputs() -> MUST retry BOTH Ctrl (0x11) and A (0x41)!
            rejectKeyUps = false;
            engine.ReleaseAllStuckInputs();

            AssertEx.True(acceptedKeyUpVks.Contains(0x11), "Subsequent ReleaseAllStuckInputs must retry stuck Ctrl key-up");
            AssertEx.True(acceptedKeyUpVks.Contains(0x41), "Subsequent ReleaseAllStuckInputs must retry stuck A key-up");

            // Once released, a further ReleaseAllStuckInputs call must emit 0 additional events!
            acceptedKeyUpVks.Clear();
            engine.ReleaseAllStuckInputs();
            AssertEx.Equal(0, acceptedKeyUpVks.Count, "Stuck keys must clear after successful retry release");
        }

        // D. Valid PressKeysAsync positive control (all key-ups succeed cleanly and leave 0 stuck keys!)
        {
            using var engine = new InputEngine { SmoothCursorGlide = false };
            var releasedVks = new List<ushort>();
            engine.RawSendInputOverride = inputs =>
            {
                foreach (var inp in inputs)
                {
                    if (inp.type == Win32.INPUT_KEYBOARD && (inp.U.ki.dwFlags & Win32.KEYEVENTF_KEYUP) != 0)
                        releasedVks.Add(inp.U.ki.wVk);
                }
                return (uint)inputs.Length;
            };

            await engine.PressKeysAsync("Ctrl+A", CancellationToken.None);
            AssertEx.True(releasedVks.Contains(0x11) && releasedVks.Contains(0x41), "Normal PressKeysAsync must release Ctrl and A");
            releasedVks.Clear();
            engine.ReleaseAllStuckInputs();
            AssertEx.Equal(0, releasedVks.Count, "No stuck keys should remain after clean PressKeysAsync");
        }
    }

    static async Task StandaloneTypeExpect_EmptyClickTargetPreflight_AndSemanticWaitDeadline_WithValidPositiveCasesAsync()
    {
        // A. Standalone desktop_type MUST evaluate expect (rejecting impossible expect, passing valid expect)
        {
            using var rig = new HeadlessTestRig();
            var notes = new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Edit", Name = "Notes", Value = "", HasFocus = true,
                ScreenX = 300, ScreenY = 200, ScreenW = 300, ScreenH = 30, ClickScreenX = 450, ClickScreenY = 215
            };
            rig.Inspection.Elements.Add(notes);
            rig.Input.OnAction = a =>
            {
                if (a.Kind == "type") notes.Value = a.Text;
            };

            var badExpect = await rig.CallMcpToolAsync("desktop_type", new
            {
                element_name = "Notes",
                text = "hello",
                use_clipboard = false,
                expect = new { element_name = "ImpossibleNeverExists", timeout_ms = 200 },
                see_after = false
            });
            AssertEx.True(badExpect.IsError, $"Standalone desktop_type must fail on impossible expect: {badExpect.Text}");
            AssertEx.Contains("POSTCONDITION_FAILED", badExpect.Text, "Expected POSTCONDITION_FAILED on standalone desktop_type");

            var goodExpect = await rig.CallMcpToolAsync("desktop_type", new
            {
                element_name = "Notes",
                text = "hello",
                use_clipboard = false,
                expect = new { value = "hello", timeout_ms = 200 },
                see_after = false
            });
            AssertEx.False(goodExpect.IsError, $"Standalone desktop_type with satisfied expect must succeed: {goodExpect.Text}");
            AssertEx.Contains("[verified]", goodExpect.Text, "Expected [verified] on satisfied standalone desktop_type expect");
        }

        // B. Empty click target MUST fail batch preflight BEFORE earlier Tab executes (plus valid positive control!)
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Save",
                ScreenX = 300, ScreenY = 300, ScreenW = 90, ScreenH = 32, ClickScreenX = 345, ClickScreenY = 316
            });

            var emptyNameBatch = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "press_keys", keys = "Tab" },
                    new { action = "click", element_name = "" }
                }
            });
            AssertEx.True(emptyNameBatch.IsError, $"Empty element_name click target must fail preflight: {emptyNameBatch.Text}");
            AssertEx.Contains("BATCH_INVALID", emptyNameBatch.Text, "Expected BATCH_INVALID preflight error");
            AssertEx.Equal(0, rig.Input.Actions.Count, "Tab MUST NOT execute before empty click target fails preflight");

            var whitespaceTextBatch = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "press_keys", keys = "Tab" },
                    new { action = "click", text = "   " }
                }
            });
            AssertEx.True(whitespaceTextBatch.IsError, $"Whitespace text click target must fail preflight: {whitespaceTextBatch.Text}");
            AssertEx.Contains("BATCH_INVALID", whitespaceTextBatch.Text, "Expected BATCH_INVALID preflight error");
            AssertEx.Equal(0, rig.Input.Actions.Count, "Tab MUST NOT execute before whitespace click target fails preflight");

            // Valid positive control: non-empty click target runs Tab then Save!
            var validBatch = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "press_keys", keys = "Tab" },
                    new { action = "click", element_name = "Save", control_type = "Button" }
                }
            });
            AssertEx.False(validBatch.IsError, $"Valid Tab + Save batch must succeed: {validBatch.Text}");
            AssertEx.Equal(2, rig.Input.Actions.Count, "Expected Tab + Save click");
            AssertEx.True(rig.Input.Actions[0].Kind == "keys" && rig.Input.Actions[0].Text == "Tab", "Expected Tab first");
            AssertEx.True(rig.Input.Actions[1].Kind == "click" && rig.Input.Actions[1].X == 345, "Expected Save click second");
        }

        // C. 200ms semantic desktop_wait_for MUST reject a match reported at 300ms (plus valid match at 150ms positive control!)
        {
            using var rigLate = new HeadlessTestRig();
            bool injectedLate = false;
            rigLate.Inspection.OnBeforeLiveQuery = () =>
            {
                if (!injectedLate)
                {
                    injectedLate = true;
                    rigLate.Clock.Advance(300); // Observation finishes at 300ms > 200ms timeout!
                    rigLate.Inspection.Elements.Add(new UiElementInfo
                    {
                        Id = 5, WindowHandle = 1001, ControlType = "Text", Name = "SlowBanner",
                        ScreenX = 200, ScreenY = 200, ScreenW = 160, ScreenH = 26, ClickScreenX = 280, ClickScreenY = 213
                    });
                }
            };

            var lateRes = await rigLate.CallMcpToolAsync("desktop_wait_for", new
            {
                element_name = "SlowBanner",
                timeout_ms = 200,
                see_after = false
            });
            AssertEx.True(lateRes.IsError, $"200ms semantic wait must reject match reported at 300ms: {lateRes.Text}");
            AssertEx.Contains("WAIT_TIMEOUT", lateRes.Text, "Expected WAIT_TIMEOUT when match is observed after deadline");

            using var rigOnTime = new HeadlessTestRig();
            bool injectedOnTime = false;
            rigOnTime.Inspection.OnBeforeLiveQuery = () =>
            {
                if (!injectedOnTime)
                {
                    injectedOnTime = true;
                    rigOnTime.Clock.Advance(150); // Observation finishes at 150ms <= 200ms timeout!
                    rigOnTime.Inspection.Elements.Add(new UiElementInfo
                    {
                        Id = 5, WindowHandle = 1001, ControlType = "Text", Name = "SlowBanner",
                        ScreenX = 200, ScreenY = 200, ScreenW = 160, ScreenH = 26, ClickScreenX = 280, ClickScreenY = 213
                    });
                }
            };

            var onTimeRes = await rigOnTime.CallMcpToolAsync("desktop_wait_for", new
            {
                element_name = "SlowBanner",
                timeout_ms = 200,
                see_after = false
            });
            AssertEx.False(onTimeRes.IsError, $"200ms semantic wait must accept match observed at 150ms: {onTimeRes.Text}");
            AssertEx.Contains("matched", onTimeRes.Text, "Expected matched message for on-time wait");
        }
    }

    static async Task DropDuringLookup()
    {
        foreach (bool drop in new[] { false, true })
        {
            using var rig = new HeadlessTestRig();
            using var release = new ManualResetEventSlim(false);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Inspection.Elements.Add(new UiElementInfo {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Save",
                AutomationId = "save", ScreenX = 420, ScreenY = 200,
                ScreenW = 90, ScreenH = 26, ClickScreenX = 465, ClickScreenY = 213
            });
            rig.Inspection.DirectInvokeHandler = (_, _) => (true, "Invoke");
            rig.Inspection.OnBeforeLiveQuery = () => {
                entered.TrySetResult();
                if (!release.Wait(5000)) throw new TimeoutException("Fixture stalled");
            };
            string name = $"DeepLink.Tests.SyncLookup.{Guid.NewGuid():N}";
            using var server = new NamedPipeServer(rig.Controller, name);
            server.Start();
            using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(1800);
            var req = new IpcRequest {
                ProtocolVersion = IpcProtocol.CurrentSafetyProtocolVersion,
                ClientId = "review", RequestId = "click", TimeoutMs = 15000,
                Command = "click",
                Args = JsonSerializer.SerializeToElement(new {
                    element_name = "Save", control_type = "Button",
                    direct_uia = true, see_after = false
                })
            };
            await client.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(req) + "\n"));
            await client.FlushAsync();
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                if (drop) client.Dispose();
                await Task.Delay(220);
            }
            finally { release.Set(); }
            if (!drop)
            {
                using var reader = new StreamReader(client);
                var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
                using var json = JsonDocument.Parse(line!);
                AssertEx.True(json.RootElement.GetProperty("ok").GetBoolean(), "Valid reply");
            }
            else
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (rig.Controller.State != SessionState.Idle && sw.ElapsedMilliseconds < 2000)
                    await Task.Delay(20);
                AssertEx.Equal(SessionState.Idle, rig.Controller.State, "Wait for disconnect cleanup");
            }
            AssertEx.Equal(0, rig.Input.Actions.Count, "No mouse fallback");
            AssertEx.Equal(drop ? 0 : 1, rig.Inspection.DirectUiaActions.Count,
                $"Direct invokes after lookup, disconnected={drop}");
        }
    }

    static async Task ReusedIdWithoutRuntimeId()
    {
        using var rig = new HeadlessTestRig();
        rig.Inspection.AssignSyntheticRuntimeIds = false;
        UiElementInfo Checkbox(int id, string state) => new() {
            Id = id, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts",
            AutomationId = "chkSame", ToggleState = state, ScreenX = 420, ScreenY = 200,
            ScreenW = 90, ScreenH = 26, ClickScreenX = 465, ClickScreenY = 213
        };
        rig.Inspection.Elements.Add(Checkbox(1, "unchecked"));
        rig.Input.OnAction = a => {
            if (a.Kind != "click") return;
            rig.Inspection.Elements.Clear();
            rig.Inspection.Elements.Add(Checkbox(9, "checked"));
        };
        var result = await rig.CallMcpToolAsync("desktop_run_actions", new {
            screenshot_after = false,
            steps = new object[] {
                new { action = "ensure_checked", element_name = "Alerts",
                      control_type = "CheckBox", @checked = true, timeout_ms = 250 },
                new { action = "press_keys", keys = "Enter" }
            }
        });
        AssertEx.True(result.IsError, result.Text);
        AssertEx.False(result.Text.Contains("[verified]"), "Replacement was not proof");
        AssertEx.False(rig.Input.Actions.Any(a => a.Kind == "keys"), "No Enter");
        AssertEx.True(rig.Input.Actions.Count <= 1, "At most one click");
    }

    static async Task AnchoredStableControlWithoutRuntimeId_VerifiesAndContinuesAsync()
    {
        // Positive case without RuntimeId: independent stable row anchor ("Warehouse 2") links the state transition
        // to the intended logical row, so ensure_checked verifies and proceeds to Enter!
        // Negative companion: if the row anchor vanishes after the click, it halts without Enter.
        foreach (bool loseAnchor in new[] { false, true })
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.AssignSyntheticRuntimeIds = false;

            var row1Label = new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Text", Name = "Warehouse 1",
                ScreenX = 140, ScreenY = 196, ScreenW = 120, ScreenH = 24, ClickScreenX = 200, ClickScreenY = 208
            };
            var row2Label = new UiElementInfo
            {
                Id = 2, WindowHandle = 1001, ControlType = "Text", Name = "Warehouse 2",
                ScreenX = 140, ScreenY = 276, ScreenW = 120, ScreenH = 24, ClickScreenX = 200, ClickScreenY = 288
            };
            var row1Chk = new UiElementInfo
            {
                Id = 3, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", AutomationId = "chkAlerts",
                ToggleState = "checked", ScreenX = 420, ScreenY = 196, ScreenW = 90, ScreenH = 26, ClickScreenX = 465, ClickScreenY = 209
            };
            var row2Chk = new UiElementInfo
            {
                Id = 4, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", AutomationId = "chkAlerts",
                ToggleState = "unchecked", ScreenX = 420, ScreenY = 276, ScreenW = 90, ScreenH = 26, ClickScreenX = 465, ClickScreenY = 289
            };
            rig.Inspection.Elements.AddRange(new[] { row1Label, row2Label, row1Chk, row2Chk });

            rig.Input.OnAction = a =>
            {
                if (a.Kind != "click" || a.X != 465 || a.Y != 289) return;
                row2Chk.ToggleState = "checked";
                if (loseAnchor)
                    rig.Inspection.Elements.Remove(row2Label);
            };

            var res = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                ocr = false,
                steps = new object[]
                {
                    new { action = "ensure_checked", element_name = "Alerts", control_type = "CheckBox",
                          near_text = "Warehouse 2", @checked = true, timeout_ms = 250 },
                    new { action = "press_keys", keys = "Enter" }
                }
            });

            if (!loseAnchor)
            {
                AssertEx.False(res.IsError, $"Stable anchored control without RuntimeId must succeed: {res.Text}");
                AssertEx.Contains("[verified]", res.Text, "Expected [verified] with stable row anchor");
                AssertEx.Equal("checked", row2Chk.ToggleState, "Row 2 checkbox must be checked");
                AssertEx.Equal(2, rig.Input.Actions.Count, "Expected 1 click + 1 Enter");
                AssertEx.True(rig.Input.Actions[1].Kind == "keys" && rig.Input.Actions[1].Text == "Enter", "Expected Enter");
            }
            else
            {
                AssertEx.True(res.IsError, $"Losing row anchor without RuntimeId must halt: {res.Text}");
                AssertEx.False(res.Text.Contains("[verified]"), "Must not report [verified] when anchor vanished");
                AssertEx.Equal(1, rig.Input.Actions.Count, "Must stop after 1 click without pressing Enter");
            }
        }
    }

    static async Task VerifyIndependentEvidence(string mode)
    {
        using var rig = new HeadlessTestRig();
        rig.Inspection.AssignSyntheticRuntimeIds = false;
        UiElementInfo Box(int id, string state) => new() {
            Id = id, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts",
            AutomationId = "chkSame", ToggleState = state, ScreenX = 420, ScreenY = 200,
            ScreenW = 90, ScreenH = 26, ClickScreenX = 465, ClickScreenY = 213
        };
        UiElementInfo Row() => new() {
            Id = 7, WindowHandle = 1001, ControlType = "Text", Name = "Warehouse 2",
            ScreenX = 140, ScreenY = 200, ScreenW = 90, ScreenH = 26,
            ClickScreenX = 185, ClickScreenY = 213
        };
        var original = Box(1, "unchecked");
        rig.Inspection.Elements.Add(original);
        if (mode == "stable") rig.Inspection.Elements.Add(Row());
        rig.Input.OnAction = a => {
            if (a.Kind != "click" || a.X != 465 || a.Y != 213) return;
            if (mode == "stable") { original.ToggleState = "checked"; return; }
            rig.Inspection.Elements.Clear();
            rig.Inspection.Elements.Add(Box(9, "checked"));
            if (mode == "late") rig.Inspection.Elements.Add(Row());
        };
        object step = mode switch {
            "self" => new { action = "ensure_checked", element_name = "Alerts",
                control_type = "CheckBox", near_text = "Alerts", @checked = true, timeout_ms = 250 },
            "implicit" => new { action = "click", element_name = "Alerts", control_type = "CheckBox" },
            _ => new { action = "click", element_name = "Alerts", control_type = "CheckBox",
                expect = new { @checked = true, timeout_ms = 250,
                    near_text = mode == "expect-self" ? "Alerts" : "Warehouse 2" } }
        };
        var result = await rig.CallMcpToolAsync("desktop_run_actions", new {
            screenshot_after = false,
            steps = new object[] { step, new { action = "press_keys", keys = "Enter" } }
        });
        var actions = rig.Input.Actions;
        var verified = result.Text.Contains("[verified]");
        var enter = actions.Count(a => a.Kind == "keys" && a.Text == "Enter");
        Console.WriteLine($"{mode} error={result.IsError} verified={verified} Enter={enter}");
        AssertEx.True(actions.Count(a => a.Kind == "click") <= 1, "Never repeat the click");
        if (mode == "stable")
        {
            AssertEx.True(!result.IsError && verified && enter == 1 &&
                original.ToggleState == "checked", result.Text);
            return;
        }
        AssertEx.False(verified, "Replacement state cannot verify the original control");
        if (mode != "implicit")
            AssertEx.True(result.IsError && enter == 0, "Unproven requirement must block Enter");
    }

    static async Task OcrSelfLabelExcluded_SeparateSameTextLabelAllowed_AndUnrelatedWindowDoesNotVerifyCheckboxAsync()
    {
        // A. OCR of the checkbox's OWN label overlapping its bounds MUST be excluded as an independent anchor!
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.AssignSyntheticRuntimeIds = false;
            var orig = new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", AutomationId = "chkSame",
                ToggleState = "unchecked", ScreenX = 420, ScreenY = 200, ScreenW = 90, ScreenH = 26,
                ClickScreenX = 465, ClickScreenY = 213
            };
            rig.Inspection.Elements.Add(orig);
            // OCR text "Alerts" rendered directly on top of the checkbox's own bounds (420..510, 200..226)
            rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Alerts", 435, 204));
            rig.Input.OnAction = a =>
            {
                if (a.Kind != "click") return;
                rig.Inspection.Elements.Clear();
                rig.Inspection.Elements.Add(new UiElementInfo
                {
                    Id = 9, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", AutomationId = "chkSame",
                    ToggleState = "checked", ScreenX = 420, ScreenY = 200, ScreenW = 90, ScreenH = 26,
                    ClickScreenX = 465, ClickScreenY = 213
                });
            };

            var res = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "click", element_name = "Alerts", control_type = "CheckBox",
                          expect = new { @checked = true, near_text = "Alerts", timeout_ms = 250 } },
                    new { action = "press_keys", keys = "Enter" }
                }
            });
            AssertEx.True(res.IsError, $"OCR over checkbox's own bounds must NOT verify replacement: {res.Text}");
            AssertEx.False(res.Text.Contains("[verified]"), "Must not report [verified]");
            AssertEx.Equal(0, rig.Input.Actions.Count(a => a.Kind == "keys"), "Must block Enter");
        }

        // B. Separate row header in another column that happens to share the text "Alerts" is NOT falsely rejected by string comparison!
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.AssignSyntheticRuntimeIds = false;
            var separateColHeader = new UiElementInfo
            {
                Id = 7, WindowHandle = 1001, ControlType = "Text", Name = "Alerts",
                ScreenX = 140, ScreenY = 200, ScreenW = 90, ScreenH = 26, ClickScreenX = 185, ClickScreenY = 213
            };
            var orig = new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", AutomationId = "chkSame",
                ToggleState = "unchecked", ScreenX = 420, ScreenY = 200, ScreenW = 90, ScreenH = 26,
                ClickScreenX = 465, ClickScreenY = 213
            };
            rig.Inspection.Elements.AddRange(new[] { separateColHeader, orig });
            rig.Input.OnAction = a =>
            {
                if (a.Kind == "click" && a.X == 465 && a.Y == 213)
                    orig.ToggleState = "checked";
            };

            var res = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                ocr = false,
                steps = new object[]
                {
                    new { action = "click", element_name = "Alerts", control_type = "CheckBox",
                          expect = new { @checked = true, near_text = "Alerts", timeout_ms = 250 } },
                    new { action = "press_keys", keys = "Enter" }
                }
            });
            AssertEx.False(res.IsError, $"Distinct separate column label sharing text should verify stable checkbox: {res.Text}");
            AssertEx.Contains("[verified]", res.Text, "Expected [verified] with separate column label");
            AssertEx.Equal(1, rig.Input.Actions.Count(a => a.Kind == "keys" && a.Text == "Enter"), "Expected Enter");
        }

        // C. Unrelated window change during a plain checkbox click MUST NOT turn into [verified] proof of a checkbox transition!
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.AssignSyntheticRuntimeIds = false;
            var orig = new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", AutomationId = "chkSame",
                ToggleState = "unchecked", ScreenX = 420, ScreenY = 200, ScreenW = 90, ScreenH = 26,
                ClickScreenX = 465, ClickScreenY = 213
            };
            rig.Inspection.Elements.Add(orig);
            rig.Input.OnAction = a =>
            {
                if (a.Kind != "click") return;
                // Unrelated notification window opens and even takes foreground while checkbox never verified!
                foreach (var w in rig.Inspection.Windows) w.IsForeground = false;
                rig.Inspection.Windows.Add(new WindowInfoDto
                {
                    Handle = 8888, Title = "Background Toast", ProcessName = "toast", ProcessId = 8888,
                    MonitorIndex = 1, IsForeground = true, X = 1200, Y = 700, Width = 300, Height = 120
                });
            };

            var res = await rig.CallMcpToolAsync("desktop_click", new
            {
                element_name = "Alerts",
                control_type = "CheckBox",
                see_after = false
            });
            AssertEx.False(res.IsError, res.Text);
            AssertEx.False(res.Text.Contains("[verified]"), $"Unrelated window change must NOT verify a checkbox click: {res.Text}");
            AssertEx.Contains("[executed_unverified]", res.Text, "Expected [executed_unverified] on unconfirmed checkbox click");
        }

        // D. A newly visible label after click STILL succeeds when requested as an expect result (not proving pre-click control identity)!
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.AssignSyntheticRuntimeIds = false;
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "LoadRow",
                ScreenX = 420, ScreenY = 200, ScreenW = 90, ScreenH = 26, ClickScreenX = 465, ClickScreenY = 213
            });
            rig.Input.OnAction = a =>
            {
                if (a.Kind == "click")
                {
                    rig.Inspection.Elements.Add(new UiElementInfo
                    {
                        Id = 7, WindowHandle = 1001, ControlType = "Text", Name = "Warehouse 2",
                        ScreenX = 140, ScreenY = 200, ScreenW = 90, ScreenH = 26, ClickScreenX = 185, ClickScreenY = 213
                    });
                }
            };

            var res = await rig.CallMcpToolAsync("desktop_click", new
            {
                element_name = "LoadRow",
                control_type = "Button",
                expect = new { element_name = "Warehouse 2", timeout_ms = 250 },
                see_after = false
            });
            AssertEx.False(res.IsError, $"Newly visible requested result label must still succeed: {res.Text}");
            AssertEx.Contains("[verified]", res.Text, "Expected [verified] when requested result label appears");
        }
    }

    static async Task DenseRowAnchor42px_ResolvesUniqueRow_AndRejectsSameRowDuplicatesAsync()
    {
        // A. Dense 42px row spacing (reproducing real WinForms/WPF table density):
        //    near_text="Warehouse 2" MUST uniquely resolve Row 2 without pulling in Row 1 (39px above) or Row 3 (45px below)!
        {
            using var rig = new HeadlessTestRig();
            var rows = new List<UiElementInfo>();
            for (int i = 1; i <= 3; i++)
            {
                int rowY = 412 + (i - 1) * 42;
                rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine($"Warehouse {i}", 650, rowY + 3));
                var chk = new UiElementInfo
                {
                    Id = i, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts",
                    ToggleState = i == 1 ? "checked" : "unchecked",
                    ScreenX = 860, ScreenY = rowY, ScreenW = 110, ScreenH = 28,
                    ClickScreenX = 915, ClickScreenY = rowY + 14
                };
                rows.Add(chk);
                rig.Inspection.Elements.Add(chk);
            }

            rig.Input.OnAction = a =>
            {
                if (a.Kind == "click" && a.X == 915 && Math.Abs((a.Y ?? 0) - 468) <= 4)
                    rows[1].ToggleState = "checked";
            };

            var res = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = false,
                steps = new object[]
                {
                    new { action = "ensure_checked", element_name = "Alerts", control_type = "CheckBox", near_text = "Warehouse 1", @checked = true },
                    new { action = "ensure_checked", element_name = "Alerts", control_type = "CheckBox", near_text = "Warehouse 2", @checked = true }
                }
            });

            AssertEx.False(res.IsError, $"Dense 42px rows should resolve Warehouse 2 uniquely: {res.Text}");
            AssertEx.Contains("[skipped_already_satisfied]", res.Text, "Row 1 should be skipped");
            AssertEx.Contains("[verified]", res.Text, "Row 2 should be verified");
            AssertEx.Equal("checked", rows[1].ToggleState, "Row 2 must be checked");
            AssertEx.Equal("unchecked", rows[2].ToggleState, "Row 3 must remain untouched");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Expected exactly 1 click on Row 2");
        }

        // B. Genuine duplicate controls on the SAME row MUST STILL be rejected as TARGET_AMBIGUOUS with 0 clicks!
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Warehouse 2", 650, 457));
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Edit",
                ScreenX = 860, ScreenY = 454, ScreenW = 80, ScreenH = 28, ClickScreenX = 900, ClickScreenY = 468
            });
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 2, WindowHandle = 1001, ControlType = "Button", Name = "Edit",
                ScreenX = 960, ScreenY = 454, ScreenW = 80, ScreenH = 28, ClickScreenX = 1000, ClickScreenY = 468
            });

            var dupRes = await rig.CallMcpToolAsync("desktop_click", new
            {
                element_name = "Edit",
                control_type = "Button",
                near_text = "Warehouse 2",
                see_after = false
            });

            AssertEx.True(dupRes.IsError, $"Two identical buttons on the same row must still fail as ambiguous: {dupRes.Text}");
            AssertEx.Contains("TARGET_AMBIGUOUS", dupRes.Text, "Expected TARGET_AMBIGUOUS on same-row duplicates");
            AssertEx.Equal(0, rig.Input.Actions.Count, "Zero clicks allowed on same-row duplicates");
        }
    }

    public static async Task RunBenchmarksAsync()
    {
        foreach (var profile in new[] { SpeedProfile.Standard, SpeedProfile.Hyperdrive })
        {
            async Task<(double Ms, long OcrPx, long ReadBytes, int UiaScans, int ImageCount, int ResponseBytes, int TransportCalls, bool Failed)> RunOneAsync()
            {
                using var r = new HeadlessTestRig();
                r.Controller.SpeedProfile = profile;
                r.Controller.EnableNativeOcr = true;
                var box = Box(1, 196, "unchecked");
                r.Inspection.Elements.Add(box);
                r.Input.OnAction = a =>
                {
                    if (a.Kind == "click" && a.X == 465 && a.Y == 209)
                        box.ToggleState = "checked";
                };
                r.Inspection.ResetTelemetry();
                r.Transport.ResetTelemetry();

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var result = await r.CallMcpToolAsync("desktop_run_actions", new
                {
                    screenshot_after = true,
                    include_image = false,
                    changes_only = true,
                    ocr = false,
                    steps = new object[]
                    {
                        new { action = "ensure_checked", element_name = "Alerts", control_type = "CheckBox", @checked = true }
                    }
                });
                sw.Stop();

                var content = result.Raw["result"]!["content"]!.AsArray();
                int imgCount = content.Count(x => x?["type"]?.ToString() == "image");
                int respBytes = System.Text.Encoding.UTF8.GetByteCount(result.Raw.ToJsonString());
                bool failed = result.IsError || box.ToggleState != "checked" || r.Input.Actions.Count != 1;
                return (
                    sw.Elapsed.TotalMilliseconds,
                    r.Inspection.OcrAreaEvaluatedPx,
                    r.Inspection.CpuReadbackBytes,
                    r.Inspection.UiaScanCount,
                    imgCount,
                    respBytes,
                    r.Transport.SendCount,
                    failed);
            }

            // 5 warmups
            for (int w = 0; w < 5; w++)
                _ = await RunOneAsync();

            // 30 fresh-fixture samples
            var samples = new List<(double Ms, long OcrPx, long ReadBytes, int UiaScans, int ImageCount, int ResponseBytes, int TransportCalls, bool Failed)>(30);
            for (int i = 0; i < 30; i++)
                samples.Add(await RunOneAsync());

            var sortedMs = samples.Select(s => s.Ms).OrderBy(x => x).ToArray();
            double median = (sortedMs[14] + sortedMs[15]) / 2.0;
            double p95 = sortedMs[28]; // 29th sorted sample of 30 (0-indexed 28)
            int failures = samples.Count(s => s.Failed);

            // Assert required work counts across ALL 30 trials (never relying on the final sample alone!)
            AssertEx.Equal(30, samples.Count, $"BENCH [{profile}]: expected 30 samples");
            AssertEx.Equal(0, failures, $"BENCH [{profile}]: expected 0/30 failures");
            AssertEx.True(samples.All(s => s.OcrPx == 0),
                $"BENCH [{profile}]: expected 0 OCR pixels across all 30 trials (max={samples.Max(s => s.OcrPx)})");
            AssertEx.True(samples.All(s => s.ReadBytes == 0),
                $"BENCH [{profile}]: expected 0 simulated readback bytes across all 30 trials (max={samples.Max(s => s.ReadBytes)})");
            AssertEx.True(samples.All(s => s.ImageCount == 0),
                $"BENCH [{profile}]: expected 0 returned images across all 30 trials (max={samples.Max(s => s.ImageCount)})");
            AssertEx.True(samples.All(s => s.TransportCalls == 1),
                $"BENCH [{profile}]: expected 1 transport call across all 30 trials (min={samples.Min(s => s.TransportCalls)}, max={samples.Max(s => s.TransportCalls)})");
            AssertEx.True(samples.All(s => s.UiaScans <= 3),
                $"BENCH [{profile}]: expected <=3 UIA scans across all 30 trials (max={samples.Max(s => s.UiaScans)})");

            long minOcr = samples.Min(s => s.OcrPx), maxOcr = samples.Max(s => s.OcrPx);
            long minRead = samples.Min(s => s.ReadBytes), maxRead = samples.Max(s => s.ReadBytes);
            int minUia = samples.Min(s => s.UiaScans), maxUia = samples.Max(s => s.UiaScans);
            int minImg = samples.Min(s => s.ImageCount), maxImg = samples.Max(s => s.ImageCount);
            int minResp = samples.Min(s => s.ResponseBytes), maxResp = samples.Max(s => s.ResponseBytes);
            int minCalls = samples.Min(s => s.TransportCalls), maxCalls = samples.Max(s => s.TransportCalls);

            Console.WriteLine(
                $"BENCH [{profile}] median={median:F3}ms p95(29/30)={p95:F3}ms " +
                $"OCR_px={minOcr}..{maxOcr} read_B={minRead}..{maxRead} uia_scans={minUia}..{maxUia} " +
                $"images={minImg}..{maxImg} resp_B={minResp}..{maxResp} transport_calls={minCalls}..{maxCalls} failures={failures}/30");
        }
    }
}
