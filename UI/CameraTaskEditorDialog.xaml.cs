using Guanlan.Core;
using Guanlan.Models;
using Guanlan.Native;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Guanlan.UI;

public sealed partial class CameraTaskEditorDialog : ContentDialog
{
    private static readonly DayOfWeek[] DayOrder =
    {
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
        DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday
    };

    private readonly CameraTask? _editing;
    private readonly List<PeriodEditor> _periodEditors = new();
    private sealed class PeriodEditor
    {
        public Border Root = null!;
        public TextBlock Title = null!;
        public Button DeleteButton = null!;
        public TimePicker StartPicker = null!;
        public TimePicker StopPicker = null!;
        public ToggleButton[] DayButtons = Array.Empty<ToggleButton>();
        public CheckBox HolidayChk = null!;
    }
    private List<CameraDeviceInfo> _cameras = new();
    private int _selectedCameraIndex;
    private string _selectedCameraName = "摄像头 1";
    private bool _loadingCameras;
    public CameraTask? ResultTask { get; private set; }

    public CameraTaskEditorDialog(CameraTask? editing)
    {
        InitializeComponent();
        _editing = editing;

        if (editing != null)
        {
            Title = "编辑摄像头任务";
            NameBox.Text = editing.Name;
            _selectedCameraIndex = editing.CameraIndex;
            _selectedCameraName = editing.CameraName;
            ResolutionBox.SelectedIndex = editing.RequestedWidth switch
            {
                640 => 1,
                1280 => 2,
                1920 => 3,
                _ => 0
            };
            MirrorSwitch.IsOn = editing.MirrorHorizontal;
            DetectionRadio.SelectedIndex = editing.DetectionMode == CameraDetectionMode.AiPerson ? 1 : 0;
            SensSlider.Value = Math.Clamp(editing.Sensitivity, 0, 100);
            SensValue.Text = Math.Clamp(editing.Sensitivity, 0, 100).ToString();
            IgnoreLightSwitch.IsOn = editing.IgnoreLightChanges;
            SoundCheckSwitch.IsOn = editing.SoundCheckEnabled;
            SoundCheckPanel.IsEnabled = editing.SoundCheckEnabled;
            SoundSensSlider.Value = Math.Clamp(editing.SoundSensitivity <= 0 ? 60 : editing.SoundSensitivity, 0, 100);
            SoundSensValue.Text = ((int)Math.Round(SoundSensSlider.Value)).ToString();
            LowLightModeBox.SelectedIndex = editing.LowLightMode switch
            {
                LowLightMode.Auto => 1,
                LowLightMode.On => 2,
                _ => 0
            };
            LowLightSlider.Value = Math.Clamp(editing.LowLightStrength <= 0 ? 60 : editing.LowLightStrength, 10, 100);
            LowLightValue.Text = ((int)Math.Round(LowLightSlider.Value)).ToString();
            LowLightSlider.IsEnabled = LowLightModeBox.SelectedIndex != 0;
            Behavior.LoadFrom(editing.BehaviorEnabled, BehaviorModes.Normalize(editing.BehaviorMode), editing.BehaviorFlags, editing.BehaviorSensitivity, editing.BehaviorDwellSeconds, editing.GuardLinePercent);
            ScreenshotSwitch.IsOn = editing.RecordScreenshots;
            VideoSwitch.IsOn = editing.RecordVideo;
            VideoSecondsBox.Value = Math.Clamp(editing.VideoSeconds <= 0 ? 6 : editing.VideoSeconds, 1, 30);
            CooldownBox.Value = Math.Clamp(editing.CooldownSeconds, 0, 3600);
            SoundSwitch.IsOn = editing.SoundEnabled;
            NotifySwitch.IsOn = editing.NotificationEnabled;
            AlarmRecordSwitch.IsOn = editing.AlarmRecordEnabled;
            OcclusionSwitch.IsOn = editing.OcclusionCheckEnabled;
            OcclusionPanel.IsEnabled = editing.OcclusionCheckEnabled;
            OcclusionSecondsBox.Value = Math.Clamp(editing.OcclusionThresholdSeconds < 3 ? 8 : editing.OcclusionThresholdSeconds, 3, 600);
            ScheduleSwitch.IsOn = editing.ScheduleEnabled;
            SchedulePanel.IsEnabled = editing.ScheduleEnabled;
            TimetableDutySwitch.IsOn = editing.TimetableDutyEnabled;
            TimetableDutyPanel.IsEnabled = editing.TimetableDutyEnabled;
            DutyStopBeforeBox.Value = Math.Clamp(editing.DutyStopBeforeClassMinutes, 0, 120);
            DutyStartAfterBox.Value = Math.Clamp(editing.DutyStartAfterSchoolMinutes, 0, 240);
            var srcPeriods = (editing.SchedulePeriods ?? new List<CameraSchedulePeriod>()).Where(p => p != null).Select(p => p.Clone()).ToList();
            if (srcPeriods.Count == 0) srcPeriods.Add(new CameraSchedulePeriod());
            foreach (var p in srcPeriods) AddPeriodEditor(p);
            NoteBox.Text = editing.Note;
        }
        else
        {
            _selectedCameraIndex = 0;
            _selectedCameraName = "摄像头 1";
            ResolutionBox.SelectedIndex = 0;
            MirrorSwitch.IsOn = false;
            DetectionRadio.SelectedIndex = 0;
            SensSlider.Value = 60;
            SensValue.Text = "60";
            IgnoreLightSwitch.IsOn = true;
            SoundCheckSwitch.IsOn = false;
            SoundCheckPanel.IsEnabled = false;
            SoundSensSlider.Value = 60;
            SoundSensValue.Text = "60";
            LowLightModeBox.SelectedIndex = 0;
            LowLightSlider.Value = 60;
            LowLightValue.Text = "60";
            LowLightSlider.IsEnabled = false;
            Behavior.LoadFrom(false, BehaviorModes.Intrusion, (int)Guanlan.Models.BehaviorFlags.All, 60, 8, 65);
            ScreenshotSwitch.IsOn = true;
            VideoSwitch.IsOn = true;
            VideoSecondsBox.Value = 6;
            CooldownBox.Value = 9;
            SoundSwitch.IsOn = true;
            NotifySwitch.IsOn = true;
            AlarmRecordSwitch.IsOn = true;
            OcclusionSwitch.IsOn = true;
            OcclusionPanel.IsEnabled = true;
            OcclusionSecondsBox.Value = 8;
            ScheduleSwitch.IsOn = false;
            SchedulePanel.IsEnabled = false;
            TimetableDutySwitch.IsOn = false;
            TimetableDutyPanel.IsEnabled = false;
            AddPeriodEditor(new CameraSchedulePeriod());
        }
        VideoSecondsBox.IsEnabled = VideoSwitch.IsOn;
        UpdateDetectionDesc();
        UpdateSensDesc();
        UpdateScheduleWarning();
        Loaded += async (_, _) => await LoadCamerasAsync(false);
    }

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

    // ---------------- 摄像头列表 ----------------

    private async System.Threading.Tasks.Task LoadCamerasAsync(bool refresh)
    {
        if (_loadingCameras) return;
        _loadingCameras = true;
        try
        {
            CameraBox.IsEnabled = false;
            CameraHint.Text = "正在检测本机摄像头，请稍候…";
            List<CameraDeviceInfo> devices;
            try { devices = await App.Instance.GetCameraDevicesAsync(refresh); }
            catch { devices = new List<CameraDeviceInfo>(); }
            _cameras = devices;
            CameraBox.Items.Clear();
            foreach (var d in devices)
                CameraBox.Items.Add(new ComboBoxItem { Content = d.Display, Tag = d.Index });
            CameraBox.Items.Add(new ComboBoxItem { Content = CameraDevices.TestName, Tag = CameraDevices.TestIndex });

            int sel = 0;
            for (int i = 0; i < devices.Count; i++)
            {
                if (devices[i].Index == _selectedCameraIndex) { sel = i; break; }
            }
            if (_selectedCameraIndex == CameraDevices.TestIndex) sel = devices.Count;
            CameraBox.SelectedIndex = sel;
            UpdateCameraHint();
        }
        finally
        {
            _loadingCameras = false;
            CameraBox.IsEnabled = true;
        }
    }

    private void UpdateCameraHint()
    {
        if (_cameras.Count > 0)
            CameraHint.Text = $"已检测到 {_cameras.Count} 个摄像头。若列表中没有你要用的摄像头，请连接后点击「刷新设备」；未连接摄像头时可选「测试画面」体验功能。";
        else
            CameraHint.Text = "未检测到物理摄像头。可选择「测试画面（无摄像头时体验）」验证移动侦测/抓拍/录像，或连接摄像头后点击「刷新设备」。";
    }

    private async void RefreshCameras_Click(object sender, RoutedEventArgs e)
    {
        RefreshCamerasButton.IsEnabled = false;
        try { await LoadCamerasAsync(true); }
        finally { RefreshCamerasButton.IsEnabled = true; }
    }

    private void CameraBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CameraBox.SelectedItem is not ComboBoxItem item || item.Tag is not int idx) return;
        _selectedCameraIndex = idx;
        if (idx == CameraDevices.TestIndex) _selectedCameraName = CameraDevices.TestName;
        else _selectedCameraName = _cameras.FirstOrDefault(c => c.Index == idx)?.Name ?? $"摄像头 {idx + 1}";
    }

    // ---------------- 检测 ----------------

    private void DetectionRadio_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateDetectionDesc();
    }

    private void UpdateDetectionDesc()
    {
        if (DetectDesc == null) return;
        DetectDesc.Text = DetectionRadio.SelectedIndex == 1
            ? "AI 识别人形：使用内置离线人物识别模型（完全离线），只有画面中出现人员时才触发，适合查看是否有人进入画面或靠近讲台；对光线变化、空画面晃动不敏感。"
            : "移动侦测：基于帧间差分检测画面中的物体移动/变化（超过灵敏度门槛即触发），计算量极低，适合查看是否有人乱动、走动；配合「忽略环境光变化」可减少开关灯误报。";
    }

    private void SensSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (SensValue != null) SensValue.Text = ((int)Math.Round(e.NewValue)).ToString();
        UpdateSensDesc();
    }

    private void UpdateSensDesc()
    {
        if (SensDesc == null) return;
        int v = (int)Math.Round(SensSlider.Value);
        if (DetectionRadio.SelectedIndex == 1)
        {
            double thr = PersonDetectorAi.ScoreThresholdFor(v);
            SensDesc.Text = $"当前 {v}：AI 识别人形的人物置信度门槛约 {thr:0.000}（越高越灵敏）；推荐 60。";
        }
        else
        {
            double area = (0.018 - 0.0155 * v / 100.0) * 100.0;
            SensDesc.Text = $"当前 {v}：移动侦测的运动面积门槛约为画面的 {area:0.00}%（越高越灵敏、越容易触发；越低越不容易被小动作/噪点触发）；推荐 60。";
        }
    }

    private void SoundCheckSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (SoundCheckPanel != null) SoundCheckPanel.IsEnabled = SoundCheckSwitch.IsOn;
    }

    private void SoundSensSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (SoundSensValue != null) SoundSensValue.Text = ((int)Math.Round(e.NewValue)).ToString();
    }

    private void LowLightModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LowLightSlider != null) LowLightSlider.IsEnabled = LowLightModeBox.SelectedIndex != 0;
    }

    private void LowLightSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (LowLightValue != null) LowLightValue.Text = ((int)Math.Round(e.NewValue)).ToString();
    }

    // ---------------- 记录 / 提醒 ----------------

    private void VideoSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (VideoSecondsBox != null) VideoSecondsBox.IsEnabled = VideoSwitch.IsOn;
    }

    private void OcclusionSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (OcclusionPanel != null) OcclusionPanel.IsEnabled = OcclusionSwitch.IsOn;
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
            string name = string.IsNullOrWhiteSpace(NameBox.Text) ? "当前摄像头任务" : NameBox.Text.Trim();
            app.Tray.ShowNotification($"Guanlan Vigil · {name}", "这是一条测试通知：摄像头任务触发或画面异常时，会按该任务的「提示音 / 系统通知」开关提醒你。");
        }
        app.ShowNotice(SoundSwitch.IsOn || NotifySwitch.IsOn
            ? "已按当前摄像头任务的提醒开关发送测试效果" + (SoundSwitch.IsOn ? "（提示音）" : "") + (NotifySwitch.IsOn ? "（系统通知）" : "") + "。"
            : "提示音和系统通知都已关闭，触发时不会发出提醒。");
    }

    // ---------------- 定时 ----------------

    private void ScheduleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (SchedulePanel != null) SchedulePanel.IsEnabled = ScheduleSwitch.IsOn;
        UpdateScheduleWarning();
    }

    private void TimetableDutySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (TimetableDutyPanel != null) TimetableDutyPanel.IsEnabled = TimetableDutySwitch.IsOn;
        if (TimetableDutySwitch.IsOn)
        {
            // 开启课表值守时，关闭定时时段模式（两者互斥，课表值守优先）
            if (ScheduleSwitch.IsOn) ScheduleSwitch.IsOn = false;
            if (SchedulePanel != null) SchedulePanel.IsEnabled = false;
        }
        UpdateScheduleWarning();
    }

    private static string DayLabel(DayOfWeek d) => d switch
    {
        DayOfWeek.Monday => "一",
        DayOfWeek.Tuesday => "二",
        DayOfWeek.Wednesday => "三",
        DayOfWeek.Thursday => "四",
        DayOfWeek.Friday => "五",
        DayOfWeek.Saturday => "六",
        _ => "日"
    };

    private void AddPeriodEditor(CameraSchedulePeriod p)
    {
        var ed = new PeriodEditor();
        var root = new Border
        {
            Background = Ui.SubtleFill,
            BorderBrush = Ui.SubtleBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8)
        };
        var sp = new StackPanel { Spacing = 8 };

        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ed.Title = new TextBlock { Text = "时间段", FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Ui.Light, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(ed.Title, 0);
        head.Children.Add(ed.Title);
        ed.DeleteButton = new Button { Content = "删除时间段", FontSize = 11.5, Padding = new Thickness(10, 4, 10, 4) };
        ed.DeleteButton.Click += (_, _) =>
        {
            if (_periodEditors.Count <= 1) return;
            _periodEditors.Remove(ed);
            SchedulePeriodsPanel.Children.Remove(root);
            RenumberPeriods();
            UpdateScheduleWarning();
        };
        Grid.SetColumn(ed.DeleteButton, 1);
        head.Children.Add(ed.DeleteButton);
        sp.Children.Add(head);

        var times = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        ed.StartPicker = new TimePicker { Header = "开始时间", ClockIdentifier = "24HourClock", MinuteIncrement = 1, SelectedTime = ParseHm(p.Start, new TimeSpan(8, 0, 0)) };
        ed.StopPicker = new TimePicker { Header = "停止时间", ClockIdentifier = "24HourClock", MinuteIncrement = 1, SelectedTime = ParseHm(p.Stop, new TimeSpan(18, 0, 0)) };
        times.Children.Add(ed.StartPicker);
        times.Children.Add(ed.StopPicker);
        sp.Children.Add(times);

        sp.Children.Add(new TextBlock { Text = "生效日期", FontSize = 12, Foreground = Ui.Muted });
        var daysRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        ed.DayButtons = new ToggleButton[7];
        for (int i = 0; i < 7; i++)
        {
            var day = DayOrder[i];
            var b = new ToggleButton { Content = DayLabel(day), Width = 38, Padding = new Thickness(0, 6, 0, 6), IsChecked = p.IsDayEnabled(day) };
            b.Checked += Day_Changed;
            b.Unchecked += Day_Changed;
            ed.DayButtons[i] = b;
            daysRow.Children.Add(b);
        }
        sp.Children.Add(daysRow);
        ed.HolidayChk = new CheckBox { Content = "法定节假日运行（默认不运行；调休补班日按工作日处理）", IsChecked = p.HolidayRun, FontSize = 12 };
        sp.Children.Add(ed.HolidayChk);

        root.Child = sp;
        ed.Root = root;
        _periodEditors.Add(ed);
        SchedulePeriodsPanel.Children.Add(root);
        RenumberPeriods();
    }

    private void RenumberPeriods()
    {
        for (int i = 0; i < _periodEditors.Count; i++)
        {
            _periodEditors[i].Title.Text = $"时间段 {i + 1}";
            _periodEditors[i].DeleteButton.IsEnabled = _periodEditors.Count > 1;
        }
    }

    private void AddPeriod_Click(object sender, RoutedEventArgs e)
    {
        AddPeriodEditor(new CameraSchedulePeriod());
        UpdateScheduleWarning();
    }

    private void Day_Changed(object sender, RoutedEventArgs e)
    {
        UpdateScheduleWarning();
    }

    private void UpdateScheduleWarning()
    {
        if (ValidationText == null) return;
        bool missingDays = ScheduleSwitch.IsOn && _periodEditors.Any(ed => !ed.DayButtons.Any(b => b.IsChecked == true));
        if (missingDays)
        {
            ValidationText.Text = "每个定时时间段至少需要选择一天生效日期。";
            ValidationText.Visibility = Visibility.Visible;
        }
        else if (ValidationText.Text.StartsWith("每个定时时间段至少") || ValidationText.Text.StartsWith("定时监控至少") || ValidationText.Text.StartsWith("请至少添加一个定时"))
        {
            ValidationText.Visibility = Visibility.Collapsed;
        }
    }

    private List<CameraSchedulePeriod> CollectPeriods()
    {
        var list = new List<CameraSchedulePeriod>();
        foreach (var ed in _periodEditors)
        {
            var days = new bool[7];
            for (int i = 0; i < 7; i++) days[(int)DayOrder[i]] = ed.DayButtons[i].IsChecked == true;
            if (!days.Any(d => d)) days = new[] { true, true, true, true, true, true, true };
            list.Add(new CameraSchedulePeriod
            {
                Start = FormatHm(ed.StartPicker.SelectedTime ?? new TimeSpan(8, 0, 0)),
                Stop = FormatHm(ed.StopPicker.SelectedTime ?? new TimeSpan(18, 0, 0)),
                Days = days,
                HolidayRun = ed.HolidayChk.IsChecked == true
            });
        }
        return list;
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
            Fail("请输入摄像头任务名称。", args);
            NameBox.Focus(FocusState.Programmatic);
            return;
        }
        var app = App.Instance;
        string myId = _editing?.Id ?? "";
        if (app.Store.SnapshotCameraTasks().Any(t => t.Id != myId && string.Equals(t.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)))
        {
            Fail("已存在同名摄像头任务，请换一个名称（任务名用于摄像头截图/录像文件夹，不能重复；也不能与屏幕监控任务重名时的文件夹混淆，建议使用明显不同的名称）。", args);
            return;
        }
        if (CameraBox.SelectedItem is not ComboBoxItem camItem || camItem.Tag is not int camIndex)
        {
            Fail("请先在「选择摄像头」中选择一个摄像头（没有物理摄像头时可选择「测试画面」）。", args);
            return;
        }
        if (!ScreenshotSwitch.IsOn && !VideoSwitch.IsOn)
        {
            Fail("请至少开启「保存触发截图」或「录制触发短视频」中的一项，否则触发时不会保存任何记录。", args);
            return;
        }
        if (ScheduleSwitch.IsOn && !TimetableDutySwitch.IsOn)
        {
            if (_periodEditors.Count == 0)
            {
                Fail("请至少添加一个定时时间段。", args);
                return;
            }
            foreach (var ed in _periodEditors)
            {
                if (!ed.DayButtons.Any(b => b.IsChecked == true))
                {
                    Fail("每个定时时间段至少需要选择一天生效日期。", args);
                    return;
                }
            }
        }
        string behaviorErr = Behavior.Validate();
        if (behaviorErr.Length > 0)
        {
            Fail(behaviorErr, args);
            return;
        }
        var v = _editing != null ? _editing.Clone() : new CameraTask();
        v.Name = name;
        v.CameraIndex = camIndex;
        v.CameraName = camIndex == CameraDevices.TestIndex
            ? CameraDevices.TestName
            : (_cameras.FirstOrDefault(c => c.Index == camIndex)?.Name ?? $"摄像头 {camIndex + 1}");
        (v.RequestedWidth, v.RequestedHeight) = ResolutionBox.SelectedIndex switch
        {
            1 => (640, 480),
            2 => (1280, 720),
            3 => (1920, 1080),
            _ => (0, 0)
        };
        v.MirrorHorizontal = MirrorSwitch.IsOn;
        v.DetectionMode = DetectionRadio.SelectedIndex == 1 ? CameraDetectionMode.AiPerson : CameraDetectionMode.Motion;
        v.Sensitivity = Math.Clamp((int)Math.Round(SensSlider.Value), 0, 100);
        v.IgnoreLightChanges = IgnoreLightSwitch.IsOn;
        v.SoundCheckEnabled = SoundCheckSwitch.IsOn;
        v.SoundSensitivity = Math.Clamp((int)Math.Round(SoundSensSlider.Value), 0, 100);
        v.LowLightMode = LowLightModeBox.SelectedIndex switch
        {
            1 => LowLightMode.Auto,
            2 => LowLightMode.On,
            _ => LowLightMode.Off
        };
        v.LowLightStrength = Math.Clamp((int)Math.Round(LowLightSlider.Value), 10, 100);
        v.BehaviorEnabled = Behavior.IsEnabledBehavior;
        v.BehaviorMode = Behavior.Mode;
        v.BehaviorFlags = Behavior.Flags;
        v.BehaviorSensitivity = Behavior.Sensitivity;
        v.BehaviorDwellSeconds = Behavior.DwellSeconds;
        v.GuardLinePercent = Behavior.GuardPercent;
        v.RecordScreenshots = ScreenshotSwitch.IsOn;
        v.RecordVideo = VideoSwitch.IsOn;
        v.VideoSeconds = ReadNumber(VideoSecondsBox, 6, 1, 30);
        v.CooldownSeconds = ReadNumber(CooldownBox, 9, 0, 3600);
        v.SoundEnabled = SoundSwitch.IsOn;
        v.NotificationEnabled = NotifySwitch.IsOn;
        v.AlarmRecordEnabled = AlarmRecordSwitch.IsOn;
        v.OcclusionCheckEnabled = OcclusionSwitch.IsOn;
        v.OcclusionThresholdSeconds = ReadNumber(OcclusionSecondsBox, 8, 3, 600);
        v.TimetableDutyEnabled = TimetableDutySwitch.IsOn;
        v.DutyStopBeforeClassMinutes = Math.Clamp((int)Math.Round(DutyStopBeforeBox.Value), 0, 120);
        v.DutyStartAfterSchoolMinutes = Math.Clamp((int)Math.Round(DutyStartAfterBox.Value), 0, 240);
        v.ScheduleEnabled = TimetableDutySwitch.IsOn ? false : ScheduleSwitch.IsOn;
        var periods = CollectPeriods();
        v.SchedulePeriods = periods;
        var firstPeriod = periods.FirstOrDefault();
        if (firstPeriod != null)
        {
            // 同步旧版单时段字段（仅用于兼容旧版本读取）
            v.ScheduleStart = firstPeriod.Start;
            v.ScheduleStop = firstPeriod.Stop;
            v.ScheduleDays = (bool[])firstPeriod.Days.Clone();
        }
        v.Note = (NoteBox.Text ?? "").Trim();
        ResultTask = v;
    }
}
