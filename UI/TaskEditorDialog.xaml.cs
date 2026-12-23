using Guanlan.Models;
using Guanlan.Native;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Guanlan.UI;

public sealed partial class TaskEditorDialog : ContentDialog
{
    private static readonly DayOfWeek[] DayOrder =
    {
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
        DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday
    };

    private readonly MonitorTask? _editing;
    private readonly ToggleButton[] _dayButtons;
    private MonitorRegion? _region;
    private MonitorRegion? _timeRegion;
    private readonly List<MonitorRegion> _privacyRegions = new();
    public MonitorTask? ResultTask { get; private set; }

    public TaskEditorDialog(MonitorTask? editing)
    {
        InitializeComponent();
        _editing = editing;
        _dayButtons = new[] { DayMon, DayTue, DayWed, DayThu, DayFri, DaySat, DaySun };

        int globalSens = Math.Clamp(App.Instance?.Store.Settings.Sensitivity ?? 60, 0, 100);

        if (editing != null)
        {
            Title = "编辑监控任务";
            NameBox.Text = editing.Name;
            DetectionRadio.SelectedIndex = editing.DetectionMode == DetectionMode.Ai ? 0 : 1;
            _region = editing.Region.Clone();
            _timeRegion = editing.TimeRegion?.Clone();
            CaptureRadio.SelectedIndex = editing.CaptureMode switch
            {
                CaptureMode.FullScreenScreenshot => 1,
                CaptureMode.TimeOnly => 2,
                _ => 0
            };
            VideoSwitch.IsOn = editing.RecordVideo;
            VideoSecondsBox.Value = Math.Clamp(editing.VideoSeconds <= 0 ? 6 : editing.VideoSeconds, 1, 30);
            BurstCountBox.Value = Math.Clamp(editing.BurstCount <= 0 ? 1 : editing.BurstCount, 1, 10);
            BurstIntervalBox.Value = Math.Clamp(editing.BurstIntervalMs, 100, 2000);
            CooldownBox.Value = Math.Clamp(editing.CooldownSeconds, 0, 3600);
            ScheduleSwitch.IsOn = editing.ScheduleEnabled;
            SchedulePanel.IsEnabled = editing.ScheduleEnabled;
            StartPicker.SelectedTime = ParseHm(editing.ScheduleStart, new TimeSpan(9, 0, 0));
            StopPicker.SelectedTime = ParseHm(editing.ScheduleStop, new TimeSpan(18, 0, 0));
            HolidayRunChk.IsChecked = editing.ScheduleHolidayRun;
            for (int i = 0; i < 7; i++) _dayButtons[i].IsChecked = editing.IsDayEnabled(DayOrder[i]);
            NoteBox.Text = editing.Note;
            SoundSwitch.IsOn = editing.SoundEnabled;
            NotifySwitch.IsOn = editing.NotificationEnabled;
            AlarmRecordSwitch.IsOn = editing.AlarmRecordEnabled;
            IgnoreLightSwitch.IsOn = editing.IgnoreLightChanges;

            CustomSensSwitch.IsOn = editing.UseCustomSensitivity;
            CustomSensPanel.IsEnabled = editing.UseCustomSensitivity;
            CustomSensSlider.Value = Math.Clamp(editing.UseCustomSensitivity ? editing.CustomSensitivity : globalSens, 0, 100);
            CustomSensValue.Text = ((int)Math.Round(CustomSensSlider.Value)).ToString();

            SelectByTag(StripLayoutBox, editing.TimeStripLayout.ToString(), 0);
            StripHeightBox.Value = Math.Clamp(editing.TimeStripHeightPercent <= 0 ? 16 : editing.TimeStripHeightPercent, 5, 40);
            SelectByTag(StripColorBox, editing.TimeStripColor, 0);

            ContinuousSwitch.IsOn = editing.ContinuousEnabled;
            ContinuousPanel.IsEnabled = editing.ContinuousEnabled;
            ContinuousHoldBox.Value = Math.Clamp(editing.ContinuousHoldSeconds <= 0 ? 5 : editing.ContinuousHoldSeconds, 1, 120);
            ContinuousMaxBox.Value = Math.Clamp(editing.ContinuousMaxSeconds <= 0 ? 180 : editing.ContinuousMaxSeconds, 5, 3600);
            IntervalShotBox.Value = Math.Clamp(editing.IntervalShotSeconds, 0, 3600);

            _privacyRegions.AddRange((editing.PrivacyRegions ?? new List<MonitorRegion>()).Where(r => r != null && r.IsValid).Select(r => r.Clone()));
            PrivacyModeBox.SelectedIndex = editing.PrivacyMosaic ? 1 : 0;

            FrozenSwitch.IsOn = editing.FrozenCheckEnabled;
            FrozenPanel.IsEnabled = editing.FrozenCheckEnabled;
            FrozenSecondsBox.Value = Math.Clamp(editing.FrozenThresholdSeconds <= 0 ? 30 : editing.FrozenThresholdSeconds, 5, 3600);
            Behavior.LoadFrom(editing.BehaviorEnabled, BehaviorModes.Normalize(editing.BehaviorMode), editing.BehaviorFlags, editing.BehaviorSensitivity, editing.BehaviorDwellSeconds, editing.GuardLinePercent);
        }
        else
        {
            StartPicker.SelectedTime = new TimeSpan(9, 0, 0);
            StopPicker.SelectedTime = new TimeSpan(18, 0, 0);
            foreach (var b in _dayButtons) b.IsChecked = true;
            SoundSwitch.IsOn = true;
            NotifySwitch.IsOn = true;
            AlarmRecordSwitch.IsOn = true;
            IgnoreLightSwitch.IsOn = true;
            CustomSensSwitch.IsOn = false;
            CustomSensPanel.IsEnabled = false;
            CustomSensSlider.Value = globalSens;
            CustomSensValue.Text = globalSens.ToString();
            StripLayoutBox.SelectedIndex = 0;
            StripHeightBox.Value = 16;
            StripColorBox.SelectedIndex = 0;
            ContinuousSwitch.IsOn = false;
            ContinuousPanel.IsEnabled = false;
            ContinuousHoldBox.Value = 5;
            ContinuousMaxBox.Value = 180;
            IntervalShotBox.Value = 0;
            PrivacyModeBox.SelectedIndex = 0;
            FrozenSwitch.IsOn = false;
            FrozenPanel.IsEnabled = false;
            FrozenSecondsBox.Value = 30;
            Behavior.LoadFrom(false, BehaviorModes.Intrusion, (int)Guanlan.Models.BehaviorFlags.All, 60, 8, 65);
        }
        UpdateDetectionDesc();
        UpdateRegionText();
        UpdateTimeRegionText();
        UpdateCaptureDesc();
        UpdatePrivacyText();
        UpdateScheduleWarning();
    }

    private static void SelectByTag(ComboBox box, string? tag, int fallback)
    {
        if (!string.IsNullOrEmpty(tag))
        {
            for (int i = 0; i < box.Items.Count; i++)
            {
                if (box.Items[i] is ComboBoxItem item && string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
                {
                    box.SelectedIndex = i;
                    return;
                }
            }
        }
        box.SelectedIndex = Math.Clamp(fallback, 0, Math.Max(0, box.Items.Count - 1));
    }

    private static string SelectedTag(ComboBox box, string fallback) =>
        (box.SelectedItem as ComboBoxItem)?.Tag as string ?? fallback;

    private static TimeSpan ParseHm(string? text, TimeSpan fallback)
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        var parts = text.Split(':');
        if (parts.Length >= 2 && int.TryParse(parts[0], out int h) && int.TryParse(parts[1], out int m) &&
            h >= 0 && h < 24 && m >= 0 && m < 60)
            return new TimeSpan(h, m, 0);
        return fallback;
    }

    private static string FormatHm(TimeSpan t) => $"{(int)t.TotalHours % 24:00}:{t.Minutes:00}";

    // ---------------- 检测方式与灵敏度 ----------------

    private DetectionMode SelectedDetectionMode => DetectionRadio.SelectedIndex == 0 ? DetectionMode.Ai : DetectionMode.Silhouette;

    private void DetectionRadio_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateDetectionDesc();
    }

    private void UpdateDetectionDesc()
    {
        if (DetectDesc == null) return;
        DetectDesc.Text = SelectedDetectionMode == DetectionMode.Ai
            ? "检测人：使用内置的离线人物识别模型，只在监控区域出现人员时触发（适合门口、前台有人出现时抓拍）。灵敏度默认使用偏好设置中的全局值，也可以在上面为本任务单独设置。"
            : "检测物体移动：使用轻量剪影算法（帧间差分 + HOG 人形辅助），只要监控区域内有物体移动或画面变化就会触发，不限于人；可保持下方「忽略环境光变化」开启，避免灯光突变误触发。";
    }

    private void CustomSensSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (CustomSensPanel != null) CustomSensPanel.IsEnabled = CustomSensSwitch.IsOn;
    }

    private void CustomSensSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (CustomSensValue != null) CustomSensValue.Text = ((int)Math.Round(e.NewValue)).ToString();
    }

    // ---------------- 区域 ----------------

    private void UpdateRegionText()
    {
        if (_region == null || !_region.IsValid)
        {
            RegionText.Text = "尚未选择检测区域";
            RegionText.Foreground = Ui.Muted;
            return;
        }
        string shape = _region.Shape == RegionShape.Polygon ? "多边形" : "矩形";
        RegionText.Text = $"{shape}  {_region.W} × {_region.H} 像素\n左上角 ({_region.X}, {_region.Y})，右下角 ({_region.X + _region.W}, {_region.Y + _region.H})";
        RegionText.Foreground = Ui.Light;
    }

    private void UpdateTimeRegionText()
    {
        bool valid = _timeRegion != null && _timeRegion.IsValid;
        if (!valid)
        {
            TimeRegionText.Text = "未设置时间区域（不添加时间条）";
            TimeRegionText.Foreground = Ui.Muted;
            if (ClearTimeButton != null) ClearTimeButton.IsEnabled = false;
            if (TimeStripPanel != null) TimeStripPanel.IsEnabled = false;
            return;
        }
        string shape = _timeRegion!.Shape == RegionShape.Polygon ? "多边形（按外接矩形裁剪）" : "矩形";
        TimeRegionText.Text = $"{shape}  {_timeRegion.W} × {_timeRegion.H} 像素\n左上角 ({_timeRegion.X}, {_timeRegion.Y})，右下角 ({_timeRegion.X + _timeRegion.W}, {_timeRegion.Y + _timeRegion.H})";
        TimeRegionText.Foreground = Ui.Light;
        if (ClearTimeButton != null) ClearTimeButton.IsEnabled = true;
        if (TimeStripPanel != null) TimeStripPanel.IsEnabled = true;
    }

    private void PickRect_Click(object sender, RoutedEventArgs e)
    {
        HideValidation();
        var r = RegionSelector.Pick("选择检测区域");
        if (r != null)
        {
            _region = r;
            UpdateRegionText();
        }
    }

    private void PickPoly_Click(object sender, RoutedEventArgs e)
    {
        HideValidation();
        var r = RegionSelector.Pick("选择检测区域");
        if (r != null)
        {
            _region = r;
            UpdateRegionText();
        }
    }

    private void PickTime_Click(object sender, RoutedEventArgs e)
    {
        HideValidation();
        var r = RegionSelector.Pick("选择时间区域");
        if (r != null)
        {
            _timeRegion = r;
            UpdateTimeRegionText();
        }
    }

    private void ClearTime_Click(object sender, RoutedEventArgs e)
    {
        _timeRegion = null;
        UpdateTimeRegionText();
    }

    // ---------------- 隐私遮挡 ----------------

    private void UpdatePrivacyText()
    {
        if (PrivacyText == null) return;
        int n = _privacyRegions.Count;
        if (n == 0)
        {
            PrivacyText.Text = "未设置隐私遮挡区域";
            PrivacyText.Foreground = Ui.Muted;
            UndoPrivacyButton.IsEnabled = false;
            ClearPrivacyButton.IsEnabled = false;
            return;
        }
        var parts = _privacyRegions.Take(3).Select(r => $"{r.W}×{r.H}@({r.X},{r.Y})");
        string more = n > 3 ? " …" : "";
        PrivacyText.Text = $"已设置 {n} 个隐私遮挡区域：{string.Join("、", parts)}{more}";
        PrivacyText.Foreground = Ui.Light;
        UndoPrivacyButton.IsEnabled = true;
        ClearPrivacyButton.IsEnabled = true;
    }

    private void AddPrivacy_Click(object sender, RoutedEventArgs e)
    {
        HideValidation();
        var r = RegionSelector.Pick("选择隐私遮挡区域");
        if (r != null)
        {
            _privacyRegions.Add(r);
            UpdatePrivacyText();
        }
    }

    private void UndoPrivacy_Click(object sender, RoutedEventArgs e)
    {
        if (_privacyRegions.Count == 0) return;
        _privacyRegions.RemoveAt(_privacyRegions.Count - 1);
        UpdatePrivacyText();
    }

    private void ClearPrivacy_Click(object sender, RoutedEventArgs e)
    {
        _privacyRegions.Clear();
        UpdatePrivacyText();
    }

    // ---------------- 记录方式与短视频 ----------------

    private void CaptureRadio_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateCaptureDesc();
    }

    private void UpdateCaptureDesc()
    {
        if (CaptureDesc == null) return;
        CaptureDesc.Text = CaptureRadio.SelectedIndex switch
        {
            0 => "每次触发保存检测区域画面；若配置了时间区域，时间区域画面会按下方样式合并到每张截图。",
            1 => "每次触发保存整个屏幕（所有显示器）；如果同时开启短视频录制，短视频也会录制整个屏幕。设置了时间区域时，时间条同样合并到全屏截图和全屏视频。",
            _ => "不保存监控画面截图，只在「事件历史」中记录触发时间与原因；如果配置了时间区域：开启录像时时间条合并到视频，未录像时单独保存一张时间截图。"
        };
        UpdateVideoScopeText();
    }

    private void UpdateVideoScopeText()
    {
        if (VideoScopeText == null) return;
        string scope = CaptureRadio.SelectedIndex switch
        {
            1 => "当前记录方式为「全屏截图」：开启后短视频将录制整个屏幕（全屏）；设置了时间区域时按指定样式合并时间条。最长边 640 像素、5 帧/秒。",
            2 => "当前记录方式为「仅记录触发时间」：开启后短视频录制检测区域画面；设置了时间区域时按指定样式合并时间条。最长边 640 像素、5 帧/秒。",
            _ => "当前记录方式为「监控区域截图」：开启后短视频录制检测区域画面；设置了时间区域时按指定样式合并时间条。最长边 640 像素、5 帧/秒。"
        };
        VideoScopeText.Text = scope;
    }

    private void VideoSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (VideoSecondsBox != null) VideoSecondsBox.IsEnabled = VideoSwitch.IsOn;
        UpdateVideoScopeText();
    }

    private void TestReminder_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance;
        if (app == null) return;
        if (SoundSwitch.IsOn)
        {
            try { NativeMethods.MessageBeep(NativeMethods.MB_ICONEXCLAMATION); } catch { }
        }
        if (NotifySwitch.IsOn)
        {
            string name = string.IsNullOrWhiteSpace(NameBox.Text) ? "当前任务" : NameBox.Text.Trim();
            app.Tray.ShowNotification($"Guanlan Vigil · {name}", "这是一条测试通知：触发监控任务时，会按该任务的「提示音 / 系统通知」开关提醒你。");
        }
        app.ShowNotice(SoundSwitch.IsOn || NotifySwitch.IsOn
            ? "已按当前任务的提醒开关发送测试效果" + (SoundSwitch.IsOn ? "（提示音）" : "") + (NotifySwitch.IsOn ? "（系统通知）" : "") + "。"
            : "提示音和系统通知都已关闭，触发时不会发出提醒。");
    }

    // ---------------- 持续录像 / 连续抓拍 ----------------

    private void ContinuousSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (ContinuousPanel != null) ContinuousPanel.IsEnabled = ContinuousSwitch.IsOn;
    }

    // ---------------- 画面静止提醒 ----------------

    private void FrozenSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (FrozenPanel != null) FrozenPanel.IsEnabled = FrozenSwitch.IsOn;
    }

    // ---------------- 定时计划 ----------------

    private void ScheduleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (SchedulePanel != null) SchedulePanel.IsEnabled = ScheduleSwitch.IsOn;
        UpdateScheduleWarning();
    }

    private void Day_Changed(object sender, RoutedEventArgs e)
    {
        UpdateScheduleWarning();
    }

    private void UpdateScheduleWarning()
    {
        if (ValidationText == null) return;
        if (ScheduleSwitch.IsOn && !_dayButtons.Any(b => b.IsChecked == true))
        {
            ValidationText.Text = "定时监控至少需要选择一天生效日期。";
            ValidationText.Visibility = Visibility.Visible;
        }
        else if (ValidationText.Text.StartsWith("定时监控至少"))
        {
            HideValidation();
        }
    }

    private void HideValidation()
    {
        ValidationText.Visibility = Visibility.Collapsed;
    }

    private void Fail(string message, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        ValidationText.Text = message;
        ValidationText.Visibility = Visibility.Visible;
    }

    private static int ReadNumber(NumberBox box, int fallback, int min, int max)
    {
        double v = box.Value;
        if (double.IsNaN(v)) return fallback;
        return Math.Clamp((int)Math.Round(v), min, max);
    }

    private void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        string name = (NameBox.Text ?? "").Trim();
        if (name.Length == 0)
        {
            Fail("请输入任务名称。", args);
            NameBox.Focus(FocusState.Programmatic);
            return;
        }
        var app = App.Instance;
        string myId = _editing?.Id ?? "";
        if (app.Store.SnapshotTasks().Any(t => t.Id != myId && string.Equals(t.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)))
        {
            Fail("已存在同名任务，请换一个名称（任务名用于截图/录像文件夹，不能重复）。", args);
            return;
        }
        if (_region == null || !_region.IsValid)
        {
            Fail("请先点击「框选矩形」或「框选多边形」选择要监控的检测区域。", args);
            return;
        }
        if (_region.W < 16 || _region.H < 16)
        {
            Fail("检测区域太小（至少 16×16 像素），请重新框选。", args);
            return;
        }
        if (_timeRegion != null && (!_timeRegion.IsValid || _timeRegion.W < 8 || _timeRegion.H < 8))
        {
            Fail("时间区域太小或无效（至少 8×8 像素），请点击「框选时间区域」重新框选，或点击「清除」。", args);
            return;
        }
        if (ScheduleSwitch.IsOn && !_dayButtons.Any(b => b.IsChecked == true))
        {
            Fail("定时监控至少需要选择一天生效日期。", args);
            return;
        }
        string behaviorErr = Behavior.Validate();
        if (behaviorErr.Length > 0)
        {
            Fail(behaviorErr, args);
            return;
        }

        var v = _editing != null ? _editing.Clone() : new MonitorTask();
        v.Name = name;
        v.DetectionMode = SelectedDetectionMode;
        v.Region = _region.Clone();
        v.TimeRegion = _timeRegion?.Clone();
        v.CaptureMode = CaptureRadio.SelectedIndex switch
        {
            1 => CaptureMode.FullScreenScreenshot,
            2 => CaptureMode.TimeOnly,
            _ => CaptureMode.RegionScreenshot
        };
        v.RecordVideo = VideoSwitch.IsOn;
        v.VideoSeconds = ReadNumber(VideoSecondsBox, 6, 1, 30);
        v.BurstCount = ReadNumber(BurstCountBox, 1, 1, 10);
        v.BurstIntervalMs = ReadNumber(BurstIntervalBox, 300, 100, 2000);
        v.CooldownSeconds = ReadNumber(CooldownBox, 10, 0, 3600);
        v.ScheduleEnabled = ScheduleSwitch.IsOn;
        v.ScheduleStart = FormatHm(StartPicker.SelectedTime ?? new TimeSpan(9, 0, 0));
        v.ScheduleStop = FormatHm(StopPicker.SelectedTime ?? new TimeSpan(18, 0, 0));
        var days = new bool[7];
        for (int i = 0; i < 7; i++) days[(int)DayOrder[i]] = _dayButtons[i].IsChecked == true;
        v.ScheduleDays = days;
        v.ScheduleHolidayRun = HolidayRunChk.IsChecked == true;
        v.Note = (NoteBox.Text ?? "").Trim();
        v.SoundEnabled = SoundSwitch.IsOn;
        v.NotificationEnabled = NotifySwitch.IsOn;
        v.AlarmRecordEnabled = AlarmRecordSwitch.IsOn;
        v.IgnoreLightChanges = IgnoreLightSwitch.IsOn;

        v.UseCustomSensitivity = CustomSensSwitch.IsOn;
        v.CustomSensitivity = Math.Clamp((int)Math.Round(CustomSensSlider.Value), 0, 100);

        v.TimeStripLayout = Enum.TryParse<TimeStripLayout>(SelectedTag(StripLayoutBox, "TopAppend"), true, out var layout)
            ? layout : TimeStripLayout.TopAppend;
        v.TimeStripHeightPercent = ReadNumber(StripHeightBox, 16, 5, 40);
        v.TimeStripColor = SelectedTag(StripColorBox, "#0B1220");
        v.TimeStripHeightPercent = Math.Clamp(v.TimeStripHeightPercent <= 0 ? 16 : v.TimeStripHeightPercent, 5, 40);

        v.ContinuousEnabled = ContinuousSwitch.IsOn;
        v.ContinuousHoldSeconds = ReadNumber(ContinuousHoldBox, 5, 1, 120);
        v.ContinuousMaxSeconds = ReadNumber(ContinuousMaxBox, 180, 5, 3600);
        v.IntervalShotSeconds = ReadNumber(IntervalShotBox, 0, 0, 3600);
        if (v.ContinuousEnabled && !v.RecordVideo && v.CaptureMode == CaptureMode.TimeOnly)
        {
            Fail("「持续录像 / 连续抓拍」需要开启短视频录制，或把记录方式改为监控区域截图 / 全屏截图。", args);
            return;
        }
        if (v.ContinuousEnabled && !v.RecordVideo && v.CaptureMode != CaptureMode.TimeOnly && v.IntervalShotSeconds < 1)
        {
            Fail("未开启短视频时，持续抓拍需要把「间隔抓拍（秒）」设为至少 1 秒，否则持续期间不会保存任何新截图。", args);
            return;
        }
        v.ContinuousHoldSeconds = Math.Max(1, v.ContinuousHoldSeconds);
        v.ContinuousMaxSeconds = Math.Max(v.ContinuousHoldSeconds, v.ContinuousMaxSeconds);

        v.PrivacyRegions = _privacyRegions.Select(r => r.Clone()).ToList();
        v.PrivacyMosaic = PrivacyModeBox.SelectedIndex == 1;

        v.FrozenCheckEnabled = FrozenSwitch.IsOn;
        v.FrozenThresholdSeconds = ReadNumber(FrozenSecondsBox, 30, 5, 3600);
        v.BehaviorEnabled = Behavior.IsEnabledBehavior;
        v.BehaviorMode = Behavior.Mode;
        v.BehaviorFlags = Behavior.Flags;
        v.BehaviorSensitivity = Behavior.Sensitivity;
        v.BehaviorDwellSeconds = Behavior.DwellSeconds;
        v.GuardLinePercent = Behavior.GuardPercent;

        ResultTask = v;
    }
}
