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
    private readonly Dictionary<string, Image> _previewImages = new();
    private readonly Dictionary<string, WriteableBitmap> _previewBitmaps = new();
    private readonly Dictionary<string, PreviewFrame> _lastFrames = new();
    private readonly Dictionary<string, TextBlock> _previewLabels = new();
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
        _previewImages.Clear();
        _previewBitmaps.Clear();
        _lastFrames.Clear();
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
        var res = await dialog.ShowAsync();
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

        // 实时预览缩略图（运行中显示实时画面，停止时显示占位）
        var previewBtn = new Button
        {
            Padding = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0), Width = 176, Height = 100, VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var previewGrid = new Grid { Width = 176, Height = 100, Background = Ui.Brush(8, 13, 24), CornerRadius = new CornerRadius(6) };
        if (active)
        {
            var img = new Image { Width = 176, Height = 100, Stretch = Stretch.UniformToFill };
            previewGrid.Children.Add(img);
            _previewImages[task.Id] = img;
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
        info.Children.Add(Txt($"海康摄像头：{task.Ip}:{task.RtspPort}  ·  通道 {task.Channel}  ·  账号 {task.UserName}  ·  {(task.UseTcp ? "TCP" : "UDP")}", 12.5, Ui.Soft));
        info.Children.Add(Txt($"检测：{task.DescribeDetection()}" + (task.BehaviorEnabled ? $"  ·  行为灵敏度 {Math.Clamp(task.BehaviorSensitivity, 0, 100)} / 警戒线 {Math.Clamp(task.GuardLinePercent, 5, 95)}%" : ""), 12.5, Ui.Soft));
        info.Children.Add(Txt($"记录：{(task.RecordScreenshots ? "截图" : "")}{(task.RecordScreenshots && task.RecordVideo ? " + " : "")}{(task.RecordVideo ? task.VideoSeconds + " 秒短视频" : "")}  ·  冷却 {task.CooldownSeconds}s  ·  水印 NT/LT", 12, Ui.Muted));
        string latestText = latest != null ? $"最近触发 {latest.Time:MM-dd HH:mm:ss}（{latest.Reason}）" : "尚未触发";
        info.Children.Add(Txt($"提醒：提示音{(task.SoundEnabled ? "开" : "关")}  ·  通知{(task.NotificationEnabled ? "开" : "关")}  ·  遮挡/离线提醒{(task.OcclusionCheckEnabled ? $"开({Math.Max(3, task.OcclusionThresholdSeconds)}s)" : "关")}  ·  {latestText}  ·  共 {eventCount} 条记录", 12, Ui.Muted));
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

    private static WriteableBitmap ToBitmap(PreviewFrame pf)
    {
        var wb = new WriteableBitmap(pf.Width, pf.Height);
        using var s = wb.PixelBuffer.AsStream();
        s.Write(pf.Bgra, 0, Math.Min(pf.Bgra.Length, pf.Width * pf.Height * 4));
        wb.Invalidate();
        return wb;
    }

    private void UpdateLivePreviews()
    {
        var engine = App.Instance?.LiveEngine;
        if (engine == null) return;
        foreach (var kv in _previewImages)
        {
            try
            {
                var pf = engine.LatestPreviewOf(kv.Key);
                if (pf == null || pf.Bgra.Length == 0) continue;
                // 预览帧未更新时跳过位图写入（避免每 150ms 重复拷贝/上传同一帧造成界面卡顿）
                if (_lastFrames.TryGetValue(kv.Key, out var prevFrame) && ReferenceEquals(prevFrame, pf)) continue;
                _lastFrames[kv.Key] = pf;
                if (!_previewBitmaps.TryGetValue(kv.Key, out var wb) || wb.PixelWidth != pf.Width || wb.PixelHeight != pf.Height)
                {
                    wb = ToBitmap(pf);
                    _previewBitmaps[kv.Key] = wb;
                    kv.Value.Source = wb;
                }
                else
                {
                    using var s = wb.PixelBuffer.AsStream();
                    s.Write(pf.Bgra, 0, Math.Min(pf.Bgra.Length, pf.Width * pf.Height * 4));
                    wb.Invalidate();
                }
                var boxes = pf.Boxes.Count > 0 ? $" · 检测到 {pf.Boxes.Count} 人/目标" : "";
                if (_previewLabels.TryGetValue(kv.Key, out var lbl))
                    lbl.Text = $"{engine.TimeSourceOf(kv.Key)} {DateTime.Now:HH:mm:ss}{boxes}";
            }
            catch { }
        }
    }

    private async System.Threading.Tasks.Task ShowLivePreviewAsync(LiveTask task)
    {
        var app = App.Instance;
        var img = new Image { Width = 760, Height = 428, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center };
        var info = new TextBlock { FontSize = 12, Foreground = Ui.Soft, TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new Border { Background = Ui.Brush(8, 13, 24), CornerRadius = new CornerRadius(6), Child = img, HorizontalAlignment = HorizontalAlignment.Center });
        panel.Children.Add(info);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        WriteableBitmap? previewWb = null;
        PreviewFrame? lastFrame = null;
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = $"实时预览 · {task.Name}（{task.Ip}:{task.RtspPort} 通道 {task.Channel}）",
            Content = panel, CloseButtonText = "关闭", DefaultButton = ContentDialogButton.Close
        };
        timer.Tick += (_, _) =>
        {
            try
            {
                var pf = app.LiveEngine.LatestPreviewOf(task.Id);
                if (pf != null && pf.Bgra.Length > 0)
                {
                    if (!ReferenceEquals(pf, lastFrame))
                    {
                        lastFrame = pf;
                        if (previewWb == null || previewWb.PixelWidth != pf.Width || previewWb.PixelHeight != pf.Height)
                        {
                            previewWb = ToBitmap(pf);
                            img.Source = previewWb;
                        }
                        else
                        {
                            using var s = previewWb.PixelBuffer.AsStream();
                            s.Write(pf.Bgra, 0, Math.Min(pf.Bgra.Length, pf.Width * pf.Height * 4));
                            previewWb.Invalidate();
                        }
                    }
                    var st = app.LiveEngine.StateOf(task.Id);
                    string status = st == null ? "已停止" : (st == EngineState.Paused ? "已暂停" : "实时检测中");
                    string ts = app.LiveEngine.TimeSourceOf(task.Id);
                    info.Text = $"{status} · 时间源 {(ts == "NT" ? "NT（网络/设备时间）" : "LT（电脑时间）")} · 右上角水印同步显示 · 检测框 {pf.Boxes.Count} 个 · {app.LiveEngine.StatusOf(task.Id)}";
                }
            }
            catch { }
        };
        dlg.Opened += (_, _) => timer.Start();
        dlg.Closed += (_, _) => timer.Stop();
        try { await dlg.ShowAsync(); } finally { timer.Stop(); }
    }

    private async System.Threading.Tasks.Task EditTaskAsync(LiveTask task)
    {
        var app = App.Instance;
        var dialog = new LiveTaskEditorDialog(task) { XamlRoot = XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || dialog.ResultTask == null) return;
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
        var res = await dialog.ShowAsync();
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
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || dialog.ResultTask == null) return;
        app.Store.AddOrUpdateLiveTask(dialog.ResultTask);
        app.ShowNotice($"实时检测任务「{dialog.ResultTask.Name}」已创建，点击「开始」即可连接海康摄像头查看实时画面并开始人员/行为检测。");
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new LiveScanDialog { XamlRoot = XamlRoot };
        await dialog.ShowAsync();
    }
}
