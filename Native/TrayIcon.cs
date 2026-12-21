using System.Runtime.InteropServices;
using Guanlan.Models;

namespace Guanlan.Native;

/// <summary>托盘图标、托盘菜单、全局热键、气泡通知（独立 STA 线程 + 隐藏消息窗口）</summary>
public sealed class TrayIcon : IDisposable
{
    public const int HotkeyStopId = 0x9101;
    public const int HotkeyPauseId = 0x9102;
    public const int HotkeyResumeId = 0x9103;

    private const uint WM_TRAY = 0x8000 + 1;
    private const uint WM_INVOKE = 0x8000 + 10;
    private const uint WM_NULL = 0x0000;
    private const uint WM_COMMAND = 0x0111;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_CONTEXTMENU = 0x007B;
    private const uint WM_HOTKEY = 0x0312;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_CLOSE = 0x0010;

    private const uint CMD_SHOW_MAIN = 101;
    private const uint CMD_TOGGLE_FLOATING = 102;
    private const uint CMD_START_LAST = 103;
    private const uint CMD_PAUSE = 104;
    private const uint CMD_RESUME = 105;
    private const uint CMD_STOP = 106;
    private const uint CMD_EXIT = 107;

    public const string ShowMainMessageName = "GuanlanShowMainWindow_7F3A";

    public event Action? ShowMainRequested;
    public event Action? ToggleFloatingRequested;
    public event Action? StartLastRequested;
    public event Action? PauseRequested;
    public event Action? ResumeRequested;
    public event Action? StopRequested;
    public event Action? ExitRequested;

    /// <summary>返回 (当前状态, 悬浮窗是否可见, 是否有上次任务)</summary>
    public Func<(EngineState State, bool FloatingVisible, bool HasLastTask)>? StateProvider { get; set; }

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly object _invokeLock = new();
    private readonly string _iconPath;
    private NativeMethods.WndProcDelegate? _proc;
    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private uint _showMainMsg;
    private uint _taskbarCreatedMsg;
    private Action? _pendingAction;
    private bool _disposed;
    private bool _visible = true;
    private bool _iconAdded;
    /// <summary>全局通知总开关：为 false 时静音所有托盘通知气泡（包括开机自启提示、触发提醒、安全提醒等）</summary>
    public static bool GlobalNotificationsEnabled { get; set; } = true;
    private string _tip = "Guanlan Vigil - 屏幕与摄像头智能监控";

    public TrayIcon(string iconPath)
    {
        _iconPath = iconPath;
        _thread = new Thread(ThreadMain)
        {
            IsBackground = true,
            Name = "GuanlanTrayThread"
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(5000);
    }

    private void ThreadMain()
    {
        try
        {
            IntPtr hInst = NativeMethods.GetModuleHandleW(null);
            _proc = WndProc;
            _showMainMsg = NativeMethods.RegisterWindowMessageW(ShowMainMessageName);
            _taskbarCreatedMsg = NativeMethods.RegisterWindowMessageW("TaskbarCreated");

            var wc = new NativeMethods.WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
                lpfnWndProc = _proc,
                hInstance = hInst,
                lpszClassName = "GuanlanTrayHostWindow"
            };
            NativeMethods.RegisterClassExW(ref wc);
            _hwnd = NativeMethods.CreateWindowExW(0, "GuanlanTrayHostWindow", "GuanlanTrayHost", 0, 0, 0, 0, 0,
                IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);

            int cx = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSMICON);
            int cy = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSMICON);
            _hIcon = NativeMethods.LoadImageW(IntPtr.Zero, _iconPath, NativeMethods.IMAGE_ICON, cx, cy, NativeMethods.LR_LOADFROMFILE);
            if (_hIcon == IntPtr.Zero)
                _hIcon = NativeMethods.LoadIconW(IntPtr.Zero, new IntPtr(32512));

            AddTrayIcon();
        }
        catch { }
        finally { _ready.Set(); }

        if (_hwnd == IntPtr.Zero) return;
        while (NativeMethods.GetMessageW(out var msg, IntPtr.Zero, 0, 0))
        {
            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessageW(ref msg);
        }
    }

    private NativeMethods.NOTIFYICONDATAW BaseIconData() => new()
    {
        cbSize = Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = 1,
        szTip = _tip,
        szInfo = "",
        szInfoTitle = "",
        guidItem = Guid.Empty
    };

    private void AddTrayIcon()
    {
        if (_hwnd == IntPtr.Zero || !_visible) return;
        var data = BaseIconData();
        data.uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP;
        data.uCallbackMessage = WM_TRAY;
        data.hIcon = _hIcon;
        _iconAdded = NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_ADD, ref data);
    }

    private void RemoveTrayIcon()
    {
        if (_hwnd == IntPtr.Zero || !_iconAdded) return;
        var data = BaseIconData();
        NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_DELETE, ref data);
        _iconAdded = false;
    }

    /// <summary>显示/隐藏托盘图标（锁定隐私模式使用；隐藏后可通过托盘或重新运行程序唤起锁屏界面）</summary>
    public void SetVisible(bool visible)
    {
        Invoke(() =>
        {
            if (_visible == visible) return;
            _visible = visible;
            if (visible) AddTrayIcon(); else RemoveTrayIcon();
        });
    }

    public bool IsIconVisible => _visible;

    /// <summary>其他线程安全地调用本窗口线程上的操作（同步）</summary>
    private void Invoke(Action action)
    {
        if (_hwnd == IntPtr.Zero) return;
        lock (_invokeLock)
        {
            if (_hwnd == IntPtr.Zero) return;
            _pendingAction = action;
            NativeMethods.SendMessageW(_hwnd, WM_INVOKE, IntPtr.Zero, IntPtr.Zero);
            _pendingAction = null;
        }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (msg == _showMainMsg)
            {
                ShowMainRequested?.Invoke();
                return IntPtr.Zero;
            }
            if (msg == _taskbarCreatedMsg)
            {
                AddTrayIcon();
                return IntPtr.Zero;
            }
            switch (msg)
            {
                case WM_INVOKE:
                    _pendingAction?.Invoke();
                    return IntPtr.Zero;
                case WM_TRAY:
                {
                    uint ev = (uint)(lParam.ToInt64() & 0xFFFF);
                    if (ev == WM_LBUTTONUP) ShowMainRequested?.Invoke();
                    else if (ev == WM_RBUTTONUP || ev == WM_CONTEXTMENU) ShowContextMenu(hWnd);
                    return IntPtr.Zero;
                }
                case WM_COMMAND:
                    HandleCommand((uint)(wParam.ToInt64() & 0xFFFF));
                    return IntPtr.Zero;
                case WM_HOTKEY:
                {
                    int id = wParam.ToInt32();
                    if (id == HotkeyStopId) StopRequested?.Invoke();
                    else if (id == HotkeyPauseId) PauseRequested?.Invoke();
                    else if (id == HotkeyResumeId) ResumeRequested?.Invoke();
                    return IntPtr.Zero;
                }
                case WM_CLOSE:
                    return IntPtr.Zero; // 隐藏窗口不允许被关闭消息销毁
                case WM_DESTROY:
                    NativeMethods.PostQuitMessage(0);
                    return IntPtr.Zero;
            }
        }
        catch { }
        return NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void HandleCommand(uint cmd)
    {
        switch (cmd)
        {
            case CMD_SHOW_MAIN: ShowMainRequested?.Invoke(); break;
            case CMD_TOGGLE_FLOATING: ToggleFloatingRequested?.Invoke(); break;
            case CMD_START_LAST: StartLastRequested?.Invoke(); break;
            case CMD_PAUSE: PauseRequested?.Invoke(); break;
            case CMD_RESUME: ResumeRequested?.Invoke(); break;
            case CMD_STOP: StopRequested?.Invoke(); break;
            case CMD_EXIT: ExitRequested?.Invoke(); break;
        }
    }

    private void ShowContextMenu(IntPtr hWnd)
    {
        (EngineState State, bool FloatingVisible, bool HasLastTask) state = (EngineState.Stopped, false, false);
        try { state = StateProvider?.Invoke() ?? state; } catch { }

        IntPtr menu = NativeMethods.CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, new IntPtr(CMD_SHOW_MAIN), "显示主界面");
            string floatText = state.FloatingVisible ? "隐藏悬浮窗" : "显示悬浮窗";
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, new IntPtr(CMD_TOGGLE_FLOATING), floatText);
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_SEPARATOR, IntPtr.Zero, null);

            bool running = state.State == EngineState.Running;
            bool paused = state.State == EngineState.Paused;
            bool stopped = state.State == EngineState.Stopped;

            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING | (stopped && state.HasLastTask ? 0u : NativeMethods.MF_GRAYED),
                new IntPtr(CMD_START_LAST), "开始监控（上次任务）");
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING | (running ? 0u : NativeMethods.MF_GRAYED), new IntPtr(CMD_PAUSE), "暂停监控");
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING | (paused ? 0u : NativeMethods.MF_GRAYED), new IntPtr(CMD_RESUME), "继续监控");
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING | (!stopped ? 0u : NativeMethods.MF_GRAYED), new IntPtr(CMD_STOP), "停止监控");
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_SEPARATOR, IntPtr.Zero, null);
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, new IntPtr(CMD_EXIT), "退出Guanlan Vigil");
            NativeMethods.SetMenuDefaultItem(menu, CMD_SHOW_MAIN, 0);

            NativeMethods.GetCursorPos(out var pt);
            NativeMethods.SetForegroundWindow(hWnd);
            int cmd = NativeMethods.TrackPopupMenu(menu, NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_NONOTIFY,
                pt.X, pt.Y, 0, hWnd, IntPtr.Zero);
            NativeMethods.PostMessageW(hWnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
            if (cmd != 0) HandleCommand((uint)cmd);
        }
        finally
        {
            NativeMethods.DestroyMenu(menu);
        }
    }

    /// <summary>注册/重新注册全局热键，返回三项是否成功</summary>
    public (bool Stop, bool Pause, bool Resume) ApplyHotkeys(HotkeyConfig stop, HotkeyConfig pause, HotkeyConfig resume)
    {
        (bool, bool, bool) result = (false, false, false);
        Invoke(() =>
        {
            if (_hwnd == IntPtr.Zero) return;
            NativeMethods.UnregisterHotKey(_hwnd, HotkeyStopId);
            NativeMethods.UnregisterHotKey(_hwnd, HotkeyPauseId);
            NativeMethods.UnregisterHotKey(_hwnd, HotkeyResumeId);
            bool a = TryRegister(HotkeyStopId, stop);
            bool b = TryRegister(HotkeyPauseId, pause);
            bool c = TryRegister(HotkeyResumeId, resume);
            result = (a, b, c);
        });
        return result;
    }

    private bool TryRegister(int id, HotkeyConfig cfg)
    {
        if (cfg == null || !cfg.IsValid) return false;
        uint mods = ((uint)cfg.Modifiers & 0x000F) | NativeMethods.MOD_NOREPEAT;
        return NativeMethods.RegisterHotKey(_hwnd, id, mods, (uint)cfg.Key);
    }

    public void UpdateTip(string tip)
    {
        _tip = tip;
        Invoke(() =>
        {
            if (_hwnd == IntPtr.Zero || !_iconAdded) return;
            var data = BaseIconData();
            data.uFlags = NativeMethods.NIF_TIP;
            NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_MODIFY, ref data);
        });
    }

    /// <summary>显示系统气泡通知（可在任意线程调用）；全局通知关闭时不显示任何气泡</summary>
    public void ShowNotification(string title, string text)
    {
        if (!GlobalNotificationsEnabled) return;
        Invoke(() =>
        {
            if (!GlobalNotificationsEnabled) return;
            if (_hwnd == IntPtr.Zero || !_visible) return;
            var data = BaseIconData();
            data.uFlags = NativeMethods.NIF_INFO;
            data.szInfoTitle = Truncate(title, 63);
            data.szInfo = Truncate(text, 255);
            data.dwInfoFlags = NativeMethods.NIIF_INFO;
            data.uVersion = 0;
            NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_MODIFY, ref data);
        });
    }

    private static string Truncate(string s, int max) => string.IsNullOrEmpty(s) || s.Length <= max ? s ?? "" : s[..max];

    /// <summary>通知已运行的实例显示主界面（用于单实例唤起）</summary>
    public static void NotifyExistingInstance()
    {
        try
        {
            uint msg = NativeMethods.RegisterWindowMessageW(ShowMainMessageName);
            if (msg != 0) NativeMethods.PostMessageW(NativeMethods.HWND_BROADCAST, msg, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            Invoke(() =>
            {
                if (_hwnd != IntPtr.Zero)
                {
                    RemoveTrayIcon();
                }
                if (_hwnd != IntPtr.Zero) NativeMethods.DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
                if (_hIcon != IntPtr.Zero) { NativeMethods.DestroyIcon(_hIcon); _hIcon = IntPtr.Zero; }
            });
            _thread.Join(1500);
        }
        catch { }
    }
}
