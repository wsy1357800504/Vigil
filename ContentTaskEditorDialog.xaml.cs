using Guanlan.Core;
using Guanlan.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Guanlan.UI;

public sealed partial class ContentTaskEditorDialog : ContentDialog
{
    private readonly ContentTask? _editing;
    private bool _warnShown;
    private bool _loading = true;
    private int _lastRecogIdx;
    public ContentTask? ResultTask { get; private set; }

    public ContentTaskEditorDialog(ContentTask? editing)
    {
        InitializeComponent();
        _editing = editing;
        Title = editing == null ? "新建内容检测任务" : "编辑内容检测任务";

        // 摄像头列表
        try
        {
            var devs = CameraDevices.Probe();
            foreach (var d in devs) CameraBox.Items.Add(new ComboBoxItem { Content = d.Display, Tag = d.Index });
        }
        catch { }
        if (CameraBox.Items.Count == 0) CameraBox.Items.Add(new ComboBoxItem { Content = "摄像头 1（未检测到设备时尝试打开）", Tag = 0 });
        foreach (var ct in App.Instance?.Store.SnapshotCameraTasks() ?? new List<CameraTask>())
            LinkedCameraBox.Items.Add(new ComboBoxItem { Content = ct.Name, Tag = ct.Id });
        if (LinkedCameraBox.Items.Count == 0) LinkedCameraBox.Items.Add(new ComboBoxItem { Content = "（暂无摄像头检测任务）", Tag = "" });

        var t = editing ?? new ContentTask();
        NameBox.Text = t.Name;
        ScanTitleChk.IsChecked = t.ScanWindowTitle; ScanProcChk.IsChecked = t.ScanProcessName; ScanUrlChk.IsChecked = t.ScanBrowserUrl; ScanOcrChk.IsChecked = t.ScanOcr;
        PresetChk.IsChecked = t.UseBuiltinPresets; SiteListBox.Text = t.SiteBlacklist; AppListBox.Text = t.AppBlacklist; EntKeywordsBox.Text = t.EntertainmentKeywords;
        RecogBox.SelectedIndex = (int)t.RecognitionMode; IntervalBox.Value = Math.Clamp(t.CheckIntervalSeconds, 2, 3600); CooldownBox.Value = Math.Clamp(t.CooldownSeconds, 0, 3600);
        CaptureChk.IsChecked = t.CaptureScreenshot; RecordChk.IsChecked = t.RecordCamera;
        RecordModeBox.SelectedIndex = (int)t.RecordMode; MirrorChk.IsChecked = t.MirrorHorizontal;
        AfterLeaveBox.Value = t.AfterLeaveSeconds; MaxRecordBox.Value = t.MaxRecordSeconds;
        SoundChk.IsChecked = t.SoundEnabled; NotifyChk.IsChecked = t.NotificationEnabled; AlarmChk.IsChecked = t.AlarmRecordEnabled;
        ScheduleChk.IsChecked = t.ScheduleEnabled; HolidayRunChk.IsChecked = t.SchedulePeriods.FirstOrDefault()?.HolidayRun == true;
        TimetableDutyChk.IsChecked = t.TimetableDutyEnabled;
        TimetableDutyPanel.IsEnabled = t.TimetableDutyEnabled;
        DutyStopBeforeBox.Value = Math.Clamp(t.DutyStopBeforeClassMinutes, 0, 120);
        DutyStartAfterBox.Value = Math.Clamp(t.DutyStartAfterSchoolMinutes, 0, 240);
        var p = t.SchedulePeriods.FirstOrDefault();
        StartBox.Text = p?.Start ?? "08:00"; StopBox.Text = p?.Stop ?? "18:00";
        var days = p?.Days ?? new[] { true, true, true, true, true, true, true };
        DaySun.IsChecked = days[0]; DayMon.IsChecked = days[1]; DayTue.IsChecked = days[2]; DayWed.IsChecked = days[3]; DayThu.IsChecked = days[4]; DayFri.IsChecked = days[5]; DaySat.IsChecked = days[6];
        NoteBox.Text = t.Note;

        // 选择摄像头
        int selIdx = 0; bool found = false;
        for (int i = 0; i < CameraBox.Items.Count; i++)
            if (CameraBox.Items[i] is ComboBoxItem ci && ci.Tag is int idx && idx == t.CameraIndex) { selIdx = i; found = true; break; }
        if (!found && t.RecordMode == ContentRecordMode.OwnCamera && t.CameraIndex >= 0)
        {
            CameraBox.Items.Add(new ComboBoxItem { Content = t.CameraName + "（已保存）", Tag = t.CameraIndex });
            selIdx = CameraBox.Items.Count - 1;
        }
        CameraBox.SelectedIndex = selIdx;
        for (int i = 0; i < LinkedCameraBox.Items.Count; i++)
            if (LinkedCameraBox.Items[i] is ComboBoxItem ci && (ci.Tag as string) == t.LinkedCameraTaskId) { LinkedCameraBox.SelectedIndex = i; break; }
        if (LinkedCameraBox.SelectedIndex < 0) LinkedCameraBox.SelectedIndex = 0;

        UpdateModeUi();
        _lastRecogIdx = RecogBox.SelectedIndex;
        OnlineWarn.IsOpen = t.RecognitionMode == EntertainmentRecognitionMode.OnlineAi;
        _warnShown = t.RecognitionMode == EntertainmentRecognitionMode.OnlineAi;
        _confirmedOnline = t.RecognitionMode == EntertainmentRecognitionMode.OnlineAi;
        _loading = false;
    }

    private async void RecogBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OnlineWarn == null || _loading) return;
        OnlineWarn.IsOpen = RecogBox.SelectedIndex == 2;
        if (RecogBox.SelectedIndex == 2)
        {
            if (_confirmedOnline) return;
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = "联网警告",
                Content = new TextBlock
                {
                    Text = "你选择了「联网 AI 视觉识别」：任务运行时会按检测间隔把屏幕截图上传到你在「偏好设置 → 内容检测与联网 AI」中配置的第三方接口，可能泄露屏幕上的隐私或敏感内容。\n\n确定继续使用联网识别吗？",
                    TextWrapping = TextWrapping.Wrap, FontSize = 13
                },
                PrimaryButtonText = "我已了解风险，继续", CloseButtonText = "改用离线识别", DefaultButton = ContentDialogButton.Close
            };
            var r = await confirm.ShowThemedAsync();
            if (r == ContentDialogResult.Primary)
            {
                _confirmedOnline = true; _lastRecogIdx = 2; OnlineWarn.IsOpen = true;
            }
            else
            {
                _loading = true;
                RecogBox.SelectedIndex = _lastRecogIdx == 2 ? 1 : Math.Max(0, _lastRecogIdx);
                _loading = false;
                _confirmedOnline = false;
                OnlineWarn.IsOpen = false;
            }
        }
        else
        {
            _confirmedOnline = false; _lastRecogIdx = RecogBox.SelectedIndex;
        }
    }
    private void RecordModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateModeUi();

    private void UpdateModeUi()
    {
        if (CameraBox == null) return;
        bool own = RecordModeBox.SelectedIndex != 1;
        CameraBox.IsEnabled = own; MirrorChk.IsEnabled = own; LinkedCameraBox.IsEnabled = !own;
    }

    private bool DayVal(CheckBox cb) => cb.IsChecked == true;

    private static bool ParseHm(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        var parts = s.Trim().Split(':');
        return parts.Length == 2 && int.TryParse(parts[0], out int h) && int.TryParse(parts[1], out int m) && h >= 0 && h < 24 && m >= 0 && m < 60;
    }

    private void ShowErr(string msg)
    {
        ErrText.Text = msg; ErrText.Visibility = Visibility.Visible;
    }

    private void TimetableDutyChk_Changed(object sender, RoutedEventArgs e)
    {
        bool on = TimetableDutyChk.IsChecked == true;
        TimetableDutyPanel.IsEnabled = on;
        if (on)
        {
            // 课表值守与定时互斥，开启课表值守后关闭定时
            ScheduleChk.IsChecked = false;
        }
    }

    private async void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        ErrText.Visibility = Visibility.Collapsed;
        string name = (NameBox.Text ?? "").Trim();
        if (name.Length == 0) { args.Cancel = true; ShowErr("请填写任务名称。"); return; }
        bool anyMethod = ScanTitleChk.IsChecked == true || ScanProcChk.IsChecked == true || ScanUrlChk.IsChecked == true || ScanOcrChk.IsChecked == true;
        if (!anyMethod && RecogBox.SelectedIndex == 0) { args.Cancel = true; ShowErr("请至少选择一种黑名单识别方式（窗口标题 / 进程名 / 地址栏 URL / OCR）。"); return; }
        if (ScheduleChk.IsChecked == true && TimetableDutyChk.IsChecked != true)
        {
            if (!ParseHm(StartBox.Text) || !ParseHm(StopBox.Text)) { args.Cancel = true; ShowErr("定时时间格式应为 HH:mm（例如 08:00）。"); return; }
            bool anyDay = DayVal(DaySun) || DayVal(DayMon) || DayVal(DayTue) || DayVal(DayWed) || DayVal(DayThu) || DayVal(DayFri) || DayVal(DaySat);
            if (!anyDay) { args.Cancel = true; ShowErr("定时至少选择一天（法定节假日由“法定节假日运行”选项单独控制）。"); return; }
        }
        var task = BuildTask(name);
        if (task == null) { args.Cancel = true; return; }
        ResultTask = task;
    }

    private bool _confirmedOnline;
    private bool _pendingConfirmClose;

    private ContentTask? BuildTask(string name)
    {
        int interval = double.IsNaN(IntervalBox.Value) ? 5 : (int)IntervalBox.Value;
        int cooldown = double.IsNaN(CooldownBox.Value) ? 30 : (int)CooldownBox.Value;
        int afterLeave = double.IsNaN(AfterLeaveBox.Value) ? 5 : (int)AfterLeaveBox.Value;
        int maxRec = double.IsNaN(MaxRecordBox.Value) ? 60 : (int)MaxRecordBox.Value;
        int camIdx = 0; string camName = "摄像头 1";
        if (CameraBox.SelectedItem is ComboBoxItem cbi && cbi.Tag is int ci) { camIdx = ci; camName = (cbi.Content as string ?? "摄像头").Split('（')[0]; }
        string linked = (LinkedCameraBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        if (RecordModeBox.SelectedIndex == 1 && string.IsNullOrEmpty(linked) && RecordChk.IsChecked == true)
        {
            ShowErr("请先在「摄像头检测」中创建任务，或改用自带摄像头录像。");
            return null;
        }
        var t = _editing == null ? new ContentTask() : _editing.Clone();
        t.Name = name;
        t.ScanWindowTitle = ScanTitleChk.IsChecked == true; t.ScanProcessName = ScanProcChk.IsChecked == true; t.ScanBrowserUrl = ScanUrlChk.IsChecked == true; t.ScanOcr = ScanOcrChk.IsChecked == true;
        t.UseBuiltinPresets = PresetChk.IsChecked == true; t.SiteBlacklist = SiteListBox.Text ?? ""; t.AppBlacklist = AppListBox.Text ?? ""; t.EntertainmentKeywords = EntKeywordsBox.Text ?? "";
        t.RecognitionMode = (EntertainmentRecognitionMode)Math.Clamp(RecogBox.SelectedIndex, 0, 2);
        t.CheckIntervalSeconds = Math.Clamp(interval, 2, 3600); t.CooldownSeconds = Math.Clamp(cooldown, 0, 3600);
        t.CaptureScreenshot = CaptureChk.IsChecked == true; t.RecordCamera = RecordChk.IsChecked == true;
        t.RecordMode = RecordModeBox.SelectedIndex == 1 ? ContentRecordMode.LinkedCameraTask : ContentRecordMode.OwnCamera;
        t.CameraIndex = camIdx; t.CameraName = camName; t.MirrorHorizontal = MirrorChk.IsChecked == true; t.LinkedCameraTaskId = linked;
        t.AfterLeaveSeconds = Math.Clamp(afterLeave, 0, 120); t.MaxRecordSeconds = Math.Clamp(maxRec, 5, 600);
        t.SoundEnabled = SoundChk.IsChecked == true; t.NotificationEnabled = NotifyChk.IsChecked == true; t.AlarmRecordEnabled = AlarmChk.IsChecked == true;
        t.TimetableDutyEnabled = TimetableDutyChk.IsChecked == true;
        t.DutyStopBeforeClassMinutes = Math.Clamp((int)Math.Round(DutyStopBeforeBox.Value), 0, 120);
        t.DutyStartAfterSchoolMinutes = Math.Clamp((int)Math.Round(DutyStartAfterBox.Value), 0, 240);
        t.ScheduleEnabled = TimetableDutyChk.IsChecked == true ? false : ScheduleChk.IsChecked == true;
        t.SchedulePeriods = new List<CameraSchedulePeriod>
        {
            new()
            {
                Start = (StartBox.Text ?? "08:00").Trim(), Stop = (StopBox.Text ?? "18:00").Trim(),
                Days = new[] { DayVal(DaySun), DayVal(DayMon), DayVal(DayTue), DayVal(DayWed), DayVal(DayThu), DayVal(DayFri), DayVal(DaySat) },
                HolidayRun = HolidayRunChk.IsChecked == true
            }
        };
        t.Note = (NoteBox.Text ?? "").Trim();
        return t;
    }

    /// <summary>本次保存是否首次开启了课表值守（用于弹提示）。</summary>
    public bool JustEnabledTimetableDuty =>
        TimetableDutyChk.IsChecked == true && (_editing == null || !_editing.TimetableDutyEnabled);
}
