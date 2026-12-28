using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace GeminiDesktop.Native;

/// <summary>
/// Replaces the Windows OS cursor with a native 32-bit ARGB glowing DeepLink pointer
/// while an active computer-use session is running, eliminating the duplicate white arrow
/// drawn above WPF overlay windows. Always restores the user's Windows cursor scheme on
/// Pause, ESC, End Session, Observer Mode, setting toggle, or process exit.
/// </summary>
public static class NativeCursorManager
{
    private static readonly object SyncLock = new();
    private static bool _isApplied;

    private static readonly uint[] CursorSlots =
    {
        Win32.OCR_NORMAL,
        Win32.OCR_HAND,
        Win32.OCR_IBEAM,
        Win32.OCR_APPSTARTING,
        Win32.OCR_WAIT
    };

    public static bool IsApplied
    {
        get { lock (SyncLock) return _isApplied; }
    }

    public static bool ApplyDeepLinkCursor()
    {
        lock (SyncLock)
        {
            if (_isApplied) return true;

            IntPtr masterCursor = IntPtr.Zero;
            try
            {
                int size = Math.Clamp(Win32.GetSystemMetrics(Win32.SM_CXCURSOR), 32, 64);
                // Render at least 40px so the glowing border and 4-point sparkle stay razor sharp
                size = Math.Max(size, 40);

                using var bmp = RenderDeepLinkCursorBitmap(size, out int hotX, out int hotY);
                masterCursor = CreateArgbCursorFromBitmap(bmp, hotX, hotY);
                if (masterCursor == IntPtr.Zero)
                    return false;

                bool anyApplied = false;
                foreach (uint slot in CursorSlots)
                {
                    IntPtr copy = Win32.CopyIcon(masterCursor);
                    if (copy == IntPtr.Zero) continue;

                    // SetSystemCursor takes ownership of 'copy' on success
                    if (Win32.SetSystemCursor(copy, slot))
                    {
                        anyApplied = true;
                    }
                    else
                    {
                        Win32.DestroyIcon(copy);
                    }
                }

                _isApplied = anyApplied;
                return _isApplied;
            }
            catch
            {
                RestoreSystemCursorsInternal(force: true);
                return false;
            }
            finally
            {
                if (masterCursor != IntPtr.Zero)
                    Win32.DestroyIcon(masterCursor);
            }
        }
    }

    public static void RestoreSystemCursors(bool force = false)
    {
        lock (SyncLock)
        {
            RestoreSystemCursorsInternal(force);
        }
    }

    private static void RestoreSystemCursorsInternal(bool force)
    {
        if (!_isApplied && !force) return;
        try
        {
            Win32.SystemParametersInfo(Win32.SPI_SETCURSORS, 0, IntPtr.Zero, 0);
        }
        catch { }
        finally
        {
            _isApplied = false;
        }
    }

    private static Bitmap RenderDeepLinkCursorBitmap(int size, out int hotX, out int hotY)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        // Scale original 32-unit vector coordinates with clean margin for the outer glow
        float pad = Math.Max(3f, size * 0.08f);
        float scale = (size - pad * 2f) / 30f;

        PointF Pt(float vx, float vy) => new(pad + vx * scale, pad + vy * scale);

        hotX = (int)Math.Round(pad);
        hotY = (int)Math.Round(pad);

        // Sleek DeepLink pointer polygon (matches FrameOverlayWindow arrow geometry)
        var arrowPts = new[]
        {
            Pt(0f, 0f),
            Pt(0f, 24f),
            Pt(6.5f, 18.2f),
            Pt(11.4f, 28f),
            Pt(14.8f, 26.3f),
            Pt(10.1f, 16.6f),
            Pt(18.2f, 16.2f)
        };

        using var arrowPath = new GraphicsPath();
        arrowPath.AddPolygon(arrowPts);

        // Soft layered cyan/violet outer glow behind the pointer
        using (var glowPen1 = new Pen(Color.FromArgb(48, 56, 189, 248), Math.Max(4.5f, 4.2f * scale)) { LineJoin = LineJoin.Round })
        using (var glowPen2 = new Pen(Color.FromArgb(92, 139, 92, 246), Math.Max(2.6f, 2.5f * scale)) { LineJoin = LineJoin.Round })
        {
            g.DrawPath(glowPen1, arrowPath);
            g.DrawPath(glowPen2, arrowPath);
        }

        // Deep obsidian fill for high contrast on both light and dark screens
        using (var bodyBrush = new SolidBrush(Color.FromArgb(245, 11, 16, 32)))
        {
            g.FillPath(bodyBrush, arrowPath);
        }

        // Luminous gradient border (blue -> violet -> cyan)
        using (var gradBrush = new LinearGradientBrush(
            new RectangleF(0, 0, size, size),
            Color.FromArgb(255, 96, 165, 250),
            Color.FromArgb(255, 34, 211, 238),
            45f))
        {
            var cb = new ColorBlend(3)
            {
                Colors = new[]
                {
                    Color.FromArgb(255, 96, 165, 250),
                    Color.FromArgb(255, 168, 85, 247),
                    Color.FromArgb(255, 34, 211, 238)
                },
                Positions = new[] { 0f, 0.5f, 1f }
            };
            gradBrush.InterpolationColors = cb;

            using var borderPen = new Pen(gradBrush, Math.Max(1.8f, 1.8f * scale)) { LineJoin = LineJoin.Round };
            g.DrawPath(borderPen, arrowPath);
        }

        // Crisp 4-point inner sparkle embedded inside the arrow
        float cx = pad + 6.4f * scale;
        float cy = pad + 12.2f * scale;
        float rOuter = 4.6f * scale;
        float rInner = 1.25f * scale;

        var sparklePts = new[]
        {
            new PointF(cx, cy - rOuter),
            new PointF(cx + rInner, cy - rInner),
            new PointF(cx + rOuter, cy),
            new PointF(cx + rInner, cy + rInner),
            new PointF(cx, cy + rOuter),
            new PointF(cx - rInner, cy + rInner),
            new PointF(cx - rOuter, cy),
            new PointF(cx - rInner, cy - rInner)
        };

        using var sparkleBrush = new LinearGradientBrush(
            new RectangleF(cx - rOuter, cy - rOuter, rOuter * 2f, rOuter * 2f),
            Color.FromArgb(255, 147, 197, 253),
            Color.FromArgb(255, 103, 232, 249),
            45f);
        g.FillPolygon(sparkleBrush, sparklePts);

        return bmp;
    }

    private static IntPtr CreateArgbCursorFromBitmap(Bitmap bmp, int hotX, int hotY)
    {
        int w = bmp.Width;
        int h = bmp.Height;

        var bmi = new Win32.BITMAPINFO
        {
            bmiHeader = new Win32.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h, // top-down DIB matching BitmapData scan order
                biPlanes = 1,
                biBitCount = 32,
                biCompression = Win32.BI_RGB
            }
        };

        IntPtr hbmColor = Win32.CreateDIBSection(IntPtr.Zero, ref bmi, Win32.DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
        if (hbmColor == IntPtr.Zero || bits == IntPtr.Zero)
            return IntPtr.Zero;

        IntPtr hbmMask = IntPtr.Zero;
        try
        {
            var rect = new Rectangle(0, 0, w, h);
            var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int totalBytes = Math.Abs(data.Stride) * h;
                byte[] buffer = new byte[totalBytes];
                Marshal.Copy(data.Scan0, buffer, 0, totalBytes);
                Marshal.Copy(buffer, 0, bits, totalBytes);
            }
            finally
            {
                bmp.UnlockBits(data);
            }

            // All-zero 1bpp mask lets Windows use the full 32-bit per-pixel alpha channel from hbmColor
            hbmMask = Win32.CreateBitmap(w, h, 1, 1, IntPtr.Zero);
            if (hbmMask == IntPtr.Zero)
                return IntPtr.Zero;

            var iconInfo = new Win32.ICONINFO
            {
                fIcon = false,
                xHotspot = hotX,
                yHotspot = hotY,
                hbmMask = hbmMask,
                hbmColor = hbmColor
            };

            return Win32.CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            if (hbmMask != IntPtr.Zero) Win32.DeleteObject(hbmMask);
            if (hbmColor != IntPtr.Zero) Win32.DeleteObject(hbmColor);
        }
    }
}
