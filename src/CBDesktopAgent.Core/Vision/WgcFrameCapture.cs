using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinRT;

namespace CBDesktopAgent.Core.Vision;

/// <summary>
/// Lightweight single-frame WinRT Windows.Graphics.Capture (WGC) 3rd-layer hardware capture recovery.
/// Invoked ONLY when GDI CopyFromScreen, CAPTUREBLT, and PrintWindow all return a black frame
/// (e.g. DirectX/Vulkan/CEF/MPO fullscreen/borderless games or GPU-accelerated overlays).
/// Silently returns false on unsupported GPUs, headless/RDP sessions, or timeout so existing GDI
/// capture stays 100% intact on low-end hardware.
/// </summary>
internal static class WgcFrameCapture
{
    private static readonly Guid IidIDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IidGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");

    private const uint D3D_DRIVER_TYPE_HARDWARE = 1;
    private const uint D3D_DRIVER_TYPE_WARP = 5;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;

    private static volatile bool _wgcPermanentlyUnavailable;

    public static bool IsSupported()
    {
        if (_wgcPermanentlyUnavailable) return false;
        try { return GraphicsCaptureSession.IsSupported(); }
        catch
        {
            _wgcPermanentlyUnavailable = true;
            return false;
        }
    }

    /// <summary>
    /// Captures a single hardware-composited frame for the given HWND using WGC within timeoutMs.
    /// Returns a 24bppRgb Bitmap on success, or null if unsupported/timed out/failed.
    /// </summary>
    public static Bitmap? TryCaptureWindowSingleFrame(IntPtr hwnd, int timeoutMs = 350)
    {
        if (hwnd == IntPtr.Zero || !IsSupported())
            return null;

        IntPtr d3dDevicePtr = IntPtr.Zero;
        IntPtr d3dContextPtr = IntPtr.Zero;
        IntPtr dxgiDevicePtr = IntPtr.Zero;
        IntPtr inspectableDevicePtr = IntPtr.Zero;
        IDirect3DDevice? winrtDevice = null;

        try
        {
            // 1. Create D3D11 BGRA device (Hardware first, WARP fallback)
            int hr = D3D11CreateDevice(
                IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                IntPtr.Zero, 0, D3D11_SDK_VERSION, out d3dDevicePtr, out _, out d3dContextPtr);
            if (hr < 0 || d3dDevicePtr == IntPtr.Zero)
            {
                hr = D3D11CreateDevice(
                    IntPtr.Zero, D3D_DRIVER_TYPE_WARP, IntPtr.Zero, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    IntPtr.Zero, 0, D3D11_SDK_VERSION, out d3dDevicePtr, out _, out d3dContextPtr);
            }
            if (hr < 0 || d3dDevicePtr == IntPtr.Zero)
                return null;

            Guid dxgiIid = IidIDXGIDevice;
            hr = Marshal.QueryInterface(d3dDevicePtr, in dxgiIid, out dxgiDevicePtr);
            if (hr < 0 || dxgiDevicePtr == IntPtr.Zero)
                return null;

            hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevicePtr, out inspectableDevicePtr);
            if (hr < 0 || inspectableDevicePtr == IntPtr.Zero)
                return null;

            winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectableDevicePtr);
            if (winrtDevice == null)
                return null;

            // 2. Create GraphicsCaptureItem for target HWND via IGraphicsCaptureItemInterop
            var item = CreateCaptureItemForWindow(hwnd);
            if (item == null || item.Size.Width <= 0 || item.Size.Height <= 0)
                return null;

            // 3. Spin up 1-frame free-threaded capture pool and wait up to timeoutMs
            using var framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                1,
                item.Size);

            using var frameReady = new ManualResetEventSlim(false);
            SoftwareBitmap? capturedSoftwareBmp = null;
            int gotFrame = 0;

            framePool.FrameArrived += (pool, _) =>
            {
                if (Interlocked.Exchange(ref gotFrame, 1) != 0)
                {
                    try { pool.TryGetNextFrame()?.Dispose(); } catch { }
                    return;
                }
                try
                {
                    using var frame = pool.TryGetNextFrame();
                    if (frame?.Surface != null)
                    {
                        var task = SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface).AsTask();
                        if (task.Wait(Math.Clamp(timeoutMs, 100, 1000)))
                            capturedSoftwareBmp = task.Result;
                    }
                }
                catch { }
                finally
                {
                    frameReady.Set();
                }
            };

            using var session = framePool.CreateCaptureSession(item);
            try { session.IsCursorCaptureEnabled = false; } catch { }
            session.StartCapture();

            bool signaled = frameReady.Wait(Math.Clamp(timeoutMs, 100, 1500));
            if (!signaled || capturedSoftwareBmp == null)
            {
                capturedSoftwareBmp?.Dispose();
                return null;
            }

            using (capturedSoftwareBmp)
                return ConvertSoftwareBitmapTo24bppRgb(capturedSoftwareBmp);
        }
        catch
        {
            return null;
        }
        finally
        {
            try { winrtDevice?.Dispose(); } catch { }
            if (inspectableDevicePtr != IntPtr.Zero) Marshal.Release(inspectableDevicePtr);
            if (dxgiDevicePtr != IntPtr.Zero) Marshal.Release(dxgiDevicePtr);
            if (d3dContextPtr != IntPtr.Zero) Marshal.Release(d3dContextPtr);
            if (d3dDevicePtr != IntPtr.Zero) Marshal.Release(d3dDevicePtr);
        }
    }

    private static unsafe GraphicsCaptureItem? CreateCaptureItemForWindow(IntPtr hwnd)
    {
        IntPtr factoryPtr = IntPtr.Zero;
        IntPtr itemPtr = IntPtr.Zero;
        try
        {
            var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
            Guid itemIid = IidGraphicsCaptureItem;
            int hr = interop.CreateForWindow(hwnd, ref itemIid, out itemPtr);
            if (hr < 0 || itemPtr == IntPtr.Zero)
                return null;
            return GraphicsCaptureItem.FromAbi(itemPtr);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (itemPtr != IntPtr.Zero) Marshal.Release(itemPtr);
            if (factoryPtr != IntPtr.Zero) Marshal.Release(factoryPtr);
        }
    }

    private static unsafe Bitmap? ConvertSoftwareBitmapTo24bppRgb(SoftwareBitmap sb)
    {
        SoftwareBitmap? converted = null;
        try
        {
            var src = sb;
            if (sb.BitmapPixelFormat != BitmapPixelFormat.Bgra8)
            {
                converted = SoftwareBitmap.Convert(sb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                src = converted;
            }

            int w = src.PixelWidth;
            int h = src.PixelHeight;
            if (w <= 0 || h <= 0) return null;

            byte[] bgra = new byte[w * h * 4];
            src.CopyToBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bgra));

            var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            var rect = new Rectangle(0, 0, w, h);
            var data = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            try
            {
                byte* dstBase = (byte*)data.Scan0;
                int dstStride = data.Stride;
                fixed (byte* srcBase = bgra)
                {
                    for (int y = 0; y < h; y++)
                    {
                        byte* dstRow = dstBase + y * dstStride;
                        byte* srcRow = srcBase + y * w * 4;
                        for (int x = 0; x < w; x++)
                        {
                            int sOff = x * 4;
                            int dOff = x * 3;
                            dstRow[dOff] = srcRow[sOff];         // B
                            dstRow[dOff + 1] = srcRow[sOff + 1]; // G
                            dstRow[dOff + 2] = srcRow[sOff + 2]; // R
                        }
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            converted?.Dispose();
        }
    }

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr result);

        [PreserveSig]
        int CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr result);
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        uint driverType,
        IntPtr software,
        uint flags,
        IntPtr pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out IntPtr ppDevice,
        out uint pFeatureLevel,
        out IntPtr ppImmediateContext);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(
        IntPtr dxgiDevice,
        out IntPtr graphicsDevice);
}
