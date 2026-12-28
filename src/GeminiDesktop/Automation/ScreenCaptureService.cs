using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using GeminiDesktop.Models;

namespace GeminiDesktop.Automation;

public sealed class ScreenCaptureService
{
    private readonly UiAutomationService _uia;
    private readonly string _captureDir;
    private static readonly ImageCodecInfo? JpegCodec = ImageCodecInfo.GetImageEncoders()
        .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    public ScreenCaptureService(UiAutomationService uia)
    {
        _uia = uia;
        _captureDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GeminiDesktop",
            "captures");
        Directory.CreateDirectory(_captureDir);
    }

    /// <summary>
    /// Fast zero-image UI tree snapshot (typically 40–150ms) so DeepLink can verify UI state,
    /// read fields, or locate element_ids without sending a screenshot over the wire.
    /// </summary>
    public ScreenCaptureResult CaptureUiOnly(MonitorInfoDto monitor, int targetWidth = 1280)
    {
        int targetW = monitor.Width > targetWidth ? targetWidth : monitor.Width;
        double ratio = (double)targetW / monitor.Width;
        int targetH = Math.Max(1, (int)Math.Round(monitor.Height * ratio));
        double scaleX = (double)monitor.Width / targetW;
        double scaleY = (double)monitor.Height / targetH;

        var windows = _uia.ListWindows(monitor.Index);
        var fgWin = windows.FirstOrDefault(w => w.IsForeground);
        var elements = _uia.CollectInteractiveElements(
            monitor, 0, 0, monitor.Width, monitor.Height, scaleX, scaleY, windows);

        return new ScreenCaptureResult
        {
            Monitor = monitor,
            ImageWidth = targetW,
            ImageHeight = targetH,
            ScaleX = scaleX,
            ScaleY = scaleY,
            CropOffsetMonitorX = 0,
            CropOffsetMonitorY = 0,
            Elements = elements,
            Windows = windows,
            ForegroundWindow = fgWin
        };
    }

    /// <summary>
    /// Captures ALL connected monitors simultaneously in parallel and composites them into a crisp,
    /// distortion-free labeled grid (2x2 for 3-4 monitors, 2x1 for 2 monitors) so Gemini can see
    /// every screen at once when the user didn't specify a monitor.
    /// </summary>
    public (string ImageBase64, string SavedPath, int Width, int Height, List<WindowInfoDto> AllWindows) CaptureAllMonitorsOverview(
        List<MonitorInfoDto> monitors,
        bool turboMode = false)
    {
        int count = monitors.Count;
        int cols = count == 1 ? 1 : 2;
        int rows = (int)Math.Ceiling(count / (double)cols);

        int tileW = count == 1 ? (turboMode ? 1024 : 1280) : (turboMode ? 720 : 840);
        int headerH = 30;
        int pad = 12;

        // Compute max aspect height across monitors for clean uniform grid cells
        int tileH = monitors.Max(m => Math.Max(200, (int)Math.Round(tileW * ((double)m.Height / Math.Max(1, m.Width)))));
        int cellH = tileH + headerH;

        int canvasW = cols * tileW + (cols + 1) * pad;
        int canvasH = rows * cellH + (rows + 1) * pad;

        // Grab all monitors + open windows concurrently
        var windowsTask = Task.Run(() => _uia.ListWindows());
        var tileTasks = monitors.Select(m => Task.Run(() =>
        {
            int h = Math.Max(1, (int)Math.Round(tileW * ((double)m.Height / Math.Max(1, m.Width))));
            using var raw = new Bitmap(m.Width, m.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(raw))
            {
                g.CopyFromScreen(m.X, m.Y, 0, 0, new Size(m.Width, m.Height), CopyPixelOperation.SourceCopy);
            }
            return ResizeFastCrisp(raw, tileW, h, turboMode);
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

                // Header bar
                var hdrRect = new Rectangle(x, y, tileW, headerH);
                g.FillRectangle(mon.IsSelected ? activeHeaderBg : headerBg, hdrRect);

                string badge = $"MONITOR {mon.Index}";
                string detail = $"  {mon.Label}{(mon.IsSelected ? "  [FRAMED]" : "")}";
                g.DrawString(badge, titleFont, accentBrush, x + 10, y + 6);
                var badgeSize = g.MeasureString(badge, titleFont);
                g.DrawString(detail, subFont, titleBrush, x + 10 + badgeSize.Width, y + 7);

                // Monitor image
                g.DrawImage(tile, x, y + headerH, tileW, tile.Height);

                // Frame around cell
                g.DrawRectangle(mon.IsSelected ? activeBorderPen : borderPen, x, y, tileW, headerH + tile.Height);
            }

            // If odd monitor count > 1 (e.g., 3 monitors in 2x2 grid), render a sleek DeepLink Map card in the empty bottom-right slot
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

                g.DrawString("Call desktop_see_screen(monitor_index=N) to focus & interact with a specific monitor.",
                    subFont, mutedBrush, x + 22, ly + 18);
            }
        }

        byte[] jpegBytes = EncodeJpeg(canvas, turboMode ? 72L : 78L);
        string savedPath = Path.Combine(_captureDir, "all_monitors.jpg");
        try { File.WriteAllBytes(savedPath, jpegBytes); } catch { }

        return (Convert.ToBase64String(jpegBytes), savedPath, canvasW, canvasH, allWindows);
    }

    private static readonly HashSet<string> AutoGridProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge", "chrome", "vivaldi", "firefox", "brave", "opera", "arc", "chromium",
        "sra-con", "mstsc", "vncviewer", "tvnviewer", "anydesk", "teamviewer",
        "vmware", "virtualboxvm", "vmconnect", "wfica32", "cdviewer", "rdpclip"
    };

    /// <summary>
    /// Parallelizes GDI screen grab + downscale alongside cached Windows UI Automation tree collection
    /// so both complete concurrently in ~70-150ms. Automatically overlays a clean 100px coordinate
    /// ruler grid on browsers, remote viewers, or sparse-UIA screens unless explicitly disabled.
    /// </summary>
    public ScreenCaptureResult CaptureMonitor(
        MonitorInfoDto monitor,
        bool annotate = true,
        bool includeUiTree = true,
        bool fullResolution = false,
        bool turboMode = false,
        bool? showGrid = null,
        int? regionX = null,
        int? regionY = null,
        int? regionW = null,
        int? regionH = null,
        int? previousImageWidth = null,
        int? previousImageHeight = null)
    {
        int cropMonX = 0;
        int cropMonY = 0;
        int cropW = monitor.Width;
        int cropH = monitor.Height;

        if (regionX.HasValue && regionY.HasValue && regionW.HasValue && regionH.HasValue &&
            regionW.Value > 20 && regionH.Value > 20)
        {
            double prevScaleX = previousImageWidth is > 0 ? (double)monitor.Width / previousImageWidth.Value : 1.0;
            double prevScaleY = previousImageHeight is > 0 ? (double)monitor.Height / previousImageHeight.Value : 1.0;

            cropMonX = Math.Clamp((int)Math.Round(regionX.Value * prevScaleX), 0, monitor.Width - 20);
            cropMonY = Math.Clamp((int)Math.Round(regionY.Value * prevScaleY), 0, monitor.Height - 20);
            cropW = Math.Clamp((int)Math.Round(regionW.Value * prevScaleX), 20, monitor.Width - cropMonX);
            cropH = Math.Clamp((int)Math.Round(regionH.Value * prevScaleY), 20, monitor.Height - cropMonY);
        }

        int maxWidth = fullResolution ? int.MaxValue : (turboMode ? 1024 : 1280);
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

        var uiaTask = (includeUiTree || annotate)
            ? Task.Run(() => _uia.CollectInteractiveElements(
                monitor, cropMonX, cropMonY, cropW, cropH, scaleX, scaleY, windows,
                timeoutMs: turboMode ? 400 : 600))
            : Task.FromResult(new List<UiElementInfo>());

        using var rawBmp = new Bitmap(cropW, cropH, PixelFormat.Format24bppRgb);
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

        using var finalBmp = (targetW == cropW && targetH == cropH)
            ? new Bitmap(rawBmp)
            : ResizeFastCrisp(rawBmp, targetW, targetH, turboMode);

        var elements = uiaTask.GetAwaiter().GetResult();

        bool effectiveGrid = showGrid ?? (
            (fgWin != null && AutoGridProcesses.Contains(fgWin.ProcessName)) ||
            elements.Count < 8
        );

        if (effectiveGrid)
        {
            DrawCoordinateGrid(finalBmp);
        }

        if (annotate && elements.Count > 0)
        {
            DrawSetOfMarkBadges(finalBmp, elements);
        }

        long jpegQuality = fullResolution ? 86L : (turboMode ? 70L : 76L);
        byte[] jpegBytes = EncodeJpeg(finalBmp, jpegQuality);
        string savedPath = Path.Combine(_captureDir, "latest.jpg");
        try { File.WriteAllBytes(savedPath, jpegBytes); } catch { }

        return new ScreenCaptureResult
        {
            Monitor = monitor,
            ImageWidth = targetW,
            ImageHeight = targetH,
            ScaleX = scaleX,
            ScaleY = scaleY,
            CropOffsetMonitorX = cropMonX,
            CropOffsetMonitorY = cropMonY,
            GridOverlayDrawn = effectiveGrid,
            SavedPath = savedPath,
            ImageBase64 = Convert.ToBase64String(jpegBytes),
            ImageMimeType = "image/jpeg",
            Elements = elements,
            Windows = windows,
            ForegroundWindow = fgWin
        };
    }

    private static Bitmap ResizeFastCrisp(Bitmap src, int width, int height, bool turboMode)
    {
        var dest = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(dest);
        g.CompositingQuality = turboMode ? CompositingQuality.HighSpeed : CompositingQuality.HighQuality;
        g.InterpolationMode = turboMode ? InterpolationMode.Bilinear : InterpolationMode.HighQualityBilinear;
        g.SmoothingMode = SmoothingMode.HighSpeed;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(src, 0, 0, width, height);
        return dest;
    }

    private static void DrawCoordinateGrid(Bitmap bmp)
    {
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        const int step = 100;
        using var majorPen = new Pen(Color.FromArgb(95, 56, 189, 248), 1f);
        using var minorPen = new Pen(Color.FromArgb(50, 226, 232, 240), 1f);
        using var dotBrush = new SolidBrush(Color.FromArgb(145, 56, 189, 248));
        using var labelBg = new SolidBrush(Color.FromArgb(205, 11, 16, 32));
        using var labelText = new SolidBrush(Color.FromArgb(255, 125, 211, 252));
        using var font = new Font("Consolas", 9.5f, FontStyle.Bold, GraphicsUnit.Pixel);

        // Vertical grid lines + top and bottom X ruler labels
        for (int x = step; x < bmp.Width; x += step)
        {
            bool major = (x % 200) == 0;
            g.DrawLine(major ? majorPen : minorPen, x, 0, x, bmp.Height);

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

        // Horizontal grid lines + left and right Y ruler labels
        for (int y = step; y < bmp.Height; y += step)
        {
            bool major = (y % 200) == 0;
            g.DrawLine(major ? majorPen : minorPen, 0, y, bmp.Width, y);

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

        // Subtle intersection dots at major 200px crossings
        for (int x = 200; x < bmp.Width; x += 200)
        {
            for (int y = 200; y < bmp.Height; y += 200)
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

        using var boxPen = new Pen(Color.FromArgb(190, 56, 189, 248), 1.5f);
        using var badgeBg = new SolidBrush(Color.FromArgb(235, 15, 23, 42));
        using var badgeBorder = new Pen(Color.FromArgb(255, 96, 165, 250), 1f);
        using var textBrush = new SolidBrush(Color.White);
        using var font = new Font("Segoe UI", 8.5f, FontStyle.Bold, GraphicsUnit.Pixel);

        foreach (var el in elements)
        {
            int x = Math.Clamp(el.ImageX, 0, bmp.Width - 2);
            int y = Math.Clamp(el.ImageY, 0, bmp.Height - 2);
            int w = Math.Clamp(el.ImageW, 2, bmp.Width - x - 1);
            int h = Math.Clamp(el.ImageH, 2, bmp.Height - y - 1);

            g.DrawRectangle(boxPen, x, y, w, h);

            string label = el.Id.ToString();
            var textSize = g.MeasureString(label, font);
            int bw = (int)Math.Ceiling(textSize.Width) + 4;
            int bh = (int)Math.Ceiling(textSize.Height);

            int bx = Math.Clamp(x, 0, bmp.Width - bw - 1);
            int by = y >= bh ? y - bh : y;

            var badgeRect = new Rectangle(bx, by, bw, bh);
            g.FillRectangle(badgeBg, badgeRect);
            g.DrawRectangle(badgeBorder, badgeRect);
            g.DrawString(label, font, textBrush, bx + 2, by);
        }
    }

    /// <summary>
    /// Waits briefly after an action until the monitor stops visually changing (for example,
    /// page renders, window animations, or web loading spinners) so screenshots rarely capture
    /// half-loaded states, while still returning fast (~220 to 300ms) for snappy local apps.
    /// </summary>
    public async Task<int> WaitForVisualStabilityAsync(
        MonitorInfoDto monitor,
        int minWaitMs,
        int maxWaitMs,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        int initialDelay = Math.Clamp(minWaitMs, 30, 1500);
        await Task.Delay(initialDelay, ct);

        int capMs = Math.Clamp(maxWaitMs, initialDelay + 120, 6000);
        byte[]? prev = SampleThumbnailRgb(monitor);
        if (prev == null) return (int)sw.ElapsedMilliseconds;

        int stableStreak = 0;
        while (sw.ElapsedMilliseconds < capMs)
        {
            await Task.Delay(110, ct);
            byte[]? curr = SampleThumbnailRgb(monitor);
            if (curr == null || curr.Length != prev.Length)
                break;

            int changedPixels = CountChangedSamplePixels(prev, curr, channelThreshold: 18);
            prev = curr;

            // Ignore tiny 1-6 pixel noise (blinking text carets or clock seconds),
            // wait while spinners, layouts, or repaints are still actively updating.
            if (changedPixels < 7)
            {
                stableStreak++;
                if (stableStreak >= 2)
                    break;
            }
            else
            {
                stableStreak = 0;
            }
        }

        return (int)sw.ElapsedMilliseconds;
    }

    private static byte[]? SampleThumbnailRgb(MonitorInfoDto monitor)
    {
        const int sampleW = 96;
        const int sampleH = 54;
        try
        {
            using var raw = new Bitmap(monitor.Width, monitor.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(raw))
            {
                g.CopyFromScreen(monitor.X, monitor.Y, 0, 0, new Size(monitor.Width, monitor.Height), CopyPixelOperation.SourceCopy);
            }

            using var thumb = new Bitmap(sampleW, sampleH, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(thumb))
            {
                g.InterpolationMode = InterpolationMode.Low;
                g.CompositingQuality = CompositingQuality.HighSpeed;
                g.DrawImage(raw, 0, 0, sampleW, sampleH);
            }

            var data = thumb.LockBits(new Rectangle(0, 0, sampleW, sampleH), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                int bytes = Math.Abs(data.Stride) * sampleH;
                byte[] buf = new byte[bytes];
                Marshal.Copy(data.Scan0, buf, 0, bytes);
                return buf;
            }
            finally
            {
                thumb.UnlockBits(data);
            }
        }
        catch
        {
            return null;
        }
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
}

internal static class ColorExtensions
{
    public static Color FromRgbLike(int r, int g, int b) => Color.FromArgb(255, r, g, b);
}
