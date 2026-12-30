using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using GeminiDesktop.Host;
using GeminiDesktop.Models;
using GeminiDesktop.Native;

namespace GeminiDesktop.Automation;

public sealed class SettleBaseline
{
    public byte[]? ThumbRgb { get; init; }
    public bool DxgiActive { get; init; }
}

public sealed class ScreenCaptureService : IDisposable
{
    private readonly UiAutomationService _uia;
    private readonly DxgiDesktopDuplicator _dxgi;
    private readonly bool _ownsDxgi;
    private readonly NativeOcrService _ocr = new();
    private readonly DisplayObservationBroker _broker;
    private readonly string _captureDir;
    private static readonly ImageCodecInfo? JpegCodec = ImageCodecInfo.GetImageEncoders()
        .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    public bool NativeOcrAvailable => _ocr.IsAvailable;
    public DisplayObservationBroker ObservationBroker => _broker;

    private static readonly HashSet<string> AutoGridProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge", "chrome", "vivaldi", "firefox", "brave", "opera", "arc", "chromium",
        "sra-con", "mstsc", "vncviewer", "tvnviewer", "anydesk", "teamviewer",
        "vmware", "virtualboxvm", "vmconnect", "wfica32", "cdviewer", "rdpclip"
    };

    private static readonly HashSet<string> RemoteCanvasProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "sra-con", "mstsc", "vncviewer", "tvnviewer", "anydesk", "teamviewer",
        "vmware", "virtualboxvm", "vmconnect", "wfica32", "cdviewer", "rdpclip"
    };

    public ScreenCaptureService(UiAutomationService uia, IMonotonicClock? clock = null, DxgiDesktopDuplicator? dxgiOverride = null)
    {
        _uia = uia;
        _dxgi = dxgiOverride ?? new DxgiDesktopDuplicator();
        _ownsDxgi = dxgiOverride == null;
        _broker = new DisplayObservationBroker(clock ?? new SystemMonotonicClock());
        _captureDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GeminiDesktop",
            "captures");
        Directory.CreateDirectory(_captureDir);
    }

    public static bool IsRemoteCanvasProcess(string? procName) =>
        !string.IsNullOrWhiteSpace(procName) && RemoteCanvasProcesses.Contains(procName);

    public static bool IsBrowserOrCanvasProcess(string? procName) =>
        !string.IsNullOrWhiteSpace(procName) && AutoGridProcesses.Contains(procName);

    /// <summary>
    /// Fast zero-image UI tree snapshot (typically 15-80ms with UIA3) so DeepLink can verify UI state,
    /// read fields, or locate element_ids without sending a screenshot over the wire.
    /// </summary>
    public ScreenCaptureResult CaptureUiOnly(MonitorInfoDto monitor, int targetWidth = 1280, SpeedProfile profile = SpeedProfile.Standard, int startingElementId = 1)
    {
        int targetW = monitor.Width > targetWidth ? targetWidth : monitor.Width;
        double ratio = (double)targetW / monitor.Width;
        int targetH = Math.Max(1, (int)Math.Round(monitor.Height * ratio));
        double scaleX = (double)monitor.Width / targetW;
        double scaleY = (double)monitor.Height / targetH;

        var sw = Stopwatch.StartNew();
        var windows = _uia.ListWindows(monitor.Index);
        var fgWin = windows.FirstOrDefault(w => w.IsForeground);
        var elements = _uia.CollectInteractiveElements(
            monitor, 0, 0, monitor.Width, monitor.Height, scaleX, scaleY, windows,
            timeoutMs: profile == SpeedProfile.Hyperdrive ? 260 : 420,
            startingElementId: startingElementId);
        sw.Stop();

        return new ScreenCaptureResult
        {
            Monitor = monitor,
            ImageWidth = targetW,
            ImageHeight = targetH,
            ScaleX = scaleX,
            ScaleY = scaleY,
            CropOffsetMonitorX = 0,
            CropOffsetMonitorY = 0,
            CropPhysicalWidth = monitor.Width,
            CropPhysicalHeight = monitor.Height,
            UiaBackend = _uia.BackendName,
            UiaMs = sw.ElapsedMilliseconds,
            ElevatedForegroundWarning = BuildElevatedWarning(fgWin),
            Elements = elements,
            Windows = windows,
            ForegroundWindow = fgWin
        };
    }

    /// <summary>
    /// Runs native Windows OCR directly on the current monitor frame at native 1:1 resolution
    /// (up to 2560px width, zero JPEG encode). Ideal for semantic text clicks and wait_for(text)
    /// across native apps, hybrid/WebView/Rust/Electron UIs, browsers, RDP, BeyondTrust, and VMs.
    /// </summary>
    public Task<(List<OcrLineInfo> Lines, long OcrMs, string Backend, OcrCompleteness Completeness)> CaptureOcrOnlyAsync(
        MonitorInfoDto monitor,
        CancellationToken ct,
        int maxWidth = 2560) =>
        CaptureOcrRegionCoreAsync(monitor, 0, 0, monitor.Width, monitor.Height, ct, maxWidth);

    /// <summary>
    /// P6.4 ROI-first OCR: inspects the changed or expected region first, expanding within the
    /// authorized monitor bounds only when the predicate is not yet satisfied.
    /// Reports Partial when only a tight ROI was evaluated so absence checks never trust partial scans.
    /// </summary>
    public async Task<(List<OcrLineInfo> Lines, long OcrMs, string Backend, bool UsedTightRoi, OcrCompleteness Completeness)> CaptureOcrRegionOrFullAsync(
        MonitorInfoDto monitor,
        Win32.RECT? preferredMonitorRelRoi,
        Func<IReadOnlyList<OcrLineInfo>, bool>? acceptRoiPredicate,
        CancellationToken ct)
    {
        if (!_ocr.IsAvailable)
            return (new List<OcrLineInfo>(), 0, "None", false, OcrCompleteness.Unavailable);

        if (preferredMonitorRelRoi.HasValue)
        {
            var r = preferredMonitorRelRoi.Value;
            int pad = 28;
            int rx = Math.Clamp(r.Left - pad, 0, Math.Max(0, monitor.Width - 64));
            int ry = Math.Clamp(r.Top - pad, 0, Math.Max(0, monitor.Height - 48));
            int rr = Math.Clamp(r.Right + pad, rx + 64, monitor.Width);
            int rb = Math.Clamp(r.Bottom + pad, ry + 48, monitor.Height);
            int rw = rr - rx;
            int rh = rb - ry;

            long roiArea = (long)rw * rh;
            long fullArea = (long)monitor.Width * monitor.Height;
            if (rw >= 48 && rh >= 32 && roiArea < fullArea * 3 / 4)
            {
                var (roiLines, roiMs, roiBackend, roiComp) = await CaptureOcrRegionCoreAsync(monitor, rx, ry, rw, rh, ct);
                if (roiComp == OcrCompleteness.Complete && (acceptRoiPredicate == null || acceptRoiPredicate(roiLines)))
                    return (roiLines, roiMs, roiBackend, true, OcrCompleteness.Partial);
            }
        }

        var (fullLines, fullMs, fullBackend, fullComp) = await CaptureOcrRegionCoreAsync(monitor, 0, 0, monitor.Width, monitor.Height, ct);
        return (fullLines, fullMs, fullBackend, false, fullComp);
    }

    private async Task<(List<OcrLineInfo> Lines, long OcrMs, string Backend, OcrCompleteness Completeness)> CaptureOcrRegionCoreAsync(
        MonitorInfoDto monitor,
        int cropMonX,
        int cropMonY,
        int cropW,
        int cropH,
        CancellationToken ct,
        int maxWidth = 2560)
    {
        if (!_ocr.IsAvailable)
            return (new List<OcrLineInfo>(), 0, "None", OcrCompleteness.Unavailable);

        var sw = Stopwatch.StartNew();
        using var raw = GrabCropBitmap(monitor, cropMonX, cropMonY, cropW, cropH, out string backend);

        int ocrW = raw.Width > maxWidth ? maxWidth : raw.Width;
        int ocrH = ocrW == raw.Width ? raw.Height : Math.Max(1, (int)Math.Round(raw.Height * ((double)ocrW / raw.Width)));
        double ocrToPhysX = (double)cropW / ocrW;
        double ocrToPhysY = (double)cropH / ocrH;

        int refImgW = monitor.Width > 1280 ? 1280 : monitor.Width;
        int refImgH = refImgW == monitor.Width ? monitor.Height : Math.Max(1, (int)Math.Round(monitor.Height * ((double)refImgW / monitor.Width)));
        double imgScaleX = (double)monitor.Width / refImgW;
        double imgScaleY = (double)monitor.Height / refImgH;

        Bitmap ocrBmp = (ocrW == raw.Width && ocrH == raw.Height) ? raw : ResizeCrisp(raw, ocrW, ocrH);
        try
        {
            var ocrRes = await _ocr.RecognizeWithStatusAsync(ocrBmp, monitor, cropMonX, cropMonY, ocrToPhysX, ocrToPhysY, imgScaleX, imgScaleY, ct);
            sw.Stop();
            return (ocrRes.Lines, sw.ElapsedMilliseconds, backend, ocrRes.Completeness);
        }
        finally
        {
            if (!ReferenceEquals(ocrBmp, raw))
                ocrBmp.Dispose();
        }
    }

    /// <summary>
    /// Captures ALL connected monitors simultaneously in parallel using DXGI (with GDI fallback)
    /// and composites them into a crisp labeled grid.
    /// </summary>
    public (string ImageBase64, string SavedPath, int Width, int Height, List<WindowInfoDto> AllWindows) CaptureAllMonitorsOverview(
        List<MonitorInfoDto> monitors,
        SpeedProfile profile = SpeedProfile.Standard)
    {
        int count = monitors.Count;
        int cols = count == 1 ? 1 : 2;
        int rows = (int)Math.Ceiling(count / (double)cols);

        int tileW = count == 1 ? 1280 : 840;
        int headerH = 30;
        int pad = 12;

        int tileH = monitors.Max(m => Math.Max(200, (int)Math.Round(tileW * ((double)m.Height / Math.Max(1, m.Width)))));
        int cellH = tileH + headerH;

        int canvasW = cols * tileW + (cols + 1) * pad;
        int canvasH = rows * cellH + (rows + 1) * pad;

        var windowsTask = Task.Run(() => _uia.ListWindows());
        var tileTasks = monitors.Select(m => Task.Run(() =>
        {
            int h = Math.Max(1, (int)Math.Round(tileW * ((double)m.Height / Math.Max(1, m.Width))));
            using var raw = GrabCropBitmap(m, 0, 0, m.Width, m.Height, out _);
            return ResizeCrisp(raw, tileW, h);
        })).ToArray();

        Task.WaitAll(tileTasks);
        var allWindows = windowsTask.GetAwaiter().GetResult();

        using var canvas = new Bitmap(canvasW, canvasH, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(canvas))
        {
            g.Clear(Color.FromArgb(11, 16, 32));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            using var headerBg = new SolidBrush(Color.FromArgb(24, 34, 58));
            using var activeHeaderBg = new SolidBrush(Color.FromArgb(26, 48, 86));
            using var borderPen = new Pen(Color.FromArgb(72, 118, 210), 2f);
            using var activeBorderPen = new Pen(Color.FromArgb(56, 189, 248), 2.5f);
            using var titleFont = new Font("Segoe UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var subFont = new Font("Segoe UI", 11f, FontStyle.Regular, GraphicsUnit.Pixel);
            using var titleBrush = new SolidBrush(Color.FromArgb(255, 248, 250, 252));
            using var accentBrush = new SolidBrush(Color.FromArgb(56, 189, 248));
            using var mutedBrush = new SolidBrush(Color.FromArgb(148, 163, 184));

            for (int i = 0; i < count; i++)
            {
                var mon = monitors[i];
                using var tile = tileTasks[i].Result;

                int col = i % cols;
                int row = i / cols;
                int x = pad + col * (tileW + pad);
                int y = pad + row * (cellH + pad);

                var hdrRect = new Rectangle(x, y, tileW, headerH);
                g.FillRectangle(mon.IsSelected ? activeHeaderBg : headerBg, hdrRect);

                string badge = $"MONITOR {mon.Index}";
                string detail = $"  {mon.Label}{(mon.IsSelected ? "  [FRAMED]" : "")}";
                g.DrawString(badge, titleFont, accentBrush, x + 10, y + 6);
                var badgeSize = g.MeasureString(badge, titleFont);
                g.DrawString(detail, subFont, titleBrush, x + 10 + badgeSize.Width, y + 7);

                g.DrawImage(tile, x, y + headerH, tileW, tile.Height);
                g.DrawRectangle(mon.IsSelected ? activeBorderPen : borderPen, x, y, tileW, headerH + tile.Height);
            }

            if (count > 1 && count % cols != 0)
            {
                int col = count % cols;
                int row = count / cols;
                int x = pad + col * (tileW + pad);
                int y = pad + row * (cellH + pad);

                using var cardBg = new SolidBrush(Color.FromArgb(18, 25, 44));
                using var cardPen = new Pen(Color.FromArgb(45, 58, 92), 1.5f);
                g.FillRectangle(cardBg, x, y, tileW, cellH);
                g.DrawRectangle(cardPen, x, y, tileW, cellH);

                g.DrawString("✦ DeepLink Multi-Monitor Overview", titleFont, accentBrush, x + 22, y + 24);
                g.DrawString("Physical display layout (Left → Right):", subFont, mutedBrush, x + 22, y + 52);

                int ly = y + 84;
                foreach (var mon in monitors)
                {
                    string line = $"• Monitor {mon.Index}: {mon.Label}{(mon.IsSelected ? "  ← Currently Framed" : "")}";
                    g.DrawString(line, subFont, mon.IsSelected ? accentBrush : titleBrush, x + 26, ly);
                    ly += 26;
                }

                g.DrawString("Call desktop_see_screen(monitor_index=N) or pass window_title/process_name to focus.",
                    subFont, mutedBrush, x + 22, ly + 18);
            }
        }

        byte[] jpegBytes = EncodeJpeg(canvas, 78L);
        string savedPath = Path.Combine(_captureDir, "all_monitors.jpg");
        SaveBytesFireAndForget(savedPath, jpegBytes);

        return (Convert.ToBase64String(jpegBytes), savedPath, canvasW, canvasH, allWindows);
    }

    /// <summary>
    /// High-speed 3-way parallel capture: DXGI GPU frame grab + native UIA3 + native-resolution
    /// Windows OCR (all overlapping concurrently with the 1280px resize!).
    /// - Runs OCR on native 1:1 pixels (up to 2560px) so small & dark-mode UI text stays crisp.
    /// - Runs parallel OCR by default whenever enableAutoOcr is ON (even on hybrid/custom/WebView apps
    ///   and elevated modals), eliminating unnecessary image-read round-trips.
    /// - Supports includeImage: false for ultra-fast ~65ms UIA3+OCR snapshots with zero image encode.
    /// </summary>
    public async Task<ScreenCaptureResult> CaptureMonitorAsync(
        MonitorInfoDto monitor,
        bool? annotate = null,
        bool includeUiTree = true,
        bool includeImage = true,
        bool fullResolution = false,
        SpeedProfile profile = SpeedProfile.Standard,
        bool? showGrid = null,
        bool? runOcr = null,
        bool enableAutoOcr = true,
        int? regionX = null,
        int? regionY = null,
        int? regionW = null,
        int? regionH = null,
        ScreenCaptureResult? previousImageCapture = null,
        (int ScreenX, int ScreenY)? lastClickMarker = null,
        int startingElementId = 1,
        CancellationToken ct = default)
    {
        int cropMonX = 0;
        int cropMonY = 0;
        int cropW = monitor.Width;
        int cropH = monitor.Height;
        bool isRegionCrop = false;

        if (regionX.HasValue && regionY.HasValue && regionW.HasValue && regionH.HasValue &&
            regionW.Value > 20 && regionH.Value > 20)
        {
            isRegionCrop = true;
            if (previousImageCapture != null && previousImageCapture.Monitor.Index == monitor.Index)
            {
                // Properly compose nested crops onto previousImageCapture's physical offset & scale
                cropMonX = Math.Clamp(
                    previousImageCapture.CropOffsetMonitorX + (int)Math.Round(regionX.Value * previousImageCapture.ScaleX),
                    0, monitor.Width - 20);
                cropMonY = Math.Clamp(
                    previousImageCapture.CropOffsetMonitorY + (int)Math.Round(regionY.Value * previousImageCapture.ScaleY),
                    0, monitor.Height - 20);
                cropW = Math.Clamp((int)Math.Round(regionW.Value * previousImageCapture.ScaleX), 20, monitor.Width - cropMonX);
                cropH = Math.Clamp((int)Math.Round(regionH.Value * previousImageCapture.ScaleY), 20, monitor.Height - cropMonY);
            }
            else
            {
                cropMonX = Math.Clamp(regionX.Value, 0, monitor.Width - 20);
                cropMonY = Math.Clamp(regionY.Value, 0, monitor.Height - 20);
                cropW = Math.Clamp(regionW.Value, 20, monitor.Width - cropMonX);
                cropH = Math.Clamp(regionH.Value, 20, monitor.Height - cropMonY);
            }
        }

        // Decoupled crisp resolution: never degrade Turbo/Hyper below 1280px (tiny text becomes unreadable)
        int maxWidth = fullResolution ? int.MaxValue : 1280;
        int targetW = cropW;
        int targetH = cropH;
        if (cropW > maxWidth)
        {
            double ratio = (double)maxWidth / cropW;
            targetW = maxWidth;
            targetH = Math.Max(1, (int)Math.Round(cropH * ratio));
        }

        double scaleX = (double)cropW / targetW;
        double scaleY = (double)cropH / targetH;

        var windows = _uia.ListWindows(monitor.Index);
        var fgWin = windows.FirstOrDefault(w => w.IsForeground);
        bool isRemoteCanvas = IsRemoteCanvasProcess(fgWin?.ProcessName);
        bool isBrowserOrCanvas = IsBrowserOrCanvasProcess(fgWin?.ProcessName);
        bool isElevatedFg = fgWin != null && fgWin.IsElevated && !Win32.CurrentProcessIsElevated;

        int uiaTimeoutMs = isRemoteCanvas
            ? 70
            : (profile == SpeedProfile.Hyperdrive ? 240 : 340);

        long uiaMs = 0;
        var uiaTask = (includeUiTree || (includeImage && annotate == true)) && !isElevatedFg
            ? Task.Run(() =>
            {
                var swU = Stopwatch.StartNew();
                var els = _uia.CollectInteractiveElements(
                    monitor, cropMonX, cropMonY, cropW, cropH, scaleX, scaleY, windows,
                    maxElements: isRemoteCanvas ? 20 : 80,
                    timeoutMs: uiaTimeoutMs,
                    shallowOnly: isRemoteCanvas,
                    startingElementId: startingElementId);
                swU.Stop();
                uiaMs = swU.ElapsedMilliseconds;
                return els;
            }, ct)
            : Task.FromResult(new List<UiElementInfo>());

        bool shouldRunOcr = _ocr.IsAvailable && (runOcr == true || (runOcr != false && enableAutoOcr));
        bool needPixels = includeImage || shouldRunOcr;

        var swCap = Stopwatch.StartNew();
        string captureBackend = "None";
        using Bitmap? rawBmp = needPixels
            ? GrabCropBitmap(monitor, cropMonX, cropMonY, cropW, cropH, out captureBackend)
            : null;

        long ocrMs = 0;
        Task<OcrRecognitionResult>? ocrTask = null;
        if (shouldRunOcr && rawBmp != null)
        {
            const int maxOcrWidth = 2560;
            Bitmap? scaledOcrBmp = null;
            double ocrToPhysX = 1.0, ocrToPhysY = 1.0;
            Windows.Graphics.Imaging.SoftwareBitmap? ocrSoftBmp;
            try
            {
                if (rawBmp.Width > maxOcrWidth)
                {
                    int ow = maxOcrWidth;
                    int oh = Math.Max(1, (int)Math.Round(rawBmp.Height * ((double)ow / rawBmp.Width)));
                    scaledOcrBmp = ResizeCrisp(rawBmp, ow, oh);
                    ocrToPhysX = (double)cropW / ow;
                    ocrToPhysY = (double)cropH / oh;
                    ocrSoftBmp = NativeOcrService.CreateSoftwareBitmap(scaledOcrBmp);
                }
                else
                {
                    ocrSoftBmp = NativeOcrService.CreateSoftwareBitmap(rawBmp);
                }
            }
            finally
            {
                scaledOcrBmp?.Dispose();
            }

            if (ocrSoftBmp != null)
            {
                double ox = ocrToPhysX, oy = ocrToPhysY;
                ocrTask = Task.Run(async () =>
                {
                    var swOcr = Stopwatch.StartNew();
                    var res = await _ocr.RecognizeWithStatusAsync(ocrSoftBmp, monitor, cropMonX, cropMonY, ox, oy, scaleX, scaleY, ct);
                    swOcr.Stop();
                    ocrMs = swOcr.ElapsedMilliseconds;
                    return res;
                }, ct);
            }
            else
            {
                ocrTask = Task.FromResult(new OcrRecognitionResult(new List<OcrLineInfo>(), OcrCompleteness.Failed, "Could not create SoftwareBitmap for OCR."));
            }
        }

        // Resize for the visual screenshot concurrently while UIA3 & OCR execute on background threads!
        Bitmap? workingBmp = null;
        if (includeImage && rawBmp != null)
        {
            workingBmp = (targetW == cropW && targetH == cropH)
                ? rawBmp
                : ResizeCrisp(rawBmp, targetW, targetH);
        }
        swCap.Stop();

        try
        {
            var elements = await uiaTask;
            var ocrResult = ocrTask != null
                ? await ocrTask
                : new OcrRecognitionResult(new List<OcrLineInfo>(), OcrCompleteness.Unavailable);
            var ocrLines = ocrResult.Lines;
            var ocrCompleteness = shouldRunOcr
                ? (isRegionCrop && ocrResult.Completeness == OcrCompleteness.Complete ? OcrCompleteness.Partial : ocrResult.Completeness)
                : OcrCompleteness.Unavailable;

            bool effectiveGrid = includeImage && (showGrid ?? (isBrowserOrCanvas || isElevatedFg || elements.Count < 8 || isRegionCrop));
            int gridStep = (isRegionCrop && Math.Max(targetW, targetH) <= 700) ? 50 : 100;
            bool effectiveAnnotate = includeImage && (annotate ?? (!isRemoteCanvas && (!isBrowserOrCanvas || elements.Count <= 28)));

            int? lastClickImgX = null, lastClickImgY = null;
            string imageBase64 = string.Empty;
            string mimeType = "image/jpeg";
            string savedPath = string.Empty;

            if (includeImage && workingBmp != null)
            {
                if (effectiveGrid)
                {
                    DrawCoordinateGrid(workingBmp, gridStep);
                }

                if (effectiveAnnotate && elements.Count > 0)
                {
                    DrawSetOfMarkBadges(workingBmp, elements);
                }

                if (lastClickMarker.HasValue)
                {
                    int relX = lastClickMarker.Value.ScreenX - (monitor.X + cropMonX);
                    int relY = lastClickMarker.Value.ScreenY - (monitor.Y + cropMonY);
                    if (relX >= 0 && relX < cropW && relY >= 0 && relY < cropH)
                    {
                        int cx = Math.Clamp((int)Math.Round(relX / scaleX), 0, workingBmp.Width - 1);
                        int cy = Math.Clamp((int)Math.Round(relY / scaleY), 0, workingBmp.Height - 1);
                        lastClickImgX = cx;
                        lastClickImgY = cy;
                        DrawLastClickCrosshair(workingBmp, cx, cy);
                    }
                }

                // Use lossless PNG for tight region crops (crisp text & tiny payload), high-clarity JPEG otherwise
                bool usePng = isRegionCrop && targetW <= 900 && targetH <= 700;
                byte[] encodedBytes;
                string fileName;

                if (usePng)
                {
                    encodedBytes = EncodePng(workingBmp);
                    mimeType = "image/png";
                    fileName = "latest.png";
                }
                else
                {
                    long jpegQuality = fullResolution ? 88L : 82L;
                    encodedBytes = EncodeJpeg(workingBmp, jpegQuality);
                    mimeType = "image/jpeg";
                    fileName = "latest.jpg";
                }

                imageBase64 = Convert.ToBase64String(encodedBytes);
                savedPath = Path.Combine(_captureDir, fileName);
                SaveBytesFireAndForget(savedPath, encodedBytes);
            }

            return new ScreenCaptureResult
            {
                Monitor = monitor,
                ImageWidth = targetW,
                ImageHeight = targetH,
                ScaleX = scaleX,
                ScaleY = scaleY,
                CropOffsetMonitorX = cropMonX,
                CropOffsetMonitorY = cropMonY,
                CropPhysicalWidth = cropW,
                CropPhysicalHeight = cropH,
                GridOverlayDrawn = effectiveGrid,
                GridSpacingPx = gridStep,
                CaptureBackend = captureBackend,
                UiaBackend = _uia.BackendName,
                CaptureMs = swCap.ElapsedMilliseconds,
                UiaMs = uiaMs,
                OcrMs = ocrMs,
                OcrRan = shouldRunOcr,
                OcrCompleteness = ocrCompleteness,
                LastClickImageX = lastClickImgX,
                LastClickImageY = lastClickImgY,
                ElevatedForegroundWarning = BuildElevatedWarning(fgWin),
                SavedPath = savedPath,
                ImageBase64 = imageBase64,
                ImageMimeType = mimeType,
                Elements = elements,
                OcrLines = ocrLines,
                Windows = windows,
                ForegroundWindow = fgWin
            };
        }
        finally
        {
            if (workingBmp != null && !ReferenceEquals(workingBmp, rawBmp))
                workingBmp.Dispose();
        }
    }

    private Bitmap GrabCropBitmap(MonitorInfoDto monitor, int cropMonX, int cropMonY, int cropW, int cropH, out string backend)
    {
        if (TryCaptureDxgiCropAndPublish(_dxgi, _broker, monitor, cropMonX, cropMonY, cropW, cropH, out var dxgiBmp) && dxgiBmp != null)
        {
            backend = "DXGI";
            return dxgiBmp;
        }

        backend = "GDI";
        var rawBmp = new Bitmap(cropW, cropH, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(rawBmp))
        {
            g.CopyFromScreen(
                monitor.X + cropMonX,
                monitor.Y + cropMonY,
                0,
                0,
                new Size(cropW, cropH),
                CopyPixelOperation.SourceCopy);
        }
        return rawBmp;
    }

    public static bool TryCaptureDxgiCropAndPublish(
        DxgiDesktopDuplicator dxgi,
        DisplayObservationBroker broker,
        MonitorInfoDto monitor,
        int cropMonX,
        int cropMonY,
        int cropW,
        int cropH,
        out Bitmap? bitmap)
    {
        if (dxgi.TryCaptureCrop(monitor, cropMonX, cropMonY, cropW, cropH, out bitmap, out long dirtyArea, out var dirtyUnion, out bool frameUpdated) && bitmap != null)
        {
            if (frameUpdated && dirtyArea > 0)
                broker.PublishChange(monitor, dirtyArea, dirtyUnion, "DXGI");
            return true;
        }
        return false;
    }

    /// <summary>
    /// Captures a lightweight pre-action baseline so WaitForVisualStabilityAsync can distinguish
    /// "action finished and settled on NEW UI" from "slow web page hasn't started painting yet".
    /// </summary>
    public SettleBaseline CaptureSettleBaseline(MonitorInfoDto monitor)
    {
        bool dxgiOk = _dxgi.TryPollDirtyRects(monitor, 0, out long dirtyArea, out _, out bool updated, out var unionRect);
        if (dxgiOk && updated && dirtyArea > 0)
            _broker.PublishChange(monitor, dirtyArea, unionRect, "DXGI");
        byte[]? thumb = SampleThumbnailFastGdi(monitor);
        return new SettleBaseline { DxgiActive = dxgiOk, ThumbRgb = thumb };
    }

    public delegate bool TryPollDxgiDirtyWithRectDelegate(MonitorInfoDto monitor, int waitTimeoutMs, out long dirtyArea, out bool updated, out Win32.RECT dirtyUnionRect);

    /// <summary>
    /// Hardware-accelerated visual settle:
    /// - Uses DXGI dirty-rect metadata (zero CPU pixel copies, <1ms/poll) when available,
    ///   publishing actual dirty rectangles to DisplayObservationBroker on every observed frame change.
    /// - Falls back to direct GDI StretchBlt into a 96x54 DIB (zero full-res allocations!) and publishes
    ///   the bounding rectangle of changed thumbnail cells to DisplayObservationBroker.
    /// </summary>
    public Task<(int ElapsedMs, bool SawVisualChange)> WaitForVisualStabilityAsync(
        MonitorInfoDto monitor,
        int minWaitMs,
        int maxWaitMs,
        CancellationToken ct,
        SettleBaseline? baseline = null,
        SpeedProfile profile = SpeedProfile.Standard)
    {
        return WaitForVisualStabilityCoreAsync(
            monitor,
            minWaitMs,
            maxWaitMs,
            new SystemMonotonicClock(),
            baseline,
            profile,
            (MonitorInfoDto mon, int waitMs, out long dirtyArea, out bool updated, out Win32.RECT unionRect) =>
                _dxgi.TryPollDirtyRects(mon, waitMs, out dirtyArea, out _, out updated, out unionRect),
            SampleThumbnailFastGdi,
            _broker,
            ct);
    }

    public static async Task<(int ElapsedMs, bool SawVisualChange)> WaitForVisualStabilityCoreAsync(
        MonitorInfoDto monitor,
        int minWaitMs,
        int maxWaitMs,
        IMonotonicClock clock,
        SettleBaseline? baseline,
        SpeedProfile profile,
        TryPollDxgiDirtyWithRectDelegate tryPollDxgi,
        Func<MonitorInfoDto, byte[]?> sampleThumbGdi,
        DisplayObservationBroker? broker,
        CancellationToken ct)
    {
        long startMs = clock.ElapsedMs;
        int initialDelay = Math.Clamp(minWaitMs, 20, 1200);
        if (clock is SystemMonotonicClock)
            await InputEngine.PreciseDelayAsync(initialDelay, ct);
        else
            await clock.DelayAsync(initialDelay, ct);

        int capMs = Math.Clamp(maxWaitMs, initialDelay + 120, 6000);
        int responseWaitCap = profile == SpeedProfile.Hyperdrive
            ? Math.Min(capMs, 175)
            : Math.Min(capMs, 280);

        int pollIntervalMs = profile == SpeedProfile.Hyperdrive ? 35 : 60;
        long significantDirtyPx = Math.Max(2200, (long)(monitor.Width * monitor.Height * 0.0012));

        // Fast Path: DXGI dirty-rect hardware event polling
        if (tryPollDxgi(monitor, 0, out long initDirtyArea, out bool initUpdated, out var initUnionRect))
        {
            if (initUpdated && initDirtyArea > 0)
                broker?.PublishChange(monitor, initDirtyArea, initUnionRect, "DXGI");

            bool sawChange = initUpdated && initDirtyArea >= significantDirtyPx;
            int quietStreak = 0;
            int smallAnimStreak = 0;

            while (clock.ElapsedMs - startMs < capMs)
            {
                ct.ThrowIfCancellationRequested();
                bool ok = tryPollDxgi(monitor, pollIntervalMs, out long dirtyArea, out bool updated, out var unionRect);
                if (!ok) break; // fallback below if DXGI lost access mid-wait

                if (!(clock is SystemMonotonicClock))
                    await clock.DelayAsync(pollIntervalMs, ct);

                if (updated && dirtyArea > 0)
                    broker?.PublishChange(monitor, dirtyArea, unionRect, "DXGI");

                if (updated && dirtyArea >= significantDirtyPx)
                {
                    sawChange = true;
                    quietStreak = 0;
                    // If dirty area is tiny (<1.5% of screen, e.g. a small loading spinner/video) repeatedly, plateau out cleanly
                    long smallAnimCap = (long)(monitor.Width * monitor.Height * 0.015);
                    if (dirtyArea < smallAnimCap)
                    {
                        smallAnimStreak++;
                        if (smallAnimStreak >= 5)
                            return ((int)(clock.ElapsedMs - startMs), true);
                    }
                    else
                    {
                        smallAnimStreak = 0;
                    }
                }
                else
                {
                    quietStreak++;
                    if (sawChange && quietStreak >= 2)
                        return ((int)(clock.ElapsedMs - startMs), true);

                    if (!sawChange && clock.ElapsedMs - startMs >= responseWaitCap)
                        return ((int)(clock.ElapsedMs - startMs), false);
                }
            }

            return ((int)(clock.ElapsedMs - startMs), sawChange);
        }

        // Fallback Path: Direct GDI StretchBlt into 96x54 buffer (zero full-res Bitmap allocations!)
        byte[]? baseThumb = baseline?.ThumbRgb;
        byte[]? prev = sampleThumbGdi(monitor);
        if (prev == null) return ((int)(clock.ElapsedMs - startMs), false);

        bool gdiSawChange = false;
        if (baseThumb != null && baseThumb.Length == prev.Length)
        {
            var (initDelta, initGdiRect, initGdiArea) = MeasureChangedThumbRegion(baseThumb, prev, 16, monitor);
            if (initDelta >= 8)
            {
                gdiSawChange = true;
                broker?.PublishChange(monitor, initGdiArea, initGdiRect, "GDI");
            }
        }

        int gdiStableStreak = 0;
        int gdiSmallAnimStreak = 0;

        while (clock.ElapsedMs - startMs < capMs)
        {
            if (clock is SystemMonotonicClock)
                await InputEngine.PreciseDelayAsync(pollIntervalMs, ct);
            else
                await clock.DelayAsync(pollIntervalMs, ct);

            byte[]? curr = sampleThumbGdi(monitor);
            if (curr == null || curr.Length != prev.Length)
                break;

            var (delta, gdiRect, gdiArea) = MeasureChangedThumbRegion(prev, curr, 18, monitor);
            prev = curr;

            if (delta >= 7)
            {
                gdiSawChange = true;
                gdiStableStreak = 0;
                broker?.PublishChange(monitor, gdiArea, gdiRect, "GDI");
                if (delta < 35)
                {
                    gdiSmallAnimStreak++;
                    if (gdiSmallAnimStreak >= 5)
                        break;
                }
                else
                {
                    gdiSmallAnimStreak = 0;
                }
            }
            else
            {
                gdiStableStreak++;
                if (gdiSawChange && gdiStableStreak >= 2)
                    break;
                if (!gdiSawChange && clock.ElapsedMs - startMs >= responseWaitCap)
                    break;
            }
        }

        return ((int)(clock.ElapsedMs - startMs), gdiSawChange);
    }

    public delegate bool TryPollDxgiDirtyDelegate(MonitorInfoDto monitor, out long dirtyArea, out bool updated);

    /// <summary>
    /// Explicit wait for a visual screen update within the full caller-specified monotonic deadline
    /// (survives post-action short settle caps and 6s ceilings; works on both DXGI and GDI backends,
    /// feeding observed dirty rectangles to DisplayObservationBroker).
    /// </summary>
    public Task<(bool Changed, int ElapsedMs)> WaitForExplicitVisualChangeAsync(
        MonitorInfoDto monitor,
        int timeoutMs,
        IMonotonicClock clock,
        CancellationToken ct,
        SettleBaseline? baseline = null,
        SpeedProfile profile = SpeedProfile.Standard)
    {
        return WaitForExplicitVisualChangeCoreAsync(
            monitor,
            timeoutMs,
            clock,
            baseline,
            profile,
            (MonitorInfoDto mon, int waitMs, out long dirtyArea, out bool updated, out Win32.RECT unionRect) =>
                _dxgi.TryPollDirtyRects(mon, waitMs, out dirtyArea, out _, out updated, out unionRect),
            SampleThumbnailFastGdi,
            _broker,
            ct);
    }

    public static Task<(bool Changed, int ElapsedMs)> WaitForExplicitVisualChangeCoreAsync(
        MonitorInfoDto monitor,
        int timeoutMs,
        IMonotonicClock clock,
        SettleBaseline? baseline,
        SpeedProfile profile,
        TryPollDxgiDirtyDelegate tryPollDxgi,
        Func<MonitorInfoDto, byte[]?> sampleThumbGdi,
        CancellationToken ct) =>
        WaitForExplicitVisualChangeCoreAsync(
            monitor,
            timeoutMs,
            clock,
            baseline,
            profile,
            (MonitorInfoDto mon, int _, out long dirtyArea, out bool updated, out Win32.RECT unionRect) =>
            {
                bool ok = tryPollDxgi(mon, out dirtyArea, out updated);
                unionRect = new Win32.RECT { Left = 0, Top = 0, Right = mon.Width, Bottom = mon.Height };
                return ok;
            },
            sampleThumbGdi,
            broker: null,
            ct);

    public static async Task<(bool Changed, int ElapsedMs)> WaitForExplicitVisualChangeCoreAsync(
        MonitorInfoDto monitor,
        int timeoutMs,
        IMonotonicClock clock,
        SettleBaseline? baseline,
        SpeedProfile profile,
        TryPollDxgiDirtyWithRectDelegate tryPollDxgi,
        Func<MonitorInfoDto, byte[]?> sampleThumbGdi,
        DisplayObservationBroker? broker,
        CancellationToken ct)
    {
        long startMs = clock.ElapsedMs;
        int budgetMs = Math.Clamp(timeoutMs, 0, 20000);
        long deadlineMs = startMs + budgetMs;
        int pollMs = profile == SpeedProfile.Hyperdrive ? 35 : 60;
        long significantDirtyPx = Math.Max(2200, (long)(monitor.Width * monitor.Height * 0.0012));

        SettleBaseline effectiveBase = baseline ?? new SettleBaseline
        {
            DxgiActive = tryPollDxgi(monitor, 0, out _, out _, out _),
            ThumbRgb = sampleThumbGdi(monitor)
        };

        // Fast Path: DXGI dirty-rect hardware polling
        if (effectiveBase.DxgiActive && tryPollDxgi(monitor, 0, out long initDirty, out bool initUpd, out var initUnion))
        {
            if (initUpd && initDirty > 0)
                broker?.PublishChange(monitor, initDirty, initUnion, "DXGI");

            bool sawChange = initUpd && initDirty >= significantDirtyPx;
            if (!sawChange && baseline?.ThumbRgb != null)
            {
                byte[]? initThumb = sampleThumbGdi(monitor);
                if (initThumb != null && initThumb.Length == baseline.ThumbRgb.Length)
                {
                    var (initDelta, initGdiRect, initGdiArea) = MeasureChangedThumbRegion(baseline.ThumbRgb, initThumb, 16, monitor);
                    if (initDelta >= 8)
                    {
                        sawChange = true;
                        broker?.PublishChange(monitor, initGdiArea, initGdiRect, "GDI");
                    }
                }
            }

            int quietStreak = 0;
            bool dxgiLost = false;

            while (clock.ElapsedMs < deadlineMs)
            {
                ct.ThrowIfCancellationRequested();
                long remaining = deadlineMs - clock.ElapsedMs;
                if (remaining <= 0) break;

                await clock.DelayAsync((int)Math.Min(pollMs, remaining), ct);

                bool ok = tryPollDxgi(monitor, 0, out long dirtyArea, out bool updated, out var dirtyUnion);
                if (!ok)
                {
                    dxgiLost = true;
                    break;
                }

                if (updated && dirtyArea > 0)
                    broker?.PublishChange(monitor, dirtyArea, dirtyUnion, "DXGI");

                if (updated && dirtyArea >= significantDirtyPx)
                {
                    sawChange = true;
                    quietStreak = 0;
                }
                else if (sawChange)
                {
                    quietStreak++;
                    if (quietStreak >= 2)
                        return (true, (int)(clock.ElapsedMs - startMs));
                }
            }

            if (!dxgiLost)
                return (sawChange, (int)(clock.ElapsedMs - startMs));

            if (sawChange)
                return (true, (int)(clock.ElapsedMs - startMs));
            if (clock.ElapsedMs >= deadlineMs)
                return (false, (int)(clock.ElapsedMs - startMs));
        }

        // Fallback Path: GDI 96x54 thumbnail diff across the remaining unified monotonic deadline
        byte[]? baseThumb = effectiveBase.ThumbRgb ?? sampleThumbGdi(monitor);
        if (baseThumb == null)
            return (false, (int)(clock.ElapsedMs - startMs));

        byte[]? initCurr = baseline?.ThumbRgb != null ? sampleThumbGdi(monitor) : baseThumb;
        byte[] prev = initCurr ?? baseThumb;
        bool gdiSawChange = false;
        if (initCurr != null && initCurr.Length == baseThumb.Length)
        {
            var (initD, initR, initA) = MeasureChangedThumbRegion(baseThumb, initCurr, 16, monitor);
            if (initD >= 8)
            {
                gdiSawChange = true;
                broker?.PublishChange(monitor, initA, initR, "GDI");
            }
        }
        int gdiQuiet = 0;

        while (clock.ElapsedMs < deadlineMs)
        {
            ct.ThrowIfCancellationRequested();
            long remaining = deadlineMs - clock.ElapsedMs;
            if (remaining <= 0) break;

            await clock.DelayAsync((int)Math.Min(pollMs, remaining), ct);

            byte[]? curr = sampleThumbGdi(monitor);
            if (curr != null && curr.Length == prev.Length)
            {
                var (deltaFromBase, rectFromBase, areaFromBase) = MeasureChangedThumbRegion(baseThumb, curr, 16, monitor);
                var (deltaStep, rectStep, areaStep) = MeasureChangedThumbRegion(prev, curr, 18, monitor);
                prev = curr;

                if (deltaStep >= 7 || (!gdiSawChange && deltaFromBase >= 8))
                {
                    gdiSawChange = true;
                    gdiQuiet = 0;
                    if (deltaStep >= 7)
                        broker?.PublishChange(monitor, areaStep, rectStep, "GDI");
                    else
                        broker?.PublishChange(monitor, areaFromBase, rectFromBase, "GDI");
                }
                else if (gdiSawChange)
                {
                    gdiQuiet++;
                    if (gdiQuiet >= 2)
                        return (true, (int)(clock.ElapsedMs - startMs));
                }
            }
        }

        return (gdiSawChange, (int)(clock.ElapsedMs - startMs));
    }

    /// <summary>
    /// Direct GDI StretchBlt from screen HDC into a tiny 96x54 DIB (~2-5ms with zero full-res allocation).
    /// </summary>
    private static byte[]? SampleThumbnailFastGdi(MonitorInfoDto monitor)
    {
        const int sampleW = 96;
        const int sampleH = 54;
        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr hDib = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;

        try
        {
            screenDc = Win32.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return null;

            memDc = Win32.CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return null;

            var bmi = new Win32.BITMAPINFO
            {
                bmiHeader = new Win32.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
                    biWidth = sampleW,
                    biHeight = -sampleH,
                    biPlanes = 1,
                    biBitCount = 24,
                    biCompression = Win32.BI_RGB
                }
            };

            hDib = Win32.CreateDIBSection(memDc, ref bmi, Win32.DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
            if (hDib == IntPtr.Zero || bits == IntPtr.Zero) return null;

            oldObj = Win32.SelectObject(memDc, hDib);
            Win32.SetStretchBltMode(memDc, Win32.COLORONCOLOR);
            bool ok = Win32.StretchBlt(
                memDc, 0, 0, sampleW, sampleH,
                screenDc, monitor.X, monitor.Y, monitor.Width, monitor.Height,
                Win32.SRCCOPY);

            if (!ok) return null;

            int stride = ((sampleW * 3 + 3) / 4) * 4;
            byte[] buf = new byte[stride * sampleH];
            Marshal.Copy(bits, buf, 0, buf.Length);
            return buf;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) Win32.SelectObject(memDc, oldObj);
            if (hDib != IntPtr.Zero) Win32.DeleteObject(hDib);
            if (memDc != IntPtr.Zero) Win32.DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) Win32.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static Bitmap ResizeCrisp(Bitmap src, int width, int height)
    {
        var dest = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(dest);
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.SmoothingMode = SmoothingMode.HighSpeed;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(src, 0, 0, width, height);
        return dest;
    }

    /// <summary>
    /// Dual-contrast precision ruler grid readable on BOTH pure-white web pages and pure-black terminals,
    /// with 50px edge sub-ticks (or 50px full grid on tight region crops).
    /// </summary>
    private static void DrawCoordinateGrid(Bitmap bmp, int step = 100)
    {
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        int majorStep = step * 2;
        int tickStep = Math.Max(25, step / 2);

        // Dual-contrast strokes: dark slate base + vivid cyan accent so lines never vanish on white OR black UIs
        using var majorDarkPen = new Pen(Color.FromArgb(65, 15, 23, 42), 1.5f);
        using var majorCyanPen = new Pen(Color.FromArgb(115, 2, 132, 199), 1f);
        using var minorPen = new Pen(Color.FromArgb(85, 71, 85, 105), 1f) { DashStyle = DashStyle.Dot };
        using var tickPen = new Pen(Color.FromArgb(160, 56, 189, 248), 1.2f);
        using var dotBrush = new SolidBrush(Color.FromArgb(170, 14, 165, 233));
        using var labelBg = new SolidBrush(Color.FromArgb(220, 11, 16, 32));
        using var labelText = new SolidBrush(Color.FromArgb(255, 125, 211, 252));
        using var font = new Font("Consolas", 9.5f, FontStyle.Bold, GraphicsUnit.Pixel);

        // 50px sub-ticks along top & left borders
        for (int x = tickStep; x < bmp.Width; x += tickStep)
        {
            if (x % step != 0)
                g.DrawLine(tickPen, x, 0, x, 6);
        }
        for (int y = tickStep; y < bmp.Height; y += tickStep)
        {
            if (y % step != 0)
                g.DrawLine(tickPen, 0, y, 6, y);
        }

        // Vertical grid lines + top/bottom X ruler labels
        for (int x = step; x < bmp.Width; x += step)
        {
            bool major = (x % majorStep) == 0;
            if (major)
            {
                g.DrawLine(majorDarkPen, x, 0, x, bmp.Height);
                g.DrawLine(majorCyanPen, x, 0, x, bmp.Height);
            }
            else
            {
                g.DrawLine(minorPen, x, 0, x, bmp.Height);
            }

            string lbl = x.ToString();
            var sz = g.MeasureString(lbl, font);
            int lw = (int)Math.Ceiling(sz.Width) + 2;
            int lh = (int)Math.Ceiling(sz.Height);
            int lx = Math.Clamp(x - lw / 2, 1, bmp.Width - lw - 1);
            g.FillRectangle(labelBg, lx, 1, lw, lh);
            g.DrawString(lbl, font, labelText, lx + 1, 1);

            if (major && bmp.Height > 300)
            {
                int by = bmp.Height - lh - 1;
                g.FillRectangle(labelBg, lx, by, lw, lh);
                g.DrawString(lbl, font, labelText, lx + 1, by);
            }
        }

        // Horizontal grid lines + left/right Y ruler labels
        for (int y = step; y < bmp.Height; y += step)
        {
            bool major = (y % majorStep) == 0;
            if (major)
            {
                g.DrawLine(majorDarkPen, 0, y, bmp.Width, y);
                g.DrawLine(majorCyanPen, 0, y, bmp.Width, y);
            }
            else
            {
                g.DrawLine(minorPen, 0, y, bmp.Width, y);
            }

            string lbl = y.ToString();
            var sz = g.MeasureString(lbl, font);
            int lw = (int)Math.Ceiling(sz.Width) + 2;
            int lh = (int)Math.Ceiling(sz.Height);
            int ly = Math.Clamp(y - lh / 2, 1, bmp.Height - lh - 1);
            g.FillRectangle(labelBg, 1, ly, lw, lh);
            g.DrawString(lbl, font, labelText, 2, ly);

            if (major && bmp.Width > 400)
            {
                int rx = bmp.Width - lw - 1;
                g.FillRectangle(labelBg, rx, ly, lw, lh);
                g.DrawString(lbl, font, labelText, rx + 1, ly);
            }
        }

        // Intersection dots at major crossings
        for (int x = majorStep; x < bmp.Width; x += majorStep)
        {
            for (int y = majorStep; y < bmp.Height; y += majorStep)
            {
                g.FillEllipse(dotBrush, x - 2, y - 2, 4, 4);
            }
        }
    }

    private static void DrawSetOfMarkBadges(Bitmap bmp, List<UiElementInfo> elements)
    {
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        using var boxPen = new Pen(Color.FromArgb(185, 14, 165, 233), 1.5f);
        using var focusPen = new Pen(Color.FromArgb(230, 168, 85, 247), 2f);
        using var badgeBg = new SolidBrush(Color.FromArgb(235, 15, 23, 42));
        using var badgeBorder = new Pen(Color.FromArgb(255, 96, 165, 250), 1f);
        using var textBrush = new SolidBrush(Color.White);
        using var font = new Font("Segoe UI", 9f, FontStyle.Bold, GraphicsUnit.Pixel);

        var placedBadges = new List<Rectangle>(elements.Count);

        foreach (var el in elements)
        {
            int x = Math.Clamp(el.ImageX, 0, bmp.Width - 2);
            int y = Math.Clamp(el.ImageY, 0, bmp.Height - 2);
            int w = Math.Clamp(el.ImageW, 2, bmp.Width - x - 1);
            int h = Math.Clamp(el.ImageH, 2, bmp.Height - y - 1);

            g.DrawRectangle(el.HasFocus ? focusPen : boxPen, x, y, w, h);

            string label = el.Id.ToString();
            var textSize = g.MeasureString(label, font);
            int bw = (int)Math.Ceiling(textSize.Width) + 4;
            int bh = (int)Math.Ceiling(textSize.Height);

            // Try top-left, then top-right, then inside top-left, then bottom-left to avoid overlapping other badges
            Rectangle[] candidates =
            {
                new(Math.Clamp(x, 0, bmp.Width - bw - 1), y >= bh ? y - bh : y, bw, bh),
                new(Math.Clamp(x + w - bw, 0, bmp.Width - bw - 1), y >= bh ? y - bh : y, bw, bh),
                new(Math.Clamp(x, 0, bmp.Width - bw - 1), Math.Clamp(y, 0, bmp.Height - bh - 1), bw, bh),
                new(Math.Clamp(x, 0, bmp.Width - bw - 1), Math.Clamp(y + h, 0, bmp.Height - bh - 1), bw, bh)
            };

            Rectangle chosen = candidates[0];
            foreach (var cand in candidates)
            {
                if (!placedBadges.Any(p => p.IntersectsWith(cand)))
                {
                    chosen = cand;
                    break;
                }
            }
            placedBadges.Add(chosen);

            g.FillRectangle(badgeBg, chosen);
            g.DrawRectangle(badgeBorder, chosen);
            g.DrawString(label, font, textBrush, chosen.X + 2, chosen.Y);
        }
    }

    /// <summary>
    /// Draws a high-contrast magenta/white crosshair at the exact pixel clicked on see_after captures
    /// (never visible on the user's real monitor) so the model can immediately see & self-correct any miss.
    /// </summary>
    private static void DrawLastClickCrosshair(Bitmap bmp, int cx, int cy)
    {
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using var outlinePen = new Pen(Color.FromArgb(230, 15, 23, 42), 3.2f);
        using var crossPen = new Pen(Color.FromArgb(245, 244, 63, 94), 1.8f); // vivid rose-magenta

        const int r = 11;
        g.DrawEllipse(outlinePen, cx - r, cy - r, r * 2, r * 2);
        g.DrawLine(outlinePen, cx - r - 4, cy, cx + r + 4, cy);
        g.DrawLine(outlinePen, cx, cy - r - 4, cx, cy + r + 4);

        g.DrawEllipse(crossPen, cx - r, cy - r, r * 2, r * 2);
        g.DrawLine(crossPen, cx - r - 4, cy, cx + r + 4, cy);
        g.DrawLine(crossPen, cx, cy - r - 4, cx, cy + r + 4);
    }

    private static string? BuildElevatedWarning(WindowInfoDto? fgWin)
    {
        if (fgWin != null && fgWin.IsElevated && !Win32.CurrentProcessIsElevated)
        {
            return $"ELEVATED WINDOW (UIPI): Active window \"{fgWin.Title}\" ({fgWin.ProcessName}) is running as Administrator while DeepLink is non-elevated. Mouse/keyboard input to this window will be blocked by Windows UIPI unless DeepLink is run as Administrator or the user interacts directly (use desktop_pause_for_user).";
        }
        return null;
    }

    private static (int ChangedCells, Win32.RECT MonitorRelRect, long AreaPx) MeasureChangedThumbRegion(
        byte[] a,
        byte[] b,
        int channelThreshold,
        MonitorInfoDto monitor)
    {
        const int sampleW = 96;
        const int sampleH = 54;
        int expectedStride = ((sampleW * 3 + 3) / 4) * 4;
        bool isFullGrid = a.Length == expectedStride * sampleH && b.Length == a.Length;

        if (!isFullGrid)
        {
            int count = CountChangedSamplePixels(a, b, channelThreshold);
            var full = new Win32.RECT { Left = 0, Top = 0, Right = monitor.Width, Bottom = monitor.Height };
            long area = count > 0 ? Math.Max(4096L, (long)monitor.Width * monitor.Height * count / Math.Max(1, a.Length / 3)) : 0;
            return (count, full, area);
        }

        int changed = 0;
        int minX = sampleW, minY = sampleH, maxX = -1, maxY = -1;
        for (int y = 0; y < sampleH; y++)
        {
            int rowOff = y * expectedStride;
            for (int x = 0; x < sampleW; x++)
            {
                int i = rowOff + x * 3;
                if (Math.Abs(a[i] - b[i]) > channelThreshold ||
                    Math.Abs(a[i + 1] - b[i + 1]) > channelThreshold ||
                    Math.Abs(a[i + 2] - b[i + 2]) > channelThreshold)
                {
                    changed++;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (changed == 0 || maxX < minX || maxY < minY)
            return (0, default, 0);

        int l = (int)Math.Floor(minX * (double)monitor.Width / sampleW);
        int t = (int)Math.Floor(minY * (double)monitor.Height / sampleH);
        int r = (int)Math.Ceiling((maxX + 1) * (double)monitor.Width / sampleW);
        int bot = (int)Math.Ceiling((maxY + 1) * (double)monitor.Height / sampleH);
        var rect = new Win32.RECT
        {
            Left = Math.Clamp(l, 0, monitor.Width),
            Top = Math.Clamp(t, 0, monitor.Height),
            Right = Math.Clamp(r, 0, monitor.Width),
            Bottom = Math.Clamp(bot, 0, monitor.Height)
        };
        long areaPx = (long)Math.Max(1, rect.Width) * Math.Max(1, rect.Height);
        return (changed, rect, areaPx);
    }

    private static int CountChangedSamplePixels(byte[] a, byte[] b, int channelThreshold)
    {
        int changed = 0;
        for (int i = 0; i + 2 < a.Length; i += 3)
        {
            if (Math.Abs(a[i] - b[i]) > channelThreshold ||
                Math.Abs(a[i + 1] - b[i + 1]) > channelThreshold ||
                Math.Abs(a[i + 2] - b[i + 2]) > channelThreshold)
            {
                changed++;
            }
        }
        return changed;
    }

    private static byte[] EncodeJpeg(Bitmap bmp, long quality)
    {
        using var ms = new MemoryStream(65536);
        if (JpegCodec != null)
        {
            using var encParams = new EncoderParameters(1);
            encParams.Param[0] = new EncoderParameter(Encoder.Quality, quality);
            bmp.Save(ms, JpegCodec, encParams);
        }
        else
        {
            bmp.Save(ms, ImageFormat.Jpeg);
        }
        return ms.ToArray();
    }

    private static byte[] EncodePng(Bitmap bmp)
    {
        using var ms = new MemoryStream(65536);
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static void SaveBytesFireAndForget(string path, byte[] bytes)
    {
        _ = Task.Run(() =>
        {
            try { File.WriteAllBytes(path, bytes); } catch { }
        });
    }

    public void Dispose()
    {
        _broker.Dispose();
        if (_ownsDxgi)
            _dxgi.Dispose();
    }
}
