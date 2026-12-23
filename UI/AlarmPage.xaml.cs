using Guanlan.Models;
using Guanlan.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Guanlan.UI;

public sealed partial class AlarmPage : Page
{
    private bool _subscribed;
    private bool _init;
    private int _displayLimit = 150;

    public AlarmPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        NoticeBar.Closed += (_, _) => NoticeBar.IsOpen = false;
        // 初始化类别筛选
        CategoryFilter.Items.Add(new ComboBoxItem { Content = "监测提醒（遮挡/离线/断流）", Tag = "Alert" });
        CategoryFilter.Items.Add(new ComboBoxItem { Content = "发现人员", Tag = "Person" });
        CategoryFilter.Items.Add(new ComboBoxItem { Content = "内容检测 · 疑似娱乐网站", Tag = "Entertainment" });
        CategoryFilter.Items.Add(new ComboBoxItem { Content = "内容检测 · 黑名单命中", Tag = "Blacklist" });
        foreach (var (_, key, label) in BehaviorUtil.Categories)
            CategoryFilter.Items.Add(new ComboBoxItem { Content = label, Tag = key });
        SourceFilter.SelectedIndex = 0;
        CategoryFilter.SelectedIndex = 0;
        StatusFilter.SelectedIndex = 0;
        _init = true;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed && App.Instance != null)
        {
            _subscribed = true;
            App.Instance.Store.AlarmsChanged += OnExternalChange;
            App.Instance.EngineStateUiChanged += OnExternalChange;
        }
        RefreshAll();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed) return;
        _subscribed = false;
        var app = App.Instance;
        if (app == null) return;
        app.Store.AlarmsChanged -= OnExternalChange;
        app.EngineStateUiChanged -= OnExternalChange;
    }

    private void OnExternalChange()
    {
        if (DispatcherQueue.HasThreadAccess) RefreshAll();
        else DispatcherQueue.TryEnqueue(RefreshAll);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshAll();
    private void Filter_Changed(object sender, SelectionChangedEventArgs e) { if (_init) RefreshAll(); }

    private void ShowNotice(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        NoticeBar.Severity = severity;
        NoticeBar.Message = message;
        NoticeBar.IsOpen = true;
    }

    private void RefreshAll()
    {
        if (App.Instance?.Store == null || AlarmList == null) return;
        var all = App.Instance.Store.SnapshotAlarms();
        string src = (SourceFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        string cat = (CategoryFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        string st = (StatusFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var list = all.Where(a =>
            (src == "" || a.Source == src) &&
            (cat == "" || string.Equals(a.Category, cat, StringComparison.OrdinalIgnoreCase)) &&
            (st == "" || (st == "acked" ? a.Acknowledged : !a.Acknowledged))).ToList();
        int open = all.Count(a => !a.Acknowledged);
        CountText.Text = $"共 {all.Count} 条报警，未处理 {open} 条，当前筛选 {list.Count} 条";
        SummaryText.Text = $"汇总屏幕监控、摄像头监控与实时检测的行为报警（打架、翻越、抛掷、进入等）与监测提醒（遮挡/离线/断流等）。未处理报警 {open} 条。";
        AlarmList.Children.Clear();
        var shown = list.Take(_displayLimit).ToList();
        EmptyState.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AlarmList.Visibility = shown.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var a in shown) AlarmList.Children.Add(BuildCard(a));
        if (list.Count > shown.Count)
            AlarmList.Children.Add(new TextBlock
            {
                Text = $"仅显示最近 {shown.Count} 条（共 {list.Count} 条），可使用上方筛选缩小范围。",
                FontSize = 12, Foreground = Ui.Muted, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0)
            });
    }

    private static TextBlock Txt(string text, double size, Brush fg, bool bold = false, bool wrap = false) => new()
    {
        Text = text, FontSize = size, Foreground = fg,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis
    };

    private Border BuildCard(AlarmRecord a)
    {
        var store = App.Instance.Store;
        var card = new Border
        {
            Style = (Style)Application.Current.Resources["CardBorderStyle"],
            Padding = new Thickness(12),
            Opacity = a.Acknowledged ? 0.72 : 1.0
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 缩略图（若有）
        string thumbAbs = AppPaths.ToAbs(a.Thumbnail);
        FrameworkElement left;
        if (!string.IsNullOrEmpty(a.Thumbnail) && System.IO.File.Exists(thumbAbs))
        {
            var img = new Image { Width = 120, Height = 68, Stretch = Stretch.UniformToFill };
            try { img.Source = Ui.LoadBitmap(thumbAbs, 240); } catch { }
            var btn = new Button
            {
                Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Width = 120, Height = 68, VerticalAlignment = VerticalAlignment.Top, Content = img
            };
            ToolTipService.SetToolTip(btn, "点击在文件夹中查看截图/视频");
            btn.Click += (_, _) => Ui.OpenInExplorer(thumbAbs);
            left = btn;
        }
        else
        {
            var icon = new FontIcon { Glyph = a.Category == "Alert" ? "\uE7BA" : "\uE72E", FontSize = 26, Foreground = a.Acknowledged ? Ui.Muted : Ui.Warn, Width = 46, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            left = new Border { Width = 74, Height = 68, CornerRadius = new CornerRadius(6), Background = Ui.SubtleFill, Child = icon };
        }
        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        var info = new StackPanel { Spacing = 6, Margin = new Thickness(12, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        // 来源标签
        var srcBg = a.Source == "content" ? Ui.Brush(192, 132, 252, 36) : a.Source == "live" ? Ui.Brush(56, 189, 248, 36) : a.Source == "camera" ? Ui.Brush(74, 222, 128, 32) : Ui.Brush(251, 191, 36, 34);
        var srcFg = a.Source == "content" ? Ui.Brush(192, 132, 252) : a.Source == "live" ? Ui.Accent : a.Source == "camera" ? Ui.Good : Ui.Warn;
        var srcChip = new Border { Background = srcBg, CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 2, 7, 3) };
        srcChip.Child = new TextBlock { Text = a.SourceLabel, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = srcFg };
        titleRow.Children.Add(srcChip);
        // 行为/类别标签
        var catChip = new Border { Background = Ui.SubtleFill, CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 2, 8, 3) };
        var catColor = a.Category == "Alert" ? Ui.Warn : a.Category == "Person" ? Ui.Accent : (a.Category is "Fight" or "Cross" or "Throw" or "Fall" or "Climb" ? Ui.Bad : Ui.Light);
        catChip.Child = new TextBlock { Text = a.CategoryLabel, FontSize = 11.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = catColor };
        titleRow.Children.Add(catChip);
        titleRow.Children.Add(Txt(a.TaskName, 15.5, Ui.Light, true));
        titleRow.Children.Add(Txt(a.Time.ToString("yyyy-MM-dd HH:mm:ss"), 12.5, Ui.Muted));
        if (a.Acknowledged)
        {
            var ackChip = new Border { Background = Ui.Brush(74, 222, 128, 30), CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 2, 7, 3) };
            ackChip.Child = new TextBlock { Text = "已处理", FontSize = 11, Foreground = Ui.Good };
            titleRow.Children.Add(ackChip);
        }
        info.Children.Add(titleRow);
        info.Children.Add(Txt(a.Detail, 12.5, Ui.Soft, wrap: true));
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var actions = new StackPanel { Orientation = Orientation.Vertical, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        var ackBtn = new Button
        {
            Content = a.Acknowledged ? "标为未处理" : "标记已处理",
            FontSize = 12, Padding = new Thickness(10, 5, 10, 5), MinWidth = 92,
            CornerRadius = new CornerRadius(5)
        };
        ackBtn.Click += (_, _) =>
        {
            store.SetAlarmAcknowledged(a.Id, !a.Acknowledged);
            ShowNotice(a.Acknowledged ? "已将该报警标记为未处理。" : "已将该报警标记为已处理。", InfoBarSeverity.Success);
        };
        actions.Children.Add(ackBtn);

        var delBtn = new Button { Content = "删除", FontSize = 12, Padding = new Thickness(10, 5, 10, 5), MinWidth = 92, CornerRadius = new CornerRadius(5), Foreground = Ui.Bad };
        delBtn.Click += (_, _) =>
        {
            store.RemoveAlarm(a.Id);
            ShowNotice("已删除该条报警记录。", InfoBarSeverity.Informational);
        };
        actions.Children.Add(delBtn);

        if (!string.IsNullOrEmpty(a.Thumbnail))
        {
            var openBtn = new Button { Content = "打开文件", FontSize = 12, Padding = new Thickness(10, 5, 10, 5), MinWidth = 92, CornerRadius = new CornerRadius(5) };
            openBtn.Click += (_, _) => Ui.OpenInExplorer(thumbAbs);
            actions.Children.Add(openBtn);
        }
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);
        card.Child = grid;
        return card;
    }

    private void AckAll_Click(object sender, RoutedEventArgs e)
    {
        int n = App.Instance.Store.MarkAllAlarmsAcknowledged();
        ShowNotice(n > 0 ? $"已将 {n} 条未处理报警标记为已处理。" : "当前没有未处理的报警。", n > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Informational);
    }

    private void ClearAcked_Click(object sender, RoutedEventArgs e)
    {
        int n = App.Instance.Store.ClearAcknowledgedAlarms();
        ShowNotice(n > 0 ? $"已清除 {n} 条已处理报警。" : "当前没有已处理的报警可清除。", InfoBarSeverity.Informational);
    }
}
