using Guanlan.Models;
using Guanlan.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;

namespace Guanlan.UI;

/// <summary>实时预览窗口向主页面请求修改任务配置的回调集合（返回更新后的任务；失败/取消返回 null）</summary>
public sealed class LivePreviewCallbacks
{
    public Func<string, LiveTask?> SwitchStream { get; set; } = _ => null;
    public Func<string, LiveTask?> SetMode { get; set; } = _ => null;
    public Func<double, double, double, double, LiveTask?> SetRegion { get; set; } = (_, _, _, _) => null;
    public Func<bool, bool, bool, LiveTask?> SetAlertOptions { get; set; } = (_, _, _) => null;
    /// <summary>打开完整编辑对话框（预警模式 / 危险动作类别 / 灵敏度 / 警戒线 / 提示音 / 通知 / 截图 / 录像 / 冷却等）</summary>
    public Func<System.Threading.Tasks.Task<LiveTask?>> EditTask { get; set; } = () => System.Threading.Tasks.Task.FromResult<LiveTask?>(null);
}

/// <summary>
/// 实时预览独立窗口：横屏比例自适应显示、可放大（窗口缩放/最大化 + 100%–400% 画面缩放 + 双击放大还原 + 置顶）、
/// 可切换主码流(101)/子码流(102)；支持在画面上直接框选检测区域（ROI）并快速设置预警模式与预警选项。
/// </summary>
public sealed class LivePreviewWindow : Window
{
    private static readonly double[] ZoomSteps = { 1.0, 1.25, 1.5, 2.0, 2.5, 3.0, 4.0 };

    private readonly LivePreviewCallbacks _cb;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _layoutTimer;
    private readonly bool _subscribed;

    private LiveTask _task;
    private double _aspect = 16.0 / 9.0;
    private double _zoom = 1.0;
    private readonly PreviewImageBinder _binder;
    private int _frameW, _frameH;
    private bool _syncStream;
    private bool _syncOpts;
    private bool _syncRoiToggle;
    private bool _updatingLayout;
    private bool _closed;
    private Grid? _root;

    // 框选检测区域状态
    private bool _selectingRegion;
    private bool _draggingRoi;
    private Point _dragStartNorm;
    private Rect _draftRect;

    private readonly TextBlock _titleText = new() { FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Ui.Light, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ComboBox _streamBox = new() { FontSize = 12, MinHeight = 30, MinWidth = 112, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _zoomText = new() { FontSize = 12, Foreground = Ui.Soft, VerticalAlignment = VerticalAlignment.Center, MinWidth = 86, TextAlignment = TextAlignment.Center };
    private readonly TextBlock _infoText = new() { FontSize = 12.5, Foreground = Ui.Soft, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _hintText = new() { FontSize = 11.5, Foreground = Ui.Muted, TextWrapping = TextWrapping.Wrap };
    private readonly Image _image = new() { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _imageHost = new() { Background = Ui.Brush(4, 8, 16), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Canvas _roiCanvas = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), IsHitTestVisible = false };
    private readonly Rectangle _roiShape = new()
    {
        Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 250, 204, 21)), StrokeThickness = 2.5,
        Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(14, 250, 204, 21)), Visibility = Visibility.Collapsed
    };
    private readonly Border _roiTagBorder = new()
    {
        Background = Ui.Brush(8, 13, 24, 210), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1, 6, 2),
        Visibility = Visibility.Collapsed, IsHitTestVisible = false
    };
    private readonly TextBlock _roiTagText = new() { Text = "检测区域", FontSize = 11.5, Foreground = Ui.Light };
    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollMode = ScrollMode.Auto, VerticalScrollMode = ScrollMode.Auto, ZoomMode = ZoomMode.Disabled,
        HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        Background = Ui.Brush(4, 8, 16), Padding = new Thickness(0)
    };
    private readonly Button _zoomOutBtn = new() { Content = "－", FontSize = 13, MinWidth = 34, Padding = new Thickness(8, 4, 8, 4), CornerRadius = new CornerRadius(5) };
    private readonly Button _zoomInBtn = new() { Content = "＋", FontSize = 13, MinWidth = 34, Padding = new Thickness(8, 4, 8, 4), CornerRadius = new CornerRadius(5) };
    private readonly Button _zoomFitBtn = new() { Content = "适应窗口", FontSize = 12, Padding = new Thickness(10, 4, 10, 4), CornerRadius = new CornerRadius(5) };

    // 预警设置控件
    private readonly RadioButton _modeSmartBtn = new() { Content = "智能动作识别", GroupName = "pvMode", FontSize = 12, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioButton _modeEntryBtn = new() { Content = "人员进入识别", GroupName = "pvMode", FontSize = 12, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _modeDescText = new() { FontSize = 11.5, Foreground = Ui.Muted, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ToggleButton _roiToggle = new() { Content = "框选区域", FontSize = 12, Padding = new Thickness(10, 4, 10, 4), CornerRadius = new CornerRadius(5), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _clearRoiBtn = new() { Content = "清除区域", FontSize = 12, Padding = new Thickness(10, 4, 10, 4), CornerRadius = new CornerRadius(5), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _roiInfoText = new() { FontSize = 11.5, Foreground = Ui.Muted, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly CheckBox _soundChk = new() { Content = "提示音", FontSize = 12, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _notifyChk = new() { Content = "系统通知", FontSize = 12, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _alarmChk = new() { Content = "写入报警信息", FontSize = 12, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _moreBtn = new() { Content = "更多预警设置…", FontSize = 12, Padding = new Thickness(10, 4, 10, 4), CornerRadius = new CornerRadius(5), VerticalAlignment = VerticalAlignment.Center };

    public string TaskId => _task.Id;

    public LivePreviewWindow(LiveTask task, LivePreviewCallbacks callbacks)
    {
        _task = task.Clone();
        _cb = callbacks;
        _binder = new PreviewImageBinder(_image);

        Title = $"实时预览 · {_task.Name}";
        try { AppWindow.Resize(new SizeInt32(1120, 820)); CenterOnScreen(); } catch { }

        BuildUi();
        ApplyTheme();
        Activated += (_, _) => ApplyTheme();
        HookEvents();
        _subscribed = true;
        try { App.Instance.Store.LiveTasksChanged += OnStoreChanged; } catch { }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _timer.Tick += (_, _) => UpdateFrame();
        _layoutTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _layoutTimer.Tick += (_, _) => { _layoutTimer!.Stop(); UpdateImageLayout(); };

        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            _layoutTimer.Stop();
            if (_subscribed) { try { App.Instance.Store.LiveTasksChanged -= OnStoreChanged; } catch { } }
        };
        _timer.Start();
    }

    private void CenterOnScreen()
    {
        try
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var wa = area.WorkArea;
            var size = AppWindow.Size;
            int x = wa.X + Math.Max(0, (wa.Width - size.Width) / 2);
            int y = wa.Y + Math.Max(0, (wa.Height - size.Height) / 2);
            AppWindow.Move(new PointInt32(x, y));
        }
        catch { }
    }

    private static StackPanel HStack(double spacing = 6)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing, VerticalAlignment = VerticalAlignment.Center };
        return sp;
    }

    private void BuildUi()
    {
        var root = new Grid { Background = Ui.IsLightTheme ? Ui.Brush(241, 245, 249) : Ui.Brush(15, 23, 42) };
        _root = root;
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---- 顶部工具栏 ----
        var header = new Border { Background = Ui.SubtleFill, Padding = new Thickness(14, 10, 14, 10) };
        var headerPanel = new StackPanel { Spacing = 8 };

        // 第 1 行：标题 + 码流 + 置顶 + 缩放
        var row1 = HStack(8);
        _titleText.Text = $"实时预览 · {_task.Name}";
        row1.Children.Add(_titleText);
        row1.Children.Add(new Border { Width = 8 });
        row1.Children.Add(new TextBlock { Text = "码流", FontSize = 12, Foreground = Ui.Muted, VerticalAlignment = VerticalAlignment.Center });
        RebuildStreamItems(_task.Channel);
        _streamBox.SelectionChanged += StreamBox_SelectionChanged;
        row1.Children.Add(_streamBox);

        var right = HStack(6);
        right.HorizontalAlignment = HorizontalAlignment.Right;
        var isTop = false;
        try { isTop = AppWindow.Presenter is OverlappedPresenter op && op.IsAlwaysOnTop; } catch { }
        var topChk = new CheckBox { Content = "置顶", IsChecked = isTop, FontSize = 12, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(topChk, "窗口始终显示在其他窗口之上");
        topChk.Checked += (_, _) => SetTopMost(true);
        topChk.Unchecked += (_, _) => SetTopMost(false);
        right.Children.Add(topChk);
        right.Children.Add(new Border { Width = 4 });
        right.Children.Add(new TextBlock { Text = "缩放", FontSize = 12, Foreground = Ui.Muted, VerticalAlignment = VerticalAlignment.Center });
        _zoomOutBtn.Click += (_, _) => StepZoom(-1);
        _zoomInBtn.Click += (_, _) => StepZoom(+1);
        _zoomFitBtn.Click += (_, _) => SetZoom(1.0);
        ToolTipService.SetToolTip(_zoomOutBtn, "缩小画面");
        ToolTipService.SetToolTip(_zoomInBtn, "放大画面（也可双击画面在 100% 与 200% 间切换）");
        ToolTipService.SetToolTip(_zoomFitBtn, "恢复为适应窗口的横屏比例显示");
        right.Children.Add(_zoomOutBtn);
        right.Children.Add(_zoomText);
        right.Children.Add(_zoomInBtn);
        right.Children.Add(_zoomFitBtn);

        var topGrid = new Grid();
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(row1, 0);
        Grid.SetColumn(right, 1);
        topGrid.Children.Add(row1);
        topGrid.Children.Add(right);
        headerPanel.Children.Add(topGrid);

        // 第 2 行：预警模式 + 检测区域框选
        var row2 = HStack(6);
        row2.Children.Add(new TextBlock { Text = "预警模式", FontSize = 12, Foreground = Ui.Muted, VerticalAlignment = VerticalAlignment.Center });
        ToolTipService.SetToolTip(_modeSmartBtn, "智能动作识别：勾选翻越、打架、跌倒等危险动作，命中选中动作才预警（可在「更多预警设置」中勾选类别与警戒线）");
        ToolTipService.SetToolTip(_modeEntryBtn, "人员进入识别：只要有人进入检测区域就触发预警，不判定具体动作，稳定且误报少");
        _modeSmartBtn.Checked += ModeRadio_Checked;
        _modeEntryBtn.Checked += ModeRadio_Checked;
        row2.Children.Add(_modeSmartBtn);
        row2.Children.Add(_modeEntryBtn);
        row2.Children.Add(new Border { Width = 10 });
        row2.Children.Add(_modeDescText);
        headerPanel.Children.Add(row2);

        var row3 = HStack(6);
        row3.Children.Add(new TextBlock { Text = "检测区域", FontSize = 12, Foreground = Ui.Muted, VerticalAlignment = VerticalAlignment.Center });
        ToolTipService.SetToolTip(_roiToggle, "在画面上按住鼠标左键拖动框选检测区域；框选后只对区域内的人员进行识别与预警");
        ToolTipService.SetToolTip(_clearRoiBtn, "清除框选区域，恢复为检测整个画面");
        _roiToggle.Checked += (_, _) => { if (!_syncRoiToggle) BeginSelectRegion(); };
        _roiToggle.Unchecked += (_, _) => { if (!_syncRoiToggle) EndSelectRegion(false); };
        _clearRoiBtn.Click += (_, _) => ClearRegion();
        row3.Children.Add(_roiToggle);
        row3.Children.Add(_clearRoiBtn);
        row3.Children.Add(_roiInfoText);
        row3.Children.Add(new Border { Width = 12 });
        row3.Children.Add(new TextBlock { Text = "预警选项", FontSize = 12, Foreground = Ui.Muted, VerticalAlignment = VerticalAlignment.Center });
        _soundChk.Click += (_, _) => ApplyAlertOptions();
        _notifyChk.Click += (_, _) => ApplyAlertOptions();
        _alarmChk.Click += (_, _) => ApplyAlertOptions();
        ToolTipService.SetToolTip(_soundChk, "触发/提醒时播放系统提示音");
        ToolTipService.SetToolTip(_notifyChk, "触发/提醒时弹出系统通知气泡（受主窗口全局通知开关控制）");
        ToolTipService.SetToolTip(_alarmChk, "触发/提醒时同时写入「报警信息」板块，可统一筛选与标记已处理");
        row3.Children.Add(_soundChk);
        row3.Children.Add(_notifyChk);
        row3.Children.Add(_alarmChk);
        _moreBtn.Click += MoreBtn_Click;
        ToolTipService.SetToolTip(_moreBtn, "打开完整设置：预警模式、危险动作类别、灵敏度、滞留秒数、警戒线、提示音/通知/报警记录、截图/录像、冷却时间、遮挡/离线提醒等");
        row3.Children.Add(_moreBtn);
        var row3Scroll = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Auto, VerticalScrollMode = ScrollMode.Disabled, Content = row3 };
        headerPanel.Children.Add(row3Scroll);

        header.Child = headerPanel;
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        // ---- 中间画面区域（横屏比例，可滚动缩放；图片上叠加检测区域框与框选交互层） ----
        _image.DoubleTapped += (_, _) => ToggleZoom();
        ToolTipService.SetToolTip(_image, "双击放大 / 还原");
        _roiTagBorder.Child = _roiTagText;
        _roiCanvas.Children.Add(_roiShape);
        _roiCanvas.Children.Add(_roiTagBorder);
        // 使用 handledEventsToo 注册：即使外层 ScrollViewer 的滚动/手势逻辑把移动事件标记为已处理，框选仍能收到 PointerMoved
        _roiCanvas.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(RoiCanvas_PointerPressed), true);
        _roiCanvas.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(RoiCanvas_PointerMoved), true);
        _roiCanvas.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(RoiCanvas_PointerReleased), true);
        _roiCanvas.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(RoiCanvas_PointerCanceled), true);
        _roiCanvas.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(RoiCanvas_PointerCanceled), true);
        _imageHost.Children.Add(_image);
        _imageHost.Children.Add(_roiCanvas);
        _scroll.Content = _imageHost;
        Grid.SetRow(_scroll, 1);
        root.Children.Add(_scroll);

        // ---- 底部信息栏 ----
        var footer = new Border { Background = Ui.SubtleFill, Padding = new Thickness(14, 8, 14, 8) };
        var footPanel = new StackPanel { Spacing = 4 };
        _infoText.Text = "正在连接实时流…";
        footPanel.Children.Add(_infoText);
        footPanel.Children.Add(_hintText);
        footer.Child = footPanel;
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
        SyncOptionControls();
        UpdateZoomUi();
        UpdateHeader();
        UpdateHint();
    }

    /// <summary>应用与主窗口一致的主题（深色 / 浅色）到实时预览窗口及其原生标题栏 / 边框</summary>
    private void ApplyTheme()
    {
        try
        {
            bool light = Ui.IsLightTheme;
            if (_root != null)
            {
                _root.RequestedTheme = Ui.DialogTheme;
                _root.Background = light ? Ui.Brush(241, 245, 249) : Ui.Brush(15, 23, 42);
            }
            try
            {
                IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                int useDark = light ? 0 : 1;
                if (Native.NativeMethods.DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int)) != 0)
                    Native.NativeMethods.DwmSetWindowAttribute(hwnd, 19, ref useDark, sizeof(int));
                int border = light ? 0x00FDFAF8 : 0x0020120B;
                Native.NativeMethods.DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));
            }
            catch { }
            try
            {
                var tb = AppWindow.TitleBar;
                var transparent = Windows.UI.Color.FromArgb(0, 0, 0, 0);
                var fg = light ? Windows.UI.Color.FromArgb(255, 0x0F, 0x17, 0x2A) : Windows.UI.Color.FromArgb(255, 0xE2, 0xE8, 0xF0);
                var muted = light ? Windows.UI.Color.FromArgb(255, 0x64, 0x74, 0x8B) : Windows.UI.Color.FromArgb(255, 0x94, 0xA3, 0xB8);
                var bg = light ? Windows.UI.Color.FromArgb(255, 0xF8, 0xFA, 0xFD) : Windows.UI.Color.FromArgb(255, 0x0B, 0x12, 0x20);
                tb.BackgroundColor = bg;
                tb.ForegroundColor = fg;
                tb.InactiveBackgroundColor = bg;
                tb.InactiveForegroundColor = muted;
                tb.ButtonBackgroundColor = transparent;
                tb.ButtonInactiveBackgroundColor = transparent;
                tb.ButtonForegroundColor = fg;
                tb.ButtonInactiveForegroundColor = muted;
                tb.ButtonHoverBackgroundColor = light ? Windows.UI.Color.FromArgb(22, 0x0F, 0x17, 0x2A) : Windows.UI.Color.FromArgb(30, 255, 255, 255);
                tb.ButtonPressedBackgroundColor = light ? Windows.UI.Color.FromArgb(42, 0x0F, 0x17, 0x2A) : Windows.UI.Color.FromArgb(52, 255, 255, 255);
            }
            catch { }
        }
        catch { }
    }

    private void HookEvents()
    {
        // 布局更新（窗口大小变化时重新按横屏比例适配，合并到 40ms 防抖）
        _scroll.SizeChanged += (_, _) => ScheduleLayout();
    }

    private void SetTopMost(bool top)
    {
        try { if (AppWindow.Presenter is OverlappedPresenter op) op.IsAlwaysOnTop = top; } catch { }
    }

    // ---------------- 码流切换 ----------------

    private void RebuildStreamItems(string? channel)
    {
        _syncStream = true;
        try
        {
            string ch = (channel ?? "").Trim();
            if (ch.Length == 0) ch = "102";
            _streamBox.Items.Clear();
            var list = new List<(string label, string ch)>();
            if (ch != "101" && ch != "102") list.Add(($"自定义通道 {ch}", ch));
            list.Add(("子码流 102", "102"));
            list.Add(("主码流 101", "101"));
            int sel = 0;
            for (int i = 0; i < list.Count; i++)
            {
                _streamBox.Items.Add(new ComboBoxItem { Content = list[i].label, Tag = list[i].ch });
                if (list[i].ch == ch) sel = i;
            }
            _streamBox.SelectedIndex = sel;
        }
        finally { _syncStream = false; }
    }

    private void StreamBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncStream) return;
        if (_streamBox.SelectedItem is not ComboBoxItem ci || ci.Tag is not string ch) return;
        if (string.Equals(ch, _task.Channel, StringComparison.Ordinal)) return;
        LiveTask? updated = null;
        try { updated = _cb.SwitchStream(ch); } catch { }
        if (updated != null)
        {
            _task = updated.Clone();
            Title = $"实时预览 · {_task.Name}";
            UpdateHeader();
        }
    }

    // ---------------- 预警模式 / 预警选项 ----------------

    private void SyncOptionControls()
    {
        _syncOpts = true;
        try
        {
            bool enabled = _task.BehaviorEnabled;
            bool entry = BehaviorModes.IsIntrusion(_task.BehaviorMode);
            _modeEntryBtn.IsChecked = enabled && entry;
            _modeSmartBtn.IsChecked = enabled && !entry;
            _soundChk.IsChecked = _task.SoundEnabled;
            _notifyChk.IsChecked = _task.NotificationEnabled;
            _alarmChk.IsChecked = _task.AlarmRecordEnabled;
            _clearRoiBtn.IsEnabled = _task.HasRegion;
        }
        finally { _syncOpts = false; }
    }

    private void ModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncOpts) return;
        string mode = ReferenceEquals(sender, _modeEntryBtn) ? BehaviorModes.Intrusion : BehaviorModes.Smart;
        if (_task.BehaviorEnabled && BehaviorModes.Normalize(_task.BehaviorMode) == mode) return;
        LiveTask? updated = null;
        try { updated = _cb.SetMode(mode); } catch { }
        if (updated == null) { SyncOptionControls(); return; }
        _task = updated.Clone();
        SyncOptionControls();
        UpdateHeader();
        UpdateHint();
    }

    private void ApplyAlertOptions()
    {
        if (_syncOpts) return;
        bool sound = _soundChk.IsChecked == true, notify = _notifyChk.IsChecked == true, alarm = _alarmChk.IsChecked == true;
        if (sound == _task.SoundEnabled && notify == _task.NotificationEnabled && alarm == _task.AlarmRecordEnabled) return;
        LiveTask? updated = null;
        try { updated = _cb.SetAlertOptions(sound, notify, alarm); } catch { }
        if (updated != null) _task = updated.Clone();
        SyncOptionControls();
    }

    private async void MoreBtn_Click(object sender, RoutedEventArgs e)
    {
        LiveTask? updated = null;
        try { updated = await _cb.EditTask(); } catch { }
        if (updated != null)
        {
            _task = updated.Clone();
            Title = $"实时预览 · {_task.Name}";
            SyncOptionControls();
            UpdateHeader();
            UpdateHint();
        }
    }

    // ---------------- 检测区域框选 ----------------

    private void BeginSelectRegion()
    {
        _selectingRegion = true;
        _draggingRoi = false;
        _roiCanvas.IsHitTestVisible = true;
        _roiToggle.Content = "取消框选";
        UpdateHint();
        UpdateRoiOverlay();
    }

    private void EndSelectRegion(bool applyDraft)
    {
        _selectingRegion = false;
        _draggingRoi = false;
        _roiCanvas.IsHitTestVisible = false;
        _roiToggle.Content = "框选区域";
        _syncRoiToggle = true;
        try { _roiToggle.IsChecked = false; } catch { }
        finally { _syncRoiToggle = false; }
        UpdateHint();
        UpdateRoiOverlay();
    }

    private void ClearRegion()
    {
        if (!_task.HasRegion) return;
        LiveTask? updated = null;
        try { updated = _cb.SetRegion(0, 0, 0, 0); } catch { }
        if (updated != null) _task = updated.Clone();
        EndSelectRegion(false);
        SyncOptionControls();
        UpdateHeader();
        UpdateHint();
    }

    private void RoiCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_selectingRegion) return;
        var pt = e.GetCurrentPoint(_roiCanvas).Position;
        double nx = Math.Clamp(pt.X / Math.Max(1, _roiCanvas.ActualWidth), 0, 1);
        double ny = Math.Clamp(pt.Y / Math.Max(1, _roiCanvas.ActualHeight), 0, 1);
        _dragStartNorm = new Point(nx, ny);
        _draftRect = new Rect(nx, ny, 0, 0);
        _draggingRoi = true;
        try { _roiCanvas.CapturePointer(e.Pointer); } catch { }
        UpdateRoiOverlay();
        e.Handled = true;
    }

    private void RoiCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingRoi) return;
        var pt = e.GetCurrentPoint(_roiCanvas).Position;
        double nx = Math.Clamp(pt.X / Math.Max(1, _roiCanvas.ActualWidth), 0, 1);
        double ny = Math.Clamp(pt.Y / Math.Max(1, _roiCanvas.ActualHeight), 0, 1);
        _draftRect = new Rect(Math.Min(_dragStartNorm.X, nx), Math.Min(_dragStartNorm.Y, ny), Math.Abs(nx - _dragStartNorm.X), Math.Abs(ny - _dragStartNorm.Y));
        UpdateRoiOverlay();
        e.Handled = true;
    }

    private void RoiCanvas_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingRoi) return;
        _draggingRoi = false;
        try { _roiCanvas.ReleasePointerCapture(e.Pointer); } catch { }
        e.Handled = true;
        if (_draftRect.Width < 0.03 || _draftRect.Height < 0.03)
        {
            // 点击而非拖动：忽略本次框选，提示重新拖动
            _hintText.Text = "框选区域太小已忽略：请在画面上按住鼠标左键拖动出一个矩形区域后再松开。";
            UpdateRoiOverlay();
            return;
        }
        LiveTask? updated = null;
        try { updated = _cb.SetRegion(_draftRect.X, _draftRect.Y, _draftRect.Width, _draftRect.Height); } catch { }
        if (updated != null) _task = updated.Clone();
        EndSelectRegion(false);
        SyncOptionControls();
        UpdateHeader();
        UpdateHint();
    }

    private void RoiCanvas_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingRoi) return;
        _draggingRoi = false;
        UpdateRoiOverlay();
    }

    private void UpdateRoiOverlay()
    {
        if (_roiCanvas == null || _roiShape == null || _roiTagBorder == null) return;
        double cw = _image.Width, ch = _image.Height;
        if (cw < 2 || ch < 2) { _roiShape.Visibility = Visibility.Collapsed; _roiTagBorder.Visibility = Visibility.Collapsed; return; }

        bool draft = _selectingRegion && _draggingRoi;
        Rect? r = null;
        if (draft) r = _draftRect;
        else if (_task.HasRegion) r = new Rect(_task.RegionX, _task.RegionY, _task.RegionW, _task.RegionH);
        if (r == null)
        {
            _roiShape.Visibility = Visibility.Collapsed;
            _roiTagBorder.Visibility = Visibility.Collapsed;
            return;
        }
        var rect = r.Value;
        double x = rect.X * cw, y = rect.Y * ch, w = Math.Max(1, rect.Width * cw), h = Math.Max(1, rect.Height * ch);
        Canvas.SetLeft(_roiShape, x);
        Canvas.SetTop(_roiShape, y);
        _roiShape.Width = w;
        _roiShape.Height = h;
        if (draft)
        {
            _roiShape.StrokeDashArray = new DoubleCollection { 5, 3 };
            _roiTagText.Text = $"检测区域 {rect.X * 100:0}%,{rect.Y * 100:0}% · {rect.Width * 100:0}%×{rect.Height * 100:0}%";
        }
        else
        {
            _roiShape.StrokeDashArray = null;
            _roiTagText.Text = "检测区域（黄色框内生效）";
        }
        _roiShape.Visibility = Visibility.Visible;
        _roiTagBorder.Visibility = Visibility.Visible;
        _roiTagBorder.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double tw = _roiTagBorder.DesiredSize.Width;
        double tx = x + 4;
        if (tx + tw > cw - 2) tx = Math.Max(0, cw - tw - 2);
        double ty = y + 4;
        if (ty > ch - 26) ty = Math.Max(0, y - 28);
        Canvas.SetLeft(_roiTagBorder, tx);
        Canvas.SetTop(_roiTagBorder, ty);
    }

    private void UpdateHint()
    {
        if (_hintText == null) return;
        if (_selectingRegion)
            _hintText.Text = "框选检测区域：在画面上按住鼠标左键拖动框出需要检测的区域，松开鼠标完成；再次点击「取消框选」可退出。框选后只对该区域内的人员进行识别与预警。";
        else
            _hintText.Text = "提示：画面按摄像头横屏比例等比显示，可拖动窗口边缘或最大化，也可用右上角缩放按钮 / 双击画面放大；「框选区域」可在画面上直接框选检测区域（黄色框）；预警模式与预警选项即时生效。";
    }

    // ---------------- 标题 / 存储同步 ----------------

    private void UpdateHeader()
    {
        string ch = _task.Channel;
        string label = ch == "101" ? "主码流 101" : ch == "102" ? "子码流 102" : $"通道 {ch}";
        _titleText.Text = $"实时预览 · {_task.Name}（{_task.Ip}:{_task.RtspPort} · {label}）";
        if (!string.Equals((_streamBox.SelectedItem as ComboBoxItem)?.Tag as string, ch, StringComparison.Ordinal))
            RebuildStreamItems(ch);

        bool enabled = _task.BehaviorEnabled;
        bool entry = BehaviorModes.IsIntrusion(_task.BehaviorMode);
        if (!enabled)
            _modeDescText.Text = "当前仅普通人员检测 · 点击左侧模式可开启预警";
        else if (entry)
            _modeDescText.Text = _task.HasRegion ? "进入黄色检测区域即触发（不判定具体动作）" : "有人进入画面即触发（不判定具体动作）";
        else
            _modeDescText.Text = "动作：" + BehaviorUtil.Summary(_task.BehaviorFlags);
        string roi = _task.HasRegion
            ? $"区域：左 {_task.RegionX * 100:0}% 上 {_task.RegionY * 100:0}% · {_task.RegionW * 100:0}%×{_task.RegionH * 100:0}%（仅区域内生效）"
            : "区域：全画面（可点击「框选区域」在画面上框选）";
        _roiInfoText.Text = roi;
        if (!_syncOpts)
        {
            _syncOpts = true;
            try
            {
                _modeEntryBtn.IsChecked = enabled && entry;
                _modeSmartBtn.IsChecked = enabled && !entry;
                _soundChk.IsChecked = _task.SoundEnabled;
                _notifyChk.IsChecked = _task.NotificationEnabled;
                _alarmChk.IsChecked = _task.AlarmRecordEnabled;
                _clearRoiBtn.IsEnabled = _task.HasRegion;
            }
            finally { _syncOpts = false; }
        }
        UpdateRoiOverlay();
    }

    private void OnStoreChanged()
    {
        if (_closed) return;
        try
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_closed) return;
                var t = App.Instance?.Store?.FindLiveTask(_task.Id);
                if (t == null)
                {
                    // 任务已删除：关闭预览窗口
                    try { Close(); } catch { }
                    return;
                }
                bool chChanged = !string.Equals(t.Channel, _task.Channel, StringComparison.Ordinal);
                _task = t.Clone();
                if (chChanged) UpdateHeader();
                else UpdateHeader();
            });
        }
        catch { }
    }

    // ---------------- 布局与缩放 ----------------

    private void ScheduleLayout()
    {
        if (_layoutTimer == null) { UpdateImageLayout(); return; }
        try { _layoutTimer.Stop(); _layoutTimer.Start(); } catch { }
    }

    private void UpdateImageLayout()
    {
        if (_updatingLayout || _closed) return;
        _updatingLayout = true;
        try
        {
            double hostW = _scroll.ActualWidth, hostH = _scroll.ActualHeight;
            if (hostW < 20 || hostH < 20) return;
            // 以原始画面（默认 16:9 横屏）比例适配可用区域
            double fitW = Math.Min(hostW - 4, (hostH - 4) * _aspect);
            double fitH = fitW / _aspect;
            if (fitW < 16 || fitH < 16) return;
            double w = Math.Max(16, Math.Floor(fitW * _zoom));
            double h = Math.Max(9, Math.Floor(fitH * _zoom));
            _image.Width = w;
            _image.Height = h;
            _roiCanvas.Width = w;
            _roiCanvas.Height = h;
            UpdateRoiOverlay();
        }
        finally { _updatingLayout = false; }
    }

    private void SetZoom(double z)
    {
        _zoom = Math.Clamp(z, 1.0, ZoomSteps[^1]);
        UpdateZoomUi();
        UpdateImageLayout();
    }

    private void StepZoom(int dir)
    {
        if (dir > 0)
        {
            foreach (var s in ZoomSteps)
            {
                if (s > _zoom + 0.001) { SetZoom(s); return; }
            }
        }
        else
        {
            for (int i = ZoomSteps.Length - 1; i >= 0; i--)
            {
                if (ZoomSteps[i] < _zoom - 0.001) { SetZoom(ZoomSteps[i]); return; }
            }
        }
    }

    private void ToggleZoom() => SetZoom(_zoom > 1.001 ? 1.0 : 2.0);

    private void UpdateZoomUi()
    {
        bool fit = _zoom <= 1.001;
        _zoomText.Text = fit ? "适应 100%" : $"{Math.Round(_zoom * 100):0}%";
        _zoomFitBtn.IsEnabled = !fit;
        _zoomOutBtn.IsEnabled = !fit;
        _zoomInBtn.IsEnabled = _zoom < ZoomSteps[^1] - 0.001;
    }

    private void UpdateFrame()
    {
        if (_closed) return;
        var app = App.Instance;
        if (app?.LiveEngine == null) return;
        try
        {
            var pf = app.LiveEngine.LatestPreviewOf(_task.Id);
            if (pf != null && pf.Bgra.Length > 0)
            {
                // 双缓冲显示：新帧写入后台位图后再切换显示，避免正在显示的位图被改写造成花屏 / 撕裂
                bool sizeChanged = pf.Width != _frameW || pf.Height != _frameH;
                if (sizeChanged)
                {
                    _frameW = pf.Width; _frameH = pf.Height;
                    _aspect = (double)pf.Width / Math.Max(1, pf.Height);
                }
                _binder.Update(pf);
                if (sizeChanged) UpdateImageLayout();
            }
            var st = app.LiveEngine.StateOf(_task.Id);
            string status = st == null ? "已停止" : (st == EngineState.Paused ? "已暂停" : "实时检测中");
            string ts = app.LiveEngine.TimeSourceOf(_task.Id);
            string srcInfo = ts == "NT" ? "NT（网络/设备时间）" : "LT（电脑时间）";
            string boxes = pf != null && pf.Boxes.Count > 0 ? $" · 检测到 {pf.Boxes.Count} 人/目标" : "";
            string detail = app.LiveEngine.StatusOf(_task.Id);
            string extra = string.IsNullOrEmpty(detail) ? "" : $" · {detail}";
            string modeText = _task.BehaviorEnabled
                ? (BehaviorModes.IsIntrusion(_task.BehaviorMode) ? "人员进入识别" : "智能动作识别")
                : "普通人员检测";
            _infoText.Text = $"{_task.Name}  ·  {status}  ·  {modeText}  ·  时间源 {srcInfo}{boxes}{extra}";
        }
        catch { }
    }
}
