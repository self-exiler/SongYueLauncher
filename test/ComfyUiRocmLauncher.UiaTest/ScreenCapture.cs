using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ComfyUiRocmLauncher.UiaTest;

public readonly record struct CaptureResult(string Path, double AverageLuminance);

/// <summary>窗口截图落盘为 PNG（无需 System.Drawing.Common），同时计算画面平均亮度用于深浅色断言。</summary>
public static class ScreenCapture
{
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, uint rop);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines, byte[] lpvBits, ref BITMAPINFO lpbi, uint uUsage);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth; public int biHeight; public ushort biPlanes; public ushort biBitCount;
        public uint biCompression; public uint biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter;
        public uint biClrUsed; public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; }

    public static void EnablePerMonitorDpi() => SetProcessDpiAwarenessContext(new IntPtr(-4));

    public static CaptureResult Capture(AutomationElement window, string filePath)
    {
        var hwnd = new IntPtr(window.Current.NativeWindowHandle);
        GetWindowRect(hwnd, out var rc);
        var width = rc.Right - rc.Left;
        var height = rc.Bottom - rc.Top;
        if (width <= 0 || height <= 0) throw new InvalidOperationException("窗口矩形无效，无法截图");

        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr bmp = CreateCompatibleBitmap(screenDc, width, height);
        IntPtr oldBmp = SelectObject(memDc, bmp);
        // SRCCOPY
        BitBlt(memDc, 0, 0, width, height, screenDc, rc.Left, rc.Top, 0x00CC0020);

        var bi = new BITMAPINFO();
        bi.bmiHeader.biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>();
        bi.bmiHeader.biWidth = width;
        bi.bmiHeader.biHeight = -height; // top-down DIB
        bi.bmiHeader.biPlanes = 1;
        bi.bmiHeader.biBitCount = 32;
        bi.bmiHeader.biCompression = 0;

        var pixels = new byte[width * height * 4];
        GetDIBits(memDc, bmp, 0, (uint)height, pixels, ref bi, 0);

        SelectObject(memDc, oldBmp);
        DeleteObject(bmp);
        DeleteDC(memDc);
        ReleaseDC(IntPtr.Zero, screenDc);

        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using (var fs = File.Create(filePath)) encoder.Save(fs);

        return new CaptureResult(filePath, ComputeLuminance(pixels, width, height));
    }

    private static double ComputeLuminance(byte[] bgra, int width, int height)
    {
        long sum = 0;
        int count = 0;
        var stride = width * 4;
        for (int y = height / 8; y < height * 7 / 8; y += Math.Max(20, height / 25))
        {
            for (int x = width / 12; x < width * 11 / 12; x += Math.Max(20, width / 20))
            {
                var idx = y * stride + x * 4;
                sum += (long)(0.299 * bgra[idx + 2] + 0.587 * bgra[idx + 1] + 0.114 * bgra[idx]);
                count++;
            }
        }
        return count > 0 ? sum / (double)count : 255;
    }
}
