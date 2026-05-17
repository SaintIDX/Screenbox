using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace ScreenBox.Helpers;

/// <summary>
/// Screen capture via Windows.Graphics.Capture API (Win10 1803+).
/// Captures hardware-accelerated content and HDR; falls back to GDI on failure.
/// </summary>
internal static class WgcCaptureHelper
{
    // ── Native imports ───────────────────────────────────────────────────────

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter, int DriverType, IntPtr Software, uint Flags,
        IntPtr pFeatureLevels, uint FeatureLevels, uint SDKVersion,
        out IntPtr ppDevice, out int pFeatureLevel, out IntPtr ppImmediateContext);

    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(
        IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("api-ms-win-core-winrt-l1-1-0.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int RoGetActivationFactory(
        IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int WindowsCreateString(
        [MarshalAs(UnmanagedType.LPWStr)] string src, int length, out IntPtr hstring);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT  { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    // ── COM interfaces ────────────────────────────────────────────────────────

    [ComImport, Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIDevice { }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig] int CreateForWindow(IntPtr window, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int CreateForMonitor(IntPtr monitor, ref Guid riid, out IntPtr ppv);
    }

    // ── GUIDs ────────────────────────────────────────────────────────────────

    private static Guid IID_IActivationFactory       = new("00000035-0000-0000-c000-000000000046");
    private static Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static Guid IID_GraphicsCaptureItem       = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static Guid IID_IDXGIDevice               = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");

    // ── Public API ────────────────────────────────────────────────────────────

    public static bool IsSupported =>
        Environment.OSVersion.Version.Major >= 10 &&
        Environment.OSVersion.Version.Build >= 17134;

    /// <summary>
    /// Capture the screen region (x,y,w,h in physical pixels) via WGC.
    /// Returns GDI fallback bitmap on any failure.
    /// </summary>
    public static async Task<Bitmap> CaptureAsync(int x, int y, int w, int h)
    {
        if (!IsSupported) return ScreenshotHelper.CaptureScreen(x, y, w, h);
        try { return await CaptureInternalAsync(x, y, w, h); }
        catch { return ScreenshotHelper.CaptureScreen(x, y, w, h); }
    }

    private static async Task<Bitmap> CaptureInternalAsync(int x, int y, int w, int h)
    {
        const int  D3D_DRIVER_TYPE_HARDWARE         = 1;
        const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
        const uint D3D11_SDK_VERSION                = 7;

        // 1. Create D3D11 device
        int hr = D3D11CreateDevice(
            IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT, IntPtr.Zero, 0, D3D11_SDK_VERSION,
            out var d3dPtr, out _, out var ctxPtr);
        Marshal.Release(ctxPtr);
        if (hr < 0) throw new Exception($"D3D11CreateDevice 0x{hr:X8}");

        // 2. QI IDXGIDevice
        var d3dObj = Marshal.GetObjectForIUnknown(d3dPtr);
        Marshal.Release(d3dPtr);
        if (d3dObj is not IDXGIDevice dxgiDevice)
            throw new Exception("IDXGIDevice QI failed");

        // 3. Wrap as WinRT IDirect3DDevice
        var dxgiPtr = Marshal.GetComInterfaceForObject(dxgiDevice, typeof(IDXGIDevice));
        hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiPtr, out var winrtDevPtr);
        Marshal.Release(dxgiPtr);
        if (hr < 0) throw new Exception($"CreateDirect3D11DeviceFromDXGIDevice 0x{hr:X8}");

        var d3dDevice = (IDirect3DDevice)Marshal.GetObjectForIUnknown(winrtDevPtr);
        Marshal.Release(winrtDevPtr);

        // 4. IGraphicsCaptureItemInterop from activation factory
        WindowsCreateString("Windows.Graphics.Capture.GraphicsCaptureItem",
            "Windows.Graphics.Capture.GraphicsCaptureItem".Length, out var hstr);
        var iidAF = IID_IActivationFactory;
        hr = RoGetActivationFactory(hstr, ref iidAF, out var factoryPtr);
        WindowsDeleteString(hstr);
        if (hr < 0) throw new Exception($"RoGetActivationFactory 0x{hr:X8}");

        var interopIid = IID_IGraphicsCaptureItemInterop;
        hr = Marshal.QueryInterface(factoryPtr, ref interopIid, out var interopPtr);
        Marshal.Release(factoryPtr);
        if (hr < 0) throw new Exception("IGraphicsCaptureItemInterop QI failed");

        var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(interopPtr);
        Marshal.Release(interopPtr);

        // 5. Capture item for the monitor that contains the centre of the region
        var hmon = MonitorFromPoint(new POINT { X = x + w / 2, Y = y + h / 2 }, 2);
        var itemIid = IID_GraphicsCaptureItem;
        hr = interop.CreateForMonitor(hmon, ref itemIid, out var itemPtr);
        if (hr < 0) throw new Exception($"CreateForMonitor 0x{hr:X8}");

        var captureItem = (GraphicsCaptureItem)Marshal.GetObjectForIUnknown(itemPtr);
        Marshal.Release(itemPtr);

        // 6. Monitor top-left for cropping
        var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(hmon, ref mi);

        // 7. Frame pool + capture session
        var framePool = Direct3D11CaptureFramePool.Create(
            d3dDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, captureItem.Size);

        var tcs = new TaskCompletionSource<Direct3D11CaptureFrame>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        framePool.FrameArrived += (pool, _) =>
        {
            var frame = pool.TryGetNextFrame();
            if (frame != null && tcs.TrySetResult(frame))
                return;
            frame?.Dispose();
        };

        using var session = framePool.CreateCaptureSession(captureItem);
        session.IsCursorCaptureEnabled = false;
        session.StartCapture();

        using var capturedFrame = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        session.Dispose();

        // 8. Surface → SoftwareBitmap → System.Drawing.Bitmap
        var softBmp = await SoftwareBitmap.CreateCopyFromSurfaceAsync(
            capturedFrame.Surface, BitmapAlphaMode.Premultiplied);

        framePool.Dispose();

        var result = await SoftwareBitmapToGdiBitmap(softBmp);
        softBmp.Dispose();

        // 9. Crop to the requested region
        int cropX = Math.Max(0, x - mi.rcMonitor.Left);
        int cropY = Math.Max(0, y - mi.rcMonitor.Top);
        int cropW = Math.Min(w, result.Width  - cropX);
        int cropH = Math.Min(h, result.Height - cropY);
        if (cropW <= 0 || cropH <= 0) return result;

        var cropped = new Bitmap(cropW, cropH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(cropped))
            g.DrawImage(result, 0, 0, new System.Drawing.Rectangle(cropX, cropY, cropW, cropH),
                GraphicsUnit.Pixel);
        result.Dispose();
        return cropped;
    }

    private static async Task<Bitmap> SoftwareBitmapToGdiBitmap(SoftwareBitmap softBmp)
    {
        // Convert to BGRA8 if needed
        SoftwareBitmap src = softBmp.BitmapPixelFormat == BitmapPixelFormat.Bgra8
            ? softBmp
            : SoftwareBitmap.Convert(softBmp, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

        var ms = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ms);
        encoder.SetSoftwareBitmap(src);
        await encoder.FlushAsync();
        if (src != softBmp) src.Dispose();

        ms.Seek(0);
        var dotnetStream = ms.AsStream();
        return new Bitmap(dotnetStream);
    }
}
