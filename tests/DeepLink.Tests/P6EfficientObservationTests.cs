using System.Text.Json.Nodes;
using GeminiDesktop.Automation;
using GeminiDesktop.Models;
using GeminiDesktop.Native;

namespace DeepLink.Tests;

internal sealed class FakeDxgiLowLevelAdapter : IDxgiLowLevelAdapter
{
    public bool FailInitialize { get; set; }
    public bool FailGpuCopy { get; set; }
    public bool FailCpuReadback { get; set; }
    public int NextAcquireHr { get; set; }
    public long NextPresentTime { get; set; } = 100;
    public uint NextAccumulatedFrames { get; set; } = 1;
    public Win32.RECT NextDirtyRect { get; set; } = new() { Left = 100, Top = 100, Right = 300, Bottom = 200 };

    public int AcquireCalls { get; private set; }
    public int ReleaseFrameCalls { get; private set; }
    public int ReleaseFrameWithZeroDuplicationCalls { get; private set; }
    public bool ReleasedDuplicationWhileFrameStillAcquired { get; private set; }
    public int GpuCopyCalls { get; private set; }
    public int CpuReadbackCalls { get; private set; }
    public long TotalCpuBytesRead { get; private set; }

    private bool _frameCurrentlyAcquired;
    private IntPtr _liveDupl = new(0xD001);

    public bool TryInitialize(MonitorInfoDto monitor, out IntPtr device, out IntPtr context, out IntPtr duplication, out int width, out int height, out int cooldownMs)
    {
        if (FailInitialize)
        {
            device = context = duplication = IntPtr.Zero;
            width = height = 0;
            cooldownMs = 1000;
            return false;
        }

        _liveDupl = new IntPtr(0xD001);
        device = new IntPtr(0xA001);
        context = new IntPtr(0xB001);
        duplication = _liveDupl;
        width = monitor.Width;
        height = monitor.Height;
        cooldownMs = 0;
        return true;
    }

    public int AcquireNextFrame(IntPtr duplication, uint timeoutMs, out long lastPresentTime, out uint accumulatedFrames, out uint metadataBytes, out IntPtr resource)
    {
        AcquireCalls++;
        if (NextAcquireHr < 0)
        {
            lastPresentTime = 0;
            accumulatedFrames = 0;
            metadataBytes = 0;
            resource = IntPtr.Zero;
            return NextAcquireHr;
        }

        _frameCurrentlyAcquired = true;
        lastPresentTime = NextPresentTime;
        accumulatedFrames = NextAccumulatedFrames;
        metadataBytes = 16;
        resource = new IntPtr(0xF001);
        // Subsequent immediate drain poll returns timeout unless test queues another frame
        NextAcquireHr = DxgiDesktopDuplicator.DXGI_ERROR_WAIT_TIMEOUT_CODE;
        return 0;
    }

    public (long AreaPx, int Count, Win32.RECT UnionRect) ReadDirtyRects(IntPtr duplication, uint metadataBytes, int fullWidth, int fullHeight)
    {
        long area = (long)Math.Max(0, NextDirtyRect.Width) * Math.Max(0, NextDirtyRect.Height);
        return (area, 1, NextDirtyRect);
    }

    public bool CopyToGpuOwnedTexture(IntPtr device, IntPtr context, IntPtr srcResource, ref IntPtr gpuOwnedTexture, int expectedW, int expectedH)
    {
        GpuCopyCalls++;
        if (FailGpuCopy) return false;
        if (gpuOwnedTexture == IntPtr.Zero)
            gpuOwnedTexture = new IntPtr(0xE001);
        return true;
    }

    public bool ReadbackTextureToCpu(IntPtr device, IntPtr context, IntPtr srcTexture, ref IntPtr stagingTexture, int width, int height, ref byte[]? dstBgra, out long bytesCopied)
    {
        CpuReadbackCalls++;
        if (FailCpuReadback)
        {
            bytesCopied = 0;
            return false;
        }

        if (stagingTexture == IntPtr.Zero)
            stagingTexture = new IntPtr(0xC001);

        int total = width * height * 4;
        if (dstBgra == null || dstBgra.Length != total)
            dstBgra = new byte[total];

        dstBgra[0] = 42;
        dstBgra[1] = 99;
        dstBgra[2] = 177;
        dstBgra[3] = 255;
        bytesCopied = total;
        TotalCpuBytesRead += total;
        return true;
    }

    public int ReleaseFrame(IntPtr duplication)
    {
        ReleaseFrameCalls++;
        if (duplication == IntPtr.Zero)
            ReleaseFrameWithZeroDuplicationCalls++;
        _frameCurrentlyAcquired = false;
        return 0;
    }

    public void ReleaseComObject(ref IntPtr ptr)
    {
        if (ptr == _liveDupl && ptr != IntPtr.Zero && _frameCurrentlyAcquired)
        {
            ReleasedDuplicationWhileFrameStillAcquired = true;
        }
        ptr = IntPtr.Zero;
    }
}

internal static class P6EfficientObservationTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return ("P6.1_DxgiFrameOwnership_ReleasesFrameBeforeDestroy_InvalidatesOnFailure_AndDefersCpuReadback",
            DxgiFrameOwnership_ReleasesFrameBeforeDestroy_InvalidatesOnFailure_AndDefersCpuReadbackAsync);
        yield return ("P6.2_SingleDisplayOwnerPubSub_TwoConsumersSeeSameChange_AndIdlePausedStoppedPerformsZeroObservation",
            SingleDisplayOwnerPubSub_TwoConsumersSeeSameChange_AndIdlePausedStoppedPerformsZeroObservationAsync);
        yield return ("P6.3_UiaSubscriptionCoalescesBursts_AndMissedEventsRecoverByPolling",
            UiaSubscriptionCoalescesBursts_AndMissedEventsRecoverByPollingAsync);
        yield return ("P6.4_SkipPixelsOnUiaOnlyAndAllMonitorsNoImage_RespectOcrDisablement_AndRoiFirstOcrReducesArea",
            SkipPixelsOnUiaOnlyAndAllMonitorsNoImage_RespectOcrDisablement_AndRoiFirstOcrReducesAreaAsync);
        yield return ("P6.5_MixedDpi_NestedCrops_RemoteCanvases_AndNextStepReadOnlyPredictor",
            MixedDpi_NestedCrops_RemoteCanvases_AndNextStepReadOnlyPredictorAsync);
    }

    private static bool HasImageContent(JsonNode rawRpcResponse)
    {
        if (rawRpcResponse["result"]?["content"] is not JsonArray arr)
            return false;
        foreach (var item in arr)
        {
            if (item?["type"]?.GetValue<string>() == "image" &&
                !string.IsNullOrEmpty(item["data"]?.GetValue<string>()))
                return true;
        }
        return false;
    }

    private static Task DxgiFrameOwnership_ReleasesFrameBeforeDestroy_InvalidatesOnFailure_AndDefersCpuReadbackAsync()
    {
        var mon = new MonitorInfoDto
        {
            Index = 1,
            DeviceName = @"\\.\DISPLAY_FAKE_DXGI",
            Label = "Fake DXGI 1920x1080",
            IsPrimary = true,
            X = 0, Y = 0, Width = 640, Height = 360,
            WorkX = 0, WorkY = 0, WorkWidth = 640, WorkHeight = 360
        };

        var adapter = new FakeDxgiLowLevelAdapter();
        using var dupl = new DxgiDesktopDuplicator(adapter);

        // 1. Dirty-rect poll retains GPU texture WITHOUT performing CPU readback (0 CPU bytes!)
        bool pollOk = dupl.TryPollDirtyRects(mon, 0, out long dirtyArea, out int rectCount, out bool updated);
        AssertEx.True(pollOk && updated, "Expected dirty-rect poll to succeed");
        AssertEx.True(dirtyArea > 0 && rectCount == 1, "Expected dirty area reported");
        AssertEx.Equal(0L, adapter.TotalCpuBytesRead, "TryPollDirtyRects must defer full CPU readback (0 CPU bytes copied)");
        AssertEx.Equal(1, adapter.ReleaseFrameCalls, "Acquired frame must be released once after poll");
        AssertEx.False(adapter.ReleasedDuplicationWhileFrameStillAcquired, "Never destroy duplication before releasing frame");

        // 2. When pixels ARE needed (TryCaptureCrop), CPU readback executes once and extracts the crop
        bool cropOk = dupl.TryCaptureCrop(mon, 50, 50, 200, 120, out var bmp);
        using (bmp)
        {
            AssertEx.True(cropOk && bmp != null, "Expected TryCaptureCrop to read back retained GPU frame");
            AssertEx.Equal(200, bmp!.Width, "Expected 200px crop width");
            AssertEx.Equal(1, adapter.CpuReadbackCalls, "Expected exactly 1 deferred CPU readback");
        }

        // 3. Simulate failed texture map during TryCaptureCrop -> MUST release acquired frame BEFORE releasing duplication resources, and invalidate cache!
        adapter.NextAcquireHr = 0;
        adapter.NextPresentTime = 200;
        adapter.FailCpuReadback = true;

        bool failedCrop = dupl.TryCaptureCrop(mon, 0, 0, 200, 120, out var badBmp);
        badBmp?.Dispose();

        AssertEx.False(failedCrop, "Failed texture map must return false so caller falls back to fresh GDI data");
        AssertEx.Equal(0, adapter.ReleaseFrameWithZeroDuplicationCalls, "Must NEVER call DuplReleaseFrame after duplication pointer was zeroed");
        AssertEx.False(adapter.ReleasedDuplicationWhileFrameStillAcquired, "Must release acquired frame while duplication interface is still valid, THEN release resources");

        // 4. Subsequent TryCaptureCrop with timeout (no new frame) must NOT return stale cached pixels after map failure!
        adapter.FailCpuReadback = false;
        adapter.NextAcquireHr = DxgiDesktopDuplicator.DXGI_ERROR_WAIT_TIMEOUT_CODE;
        bool staleAttempt = dupl.TryCaptureCrop(mon, 0, 0, 200, 120, out var staleBmp);
        staleBmp?.Dispose();
        AssertEx.False(staleAttempt, "Invalidated cache after map failure must not serve stale pixels");

        return Task.CompletedTask;
    }

    private static Task SingleDisplayOwnerPubSub_TwoConsumersSeeSameChange_AndIdlePausedStoppedPerformsZeroObservationAsync()
    {
        var clock = new FakeMonotonicClock();
        var mon = new MonitorInfoDto { Index = 1, Width = 1920, Height = 1080 };
        using var broker = new DisplayObservationBroker(clock);

        bool statusActive = false;
        var subA = broker.SubscribeScoped(1, active => statusActive = active);
        var subB = broker.SubscribeScoped(1);
        AssertEx.True(statusActive && broker.IsObserving(1), "Broker must report active scoped observation");

        long genBeforeA = broker.GetLatestGeneration(1);
        long genBeforeB = broker.GetLatestGeneration(1);

        // Publish one frame change -> BOTH Consumer A and Consumer B must observe it independently!
        broker.PublishChange(mon, 48_000, new Win32.RECT { Left = 200, Top = 150, Right = 600, Bottom = 270 }, "DXGI");

        var readA = broker.ReadChangesSince(mon, genBeforeA);
        var readB = broker.ReadChangesSince(mon, genBeforeB);

        AssertEx.True(readA.HasChanges && readB.HasChanges, "Both concurrent consumers must observe the same display change");
        AssertEx.Equal(readA.LatestGeneration, readB.LatestGeneration, "Both consumers must see the exact same generation");
        AssertEx.Equal(48_000L, readA.TotalDirtyAreaPx, "Consumer A must see 48,000 dirty px");
        AssertEx.Equal(48_000L, readB.TotalDirtyAreaPx, "Consumer B must see 48,000 dirty px without Consumer A consuming it");

        // Unsubscribe / stop on pause/ESC/completion -> IsObserving becomes false immediately
        subA.Dispose();
        AssertEx.True(broker.IsObserving(1), "Still active while Consumer B scope is open");
        subB.Dispose();
        AssertEx.False(broker.IsObserving(1), "Must stop observing when all active scopes finish");
        AssertEx.False(statusActive, "Status callback must reflect idle state");

        int pollsAtIdle = broker.GetTotalPolls(1);
        clock.Advance(10_000);
        AssertEx.Equal(pollsAtIdle, broker.GetTotalPolls(1), "Idle/paused broker must perform zero background polls");

        return Task.CompletedTask;
    }

    private static async Task UiaSubscriptionCoalescesBursts_AndMissedEventsRecoverByPollingAsync()
    {
        // 1. Coalesce burst of 100 rapid UIA callbacks into 1 wakeup pulse and remove handler on exit
        bool unsubscribed = false;
        var clock = new FakeMonotonicClock();
        using (var sub = new CoalescedChangeSubscription(() => unsubscribed = true))
        {
            for (int i = 0; i < 100; i++)
                sub.SignalFromCallback();

            AssertEx.Equal(100, sub.ReceivedCallbackCount, "All 100 callbacks recorded");
            bool woke = await sub.WaitForSignalOrPollSliceAsync(clock, 50, CancellationToken.None);
            AssertEx.True(woke, "Coalesced burst must wake consumer immediately");
            AssertEx.Equal(0L, clock.ElapsedMs, "Immediate coalesced pulse must not burn polling delay");
        }
        AssertEx.True(unsubscribed, "UIA event handler must be unsubscribed on Dispose");

        // 2. Missed UIA event recovers deterministically via bounded polling fallback within P2 deadline
        using var rig = new HeadlessTestRig();
        var chk = new UiElementInfo
        {
            Id = 1, WindowHandle = 1001, ControlType = "CheckBox", Name = "AutoBackup", ToggleState = "unchecked",
            ScreenX = 300, ScreenY = 250, ScreenW = 110, ScreenH = 28, ClickScreenX = 355, ClickScreenY = 264
        };
        rig.Inspection.Elements.Add(chk);
        rig.Inspection.SuppressUiaEvents = true; // Simulate missed UIA event!

        rig.Input.OnAction = act =>
        {
            if (act.Kind == "click")
            {
                // State changes at +160ms with zero UIA event fired
                rig.Clock.ScheduleAt(rig.Clock.ElapsedMs + 160, () => chk.ToggleState = "checked");
            }
        };

        long t0 = rig.Clock.ElapsedMs;
        var res = await rig.CallMcpToolAsync("desktop_run_actions", new
        {
            screenshot_after = false,
            steps = new object[]
            {
                new { action = "ensure_checked", element_name = "AutoBackup", control_type = "CheckBox", @checked = true, timeout_ms = 2000 }
            }
        });

        AssertEx.False(res.IsError, $"Missed UIA event must recover via bounded polling fallback: {res.Text}");
        AssertEx.True(rig.Clock.ElapsedMs - t0 >= 160 && rig.Clock.ElapsedMs - t0 < 400, "Expected bounded polling recovery shortly after 160ms");
        AssertEx.Equal(0, rig.Inspection.ActiveUiaSubscriptionCount, "All UIA subscriptions must be removed on exit");
    }

    private static async Task SkipPixelsOnUiaOnlyAndAllMonitorsNoImage_RespectOcrDisablement_AndRoiFirstOcrReducesAreaAsync()
    {
        var mon1 = new MonitorInfoDto
        {
            Index = 1, DeviceName = @"\\.\DISPLAY1", Label = "Mon 1 1920x1080", IsPrimary = true,
            X = 0, Y = 0, Width = 1920, Height = 1080, WorkX = 0, WorkY = 0, WorkWidth = 1920, WorkHeight = 1040
        };
        var mon2 = new MonitorInfoDto
        {
            Index = 2, DeviceName = @"\\.\DISPLAY2", Label = "Mon 2 2560x1440", IsPrimary = false,
            X = 1920, Y = 0, Width = 2560, Height = 1440, WorkX = 1920, WorkY = 0, WorkWidth = 2560, WorkHeight = 1400
        };

        using var rig = new HeadlessTestRig(mon1, mon2);
        rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Warehouse 2", 140, 260));
        rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("Edit", 520, 260));
        rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("FooterStatusReady", 140, 960));

        // 1. UIA-only read (desktop_read_ui) & see_screen(include_image:false, ocr:false) -> ZERO pixel readback bytes & ZERO OCR area!
        rig.Inspection.ResetTelemetry();
        var uiOnly = await rig.CallMcpToolAsync("desktop_read_ui", new { });
        AssertEx.False(uiOnly.IsError, "read_ui should succeed");
        AssertEx.Equal(0L, rig.Inspection.CpuReadbackBytes, "desktop_read_ui must skip pixel acquisition (0 CPU readback bytes)");
        AssertEx.Equal(0L, rig.Inspection.OcrAreaEvaluatedPx, "desktop_read_ui must perform 0 OCR work");

        rig.Inspection.ResetTelemetry();
        var seeNoImgNoOcr = await rig.CallMcpToolAsync("desktop_see_screen", new { include_image = false, ocr = false });
        AssertEx.False(seeNoImgNoOcr.IsError, "see_screen(include_image:false, ocr:false) should succeed");
        AssertEx.False(HasImageContent(seeNoImgNoOcr.Raw), "Must not attach image when include_image=false");
        AssertEx.Equal(0L, rig.Inspection.CpuReadbackBytes, "see_screen(include_image:false, ocr:false) must skip pixel readback");
        AssertEx.Equal(0L, rig.Inspection.OcrAreaEvaluatedPx, "ocr:false must perform 0 OCR work");

        // 2. Multi-monitor overview with include_image: false MUST respect include_image: false (0 pixel readback, no image attached)!
        rig.Inspection.ResetTelemetry();
        var allMonNoImg = await rig.CallMcpToolAsync("desktop_see_screen", new { all_monitors = true, include_image = false });
        AssertEx.False(allMonNoImg.IsError, $"all_monitors with include_image=false should succeed: {allMonNoImg.Text}");
        AssertEx.False(HasImageContent(allMonNoImg.Raw), "all_monitors with include_image=false must NOT attach an image");
        AssertEx.Equal(0L, rig.Inspection.CpuReadbackBytes, "all_monitors with include_image=false must skip pixel capture");
        AssertEx.Contains("Monitor 1", allMonNoImg.Text, "Expected Monitor 1 summary");
        AssertEx.Contains("Monitor 2", allMonNoImg.Text, "Expected Monitor 2 summary");

        // 3. Measure full-frame baseline OCR area vs ROI-first dirty-region OCR area!
        long fullMonitorArea = (long)mon1.Width * mon1.Height; // 2,073,600 px^2
        rig.Inspection.ResetTelemetry();
        rig.Inspection.PublishDirtyRegion(mon1, new Win32.RECT { Left = 100, Top = 220, Right = 640, Bottom = 310 }); // 540x90 = 48,600 px^2

        var roiWaitHit = await rig.CallMcpToolAsync("desktop_wait_for", new
        {
            text = "Edit",
            timeout_ms = 800,
            see_after = false
        });
        AssertEx.False(roiWaitHit.IsError, $"ROI-first OCR wait should find 'Edit' inside dirty region: {roiWaitHit.Text}");
        AssertEx.True(rig.Inspection.OcrAreaEvaluatedPx > 0 && rig.Inspection.OcrAreaEvaluatedPx < fullMonitorArea / 4,
            $"ROI-first OCR area ({rig.Inspection.OcrAreaEvaluatedPx} px^2) must be < 25% of full monitor baseline ({fullMonitorArea} px^2)");

        // 4. When target is OUTSIDE initial dirty ROI ('FooterStatusReady' at Y=960), bounded expansion inside authorized monitor finds it!
        rig.Inspection.ResetTelemetry();
        rig.Inspection.PublishDirtyRegion(mon1, new Win32.RECT { Left = 100, Top = 220, Right = 640, Bottom = 310 });
        var roiExpandHit = await rig.CallMcpToolAsync("desktop_wait_for", new
        {
            text = "FooterStatusReady",
            timeout_ms = 800,
            see_after = false
        });
        AssertEx.False(roiExpandHit.IsError, $"Bounded OCR expansion must find text outside initial ROI: {roiExpandHit.Text}");
    }

    private static async Task MixedDpi_NestedCrops_RemoteCanvases_AndNextStepReadOnlyPredictorAsync()
    {
        var monPrimary100 = new MonitorInfoDto
        {
            Index = 1, DeviceName = @"\\.\DISPLAY1", Label = "Primary 100%", IsPrimary = true,
            X = 0, Y = 0, Width = 1920, Height = 1080, WorkX = 0, WorkY = 0, WorkWidth = 1920, WorkHeight = 1040
        };
        var monLeft150 = new MonitorInfoDto
        {
            Index = 2, DeviceName = @"\\.\DISPLAY2", Label = "Left 4K 150% DPI", IsPrimary = false,
            X = -2880, Y = -240, Width = 2880, Height = 1620, WorkX = -2880, WorkY = -240, WorkWidth = 2880, WorkHeight = 1580
        };

        using var rig = new HeadlessTestRig(monPrimary100, monLeft150);

        // Put a remote canvas window (mstsc) on Monitor 2 (-2880, -240) at 150% scaling
        rig.Inspection.Windows.Add(new WindowInfoDto
        {
            Handle = 3003, Title = "Prod Jumpbox - Remote Desktop Connection", ProcessName = "mstsc",
            ProcessId = 909, MonitorIndex = 2, IsForeground = true,
            X = -2600, Y = -100, Width = 2200, Height = 1300, ZOrder = 0
        });
        // Remote canvas exposes 0 inner UIA buttons, only OCR text at (-1800, 520)
        rig.Inspection.OcrLines.Add(FakeDesktopInspectionProvider.MakeOcrLine("DeployNow", -1800, 520));

        // Switch to Monitor 2 via named capture, then nested crop around DeployNow, then click via OCR
        var seeRemote = await rig.CallMcpToolAsync("desktop_see_screen", new { window_title = "Prod Jumpbox" });
        AssertEx.False(seeRemote.IsError, $"See remote window on Mon 2 should succeed: {seeRemote.Text}");

        var cropRemote = await rig.CallMcpToolAsync("desktop_see_screen", new
        {
            region = new { x = 350, y = 240, width = 400, height = 250 }
        });
        AssertEx.False(cropRemote.IsError, "Nested crop on 150% negative-origin remote canvas should succeed");

        var clickRemote = await rig.CallMcpToolAsync("desktop_click", new { text = "DeployNow", see_after = false });
        AssertEx.False(clickRemote.IsError, $"OCR click on negative-origin 150% remote canvas should succeed: {clickRemote.Text}");
        AssertEx.Equal(1, rig.Input.Actions.Count, "Expected single click on remote canvas");
        AssertEx.True(rig.Input.Actions[0].X >= -1810 && rig.Input.Actions[0].X <= -1700,
            $"Expected negative-origin X near -1760 on Monitor 2, got {rig.Input.Actions[0].X}");

        // Verify P6.5 NextStepTargetPredictor: precomputes ONLY step i+1 read-only, discards on generation change, never pre-acts!
        var predictor = new NextStepTargetPredictor();
        var uiaList = new List<UiElementInfo>
        {
            new() { Id = 10, WindowHandle = 3003, ControlType = "Button", Name = "Confirm", ScreenX = -1500, ScreenY = 500, ScreenW = 90, ScreenH = 30 }
        };
        predictor.PrecomputeForNextStepOnly(
            sessionId: 1, uiGeneration: 5, monitorIndex: 2, fgWindowHandle: 3003,
            nextStepIndex: 1, elementName: "Confirm", automationId: null, controlType: "Button", textQuery: null,
            authorizedUia: uiaList, authorizedOcr: rig.Inspection.OcrLines);

        AssertEx.Equal(1, predictor.PrecomputeCount, "Expected 1 read-only precomputation");
        AssertEx.Equal(1, rig.Input.Actions.Count, "Predictor must NEVER pre-click, focus, or type");

        // Changed generation (6 != 5) MUST discard stale prediction!
        bool hitStale = predictor.TryTakeValidPrediction(1, currentUiGeneration: 6, currentMonitorIndex: 2, currentFgWindowHandle: 3003, stepIndex: 1, out var staleEntry);
        AssertEx.False(hitStale && staleEntry != null, "Predictor must discard candidates when generation changes");
        AssertEx.Equal(1, predictor.DiscardedStaleCount, "Expected stale discard count = 1");
    }
}
