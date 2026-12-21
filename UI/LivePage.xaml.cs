using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Guanlan.Models;
using Guanlan.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Guanlan.UI;

public sealed partial class LivePage : Page
{
    private bool _subscribed;
    private string _shownNotice = "";
    private readonly Dictionary<string, PreviewImageBinder> _previewBinders = new();
    private readonly Dictionary<string, TextBlock> _previewLabels = new();
    private readonly Dictionary<string, LivePreviewWindow> _previewWindows = new();
    private DispatcherTimer? _timer;
    private DateTime _lastRefresh = DateTime.MinValue;
    private bool _refreshQueued;
    private string _lastSignature = "";
    private readonly HashSet<string> _selectedIds = new();
    private bool _syncSelect;

    public LivePage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        NoticeBar.Closed += (_, _) =>
        {
            _shownNotice = "";
            App.Instance?.ShowNotice("");
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed && App.Instance != null)
        {
            _subscribed = true;
            var app = App.Instance;
            app.EngineStateUiChanged += OnExternalChange;
            app.NoticeChanged += OnExternalChange;
            app.SettingsUiChanged += OnExternalChange;
            app.Store.LiveTasksChanged += OnExternalChange;
            app.Store.LiveHistoryChanged += OnExternalChange;
        }
        if (_timer == null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _timer.Tick += (_, _) => UpdateLivePreviews();
        }
        _timer.Start();
        RefreshAll();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _timer?.Stop();
        if (!_subscribed) return;
        _subscribed = false;
        var app = App.Instance;
        if (app == null) return;
        app.EngineStateUiChanged -= OnExternalChange;
        app.NoticeChanged -= OnExternalChange;
        app.SettingsUiChanged -= OnExternalChange;
        app.Store.LiveTasksChanged -= OnExternalChange;
        app.Store.LiveHistoryChanged -= OnExternalChange;
    }

    private void OnExternalChange()
    {
        // 合并短时间内的多次状态变化（批量启动/停止/触发时避免重复重建卡片列表）
        if (_refreshQueued) return;
        var now = DateTime.Now;
        int wait = (int)Math.Max(0, 160 - (now - _lastRefresh).TotalMilliseconds);
        _refreshQueued = true;
        _ = System.Threading.Tasks.Task.Delay(wait).ContinueWith(_ => DispatcherQueue.TryEnqueue(() =>
        {
            _refreshQueued = false;
            _lastRefresh = DateTime.Now;
            RefreshAll();
        }));
    }

    private string ComputeSignature(List<LiveTask> tasks)
    {
        var app = App.Instance;
        var engine = app.LiveEngine;
        var sb = new System.Text.StringBuilder();
        foreach (var t in tasks)
        {
            var st = engine.StateOf(t.Id);
            var latest = app.Store.LatestLiveEventForTask(t.Id);
            sb.Append(t.Id).Append('|').Append(t.Name).Append('|').Append(t.Ip).Append(':').Append(t.RtspPort).Append('|').Append(t.Channel)
              .Append('|').Append(t.UserName).Append('|').Append(t.UseTcp ? 1 : 0).Append('|').Append(t.DescribeDetection())
              .Append('|').Append(t.RecordScreenshots ? 1 : 0).Append(t.RecordVideo ? 1 : 0).Append('|').Append(t.VideoSeconds).Append('|').Append(t.CooldownSeconds)
              .Append('|').Append(t.SoundEnabled ? 1 : 0).Append(t.NotificationEnabled ? 1 : 0).Append(t.OcclusionCheckEnabled ? 1 : 0).Append('|').Append(t.OcclusionThresholdSeconds)
              .Append('|').Append(t.BehaviorSensitivity).Append('|').Append(t.GuardLinePercent).Append('|').Append(t.Note)
              .Append('|').Append(BehaviorModes.Normalize(t.BehaviorMode)).Append('|').Append(t.BehaviorEnabled ? 1 : 0).Append('|').Append(t.DetectPerson ? 1 : 0)
              .Append('|').Append(t.RegionEnabled ? 1 : 0).Append(',').Append(t.RegionX.ToString("0.####")).Append(',').Append(t.RegionY.ToString("0.####")).Append(',').Append(t.RegionW.ToString("0.####")).Append(',').Append(t.RegionH.ToString("0.####"))
              .Append('|').Append(t.AlarmRecordEnabled ? 1 : 0)
              .Append('|').Append(st?.ToString() ?? "-").Append('|').Append(engine.TimeSourceOf(t.Id)).Append('|').Append(engine.TriggerCountOf(t.Id))
              .Append('|').Append(latest?.Id ?? "").Append('|').Append(app.Store.CountLiveEventsForTask(t.Id)).Append('\n');
        }
        return sb.ToString();
    }

    private void RefreshAll()
    {
        if (App.Instance?.Store == null || App.Instance.LiveEngine == null) return;
        var app = App.Instance;
        if (app.LastNotice != _shownNotice)
        {
            _shownNotice = app.LastNotice;
            if (!string.IsNullOrEmpty(_shownNotice))
            {
                NoticeBar.Message = _shownNotice;
                NoticeBar.IsOpen = true;
            }
        }
        var tasks = app.Store.SnapshotLiveTasks();
        var sig = ComputeSignature(tasks);
        if (sig != _lastSignature)
        {
            _lastSignature = sig;
            Rebuild();
        }
        else
        {
            UpdateToolbarState();
            UpdateLivePreviews();
        }
    }

    private static TextBlock Txt(string text, double size, Brush fg, bool bold = false, bool wrap = false) => new()
    {
        Text = text, FontSize = size, Foreground = fg,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis
    };

    private void Rebuild()
    {
        var app = App.Instance;
        var tasks = app.Store.SnapshotLiveTasks();
        _selectedIds.RemoveWhere(id => tasks.All(t => t.Id != id));
        _previewBinders.Clear();
        _previewLabels.Clear();
        LiveList.Children.Clear();
        EmptyState.Visibility = tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LiveList.Visibility = tasks.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var task in tasks)
            LiveList.Children.Add(BuildCard(task));
        UpdateToolbarState();
        UpdateLivePreviews();
    }

    private void UpdateToolbarState()
    {
        var app = App.Instance;
        if (app?.Store == null) return;
        var tasks = app.Store.SnapshotLiveTasks();
        var engine = app.LiveEngine;
        int selected = _selectedIds.Count;
        bool anyToStart = false, anyRunning = false, anyPaused = false, anyActive = false;
        int running = 0;
        foreach (var t in tasks)
        {
            bool sel = _selectedIds.Contains(t.Id);
            var st = engine.StateOf(t.Id);
            if (st.HasValue) { running++; anyActive |= sel; }
            if (sel)
            {
                if (st == null) anyToStart = true;
                if (st == EngineState.Running) anyRunning = true;
                if (st == EngineState.Paused) anyPaused = true;
            }
        }
        SelectedCountText.Text = $"已选 {selected} 个";
        BatchStartBtn.IsEnabled = anyToStart;
        BatchStopBtn.IsEnabled = anyActive;
        BatchPauseBtn.IsEnabled = anyRunning;
        BatchResumeBtn.IsEnabled = anyPaused;
        BatchDeleteBtn.IsEnabled = selected > 0;
        RunningSummaryText.Text = $"运行中 {running} 个 / 共 {tasks.Count} 个任务";
        _syncSelect = true;
        try
        {
            SelectAllCheck.IsChecked = tasks.Count > 0 && selected >= tasks.Count ? true : (selected == 0 ? false : null);
        }
        finally { _syncSelect = false; }
    }

    private void ToggleSelect(string taskId, bool selected)
    {
        if (selected) _selectedIds.Add(taskId); else _selectedIds.Remove(taskId);
        UpdateToolbarState();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (_syncSelect) return;
        var tasks = App.Instance.Store.SnapshotLiveTasks();
        bool selectAll = SelectAllCheck.IsChecked == true;
        _selectedIds.Clear();
        if (selectAll) foreach (var t in tasks) _selectedIds.Add(t.Id);
        Rebuild();
    }

    private List<LiveTask> SelectedTasks() =>
        App.Instance.Store.SnapshotLiveTasks().Where(t => _selectedIds.Contains(t.Id)).ToList();

    private void BatchStart_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance;
        var targets = SelectedTasks().Where(t => !app.LiveEngine.StateOf(t.Id).HasValue).ToList();
        if (targets.Count == 0) { app.ShowNotice("所选任务均已在运行，无需重复开始。"); return; }
        int ok = 0;
        foreach (var t in targets) { try { if (app.LiveEngine.Start(t)) ok++; } catch { } }
        app.ShowNotice($"已批量启动 {ok} 个实时检测任务（正在后台连接摄像头；联网成功使用 NT 网络/设备时间，否则使用 LT 电脑时间）。");
    }

    private void BatchStop_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance;
        var targets = SelectedTasks().Where(t => app.LiveEngine.StateOf(t.Id).HasValue).ToList();
        if (targets.Count == 0) { app.ShowNotice("所选任务当前都没有在运行。"); return; }
        foreach (var t in targets) { try { app.LiveEngine.Stop(t.Id); } catch { } }
        app.ShowNotice($"已批量停止 {targets.Count} 个实时检测任务（后台释放连接，界面不会卡顿）。");
    }

    private void BatchPause_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance;
        var targets = SelectedTasks().Where(t => app.LiveEngine.StateOf(t.Id) == EngineState.Running).ToList();
        if (targets.Count == 0) { app.ShowNotice("所选任务中没有正在运行的任务可暂停。"); return; }
        foreach (var t in targets) { try { app.LiveEngine.Pause(t.Id); } catch { } }
        app.ShowNotice($"已暂停所选 {targets.Count} 个正在运行的实时检测任务。");
    }

    private void BatchResume_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance;
        var targets = SelectedTasks().Where(t => app.LiveEngine.StateOf(t.Id) == EngineState.Paused).ToList();
        if (targets.Count == 0) { app.ShowNotice("所选任务中没有已暂停的任务可继续。"); return; }
        foreach (var t in targets) { try { app.LiveEngine.Resume(t.Id); } catch { } }
        app.ShowNotice($"已继续所选 {targets.Count} 个已暂停的实时检测任务。");
    }

    private async void BatchDelete_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance;
        var targets = SelectedTasks();
        if (targets.Count == 0) { app.ShowNotice("请先勾选要删除的实时检测任务（可点击「全选」）。"); return; }
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"批量删除所选 {targets.Count} 个实时检测任务？",
            Content = new TextBlock
            {
                Text = "可同时删除这些任务的实时检测截图、录像、历史记录与相关报警，也可以只删除任务、保留已保存的文件。正在运行的任务会先被停止。",
                TextWrapping = TextWrapping.Wrap, Foreground = Ui.Soft
            },
            PrimaryButtonText = "删除任务和文件",
            SecondaryButtonText = "仅删除任务",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        var res = await dialog.ShowThemedAsync();
        if (res == ContentDialogResult.None) return;
        bool removeFiles = res == ContentDialogResult.Primary;
        foreach (var t in targets)
        {
            try { if (app.LiveEngine.StateOf(t.Id).HasValue) app.LiveEngine.Stop(t.Id); } catch { }
            try { app.Store.DeleteLiveTask(t.Id, removeFiles); } catch { }
            _selectedIds.Remove(t.Id);
        }
        app.ShowNotice(removeFiles
            ? $"已批量删除所选 {targets.Count} 个实时检测任务及其截图、录像、历史记录与相关报警。"
            : $"已批量删除所选 {targets.Count} 个实时检测任务，已保存的文件仍保留在程序目录中。");
        Rebuild();
    }

    private Border BuildCard(LiveTask task)
    {
        var app = App.Instance;
        var engine = app.LiveEngine;
        var stateOpt = engine.StateOf(task.Id);
        bool active = stateOpt.HasValue;
        var state = stateOpt ?? EngineState.Stopped;
        var latest = app.Store.LatestLiveEventForTask(task.Id);
        int eventCount = app.Store.CountLiveEventsForTask(task.Id);

        var card = new Border { Style = (Style)Application.Current.Resources["CardBorderStyle"], Padding = new Thickness(14) };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(184) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 实时预览缩略图（16:9 横屏，运行中显示实时画面，停止时显示占位）
        var previewBtn = new Button
        {
            Padding = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0), Width = 176, Height = 99, VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var previewGrid = new Grid { Width = 176, Height = 99, Background = Ui.Brush(8, 13, 24), CornerRadius = new CornerRadius(6) };
        if (active)
        {
            var img = new Image { Width = 176, Height = 99, Stretch = Stretch.Uniform };
            previewGrid.Children.Add(img);
            _previewBinders[task.Id] = new PreviewImageBinder(img);
            var badge = new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom, Background = Ui.Brush(8, 13, 24, 190),
                CornerRadius = new CornerRadius(0, 0, 6, 6), Padding = new Thickness(6, 2, 6, 3)
            };
            var lbl = new TextBlock
            {
                Text = state == EngineState.Paused ? "已暂停" : "实时画面",
                FontSize = 10.5, Foreground = Ui.Soft, TextTrimming = TextTrimming.CharacterEllipsis
            };
            badge.Child = lbl;
            previewGrid.Children.Add(badge);
            _previewLabels[task.Id] = lbl;
        }
        else
        {
            var ph = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 4 };
            ph.Children.Add(new FontIcon { Glyph = "\uE722", FontSize = 22, Foreground = Ui.GrayDot, HorizontalAlignment = HorizontalAlignment.Center });
            ph.Children.Add(new TextBlock { Text = "点击「开始」查看实时画面", FontSize = 10.5, Foreground = Ui.GrayDot, HorizontalAlignment = HorizontalAlignment.Center });
            previewGrid.Children.Add(ph);
        }
        previewBtn.Content = previewGrid;
        ToolTipService.SetToolTip(previewBtn, active ? "点击打开大画面实时预览" : "任务未运行");
        previewBtn.Click += async (_, _) =>
        {
            if (IsActive(task)) await ShowLivePreviewAsync(task);
        };
        Grid.SetColumn(previewBtn, 0);
        grid.Children.Add(previewBtn);

        var info = new StackPanel { Spacing = 5, Margin = new Thickness(14, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var selectBox = new CheckBox
        {
            IsChecked = _selectedIds.Contains(task.Id),
            MinWidth = 0, Width = 30, Padding = new Thickness(0), Margin = new Thickness(0, 0, -4, 0),
            VerticalAlignment = VerticalAlignment.Center, Tag = task.Id
        };
        ToolTipService.SetToolTip(selectBox, "勾选后可使用上方批量管理按钮");
        selectBox.Checked += (_, _) => ToggleSelect(task.Id, true);
        selectBox.Unchecked += (_, _) => ToggleSelect(task.Id, false);
        titleRow.Children.Add(selectBox);
        titleRow.Children.Add(Txt(task.Name, 17, Ui.Light, true));
        var chip = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 2, 8, 3), VerticalAlignment = VerticalAlignment.Center };
        var chipText = new TextBlock { FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        if (active && state == EngineState.Running)
        {
            chip.Background = Ui.Brush(74, 222, 128, 36); chipText.Text = "实时检测中"; chipText.Foreground = Ui.Good;
        }
        else if (active && state == EngineState.Paused)
        {
            chip.Background = Ui.Brush(251, 191, 36, 36); chipText.Text = "已暂停"; chipText.Foreground = Ui.Warn;
        }
        else
        {
            chip.Background = Ui.SubtleFill; chipText.Text = "空闲"; chipText.Foreground = Ui.Muted;
        }
        chip.Child = chipText;
        titleRow.Children.Add(chip);
        if (active)
        {
            var ts = engine.TimeSourceOf(task.Id);
            var srcChip = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 2, 8, 3), VerticalAlignment = VerticalAlignment.Center, Background = Ui.SubtleFill };
            srcChip.Child = new TextBlock { Text = ts == "NT" ? "时间源 NT（网络/设备时间）" : "时间源 LT（电脑时间）", FontSize = 10.5, Foreground = Ui.Muted };
            titleRow.Children.Add(srcChip);
        }
        info.Children.Add(titleRow);
        var netRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        netRow.Children.Add(Txt($"IP {task.Ip}:{task.RtspPort}", 12.5, Ui.Soft));
        var streamBox = BuildStreamSelector(task, ch => SwitchStream(task, ch));
        ToolTipService.SetToolTip(streamBox, "切换主码流（101，高清）与子码流（102，流畅）；运行中切换会自动按新码流重新连接");
        netRow.Children.Add(streamBox);
        netRow.Children.Add(Txt($"· {task.UserName} · {(task.UseTcp ? "TCP" : "UDP")}", 12.5, Ui.Soft));
        info.Children.Add(netRow);
        string modeText;
        if (task.BehaviorEnabled)
        {
            modeText = BehaviorModes.IsIntrusion(task.BehaviorMode)
                ? $"人员进入识别（灵敏度 {Math.Clamp(task.BehaviorSensitivity, 0, 100)}，进入区域即触发）"
                : $"智能动作识别（灵敏度 {Math.Clamp(task.BehaviorSensitivity, 0, 100)}，{BehaviorUtil.Summary(task.BehaviorFlags)}，警戒线 {Math.Clamp(task.GuardLinePercent, 5, 95)}%）";
        }
        else modeText = task.DetectPerson ? $"普通人员检测（灵敏度 {Math.Clamp(task.Sensitivity, 0, 100)}）" : "未启用检测";
        var warnLine = Txt($"预警：{modeText}", 12.5, Ui.Soft);
        ToolTipService.SetToolTip(warnLine, "在实时预览窗口中可切换预警模式、框选检测区域与设置预警选项（提示音 / 系统通知 / 写入报警信息 / 更多预警设置）");
        info.Children.Add(warnLine);
        info.Children.Add(Txt($"检测区域：{task.DescribeRegion()}" + (task.HasRegion ? "（只对框选区域内生效）" : "（可在实时预览中点击「框选区域」圈定）"), 12, Ui.Muted));
        info.Children.Add(Txt($"记录：{(task.RecordScreenshots ? "截图" : "")}{(task.RecordScreenshots && task.RecordVideo ? " + " : "")}{(task.RecordVideo ? task.VideoSeconds + " 秒短视频" : "")}  ·  冷却 {task.CooldownSeconds}s  ·  水印 NT/LT", 12, Ui.Muted));
        string latestText = latest != null ? $"最近触发 {latest.Time:MM-dd HH:mm:ss}（{latest.Reason}）" : "尚未触发";
        info.Children.Add(Txt($"提醒：提示音{(task.SoundEnabled ? "开" : "关")}  ·  通知{(task.NotificationEnabled ? "开" : "关")}  ·  报警记录{(task.AlarmRecordEnabled ? "开" : "关")}  ·  遮挡/离线提醒{(task.OcclusionCheckEnabled ? $"开({Math.Max(3, task.OcclusionThresholdSeconds)}s)" : "关")}  ·  {latestText}  ·  共 {eventCount} 条记录", 12, Ui.Muted));
        if (active)
        {
            var status = engine.StatusOf(task.Id);
            var cd = engine.CooldownOf(task.Id);
            string st = string.IsNullOrEmpty(status) ? (cd.TotalSeconds > 0.2 ? $"冷却中 {Math.Ceiling(cd.TotalSeconds):0}s" : "实时流已连接/连接中") : status;
            info.Children.Add(Txt($"状态：{st}", 12, Ui.Muted));
        }
        if (!string.IsNullOrWhiteSpace(task.Note))
            info.Children.Add(Txt($"备注：{task.Note}", 12, Ui.Muted));
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var actions = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        Button MakeBtn(string text, bool accent = false)
        {
            var b = new Button { Content = text, FontSize = 12, Padding = new Thickness(11, 6, 11, 6), MinWidth = 68, CornerRadius = new CornerRadius(5) };
            if (accent) b.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            return b;
        }
        var row1 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        var startStopBtn = MakeBtn(active ? "停止" : "开始", !active);
        startStopBtn.Click += (_, _) =>
        {
            if (IsActive(task)) app.LiveEngine.Stop(task.Id);
            else
            {
                if (app.LiveEngine.Start(task))
                    app.ShowNotice($"实时检测任务「{task.Name}」已启动：正在连接 {task.Ip}:{task.RtspPort}（通道 {task.Channel}），联网成功使用网络/设备时间 NT，否则使用电脑时间 LT。");
            }
        };
        row1.Children.Add(startStopBtn);

        bool paused = active && state == EngineState.Paused;
        var pauseBtn = MakeBtn(paused ? "继续" : "暂停");
        pauseBtn.IsEnabled = active;
        pauseBtn.Click += (_, _) =>
        {
            if (app.LiveEngine.StateOf(task.Id) == EngineState.Paused) app.LiveEngine.Resume(task.Id);
            else app.LiveEngine.Pause(task.Id);
        };
        row1.Children.Add(pauseBtn);

        var previewButton = MakeBtn("实时预览");
        previewButton.IsEnabled = active;
        previewButton.Click += async (_, _) =>
        {
            if (IsActive(task)) await ShowLivePreviewAsync(task);
            else app.ShowNotice("请先点击「开始」启动实时检测任务，再打开实时预览。");
        };
        row1.Children.Add(previewButton);
        actions.Children.Add(row1);

        var row2 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        var editBtn = MakeBtn("编辑");
        editBtn.Click += async (_, _) => await EditTaskAsync(task);
        row2.Children.Add(editBtn);

        var histBtn = MakeBtn("历史");
        histBtn.Click += (_, _) =>
        {
            app.PendingHistoryKind = "live";
            app.PendingLiveHistoryFilter = task.Id;
            app.MainWindow.NavigateTo("history");
        };
        row2.Children.Add(histBtn);

        var folderBtn = MakeBtn("打开文件夹");
        folderBtn.Click += (_, _) =>
        {
            string dir = AppPaths.LiveShotFolder(task.Name);
            Directory.CreateDirectory(dir);
            Directory.CreateDirectory(AppPaths.LiveVideoFolder(task.Name));
            Ui.OpenInExplorer(dir);
        };
        row2.Children.Add(folderBtn);

        var deleteBtn = MakeBtn("删除");
        deleteBtn.Foreground = Ui.Bad;
        deleteBtn.Click += async (_, _) => await DeleteTaskAsync(task);
        row2.Children.Add(deleteBtn);
        actions.Children.Add(row2);

        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);
        card.Child = grid;
        return card;
    }

    private bool IsActive(LiveTask task) => App.Instance.LiveEngine.StateOf(task.Id).HasValue;

    private void UpdateLivePreviews()
    {
        var engine = App.Instance?.LiveEngine;
        if (engine == null) return;
        foreach (var kv in _previewBinders)
        {
            try
            {
                var pf = engine.LatestPreviewOf(kv.Key);
                if (pf == null || pf.Bgra.Length == 0) continue;
                // 双缓冲写入：未更新的帧直接跳过；新帧写入后台位图后再切换显示，避免花屏/撕裂
                kv.Value.Update(pf);
                var boxes = pf.Boxes.Count > 0 ? $" · 检测到 {pf.Boxes.Count} 人/目标" : "";
                if (_previewLabels.TryGetValue(kv.Key, out var lbl))
                    lbl.Text = $"{engine.TimeSourceOf(kv.Key)} {DateTime.Now:HH:mm:ss}{boxes}";
            }
            catch { }
        }
    }

    private static ComboBox BuildStreamSelector(LiveTask task, Action<string> onChanged)
    {
        var box = new ComboBox
        {
            FontSize = 11.5, MinHeight = 26, Padding = new Thickness(6, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 0, Width = 108, CornerRadius = new CornerRadius(4)
        };
        string ch = (task.Channel ?? "").Trim();
        if (ch.Length == 0) ch = "102";
        int sel = 0;
        if (ch != "101" && ch != "102")
        {
            box.Items.Add(new ComboBoxItem { Content = $"通道 {ch}", Tag = ch });
        }
        box.Items.Add(new ComboBoxItem { Content = "子码流 102", Tag = "102" });
        box.Items.Add(new ComboBoxItem { Content = "主码流 101", Tag = "101" });
        for (int i = 0; i < box.Items.Count; i++)
        {
            if ((box.Items[i] as ComboBoxItem)?.Tag as string == ch) { sel = i; break; }
        }
        box.SelectedIndex = sel;
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is ComboBoxItem ci && ci.Tag is string c && c != ch) onChanged(c);
        };
        return box;
    }

    /// <summary>对指定任务应用配置修改：保存到本地存储；需要时按新配置重新连接实时流（保留暂停状态）。返回更新后的任务。</summary>
    private LiveTask? ApplyLiveTaskChange(string taskId, Action<LiveTask> mutate, bool reconnect, string notice)
    {
        var app = App.Instance;
        if (app?.Store == null || app.LiveEngine == null) return null;
        var cur = app.Store.FindLiveTask(taskId);
        if (cur == null) return null;
        var updated = cur.Clone();
        mutate(updated);
        var prevState = app.LiveEngine.StateOf(taskId);
        app.Store.AddOrUpdateLiveTask(updated);
        if (reconnect && prevState.HasValue)
        {
            app.LiveEngine.Start(updated);
            if (prevState == EngineState.Paused) app.LiveEngine.Pause(updated.Id);
        }
        if (!string.IsNullOrEmpty(notice)) app.ShowNotice(notice);
        return updated;
    }

    /// <summary>切换任务码流（主码流 101 / 子码流 102）：保存到任务；若任务正在运行则按新码流重新连接（保留暂停状态）。</summary>
    private LiveTask SwitchStream(LiveTask task, string channel)
    {
        var app = App.Instance;
        string ch = (channel ?? "").Trim();
        string label = ch == "101" ? "主码流 101（高清）" : ch == "102" ? "子码流 102（流畅）" : $"通道 {ch}";
        bool active = app.LiveEngine.StateOf(task.Id).HasValue;
        var updated = ApplyLiveTaskChange(task.Id, t => t.Channel = ch, true,
            active ? $"任务「{task.Name}」已切换到{label}，正在按新码流重新连接实时流…" : $"任务「{task.Name}」已切换到{label}，下次开始时生效。");
        return updated ?? task;
    }

    /// <summary>切换预警模式：smart=智能动作识别（判定所选危险动作）；intrusion=人员进入识别（有人进入检测区域即触发）。</summary>
    private LiveTask? SetMode(string taskId, string mode)
    {
        string norm = BehaviorModes.Normalize(mode);
        string label = norm == BehaviorModes.Intrusion ? "人员进入识别" : "智能动作识别";
        string desc = norm == BehaviorModes.Intrusion
            ? "只要有人进入检测区域（黄色框）即触发预警，不判定具体动作，误报更少。"
            : "按已勾选的危险动作判定触发，可在「更多预警设置…」中调整动作类别、灵敏度、滞留秒数与警戒线。";
        return ApplyLiveTaskChange(taskId, t =>
        {
            t.BehaviorEnabled = true;
            t.BehaviorMode = norm;
            if (norm == BehaviorModes.Smart && (t.BehaviorFlags & (int)BehaviorFlags.All) == 0) t.BehaviorFlags = (int)BehaviorFlags.All;
        }, true, $"预警模式已切换为「{label}」：{desc}" + "正在按新配置重新连接实时流…");
    }

    /// <summary>设置实时检测的框选检测区域（归一化坐标 0..1）；w/h ≤ 0 表示清除区域（检测全画面）。</summary>
    private LiveTask? SetRegion(string taskId, double x, double y, double w, double h)
    {
        var app = App.Instance;
        bool active = app.LiveEngine.StateOf(taskId).HasValue;
        if (w <= 0 || h <= 0)
        {
            return ApplyLiveTaskChange(taskId, t => { t.RegionEnabled = false; t.RegionX = t.RegionY = t.RegionW = t.RegionH = 0; }, true,
                "已清除检测区域，恢复为检测整个画面" + (active ? "，正在重新连接实时流…" : "。"));
        }
        x = Math.Clamp(x, 0, 1); y = Math.Clamp(y, 0, 1);
        w = Math.Clamp(w, 0.02, 1 - x); h = Math.Clamp(h, 0.02, 1 - y);
        if (w < 0.02 || h < 0.02) return null;
        return ApplyLiveTaskChange(taskId, t => { t.RegionEnabled = true; t.RegionX = x; t.RegionY = y; t.RegionW = w; t.RegionH = h; }, true,
            $"已框选检测区域（左 {x * 100:0}% 上 {y * 100:0}% · {w * 100:0}%×{h * 100:0}%）：只对黄色框内的人员进行识别与预警" + (active ? "，正在重新连接实时流…" : "。"));
    }

    /// <summary>预览窗口快速切换预警选项（提示音 / 系统通知 / 写入报警信息）。</summary>
    private LiveTask? SetAlertOptions(string taskId, bool sound, bool notify, bool alarmRecord)
    {
        var app = App.Instance;
        bool active = app.LiveEngine.StateOf(taskId).HasValue;
        return ApplyLiveTaskChange(taskId, t => { t.SoundEnabled = sound; t.NotificationEnabled = notify; t.AlarmRecordEnabled = alarmRecord; }, false, "");
    }

    /// <summary>从预览窗口打开完整任务编辑对话框（预警模式、动作类别、灵敏度、警戒线、提示音、通知、截图、录像、冷却、遮挡提醒等）。</summary>
    private async System.Threading.Tasks.Task<LiveTask?> EditTaskFromPreviewAsync(string taskId)
    {
        var app = App.Instance;
        var cur = app.Store.FindLiveTask(taskId);
        if (cur == null) return null;
        var dialog = new LiveTaskEditorDialog(cur.Clone()) { XamlRoot = XamlRoot };
        try { app.MainWindow?.Activate(); } catch { }
        if (await dialog.ShowThemedAsync() != ContentDialogResult.Primary || dialog.ResultTask == null) return null;
        var updated = dialog.ResultTask;
        bool wasActive = app.LiveEngine.StateOf(taskId).HasValue;
        app.Store.AddOrUpdateLiveTask(updated);
        if (!string.Equals(updated.Name, cur.Name, StringComparison.Ordinal))
            app.Store.RenameLiveTaskInHistory(cur.Id, updated.Name);
        if (wasActive) app.LiveEngine.Start(updated);
        app.ShowNotice(wasActive
            ? $"实时检测任务「{updated.Name}」的预警设置已保存，并已按新配置重新连接。"
            : $"实时检测任务「{updated.Name}」的预警设置已保存。");
        return updated;
    }

    private System.Threading.Tasks.Task ShowLivePreviewAsync(LiveTask task)
    {
        if (_previewWindows.TryGetValue(task.Id, out var existing))
        {
            try { existing.Activate(); } catch { }
            return System.Threading.Tasks.Task.CompletedTask;
        }
        LivePreviewWindow? winRef = null;
        var callbacks = new LivePreviewCallbacks
        {
            SwitchStream = ch => SwitchStream(task, ch),
            SetMode = mode => SetMode(task.Id, mode),
            SetRegion = (x, y, w, h) => SetRegion(task.Id, x, y, w, h),
            SetAlertOptions = (sound, notify, alarm) => SetAlertOptions(task.Id, sound, notify, alarm),
            EditTask = async () =>
            {
                try { return await EditTaskFromPreviewAsync(task.Id); }
                finally
                {
                    // 编辑对话框关闭后把预览窗口重新激活到前台
                    try { winRef?.Activate(); } catch { }
                }
            }
        };
        LivePreviewWindow win;
        try
        {
            win = new LivePreviewWindow(task, callbacks);
            winRef = win;
        }
        catch (Exception ex)
        {
            App.Instance?.ShowNotice("打开实时预览窗口失败：" + ex.Message);
            return System.Threading.Tasks.Task.CompletedTask;
        }
        _previewWindows[task.Id] = win;
        win.Closed += (_, _) => { _previewWindows.Remove(task.Id); };
        try { win.Activate(); } catch { }
        return System.Threading.Tasks.Task.CompletedTask;
    }

    private async System.Threading.Tasks.Task EditTaskAsync(LiveTask task)
    {
        var app = App.Instance;
        var dialog = new LiveTaskEditorDialog(task) { XamlRoot = XamlRoot };
        if (await dialog.ShowThemedAsync() != ContentDialogResult.Primary || dialog.ResultTask == null) return;
        var updated = dialog.ResultTask;
        bool wasActive = IsActive(task);
        app.Store.AddOrUpdateLiveTask(updated);
        if (!string.Equals(updated.Name, task.Name, StringComparison.Ordinal))
            app.Store.RenameLiveTaskInHistory(task.Id, updated.Name);
        if (wasActive) app.LiveEngine.Start(updated);
        app.ShowNotice(wasActive
            ? $"实时检测任务「{updated.Name}」已保存，并已按新配置重新连接。"
            : $"实时检测任务「{updated.Name}」已保存。");
    }

    private async System.Threading.Tasks.Task DeleteTaskAsync(LiveTask task)
    {
        var app = App.Instance;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"删除实时检测任务「{task.Name}」？",
            Content = new TextBlock
            {
                Text = "可以同时删除该任务的实时检测截图、录像、历史记录与相关报警，也可以只删除任务、保留已保存的文件。",
                TextWrapping = TextWrapping.Wrap, Foreground = Ui.Soft
            },
            PrimaryButtonText = "删除任务和文件",
            SecondaryButtonText = "仅删除任务",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        var res = await dialog.ShowThemedAsync();
        if (res == ContentDialogResult.None) return;
        if (IsActive(task)) app.LiveEngine.Stop(task.Id);
        app.Store.DeleteLiveTask(task.Id, res == ContentDialogResult.Primary);
        app.ShowNotice(res == ContentDialogResult.Primary
            ? $"已删除实时检测任务「{task.Name}」及其截图、录像与历史记录。"
            : $"已删除实时检测任务「{task.Name}」，已保存的文件仍保留在程序目录中。");
    }

    private async void NewLiveButton_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance;
        var dialog = new LiveTaskEditorDialog(null) { XamlRoot = XamlRoot };
        if (await dialog.ShowThemedAsync() != ContentDialogResult.Primary || dialog.ResultTask == null) return;
        app.Store.AddOrUpdateLiveTask(dialog.ResultTask);
        app.ShowNotice($"实时检测任务「{dialog.ResultTask.Name}」已创建，点击「开始」即可连接海康摄像头查看实时画面并开始人员/行为检测。");
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new LiveScanDialog { XamlRoot = XamlRoot };
        await dialog.ShowThemedAsync();
    }
}
