using Guanlan.Models;
using Guanlan.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Guanlan.UI;

public sealed partial class LiveTaskEditorDialog : ContentDialog
{
    private readonly LiveTask? _editing;
    public LiveTask? ResultTask { get; private set; }

    public LiveTaskEditorDialog(LiveTask? editing, string? presetIp = null, string? presetUser = null, string? presetPassword = null)
    {
        InitializeComponent();
        _editing = editing;
        if (editing != null)
        {
            Title = "编辑实时检测任务";
            NameBox.Text = editing.Name;
            IpBox.Text = editing.Ip;
            RtspPortBox.Value = Math.Clamp(editing.RtspPort <= 0 ? 554 : editing.RtspPort, 1, 65535);
            HttpPortBox.Value = Math.Clamp(editing.HttpPort <= 0 ? 80 : editing.HttpPort, 1, 65535);
            ChannelBox.Text = string.IsNullOrWhiteSpace(editing.Channel) ? "102" : editing.Channel;
            UserBox.Text = string.IsNullOrWhiteSpace(editing.UserName) ? "admin" : editing.UserName;
            PassBox.Password = editing.Password ?? "";
            TcpSwitch.IsOn = editing.UseTcp;
            DetectPersonSwitch.IsOn = editing.DetectPerson;
            Behavior.LoadFrom(editing.BehaviorEnabled, BehaviorModes.Normalize(editing.BehaviorMode), editing.BehaviorFlags, editing.BehaviorSensitivity, editing.BehaviorDwellSeconds, editing.GuardLinePercent);
            AlarmRecordSwitch.IsOn = editing.AlarmRecordEnabled;
            SensSlider.Value = Math.Clamp(editing.Sensitivity <= 0 ? 60 : editing.Sensitivity, 0, 100);
            SensValue.Text = ((int)Math.Round(SensSlider.Value)).ToString();
            ScreenshotSwitch.IsOn = editing.RecordScreenshots;
            VideoSwitch.IsOn = editing.RecordVideo;
            VideoSecondsBox.Value = Math.Clamp(editing.VideoSeconds <= 0 ? 6 : editing.VideoSeconds, 1, 30);
            CooldownBox.Value = Math.Clamp(editing.CooldownSeconds, 0, 3600);
            SoundSwitch.IsOn = editing.SoundEnabled;
            NotifySwitch.IsOn = editing.NotificationEnabled;
            OcclusionSwitch.IsOn = editing.OcclusionCheckEnabled;
            OcclusionPanel.IsEnabled = editing.OcclusionCheckEnabled;
            OcclusionSecondsBox.Value = Math.Clamp(editing.OcclusionThresholdSeconds < 3 ? 8 : editing.OcclusionThresholdSeconds, 3, 600);
            NoteBox.Text = editing.Note;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(presetIp)) IpBox.Text = presetIp;
            if (!string.IsNullOrWhiteSpace(presetUser)) UserBox.Text = presetUser;
            if (!string.IsNullOrWhiteSpace(presetPassword)) PassBox.Password = presetPassword;
            // 新建任务默认使用「人员进入识别」（稳定、误报少）；需要判定翻越等危险动作时改选「智能动作识别」并勾选类别
            Behavior.LoadFrom(true, BehaviorModes.Intrusion, (int)BehaviorFlags.All, 60, 8, 65);
        }
        VideoSecondsBox.IsEnabled = VideoSwitch.IsOn;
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
        if (name.Length == 0) { Fail("请输入实时检测任务名称。", args); return; }
        string ip = (IpBox.Text ?? "").Trim();
        if (!HikvisionClient.IsValidIpv4(ip, out _)) { Fail("请输入正确的摄像头 IPv4 地址（例如 192.168.1.64）。", args); return; }
        int rtspPort = ReadNumber(RtspPortBox, 554, 1, 65535);
        int httpPort = ReadNumber(HttpPortBox, 80, 1, 65535);
        string channel = (ChannelBox.Text ?? "").Trim();
        if (channel.Length == 0) channel = "102";
        if (channel.Any(c => !char.IsDigit(c))) { Fail("通道号应为数字，例如 101（主码流）或 102（子码流）。", args); return; }
        string user = (UserBox.Text ?? "").Trim();
        if (user.Length == 0) { Fail("请输入摄像头账号。", args); return; }
        if (!DetectPersonSwitch.IsOn && !Behavior.IsEnabledBehavior) { Fail("请至少开启「人员检测预警」（智能动作识别 / 人员进入识别）或「普通人员检测」其中一项。", args); return; }
        string bErr = Behavior.Validate();
        if (bErr.Length > 0) { Fail(bErr, args); return; }
        if (!ScreenshotSwitch.IsOn && !VideoSwitch.IsOn) { Fail("请至少开启「保存触发截图」或「录制触发短视频」中的一项。", args); return; }
        var app = App.Instance;
        string myId = _editing?.Id ?? "";
        if (app.Store.SnapshotLiveTasks().Any(t => t.Id != myId && string.Equals(t.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)))
        {
            Fail("已存在同名实时检测任务，请换一个名称（任务名用于截图/录像文件夹）。", args);
            return;
        }
        var v = _editing != null ? _editing.Clone() : new LiveTask();
        v.Name = name;
        v.Ip = ip;
        v.RtspPort = rtspPort;
        v.HttpPort = httpPort;
        v.Channel = channel;
        v.UserName = user;
        v.Password = PassBox.Password ?? "";
        v.UseTcp = TcpSwitch.IsOn;
        v.DetectPerson = DetectPersonSwitch.IsOn;
        v.BehaviorEnabled = Behavior.IsEnabledBehavior;
        v.BehaviorMode = Behavior.Mode;
        v.BehaviorFlags = Behavior.Flags;
        v.BehaviorSensitivity = Behavior.Sensitivity;
        v.BehaviorDwellSeconds = Behavior.DwellSeconds;
        v.GuardLinePercent = Behavior.GuardPercent;
        v.Sensitivity = Math.Clamp((int)Math.Round(SensSlider.Value), 0, 100);
        v.RecordScreenshots = ScreenshotSwitch.IsOn;
        v.RecordVideo = VideoSwitch.IsOn;
        v.VideoSeconds = ReadNumber(VideoSecondsBox, 6, 1, 30);
        v.CooldownSeconds = ReadNumber(CooldownBox, 9, 0, 3600);
        v.SoundEnabled = SoundSwitch.IsOn;
        v.NotificationEnabled = NotifySwitch.IsOn;
        v.AlarmRecordEnabled = AlarmRecordSwitch.IsOn;
        v.OcclusionCheckEnabled = OcclusionSwitch.IsOn;
        v.OcclusionThresholdSeconds = ReadNumber(OcclusionSecondsBox, 8, 3, 600);
        v.Note = (NoteBox.Text ?? "").Trim();
        ResultTask = v;
    }

    private void SensSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (SensValue != null) SensValue.Text = ((int)Math.Round(e.NewValue)).ToString();
    }

    private void VideoSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (VideoSecondsBox != null) VideoSecondsBox.IsEnabled = VideoSwitch.IsOn;
    }

    private void OcclusionSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (OcclusionPanel != null) OcclusionPanel.IsEnabled = OcclusionSwitch.IsOn;
    }
}
