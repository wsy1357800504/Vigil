using System.Runtime.InteropServices;

namespace Guanlan.Native;

/// <summary>窗口 DPI 变化处理：按系统建议的矩形缩放窗口，避免缩放比例改变后窗口在 DIP 尺寸上变小/溢出。</summary>
public static class DpiSubclass
{
    private const uint WM_DPICHANGED = 0x02E0;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly UIntPtr SubclassId = new(0x474C);

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private static SubclassProc? _proc;

    public static void Attach(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            _proc ??= Proc;
            SetWindowSubclass(hwnd, _proc, SubclassId, IntPtr.Zero);
        }
        catch { }
    }

    private static IntPtr Proc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData)
    {
        if (uMsg == WM_DPICHANGED && lParam != IntPtr.Zero)
        {
            try
            {
                var r = Marshal.PtrToStructure<RECT>(lParam);
                int w = Math.Max(200, r.Right - r.Left);
                int h = Math.Max(150, r.Bottom - r.Top);
                SetWindowPos(hWnd, IntPtr.Zero, r.Left, r.Top, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
                return IntPtr.Zero;
            }
            catch { }
        }
        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }
}
