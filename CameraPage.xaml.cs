using System.IO;
using Guanlan.Models;
using Guanlan.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Guanlan.UI;

public sealed partial class CameraPage : Page
{
    private bool _subscribed;
    private string _shownNotice = "";

    public CameraPage()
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
        if (!_subscribed)
        {
            _subscribed = true;
            var app = App.Instance;
            app.EngineStateUiChanged += OnExternalChange;
            app.NoticeChanged += OnExternalChange;
            app.SettingsUiChanged += OnExternalChange;
            app.Store.CameraTasksChanged += OnExternalChange;
            app.Store.CameraHistoryChanged += OnExternalChange;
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
        app.Store.CameraTasksChanged -= OnExternalChange;
        app.Store.CameraHistoryChanged -= OnExternalChange;
    }

    private void OnExternalChange()
    {
        if (DispatcherQueue.HasThreadAccess) RefreshAll();
        else DispatcherQueue.TryEnqueue(RefreshAll);
    }

    private void RefreshAll()
    {
        if (App.Instance?.Store == null || App.Instance.CameraEngine == null) return;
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
        Rebuild();
    }

    private bool IsActive(CameraTask task)
    {
        var app = App.Instance;
        return app.CameraEngine.StateOf(task.Id).HasValue;
    }

    private void Rebuild()
    {
        var app = App.Instance;
        var tasks = app.Store.SnapshotCameraTasks();
        CameraList.Children.Clear();
        EmptyState.Visibility = tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CameraList.Visibility = tasks.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var task in tasks)
            CameraList.Children.Add(BuildCard(task));
    }

    private static TextBlock Txt(string text, double size, Brush fg, bool bold = false, bool wrap = false) => new()
    {
        Text = text, FontSize = size, Foreground = fg,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis
    };

    private Border BuildCard(CameraTask task)
    {
        var app = App.Instance;
        var engine = app.CameraEngine;
        var stateOpt = engine.StateOf(task.Id);
        bool active = stateOpt.HasValue;
        var state = stateOpt ?? EngineState.Stopped;
        var latest = app.Store.LatestCameraEventForTask(task.Id);
        int eventCount = app.Store.CountCameraEventsForTask(task.Id);

        var card = new Border
        {
            Style = (Style)Application.Current.Resources["CardBorderStyle"],
            Padding = new Thickness(14)
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(184) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var thumbBtn = new Button
        {
            Padding = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0), Width = 176, Height = 100, VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Left,
            Content = BuildThumbnail(latest)
        };
        ToolTipService.SetToolTip(thumbBtn, latest != null ? "点击查看最近一次摄像头触发的大图/视频" : "暂无画面");
        thumbBtn.Click += async (_, _) =>
        {
            if (latest != null)
            {
                try { await TasksPage.ShowEventPreviewAsync(latest, XamlRoot); } catch { }
            }
        };
        Grid.SetColumn(thumbBtn, 0);
        grid.Children.Add(thumbBtn);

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

        string res = task.RequestedWidth > 0 ? $"{task.RequestedWidth}×{task.RequestedHeight}" : "摄像头默认分辨率";
        info.Children.Add(Txt($"摄像头：{task.CameraName}（{res}）  ·  {task.DescribeDetection()}" + (task.SoundCheckEnabled ? $"  ·  声音异常检测（灵敏度 {Math.Clamp(task.SoundSensitivity, 0, 100)}）" : "") + (task.MirrorHorizontal ? "  ·  水平镜像" : ""), 12.5, Ui.Soft));
        info.Children.Add(Txt($"记录：{task.DescribeCapture()}  ·  冷却 {task.CooldownSeconds}s", 12.5, Ui.Soft));
        info.Children.Add(Txt($"提醒：提示音{(task.SoundEnabled ? "开" : "关")}  ·  系统通知{(task.NotificationEnabled ? "开" : "关")}  ·  遮挡/离线提醒{(task.OcclusionCheckEnabled ? $"开({Math.Max(3, task.OcclusionThresholdSeconds)}s)" : "关")}  ·  忽略环境光变化{(task.IgnoreLightChanges ? "开" : "关")}", 12, Ui.Muted));
        if (task.LowLightMode != LowLightMode.Off)
            info.Children.Add(Txt($"低照度增强（夜视增强）：{task.DescribeLowLight()}", 12, Ui.Muted));
        string latestText = latest != null ? $"最近触发 {latest.Time:MM-dd HH:mm:ss}（{latest.Reason}）" : "尚未触发";
        info.Children.Add(Txt($"定时：{task.DescribeSchedule()}  ·  {latestText}  ·  共 {eventCount} 条记录", 12, Ui.Muted));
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
            if (IsActive(task)) app.CameraEngine.Stop(task.Id);
            else app.StartCameraTask(task);
        };
        row1.Children.Add(startStopBtn);

        bool paused = active && state == EngineState.Paused;
        var pauseBtn = MakeBtn(paused ? "继续" : "暂停");
        pauseBtn.IsEnabled = active;
        pauseBtn.Click += (_, _) =>
        {
            if (app.CameraEngine.StateOf(task.Id) == EngineState.Paused) app.CameraEngine.Resume(task.Id);
            else app.CameraEngine.Pause(task.Id);
        };
        row1.Children.Add(pauseBtn);

        var editBtn = MakeBtn("编辑");
        editBtn.Click += async (_, _) => await EditTaskAsync(task);
        row1.Children.Add(editBtn);
        actions.Children.Add(row1);

        var row2 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        var monitorBtn = MakeBtn("监控窗");
        ToolTipService.SetToolTip(monitorBtn, "手动打开监控窗（悬浮窗）并显示该摄像头任务；误关闭后可随时在这里重新打开");
        monitorBtn.Click += (_, _) => app.ShowMonitorWindowForTask("camera", task.Id);
        row2.Children.Add(monitorBtn);
        var histBtn = MakeBtn("历史");
        histBtn.Click += (_, _) =>
        {
            app.PendingHistoryKind = "camera";
            app.PendingCameraHistoryFilter = task.Id;
            app.MainWindow.NavigateTo("history");
        };
        row2.Children.Add(histBtn);

        var folderBtn = MakeBtn("打开文件夹");
        folderBtn.Click += (_, _) =>
        {
            string dir = AppPaths.CameraShotFolder(task.Name);
            Directory.CreateDirectory(dir);
            Directory.CreateDirectory(AppPaths.CameraVideoFolder(task.Name));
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

    private async System.Threading.Tasks.Task EditTaskAsync(CameraTask task)
    {
        var app = App.Instance;
        var dialog = new CameraTaskEditorDialog(task) { XamlRoot = XamlRoot };
        var result = await dialog.ShowThemedAsync();
        if (result != ContentDialogResult.Primary || dialog.ResultTask == null) return;
        var updated = dialog.ResultTask;
        bool wasActive = IsActive(task);
        app.Store.AddOrUpdateCameraTask(updated);
        if (!string.Equals(updated.Name, task.Name, StringComparison.Ordinal))
            app.Store.RenameCameraTaskInHistory(task.Id, updated.Name);
        if (wasActive) app.StartCameraTask(updated);
        app.ShowNotice(wasActive
            ? $"摄像头任务「{updated.Name}」已保存，并已按新配置重新开始监控。"
            : $"摄像头任务「{updated.Name}」已保存。");
        if (!task.TimetableDutyEnabled && updated.TimetableDutyEnabled)
            await Ui.ShowTimetableDutyHintAsync(this);
    }

    private async System.Threading.Tasks.Task DeleteTaskAsync(CameraTask task)
    {
        var app = App.Instance;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"删除摄像头任务「{task.Name}」？",
            Content = new TextBlock
            {
                Text = "可以同时删除该任务的摄像头截图、录像和历史记录，也可以只删除任务、保留已保存的文件。",
                TextWrapping = TextWrapping.Wrap, Foreground = Ui.Soft
            },
            PrimaryButtonText = "删除任务和文件",
            SecondaryButtonText = "仅删除任务",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        var res = await dialog.ShowThemedAsync();
        if (res == ContentDialogResult.None) return;
        if (IsActive(task)) app.CameraEngine.Stop(task.Id);
        app.Store.DeleteCameraTask(task.Id, res == ContentDialogResult.Primary);
        app.ShowNotice(res == ContentDialogResult.Primary
            ? $"已删除摄像头任务「{task.Name}」及其截图、录像与历史记录。"
            : $"已删除摄像头任务「{task.Name}」，已保存的文件仍保留在程序目录中。");
    }

    private async void NewCameraButton_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance;
        var dialog = new CameraTaskEditorDialog(null) { XamlRoot = XamlRoot };
        var result = await dialog.ShowThemedAsync();
        if (result != ContentDialogResult.Primary || dialog.ResultTask == null) return;
        app.Store.AddOrUpdateCameraTask(dialog.ResultTask);
        app.ShowNotice($"摄像头任务「{dialog.ResultTask.Name}」已创建，点击「开始」即可开始摄像头监控。");
        if (dialog.ResultTask.TimetableDutyEnabled)
            await Ui.ShowTimetableDutyHintAsync(this);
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
}
