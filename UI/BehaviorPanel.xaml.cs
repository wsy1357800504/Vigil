using Guanlan.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Guanlan.UI;

/// <summary>可复用的「人员行为检测」配置面板：屏幕任务、摄像头任务、实时检测任务共用</summary>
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
    }

    public bool IsEnabledBehavior => BehaviorSwitch.IsOn;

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

    public void LoadFrom(bool enabled, int flags, int sensitivity, int dwellSeconds, int guardPercent)
    {
        _loading = true;
        try
        {
            BehaviorSwitch.IsOn = enabled;
            Panel.IsEnabled = enabled;
            foreach (var kv in _buttons) kv.Value.IsChecked = (flags & (int)kv.Key) != 0;
            SensSlider.Value = Math.Clamp(sensitivity <= 0 ? 60 : sensitivity, 0, 100);
            SensValue.Text = ((int)Math.Round(SensSlider.Value)).ToString();
            DwellBox.Value = Math.Clamp(dwellSeconds <= 0 ? 8 : dwellSeconds, 2, 120);
            GuardSlider.Value = Math.Clamp(guardPercent <= 0 ? 65 : guardPercent, 5, 95);
            GuardValue.Text = ((int)Math.Round(GuardSlider.Value)) + "%";
        }
        finally { _loading = false; }
    }

    /// <summary>校验并返回错误文本；通过返回空字符串</summary>
    public string Validate()
    {
        if (BehaviorSwitch.IsOn && Flags == 0) return "已开启人员行为检测，请至少选择一个检测类别。";
        return "";
    }

    public string Summary()
    {
        if (!BehaviorSwitch.IsOn) return "";
        return $"行为检测（灵敏度 {Sensitivity}，{BehaviorUtil.Summary(Flags)}，警戒线 {GuardPercent}%）";
    }

    private void BehaviorSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (Panel != null) Panel.IsEnabled = BehaviorSwitch.IsOn;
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
