using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using GeminiDesktop.Automation;
using GeminiDesktop.Host;
using GeminiDesktop.Mcp;
using GeminiDesktop.Models;
using GeminiDesktop.Native;
using Wpf = System.Windows;

namespace GeminiDesktop;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Any(a => a.Equals("--benchmark", StringComparison.OrdinalIgnoreCase)))
        {
            return RunBenchmarkAsync().GetAwaiter().GetResult();
        }

        bool mcpMode = args.Any(a => a.Equals("--mcp", StringComparison.OrdinalIgnoreCase));
        if (mcpMode)
        {
            return McpStdioServer.RunAsync().GetAwaiter().GetResult();
        }

        bool startInTray = args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));

        using var mutex = new Mutex(initiallyOwned: true, name: @"Local\GeminiDesktopHost.SingleInstance.v1", out bool createdNew);
        if (!createdNew)
        {
            // Another GUI host instance is already running: ask it to open its Control Panel unless --tray
            if (!startInTray)
            {
                _ = NamedPipeServer.SendOnceAsync(new IpcRequest { Command = "show_panel" }, 1500)
                    .GetAwaiter().GetResult();
            }
            return 0;
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) => NativeCursorManager.RestoreSystemCursors();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => NativeCursorManager.RestoreSystemCursors();

        var app = new Wpf.Application
        {
            ShutdownMode = Wpf.ShutdownMode.OnExplicitShutdown
        };

        try
        {
            using var host = new TrayHostApp(startMinimizedToTray: startInTray);
            return app.Run();
        }
        finally
        {
            NativeCursorManager.RestoreSystemCursors();
        }
    }

    private static async Task<int> RunBenchmarkAsync()
    {
        var lines = new List<string>();
        void Out(string s)
        {
            lines.Add(s);
            Console.WriteLine(s);
        }

        try
        {
            Out("=== DeepLink v1.7.1 Live Benchmark ===");
            var mm = new MonitorManager();
            var mons = mm.GetMonitors();
            var mon = mm.GetPrimaryMonitor();
            Out($"Monitors detected: {mons.Count} | Testing primary: {mon.Label} ({mon.DeviceName})");

            // 1. Timer precision test (10 x 4ms steps)
            using (var input = new InputEngine())
            {
                var swRaw = Stopwatch.StartNew();
                for (int i = 0; i < 10; i++) await Task.Delay(4);
                swRaw.Stop();

                input.SetHighResolutionTiming(true);
                var swHi = Stopwatch.StartNew();
                for (int i = 0; i < 10; i++) await InputEngine.PreciseDelayAsync(4, CancellationToken.None);
                swHi.Stop();
                input.SetHighResolutionTiming(false);

                Out($"Timer 10x4ms: default Task.Delay={swRaw.ElapsedMilliseconds}ms vs HighRes PreciseDelay={swHi.ElapsedMilliseconds}ms");
            }

            // 2. DXGI Desktop Duplication test (cold + warm + dirty-rect poll + non-black pixel check)
            using (var dxgi = new DxgiDesktopDuplicator())
            {
                var swCold = Stopwatch.StartNew();
                bool coldOk = dxgi.TryCaptureCrop(mon, 0, 0, mon.Width, mon.Height, out var bmpCold);
                swCold.Stop();

                bool nonBlack = false;
                if (bmpCold != null)
                {
                    // Sample pixels across diagonal to ensure non-black real frame
                    for (int s = 1; s <= 20; s++)
                    {
                        var c = bmpCold.GetPixel(mon.Width * s / 21, mon.Height * s / 21);
                        if (c.R > 0 || c.G > 0 || c.B > 0) { nonBlack = true; break; }
                    }
                    bmpCold.Dispose();
                }

                var swWarm = Stopwatch.StartNew();
                bool warmOk = dxgi.TryCaptureCrop(mon, 0, 0, mon.Width, mon.Height, out var bmpWarm);
                swWarm.Stop();
                bmpWarm?.Dispose();

                var swPoll = Stopwatch.StartNew();
                bool pollOk = dxgi.TryPollDirtyRects(mon, 10, out long dirtyArea, out int dirtyCount, out bool updated);
                swPoll.Stop();

                Out($"DXGI: cold={coldOk} ({swCold.ElapsedMilliseconds}ms, nonBlack={nonBlack}) | warm={warmOk} ({swWarm.ElapsedMilliseconds}ms) | dirtyPoll={pollOk} ({swPoll.ElapsedMilliseconds}ms, updated={updated}, rects={dirtyCount}, area={dirtyArea})");
            }

            // 3. UIA3 + Capture + OCR end-to-end test (cold & warm)
            using (var uia = new UiAutomationService(mm))
            using (var cap = new ScreenCaptureService(uia))
            {
                var swWin = Stopwatch.StartNew();
                var wins = uia.ListWindows();
                swWin.Stop();
                Out($"Windows listed: {wins.Count} in {swWin.ElapsedMilliseconds}ms | UIA Backend: {uia.BackendName} | Native OCR Available: {cap.NativeOcrAvailable}");

                var swUi = Stopwatch.StartNew();
                var uiOnly = cap.CaptureUiOnly(mon, 1280, SpeedProfile.Hyperdrive);
                swUi.Stop();
                int withState = uiOnly.Elements.Count(e => e.HasFocus || e.ToggleState != null || e.IsSelected.HasValue || e.ExpandState != null || e.AutomationId != null);
                Out($"UI-Only ({uiOnly.UiaBackend}): {uiOnly.Elements.Count} elements ({withState} with state/aid) in {swUi.ElapsedMilliseconds}ms | fg=\"{uiOnly.ForegroundWindow?.Title}\" ({uiOnly.ForegroundWindow?.ProcessName})");

                // Warm up capture once, then measure
                var c1 = await cap.CaptureMonitorAsync(mon, profile: SpeedProfile.Hyperdrive, runOcr: true);
                var swFull = Stopwatch.StartNew();
                var c2 = await cap.CaptureMonitorAsync(mon, profile: SpeedProfile.Hyperdrive, runOcr: true);
                swFull.Stop();

                var swNoImg = Stopwatch.StartNew();
                var cNoImg = await cap.CaptureMonitorAsync(mon, includeImage: false, profile: SpeedProfile.Hyperdrive, runOcr: true);
                swNoImg.Stop();

                int bogusStates = c2.Elements.Count(e => e.ToggleState == "indeterminate" || (e.IsReadOnly && e.ControlType is "Button" or "ListItem" or "TabItem"));
                Out($"Full Capture+UIA+NativeOCR (warm): total={swFull.ElapsedMilliseconds}ms [{c2.CaptureBackend} {c2.CaptureMs}ms | {c2.UiaBackend} {c2.UiaMs}ms/{c2.Elements.Count}el (bogusState={bogusStates}) | NativeOCR {c2.OcrMs}ms/{c2.OcrLines.Count}ln] img={c2.ImageWidth}x{c2.ImageHeight} ({c2.ImageBase64.Length / 1024}KB b64)");
                Out($"Text-Only Capture (include_image=false): total={swNoImg.ElapsedMilliseconds}ms [UIA {cNoImg.UiaMs}ms/{cNoImg.Elements.Count}el | NativeOCR {cNoImg.OcrMs}ms/{cNoImg.OcrLines.Count}ln]");

                if (c2.OcrLines.Count > 0)
                {
                    var sample = c2.OcrLines[0];
                    var matched = NativeOcrService.FindMatches(c2.OcrLines, sample.Text);
                    Out($"OCR sample match: \"{sample.Text}\" -> {matched.Count} match(es) @({matched.FirstOrDefault()?.CenterImageX},{matched.FirstOrDefault()?.CenterImageY})");
                }

                // Nested region crop test (PNG + 50px grid + exact offset math)
                var swCrop = Stopwatch.StartNew();
                var crop1 = await cap.CaptureMonitorAsync(mon, profile: SpeedProfile.Hyperdrive, runOcr: false,
                    regionX: 200, regionY: 100, regionW: 500, regionH: 350, previousImageCapture: c2);
                var crop2 = await cap.CaptureMonitorAsync(mon, profile: SpeedProfile.Hyperdrive, runOcr: false,
                    regionX: 50, regionY: 50, regionW: 200, regionH: 150, previousImageCapture: crop1);
                swCrop.Stop();
                Out($"Nested region crops: crop1={crop1.ImageWidth}x{crop1.ImageHeight} ({crop1.ImageMimeType}, grid={crop1.GridSpacingPx}px, off={crop1.CropOffsetMonitorX},{crop1.CropOffsetMonitorY}) -> crop2={crop2.ImageWidth}x{crop2.ImageHeight} ({crop2.ImageMimeType}, off={crop2.CropOffsetMonitorX},{crop2.CropOffsetMonitorY}) in {swCrop.ElapsedMilliseconds}ms");

                // Settle test on static desktop
                var baseSnap = cap.CaptureSettleBaseline(mon);
                var swSettle = Stopwatch.StartNew();
                var (settleMs, sawChange) = await cap.WaitForVisualStabilityAsync(mon, 35, 900, CancellationToken.None, baseSnap, SpeedProfile.Hyperdrive);
                swSettle.Stop();
                Out($"Hyper Settle (idle): {settleMs}ms (wall={swSettle.ElapsedMilliseconds}ms, sawChange={sawChange}, dxgiBaseline={baseSnap.DxgiActive})");
            }

            Out("=== BENCHMARK OK ===");
        }
        catch (Exception ex)
        {
            Out($"BENCHMARK FAILED: {ex}");
            return 1;
        }

        // WinExe suppresses stdout when launched without attached console unless redirected; write report file too
        string reportPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GeminiDesktop",
            "benchmark_latest.txt");
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(reportPath)!);
        System.IO.File.WriteAllLines(reportPath, lines);
        return 0;
    }
}
