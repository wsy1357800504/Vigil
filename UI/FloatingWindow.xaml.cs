using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Guanlan.Models;
using Guanlan.Native;
using Guanlan.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;
using WinRT.Interop;
using Path = System.IO.Path;

namespace Guanlan.UI;

public sealed partial class FloatingWindow : Window
{
    private const double WindowWidthDip = 384;
    private const double WindowHeightDip = 396;
    private const double PreviewMaxWidth = 356;
    private const double PreviewMaxHeight = 194;

    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;
    private readonly DispatcherTimer _timer;
    private WriteableBitmap? _bitmap;
    private bool _visible;
    private bool _placed;
    private bool _allowClose;
    private bool _syncingSlider;
    private EngineState _lastState = EngineState.Stopped;
    private double _lastDisplayW = 1, _lastDisplayH = 1;
    private int _lastRegionW = 1, _lastRegionH = 1;

    // 拖动（使用物理屏幕光标坐标，避免窗口移动导致相对坐标互相抵消）
    private bool _dragging;
    private NativeMethods.POINT _dragStartCursor;
    private PointInt32 _dragStartWin;

    public bool IsWindowVisible => _visible;

    public FloatingWindow()
    {
        InitializeComponent();
        _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        ExtendsContentIntoTitleBar = false;
        ApplyAppearance();

        try { TitleIcon.Source = new BitmapImage(new Uri(Path.Combine(AppPaths.AssetsDir, "guanlan_64.png"))); } catch { }

        try
        {
            IntPtr hwnd = WindowNative.GetWindowHandle(this);
            DpiSubclass.Attach(hwnd);
            int ex = (int)NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            ex = (ex | NativeMethods.WS_EX_TOOLWINDOW) & ~NativeMethods.WS_EX_APPWINDOW;
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));

            if (AppWindow.Presenter is OverlappedPresenter p)
            {
                p.IsAlwaysOnTop = true;
                p.IsResizable = false;
                p.IsMaximizable = false;
                p.IsMinimizable = false;
                try { p.SetBorderAndTitleBar(true, false); } catch { }
            }
        }
        catch { }

        double scale = GetScale();
        AppWindow.Resize(new SizeInt32((int)Math.Round(WindowWidthDip * scale), (int)Math.Round(WindowHeightDip * scale)));
        AppWindow.Closing += (_, e) =>
        {
            if (_allowClose) return;
            e.Cancel = true;
            App.Instance?.HideFloating();
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => UpdateStateUi();
        _timer.Start();
        UpdateStateUi();
    }

    /// <summary>应用主题（浅色/深色/跟随系统）与亚克力（Acrylic）背景到悬浮窗</summary>
    public void ApplyAppearance()
    {
        try
        {
            var app = App.Instance;
            var theme = app?.PreferredTheme ?? ElementTheme.Default;
            if (Root.RequestedTheme != theme) Root.RequestedTheme = theme;
            bool light = theme == ElementTheme.Light || (theme == ElementTheme.Default && App.SystemPrefersLight());
            bool acrylicWanted = app?.Store.Settings.AcrylicEnabled == true;
            bool backdropOk = false;
            try
            {
                if (acrylicWanted)
                {
                    SystemBackdrop = new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop();
                    backdropOk = true;
                }
                else
                {
                    SystemBackdrop = null;
                }
            }
            catch
            {
                backdropOk = false;
                try { SystemBackdrop = null; } catch { }
            }
            if (acrylicWanted && backdropOk)
                Root.Background = new SolidColorBrush(light
                    ? Windows.UI.Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)
                    : Windows.UI.Color.FromArgb(0, 0, 0, 0));
            else
                Root.Background = new SolidColorBrush(light
                    ? Windows.UI.Color.FromArgb(255, 0xF8, 0xFA, 0xFD)
                    : Windows.UI.Color.FromArgb(255, 0x12, 0x1A, 0x2B));
            // 原生边框 / 标题栏跟随应用主题（避免系统为浅色时深色悬浮窗出现浅色边框）
            try
            {
                IntPtr hwnd = WindowNative.GetWindowHandle(this);
                int useDark = light ? 0 : 1;
                if (NativeMethods.DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int)) != 0)
                    NativeMethods.DwmSetWindowAttribute(hwnd, 19, ref useDark, sizeof(int));
                int border = light ? 0x00FDFAF8 : 0x0020120B;
                NativeMethods.DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));
            }
            catch { }
        }
        catch { }
    }

    private double GetScale()
    {
        try
        {
            IntPtr hwnd = WindowNative.GetWindowHandle(this);
            uint dpi = NativeMethods.GetDpiForWindow(hwnd);
            if (dpi > 0) return dpi / 96.0;
        }
        catch { }
        return 1.0;
    }

    public void ShowWindow()
    {
        if (!_placed)
        {
            PlaceDefault();
            _placed = true;
        }
        if (!_visible)
        {
            try { AppWindow.Show(); } catch { }
            _visible = true;
        }
        UpdateStateUi();
    }

    public void HideWindow()
    {
        if (!_visible) return;
        _visible = false;
        try { AppWindow.Hide(); } catch { }
    }

    public void CloseForExit()
    {
        _allowClose = true;
        try { _timer.Stop(); Close(); } catch { }
    }

    private void PlaceDefault()
    {
        try
        {
            double scale = GetScale();
            int w = (int)Math.Round(WindowWidthDip * scale), h = (int)Math.Round(WindowHeightDip * scale);
            var da = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var wa = da.WorkArea;
            int margin = (int)(16 * scale);
            int x = wa.X + wa.Width - w - margin;
            int y = wa.Y + wa.Height - h - margin;
            if (x < wa.X) x = wa.X;
            if (y < wa.Y) y = wa.Y;
            AppWindow.Move(new PointInt32(x, y));
        }
        catch { }
    }

    /// <summary>如果悬浮窗遮挡了监控区域，自动移动到屏幕其他角落</summary>
    public void PlaceAvoiding(MonitorRegion region)
    {
        try
        {
            double scale = GetScale();
            int w = (int)Math.Round(WindowWidthDip * scale), h = (int)Math.Round(WindowHeightDip * scale);
            var pos = AppWindow.Position;
            if (!Intersects(pos.X, pos.Y, w, h, region, 12)) return;

            var da = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var wa = da.WorkArea;
            int margin = (int)(16 * scale);
            var candidates = new (int X, int Y)[]
            {
                (wa.X + wa.Width - w - margin, wa.Y + wa.Height - h - margin),
                (wa.X + wa.Width - w - margin, wa.Y + margin),
                (wa.X + margin, wa.Y + wa.Height - h - margin),
                (wa.X + margin, wa.Y + margin),
                (wa.X + wa.Width - w - margin, region.Y + region.H + margin),
                (wa.X + margin, region.Y - h - margin),
            };
            foreach (var c in candidates)
            {
                int x = Math.Clamp(c.X, wa.X, Math.Max(wa.X, wa.X + wa.Width - w));
                int y = Math.Clamp(c.Y, wa.Y, Math.Max(wa.Y, wa.Y + wa.Height - h));
                if (!Intersects(x, y, w, h, region, 12))
                {
                    AppWindow.Move(new PointInt32(x, y));
                    return;
                }
            }
        }
        catch { }
    }

    private static bool Intersects(int x, int y, int w, int h, MonitorRegion region, int pad) =>
        x < region.X + region.W + pad && x + w + pad > region.X &&
        y < region.Y + region.H + pad && y + h + pad > region.Y;

    // ---------------- 预览 ----------------

    public void EnqueuePreview(PreviewFrame frame, string kind)
    {
        _dispatcher.TryEnqueue(() => ApplyPreview(frame, kind));
    }

    private void ApplyPreview(PreviewFrame frame, string kind)
    {
        if (!_visible) return;
        // 只接受当前活动监控分区的预览帧，且引擎停止后忽略迟到的帧
        var app = App.Instance;
        if (app == null || app.ActiveKind != kind || app.ActiveState == EngineState.Stopped) return;
        try
        {
            if (frame.Width <= 0 || frame.Height <= 0 || frame.Bgra.Length < frame.Width * frame.Height * 4) return;
            if (_bitmap == null || _bitmap.PixelWidth != frame.Width || _bitmap.PixelHeight != frame.Height)
            {
                _bitmap = new WriteableBitmap(frame.Width, frame.Height);
                PreviewImage.Source = _bitmap;
            }
            using (var stream = _bitmap.PixelBuffer.AsStream())
            {
                stream.Write(frame.Bgra, 0, frame.Width * frame.Height * 4);
            }
            _bitmap.Invalidate();
            _lastRegionW = Math.Max(1, frame.RegionW);
            _lastRegionH = Math.Max(1, frame.RegionH);
            LayoutPreview(frame.Width, frame.Height);
            DrawBoxes(frame);
            PlaceholderText.Visibility = Visibility.Collapsed;
        }
        catch { }
    }

    private void LayoutPreview(int w, int h)
    {
        double scale = Math.Min(Math.Min(PreviewMaxWidth / w, PreviewMaxHeight / h), 3.0);
        double dw = Math.Max(1, Math.Floor(w * scale));
        double dh = Math.Max(1, Math.Floor(h * scale));
        _lastDisplayW = dw;
        _lastDisplayH = dh;
        PreviewHost.Width = dw;
        PreviewHost.Height = dh;
        PreviewImage.Width = dw;
        PreviewImage.Height = dh;
        BoxCanvas.Width = dw;
        BoxCanvas.Height = dh;
    }

    private void DrawBoxes(PreviewFrame frame)
    {
        BoxCanvas.Children.Clear();
        double sx = _lastDisplayW / _lastRegionW;
        double sy = _lastDisplayH / _lastRegionH;
        foreach (var b in frame.Boxes)
        {
            bool person = b.Kind == "person";
            var brush = new SolidColorBrush(person
                ? Windows.UI.Color.FromArgb(255, 74, 222, 128)
                : Windows.UI.Color.FromArgb(255, 251, 191, 36));
            double x = b.X * sx, y = b.Y * sy, w = b.W * sx, h = b.H * sy;
            x = Math.Clamp(x, 0, Math.Max(0, _lastDisplayW - 2));
            y = Math.Clamp(y, 0, Math.Max(0, _lastDisplayH - 2));
            w = Math.Clamp(w, 2, _lastDisplayW - x);
            h = Math.Clamp(h, 2, _lastDisplayH - y);
            var rect = new Rectangle
            {
                Width = w, Height = h, Stroke = brush, StrokeThickness = 1.6, RadiusX = 2, RadiusY = 2,
                Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(person ? (byte)24 : (byte)16, brush.Color.R, brush.Color.G, brush.Color.B))
            };
            Canvas.SetLeft(rect, x);
            Canvas.SetTop(rect, y);
            BoxCanvas.Children.Add(rect);

            var label = new TextBlock
            {
                Text = person ? $"人员 {b.Score:0.00}" : (b.Kind == "motion" ? "变化" : $"人形 {b.Score:0.00}"),
                FontSize = 9, Foreground = brush
            };
            Canvas.SetLeft(label, Math.Min(x + 3, Math.Max(0, _lastDisplayW - 46)));
            Canvas.SetTop(label, y >= 13 ? y - 12 : y + 2);
            BoxCanvas.Children.Add(label);
        }
    }

    private void ClearPreview(string placeholder)
    {
        _bitmap = null;
        PreviewImage.Source = null;
        BoxCanvas.Children.Clear();
        PlaceholderText.Text = placeholder;
        PlaceholderText.Visibility = Visibility.Visible;
    }

    // ---------------- 状态刷新 ----------------

    private string _lastKind = "";

    public void UpdateStateUi()
    {
        var app = App.Instance;
        if (app?.Engine == null || app.CameraEngine == null || app.Store == null) return;
        try
        {
            string kind = app.ActiveKind;
            bool camera = kind == "camera";
            var state = camera ? app.CameraEngine.State : app.Engine.State;
            var sTask = app.Engine.CurrentTask;
            var cTask = app.CameraEngine.CurrentTask;
            string? taskName = camera ? cTask?.Name : sTask?.Name;
            int camRunning = camera ? app.CameraEngine.RunningCount : 0;
            if (camera && camRunning > 1) taskName = $"{taskName} 等 {camRunning} 个任务";
            bool hasTask = camera ? cTask != null : sTask != null;
            int triggerCount = camera ? app.CameraEngine.TriggerCount : app.Engine.TriggerCount;
            TimeSpan cooldown = camera ? app.CameraEngine.CooldownRemaining : app.Engine.CooldownRemaining;
            string statusMsg = camera ? app.CameraEngine.StatusMessage : "";
            var s = app.Store.Settings;

            TitleTaskName.Text = string.IsNullOrEmpty(taskName) ? "悬浮窗" : taskName;
            ModeBadgeText.Text = state == EngineState.Stopped || !hasTask
                ? "未在监控"
                : camera
                    ? (cTask!.DetectionMode == CameraDetectionMode.AiPerson ? "摄像头 · AI 人形识别" : "摄像头 · 移动侦测")
                    : (sTask!.DetectionMode == DetectionMode.Ai ? "检测人 · 离线 AI" : "检测物体移动 · 剪影");
            FooterHotkeys.Text = $"快捷键  {s.HotkeyStop.Display} 停止  ·  {s.HotkeyPause.Display} 暂停  ·  {s.HotkeyResume.Display} 继续";

            bool screenCustom = !camera && sTask != null && state != EngineState.Stopped && sTask.UseCustomSensitivity;
            bool lockSlider = camera || screenCustom;
            int shownSens = camera
                ? Math.Clamp(cTask?.Sensitivity ?? 60, 0, 100)
                : (screenCustom ? Math.Clamp(sTask!.CustomSensitivity, 0, 100) : s.Sensitivity);
            SensitivitySlider.IsEnabled = !lockSlider;
            ToolTipService.SetToolTip(SensitivitySlider, camera
                ? "摄像头任务的灵敏度在「摄像头监控」分区的任务编辑窗口单独设置"
                : screenCustom
                    ? "当前任务已在任务编辑窗口单独设置灵敏度；要调整请编辑该任务，或关闭「为本任务单独设置灵敏度」"
                    : "拖动调整全局检测灵敏度（对未单独设置灵敏度的屏幕任务生效）");
            if (!_syncingSlider)
            {
                _syncingSlider = true;
                if (Math.Abs(SensitivitySlider.Value - shownSens) > 0.01) SensitivitySlider.Value = shownSens;
                SensitivityText.Text = lockSlider ? $"{shownSens}*" : shownSens.ToString();
                _syncingSlider = false;
            }

            if (state == EngineState.Stopped && (_lastState != EngineState.Stopped || _lastKind != kind))
            {
                bool hasTasks = camera ? app.Store.SnapshotCameraTasks().Count > 0 : app.Store.SnapshotTasks().Count > 0;
                ClearPreview(hasTasks
                    ? "监控已停止\n点击「开始」可继续上次任务"
                    : (camera
                        ? "还没有摄像头任务\n请打开主界面的「摄像头监控」分区创建任务"
                        : "还没有监控任务\n请先点击左上角按钮打开主界面创建任务"));
            }

            switch (state)
            {
                case EngineState.Running:
                {
                    if (ClassIslandService.ShouldPauseDetection(out string classReason))
                    {
                        StatusDot.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 251, 191, 36));
                        StatusText.Text = "上课中 · 暂停检测";
                        StatusDetail.Text = $"{classReason} · 下课后自动恢复";
                        StateBadgeText.Text = "上课中";
                        StateBadgeText.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 251, 191, 36));
                        PauseButton.Content = "暂停";
                        break;
                    }
                    StatusDot.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 74, 222, 128));
                    StatusText.Text = "监控中";
                    StatusDetail.Text = $"{taskName} · 已触发 {triggerCount} 次" + (string.IsNullOrEmpty(statusMsg) ? "" : " · " + statusMsg);
                    if (cooldown.TotalSeconds > 0.2)
                    {
                        StateBadgeText.Text = $"冷却中 {Math.Ceiling(cooldown.TotalSeconds):0}s";
                        StateBadgeText.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 251, 191, 36));
                    }
                    else
                    {
                        StateBadgeText.Text = "运行中";
                        StateBadgeText.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 74, 222, 128));
                    }
                    PauseButton.Content = "暂停";
                    break;
                }
                case EngineState.Paused:
                    StatusDot.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 251, 191, 36));
                    StatusText.Text = "已暂停";
                    StatusDetail.Text = $"{taskName} · 检测暂停，预览继续";
                    StateBadgeText.Text = "已暂停";
                    StateBadgeText.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 251, 191, 36));
                    PauseButton.Content = "继续";
                    break;
                default:
                    StatusDot.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 100, 116, 139));
                    StatusText.Text = "待机";
                    StatusDetail.Text = "尚未开始监控";
                    StateBadgeText.Text = "待机";
                    StateBadgeText.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 203, 213, 225));
                    PauseButton.Content = "暂停";
                    break;
            }

            StartButton.IsEnabled = state == EngineState.Stopped;
            PauseButton.IsEnabled = state != EngineState.Stopped;
            StopButton.IsEnabled = state != EngineState.Stopped;
            _lastState = state;
            _lastKind = kind;
        }
        catch { }
    }

    // ---------------- 交互 ----------------

    private void OpenMainButton_Click(object sender, RoutedEventArgs e) => App.Instance?.ShowMainWindow();

    private void HideButton_Click(object sender, RoutedEventArgs e) => App.Instance?.HideFloating();

    private void StartButton_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance;
        if (app == null) return;
        if (!app.StartLastActive())
        {
            app.ShowMainWindow();
            if (app.ActiveKind == "camera")
            {
                app.MainWindow.NavigateTo("camera");
                app.ShowNotice("还没有摄像头任务，请在「摄像头监控」分区点击「新建摄像头任务」选择摄像头并保存。");
            }
            else
            {
                app.MainWindow.NavigateTo("screen");
                app.ShowNotice("还没有监控任务，请先点击「新建任务」创建任务并框选监控区域。");
            }
        }
    }

    private void PauseButton_Click(object sender, RoutedEventArgs e) => App.Instance?.TogglePauseActive();

    private void StopButton_Click(object sender, RoutedEventArgs e) => App.Instance?.StopActive();

    private void HistoryButton_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance;
        if (app == null) return;
        app.PendingHistoryKind = app.ActiveKind;
        app.ShowMainWindow();
        app.MainWindow.NavigateTo("history");
    }

    private void SensitivitySlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_syncingSlider || SensitivityText == null) return;
        var app = App.Instance;
        if (app?.Store == null) return;
        int v = (int)Math.Round(e.NewValue);
        SensitivityText.Text = v.ToString();
        if (app.Store.Settings.Sensitivity != v)
        {
            app.Store.Settings.Sensitivity = v;
            app.Store.SaveSettings();
        }
    }

    // 拖动标题栏移动窗口
    private void TitleBar_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        try
        {
            var pt = e.GetCurrentPoint(TitleBar);
            if (!pt.Properties.IsLeftButtonPressed) return;
            if (!NativeMethods.GetCursorPos(out _dragStartCursor)) return;
            _dragStartWin = AppWindow.Position;
            _dragging = true;
            TitleBar.CapturePointer(e.Pointer);
            e.Handled = true;
        }
        catch { }
    }

    private void TitleBar_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        try
        {
            if (!NativeMethods.GetCursorPos(out var cur)) return;
            int nx = _dragStartWin.X + (cur.X - _dragStartCursor.X);
            int ny = _dragStartWin.Y + (cur.Y - _dragStartCursor.Y);
            AppWindow.Move(new PointInt32(nx, ny));
            e.Handled = true;
        }
        catch { }
    }

    private void TitleBar_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        try { TitleBar.ReleasePointerCapture(e.Pointer); } catch { }
        e.Handled = true;
    }
}
