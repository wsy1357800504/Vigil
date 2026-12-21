using System.ComponentModel;
using System.Runtime.InteropServices;
using Guanlan.Native;

namespace Guanlan.Native;

/// <summary>使用 GDI BitBlt 截取屏幕像素（不包含鼠标指针，物理像素坐标）</summary>
public static class ScreenCapture
{
    public static byte[] CaptureBgra(int x, int y, int w, int h)
    {
        if (w <= 0 || h <= 0) throw new ArgumentException("截图区域尺寸无效");
        IntPtr screenDc = IntPtr.Zero, memDc = IntPtr.Zero, hBmp = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            screenDc = NativeMethods.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) throw new InvalidOperationException("无法获取屏幕设备上下文");
            memDc = NativeMethods.CreateCompatibleDC(screenDc);
            hBmp = NativeMethods.CreateCompatibleBitmap(screenDc, w, h);
            if (memDc == IntPtr.Zero || hBmp == IntPtr.Zero) throw new InvalidOperationException("无法创建截图缓冲区");
            old = NativeMethods.SelectObject(memDc, hBmp);
            if (!NativeMethods.BitBlt(memDc, 0, 0, w, h, screenDc, x, y, NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "BitBlt 截图失败");
            var bmi = new NativeMethods.BITMAPINFO
            {
                bmiHeader = new NativeMethods.BITMAPINFOHEADER
                {
                    biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32, biCompression = 0
                }
            };
            var buf = new byte[w * h * 4];
            int lines = NativeMethods.GetDIBits(memDc, hBmp, 0, (uint)h, buf, ref bmi, NativeMethods.DIB_RGB_COLORS);
            if (lines == 0) throw new InvalidOperationException("读取截图像素失败");
            return buf;
        }
        finally
        {
            if (memDc != IntPtr.Zero && old != IntPtr.Zero) NativeMethods.SelectObject(memDc, old);
            if (hBmp != IntPtr.Zero) NativeMethods.DeleteObject(hBmp);
            if (memDc != IntPtr.Zero) NativeMethods.DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public static (int X, int Y, int W, int H) GetVirtualScreen()
    {
        int x = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int y = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int w = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        int h = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);
        if (w <= 0 || h <= 0)
        {
            w = NativeMethods.GetSystemMetrics(0);
            h = NativeMethods.GetSystemMetrics(1);
            x = 0; y = 0;
        }
        return (x, y, w, h);
    }
}
