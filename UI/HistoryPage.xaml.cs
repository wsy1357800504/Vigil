using System.IO;
using System.Security.Cryptography;
using Guanlan.Models;
using Guanlan.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Guanlan.UI;

public sealed partial class HistoryPage : Page
{
    private bool _subscribed;
    private bool _settingFilter;
    private int _displayLimit = 60;
    private string _selectedFilterId = "";
    private string _selectedBehavior = "";
    private string _mode = "screen"; // "screen" | "camera" | "live" | "content"

    public HistoryPage()
    {
        InitializeComponent();
        _settingFilter = true;
        try
        {
            BehaviorFilter.Items.Add(new ComboBoxItem { Content = "全部行为/类别", Tag = "" });
            BehaviorFilter.Items.Add(new ComboBoxItem { Content = "监测提醒（遮挡/离线/断流）", Tag = "Alert" });
            BehaviorFilter.Items.Add(new ComboBoxItem { Content = "发现人员", Tag = "Person" });
            BehaviorFilter.Items.Add(new ComboBoxItem { Content = "内容检测 · 疑似娱乐网站", Tag = "Entertainment" });
            BehaviorFilter.Items.Add(new ComboBoxItem { Content = "内容检测 · 黑名单命中", Tag = "Blacklist" });
            foreach (var (_, key, label) in BehaviorUtil.Categories)
                BehaviorFilter.Items.Add(new ComboBoxItem { Content = "行为 · " + label, Tag = key });
            BehaviorFilter.SelectedIndex = 0;
        }
        finally { _settingFilter = false; }
        if (App.IsLiteEdition)
        {
            ModeCameraBtn.Visibility = Visibility.Collapsed;
            ModeLiveBtn.Visibility = Visibility.Collapsed;
            ModeContentBtn.Visibility = Visibility.Collapsed;
            OpenPkgButton.Visibility = Visibility.Collapsed;
            SummaryText.Text = "屏幕监控触发记录；可回放短视频、查看截图并导出证据包。";
        }
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        NoticeBar.Closed += (_, _) => { NoticeBar.IsOpen = false; NoticeBar.ActionButton = null; };
    }

    private static bool IsAlertEvent(TriggerEvent ev) =>
        ev.CaptureMode == "画面监测提醒" || ev.CaptureMode == "摄像头监测提醒" || ev.CaptureMode == "实时检测提醒";

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _displayLimit = 60;
        var app = App.Instance;
        if (!_subscribed)
        {
            _subscribed = true;
            app.Store.HistoryChanged += OnExternalChange;
            app.Store.TasksChanged += OnExternalChange;
            if (!App.IsLiteEdition)
            {
                app.Store.CameraHistoryChanged += OnExternalChange;
                app.Store.CameraTasksChanged += OnExternalChange;
                app.Store.LiveHistoryChanged += OnExternalChange;
                app.Store.LiveTasksChanged += OnExternalChange;
                app.Store.ContentHistoryChanged += OnExternalChange;
                app.Store.ContentTasksChanged += OnExternalChange;
            }
        }
        if (!App.IsLiteEdition && app.PendingHistoryKind == "camera")
        {
            _mode = "camera";
            _selectedFilterId = app.PendingCameraHistoryFilter;
            app.PendingCameraHistoryFilter = "";
        }
        else if (!App.IsLiteEdition && app.PendingHistoryKind == "live")
        {
            _mode = "live";
            _selectedFilterId = app.PendingLiveHistoryFilter;
            app.PendingLiveHistoryFilter = "";
        }
        else if (!App.IsLiteEdition && app.PendingHistoryKind == "content")
        {
            _mode = "content";
            _selectedFilterId = app.PendingContentHistoryFilter;
            app.PendingContentHistoryFilter = "";
        }
        app.PendingHistoryKind = "";
        if (App.IsLiteEdition) _mode = "screen";
        SyncModeButtons();
        RefreshAll();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed) return;
        _subscribed = false;
        var app = App.Instance;
        app.Store.HistoryChanged -= OnExternalChange;
        app.Store.TasksChanged -= OnExternalChange;
        app.Store.CameraHistoryChanged -= OnExternalChange;
        app.Store.CameraTasksChanged -= OnExternalChange;
        app.Store.LiveHistoryChanged -= OnExternalChange;
        app.Store.LiveTasksChanged -= OnExternalChange;
        app.Store.ContentHistoryChanged -= OnExternalChange;
        app.Store.ContentTasksChanged -= OnExternalChange;
    }

    private void OnExternalChange()
    {
        if (DispatcherQueue.HasThreadAccess) RefreshAll();
        else DispatcherQueue.TryEnqueue(RefreshAll);
    }

    private void SyncModeButtons()
    {
        if (ModeScreenBtn != null) ModeScreenBtn.IsChecked = _mode == "screen";
        if (ModeCameraBtn != null) ModeCameraBtn.IsChecked = _mode == "camera";
        if (ModeLiveBtn != null) ModeLiveBtn.IsChecked = _mode == "live";
        if (ModeContentBtn != null) ModeContentBtn.IsChecked = _mode == "content";
    }

    private void ModeScreen_Click(object sender, RoutedEventArgs e) => SwitchMode("screen");
    private void ModeCamera_Click(object sender, RoutedEventArgs e) => SwitchMode("camera");
    private void ModeLive_Click(object sender, RoutedEventArgs e) => SwitchMode("live");
    private void ModeContent_Click(object sender, RoutedEventArgs e) => SwitchMode("content");

    private void SwitchMode(string mode)
    {
        _mode = App.IsLiteEdition ? "screen" : (mode == "camera" || mode == "live" || mode == "content" ? mode : "screen");
        _selectedFilterId = "";
        _displayLimit = 60;
        NoticeBar.IsOpen = false;
        NoticeBar.ActionButton = null;
        SyncModeButtons();
        RefreshAll();
    }

    private void BehaviorFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingFilter) return;
        _selectedBehavior = (BehaviorFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        _displayLimit = 60;
        Rebuild();
    }

    private void RefreshAll()
    {
        if (App.Instance?.Store == null) return;
        RefreshFilterOptions();
        Rebuild();
    }

    private void RefreshFilterOptions()
    {
        var store = App.Instance.Store;
        bool camera = _mode == "camera";
        bool live = _mode == "live";
        bool content = _mode == "content";
        var names = content
            ? store.SnapshotContentTasks().Select(t => (t.Id, t.Name)).ToList()
            : live
            ? store.SnapshotLiveTasks().Select(t => (t.Id, t.Name)).ToList()
            : camera
                ? store.SnapshotCameraTasks().Select(t => (t.Id, t.Name)).ToList()
                : store.SnapshotTasks().Select(t => (t.Id, t.Name)).ToList();
        if (!string.IsNullOrEmpty(_selectedFilterId) && names.All(t => t.Id != _selectedFilterId))
            _selectedFilterId = "";

        _settingFilter = true;
        try
        {
            TaskFilter.Items.Clear();
            TaskFilter.Items.Add(new ComboBoxItem { Content = live ? "全部实时检测任务" : content ? "全部内容检测任务" : camera ? "全部摄像头任务" : "全部屏幕任务", Tag = "" });
            int selectedIndex = 0, idx = 1;
            foreach (var t in names)
            {
                TaskFilter.Items.Add(new ComboBoxItem { Content = t.Name, Tag = t.Id });
                if (t.Id == _selectedFilterId) selectedIndex = idx;
                idx++;
            }
            TaskFilter.SelectedIndex = selectedIndex;
        }
        finally { _settingFilter = false; }
    }

    private void TaskFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingFilter) return;
        _selectedFilterId = (TaskFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        _displayLimit = 60;
        Rebuild();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshAll();
        ShowNotice("列表已刷新。");
    }

    private void ShowNotice(string message, InfoBarSeverity severity = InfoBarSeverity.Informational, string? actionText = null, Action? action = null)
    {
        NoticeBar.Severity = severity;
        NoticeBar.Message = message;
        if (actionText != null && action != null)
        {
            var btn = new Button { Content = actionText };
            btn.Click += (_, _) => action();
            NoticeBar.ActionButton = btn;
        }
        else
        {
            NoticeBar.ActionButton = null;
        }
        NoticeBar.IsOpen = true;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var store = App.Instance.Store;
        bool camera = _mode == "camera";
        bool live = _mode == "live";
        bool content = _mode == "content";
        var all = content ? store.SnapshotContentHistory() : live ? store.SnapshotLiveHistory() : camera ? store.SnapshotCameraHistory() : store.SnapshotHistory();
        var list = string.IsNullOrEmpty(_selectedFilterId) ? all : all.Where(ev => ev.TaskId == _selectedFilterId).ToList();
        if (list.Count == 0)
        {
            ShowNotice(content ? "当前筛选下没有可导出的内容检测记录。" : live ? "当前筛选下没有可导出的实时检测记录。" : camera ? "当前筛选下没有可导出的摄像头记录。" : "当前筛选下没有可导出的屏幕记录。", InfoBarSeverity.Warning);
            return;
        }
        string label;
        if (string.IsNullOrEmpty(_selectedFilterId))
            label = content ? "全部内容检测" : live ? "全部实时检测" : camera ? "全部摄像头" : "全部任务";
        else
            label = content ? (store.FindContentTask(_selectedFilterId)?.Name ?? "内容检测任务")
                : camera ? (store.FindCameraTask(_selectedFilterId)?.Name ?? "摄像头任务") : (store.FindTask(_selectedFilterId)?.Name ?? "任务");
        string prefix = content ? "内容检测证据包" : live ? "实时检测证据包" : camera ? "摄像头证据包" : "Guanlan Vigil证据包";

        bool encrypted = false;
        string? passphrase = null;
        // 便携精简版：不提供密码/加密功能，仅导出普通 ZIP
        if (!App.IsLiteEdition)
        {
            // 选择导出方式：普通 ZIP（明文）或加密证据包（.glvpkg，使用密码加密）
            var plainRadio = new RadioButton { Content = "普通 ZIP（明文，便于直接打开/分享；请自行妥善保管）", GroupName = "expmode", IsChecked = true };
            var encRadio = new RadioButton { Content = "加密证据包 .glvpkg（使用打开密码加密；需在本软件「打开加密包」中输入密码解压）", GroupName = "expmode" };
            var pwd1 = new PasswordBox { PlaceholderText = "打开密码（至少 6 位）", Visibility = Visibility.Collapsed };
            var pwd2 = new PasswordBox { PlaceholderText = "再次输入打开密码", Visibility = Visibility.Collapsed };
            var err = new TextBlock { Foreground = Ui.Bad, FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            plainRadio.Checked += (_, _) => { pwd1.Visibility = Visibility.Collapsed; pwd2.Visibility = Visibility.Collapsed; err.Visibility = Visibility.Collapsed; };
            encRadio.Checked += (_, _) => { pwd1.Visibility = Visibility.Visible; pwd2.Visibility = Visibility.Visible; };
            var expPanel = new StackPanel { Spacing = 8 };
            expPanel.Children.Add(plainRadio);
            expPanel.Children.Add(encRadio);
            expPanel.Children.Add(pwd1);
            expPanel.Children.Add(pwd2);
            expPanel.Children.Add(err);
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = "导出证据包", PrimaryButtonText = "导出", CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary, Content = expPanel
            };
            dlg.PrimaryButtonClick += (_, args) =>
            {
                if (encRadio.IsChecked == true)
                {
                    string p = pwd1.Password ?? "";
                    if (p.Length < 6) { args.Cancel = true; err.Text = "加密证据包的打开密码至少 6 位。"; err.Visibility = Visibility.Visible; return; }
                    if (p != (pwd2.Password ?? "")) { args.Cancel = true; err.Text = "两次输入的打开密码不一致。"; err.Visibility = Visibility.Visible; return; }
                    encrypted = true; passphrase = p;
                }
                else { encrypted = false; passphrase = null; }
            };
            if (await dlg.ShowThemedAsync() != ContentDialogResult.Primary) return;
        }

        ExportButton.IsEnabled = false;
        NoticeBar.IsOpen = false;
        try
        {
            ExportResult res = encrypted
                ? await System.Threading.Tasks.Task.Run(() => EvidenceExporter.ExportEncrypted(list, label, passphrase ?? ""))
                : await System.Threading.Tasks.Task.Run(() => EvidenceExporter.Export(list, label, prefix));
            ShowNotice(res.Summary, InfoBarSeverity.Success, "打开导出目录", () => Ui.OpenInExplorer(EvidenceExporter.ExportDir));
        }
        catch (Exception ex)
        {
            ShowNotice("导出失败：" + ex.Message, InfoBarSeverity.Error);
        }
        finally { ExportButton.IsEnabled = true; }
    }

    private async void OpenEncryptedPkg_Click(object sender, RoutedEventArgs e)
    {
        if (App.IsLiteEdition) return;
        try
        {
            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Instance.MainWindow));
            picker.FileTypeFilter.Add(".glvpkg");
            var file = await picker.PickSingleFileAsync();
            if (file == null) return;
            var pwd = new PasswordBox { PlaceholderText = "打开密码" };
            var err = new TextBlock { Foreground = Ui.Bad, FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock { Text = "输入导出时设置的打开密码，解密并解压到「导出」目录：\n" + file.Name, TextWrapping = TextWrapping.Wrap, Foreground = Ui.Soft, FontSize = 12.5 });
            panel.Children.Add(pwd);
            panel.Children.Add(err);
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = "打开加密证据包", PrimaryButtonText = "解密并解压", CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary, Content = panel
            };
            if (await dlg.ShowThemedAsync() != ContentDialogResult.Primary) return;
            string pass = pwd.Password ?? "";
            try
            {
                string dir = await System.Threading.Tasks.Task.Run(() => EvidenceExporter.OpenEncryptedPackage(file.Path, pass, out _));
                ShowNotice("已解密并解压加密证据包 → " + dir, InfoBarSeverity.Success, "打开解密目录", () => Ui.OpenInExplorer(dir));
            }
            catch (CryptographicException)
            {
                ShowNotice("打开加密证据包失败：密码不正确或文件已损坏。", InfoBarSeverity.Error);
            }
        }
        catch (Exception ex)
        {
            ShowNotice("打开加密证据包失败：" + ex.Message, InfoBarSeverity.Error);
        }
    }

    private void OpenDataDir_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        Ui.OpenInExplorer(AppPaths.DataDir);
    }

    private void Rebuild()
    {
        var store = App.Instance.Store;
        var settings = store.Settings;
        bool camera = _mode == "camera";
        bool live = _mode == "live";
        bool content = _mode == "content";
        var all = content ? store.SnapshotContentHistory() : live ? store.SnapshotLiveHistory() : camera ? store.SnapshotCameraHistory() : store.SnapshotHistory();
        IEnumerable<TriggerEvent> query = all;
        if (!string.IsNullOrEmpty(_selectedFilterId)) query = query.Where(ev => ev.TaskId == _selectedFilterId);
        if (!string.IsNullOrEmpty(_selectedBehavior))
        {
            string bf = _selectedBehavior;
            if (bf == "Alert") query = query.Where(IsAlertEvent);
            else if (bf == "Person") query = query.Where(ev => string.IsNullOrEmpty(ev.Behavior) && (ev.Reason.Contains("发现人员") || ev.DetectionMode.Contains("AI 人形") || ev.DetectionMode.Contains("检测人")));
            else query = query.Where(ev => string.Equals(ev.Behavior, bf, StringComparison.OrdinalIgnoreCase));
        }
        var filtered = query.ToList();

        string filterName = live ? "全部实时检测任务" : content ? "全部内容检测任务" : camera ? "全部摄像头任务" : "全部屏幕任务";
        if (!string.IsNullOrEmpty(_selectedFilterId))
        {
            var name = content ? store.FindContentTask(_selectedFilterId)?.Name : live ? store.FindLiveTask(_selectedFilterId)?.Name : camera ? store.FindCameraTask(_selectedFilterId)?.Name : store.FindTask(_selectedFilterId)?.Name;
            if (name != null) filterName = name;
        }
        if (!string.IsNullOrEmpty(_selectedBehavior))
        {
            string bLabel = _selectedBehavior == "Alert" ? "监测提醒" : _selectedBehavior == "Person" ? "发现人员" : BehaviorUtil.Label(_selectedBehavior);
            filterName += " · 行为筛选：" + bLabel;
        }
        string policy = settings.CleanupEnabled
            ? $"自动清理：保留 {settings.KeepDays} 天、每个任务最多 {settings.MaxFilesPerTask} 个文件"
            : "自动清理：已关闭";
        SummaryText.Text = $"{filterName} · 共 {filtered.Count} 条记录（按时间倒序）· {policy}";

        EventList.Children.Clear();
        if (filtered.Count == 0)
        {
            EmptyState.Visibility = Visibility.Visible;
            EmptyHint.Text = !string.IsNullOrEmpty(_selectedBehavior)
                ? "当前筛选下没有该行为类别的记录。"
                : string.IsNullOrEmpty(_selectedFilterId)
                    ? (content ? "开始内容检测后，黑名单命中或疑似娱乐网站时会在这里生成记录。" : live ? "开始实时检测后，检测到人员/危险行为或画面异常时会在这里生成记录。" : camera ? "开始摄像头检测后，检测到画面移动/人员或画面异常时会在这里生成记录。" : "开始屏幕监控后，检测到人员或画面变化时会自动生成记录。")
                    : (content ? "该内容检测任务还没有触发记录。" : live ? "该实时检测任务还没有触发记录。" : camera ? "该摄像头任务还没有触发记录。" : "该任务还没有触发记录。");
            return;
        }
        EmptyState.Visibility = Visibility.Collapsed;

        foreach (var ev in filtered.Take(_displayLimit))
            EventList.Children.Add(BuildEventCard(ev));
        int remain = filtered.Count - _displayLimit;
        if (remain > 0)
        {
            var more = new Button
            {
                Content = $"显示更多（还有 {remain} 条）",
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 8),
                Padding = new Thickness(18, 8, 18, 8)
            };
            more.Click += (_, _) => { _displayLimit += 60; Rebuild(); };
            EventList.Children.Add(more);
        }
    }

    private static TextBlock Txt(string text, double size, Brush fg, bool bold = false, bool wrap = false) => new()
    {
        Text = text, FontSize = size, Foreground = fg,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis
    };

    private Border BuildEventCard(TriggerEvent ev)
    {
        var card = new Border
        {
            Style = (Style)Application.Current.Resources["CardBorderStyle"],
            Padding = new Thickness(12)
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(132) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var thumbBtn = new Button
        {
            Padding = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0), Width = 120, Height = 72, VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Left, Content = BuildThumbnail(ev)
        };
        ToolTipService.SetToolTip(thumbBtn, "点击查看大图/内置播放器");
        thumbBtn.Click += async (_, _) => { try { await TasksPage.ShowEventPreviewAsync(ev, XamlRoot); } catch { } };
        Grid.SetColumn(thumbBtn, 0);
        grid.Children.Add(thumbBtn);

        var info = new StackPanel { Spacing = 4, Margin = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        var l1 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        l1.Children.Add(Txt(ev.TaskName, 15, Ui.Light, true));
        l1.Children.Add(Txt(ev.Time.ToString("yyyy-MM-dd HH:mm:ss") + (string.IsNullOrEmpty(ev.TimeSource) ? "" : $"  [{ev.TimeSource}]"), 12.5, Ui.Soft));
        if (!string.IsNullOrEmpty(ev.BehaviorLabel))
        {
            bool danger = ev.Behavior is "Fight" or "Cross" or "Throw" or "Fall" or "Climb" or "Run";
            var bc = new Border
            {
                Background = Ui.Brush(danger ? (byte)248 : (byte)56, danger ? (byte)113 : (byte)189, danger ? (byte)113 : (byte)248, 40),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 1, 7, 3), VerticalAlignment = VerticalAlignment.Center
            };
            bc.Child = new TextBlock { Text = "行为 · " + ev.BehaviorLabel, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = danger ? Ui.Bad : Ui.Accent };
            l1.Children.Add(bc);
        }
        info.Children.Add(l1);

        string score = ev.Score > 0 ? $"  ·  强度 {ev.Score:0.00}" : "";
        info.Children.Add(Txt($"{ev.Reason}{score}  ·  {ev.DetectionMode}  ·  {ev.CaptureMode}", 12.5, Ui.Soft));

        string files;
        bool alert = IsAlertEvent(ev);
        if (alert)
        {
            files = "提醒：" + (string.IsNullOrWhiteSpace(ev.Note) ? "监控画面长时间无变化，可能视频卡死或断流" : ev.Note);
        }
        else
        {
            var parts = new List<string>();
            if (ev.Files.Count > 0) parts.Add($"{ev.Files.Count} 张截图");
            if (!string.IsNullOrEmpty(ev.TimeImage)) parts.Add("1 张时间区域截图");
            if (!string.IsNullOrEmpty(ev.Video))
            {
                string scope = ev.CaptureMode.Contains("全屏") ? "全屏短视频（MP4）" : "短视频（MP4）";
                parts.Add("1 段" + scope);
            }
            if (parts.Count == 0) files = "仅记录触发时间，未保存图片/视频";
            else files = "文件：" + string.Join("、", parts);
            if (ev.TimeOverlay) files += "  ·  时间条已合并到画面";
        }
        if (!string.IsNullOrWhiteSpace(ev.Note) && !alert) files += "  ·  备注：" + ev.Note;
        info.Children.Add(Txt(files, 12, Ui.Muted));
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
        var viewBtn = MakeBtn("查看", true);
        viewBtn.Click += async (_, _) => { try { await TasksPage.ShowEventPreviewAsync(ev, XamlRoot); } catch { } };
        row1.Children.Add(viewBtn);

        if (!string.IsNullOrEmpty(ev.Video))
        {
            var playBtn = MakeBtn("播放视频");
            playBtn.Click += async (_, _) => { try { await TasksPage.ShowEventPreviewAsync(ev, XamlRoot); } catch { } };
            row1.Children.Add(playBtn);
        }
        actions.Children.Add(row1);

        var row2 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        var folderBtn = MakeBtn("打开文件夹");
        folderBtn.Click += (_, _) =>
        {
            string? target = null;
            if (!string.IsNullOrEmpty(ev.Video) && File.Exists(AppPaths.ToAbs(ev.Video))) target = AppPaths.ToAbs(ev.Video);
            if (target == null)
            {
                foreach (var f in ev.Files)
                {
                    var abs = AppPaths.ToAbs(f);
                    if (File.Exists(abs)) { target = abs; break; }
                }
            }
            if (target == null && !string.IsNullOrEmpty(ev.TimeImage) && File.Exists(AppPaths.ToAbs(ev.TimeImage))) target = AppPaths.ToAbs(ev.TimeImage);
            if (target == null && !string.IsNullOrEmpty(ev.Thumbnail) && File.Exists(AppPaths.ToAbs(ev.Thumbnail))) target = AppPaths.ToAbs(ev.Thumbnail);
            if (target == null) Ui.OpenInExplorer(AppPaths.DataDir);
            else Ui.OpenInExplorer(target);
        };
        row2.Children.Add(folderBtn);

        var removeBtn = MakeBtn("移除记录");
        removeBtn.Foreground = Ui.Bad;
        removeBtn.Click += (_, _) =>
        {
            if (_mode == "content") App.Instance.Store.RemoveContentEvent(ev.Id);
            else if (_mode == "live") App.Instance.Store.RemoveLiveEvent(ev.Id);
            else App.Instance.Store.RemoveEvent(ev.Id);
            ShowNotice("已移除该条历史记录（已保存的截图/视频文件仍保留，可在清理时自动删除）。");
        };
        row2.Children.Add(removeBtn);
        actions.Children.Add(row2);

        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        card.Child = grid;
        return card;
    }

    private UIElement BuildThumbnail(TriggerEvent ev)
    {
        var container = new Grid { Width = 120, Height = 72, Background = Ui.Brush(8, 13, 24), CornerRadius = new CornerRadius(6) };
        var bmp = Ui.LoadBitmap(AppPaths.ToAbs(ev.Thumbnail), 260);
        if (bmp != null)
        {
            container.Children.Add(new Image { Source = bmp, Stretch = Stretch.UniformToFill, Width = 120, Height = 72 });
            if (!string.IsNullOrEmpty(ev.Video))
            {
                var badge = new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                    Background = Ui.Brush(8, 13, 24, 200), CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 1, 5, 2), Margin = new Thickness(0, 0, 5, 5)
                };
                badge.Child = new TextBlock { Text = "▶ 视频", FontSize = 10, Foreground = Ui.Good };
                container.Children.Add(badge);
            }
            else if (!string.IsNullOrEmpty(ev.TimeImage) && ev.Files.Count == 0)
            {
                var badge = new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                    Background = Ui.Brush(8, 13, 24, 200), CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 1, 5, 2), Margin = new Thickness(0, 0, 5, 5)
                };
                badge.Child = new TextBlock { Text = "时间截图", FontSize = 10, Foreground = Ui.Accent };
                container.Children.Add(badge);
            }
            return container;
        }
        bool alert = IsAlertEvent(ev);
        var ph = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 3 };
        ph.Children.Add(new FontIcon { Glyph = alert ? "\uE7BA" : (ev.IsTimeOnly ? "\uE823" : "\uE722"), FontSize = 19, Foreground = alert ? Ui.Warn : Ui.GrayDot, HorizontalAlignment = HorizontalAlignment.Center });
        ph.Children.Add(new TextBlock { Text = alert ? "画面提醒" : (ev.IsTimeOnly ? ev.Time.ToString("HH:mm:ss") : "文件已清理"), FontSize = 10, Foreground = Ui.GrayDot, HorizontalAlignment = HorizontalAlignment.Center });
        container.Children.Add(ph);
        return container;
    }
}
