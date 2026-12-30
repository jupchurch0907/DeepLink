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
public interface IDxgiLowLevelAdapter
{
    bool TryInitialize(MonitorInfoDto monitor, out IntPtr device, out IntPtr context, out IntPtr duplication, out int width, out int height, out int cooldownMs);
    int AcquireNextFrame(IntPtr duplication, uint timeoutMs, out long lastPresentTime, out uint accumulatedFrames, out uint metadataBytes, out IntPtr resource);
    (long AreaPx, int Count, Win32.RECT UnionRect) ReadDirtyRects(IntPtr duplication, uint metadataBytes, int fullWidth, int fullHeight);
    bool CopyToGpuOwnedTexture(IntPtr device, IntPtr context, IntPtr srcResource, ref IntPtr gpuOwnedTexture, int expectedW, int expectedH);
    bool ReadbackTextureToCpu(IntPtr device, IntPtr context, IntPtr srcTexture, ref IntPtr stagingTexture, int width, int height, ref byte[]? dstBgra, out long bytesCopied);
    int ReleaseFrame(IntPtr duplication);
    void ReleaseComObject(ref IntPtr ptr);
}

public sealed unsafe class DxgiDesktopDuplicator : IDisposable
{
    public const int DXGI_ERROR_WAIT_TIMEOUT_CODE = unchecked((int)0x887A0027);
    public const int DXGI_ERROR_ACCESS_LOST_CODE = unchecked((int)0x887A0026);

    private const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
    private const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
    private const int DXGI_ERROR_UNSUPPORTED = unchecked((int)0x887A0004);
    private const uint D3D11_SDK_VERSION = 7;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_USAGE_DEFAULT = 0;
    private const uint D3D11_USAGE_STAGING = 3;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_MAP_READ = 1;
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM_SRGB = 91;

    private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IID_IDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private readonly ConcurrentDictionary<string, MonitorSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly IDxgiLowLevelAdapter? _customAdapter;
    private long _totalCpuReadbackBytes;
    private bool _disposed;

    public long TotalCpuReadbackBytes => Interlocked.Read(ref _totalCpuReadbackBytes);

    public DxgiDesktopDuplicator(IDxgiLowLevelAdapter? customAdapter = null)
    {
        _customAdapter = customAdapter;
    }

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
        public readonly IDxgiLowLevelAdapter? CustomAdapter;
        public IntPtr Device;
        public IntPtr Context;
        public IntPtr Duplication;
        public IntPtr GpuOwnedTexture;
        public IntPtr StagingTexture;
        public int Width;
        public int Height;
        public byte[]? CachedBgra;
        public bool HasGpuOwnedFrame;
        public bool CpuCacheUpToDate;
        public bool HasValidFrame;
        public Win32.RECT LastDirtyUnion;
        public long LastPresentTime;
        public long CooldownUntilMs;

        public MonitorSession(string deviceName, IDxgiLowLevelAdapter? customAdapter)
        {
            DeviceName = deviceName;
            CustomAdapter = customAdapter;
        }

        public void InvalidateCache()
        {
            HasGpuOwnedFrame = false;
            CpuCacheUpToDate = false;
            HasValidFrame = false;
            CachedBgra = null;
            LastPresentTime = 0;
        }

        public void ReleaseResources()
        {
            if (CustomAdapter != null)
            {
                CustomAdapter.ReleaseComObject(ref GpuOwnedTexture);
                CustomAdapter.ReleaseComObject(ref StagingTexture);
                CustomAdapter.ReleaseComObject(ref Duplication);
                CustomAdapter.ReleaseComObject(ref Context);
                CustomAdapter.ReleaseComObject(ref Device);
            }
            else
            {
                ComRelease(ref GpuOwnedTexture);
                ComRelease(ref StagingTexture);
                ComRelease(ref Duplication);
                ComRelease(ref Context);
                ComRelease(ref Device);
            }
            InvalidateCache();
            Width = 0;
            Height = 0;
        }

        public void Dispose()
        {
            lock (Sync)
            {
                ReleaseResources();
            }
        }
    }

    public bool TryPollDirtyRects(
        MonitorInfoDto monitor,
        int waitTimeoutMs,
        out long dirtyAreaPx,
        out int dirtyRectCount,
        out bool frameUpdated) =>
        TryPollDirtyRects(monitor, waitTimeoutMs, out dirtyAreaPx, out dirtyRectCount, out frameUpdated, out _);

    /// <summary>
    /// Polls DXGI hardware dirty rects and retains an owned GPU copy WITHOUT reading back to CPU memory (~0.3-1.2ms, 0 CPU bytes).
    /// Invalidates cached state immediately on any texture copy failure so stale pixels are never served.
    /// </summary>
    public bool TryPollDirtyRects(
        MonitorInfoDto monitor,
        int waitTimeoutMs,
        out long dirtyAreaPx,
        out int dirtyRectCount,
        out bool frameUpdated,
        out Win32.RECT dirtyUnionRect)
    {
        dirtyAreaPx = 0;
        dirtyRectCount = 0;
        frameUpdated = false;
        dirtyUnionRect = default;

        if (_disposed || string.IsNullOrWhiteSpace(monitor.DeviceName))
            return false;

        var session = _sessions.GetOrAdd(monitor.DeviceName, d => new MonitorSession(d, _customAdapter));
        lock (session.Sync)
        {
            if (!EnsureInitialized(session, monitor))
                return false;

            long lastPresentTime;
            uint accumFrames;
            uint metadataBytes;
            IntPtr resource;
            int hr;

            if (_customAdapter != null)
            {
                hr = _customAdapter.AcquireNextFrame(
                    session.Duplication, (uint)Math.Clamp(waitTimeoutMs, 0, 250),
                    out lastPresentTime, out accumFrames, out metadataBytes, out resource);
            }
            else
            {
                hr = DuplAcquireNextFrame(session.Duplication, (uint)Math.Clamp(waitTimeoutMs, 0, 250), out var info, out resource);
                lastPresentTime = info.LastPresentTime;
                accumFrames = info.AccumulatedFrames;
                metadataBytes = info.TotalMetadataBufferSize;
            }

            if (hr == DXGI_ERROR_WAIT_TIMEOUT)
                return true;

            if (hr == DXGI_ERROR_ACCESS_LOST || hr < 0)
            {
                session.ReleaseResources();
                return false;
            }

            bool frameAcquired = true;
            bool releaseResourcesAfter = false;
            try
            {
                if (lastPresentTime != 0 || accumFrames > 0)
                {
                    frameUpdated = true;
                    session.LastPresentTime = lastPresentTime != 0 ? lastPresentTime : 1;

                    if (metadataBytes > 0)
                    {
                        var (area, count, unionRect) = _customAdapter != null
                            ? _customAdapter.ReadDirtyRects(session.Duplication, metadataBytes, session.Width, session.Height)
                            : ReadDirtyRectArea(session.Duplication, metadataBytes, session.Width, session.Height);
                        dirtyAreaPx = area;
                        dirtyRectCount = count;
                        dirtyUnionRect = unionRect;
                    }
                    else
                    {
                        dirtyAreaPx = (long)session.Width * session.Height;
                        dirtyRectCount = 1;
                        dirtyUnionRect = new Win32.RECT { Left = 0, Top = 0, Right = session.Width, Bottom = session.Height };
                    }
                    session.LastDirtyUnion = dirtyUnionRect;

                    // Retain on GPU only (defer CPU readback until pixels are actually requested!)
                    bool gpuCopied = _customAdapter != null
                        ? _customAdapter.CopyToGpuOwnedTexture(session.Device, session.Context, resource, ref session.GpuOwnedTexture, session.Width, session.Height)
                        : CopyResourceToGpuOwnedTexture(session, resource);

                    if (gpuCopied)
                    {
                        session.HasGpuOwnedFrame = true;
                        session.CpuCacheUpToDate = false;
                    }
                    else
                    {
                        // P6.1: Invalidate cache immediately on copy failure!
                        session.InvalidateCache();
                        releaseResourcesAfter = true;
                        return false;
                    }
                }
                return true;
            }
            finally
            {
                ReleaseResourceHelper(ref resource);
                if (frameAcquired && session.Duplication != IntPtr.Zero)
                {
                    _ = ReleaseFrameHelper(session.Duplication);
                    frameAcquired = false;
                }
                if (releaseResourcesAfter)
                    session.ReleaseResources();
            }
        }
    }

    /// <summary>
    /// Captures the full monitor or a monitor-relative crop into a 32bpp Bitmap using DXGI.
    /// Releases every acquired frame strictly once while the duplication interface is still valid,
    /// performs deferred CPU readback only when needed, and invalidates/falls back cleanly on map failure.
    /// </summary>
    public bool TryCaptureCrop(
        MonitorInfoDto monitor,
        int cropMonX,
        int cropMonY,
        int cropW,
        int cropH,
        out Bitmap? bitmap) =>
        TryCaptureCrop(monitor, cropMonX, cropMonY, cropW, cropH, out bitmap, out _, out _, out _);

    public bool TryCaptureCrop(
        MonitorInfoDto monitor,
        int cropMonX,
        int cropMonY,
        int cropW,
        int cropH,
        out Bitmap? bitmap,
        out long dirtyAreaPx,
        out Win32.RECT dirtyUnionRect,
        out bool frameUpdated)
    {
        bitmap = null;
        dirtyAreaPx = 0;
        dirtyUnionRect = default;
        frameUpdated = false;
        if (_disposed || string.IsNullOrWhiteSpace(monitor.DeviceName))
            return false;

        var session = _sessions.GetOrAdd(monitor.DeviceName, d => new MonitorSession(d, _customAdapter));
        lock (session.Sync)
        {
            if (!EnsureInitialized(session, monitor))
                return false;

            int maxWait = session.HasGpuOwnedFrame ? 8 : 90;
            for (int pass = 0; pass < 2; pass++)
            {
                long lastPresentTime;
                uint accumFrames;
                uint metadataBytes;
                IntPtr resource;
                int hr;

                if (_customAdapter != null)
                {
                    hr = _customAdapter.AcquireNextFrame(
                        session.Duplication, (uint)(pass == 0 ? maxWait : 0),
                        out lastPresentTime, out accumFrames, out metadataBytes, out resource);
                }
                else
                {
                    hr = DuplAcquireNextFrame(session.Duplication, (uint)(pass == 0 ? maxWait : 0), out var info, out resource);
                    lastPresentTime = info.LastPresentTime;
                    accumFrames = info.AccumulatedFrames;
                    metadataBytes = info.TotalMetadataBufferSize;
                }

                if (hr == DXGI_ERROR_WAIT_TIMEOUT)
                    break;

                if (hr == DXGI_ERROR_ACCESS_LOST || hr < 0)
                {
                    session.ReleaseResources();
                    if (pass == 0 && EnsureInitialized(session, monitor))
                        continue;
                    return false;
                }

                bool frameAcquired = true;
                bool releaseResourcesAfter = false;
                try
                {
                    bool hasDesktopPixels = lastPresentTime != 0 || accumFrames > 0 || !session.HasGpuOwnedFrame;
                    if (hasDesktopPixels)
                    {
                        frameUpdated = true;
                        if (metadataBytes > 0)
                        {
                            var (area, _, unionRect) = _customAdapter != null
                                ? _customAdapter.ReadDirtyRects(session.Duplication, metadataBytes, session.Width, session.Height)
                                : ReadDirtyRectArea(session.Duplication, metadataBytes, session.Width, session.Height);
                            dirtyAreaPx = area;
                            dirtyUnionRect = unionRect;
                        }
                        else
                        {
                            dirtyAreaPx = (long)session.Width * session.Height;
                            dirtyUnionRect = new Win32.RECT { Left = 0, Top = 0, Right = session.Width, Bottom = session.Height };
                        }
                        session.LastDirtyUnion = dirtyUnionRect;

                        bool gpuCopied = _customAdapter != null
                            ? _customAdapter.CopyToGpuOwnedTexture(session.Device, session.Context, resource, ref session.GpuOwnedTexture, session.Width, session.Height)
                            : CopyResourceToGpuOwnedTexture(session, resource);

                        if (!gpuCopied)
                        {
                            // P6.1: Mark for resource cleanup AFTER DuplReleaseFrame runs in finally!
                            session.InvalidateCache();
                            releaseResourcesAfter = true;
                            return false;
                        }

                        session.HasGpuOwnedFrame = true;
                        session.CpuCacheUpToDate = false;
                        if (lastPresentTime != 0)
                            session.LastPresentTime = lastPresentTime;
                    }
                }
                finally
                {
                    ReleaseResourceHelper(ref resource);
                    if (frameAcquired && session.Duplication != IntPtr.Zero)
                    {
                        _ = ReleaseFrameHelper(session.Duplication);
                        frameAcquired = false;
                    }
                    if (releaseResourcesAfter)
                        session.ReleaseResources();
                }

                if (pass == 0 && session.LastPresentTime == 0)
                {
                    maxWait = 60;
                    continue;
                }
                break;
            }

            if (!session.HasGpuOwnedFrame || session.GpuOwnedTexture == IntPtr.Zero || session.LastPresentTime == 0)
                return false;

            if (!session.CpuCacheUpToDate || session.CachedBgra == null)
            {
                long bytesCopied;
                bool mapOk = _customAdapter != null
                    ? _customAdapter.ReadbackTextureToCpu(
                        session.Device, session.Context, session.GpuOwnedTexture,
                        ref session.StagingTexture, session.Width, session.Height,
                        ref session.CachedBgra, out bytesCopied)
                    : ReadbackGpuOwnedTextureToCache(session, out bytesCopied);

                if (!mapOk || session.CachedBgra == null)
                {
                    session.InvalidateCache();
                    session.ReleaseResources();
                    return false;
                }

                Interlocked.Add(ref _totalCpuReadbackBytes, bytesCopied);
                session.CpuCacheUpToDate = true;
                session.HasValidFrame = true;
            }

            if (cropMonX < 0 || cropMonY < 0 || cropMonX + cropW > session.Width || cropMonY + cropH > session.Height)
                return false;

            bitmap = ExtractCropBitmap(session.CachedBgra, session.Width, cropMonX, cropMonY, cropW, cropH);
            return bitmap != null;
        }
    }

    private void ReleaseResourceHelper(ref IntPtr ptr)
    {
        if (_customAdapter != null) _customAdapter.ReleaseComObject(ref ptr);
        else ComRelease(ref ptr);
    }

    private int ReleaseFrameHelper(IntPtr duplication)
    {
        if (duplication == IntPtr.Zero) return -1;
        return _customAdapter != null ? _customAdapter.ReleaseFrame(duplication) : DuplReleaseFrame(duplication);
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

        if (_customAdapter != null)
        {
            if (!_customAdapter.TryInitialize(monitor, out session.Device, out session.Context, out session.Duplication, out session.Width, out session.Height, out int cdMs))
            {
                session.CooldownUntilMs = now + Math.Max(0, cdMs);
                return false;
            }
            session.LastPresentTime = 0;
            return true;
        }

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

    private static bool CopyResourceToGpuOwnedTexture(MonitorSession session, IntPtr desktopResource)
    {
        if (ComQueryInterface(desktopResource, IID_ID3D11Texture2D, out IntPtr tex) < 0 || tex == IntPtr.Zero)
            return false;

        try
        {
            Texture2DGetDesc(tex, out var desc);

            if (desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM && desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM_SRGB)
                return false;

            if (desc.Width != session.Width || desc.Height != session.Height)
                return false;

            if (session.GpuOwnedTexture == IntPtr.Zero)
            {
                var gpuDesc = new D3D11_TEXTURE2D_DESC
                {
                    Width = desc.Width,
                    Height = desc.Height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = desc.Format,
                    SampleCount = 1,
                    SampleQuality = 0,
                    Usage = D3D11_USAGE_DEFAULT,
                    BindFlags = 0,
                    CPUAccessFlags = 0,
                    MiscFlags = 0
                };

                if (DeviceCreateTexture2D(session.Device, in gpuDesc, IntPtr.Zero, out session.GpuOwnedTexture) < 0 ||
                    session.GpuOwnedTexture == IntPtr.Zero)
                {
                    return false;
                }
            }

            ContextCopyResource(session.Context, session.GpuOwnedTexture, tex);
            return true;
        }
        finally
        {
            ComRelease(ref tex);
        }
    }

    private static bool ReadbackGpuOwnedTextureToCache(MonitorSession session, out long bytesCopied)
    {
        bytesCopied = 0;
        if (session.GpuOwnedTexture == IntPtr.Zero)
            return false;

        Texture2DGetDesc(session.GpuOwnedTexture, out var desc);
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

        ContextCopyResource(session.Context, session.StagingTexture, session.GpuOwnedTexture);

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

            bytesCopied = totalBytes;
            session.HasValidFrame = true;
            return true;
        }
        finally
        {
            ContextUnmap(session.Context, session.StagingTexture, 0);
        }
    }

    private static (long AreaPx, int Count, Win32.RECT UnionRect) ReadDirtyRectArea(IntPtr duplication, uint metadataBytes, int fullW, int fullH)
    {
        int maxRects = Math.Clamp((int)(metadataBytes / (uint)sizeof(Win32.RECT)) + 4, 16, 512);
        var rects = new Win32.RECT[maxRects];
        fixed (Win32.RECT* ptr = rects)
        {
            int hr = DuplGetFrameDirtyRects(duplication, (uint)(maxRects * sizeof(Win32.RECT)), ptr, out uint reqBytes);
            if (hr < 0) return (0, 0, default);
            int count = Math.Min(maxRects, (int)(reqBytes / (uint)sizeof(Win32.RECT)));
            long area = 0;
            int minL = fullW, minT = fullH, maxR = 0, maxB = 0;
            for (int i = 0; i < count; i++)
            {
                int w = Math.Max(0, rects[i].Width);
                int h = Math.Max(0, rects[i].Height);
                area += (long)w * h;
                if (w > 0 && h > 0)
                {
                    minL = Math.Min(minL, rects[i].Left);
                    minT = Math.Min(minT, rects[i].Top);
                    maxR = Math.Max(maxR, rects[i].Right);
                    maxB = Math.Max(maxB, rects[i].Bottom);
                }
            }
            var unionRect = maxR > minL && maxB > minT
                ? new Win32.RECT { Left = Math.Max(0, minL), Top = Math.Max(0, minT), Right = Math.Min(fullW, maxR), Bottom = Math.Min(fullH, maxB) }
                : new Win32.RECT { Left = 0, Top = 0, Right = fullW, Bottom = fullH };
            return (area, count, unionRect);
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
