using System.IO;
using Guanlan.Models;
using Guanlan.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;

namespace Guanlan.UI;

public sealed partial class TasksPage : Page
{
    private bool _subscribed;
    private string _shownNotice = "";

    public TasksPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        NoticeBar.Closed += (_, _) =>
        {
            _shownNotice = "";
            App.Instance?.ShowNotice("");
        };
        if (App.IsLiteEdition)
            TasksSubtitle.Text = "屏幕监控分区：框选屏幕上的矩形/多边形区域，检测到人员或画面变化时自动截图/录像。";
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        try { EmptyIcon.Source = Ui.LoadBitmap(Path.Combine(AppPaths.AssetsDir, "guanlan_256.png"), 192); } catch { }
        if (!_subscribed)
        {
            _subscribed = true;
            var app = App.Instance;
            app.EngineStateUiChanged += OnExternalChange;
            app.NoticeChanged += OnExternalChange;
            app.SettingsUiChanged += OnExternalChange;
            app.Store.TasksChanged += OnExternalChange;
            app.Store.HistoryChanged += OnExternalChange;
        }
        RefreshAll();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed) return;
        _subscribed = false;
        var app = App.Instance;
        app.EngineStateUiChanged -= OnExternalChange;
        app.NoticeChanged -= OnExternalChange;
        app.SettingsUiChanged -= OnExternalChange;
        app.Store.TasksChanged -= OnExternalChange;
        app.Store.HistoryChanged -= OnExternalChange;
    }

    private void OnExternalChange()
    {
        if (DispatcherQueue.HasThreadAccess) RefreshAll();
        else DispatcherQueue.TryEnqueue(RefreshAll);
    }

    private void RefreshAll()
    {
        if (App.Instance?.Store == null || App.Instance.Engine == null) return;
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
        ErrorBar.IsOpen = !string.IsNullOrEmpty(app.HotkeyStatusText);
        ErrorBar.Message = app.HotkeyStatusText;
        Rebuild();
    }

    private bool IsActive(MonitorTask task)
    {
        var app = App.Instance;
        return app.Engine.State != EngineState.Stopped && app.Engine.CurrentTaskId == task.Id;
    }

    private void Rebuild()
    {
        var app = App.Instance;
        var tasks = app.Store.SnapshotTasks();
        TaskList.Children.Clear();
        EmptyState.Visibility = tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TaskList.Visibility = tasks.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var task in tasks)
            TaskList.Children.Add(BuildTaskCard(task));
    }

    private static TextBlock Txt(string text, double size, Brush fg, bool bold = false, bool wrap = false) => new()
    {
        Text = text, FontSize = size, Foreground = fg,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis
    };

    private Border BuildTaskCard(MonitorTask task)
    {
        var app = App.Instance;
        var engine = app.Engine;
        var state = engine.State;
        bool active = state != EngineState.Stopped && engine.CurrentTaskId == task.Id;
        var latest = app.Store.LatestEventForTask(task.Id);
        int eventCount = app.Store.CountEventsForTask(task.Id);

        var card = new Border
        {
            Style = (Style)Application.Current.Resources["CardBorderStyle"],
            Padding = new Thickness(14)
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(184) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // ---------- 缩略图 ----------
        var thumbBtn = new Button
        {
            Padding = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0), Width = 176, Height = 100, VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Left,
            Content = BuildThumbnail(latest)
        };
        ToolTipService.SetToolTip(thumbBtn, latest != null ? "点击查看最近一次触发的大图" : "暂无截图");
        thumbBtn.Click += async (_, _) =>
        {
            if (latest != null) await ShowEventPreviewAsync(latest);
        };
        Grid.SetColumn(thumbBtn, 0);
        grid.Children.Add(thumbBtn);

        // ---------- 信息 ----------
        var info = new StackPanel { Spacing = 5, Margin = new Thickness(14, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleRow.Children.Add(Txt(task.Name, 17, Ui.Light, true));
        var chip = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 2, 8, 3), VerticalAlignment = VerticalAlignment.Center };
        var chipText = new TextBlock { FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        if (active && state == EngineState.Running)
        {
            chip.Background = Ui.Brush(74, 222, 128, 36); chipText.Text = "运行中"; chipText.Foreground = Ui.Good;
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
        info.Children.Add(titleRow);

        string detectDesc = task.DetectionMode == DetectionMode.Ai ? "检测人（离线 AI）" : "检测物体移动（轻量剪影）";
        int globalSens = Math.Clamp(app.Store.Settings.Sensitivity, 0, 100);
        string sensDesc = task.UseCustomSensitivity
            ? $"本任务 {Math.Clamp(task.CustomSensitivity, 0, 100)}"
            : $"全局 {globalSens}";
        info.Children.Add(Txt($"检测：{detectDesc}  ·  灵敏度：{sensDesc}  ·  检测区域：{task.Region.Describe()}", 12.5, Ui.Soft));
        string timeDesc = task.TimeRegion is { IsValid: true } tr
            ? (task.CaptureMode == CaptureMode.TimeOnly && !task.RecordVideo
                ? $"时间区域：{tr.W}×{tr.H} @ ({tr.X},{tr.Y})（仅记录时间且未录像时单独保存时间截图）"
                : $"时间区域：{tr.W}×{tr.H} @ ({tr.X},{tr.Y})（时间条：{StripLayoutLabel(task.TimeStripLayout)} {Math.Clamp(task.TimeStripHeightPercent <= 0 ? 16 : task.TimeStripHeightPercent, 5, 40)}% {StripColorLabel(task.TimeStripColor)}）")
            : "时间区域：未设置（不添加时间条）";
        info.Children.Add(Txt(timeDesc, 12.5, task.TimeRegion is { IsValid: true } ? Ui.Soft : Ui.Muted));
        string captureDesc = task.DescribeCapture(out _);
        string extra = task.CaptureMode == CaptureMode.TimeOnly
            ? $"冷却 {task.CooldownSeconds}s"
            : $"连拍 {Math.Clamp(task.BurstCount, 1, 10)} 张/次（间隔 {task.BurstIntervalMs}ms）· 冷却 {task.CooldownSeconds}s";
        info.Children.Add(Txt($"记录：{captureDesc}  ·  {extra}", 12.5, Ui.Soft));
        info.Children.Add(Txt($"提醒：提示音{(task.SoundEnabled ? "开" : "关")}  ·  系统通知{(task.NotificationEnabled ? "开" : "关")}  ·  忽略环境光变化{(task.IgnoreLightChanges ? "开" : "关")}  ·  静止提醒{(task.FrozenCheckEnabled ? $"开({Math.Max(5, task.FrozenThresholdSeconds)}s)" : "关")}", 12, Ui.Muted));
        if (task.ContinuousEnabled)
        {
            string cont = $"持续模式：目标消失后继续 {Math.Clamp(task.ContinuousHoldSeconds, 1, 120)}s · 最长 {Math.Clamp(task.ContinuousMaxSeconds, 5, 3600)}s" +
                          (task.IntervalShotSeconds > 0 ? $" · 每 {task.IntervalShotSeconds}s 额外抓拍" : (task.RecordVideo ? " · 持续录像" : ""));
            info.Children.Add(Txt(cont, 12, Ui.Muted));
        }
        if (task.PrivacyRegions is { Count: > 0 })
            info.Children.Add(Txt($"隐私遮挡：{task.PrivacyRegions.Count} 个区域（{(task.PrivacyMosaic ? "马赛克" : "黑色遮挡")}）", 12, Ui.Muted));
        string latestText = latest != null ? $"最近触发 {latest.Time:MM-dd HH:mm:ss}（{latest.Reason}）" : "尚未触发";
        info.Children.Add(Txt($"定时：{task.DescribeSchedule()}  ·  {latestText}  ·  共 {eventCount} 条记录", 12, Ui.Muted));
        if (!string.IsNullOrWhiteSpace(task.Note))
            info.Children.Add(Txt($"备注：{task.Note}", 12, Ui.Muted));

        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        // ---------- 操作按钮 ----------
        var actions = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };

        Button MakeBtn(string text, bool accent = false)
        {
            var b = new Button
            {
                Content = text, FontSize = 12, Padding = new Thickness(11, 6, 11, 6), MinWidth = 68,
                CornerRadius = new CornerRadius(5)
            };
            if (accent) b.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            return b;
        }

        var row1 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        var startStopBtn = MakeBtn(active ? "停止" : "开始", !active);
        startStopBtn.Click += (_, _) =>
        {
            if (IsActive(task)) app.Engine.Stop();
            else app.StartScreenTask(task);
        };
        row1.Children.Add(startStopBtn);

        var pauseBtn = MakeBtn(active && state == EngineState.Paused ? "继续" : "暂停");
        pauseBtn.IsEnabled = active;
        pauseBtn.Click += (_, _) => app.Engine.TogglePause();
        row1.Children.Add(pauseBtn);

        var editBtn = MakeBtn("编辑");
        editBtn.Click += async (_, _) => await EditTaskAsync(task);
        row1.Children.Add(editBtn);
        actions.Children.Add(row1);

        var row2 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        var monitorBtn = MakeBtn("监控窗");
        ToolTipService.SetToolTip(monitorBtn, "手动打开监控窗（悬浮窗）；误关闭后可随时在这里重新打开");
        monitorBtn.Click += (_, _) => app.ShowMonitorWindowForTask("screen", task.Id);
        row2.Children.Add(monitorBtn);
        var histBtn = MakeBtn("历史");
        histBtn.Click += (_, _) =>
        {
            app.PendingHistoryKind = "screen";
            app.PendingHistoryFilter = task.Id;
            app.MainWindow.NavigateTo("history");
        };
        row2.Children.Add(histBtn);

        var folderBtn = MakeBtn("打开文件夹");
        folderBtn.Click += (_, _) =>
        {
            string dir = AppPaths.ShotFolder(task.Name);
            Directory.CreateDirectory(dir);
            string videoDir = AppPaths.VideoFolder(task.Name);
            Directory.CreateDirectory(videoDir);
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

    private UIElement BuildThumbnail(TriggerEvent? latest)
    {
        var container = new Grid { Width = 176, Height = 100, Background = Ui.Brush(8, 13, 24), CornerRadius = new CornerRadius(6) };
        if (latest != null)
        {
            var bmp = Ui.LoadBitmap(AppPaths.ToAbs(latest.Thumbnail), 360);
            if (bmp != null)
            {
                container.Children.Add(new Image { Source = bmp, Stretch = Stretch.UniformToFill, Width = 176, Height = 100 });
                // 底部渐变信息条
                var bar = new Border
                {
                    VerticalAlignment = VerticalAlignment.Bottom, Background = Ui.Brush(8, 13, 24, 190),
                    CornerRadius = new CornerRadius(0, 0, 6, 6), Padding = new Thickness(7, 3, 7, 4)
                };
                bar.Child = new TextBlock
                {
                    Text = $"{latest.Time:MM-dd HH:mm:ss} · {latest.Reason}",
                    FontSize = 10.5, Foreground = Ui.Soft, TextTrimming = TextTrimming.CharacterEllipsis
                };
                container.Children.Add(bar);
                return container;
            }
        }
        var ph = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 4 };
        ph.Children.Add(new FontIcon { Glyph = "\uE722", FontSize = 22, Foreground = Ui.GrayDot, HorizontalAlignment = HorizontalAlignment.Center });
        ph.Children.Add(new TextBlock { Text = "暂无画面", FontSize = 11, Foreground = Ui.GrayDot, HorizontalAlignment = HorizontalAlignment.Center });
        container.Children.Add(ph);
        return container;
    }

    private async System.Threading.Tasks.Task EditTaskAsync(MonitorTask task)
    {
        var app = App.Instance;
        var dialog = new TaskEditorDialog(task) { XamlRoot = XamlRoot };
        var result = await dialog.ShowThemedAsync();
        if (result != ContentDialogResult.Primary || dialog.ResultTask == null) return;
        var updated = dialog.ResultTask;
        bool wasActive = IsActive(task);
        app.Store.AddOrUpdateTask(updated);
        if (!string.Equals(updated.Name, task.Name, StringComparison.Ordinal))
            app.Store.RenameTaskInHistory(task.Id, updated.Name);
        if (wasActive) app.StartScreenTask(updated);
        app.ShowNotice(wasActive
            ? $"任务「{updated.Name}」已保存，并已按新配置重新开始监控。"
            : $"任务「{updated.Name}」已保存。");
    }

    private async System.Threading.Tasks.Task DeleteTaskAsync(MonitorTask task)
    {
        var app = App.Instance;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"删除任务「{task.Name}」？",
            Content = new TextBlock
            {
                Text = "可以同时删除该任务的截图、录像和历史记录，也可以只删除任务、保留已保存的文件。",
                TextWrapping = TextWrapping.Wrap, Foreground = Ui.Soft
            },
            PrimaryButtonText = "删除任务和文件",
            SecondaryButtonText = "仅删除任务",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        var res = await dialog.ShowThemedAsync();
        if (res == ContentDialogResult.None) return;
        if (IsActive(task)) app.Engine.Stop();
        app.Store.DeleteTask(task.Id, res == ContentDialogResult.Primary);
        app.ShowNotice(res == ContentDialogResult.Primary
            ? $"已删除任务「{task.Name}」及其截图、录像与历史记录。"
            : $"已删除任务「{task.Name}」，已保存的文件仍保留在程序目录中。");
    }

    private async void NewTaskButton_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance;
        var dialog = new TaskEditorDialog(null) { XamlRoot = XamlRoot };
        var result = await dialog.ShowThemedAsync();
        if (result != ContentDialogResult.Primary || dialog.ResultTask == null) return;
        app.Store.AddOrUpdateTask(dialog.ResultTask);
        app.ShowNotice($"任务「{dialog.ResultTask.Name}」已创建，点击「开始」即可开始监控。");
    }

    private async void CleanupButton_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance;
        if (!app.Store.Settings.CleanupEnabled)
        {
            app.ShowNotice("自动清理当前处于关闭状态，可在「偏好设置 → 自动清理」中开启后再清理。");
            return;
        }
        CleanupButton.IsEnabled = false;
        try
        {
            var res = await System.Threading.Tasks.Task.Run(() => app.Store.RunCleanup());
            app.ShowNotice("清理完成：" + res.Summary);
        }
        finally { CleanupButton.IsEnabled = true; }
    }

    private static string StripLayoutLabel(TimeStripLayout layout) => layout switch
    {
        TimeStripLayout.BottomAppend => "底部附加",
        TimeStripLayout.TopOverlay => "叠加顶部",
        TimeStripLayout.BottomOverlay => "叠加底部",
        _ => "顶部附加"
    };

    private static string StripColorLabel(string? hex) => (hex ?? "").Trim().ToUpperInvariant() switch
    {
        "#000000" => "纯黑",
        "#1F2937" => "深灰",
        "#450A0A" => "深红",
        "#052E16" => "深绿",
        "#FFFFFF" => "白色",
        _ => "深蓝黑"
    };

    public static async System.Threading.Tasks.Task ShowEventPreviewAsync(TriggerEvent ev, XamlRoot xamlRoot)
    {
        var panel = new StackPanel { Spacing = 10 };
        int shown = 0;
        int total = ev.Files.Count;
        foreach (var rel in ev.Files.Take(4))
        {
            var abs = AppPaths.ToAbs(rel);
            var bmp = Ui.LoadBitmap(abs, 960);
            if (bmp == null) continue;
            panel.Children.Add(new Image { Source = bmp, MaxWidth = 760, MaxHeight = 380, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center });
            panel.Children.Add(new TextBlock { Text = Path.GetFileName(abs), FontSize = 11, Foreground = Ui.Muted, HorizontalAlignment = HorizontalAlignment.Center });
            shown++;
        }
        // 时间区域截图（单独裁剪的时间水印画面）
        if (!string.IsNullOrEmpty(ev.TimeImage))
        {
            var tabs = AppPaths.ToAbs(ev.TimeImage);
            var tbmp = Ui.LoadBitmap(tabs, 960);
            if (tbmp != null)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = "时间区域截图  ·  " + Path.GetFileName(tabs),
                    FontSize = 12, Foreground = Ui.Accent, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 0)
                });
                panel.Children.Add(new Image { Source = tbmp, MaxWidth = 760, MaxHeight = 260, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left });
                shown++;
            }
        }
        // 内置视频播放器（有短视频时直接在这里播放）
        MediaPlayerElement? playerElement = null;
        bool hasPlayer = false;
        string? playableVideoPath = null;
        if (!string.IsNullOrEmpty(ev.Video))
        {
            var rawVp = AppPaths.ToAbs(ev.Video);
            var vp = SecureFiles.PreparePlayableFile(rawVp);
            if (vp != null && File.Exists(vp))
            {
                if (!string.Equals(vp, rawVp, StringComparison.OrdinalIgnoreCase)) playableVideoPath = vp;
                panel.Children.Insert(0, new TextBlock
                {
                    Text = "短视频（内置播放器）  ·  " + Path.GetFileName(vp),
                    FontSize = 12, Foreground = Ui.Good, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 0)
                });
                var player = new MediaPlayer { AutoPlay = false, IsLoopingEnabled = false };
                var element = new MediaPlayerElement
                {
                    AreTransportControlsEnabled = true,
                    AutoPlay = false,
                    Width = 720,
                    Height = 404,
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                element.SetMediaPlayer(player);
                var playerErr = new TextBlock
                {
                    Text = "", FontSize = 11.5, Foreground = Ui.Warn, TextWrapping = TextWrapping.Wrap,
                    Visibility = Visibility.Collapsed
                };
                player.MediaFailed += (mpSender, margs) =>
                {
                    _ = element.DispatcherQueue.TryEnqueue(() =>
                    {
                        playerErr.Text = "内置播放器无法播放该视频（" + (string.IsNullOrEmpty(margs.ErrorMessage) ? margs.Error.ToString() : margs.ErrorMessage) + "），可点击下方「用系统播放器打开」。";
                        playerErr.Visibility = Visibility.Visible;
                    });
                };
                panel.Children.Insert(1, element);
                panel.Children.Insert(2, playerErr);
                playerElement = element;
                hasPlayer = true;
                _ = LoadVideoAsync();
                async System.Threading.Tasks.Task LoadVideoAsync()
                {
                    try
                    {
                        var file = await StorageFile.GetFileFromPathAsync(vp);
                        player.Source = MediaSource.CreateFromStorageFile(file);
                    }
                    catch (Exception ex)
                    {
                        playerErr.Text = "加载视频失败：" + ex.Message;
                        playerErr.Visibility = Visibility.Visible;
                    }
                }
            }
        }
        if (shown == 0 && !hasPlayer && !string.IsNullOrEmpty(ev.Thumbnail))
        {
            var abs = AppPaths.ToAbs(ev.Thumbnail);
            var bmp = Ui.LoadBitmap(abs, 960);
            if (bmp != null)
            {
                panel.Children.Add(new Image { Source = bmp, MaxWidth = 760, MaxHeight = 380, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center });
                panel.Children.Add(new TextBlock { Text = Path.GetFileName(abs) + "（视频封面）", FontSize = 11, Foreground = Ui.Muted, HorizontalAlignment = HorizontalAlignment.Center });
                shown = 1;
            }
        }
        if (shown == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = (ev.CaptureMode.EndsWith("监测提醒") || ev.CaptureMode == "实时检测提醒")
                    ? $"{ev.Reason}（{ev.Time:yyyy-MM-dd HH:mm:ss}）\n{ev.Note}"
                    : ev.IsTimeOnly
                        ? $"本次事件仅记录时间：{ev.Time:yyyy-MM-dd HH:mm:ss.fff}\n触发原因：{ev.Reason}"
                        : "对应的截图/视频文件不存在，可能已被自动清理。",
                Foreground = Ui.Soft, TextWrapping = TextWrapping.Wrap, FontSize = 14
            });
        }

        string meta = $"{ev.Time:yyyy-MM-dd HH:mm:ss.fff}  ·  {ev.Reason}  ·  {ev.DetectionMode}  ·  {ev.CaptureMode}";
        if (!string.IsNullOrEmpty(ev.BehaviorLabel)) meta = $"行为标签：{ev.BehaviorLabel}（{ev.Behavior}）  ·  " + meta;
        if (!string.IsNullOrEmpty(ev.TimeSource)) meta += $"  ·  时间源 {ev.TimeSource}（{(ev.TimeSource == "NT" ? "网络/设备时间" : "电脑时间")}）";
        if (ev.Score > 0) meta += $"  ·  置信度/强度 {ev.Score:0.00}";
        if (total > 4) meta += $"\n本次共 {total} 张截图，此处仅预览前 4 张。";
        if (ev.TimeOverlay) meta += "\n时间区域：已作为时间条合并到截图/视频顶部";
        if (!string.IsNullOrEmpty(ev.TimeImage)) meta += "\n单独保存的时间区域截图：" + Path.GetFileName(AppPaths.ToAbs(ev.TimeImage));
        if (!string.IsNullOrEmpty(ev.Video)) meta += "\n短视频：" + Path.GetFileName(AppPaths.ToAbs(ev.Video));
        if (!string.IsNullOrEmpty(ev.Note)) meta += "\n备注：" + ev.Note;
        panel.Children.Add(new TextBlock { Text = meta, FontSize = 12, Foreground = Ui.Muted, TextWrapping = TextWrapping.Wrap });

        string? anyFile = !string.IsNullOrEmpty(ev.Video) ? AppPaths.ToAbs(ev.Video)
            : (ev.Files.Count > 0 ? AppPaths.ToAbs(ev.Files[0])
            : (!string.IsNullOrEmpty(ev.TimeImage) ? AppPaths.ToAbs(ev.TimeImage)
            : (!string.IsNullOrEmpty(ev.Thumbnail) ? AppPaths.ToAbs(ev.Thumbnail) : null)));
        if (anyFile != null)
        {
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var openFolder = new Button { Content = "打开所在文件夹" };
            openFolder.Click += (_, _) => Ui.OpenInExplorer(anyFile);
            buttons.Children.Add(openFolder);
            if (!string.IsNullOrEmpty(ev.Video))
            {
                var play = new Button { Content = "用系统播放器打开" };
                play.Click += (_, _) =>
                {
                    try
                    {
                        var raw = AppPaths.ToAbs(ev.Video);
                        var vp = SecureFiles.PreparePlayableFile(raw);
                        if (vp != null && File.Exists(vp))
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(vp) { UseShellExecute = true });
                    }
                    catch { }
                };
                buttons.Children.Add(play);
            }
            panel.Children.Add(buttons);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = $"{ev.TaskName} · 触发记录",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer { Content = panel, MaxHeight = 560, MaxWidth = 800, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        dialog.Resources["ContentDialogMaxWidth"] = 840.0;
        dialog.Resources["ContentDialogMinWidth"] = 700.0;
        await dialog.ShowThemedAsync();
        try
        {
            playerElement?.MediaPlayer?.Pause();
            playerElement?.MediaPlayer?.Dispose();
            playerElement?.SetMediaPlayer(null);
        }
        catch { }
        try
        {
            if (playableVideoPath != null && File.Exists(playableVideoPath)) File.Delete(playableVideoPath);
        }
        catch { }
    }

    private async System.Threading.Tasks.Task ShowEventPreviewAsync(TriggerEvent ev)
    {
        try { await ShowEventPreviewAsync(ev, XamlRoot); } catch { }
    }
}
