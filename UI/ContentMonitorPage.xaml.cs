using Guanlan.Models;
using Guanlan.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Guanlan.UI;

/// <summary>教室监控 → 内容检测页（任务列表、开始/停止、编辑、删除、历史跳转）</summary>
public sealed partial class ContentMonitorPage : Page
{
    private bool _hooked;
    public ContentMonitorPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (!_hooked)
            {
                _hooked = true;
                var app = App.Instance; if (app == null) return;
                app.Store.ContentTasksChanged += OnStoreChanged;
                app.Store.ContentHistoryChanged += OnStoreChanged;
                if (app.ContentEngine != null) app.ContentEngine.StateChanged += OnEngineChanged;
                app.EngineStateUiChanged += OnEngineChanged;
            }
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            if (!_hooked) return;
            _hooked = false;
            var app = App.Instance; if (app == null) return;
            app.Store.ContentTasksChanged -= OnStoreChanged;
            app.Store.ContentHistoryChanged -= OnStoreChanged;
            if (app.ContentEngine != null) app.ContentEngine.StateChanged -= OnEngineChanged;
            app.EngineStateUiChanged -= OnEngineChanged;
        };
    }

    private void OnStoreChanged() => DispatcherQueue.TryEnqueue(Refresh);
    private void OnEngineChanged() => DispatcherQueue.TryEnqueue(Refresh);
    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();
    private void ShowNotice(string msg, InfoBarSeverity sev = InfoBarSeverity.Informational) { NoticeBar.Message = msg; NoticeBar.Severity = sev; NoticeBar.IsOpen = true; }

    private void Refresh()
    {
        TaskList.Children.Clear();
        var app = App.Instance; if (app == null) return;
        var tasks = app.Store.SnapshotContentTasks();
        EmptyState.Visibility = tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var t in tasks) TaskList.Children.Add(BuildCard(app, t));
    }

    private Border BuildCard(App app, ContentTask t)
    {
        bool running = app.ContentEngine?.IsTaskRunning(t.Id) == true;
        var card = new Border { Style = (Style)Application.Current.Resources["CardBorderStyle"], Padding = new Thickness(16, 12, 16, 12) };
        var root = new Grid { ColumnSpacing = 14 };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { Spacing = 4 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(new TextBlock { Text = t.Name, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Ui.Light, VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(new Border
        {
            Background = running ? Ui.Brush(74, 222, 128, 36) : Ui.SubtleFill, CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 1, 7, 2), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = running ? "检测中" : "未运行", FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = running ? Ui.Good : Ui.Muted }
        });
        info.Children.Add(head);

        string methods = string.Join(" + ", new[]
        {
            t.ScanWindowTitle ? "窗口标题" : "", t.ScanProcessName ? "进程名" : "", t.ScanBrowserUrl ? "地址栏URL" : "", t.ScanOcr ? "OCR" : ""
        }.Where(s => s.Length > 0));
        string recog = t.RecognitionMode switch { EntertainmentRecognitionMode.RuleOnly => "规则判定（离线）", EntertainmentRecognitionMode.RuleWithOcr => "规则 + 定时 OCR（离线）", _ => "联网 AI 视觉识别（需联网）" };
        string rec = t.RecordMode == ContentRecordMode.LinkedCameraTask
            ? "联动摄像头检测任务" + (string.IsNullOrEmpty(t.LinkedCameraTaskId) ? "（未指定）" : "：" + (app.Store.FindCameraTask(t.LinkedCameraTaskId)?.Name ?? "已删除"))
            : $"自带摄像头：{t.CameraName}";
        string sched = t.ScheduleEnabled && t.SchedulePeriods.Count > 0
            ? $"定时 {t.SchedulePeriods[0].Start}–{t.SchedulePeriods[0].Stop}（法定节假日{(t.SchedulePeriods[0].HolidayRun ? "运行" : "不运行")}）"
            : "手动启动";
        info.Children.Add(new TextBlock { Text = $"黑名单识别：{methods} · 内置预设{(t.UseBuiltinPresets ? "开" : "关")} · 娱乐识别：{recog} · 每 {t.CheckIntervalSeconds} 秒检测 · 冷却 {t.CooldownSeconds} 秒", FontSize = 12, Foreground = Ui.Soft, TextWrapping = TextWrapping.Wrap });
        info.Children.Add(new TextBlock { Text = $"触发动作：{(t.CaptureScreenshot ? "截取屏幕" : "")}{(t.RecordCamera ? (t.CaptureScreenshot ? " + " : "") + "摄像头录像（" + rec + "，离开后延长 " + t.AfterLeaveSeconds + " 秒，最长 " + t.MaxRecordSeconds + " 秒）" : (t.CaptureScreenshot ? "" : "仅记录事件"))} · {sched}", FontSize = 12, Foreground = Ui.Soft, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(t.Note)) info.Children.Add(new TextBlock { Text = "备注：" + t.Note, FontSize = 11.5, Foreground = Ui.Muted, TextWrapping = TextWrapping.Wrap });
        var evCount = app.Store.SnapshotContentHistory().Count(e => e.TaskId == t.Id);
        info.Children.Add(new TextBlock { Text = $"历史事件 {evCount} 条 · 报警写入：{(t.AlarmRecordEnabled ? "开" : "关")} · 提示音：{(t.SoundEnabled ? "开" : "关")} · 通知：{(t.NotificationEnabled ? "开" : "关")}", FontSize = 11.5, Foreground = Ui.Muted, TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(info, 0);
        root.Children.Add(info);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Top };
        var startBtn = new Button { Content = running ? "停止" : "开始", Padding = new Thickness(14, 6, 14, 6), CornerRadius = new CornerRadius(7) };
        if (!running) startBtn.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        startBtn.Click += (_, _) =>
        {
            if (app.ContentEngine?.IsTaskRunning(t.Id) == true) { app.ContentEngine.Stop(t.Id); return; }
            var latest = app.Store.FindContentTask(t.Id) ?? t;
            app.StartContentTask(latest);
            Refresh();
        };
        var editBtn = new Button { Content = "编辑", Padding = new Thickness(12, 6, 12, 6), CornerRadius = new CornerRadius(7) };
        editBtn.Click += async (_, _) =>
        {
            try
            {
                var dlg = new ContentTaskEditorDialog(t) { XamlRoot = XamlRoot };
                if (await dlg.ShowThemedAsync() != ContentDialogResult.Primary || dlg.ResultTask == null) return;
                bool wasRunning = app.ContentEngine?.IsTaskRunning(t.Id) == true;
                app.Store.AddOrUpdateContentTask(dlg.ResultTask);
                if (wasRunning) app.ContentEngine.UpdateRunning(app.Store.FindContentTask(t.Id) ?? dlg.ResultTask);
                Refresh();
                if (!t.TimetableDutyEnabled && dlg.JustEnabledTimetableDuty)
                    await Ui.ShowTimetableDutyHintAsync(this);
            }
            catch (Exception ex) { ShowNotice("编辑失败：" + ex.Message, InfoBarSeverity.Error); }
        };
        var histBtn = new Button { Content = "历史", Padding = new Thickness(12, 6, 12, 6), CornerRadius = new CornerRadius(7) };
        histBtn.Click += (_, _) =>
        {
            app.PendingHistoryKind = "content"; app.PendingContentHistoryFilter = t.Id;
            app.ShowMainWindow(); app.MainWindow.NavigateTo("history");
        };
        var delBtn = new Button { Content = "删除", Padding = new Thickness(12, 6, 12, 6), CornerRadius = new CornerRadius(7), Foreground = Ui.Bad };
        delBtn.Click += async (_, _) =>
        {
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = $"删除内容检测任务「{t.Name}」？",
                Content = new TextBlock { Text = "将同时停止运行中的任务；可选择同时删除该任务的截图、录像、历史记录与相关报警，或仅删除任务、保留已保存的文件。", TextWrapping = TextWrapping.Wrap, Foreground = Ui.Soft },
                PrimaryButtonText = "删除任务和文件", SecondaryButtonText = "仅删除任务", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
            };
            var r = await dlg.ShowThemedAsync();
            if (r == ContentDialogResult.None) return;
            try { app.ContentEngine?.Stop(t.Id); } catch { }
            app.Store.DeleteContentTask(t.Id, r == ContentDialogResult.Primary);
            Refresh();
        };
        btns.Children.Add(startBtn); btns.Children.Add(editBtn); btns.Children.Add(histBtn); btns.Children.Add(delBtn);
        Grid.SetColumn(btns, 1);
        root.Children.Add(btns);
        card.Child = root;
        return card;
    }

    private async void New_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance; if (app == null) return;
        try
        {
            var dlg = new ContentTaskEditorDialog(null) { XamlRoot = XamlRoot };
            if (await dlg.ShowThemedAsync() != ContentDialogResult.Primary || dlg.ResultTask == null) return;
            app.Store.AddOrUpdateContentTask(dlg.ResultTask);
            Refresh();
            ShowNotice($"已创建内容检测任务「{dlg.ResultTask.Name}」，点击「开始」运行。", InfoBarSeverity.Success);
            if (dlg.JustEnabledTimetableDuty)
                await Ui.ShowTimetableDutyHintAsync(this);
        }
        catch (Exception ex) { ShowNotice("创建失败：" + ex.Message, InfoBarSeverity.Error); }
    }
}
