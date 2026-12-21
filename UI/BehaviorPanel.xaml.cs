using Guanlan.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Guanlan.UI;

/// <summary>可复用的「人员检测预警」配置面板：屏幕任务、摄像头任务、实时检测任务共用。
/// 提供两种预警模式：① 智能动作识别（可勾选危险动作类别）；② 人员进入识别（只要有人进入检测区域即触发）。</summary>
public sealed partial class BehaviorPanel : UserControl
{
    private readonly Dictionary<BehaviorFlags, ToggleButton> _buttons = new();
    private bool _loading;

    /// <summary>配置变化时触发（用于刷新父对话框中的说明/预览）</summary>
    public event Action? Changed;

    public BehaviorPanel()
    {
        InitializeComponent();
        for (int c = 0; c < 5; c++)
            FlagsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        FlagsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        FlagsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        int idx = 0;
        foreach (var (flag, key, label) in BehaviorUtil.Categories)
        {
            var tb = new ToggleButton
            {
                Content = label,
                IsChecked = true,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(4, 5, 4, 5),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 0, 6)
            };
            tb.Checked += (_, _) => { if (!_loading) Changed?.Invoke(); };
            tb.Unchecked += (_, _) => { if (!_loading) Changed?.Invoke(); };
            Grid.SetRow(tb, idx / 5);
            Grid.SetColumn(tb, idx % 5);
            FlagsGrid.Children.Add(tb);
            _buttons[flag] = tb;
            idx++;
        }
        ApplyModeUi();
    }

    public bool IsEnabledBehavior => BehaviorSwitch.IsOn;

    /// <summary>预警模式：smart=智能动作识别；intrusion=人员进入识别</summary>
    public string Mode => EntryRadio.IsChecked == true ? BehaviorModes.Intrusion : BehaviorModes.Smart;

    public int Flags
    {
        get
        {
            int f = 0;
            foreach (var kv in _buttons)
                if (kv.Value.IsChecked == true) f |= (int)kv.Key;
            return f;
        }
    }

    public int Sensitivity => Math.Clamp((int)Math.Round(SensSlider.Value), 0, 100);
    public int DwellSeconds => double.IsNaN(DwellBox.Value) ? 8 : Math.Clamp((int)Math.Round(DwellBox.Value), 2, 120);
    public int GuardPercent => Math.Clamp((int)Math.Round(GuardSlider.Value), 5, 95);

    public void LoadFrom(bool enabled, string? mode, int flags, int sensitivity, int dwellSeconds, int guardPercent)
    {
        _loading = true;
        try
        {
            BehaviorSwitch.IsOn = enabled;
            Panel.IsEnabled = enabled;
            bool entry = BehaviorModes.IsIntrusion(mode);
            EntryRadio.IsChecked = entry;
            SmartRadio.IsChecked = !entry;
            foreach (var kv in _buttons) kv.Value.IsChecked = (flags & (int)kv.Key) != 0;
            SensSlider.Value = Math.Clamp(sensitivity <= 0 ? 60 : sensitivity, 0, 100);
            SensValue.Text = ((int)Math.Round(SensSlider.Value)).ToString();
            DwellBox.Value = Math.Clamp(dwellSeconds <= 0 ? 8 : dwellSeconds, 2, 120);
            GuardSlider.Value = Math.Clamp(guardPercent <= 0 ? 65 : guardPercent, 5, 95);
            GuardValue.Text = ((int)Math.Round(GuardSlider.Value)) + "%";
            ApplyModeUi();
        }
        finally { _loading = false; }
    }

    private void ApplyModeUi()
    {
        if (SmartOptions == null || ModeHint == null) return;
        bool smart = Mode == BehaviorModes.Smart;
        SmartOptions.Visibility = smart ? Visibility.Visible : Visibility.Collapsed;
        ModeHint.Text = smart
            ? "① 智能动作识别：判定下方勾选的危险动作（如翻越、打架、跌倒、抛掷等），只有命中选中动作才触发预警；可调滞留秒数与警戒线位置。"
            : "② 人员进入识别：只要有人进入检测区域（实时检测可在实时预览窗口中框选检测区域）就触发预警，不判定具体动作，稳定且误报少。";
        FootNote.Text = smart
            ? "智能动作识别为离线启发式算法（人物框跟踪、轨迹窗口速度/姿态/距离/警戒线/小目标运动），属于辅助识别，复杂场景可能有误报或漏报，请结合现场视角、光线与灵敏度调参；未检测到人时不会触发。"
            : "人员进入识别基于离线 AI 人物检测，需连续确认有人后才触发；在「报警信息」中归类为「人员进入」。";
    }

    /// <summary>校验并返回错误文本；通过返回空字符串</summary>
    public string Validate()
    {
        if (BehaviorSwitch.IsOn && Mode == BehaviorModes.Smart && Flags == 0) return "已开启「智能动作识别」，请至少选择一个危险动作类别；如只需检测有人进入，请改选「人员进入识别」。";
        return "";
    }

    public string Summary()
    {
        if (!BehaviorSwitch.IsOn) return "";
        if (Mode == BehaviorModes.Intrusion)
            return $"人员进入识别（灵敏度 {Sensitivity}，进入检测区域即触发）";
        return $"智能动作识别（灵敏度 {Sensitivity}，{BehaviorUtil.Summary(Flags)}，警戒线 {GuardPercent}%）";
    }

    private void BehaviorSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (Panel != null) Panel.IsEnabled = BehaviorSwitch.IsOn;
        if (!_loading) Changed?.Invoke();
    }

    private void ModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        ApplyModeUi();
        if (!_loading) Changed?.Invoke();
    }

    private void SensSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (SensValue != null) SensValue.Text = ((int)Math.Round(e.NewValue)).ToString();
    }

    private void GuardSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (GuardValue != null) GuardValue.Text = ((int)Math.Round(e.NewValue)) + "%";
    }
}
