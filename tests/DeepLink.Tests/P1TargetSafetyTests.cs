using System.Text.RegularExpressions;
using GeminiDesktop.Models;

namespace DeepLink.Tests;

internal static class P1TargetSafetyTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return ("P1.1_DontSaveDoesNotMatchSave_NoDispatch", DontSaveDoesNotMatchSave_NoDispatchAsync);
        yield return ("P1.2_TwoEditButtons_MissingOrRepeatedAnchor_NoDispatch", TwoEditButtons_MissingOrRepeatedAnchor_NoDispatchAsync);
        yield return ("P1.3_TwoEditButtons_UniqueWarehouse2Row_HitsRow2ExactlyOnce", TwoEditButtons_UniqueWarehouse2Row_HitsRow2ExactlyOnceAsync);
        yield return ("P1.4_StaleElementId_AfterScrollEmptyTreeMonitorSwitchOrPause_ZeroInput", StaleElementId_AfterScrollEmptyTreeMonitorSwitchOrPause_ZeroInputAsync);
        yield return ("P1.5_MissingAutomationIdOrControlType_NoOcrSubstitution", MissingAutomationIdOrControlType_NoOcrSubstitutionAsync);
        yield return ("P1.6_NestedCrop_150Scaling_NegativeOrigin_HitsExactPhysicalTarget", NestedCrop_150Scaling_NegativeOrigin_HitsExactPhysicalTargetAsync);
        yield return ("P1.7_OutOfScopeRejectedWithoutClamping_AndPreInvokeRecheckBlocksChangedTarget", OutOfScopeRejectedWithoutClamping_AndPreInvokeRecheckBlocksChangedTargetAsync);
    }

    private static async Task DontSaveDoesNotMatchSave_NoDispatchAsync()
    {
        using var rig = new HeadlessTestRig();
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 1,
            WindowHandle = 1001,
            ControlType = "Button",
            Name = "Don’t Save",
            ScreenX = 400, ScreenY = 300, ScreenW = 100, ScreenH = 32,
            ClickScreenX = 450, ClickScreenY = 316
        });
        rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Don’t Save", 405, 306));

        var r1 = await rig.CallMcpToolAsync("desktop_click", new { element_name = "Save", see_after = false });
        AssertEx.True(r1.IsError, $"UIA 'Save' must not click 'Don’t Save': {r1.Text}");
        AssertEx.Contains("TARGET_NOT_FOUND", r1.Text, "Expected TARGET_NOT_FOUND code");
        AssertEx.Contains("Don’t Save", r1.Text, "Expected safe candidate listing");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Must dispatch zero inputs for UIA mismatch");

        var r2 = await rig.CallMcpToolAsync("desktop_click", new { text = "Save", see_after = false });
        AssertEx.True(r2.IsError, $"OCR 'Save' must not click 'Don’t Save': {r2.Text}");
        AssertEx.Contains("TARGET_NOT_FOUND", r2.Text, "Expected TARGET_NOT_FOUND code on OCR");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Must dispatch zero inputs for OCR mismatch");
    }

    private static async Task TwoEditButtons_MissingOrRepeatedAnchor_NoDispatchAsync()
    {
        using var rig = new HeadlessTestRig();
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Edit",
            ScreenX = 600, ScreenY = 200, ScreenW = 60, ScreenH = 28, ClickScreenX = 630, ClickScreenY = 214
        });
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 2, WindowHandle = 1001, ControlType = "Button", Name = "Edit",
            ScreenX = 600, ScreenY = 280, ScreenW = 60, ScreenH = 28, ClickScreenX = 630, ClickScreenY = 294
        });
        rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Status Active", 180, 205));
        rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Status Active", 180, 285));

        // 1. Omitted anchor & omitted match_index -> ambiguous!
        var rNoAnchor = await rig.CallMcpToolAsync("desktop_click", new { element_name = "Edit", see_after = false });
        AssertEx.True(rNoAnchor.IsError, $"Duplicate Edit without anchor/index must fail: {rNoAnchor.Text}");
        AssertEx.Contains("TARGET_AMBIGUOUS", rNoAnchor.Text, "Expected TARGET_AMBIGUOUS");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Zero dispatch on omitted anchor");

        // 2. Missing anchor -> missing!
        var rMissingAnchor = await rig.CallMcpToolAsync("desktop_click", new { element_name = "Edit", near_text = "Warehouse 99", see_after = false });
        AssertEx.True(rMissingAnchor.IsError, $"Missing near_text must fail instead of falling back to first duplicate: {rMissingAnchor.Text}");
        AssertEx.Contains("TARGET_NOT_FOUND", rMissingAnchor.Text, "Expected TARGET_NOT_FOUND for absent anchor");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Zero dispatch on missing anchor");

        // 3. Repeated anchor -> ambiguous!
        var rDupAnchor = await rig.CallMcpToolAsync("desktop_click", new { element_name = "Edit", near_text = "Status Active", see_after = false });
        AssertEx.True(rDupAnchor.IsError, $"Repeated near_text must fail as ambiguous: {rDupAnchor.Text}");
        AssertEx.Contains("TARGET_AMBIGUOUS", rDupAnchor.Text, "Expected TARGET_AMBIGUOUS for repeated anchor");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Zero dispatch on repeated anchor");
    }

    private static async Task TwoEditButtons_UniqueWarehouse2Row_HitsRow2ExactlyOnceAsync()
    {
        using var rig = new HeadlessTestRig();
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Edit",
            ScreenX = 600, ScreenY = 200, ScreenW = 60, ScreenH = 28, ClickScreenX = 630, ClickScreenY = 214
        });
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 2, WindowHandle = 1001, ControlType = "Button", Name = "Edit",
            ScreenX = 600, ScreenY = 280, ScreenW = 60, ScreenH = 28, ClickScreenX = 630, ClickScreenY = 294
        });
        rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Warehouse 1", 180, 205));
        rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Warehouse 2", 180, 285));

        var res = await rig.CallMcpToolAsync("desktop_click", new
        {
            element_name = "Edit",
            near_text = "Warehouse 2",
            see_after = false
        });

        AssertEx.False(res.IsError, $"Unique Warehouse 2 row must succeed, got: {res.Text}");
        AssertEx.Equal(1, rig.Input.Actions.Count, "Expected exactly 1 click");
        AssertEx.Equal(630, rig.Input.Actions[0].X, "Row 2 X");
        AssertEx.Equal(294, rig.Input.Actions[0].Y, "Row 2 Y");
    }

    private static async Task StaleElementId_AfterScrollEmptyTreeMonitorSwitchOrPause_ZeroInputAsync()
    {
        var mon1 = new MonitorInfoDto
        {
            Index = 1, DeviceName = @"\\.\DISPLAY_1", Label = "Mon 1", IsPrimary = true,
            X = 0, Y = 0, Width = 1920, Height = 1080, WorkX = 0, WorkY = 0, WorkWidth = 1920, WorkHeight = 1040
        };
        var mon2 = new MonitorInfoDto
        {
            Index = 2, DeviceName = @"\\.\DISPLAY_2", Label = "Mon 2", IsPrimary = false,
            X = 1920, Y = 0, Width = 1920, Height = 1080, WorkX = 1920, WorkY = 0, WorkWidth = 1920, WorkHeight = 1040
        };

        using var rig = new HeadlessTestRig(mon1, mon2);
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Save",
            ScreenX = 300, ScreenY = 300, ScreenW = 80, ScreenH = 30, ClickScreenX = 340, ClickScreenY = 315
        });

        // Capture full screenshot (populates both _lastImageCapture and _lastUiCapture)
        var see1 = await rig.CallMcpToolAsync("desktop_see_screen", new { include_image = true });
        AssertEx.False(see1.IsError, see1.Text);
        int idBeforeScroll = ParseFirstElementId(see1.Text);

        // 1. Scroll invalidates the generation; clicking old ID must NOT fall back to _lastImageCapture!
        await rig.CallMcpToolAsync("desktop_scroll", new { delta_y = -5, see_after = false });
        rig.Input.Actions.Clear();

        var clickAfterScroll = await rig.CallMcpToolAsync("desktop_click", new { element_id = idBeforeScroll, see_after = false });
        AssertEx.True(clickAfterScroll.IsError, $"ID from before scroll must be rejected as stale: {clickAfterScroll.Text}");
        AssertEx.Contains("TARGET_STALE", clickAfterScroll.Text, "Expected TARGET_STALE after scroll");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Zero input on stale ID after scroll");

        // 2. Re-scan, then clear UI tree (fresh empty tree) -> old ID must STILL fail (never fall back to older image capture, and IDs not recycled)
        var see2 = await rig.CallMcpToolAsync("desktop_read_ui", new { });
        int idGen2 = ParseFirstElementId(see2.Text);
        AssertEx.True(idGen2 > idBeforeScroll, $"Element IDs must not recycle across generations ({idGen2} <= {idBeforeScroll})");

        rig.Inspection.Elements.Clear();
        await rig.CallMcpToolAsync("desktop_read_ui", new { });

        var clickAfterEmpty = await rig.CallMcpToolAsync("desktop_click", new { element_id = idGen2, see_after = false });
        AssertEx.True(clickAfterEmpty.IsError, $"ID from prior generation after empty tree must fail: {clickAfterEmpty.Text}");
        AssertEx.Contains("TARGET_STALE", clickAfterEmpty.Text, "Expected TARGET_STALE after empty tree refresh");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Zero input after empty tree");

        // 3. Add button back on Mon 1, scan, then switch to Mon 2 -> old Mon 1 ID must fail as stale!
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Save",
            ScreenX = 300, ScreenY = 300, ScreenW = 80, ScreenH = 30, ClickScreenX = 340, ClickScreenY = 315
        });
        var see3 = await rig.CallMcpToolAsync("desktop_read_ui", new { });
        int idMon1 = ParseFirstElementId(see3.Text);

        await rig.CallMcpToolAsync("desktop_see_screen", new { monitor_index = 2, include_image = false });
        var clickWrongMon = await rig.CallMcpToolAsync("desktop_click", new { element_id = idMon1, see_after = false });
        AssertEx.True(clickWrongMon.IsError, $"Mon 1 ID after switching to Mon 2 must fail: {clickWrongMon.Text}");
        AssertEx.Contains("TARGET_STALE", clickWrongMon.Text, "Expected TARGET_STALE across monitor switch");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Zero input across monitor switch");
    }

    private static async Task MissingAutomationIdOrControlType_NoOcrSubstitutionAsync()
    {
        using var rig = new HeadlessTestRig();
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Confirm", AutomationId = "btnOther",
            ScreenX = 400, ScreenY = 300, ScreenW = 90, ScreenH = 32, ClickScreenX = 445, ClickScreenY = 316
        });
        rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Confirm", 405, 306));

        // Missing automation_id must NOT substitute OCR "Confirm"!
        var rAutoId = await rig.CallMcpToolAsync("desktop_click", new
        {
            element_name = "Confirm",
            automation_id = "btnConfirmOrder",
            see_after = false
        });
        AssertEx.True(rAutoId.IsError, $"Missing automation_id must not fall back to OCR: {rAutoId.Text}");
        AssertEx.Contains("TARGET_NOT_FOUND", rAutoId.Text, "Expected TARGET_NOT_FOUND");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Zero dispatch when automation_id mismatches");

        // Explicit control_type CheckBox must NOT substitute Button or OCR!
        var rCtrlType = await rig.CallMcpToolAsync("desktop_click", new
        {
            text = "Confirm",
            control_type = "CheckBox",
            see_after = false
        });
        AssertEx.True(rCtrlType.IsError, $"Explicit control_type CheckBox must not click OCR or Button: {rCtrlType.Text}");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Zero dispatch when control_type mismatches");
    }

    private static async Task NestedCrop_150Scaling_NegativeOrigin_HitsExactPhysicalTargetAsync()
    {
        // 150% scaled 1920x1200 logical display -> 2880x1800 physical pixels at negative origin (-2880, -200)
        var leftHiDpi = new MonitorInfoDto
        {
            Index = 1, DeviceName = @"\\.\DISPLAY_HIDPI_LEFT", Label = "Left 150% HiDPI", IsPrimary = true,
            X = -2880, Y = -200, Width = 2880, Height = 1800,
            WorkX = -2880, WorkY = -200, WorkWidth = 2880, WorkHeight = 1740
        };
        using var rig = new HeadlessTestRig(leftHiDpi);

        // 1. Full capture -> 1280x800 (ScaleX = 2.25, ScaleY = 2.25)
        var full = await rig.CallMcpToolAsync("desktop_see_screen", new { monitor_index = 1, include_image = true });
        AssertEx.False(full.IsError, full.Text);

        // 2. Crop 1: region (200, 100, 400, 300) in 1280x800 -> physical offset (450, 225), size 900x675 (Scale 1.0)
        var crop1 = await rig.CallMcpToolAsync("desktop_see_screen", new
        {
            region = new { x = 200, y = 100, width = 400, height = 300 },
            include_image = true
        });
        AssertEx.False(crop1.IsError, crop1.Text);

        // Interleave a UI-only scan to ensure it does NOT overwrite _lastImageCapture crop transform!
        await rig.CallMcpToolAsync("desktop_read_ui", new { });

        // 3. Nested Crop 2 inside Crop 1: region (100, 50, 300, 200) -> physical offset (550, 275), size 300x200 (Scale 1.0)
        var crop2 = await rig.CallMcpToolAsync("desktop_see_screen", new
        {
            region = new { x = 100, y = 50, width = 300, height = 200 },
            include_image = true
        });
        AssertEx.False(crop2.IsError, crop2.Text);

        // 4. Click (80, 60) inside Crop 2 -> physical X = -2880 + 550 + 80 = -2250, Y = -200 + 275 + 60 = 135
        var click = await rig.CallMcpToolAsync("desktop_click", new { x = 80, y = 60, see_after = false });
        AssertEx.False(click.IsError, $"Nested crop click failed: {click.Text}");
        AssertEx.Equal(1, rig.Input.Actions.Count, "Expected 1 click");
        AssertEx.Equal(-2250, rig.Input.Actions[0].X, "Exact negative-origin physical X");
        AssertEx.Equal(135, rig.Input.Actions[0].Y, "Exact physical Y");
    }

    private static async Task OutOfScopeRejectedWithoutClamping_AndPreInvokeRecheckBlocksChangedTargetAsync()
    {
        using var rig = new HeadlessTestRig();
        rig.Inspection.Elements.Add(new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Approve", AutomationId = "btnApprove",
            ScreenX = 400, ScreenY = 300, ScreenW = 90, ScreenH = 32, ClickScreenX = 445, ClickScreenY = 316
        });

        var see = await rig.CallMcpToolAsync("desktop_see_screen", new { include_image = true });
        int id = ParseFirstElementId(see.Text);

        // 1. Out-of-bounds pixel coordinate (x=1600 on 1280x720 image) must be REJECTED, never clamped to monitor edge!
        var outOfBounds = await rig.CallMcpToolAsync("desktop_click", new { x = 1600, y = 300, see_after = false });
        AssertEx.True(outOfBounds.IsError, $"Out-of-scope coordinate must fail rather than clamp: {outOfBounds.Text}");
        AssertEx.Contains("TARGET_OUT_OF_SCOPE", outOfBounds.Text, "Expected TARGET_OUT_OF_SCOPE");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Zero input on out-of-scope coordinate");

        // 2. Pre-invocation recheck with direct_uia: button mutates to 'Delete Account' right before live recheck
        rig.Inspection.DirectInvokeHandler = (_, _) => (true, "Invoke");
        rig.Inspection.Elements[0] = new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "Button", Name = "Delete Account", AutomationId = "btnDanger",
            ScreenX = 400, ScreenY = 300, ScreenW = 90, ScreenH = 32, ClickScreenX = 445, ClickScreenY = 316
        };

        var hijacked = await rig.CallMcpToolAsync("desktop_click", new
        {
            element_id = id,
            direct_uia = true,
            see_after = false
        });
        AssertEx.True(hijacked.IsError, $"Changed identity at old element_id must be blocked before direct_uia: {hijacked.Text}");
        AssertEx.Contains("TARGET_STALE", hijacked.Text, "Expected TARGET_STALE on mutated control identity");
        AssertEx.Equal(0, rig.Inspection.DirectUiaActions.Count, "Zero direct_uia invocations when identity changed");
        AssertEx.Equal(0, rig.Input.Actions.Count, "Zero mouse clicks when identity changed");
    }

    private static int ParseFirstElementId(string output)
    {
        var m = Regex.Match(output, @"\[(\d+)\]\s+\w+");
        AssertEx.True(m.Success, $"Could not parse element ID from:\n{output}");
        return int.Parse(m.Groups[1].Value);
    }
}
