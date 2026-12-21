using System.Runtime.InteropServices;
using Guanlan.Models;
using POINT = Guanlan.Native.NativeMethods.POINT;

namespace Guanlan.Native;

/// <summary>
/// 全屏框选覆盖层（纯 Win32 + GDI，物理像素坐标）：
/// 支持矩形拖拽框选与多边形（套索）点选。返回虚拟屏幕坐标。
/// </summary>
public static class RegionSelector
{
    /// <summary>阻塞调用，弹出覆盖层让用户选择区域；取消返回 null。titlePrefix 用于覆盖层标题（如“选择检测区域”“选择时间区域”）</summary>
    public static MonitorRegion? Pick(string titlePrefix = "选择监控区域")
    {
        MonitorRegion? result = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var win = new SelectorWindow(titlePrefix);
                result = win.Run();
            }
            catch { result = null; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();
        return result;
    }

    private static class G
    {
        [DllImport("user32.dll")] public static extern IntPtr SetCursor(IntPtr hCursor);
        [DllImport("gdi32.dll")] public static extern IntPtr GetStockObject(int i);
        [DllImport("gdi32.dll")] public static extern int SaveDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern bool RestoreDC(IntPtr hdc, int nSavedDC);
        [DllImport("gdi32.dll")] public static extern int IntersectClipRect(IntPtr hdc, int l, int t, int r, int b);
        [DllImport("gdi32.dll")] public static extern bool Polygon(IntPtr hdc, POINT[] pts, int count);
        [DllImport("gdi32.dll")] public static extern bool Polyline(IntPtr hdc, POINT[] pts, int count);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool UnregisterClassW(string cls, IntPtr hInst);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandleW(string? name);
        [DllImport("imm32.dll")] public static extern IntPtr ImmAssociateContext(IntPtr hWnd, IntPtr hIMC);
    }

    private sealed class SelectorWindow : IDisposable
    {
        private const string ClassName = "GuanlanRegionSelectorWindow";
        private const uint CS_DBLCLKS = 0x0008;
        private const uint WS_POPUP = 0x80000000;
        private const uint WS_VISIBLE = 0x10000000;
        private const uint WS_EX_TOPMOST = 0x00000008;
        private const uint WS_EX_TOOLWINDOW = 0x00000080;
        private const int WM_DESTROY = 0x0002;
        private const int WM_CLOSE = 0x0010;
        private const int WM_ACTIVATE = 0x0006;

        private readonly int _vx, _vy, _vw, _vh;
        private readonly string _titlePrefix;
        private IntPtr _hwnd;
        private IntPtr _snapDc, _snapBmp, _snapOld;
        private IntPtr _dimDc, _dimBmp, _dimOld;
        private NativeMethods.WndProcDelegate? _proc;
        private MonitorRegion? _result;
        private bool _disposed;

        private enum PickMode { Rect, Polygon }
        private PickMode _mode = PickMode.Rect;
        private bool _dragging;
        private POINT _dragStart, _dragEnd;
        private readonly List<POINT> _poly = new();
        private POINT _mouse;
        private DateTime _lastClickTime = DateTime.MinValue;
        private POINT _lastClickPos;

        public SelectorWindow(string titlePrefix)
        {
            _titlePrefix = string.IsNullOrWhiteSpace(titlePrefix) ? "选择监控区域" : titlePrefix;
            (_vx, _vy, _vw, _vh) = ScreenCapture.GetVirtualScreen();
        }

        public MonitorRegion? Run()
        {
            IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
            try
            {
                CreateDibs(screenDc);
                NativeMethods.BitBlt(_snapDc, 0, 0, _vw, _vh, screenDc, _vx, _vy, NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT);
            }
            finally { NativeMethods.ReleaseDC(IntPtr.Zero, screenDc); }

            IntPtr hInst = G.GetModuleHandleW(null);
            _proc = WndProc;
            var wc = new NativeMethods.WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
                style = CS_DBLCLKS,
                lpfnWndProc = _proc,
                hInstance = hInst,
                hCursor = IntPtr.Zero,
                hbrBackground = IntPtr.Zero,
                lpszClassName = ClassName
            };
            G.UnregisterClassW(ClassName, hInst);
            NativeMethods.RegisterClassExW(ref wc);

            _hwnd = NativeMethods.CreateWindowExW(WS_EX_TOPMOST | WS_EX_TOOLWINDOW, ClassName, "Guanlan Vigil - " + _titlePrefix,
                WS_POPUP | WS_VISIBLE, _vx, _vy, _vw, _vh, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) return null;

            // 解除输入法关联：保证在中文输入法开启时按 P / Enter / Backspace 仍由框选窗口直接处理
            try { G.ImmAssociateContext(_hwnd, IntPtr.Zero); } catch { }

            NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOW);
            NativeMethods.UpdateWindow(_hwnd);
            ForceForeground(_hwnd);
            NativeMethods.SetFocus(_hwnd);

            while (NativeMethods.GetMessageW(out var msg, IntPtr.Zero, 0, 0))
            {
                NativeMethods.TranslateMessage(ref msg);
                NativeMethods.DispatchMessageW(ref msg);
            }
            return _result;
        }

        private static void ForceForeground(IntPtr hwnd)
        {
            try
            {
                IntPtr fg = NativeMethods.GetForegroundWindow();
                uint fgThread = NativeMethods.GetWindowThreadProcessId(fg, out _);
                uint curThread = NativeMethods.GetCurrentThreadId();
                bool attached = false;
                if (fgThread != 0 && fgThread != curThread)
                    attached = NativeMethods.AttachThreadInput(curThread, fgThread, true);
                NativeMethods.SetForegroundWindow(hwnd);
                NativeMethods.SetFocus(hwnd);
                if (attached) NativeMethods.AttachThreadInput(curThread, fgThread, false);
            }
            catch { }
        }

        private void CreateDibs(IntPtr screenDc)
        {
            var bmi = new NativeMethods.BITMAPINFO
            {
                bmiHeader = new NativeMethods.BITMAPINFOHEADER
                {
                    biSize = 40, biWidth = _vw, biHeight = -_vh, biPlanes = 1, biBitCount = 32, biCompression = 0
                }
            };
            _snapDc = NativeMethods.CreateCompatibleDC(screenDc);
            _snapBmp = NativeMethods.CreateDIBSection(screenDc, ref bmi, NativeMethods.DIB_RGB_COLORS, out _, IntPtr.Zero, 0);
            _snapOld = NativeMethods.SelectObject(_snapDc, _snapBmp);

            _dimDc = NativeMethods.CreateCompatibleDC(screenDc);
            _dimBmp = NativeMethods.CreateDIBSection(screenDc, ref bmi, NativeMethods.DIB_RGB_COLORS, out _, IntPtr.Zero, 0);
            _dimOld = NativeMethods.SelectObject(_dimDc, _dimBmp);
        }

        private static uint Rgb(byte r, byte g, byte b) => (uint)(r | (g << 8) | (b << 16));

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case NativeMethods.WM_PAINT:
                    OnPaint(hWnd);
                    return IntPtr.Zero;
                case NativeMethods.WM_ERASEBKGND:
                    return new IntPtr(1);
                case NativeMethods.WM_SETCURSOR:
                    G.SetCursor(NativeMethods.IDC_CROSS);
                    return new IntPtr(1);
                case NativeMethods.WM_MOUSEMOVE:
                    _mouse = new POINT { X = (short)(lParam.ToInt64() & 0xFFFF), Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF) };
                    if (_mode == PickMode.Rect && _dragging) _dragEnd = _mouse;
                    if ((_mode == PickMode.Rect && _dragging) || _mode == PickMode.Polygon)
                        NativeMethods.InvalidateRect(hWnd, IntPtr.Zero, false);
                    return IntPtr.Zero;
                case NativeMethods.WM_LBUTTONDOWN:
                    OnLeftDown(hWnd, lParam);
                    return IntPtr.Zero;
                case NativeMethods.WM_LBUTTONUP:
                    OnLeftUp(hWnd);
                    return IntPtr.Zero;
                case NativeMethods.WM_RBUTTONDOWN:
                    OnRightDown(hWnd);
                    return IntPtr.Zero;
                case NativeMethods.WM_KEYDOWN:
                    OnKeyDown(hWnd, wParam.ToInt32());
                    return IntPtr.Zero;
                case WM_CLOSE:
                    _result = null;
                    NativeMethods.DestroyWindow(hWnd);
                    return IntPtr.Zero;
                case WM_DESTROY:
                    NativeMethods.PostQuitMessage(0);
                    return IntPtr.Zero;
                case WM_ACTIVATE:
                    if ((wParam.ToInt64() & 0xFFFF) != 0)
                    {
                        NativeMethods.SetFocus(hWnd);
                        NativeMethods.InvalidateRect(hWnd, IntPtr.Zero, false);
                    }
                    return IntPtr.Zero;
                case 0x010D: // WM_IME_STARTCOMPOSITION
                case 0x0281: // WM_IME_SETCONTEXT
                    return IntPtr.Zero;
            }
            return NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private static POINT LParamToPoint(IntPtr lParam) => new()
        {
            X = (short)(lParam.ToInt64() & 0xFFFF),
            Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF)
        };

        private void OnLeftDown(IntPtr hWnd, IntPtr lParam)
        {
            var pt = LParamToPoint(lParam);
            _mouse = pt;
            if (_mode == PickMode.Rect)
            {
                _dragging = true;
                _dragStart = pt;
                _dragEnd = pt;
                NativeMethods.SetCapture(hWnd);
                return;
            }

            // 多边形模式
            var now = DateTime.UtcNow;
            if (_poly.Count >= 3)
            {
                var first = _poly[0];
                double dx = pt.X - first.X, dy = pt.Y - first.Y;
                if (dx * dx + dy * dy <= 14 * 14)
                {
                    FinishPolygon(hWnd);
                    return;
                }
            }
            bool dbl = (now - _lastClickTime).TotalMilliseconds < 350 &&
                       Math.Abs(pt.X - _lastClickPos.X) <= 5 && Math.Abs(pt.Y - _lastClickPos.Y) <= 5;
            if (dbl)
            {
                if (_poly.Count >= 3) { _lastClickTime = DateTime.MinValue; FinishPolygon(hWnd); }
                return;
            }
            _poly.Add(pt);
            _lastClickTime = now;
            _lastClickPos = pt;
            NativeMethods.InvalidateRect(hWnd, IntPtr.Zero, false);
        }

        private void OnLeftUp(IntPtr hWnd)
        {
            if (_mode != PickMode.Rect || !_dragging) return;
            _dragging = false;
            NativeMethods.ReleaseCapture();
            int x1 = Math.Min(_dragStart.X, _dragEnd.X), y1 = Math.Min(_dragStart.Y, _dragEnd.Y);
            int x2 = Math.Max(_dragStart.X, _dragEnd.X), y2 = Math.Max(_dragStart.Y, _dragEnd.Y);
            int w = x2 - x1, h = y2 - y1;
            if (w >= 8 && h >= 8)
            {
                _result = MonitorRegion.FromRectangle(_vx + x1, _vy + y1, w, h);
                NativeMethods.DestroyWindow(hWnd);
                return;
            }
            NativeMethods.InvalidateRect(hWnd, IntPtr.Zero, false);
        }

        private void OnRightDown(IntPtr hWnd)
        {
            if (_mode == PickMode.Polygon && _poly.Count >= 3)
            {
                FinishPolygon(hWnd);
                return;
            }
            _result = null;
            NativeMethods.DestroyWindow(hWnd);
        }

        private void OnKeyDown(IntPtr hWnd, int vk)
        {
            if (vk == 0x1B) // Esc
            {
                _result = null;
                NativeMethods.DestroyWindow(hWnd);
            }
            else if (vk == 0x50) // P 切换模式
            {
                _mode = _mode == PickMode.Rect ? PickMode.Polygon : PickMode.Rect;
                ResetSelection();
                NativeMethods.InvalidateRect(hWnd, IntPtr.Zero, false);
            }
            else if (vk == 0x0D) // Enter
            {
                if (_mode == PickMode.Polygon) FinishPolygon(hWnd);
            }
            else if (vk == 0x08) // Backspace
            {
                if (_mode == PickMode.Polygon && _poly.Count > 0)
                {
                    _poly.RemoveAt(_poly.Count - 1);
                    _lastClickTime = DateTime.MinValue;
                    NativeMethods.InvalidateRect(hWnd, IntPtr.Zero, false);
                }
            }
        }

        private void ResetSelection()
        {
            _dragging = false;
            _poly.Clear();
            _lastClickTime = DateTime.MinValue;
        }

        private void FinishPolygon(IntPtr hWnd)
        {
            if (_poly.Count < 3) return;
            var pts = _poly.Select(p => new PointI { X = _vx + p.X, Y = _vy + p.Y }).ToList();
            _result = MonitorRegion.FromPolygon(pts);
            NativeMethods.DestroyWindow(hWnd);
        }

        private void OnPaint(IntPtr hWnd)
        {
            IntPtr hdc = NativeMethods.BeginPaint(hWnd, out var ps);
            IntPtr memDc = IntPtr.Zero, memBmp = IntPtr.Zero, memOld = IntPtr.Zero;
            try
            {
                memDc = NativeMethods.CreateCompatibleDC(hdc);
                memBmp = NativeMethods.CreateCompatibleBitmap(hdc, _vw, _vh);
                memOld = NativeMethods.SelectObject(memDc, memBmp);

                NativeMethods.BitBlt(memDc, 0, 0, _vw, _vh, _snapDc, 0, 0, NativeMethods.SRCCOPY);
                var blend = new NativeMethods.BLENDFUNCTION
                {
                    BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 132, AlphaFormat = 0
                };
                NativeMethods.AlphaBlend(memDc, 0, 0, _vw, _vh, _dimDc, 0, 0, _vw, _vh, blend);
                DrawCrosshairGuides(memDc);

                const uint accent = 0x00F8BD38; // #38BDF8
                const uint accent2 = 0x007EE787; // #87E77E (绿)
                uint frameColor = _mode == PickMode.Polygon ? accent2 : accent;

                if (_mode == PickMode.Rect && _dragging)
                {
                    int l = Math.Min(_dragStart.X, _dragEnd.X), t = Math.Min(_dragStart.Y, _dragEnd.Y);
                    int r = Math.Max(_dragStart.X, _dragEnd.X), b = Math.Max(_dragStart.Y, _dragEnd.Y);
                    if (r - l > 0 && b - t > 0)
                    {
                        int saved = G.SaveDC(memDc);
                        G.IntersectClipRect(memDc, l, t, r, b);
                        NativeMethods.BitBlt(memDc, 0, 0, _vw, _vh, _snapDc, 0, 0, NativeMethods.SRCCOPY);
                        G.RestoreDC(memDc, saved);
                        DrawRectFrame(memDc, l, t, r, b, frameColor);
                        DrawRectSizeBadge(memDc, l, t, r, b, frameColor);
                    }
                }
                else if (_mode == PickMode.Polygon && _poly.Count > 0)
                {
                    // 闭合预览多边形（已点击顶点 + 当前鼠标位置）
                    var preview = new List<POINT>(_poly);
                    if (!_dragging) preview.Add(_mouse);
                    if (preview.Count >= 3)
                    {
                        var arr = preview.ToArray();
                        IntPtr rgn = NativeMethods.CreatePolygonRgn(arr, arr.Length, 2);
                        if (rgn != IntPtr.Zero)
                        {
                            NativeMethods.SelectClipRgn(memDc, rgn);
                            NativeMethods.BitBlt(memDc, 0, 0, _vw, _vh, _snapDc, 0, 0, NativeMethods.SRCCOPY);
                            NativeMethods.SelectClipRgn(memDc, IntPtr.Zero);
                            NativeMethods.DeleteObject(rgn);
                        }
                    }
                    DrawPolygonFrame(memDc, _poly, _mouse, frameColor);
                }

                // 关键：把内存中合成好的画面（变暗的背景 + 高亮选区 + 选区边框/控制点 + 尺寸标签）输出到窗口，
                // 再绘制顶部标题与底部操作提示。缺少这一步时窗口只剩 HUD，拖动时看不到选区框。
                NativeMethods.BitBlt(hdc, 0, 0, _vw, _vh, memDc, 0, 0, NativeMethods.SRCCOPY);
                DrawHud(hdc, hWnd);
            }
            finally
            {
                if (memDc != IntPtr.Zero && memOld != IntPtr.Zero) NativeMethods.SelectObject(memDc, memOld);
                if (memBmp != IntPtr.Zero) NativeMethods.DeleteObject(memBmp);
                if (memDc != IntPtr.Zero) NativeMethods.DeleteDC(memDc);
                NativeMethods.EndPaint(hWnd, ref ps);
            }
        }

        /// <summary>十字参考虚线：跟随鼠标横贯整个屏幕，方便与桌面元素对齐判断</summary>
        private void DrawCrosshairGuides(IntPtr dc)
        {
            if (_mouse.X <= 0 && _mouse.Y <= 0) return;
            IntPtr pen = NativeMethods.CreatePen(2, 1, Rgb(235, 240, 248)); // PS_DOT，1px 浅色虚线
            IntPtr oldPen = NativeMethods.SelectObject(dc, pen);
            NativeMethods.MoveToEx(dc, 0, _mouse.Y, IntPtr.Zero);
            NativeMethods.LineTo(dc, _vw, _mouse.Y);
            NativeMethods.MoveToEx(dc, _mouse.X, 0, IntPtr.Zero);
            NativeMethods.LineTo(dc, _mouse.X, _vh);
            NativeMethods.SelectObject(dc, oldPen);
            NativeMethods.DeleteObject(pen);
        }

        /// <summary>截图工具风格选区框：黑色外描边 + 白色内描边 + 3px 主题色边框 + 四角与四边中点控制点，任何画面下都清晰可见</summary>
        private void DrawRectFrame(IntPtr dc, int l, int t, int r, int b, uint color)
        {
            IntPtr darkPen = NativeMethods.CreatePen(NativeMethods.PS_SOLID, 1, Rgb(0, 0, 0));
            IntPtr whitePen = NativeMethods.CreatePen(NativeMethods.PS_SOLID, 1, Rgb(255, 255, 255));
            IntPtr accPen = NativeMethods.CreatePen(NativeMethods.PS_SOLID, 3, color);
            IntPtr hollow = G.GetStockObject(NativeMethods.NULL_BRUSH);
            IntPtr oldBrush = NativeMethods.SelectObject(dc, hollow);
            IntPtr oldPen = NativeMethods.SelectObject(dc, darkPen);
            NativeMethods.Rectangle(dc, l - 2, t - 2, r + 2, b + 2);
            NativeMethods.SelectObject(dc, whitePen);
            NativeMethods.Rectangle(dc, l - 1, t - 1, r + 1, b + 1);
            NativeMethods.SelectObject(dc, accPen);
            NativeMethods.Rectangle(dc, l, t, r, b);
            NativeMethods.SelectObject(dc, oldPen);
            NativeMethods.DeleteObject(darkPen);
            NativeMethods.DeleteObject(whitePen);
            NativeMethods.DeleteObject(accPen);

            // 四角 + 四边中点共 8 个控制点：主题色边框方块 + 白色内芯
            int[,] pts =
            {
                { l, t }, { (l + r) / 2, t }, { r, t },
                { l, (t + b) / 2 }, { r, (t + b) / 2 },
                { l, b }, { (l + r) / 2, b }, { r, b }
            };
            IntPtr whiteBrush = NativeMethods.CreateSolidBrush(Rgb(255, 255, 255));
            IntPtr accBrush = NativeMethods.CreateSolidBrush(color);
            IntPtr handlePen = NativeMethods.CreatePen(NativeMethods.PS_SOLID, 2, color);
            for (int i = 0; i < 8; i++)
            {
                int cx = pts[i, 0], cy = pts[i, 1];
                NativeMethods.SelectObject(dc, handlePen);
                NativeMethods.SelectObject(dc, accBrush);
                NativeMethods.Rectangle(dc, cx - 5, cy - 5, cx + 6, cy + 6);
                NativeMethods.SelectObject(dc, hollow);
                IntPtr oldB2 = NativeMethods.SelectObject(dc, whiteBrush);
                NativeMethods.Rectangle(dc, cx - 2, cy - 2, cx + 3, cy + 3);
                NativeMethods.SelectObject(dc, oldB2);
            }
            NativeMethods.SelectObject(dc, oldBrush);
            NativeMethods.DeleteObject(handlePen);
            NativeMethods.DeleteObject(whiteBrush);
            NativeMethods.DeleteObject(accBrush);
        }

        private void DrawRectSizeBadge(IntPtr dc, int l, int t, int r, int b, uint color)
        {
            int w = r - l, h = b - t;
            string text = $"  {w} × {h}  ";
            int bw = Math.Max(92, text.Length * 10 + 8), bh = 26;
            int bx = Math.Clamp(l, 4, Math.Max(4, _vw - bw - 4));
            int by = t - bh - 6;
            if (by < 6) by = Math.Min(t + 6, _vh - bh - 4);
            var rc = new NativeMethods.RECT { Left = bx, Top = by, Right = bx + bw, Bottom = by + bh };
            IntPtr br = NativeMethods.CreateSolidBrush(color);
            NativeMethods.FillRect(dc, ref rc, br);
            NativeMethods.DeleteObject(br);
            DrawText(dc, text, rc, Rgb(6, 16, 28), 600, true);
        }

        private void DrawPolygonFrame(IntPtr dc, List<POINT> pts, POINT mouse, uint color)
        {
            var line = new List<POINT>(pts);
            if (pts.Count >= 2)
            {
                if (pts.Count >= 3) line.Add(pts[0]);
                else line.Add(mouse);
            }
            IntPtr whitePen = NativeMethods.CreatePen(NativeMethods.PS_SOLID, 5, Rgb(255, 255, 255));
            IntPtr pen = NativeMethods.CreatePen(NativeMethods.PS_SOLID, 3, color);
            IntPtr hollow = G.GetStockObject(NativeMethods.NULL_BRUSH);
            IntPtr oldPen = NativeMethods.SelectObject(dc, whitePen);
            IntPtr oldBrush = NativeMethods.SelectObject(dc, hollow);
            // 白色粗描边 + 主题色细描边叠画，保证在任意背景上都清晰可辨
            if (line.Count >= 2) G.Polyline(dc, line.ToArray(), line.Count);
            NativeMethods.SelectObject(dc, pen);
            if (line.Count >= 2) G.Polyline(dc, line.ToArray(), line.Count);
            if (pts.Count >= 3)
            {
                // 当前鼠标位置到上一点 / 起点的虚线预览，提示闭合形状
                IntPtr dotPen = NativeMethods.CreatePen(2, 1, Rgb(255, 255, 255));
                NativeMethods.SelectObject(dc, dotPen);
                NativeMethods.MoveToEx(dc, pts[^1].X, pts[^1].Y, IntPtr.Zero);
                NativeMethods.LineTo(dc, mouse.X, mouse.Y);
                NativeMethods.MoveToEx(dc, mouse.X, mouse.Y, IntPtr.Zero);
                NativeMethods.LineTo(dc, pts[0].X, pts[0].Y);
                NativeMethods.DeleteObject(dotPen);
            }
            // 顶点：白色填充 + 主题色描边圆点
            IntPtr whiteBrush = NativeMethods.CreateSolidBrush(Rgb(255, 255, 255));
            foreach (var p in pts)
            {
                NativeMethods.SelectObject(dc, whiteBrush);
                NativeMethods.SelectObject(dc, pen);
                NativeMethods.Ellipse(dc, p.X - 5, p.Y - 5, p.X + 6, p.Y + 6);
            }
            if (pts.Count >= 3)
            {
                // 起点外圈高亮，提示可点击闭合
                NativeMethods.SelectObject(dc, hollow);
                NativeMethods.SelectObject(dc, pen);
                NativeMethods.Ellipse(dc, pts[0].X - 10, pts[0].Y - 10, pts[0].X + 11, pts[0].Y + 11);
            }
            NativeMethods.SelectObject(dc, oldPen);
            NativeMethods.SelectObject(dc, oldBrush);
            NativeMethods.DeleteObject(whitePen);
            NativeMethods.DeleteObject(pen);
            NativeMethods.DeleteObject(whiteBrush);
        }

        private void DrawHud(IntPtr hdc, IntPtr hWnd)
        {
            NativeMethods.GetClientRect(hWnd, out var cr);
            int cw = cr.Right, ch = cr.Bottom;
            const uint accent = 0x00F8BD38;
            const uint accent2 = 0x007EE787;
            uint frameColor = _mode == PickMode.Polygon ? accent2 : accent;

            // 顶部标题
            string title = _titlePrefix + (_mode == PickMode.Rect ? " · 矩形框选" : " · 多边形（套索）框选");
            int tw = Math.Max(360, title.Length * 20 + 60), th = 46;
            int tx = (cw - tw) / 2, ty = Math.Max(24, ch / 16);
            var tr = new NativeMethods.RECT { Left = tx, Top = ty, Right = tx + tw, Bottom = ty + th };
            IntPtr bg = NativeMethods.CreateSolidBrush(Rgb(11, 18, 32));
            NativeMethods.FillRect(hdc, ref tr, bg);
            NativeMethods.DeleteObject(bg);
            var accentRc = new NativeMethods.RECT { Left = tx, Top = ty, Right = tx + tw, Bottom = ty + 3 };
            IntPtr ab = NativeMethods.CreateSolidBrush(frameColor);
            NativeMethods.FillRect(hdc, ref accentRc, ab);
            NativeMethods.DeleteObject(ab);
            DrawText(hdc, title, tr, 0x00FFFFFF, 700, true);

            // 底部操作提示
            string hint = _mode == PickMode.Rect
                ? "按住鼠标左键拖动框选区域   ·   P 切换多边形   ·   右键 / Esc 取消"
                : "左键依次添加顶点   ·   点击起点 / 双击 / Enter / 右键 完成   ·   Backspace 撤销   ·   P 切换矩形   ·   Esc 取消";
            int hw = Math.Min(cw - 40, Math.Max(420, hint.Length * 16 + 60)), hh = 44;
            int hx = (cw - hw) / 2, hy = ch - hh - 56;
            var hr = new NativeMethods.RECT { Left = hx, Top = hy, Right = hx + hw, Bottom = hy + hh };
            IntPtr hb = NativeMethods.CreateSolidBrush(Rgb(11, 18, 32));
            NativeMethods.FillRect(hdc, ref hr, hb);
            NativeMethods.DeleteObject(hb);
            DrawText(hdc, hint, hr, 0x00E2E8F0, 400, true);

            if (_mode == PickMode.Polygon && _poly.Count > 0)
            {
                string cnt = $"已添加 {_poly.Count} 个顶点，至少需要 3 个";
                int bwid = 300, bhei = 30;
                var cr2 = new NativeMethods.RECT { Left = (cw - bwid) / 2, Top = hy - bhei - 6, Right = (cw + bwid) / 2, Bottom = hy - 6 };
                IntPtr bb = NativeMethods.CreateSolidBrush(Rgb(11, 18, 32));
                NativeMethods.FillRect(hdc, ref cr2, bb);
                NativeMethods.DeleteObject(bb);
                DrawText(hdc, cnt, cr2, 0x00CBD5E1, 400, true);
            }
        }

        private static void DrawText(IntPtr dc, string text, NativeMethods.RECT rc, uint color, int weight, bool center)
        {
            IntPtr font = NativeMethods.CreateFontW(-16, 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 5, 0, "Microsoft YaHei UI");
            IntPtr oldFont = NativeMethods.SelectObject(dc, font);
            NativeMethods.SetBkMode(dc, NativeMethods.TRANSPARENT);
            NativeMethods.SetTextColor(dc, color);
            uint flags = (center ? NativeMethods.DT_CENTER : NativeMethods.DT_LEFT) | NativeMethods.DT_VCENTER | NativeMethods.DT_SINGLELINE | NativeMethods.DT_NOPREFIX;
            NativeMethods.DrawTextW(dc, text, -1, ref rc, flags);
            NativeMethods.SelectObject(dc, oldFont);
            NativeMethods.DeleteObject(font);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_snapDc != IntPtr.Zero && _snapOld != IntPtr.Zero) NativeMethods.SelectObject(_snapDc, _snapOld);
            if (_snapBmp != IntPtr.Zero) NativeMethods.DeleteObject(_snapBmp);
            if (_snapDc != IntPtr.Zero) NativeMethods.DeleteDC(_snapDc);
            if (_dimDc != IntPtr.Zero && _dimOld != IntPtr.Zero) NativeMethods.SelectObject(_dimDc, _dimOld);
            if (_dimBmp != IntPtr.Zero) NativeMethods.DeleteObject(_dimBmp);
            if (_dimDc != IntPtr.Zero) NativeMethods.DeleteDC(_dimDc);
        }
    }
}
