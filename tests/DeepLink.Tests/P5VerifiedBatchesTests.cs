using System.Text.Json.Nodes;
using GeminiDesktop.Models;

namespace DeepLink.Tests;

internal static class P5VerifiedBatchesTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return ("P5.1_PreValidationRejectsInvalidFinalStep_WithZeroEarlierWrites",
            PreValidationRejectsInvalidFinalStep_WithZeroEarlierWritesAsync);
        yield return ("P5.2_EnsureChecked_SkipsAlreadyChecked_TogglesUncheckedOnce_AndStopsOnIndeterminate",
            EnsureChecked_SkipsAlreadyChecked_TogglesUncheckedOnce_AndStopsOnIndeterminateAsync);
        yield return ("P5.3_DelayedOrMissingConfirmationNeverTriggersSecondClick_AndReportsStructuredFailure",
            DelayedOrMissingConfirmationNeverTriggersSecondClick_AndReportsStructuredFailureAsync);
        yield return ("P5.4_GenericActionsReportExecutedUnverified_AndExplicitExpectVerifiesPostcondition",
            GenericActionsReportExecutedUnverified_AndExplicitExpectVerifiesPostconditionAsync);
        yield return ("P5.5_UnexpectedModalOrCredentialOrElevatedPrompt_BlocksAllRemainingSteps",
            UnexpectedModalOrCredentialOrElevatedPrompt_BlocksAllRemainingStepsAsync);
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

    private static async Task PreValidationRejectsInvalidFinalStep_WithZeroEarlierWritesAsync()
    {
        using var rig = new HeadlessTestRig();
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Save",
            ScreenX = 300, ScreenY = 300, ScreenW = 90, ScreenH = 32, ClickScreenX = 345, ClickScreenY = 316
        });

        // 1. Final step has unknown action -> Step 1 MUST NOT execute!
        var rUnknown = await rig.CallMcpToolAsync("desktop_run_actions", new
        {
            screenshot_after = false,
            steps = new object[]
            {
                new { action = "click", element_name = "Save" },
                new { action = "nonexistent_action" }
            }
        });
        AssertEx.True(rUnknown.IsError, "Batch with invalid final action must fail");
        AssertEx.Contains("BATCH_INVALID", rUnknown.Text, "Expected BATCH_INVALID diagnostic");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Invalid final step must cause ZERO earlier writes");

        // 2. Final step ensure_checked missing required boolean 'checked' -> Step 1 MUST NOT execute!
        var rMissingChecked = await rig.CallMcpToolAsync("desktop_run_actions", new
        {
            screenshot_after = false,
            steps = new object[]
            {
                new { action = "click", element_name = "Save" },
                new { action = "ensure_checked", element_name = "Alerts", control_type = "CheckBox" }
            }
        });
        AssertEx.True(rMissingChecked.IsError, "ensure_checked without boolean 'checked' must fail upfront");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Zero earlier writes when final ensure_checked is malformed");

        // 3. Final step press_keys has invalid key name -> Step 1 MUST NOT execute!
        var rBadChord = await rig.CallMcpToolAsync("desktop_run_actions", new
        {
            screenshot_after = false,
            steps = new object[]
            {
                new { action = "click", element_name = "Save" },
                new { action = "press_keys", keys = "Ctrl+MadeUpKeyName" }
            }
        });
        AssertEx.True(rBadChord.IsError, "Invalid key chord in final step must fail upfront");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Zero earlier writes when final press_keys chord is invalid");
    }

    private static async Task EnsureChecked_SkipsAlreadyChecked_TogglesUncheckedOnce_AndStopsOnIndeterminateAsync()
    {
        using var rig = new HeadlessTestRig();
        rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Warehouse 1", 140, 200));
        rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Warehouse 2", 140, 280));

        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", ToggleState = "unchecked",
            ScreenX = 420, ScreenY = 196, ScreenW = 90, ScreenH = 26, ClickScreenX = 465, ClickScreenY = 209
        });
        var wh2Check = new UiElementInfo
        {
            Id = 2, WindowHandle = 1001, ControlType = "CheckBox", Name = "Alerts", ToggleState = "checked",
            ScreenX = 420, ScreenY = 276, ScreenW = 90, ScreenH = 26, ClickScreenX = 465, ClickScreenY = 289
        };
        rig.Inspection.Elements.Add(wh2Check);

        // 1. Already checked -> ZERO clicks!
        var alreadyChecked = await rig.CallMcpToolAsync("desktop_run_actions", new
        {
            steps = new object[]
            {
                new
                {
                    action = "ensure_checked",
                    element_name = "Alerts",
                    control_type = "CheckBox",
                    near_text = "Warehouse 2",
                    @checked = true,
                    timeout_ms = 3000
                }
            },
            include_image = false,
            changes_only = true
        });
        AssertEx.False(alreadyChecked.IsError, $"Already-checked control should succeed without clicking: {alreadyChecked.Text}");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Already-checked fixture MUST produce zero clicks");
        AssertEx.Contains("skipped", alreadyChecked.Text, "Expected skipped/already-satisfied status");

        // 2. Unchecked -> delayed confirmation at +240ms -> produces EXACTLY ONE verified click!
        wh2Check.ToggleState = "unchecked";
        rig.Input.OnAction = act =>
        {
            if (act.Kind == "click" && act.Y == 289)
            {
                rig.Clock.ScheduleAt(rig.Clock.ElapsedMs + 240, () => wh2Check.ToggleState = "checked");
            }
        };

        var toggledOnce = await rig.CallMcpToolAsync("desktop_run_actions", new
        {
            steps = new object[]
            {
                new
                {
                    action = "ensure_checked",
                    element_name = "Alerts",
                    control_type = "CheckBox",
                    near_text = "Warehouse 2",
                    @checked = true,
                    timeout_ms = 3000
                }
            },
            include_image = false,
            changes_only = true
        });
        AssertEx.False(toggledOnce.IsError, $"Unchecked fixture should toggle and verify cleanly: {toggledOnce.Text}");
        AssertEx.Equal(1, rig.Input.Actions.Count, "Unchecked fixture MUST produce exactly one click");
        AssertEx.Equal(289, rig.Input.Actions[0].Y, "Must click Warehouse 2 row");
        AssertEx.Contains("verified", toggledOnce.Text, "Expected verified status");

        // 3. Indeterminate toggle state -> MUST stop immediately with zero clicks!
        rig.Input.Actions.Clear();
        rig.Input.OnAction = null;
        wh2Check.ToggleState = "indeterminate";

        var indet = await rig.CallMcpToolAsync("desktop_run_actions", new
        {
            steps = new object[]
            {
                new
                {
                    action = "ensure_checked",
                    element_name = "Alerts",
                    control_type = "CheckBox",
                    near_text = "Warehouse 2",
                    @checked = true,
                    timeout_ms = 1000
                }
            },
            include_image = false
        });
        AssertEx.True(indet.IsError, $"Indeterminate toggle state must stop with error: {indet.Text}");
        AssertEx.Contains("INDETERMINATE", indet.Text, "Expected INDETERMINATE reason");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Indeterminate state must produce zero clicks");
    }

    private static async Task DelayedOrMissingConfirmationNeverTriggersSecondClick_AndReportsStructuredFailureAsync()
    {
        using var rig = new HeadlessTestRig();
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Prepare",
            ScreenX = 220, ScreenY = 200, ScreenW = 90, ScreenH = 30, ClickScreenX = 265, ClickScreenY = 215
        });
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 2, WindowHandle = 1001, ControlType = "CheckBox", Name = "EnableSync", ToggleState = "unchecked",
            ScreenX = 420, ScreenY = 300, ScreenW = 110, ScreenH = 28, ClickScreenX = 475, ClickScreenY = 314
        });
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 3, WindowHandle = 1001, ControlType = "Button", Name = "SaveAll",
            ScreenX = 600, ScreenY = 300, ScreenW = 90, ScreenH = 30, ClickScreenX = 645, ClickScreenY = 315
        });

        // Clicking EnableSync does NOT update ToggleState (missing confirmation!)
        var failBatch = await rig.CallMcpToolAsync("desktop_run_actions", new
        {
            screenshot_after = true,
            include_image = true,
            steps = new object[]
            {
                new { action = "click", element_name = "Prepare" },
                new { action = "ensure_checked", element_name = "EnableSync", control_type = "CheckBox", @checked = true, timeout_ms = 600 },
                new { action = "click", element_name = "SaveAll" }
            }
        });

        AssertEx.True(failBatch.IsError, "Missing toggle confirmation must fail batch");
        int enableSyncClicks = rig.Input.Actions.Count(a => a.Kind == "click" && a.X == 475);
        AssertEx.Equal(1, enableSyncClicks, "Missing confirmation MUST NEVER trigger a second click on EnableSync");
        AssertEx.Equal(0, rig.Input.Actions.Count(a => a.Kind == "click" && a.X == 645), "Subsequent SaveAll step must be blocked");

        // Verify structured failure report fields + focused recovery crop
        AssertEx.Contains("Completed steps", failBatch.Text, "Expected completed step numbers");
        AssertEx.Contains("Failed step", failBatch.Text, "Expected failed step identification");
        AssertEx.Contains("Observed state", failBatch.Text, "Expected observed state");
        AssertEx.Contains("Safe next action", failBatch.Text, "Expected safe next action");
        AssertEx.Contains("[ZOOMED REGION CROP]", failBatch.Text, "Expected focused recovery crop around failed control");
        AssertEx.True(HasImageContent(failBatch.Raw), "Expected focused recovery crop image attached");
    }

    private static async Task GenericActionsReportExecutedUnverified_AndExplicitExpectVerifiesPostconditionAsync()
    {
        using var rig = new HeadlessTestRig();
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "PingServer",
            ScreenX = 300, ScreenY = 260, ScreenW = 110, ScreenH = 32, ClickScreenX = 355, ClickScreenY = 276
        });

        // 1. Generic click without observable UIA state change or expect -> reports executed_unverified
        var genericRes = await rig.CallMcpToolAsync("desktop_run_actions", new
        {
            screenshot_after = false,
            steps = new object[]
            {
                new { action = "click", element_name = "PingServer" }
            }
        });
        AssertEx.False(genericRes.IsError, $"Generic click should succeed: {genericRes.Text}");
        AssertEx.Contains("executed_unverified", genericRes.Text, "Generic action without observable postcondition must report executed_unverified");

        // 2. Same click WITH explicit expect: { text: 'Pong 200 OK' } fails when postcondition doesn't appear
        rig.Input.Actions.Clear();
        var failedExpect = await rig.CallMcpToolAsync("desktop_run_actions", new
        {
            screenshot_after = false,
            steps = new object[]
            {
                new
                {
                    action = "click",
                    element_name = "PingServer",
                    expect = new { text = "Pong 200 OK", timeout_ms = 500 }
                }
            }
        });
        AssertEx.True(failedExpect.IsError, "Unmet explicit expect must fail");
        AssertEx.Equal(1, rig.Input.Actions.Count, "Failed expect must NOT re-click");

        // 3. When click satisfies expect -> reports verified!
        rig.Input.Actions.Clear();
        rig.Input.OnAction = act =>
        {
            if (act.Kind == "click")
                rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Pong 200 OK", 300, 320));
        };

        var metExpect = await rig.CallMcpToolAsync("desktop_run_actions", new
        {
            screenshot_after = false,
            steps = new object[]
            {
                new
                {
                    action = "click",
                    element_name = "PingServer",
                    expect = new { text = "Pong 200 OK", timeout_ms = 1000 }
                }
            }
        });
        AssertEx.False(metExpect.IsError, $"Met expect should succeed: {metExpect.Text}");
        AssertEx.Contains("verified", metExpect.Text, "Expected verified status when expect postcondition holds");
    }

    private static async Task UnexpectedModalOrCredentialOrElevatedPrompt_BlocksAllRemainingStepsAsync()
    {
        // 1. Unexpected modal window popping up after Step 1 blocks Step 2 and all remaining steps
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "DeleteRecord",
                ScreenX = 300, ScreenY = 260, ScreenW = 120, ScreenH = 32, ClickScreenX = 360, ClickScreenY = 276
            });
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 2, WindowHandle = 1001, ControlType = "Button", Name = "NextRecord",
                ScreenX = 460, ScreenY = 260, ScreenW = 120, ScreenH = 32, ClickScreenX = 520, ClickScreenY = 276
            });

            rig.Input.OnAction = act =>
            {
                if (act.Kind == "click" && act.X == 360)
                {
                    foreach (var w in rig.Inspection.Windows) w.IsForeground = false;
                    rig.Inspection.Windows.Add(new WindowInfoDto
                    {
                        Handle = 7070,
                        Title = "Permanent Deletion Warning",
                        ProcessName = "testapp",
                        ProcessId = 1234,
                        MonitorIndex = 1,
                        IsForeground = true,
                        X = 350, Y = 220, Width = 460, Height = 240,
                        ZOrder = 0
                    });
                }
            };

            var modalRes = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = true,
                include_image = true,
                steps = new object[]
                {
                    new { action = "click", element_name = "DeleteRecord" },
                    new { action = "click", element_name = "NextRecord" }
                }
            });

            AssertEx.True(modalRes.IsError, $"Unexpected modal must block remaining steps: {modalRes.Text}");
            AssertEx.Contains("UNEXPECTED_MODAL", modalRes.Text, "Expected UNEXPECTED_MODAL error code");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Step 2 ('NextRecord') MUST be blocked by unexpected modal");
        }

        // 2. Unexpected login/password prompt appearing in foreground blocks remaining steps & omits sensitive image capture
        {
            using var rig = new HeadlessTestRig();
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "OpenAdminSettings",
                ScreenX = 300, ScreenY = 260, ScreenW = 140, ScreenH = 32, ClickScreenX = 370, ClickScreenY = 276
            });
            rig.Inspection.Elements.Add(new UiElementInfo
            {
                Id = 2, WindowHandle = 1001, ControlType = "Button", Name = "Apply",
                ScreenX = 500, ScreenY = 260, ScreenW = 90, ScreenH = 32, ClickScreenX = 545, ClickScreenY = 276
            });

            rig.Input.OnAction = act =>
            {
                if (act.Kind == "click" && act.X == 370)
                {
                    rig.Inspection.Elements.Add(new UiElementInfo
                    {
                        Id = 9, WindowHandle = 1001, ControlType = "Edit", Name = "Password", Value = "[password]",
                        ScreenX = 340, ScreenY = 320, ScreenW = 200, ScreenH = 28, ClickScreenX = 440, ClickScreenY = 334
                    });
                }
            };

            var credRes = await rig.CallMcpToolAsync("desktop_run_actions", new
            {
                screenshot_after = true,
                include_image = true,
                steps = new object[]
                {
                    new { action = "click", element_name = "OpenAdminSettings" },
                    new { action = "click", element_name = "Apply" }
                }
            });

            AssertEx.True(credRes.IsError, $"Unexpected password prompt must block remaining steps: {credRes.Text}");
            AssertEx.Contains("desktop_pause_for_user", credRes.Text, "Expected safe recommendation to pause for user");
            AssertEx.Equal(1, rig.Input.Actions.Count, "Step 2 ('Apply') MUST be blocked by password prompt");
            AssertEx.False(HasImageContent(credRes.Raw), "Must NOT attach screenshot when unexpected credential prompt is visible");
        }
    }
}
