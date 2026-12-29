using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using GeminiDesktop.Models;
using GeminiDesktop.Native;

namespace GeminiDesktop.Automation;

/// <summary>
/// Zero-dependency, GPU-accelerated DXGI Desktop Duplication (IDXGIOutputDuplication) capture
/// engine using verified Windows 10/11 SDK COM vtable offsets.
/// Provides ~3-10ms frame capture and sub-millisecond hardware dirty-rect polling for instant
/// visual settle detection, with transparent fallback to GDI on unsupported/HDR/RDP outputs.
/// </summary>
public sealed unsafe class DxgiDesktopDuplicator : IDisposable
{
    private const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
    private const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
    private const int DXGI_ERROR_UNSUPPORTED = unchecked((int)0x887A0004);
    private const uint D3D11_SDK_VERSION = 7;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_USAGE_STAGING = 3;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_MAP_READ = 1;
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM_SRGB = 91;

    private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IID_IDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private readonly ConcurrentDictionary<string, MonitorSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(in Guid riid, out IntPtr ppFactory);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        uint driverType,
        IntPtr software,
        uint flags,
        uint* pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out IntPtr ppDevice,
        out uint pFeatureLevel,
        out IntPtr ppImmediateContext);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_OUTPUT_DESC
    {
        public fixed char DeviceName[32];
        public Win32.RECT DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_OUTDUPL_POINTER_POSITION
    {
        public Win32.POINT Position;
        public int Visible;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_OUTDUPL_FRAME_INFO
    {
        public long LastPresentTime;
        public long LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced;
        public int ProtectedContentMaskedOut;
        public DXGI_OUTDUPL_POINTER_POSITION PointerPosition;
        public uint TotalMetadataBufferSize;
        public uint PointerShapeBufferSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public uint SampleCount;
        public uint SampleQuality;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    private sealed class MonitorSession : IDisposable
    {
        public readonly object Sync = new();
        public readonly string DeviceName;
        public IntPtr Device;
        public IntPtr Context;
        public IntPtr Duplication;
        public IntPtr StagingTexture;
        public int Width;
        public int Height;
        public byte[]? CachedBgra;
        public bool HasValidFrame;
        public long LastPresentTime;
        public long CooldownUntilMs;

        public MonitorSession(string deviceName) => DeviceName = deviceName;

        public void ReleaseResources()
        {
            ComRelease(ref StagingTexture);
            ComRelease(ref Duplication);
            ComRelease(ref Context);
            ComRelease(ref Device);
            HasValidFrame = false;
            Width = 0;
            Height = 0;
        }

        public void Dispose()
        {
            lock (Sync)
            {
                ReleaseResources();
                CachedBgra = null;
            }
        }
    }

    /// <summary>
    /// Polls DXGI hardware dirty rects without copying any GPU frame to CPU memory (~0.3-1.5ms).
    /// Returns false if DXGI is unavailable on this monitor so caller can fall back to GDI.
    /// </summary>
    public bool TryPollDirtyRects(
        MonitorInfoDto monitor,
        int waitTimeoutMs,
        out long dirtyAreaPx,
        out int dirtyRectCount,
        out bool frameUpdated)
    {
        dirtyAreaPx = 0;
        dirtyRectCount = 0;
        frameUpdated = false;

        if (_disposed || string.IsNullOrWhiteSpace(monitor.DeviceName))
            return false;

        var session = _sessions.GetOrAdd(monitor.DeviceName, d => new MonitorSession(d));
        lock (session.Sync)
        {
            if (!EnsureInitialized(session, monitor))
                return false;

            int hr = DuplAcquireNextFrame(session.Duplication, (uint)Math.Clamp(waitTimeoutMs, 0, 250), out var info, out IntPtr resource);
            if (hr == DXGI_ERROR_WAIT_TIMEOUT)
            {
                return true; // DXGI healthy, simply zero new frames during timeout
            }

            if (hr == DXGI_ERROR_ACCESS_LOST || hr < 0)
            {
                session.ReleaseResources();
                return false;
            }

            try
            {
                if (info.LastPresentTime != 0 || info.AccumulatedFrames > 0)
                {
                    frameUpdated = true;
                    session.LastPresentTime = info.LastPresentTime;

                    if (info.TotalMetadataBufferSize > 0)
                    {
                        var (area, count) = ReadDirtyRectArea(session.Duplication, info.TotalMetadataBufferSize);
                        dirtyAreaPx = area;
                        dirtyRectCount = count;
                    }
                    else if (info.AccumulatedFrames > 0)
                    {
                        dirtyAreaPx = (long)session.Width * session.Height;
                        dirtyRectCount = 1;
                    }

                    // Keep our cached CPU copy fresh whenever a visual frame actually arrives
                    // so the subsequent CaptureRegion call completes in ~1-2ms with zero re-acquire!
                    CopyResourceToCache(session, resource);
                }
                return true;
            }
            finally
            {
                ComRelease(ref resource);
                _ = DuplReleaseFrame(session.Duplication);
            }
        }
    }

    /// <summary>
    /// Captures the full monitor or a monitor-relative crop into a 24bpp/32bpp Bitmap using DXGI.
    /// Returns false on HDR, rotated, or unsupported outputs so the caller seamlessly uses GDI.
    /// </summary>
    public bool TryCaptureCrop(
        MonitorInfoDto monitor,
        int cropMonX,
        int cropMonY,
        int cropW,
        int cropH,
        out Bitmap? bitmap)
    {
        bitmap = null;
        if (_disposed || string.IsNullOrWhiteSpace(monitor.DeviceName))
            return false;

        var session = _sessions.GetOrAdd(monitor.DeviceName, d => new MonitorSession(d));
        lock (session.Sync)
        {
            if (!EnsureInitialized(session, monitor))
                return false;

            // Drain any pending frames quickly (at most 2 passes) so we always capture the latest present
            int maxWait = session.HasValidFrame ? 8 : 90;
            for (int pass = 0; pass < 2; pass++)
            {
                int hr = DuplAcquireNextFrame(session.Duplication, (uint)(pass == 0 ? maxWait : 0), out var info, out IntPtr resource);
                if (hr == DXGI_ERROR_WAIT_TIMEOUT)
                {
                    break;
                }

                if (hr == DXGI_ERROR_ACCESS_LOST || hr < 0)
                {
                    session.ReleaseResources();
                    if (pass == 0 && EnsureInitialized(session, monitor))
                        continue;
                    return false;
                }

                try
                {
                    bool hasDesktopPixels = info.LastPresentTime != 0 || info.AccumulatedFrames > 0 || !session.HasValidFrame;
                    if (hasDesktopPixels)
                    {
                        if (!CopyResourceToCache(session, resource))
                        {
                            session.ReleaseResources();
                            return false;
                        }
                        if (info.LastPresentTime != 0)
                            session.LastPresentTime = info.LastPresentTime;
                    }
                }
                finally
                {
                    ComRelease(ref resource);
                    _ = DuplReleaseFrame(session.Duplication);
                }

                // If the first acquire right after init had LastPresentTime == 0 (cursor-only metadata),
                // retry once briefly so we get real desktop pixels rather than a black initial surface.
                if (pass == 0 && session.LastPresentTime == 0)
                {
                    maxWait = 60;
                    continue;
                }
                break;
            }

            if (!session.HasValidFrame || session.CachedBgra == null || session.LastPresentTime == 0)
                return false;

            if (cropMonX < 0 || cropMonY < 0 || cropMonX + cropW > session.Width || cropMonY + cropH > session.Height)
                return false;

            bitmap = ExtractCropBitmap(session.CachedBgra, session.Width, cropMonX, cropMonY, cropW, cropH);
            return bitmap != null;
        }
    }

    private bool EnsureInitialized(MonitorSession session, MonitorInfoDto monitor)
    {
        if (session.Duplication != IntPtr.Zero &&
            session.Width == monitor.Width &&
            session.Height == monitor.Height)
        {
            return true;
        }

        long now = Environment.TickCount64;
        if (now < session.CooldownUntilMs)
            return false;

        session.ReleaseResources();

        IntPtr factory = IntPtr.Zero;
        try
        {
            int hr = CreateDXGIFactory1(IID_IDXGIFactory1, out factory);
            if (hr < 0 || factory == IntPtr.Zero)
            {
                session.CooldownUntilMs = now + 5000;
                return false;
            }

            for (uint a = 0; ; a++)
            {
                int hrA = FactoryEnumAdapters(factory, a, out IntPtr adapter);
                if (hrA == DXGI_ERROR_NOT_FOUND || hrA < 0 || adapter == IntPtr.Zero)
                    break;

                try
                {
                    for (uint o = 0; ; o++)
                    {
                        int hrO = AdapterEnumOutputs(adapter, o, out IntPtr output);
                        if (hrO == DXGI_ERROR_NOT_FOUND || hrO < 0 || output == IntPtr.Zero)
                            break;

                        try
                        {
                            if (OutputGetDesc(output, out var desc) < 0 || desc.AttachedToDesktop == 0)
                                continue;

                            string devName = new string(desc.DeviceName).TrimEnd('\0');
                            if (!devName.Equals(monitor.DeviceName, StringComparison.OrdinalIgnoreCase))
                                continue;

                            // Fall back to GDI for rotated monitors so orientation is always exact
                            if (desc.Rotation > 1)
                            {
                                session.CooldownUntilMs = now + 10000;
                                return false;
                            }

                            int w = desc.DesktopCoordinates.Width;
                            int h = desc.DesktopCoordinates.Height;
                            if (w != monitor.Width || h != monitor.Height || w <= 0 || h <= 0)
                            {
                                session.CooldownUntilMs = now + 3000;
                                return false;
                            }

                            uint[] featureLevels = { 0xb100, 0xb000, 0xa100, 0xa000 }; // 11_1, 11_0, 10_1, 10_0
                            fixed (uint* flPtr = featureLevels)
                            {
                                int hrDev = D3D11CreateDevice(
                                    adapter,
                                    driverType: 0, // D3D_DRIVER_TYPE_UNKNOWN (required when passing explicit adapter)
                                    IntPtr.Zero,
                                    D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                                    flPtr,
                                    (uint)featureLevels.Length,
                                    D3D11_SDK_VERSION,
                                    out IntPtr device,
                                    out _,
                                    out IntPtr context);

                                if (hrDev < 0 || device == IntPtr.Zero || context == IntPtr.Zero)
                                {
                                    ComRelease(ref context);
                                    ComRelease(ref device);
                                    session.CooldownUntilMs = now + 5000;
                                    return false;
                                }

                                int hrQ = ComQueryInterface(output, IID_IDXGIOutput1, out IntPtr output1);
                                if (hrQ < 0 || output1 == IntPtr.Zero)
                                {
                                    ComRelease(ref context);
                                    ComRelease(ref device);
                                    session.CooldownUntilMs = now + 5000;
                                    return false;
                                }

                                try
                                {
                                    int hrDupl = Output1DuplicateOutput(output1, device, out IntPtr dupl);
                                    if (hrDupl < 0 || dupl == IntPtr.Zero)
                                    {
                                        ComRelease(ref context);
                                        ComRelease(ref device);
                                        session.CooldownUntilMs = now + (hrDupl == DXGI_ERROR_UNSUPPORTED ? 15000 : 2500);
                                        return false;
                                    }

                                    session.Device = device;
                                    session.Context = context;
                                    session.Duplication = dupl;
                                    session.Width = w;
                                    session.Height = h;
                                    session.LastPresentTime = 0;
                                    return true;
                                }
                                finally
                                {
                                    ComRelease(ref output1);
                                }
                            }
                        }
                        finally
                        {
                            ComRelease(ref output);
                        }
                    }
                }
                finally
                {
                    ComRelease(ref adapter);
                }
            }

            session.CooldownUntilMs = now + 5000;
            return false;
        }
        catch
        {
            session.ReleaseResources();
            session.CooldownUntilMs = now + 5000;
            return false;
        }
        finally
        {
            ComRelease(ref factory);
        }
    }

    private static bool CopyResourceToCache(MonitorSession session, IntPtr desktopResource)
    {
        if (ComQueryInterface(desktopResource, IID_ID3D11Texture2D, out IntPtr tex) < 0 || tex == IntPtr.Zero)
            return false;

        try
        {
            Texture2DGetDesc(tex, out var desc);

            // Only handle standard 8-bit BGRA SDR formats; fall back to GDI for 10/16-bit HDR surfaces
            if (desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM && desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM_SRGB)
                return false;

            if (desc.Width != session.Width || desc.Height != session.Height)
                return false;

            if (session.StagingTexture == IntPtr.Zero)
            {
                var stagingDesc = new D3D11_TEXTURE2D_DESC
                {
                    Width = desc.Width,
                    Height = desc.Height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = desc.Format,
                    SampleCount = 1,
                    SampleQuality = 0,
                    Usage = D3D11_USAGE_STAGING,
                    BindFlags = 0,
                    CPUAccessFlags = D3D11_CPU_ACCESS_READ,
                    MiscFlags = 0
                };

                if (DeviceCreateTexture2D(session.Device, in stagingDesc, IntPtr.Zero, out session.StagingTexture) < 0 ||
                    session.StagingTexture == IntPtr.Zero)
                {
                    return false;
                }
            }

            ContextCopyResource(session.Context, session.StagingTexture, tex);

            if (ContextMap(session.Context, session.StagingTexture, 0, D3D11_MAP_READ, 0, out var mapped) < 0)
                return false;

            try
            {
                int rowBytes = session.Width * 4;
                int totalBytes = rowBytes * session.Height;
                if (session.CachedBgra == null || session.CachedBgra.Length != totalBytes)
                    session.CachedBgra = new byte[totalBytes];

                fixed (byte* dstBase = session.CachedBgra)
                {
                    byte* srcBase = (byte*)mapped.pData;
                    if (mapped.RowPitch == (uint)rowBytes)
                    {
                        Buffer.MemoryCopy(srcBase, dstBase, totalBytes, totalBytes);
                    }
                    else
                    {
                        int pitch = (int)mapped.RowPitch;
                        for (int y = 0; y < session.Height; y++)
                        {
                            Buffer.MemoryCopy(srcBase + (long)y * pitch, dstBase + (long)y * rowBytes, rowBytes, rowBytes);
                        }
                    }
                }

                session.HasValidFrame = true;
                return true;
            }
            finally
            {
                ContextUnmap(session.Context, session.StagingTexture, 0);
            }
        }
        finally
        {
            ComRelease(ref tex);
        }
    }

    private static (long AreaPx, int Count) ReadDirtyRectArea(IntPtr duplication, uint metadataBytes)
    {
        int maxRects = Math.Clamp((int)(metadataBytes / (uint)sizeof(Win32.RECT)) + 4, 16, 512);
        var rects = new Win32.RECT[maxRects];
        fixed (Win32.RECT* ptr = rects)
        {
            int hr = DuplGetFrameDirtyRects(duplication, (uint)(maxRects * sizeof(Win32.RECT)), ptr, out uint reqBytes);
            if (hr < 0) return (0, 0);
            int count = Math.Min(maxRects, (int)(reqBytes / (uint)sizeof(Win32.RECT)));
            long area = 0;
            for (int i = 0; i < count; i++)
            {
                int w = Math.Max(0, rects[i].Width);
                int h = Math.Max(0, rects[i].Height);
                area += (long)w * h;
            }
            return (area, count);
        }
    }

    private static Bitmap? ExtractCropBitmap(byte[] bgra, int fullW, int cropX, int cropY, int cropW, int cropH)
    {
        var bmp = new Bitmap(cropW, cropH, PixelFormat.Format32bppRgb);
        var data = bmp.LockBits(new Rectangle(0, 0, cropW, cropH), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            int srcStride = fullW * 4;
            int copyBytes = cropW * 4;
            int dstStride = Math.Abs(data.Stride);

            fixed (byte* srcBase = bgra)
            {
                byte* dstBase = (byte*)data.Scan0;
                if (cropX == 0 && cropW == fullW && dstStride == copyBytes)
                {
                    Buffer.MemoryCopy(srcBase + (long)cropY * srcStride, dstBase, (long)cropH * dstStride, (long)cropH * copyBytes);
                }
                else
                {
                    int xOffset = cropX * 4;
                    for (int y = 0; y < cropH; y++)
                    {
                        byte* srcRow = srcBase + (long)(cropY + y) * srcStride + xOffset;
                        byte* dstRow = dstBase + (long)y * dstStride;
                        Buffer.MemoryCopy(srcRow, dstRow, dstStride, copyBytes);
                    }
                }
            }
            return bmp;
        }
        catch
        {
            bmp.Dispose();
            return null;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    // Verified COM vtable delegates (Windows SDK 10.0.26100.0)
    private static int ComQueryInterface(IntPtr punk, in Guid iid, out IntPtr ppv)
    {
        void** vtbl = *(void***)punk;
        fixed (Guid* pIid = &iid)
        fixed (IntPtr* pOut = &ppv)
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtbl[0])(punk, pIid, pOut);
    }

    private static void ComRelease(ref IntPtr punk)
    {
        if (punk == IntPtr.Zero) return;
        IntPtr p = punk;
        punk = IntPtr.Zero;
        void** vtbl = *(void***)p;
        _ = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[2])(p);
    }

    private static int FactoryEnumAdapters(IntPtr factory, uint index, out IntPtr adapter)
    {
        void** vtbl = *(void***)factory;
        fixed (IntPtr* pOut = &adapter)
            return ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)vtbl[7])(factory, index, pOut);
    }

    private static int AdapterEnumOutputs(IntPtr adapter, uint index, out IntPtr output)
    {
        void** vtbl = *(void***)adapter;
        fixed (IntPtr* pOut = &output)
            return ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)vtbl[7])(adapter, index, pOut);
    }

    private static int OutputGetDesc(IntPtr output, out DXGI_OUTPUT_DESC desc)
    {
        void** vtbl = *(void***)output;
        fixed (DXGI_OUTPUT_DESC* pDesc = &desc)
            return ((delegate* unmanaged[Stdcall]<IntPtr, DXGI_OUTPUT_DESC*, int>)vtbl[7])(output, pDesc);
    }

    private static int Output1DuplicateOutput(IntPtr output1, IntPtr device, out IntPtr dupl)
    {
        void** vtbl = *(void***)output1;
        fixed (IntPtr* pOut = &dupl)
            return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)vtbl[22])(output1, device, pOut);
    }

    private static int DuplAcquireNextFrame(IntPtr dupl, uint timeoutMs, out DXGI_OUTDUPL_FRAME_INFO info, out IntPtr resource)
    {
        void** vtbl = *(void***)dupl;
        fixed (DXGI_OUTDUPL_FRAME_INFO* pInfo = &info)
        fixed (IntPtr* pRes = &resource)
            return ((delegate* unmanaged[Stdcall]<IntPtr, uint, DXGI_OUTDUPL_FRAME_INFO*, IntPtr*, int>)vtbl[8])(dupl, timeoutMs, pInfo, pRes);
    }

    private static int DuplGetFrameDirtyRects(IntPtr dupl, uint bufferBytes, Win32.RECT* buffer, out uint requiredBytes)
    {
        void** vtbl = *(void***)dupl;
        fixed (uint* pReq = &requiredBytes)
            return ((delegate* unmanaged[Stdcall]<IntPtr, uint, Win32.RECT*, uint*, int>)vtbl[9])(dupl, bufferBytes, buffer, pReq);
    }

    private static int DuplReleaseFrame(IntPtr dupl)
    {
        void** vtbl = *(void***)dupl;
        return ((delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[14])(dupl);
    }

    private static int DeviceCreateTexture2D(IntPtr device, in D3D11_TEXTURE2D_DESC desc, IntPtr initData, out IntPtr tex)
    {
        void** vtbl = *(void***)device;
        fixed (D3D11_TEXTURE2D_DESC* pDesc = &desc)
        fixed (IntPtr* pTex = &tex)
            return ((delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, IntPtr, IntPtr*, int>)vtbl[5])(device, pDesc, initData, pTex);
    }

    private static void Texture2DGetDesc(IntPtr tex, out D3D11_TEXTURE2D_DESC desc)
    {
        void** vtbl = *(void***)tex;
        fixed (D3D11_TEXTURE2D_DESC* pDesc = &desc)
            ((delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, void>)vtbl[10])(tex, pDesc);
    }

    private static void ContextCopyResource(IntPtr ctx, IntPtr dst, IntPtr src)
    {
        void** vtbl = *(void***)ctx;
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)vtbl[47])(ctx, dst, src);
    }

    private static int ContextMap(IntPtr ctx, IntPtr res, uint subresource, uint mapType, uint mapFlags, out D3D11_MAPPED_SUBRESOURCE mapped)
    {
        void** vtbl = *(void***)ctx;
        fixed (D3D11_MAPPED_SUBRESOURCE* pMap = &mapped)
            return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)vtbl[14])(ctx, res, subresource, mapType, mapFlags, pMap);
    }

    private static void ContextUnmap(IntPtr ctx, IntPtr res, uint subresource)
    {
        void** vtbl = *(void***)ctx;
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)vtbl[15])(ctx, res, subresource);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var s in _sessions.Values)
            s.Dispose();
        _sessions.Clear();
    }
}
