using System.IO;
using Guanlan.Core;
using Guanlan.Models;
using Guanlan.Native;
using Guanlan.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Guanlan.UI;

public sealed partial class SettingsPage : Page
{
    private bool _loading = true;
    private bool _loadingDuration;
    private bool _loadingPrivacy;
    private bool _loadingAppearance;
    private bool _subscribed;
    private Microsoft.UI.Xaml.DispatcherTimer? _classTimer;

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        NoticeBar.Closed += (_, _) => NoticeBar.IsOpen = false;
        SecurityNoticeBar.Closed += (_, _) => SecurityNoticeBar.IsOpen = false;
        if (App.IsLiteEdition)
        {
            // 便携精简版：不提供应用锁/加密与摄像头功能
            SecurityCard.Visibility = Visibility.Collapsed;
            CameraDirButton.Visibility = Visibility.Collapsed;
            PathCameraText.Visibility = Visibility.Collapsed;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed)
        {
            _subscribed = true;
            var app = App.Instance;
            app.SettingsUiChanged += OnExternalChange;
            app.EngineStateUiChanged += OnExternalChange;
        }
        LoadFromStore();
        if (_classTimer == null)
        {
            _classTimer = new Microsoft.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _classTimer.Tick += (_, _) => UpdateClassIslandStatus(false);
        }
        if (!_classTimer.IsEnabled) _classTimer.Start();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        try { if (_classTimer != null) _classTimer.Stop(); } catch { }
        if (!_subscribed) return;
        _subscribed = false;
        var app = App.Instance;
        app.SettingsUiChanged -= OnExternalChange;
        app.EngineStateUiChanged -= OnExternalChange;
    }

    private void OnExternalChange()
    {
        if (DispatcherQueue.HasThreadAccess) RefreshDynamic();
        else DispatcherQueue.TryEnqueue(RefreshDynamic);
    }

    /// <summary>快捷键回退提示等外部变化时刷新</summary>
    private void RefreshDynamic()
    {
        if (_loading) return;
        UpdateHotkeyStatus();
        UpdateSecurityUi();
        SyncAppearanceControls();
        LoadGuardHolidayUi();
    }

    private void ShowNotice(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        try
        {
            NoticeBar.Severity = severity;
            NoticeBar.Message = message;
            NoticeBar.IsOpen = true;
            App.Instance?.ShowNotice(message);
        }
        catch { }
    }
    private void UpdateClassIslandStatus(bool force)
    {
        try { ClassIslandStatusText.Text = ClassIslandService.DescribeForUi(force); } catch { }
    }

    private void LoadClassIslandUi()
    {
        bool prev = _loading;
        _loading = true;
        try
        {
            var s = App.Instance.Store.Settings;
            PauseClassSwitch.IsOn = s.PauseDetectionDuringClass;
            if (ClassIslandDirBox.FocusState == FocusState.Unfocused)
                ClassIslandDirBox.Text = s.ClassIslandDir ?? "";
        }
        catch { }
        finally { _loading = prev; }
        UpdateClassIslandStatus(false);
    }

    private void PauseClassSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            var app = App.Instance;
            bool on = PauseClassSwitch.IsOn;
            app.Store.Settings.PauseDetectionDuringClass = on;
            app.Store.SaveSettings();
            UpdateClassIslandStatus(true);
            ShowNotice(on
                ? "已开启「上课期间不检测」：检测到 ClassIsland 课表且当前正在上课时，所有监控检测将自动暂停，下课后自动恢复。"
                : "已关闭「上课期间不检测」。", InfoBarSeverity.Success);
        }
        catch (Exception ex) { ShowNotice("保存失败：" + ex.Message, InfoBarSeverity.Error); }
    }

    private void SaveClassIslandDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var app = App.Instance;
            app.Store.Settings.ClassIslandDir = (ClassIslandDirBox.Text ?? "").Trim();
            app.Store.SaveSettings();
            UpdateClassIslandStatus(true);
            ShowNotice(string.IsNullOrEmpty(app.Store.Settings.ClassIslandDir)
                ? "已清除手动目录，改为自动检索 ClassIsland 课表。"
                : "已保存 ClassIsland 目录并刷新课表状态。", InfoBarSeverity.Success);
        }
        catch (Exception ex) { ShowNotice("保存失败：" + ex.Message, InfoBarSeverity.Error); }
    }

    private void RefreshClassIsland_Click(object sender, RoutedEventArgs e)
    {
        UpdateClassIslandStatus(true);
        ShowNotice("已刷新 ClassIsland 课表状态。", InfoBarSeverity.Informational);
    }

    private void LoadGuardHolidayUi()
    {
        try
        {
            var s = App.Instance.Store.Settings;
            ExitGuardSwitch.IsOn = s.ExitGuardEnabled;
            OnlineAiEndpointBox.Text = s.OnlineAiEndpoint ?? "";
            OnlineAiModelBox.Text = s.OnlineAiModel ?? "";
            OnlineAiKeyBox.Password = s.OnlineAiApiKey ?? "";
            var ov = HolidayService.GetOverrides();
            HolidayStatusText.Text = HolidayService.LastMessage + $" · 今日（{DateTime.Today:yyyy-MM-dd}）：{HolidayService.DescribeDay(DateOnly.FromDateTime(DateTime.Today))}";
            HolidayOverridesText.Text = ov.Count == 0 ? "手动修正：无（可在下方添加特定日期的放假 / 补班修正）" :
                "手动修正：" + string.Join("；", ov.OrderBy(k => k.Key).Select(k => $"{k.Key} {(k.Value ? "放假" : "补班")}"));
        }
        catch { }
    }

    private void ExitGuardSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool on = ExitGuardSwitch.IsOn;
        try
        {
            var app = App.Instance;
            if (on && (App.IsLiteEdition || !SecurityService.IsEnabled))
            {
                _loading = true; ExitGuardSwitch.IsOn = false; _loading = false;
                ShowNotice("退出 / 卸载验证复用应用锁凭据，请先在下方「安全与加密（应用锁）」中启用应用锁并设置密码。", InfoBarSeverity.Warning);
                return;
            }
            app.Store.Settings.ExitGuardEnabled = on;
            app.Store.SaveSettings();
            try { File.WriteAllText(Path.Combine(AppPaths.DataDir, "exit_guard.flag"), on ? "1" : "0"); } catch { }
            ShowNotice(on ? "已开启退出 / 卸载验证：退出程序与卸载软件时需要验证应用密码 / 个人恢复密钥 / 开发者验证器 TOTP（Windows 关机 / 注销不拦截）。" : "已关闭退出 / 卸载验证。", InfoBarSeverity.Success);
        }
        catch (Exception ex) { ShowNotice("保存失败：" + ex.Message, InfoBarSeverity.Error); }
    }

    private async void UpdateHolidays_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            HolidayStatusText.Text = "正在联网获取法定节假日（当年及次年）…";
            var (ok, msg) = await HolidayService.RefreshAsync(true);
            LoadGuardHolidayUi();
            ShowNotice(msg, ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
        catch (Exception ex) { ShowNotice("更新失败：" + ex.Message, InfoBarSeverity.Error); }
    }

    private void AddHolidayOverride_Click(object sender, RoutedEventArgs e)
    {
        string txt = (HolidayDateBox.Text ?? "").Trim();
        if (!DateOnly.TryParseExact(txt, "yyyy-MM-dd", out var d))
        {
            ShowNotice("日期格式应为 yyyy-MM-dd（例如 2026-10-01）。", InfoBarSeverity.Warning);
            return;
        }
        bool off = ((HolidayTypeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "off") == "off";
        HolidayService.SetOverride(d, off);
        HolidayDateBox.Text = "";
        LoadGuardHolidayUi();
        ShowNotice($"已修正 {txt} 为{(off ? "法定节假日（放假）" : "调休补班日（上班）")}。", InfoBarSeverity.Success);
    }

    private void ClearHolidayOverrides_Click(object sender, RoutedEventArgs e)
    {
        foreach (var k in HolidayService.GetOverrides().Keys.ToList()) HolidayService.RemoveOverride(k);
        LoadGuardHolidayUi();
        ShowNotice("已清除全部手动节假日修正。", InfoBarSeverity.Success);
    }

    private void SaveOnlineAi_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var app = App.Instance;
            var s = app.Store.Settings;
            s.OnlineAiEndpoint = (OnlineAiEndpointBox.Text ?? "").Trim();
            s.OnlineAiModel = (OnlineAiModelBox.Text ?? "").Trim();
            s.OnlineAiApiKey = (OnlineAiKeyBox.Password ?? "").Trim();
            app.Store.SaveSettings();
            ShowNotice("已保存联网 AI 接口设置（仅在内容检测任务选择「联网 AI 视觉识别」时使用）。", InfoBarSeverity.Success);
        }
        catch (Exception ex) { ShowNotice("保存失败：" + ex.Message, InfoBarSeverity.Error); }
    }

    private void LoadFromStore()
    {
        _loading = true;
        try
        {
            var app = App.Instance;
            var s = app.Store.Settings;
            SensSlider.Value = s.Sensitivity;
            SensValue.Text = s.Sensitivity.ToString();
            SyncAppearanceControls();
            CloseToTraySwitch.IsOn = s.CloseToTray;
            FloatingOnStartSwitch.IsOn = s.ShowFloatingOnStart;
            StartMinimizedSwitch.IsOn = s.StartMinimized;
            AutoStartSwitch.IsOn = AutoStart.IsEnabled();
            CleanupSwitch.IsOn = s.CleanupEnabled;
            KeepDaysBox.Value = s.KeepDays;
            MaxFilesBox.Value = s.MaxFilesPerTask;

            UpdateSensDesc();
            UpdateHotkeyStatus();
            UpdateAutoStartHint();
            UpdatePathText();
        }
        finally { _loading = false; }
        UpdateSecurityUi();
        LoadGuardHolidayUi();
        LoadClassIslandUi();
    }

    private void UpdateSensDesc()
    {
        int v = (int)Math.Round(SensSlider.Value);
        string level = v < 30 ? "较低（更保守，减少误报）" : v <= 70 ? "推荐区间（均衡）" : "较高（更灵敏，容易触发）";
        double aiThr = PersonDetectorAi.ScoreThresholdFor(v);
        SensDesc.Text = $"当前 {v}：{level}。用于「检测人」任务时人物置信度门槛约 {aiThr:0.000}；用于「检测物体移动」任务时运动面积门槛约 {(0.018 - 0.0155 * v / 100.0) * 100:0.00}% 的区域面积。推荐值 60，可随时在悬浮窗上拖动调整。";    }

    private void UpdateHotkeyStatus()
    {
        var app = App.Instance;
        var s = app.Store.Settings;
        StopHotkeyText.Text = s.HotkeyStop.Display;
        PauseHotkeyText.Text = s.HotkeyPause.Display;
        ResumeHotkeyText.Text = s.HotkeyResume.Display;
        string text = app.HotkeyStatusText;
        HotkeyBar.IsOpen = !string.IsNullOrEmpty(text);
        HotkeyBar.Message = text;
        if (HotkeyTestHint != null)
        {
            string note = app.HotkeyAutoAdjustedNote;
            HotkeyTestHint.Text = string.IsNullOrEmpty(note)
                ? "提示：修改快捷键后会立即重新注册；如果新快捷键已被其他程序占用，会恢复原快捷键并在此提示。默认快捷键若被占用会自动避让到同类的空闲组合键。"
                : note + "。提示：修改快捷键后会立即重新注册；自定义快捷键被占用会恢复原快捷键并在此提示。";
        }
    }

    private void UpdateAutoStartHint()
    {
        if (App.IsLiteEdition)
        {
            AutoStartHint.Text = AutoStart.IsEnabled()
                ? "当前已开启：登录 Windows 后会自动在系统托盘启动Guanlan Vigil（启动参数 --minimized），屏幕监控定时任务会按设定时间自动开始/停止。也可以在软件主窗口右上角（整个软件右上角）的「开机自启」按钮切换。启动命令：" + AutoStart.CommandLine
                : "当前未开启：不会写入开机启动项。开启后将在当前用户的注册表启动项中写入：" + AutoStart.CommandLine + "；登录后自动在托盘运行，屏幕监控定时任务可自动执行。也可以在软件主窗口右上角（整个软件右上角）的「开机自启」按钮切换。";
            return;
        }
        AutoStartHint.Text = AutoStart.IsEnabled()
            ? "当前已开启：登录 Windows 后会自动在系统托盘启动Guanlan Vigil（启动参数 --minimized），摄像头监控与屏幕监控的定时任务会按设定时间自动开始/停止。若启用了应用锁，需先解锁一次后定时任务才会加载运行。也可以在软件主窗口右上角（整个软件右上角）的「开机自启」按钮切换。启动命令：" + AutoStart.CommandLine
            : "当前未开启：不会写入开机启动项。开启后将在当前用户的注册表启动项中写入：" + AutoStart.CommandLine + "；登录后自动在托盘运行，摄像头/屏幕定时任务可自动执行。也可以在软件主窗口右上角（整个软件右上角）的「开机自启」按钮切换。";
    }

    private void UpdatePathText()
    {
        PathProgramText.Text = "程序目录：" + AppPaths.BaseDir;
        PathShotsText.Text = "截图目录：" + AppPaths.ShotsDir + "\\<任务名>\\";
        PathVideosText.Text = "录像目录：" + AppPaths.VideosDir + "\\<任务名>\\（屏幕监控）";
        if (App.IsLiteEdition)
        {
            PathDataText.Text = "数据目录：" + AppPaths.DataDir + "\\（settings.json / tasks.json / history.json）";
        }
        else
        {
            PathCameraText.Text = "摄像头目录：" + AppPaths.CameraRootDir + "\\（截图\\<任务名>\\、录像\\<任务名>\\）";
            PathDataText.Text = "数据目录：" + AppPaths.DataDir + "\\（settings.json / tasks.json / history.json / camera_tasks.json / camera_history.json / camera_settings.json）";
        }
        long size = 0;
        try
        {
            var roots = App.IsLiteEdition
                ? new[] { AppPaths.ShotsDir, AppPaths.VideosDir }
                : new[] { AppPaths.ShotsDir, AppPaths.VideosDir, AppPaths.CameraRootDir };
            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    try { size += new FileInfo(f).Length; } catch { }
                }
            }
        }
        catch { }
        UsageText.Text = App.IsLiteEdition
            ? $"屏幕截图与录像当前占用空间约 {Ui.FormatBytes(size)}。便携精简版的所有数据都保存在程序所在目录内，不会写入系统盘或注册表（仅「开机自动启动」会写入当前用户的启动项，可随时关闭）。"
            : $"屏幕截图、录像与摄像头记录当前占用空间约 {Ui.FormatBytes(size)}。安装版与便携版的所有数据都保存在程序所在目录内，不会写入系统盘或注册表（仅「开机自动启动」会写入当前用户的启动项，可随时关闭）。";
    }

    // ---------------- 外观与通知（主题 / 亚克力 / 全局通知） ----------------

    private void SyncAppearanceControls()
    {
        if (ThemeBox == null || AcrylicSwitch == null || NotificationsSwitch == null) return;
        var s = App.Instance.Store.Settings;
        _loadingAppearance = true;
        try
        {
            ThemeBox.SelectedIndex = s.ThemeMode == "Light" ? 1 : 0;
            AcrylicSwitch.IsOn = s.AcrylicEnabled;
            NotificationsSwitch.IsOn = !s.NotificationsDisabled;
        }
        finally { _loadingAppearance = false; }
    }

    private void ThemeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingAppearance || _loading) return;
        var app = App.Instance;
        string mode = (ThemeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Dark";
        if (mode != "Light") mode = "Dark";
        if (app.Store.Settings.ThemeMode == mode) return;
        app.Store.Settings.ThemeMode = mode;
        app.Store.SaveSettings();
        // 应用主题并重建当前页面（代码侧画刷也跟随新主题）
        app.ApplyAppearance(reloadPage: true);
    }

    private void AcrylicSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingAppearance || _loading) return;
        var app = App.Instance;
        bool on = AcrylicSwitch.IsOn;
        if (app.Store.Settings.AcrylicEnabled == on) return;
        app.Store.Settings.AcrylicEnabled = on;
        app.Store.SaveSettings();
        app.ApplyAppearance(reloadPage: false);
        app.ShowNotice(on
            ? "已开启 WinUI 3 亚克力（Acrylic）背景；如系统不支持透明效果会自动回退为当前主题的纯色背景。"
            : "已关闭亚克力背景，主窗口与悬浮窗改用当前主题的纯色背景。");
    }

    private void NotificationsSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingAppearance || _loading) return;
        var app = App.Instance;
        bool enable = NotificationsSwitch.IsOn;
        if ((!app.Store.Settings.NotificationsDisabled) == enable) return;
        app.SetGlobalNotificationsEnabled(enable, false);
    }

    // ---------------- 灵敏度与光线 ----------------

    private void SensSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (SensValue == null) return;
        int v = (int)Math.Round(e.NewValue);
        SensValue.Text = v.ToString();
        UpdateSensDesc();
        if (_loading) return;
        var s = App.Instance.Store.Settings;
        if (s.Sensitivity != v)
        {
            s.Sensitivity = v;
            App.Instance.Store.SaveSettings();
        }
    }

    private void ResetSensitivity_Click(object sender, RoutedEventArgs e)
    {
        SensSlider.Value = 60;
    }

    // ---------------- 快捷键 ----------------

    private async void ChangeHotkey_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string which) return;
        var app = App.Instance;
        var s = app.Store.Settings;
        (HotkeyConfig current, string label, var conflicts) = which switch
        {
            "stop" => (s.HotkeyStop, "停止监控", new[] { ("暂停监控", s.HotkeyPause), ("继续监控", s.HotkeyResume) }),
            "pause" => (s.HotkeyPause, "暂停监控", new[] { ("停止监控", s.HotkeyStop), ("继续监控", s.HotkeyResume) }),
            _ => (s.HotkeyResume, "继续监控", new[] { ("停止监控", s.HotkeyStop), ("暂停监控", s.HotkeyPause) })
        };
        var dialog = new HotkeyCaptureDialog(label, current, conflicts) { XamlRoot = XamlRoot };
        var res = await dialog.ShowThemedAsync();
        if (res != ContentDialogResult.Primary || dialog.Result == null) return;

        var newCfg = dialog.Result;
        var oldStop = s.HotkeyStop.Clone();
        var oldPause = s.HotkeyPause.Clone();
        var oldResume = s.HotkeyResume.Clone();
        if (which == "stop") s.HotkeyStop = newCfg.Clone();
        else if (which == "pause") s.HotkeyPause = newCfg.Clone();
        else s.HotkeyResume = newCfg.Clone();

        app.ApplyHotkeys();
        bool ok = which switch
        {
            "stop" => app.HotkeyStopOk,
            "pause" => app.HotkeyPauseOk,
            _ => app.HotkeyResumeOk
        };
        if (!ok)
        {
            s.HotkeyStop = oldStop; s.HotkeyPause = oldPause; s.HotkeyResume = oldResume;
            app.ApplyHotkeys();
            UpdateHotkeyStatus();
            var restored = which switch { "stop" => s.HotkeyStop, "pause" => s.HotkeyPause, _ => s.HotkeyResume };
            NoticeBar.Message = $"快捷键 {newCfg.Display} 注册失败（可能已被其他程序占用），已恢复为 {restored.Display}。";
            NoticeBar.IsOpen = true;
            app.ShowNotice(NoticeBar.Message);
            return;
        }
        app.Store.SaveSettings();
        UpdateHotkeyStatus();
        NoticeBar.Message = $"「{label}」快捷键已更新为 {newCfg.Display}，立即生效。";
        NoticeBar.IsOpen = true;
        app.ShowNotice(NoticeBar.Message);
    }

    private void ResetHotkeys_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance;
        var s = app.Store.Settings;
        s.HotkeyStop = new HotkeyConfig(HotkeyUtil.ModControl | HotkeyUtil.ModAlt, 0x53);
        s.HotkeyPause = new HotkeyConfig(HotkeyUtil.ModControl | HotkeyUtil.ModAlt, 0x50);
        s.HotkeyResume = new HotkeyConfig(HotkeyUtil.ModControl | HotkeyUtil.ModAlt, 0x52);
        app.ApplyHotkeys();
        app.Store.SaveSettings();
        UpdateHotkeyStatus();
        var hs = app.Store.Settings;
        NoticeBar.Message = $"已恢复默认快捷键：{hs.HotkeyStop.Display} 停止、{hs.HotkeyPause.Display} 暂停、{hs.HotkeyResume.Display} 继续" +
            (string.IsNullOrEmpty(app.HotkeyAutoAdjustedNote) ? "。" : "（部分默认快捷键被占用，已自动避让，详见下方提示）。");
        NoticeBar.IsOpen = true;
        app.ShowNotice(NoticeBar.Message);
    }

    // ---------------- 窗口与启动 ----------------

    private void CloseToTraySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = App.Instance.Store.Settings;
        if (s.CloseToTray == CloseToTraySwitch.IsOn) return;
        s.CloseToTray = CloseToTraySwitch.IsOn;
        App.Instance.Store.SaveSettings();
    }

    private void FloatingOnStartSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = App.Instance.Store.Settings;
        if (s.ShowFloatingOnStart == FloatingOnStartSwitch.IsOn) return;
        s.ShowFloatingOnStart = FloatingOnStartSwitch.IsOn;
        App.Instance.Store.SaveSettings();
    }

    private void StartMinimizedSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = App.Instance.Store.Settings;
        if (s.StartMinimized == StartMinimizedSwitch.IsOn) return;
        s.StartMinimized = StartMinimizedSwitch.IsOn;
        App.Instance.Store.SaveSettings();
    }

    private void AutoStartSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool want = AutoStartSwitch.IsOn;
        var app = App.Instance;
        if (!AutoStart.SetEnabled(want, out string error))
        {
            _loading = true;
            AutoStartSwitch.IsOn = !want;
            _loading = false;
            NoticeBar.Message = "设置开机自动启动失败：" + error;
            NoticeBar.IsOpen = true;
            return;
        }
        app.Store.Settings.AutoStart = want;
        app.Store.SaveSettings();
        UpdateAutoStartHint();
        NoticeBar.Message = want
            ? "已开启开机自动启动：下次登录 Windows 后Guanlan Vigil会自动在托盘运行，摄像头/屏幕定时任务会按设定执行（若启用了应用锁，需要先解锁一次）。"
            : "已关闭开机自动启动，并移除了启动项。";
        NoticeBar.IsOpen = true;
        app.ShowNotice(NoticeBar.Message);
    }

    private void ShowFloating_Click(object sender, RoutedEventArgs e) => App.Instance.ShowFloating();

    private void ShowMain_Click(object sender, RoutedEventArgs e) => App.Instance.ShowMainWindow();

    // ---------------- 自动清理 ----------------

    private void CleanupSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = App.Instance.Store.Settings;
        if (s.CleanupEnabled == CleanupSwitch.IsOn) return;
        s.CleanupEnabled = CleanupSwitch.IsOn;
        App.Instance.Store.SaveSettings();
        CleanupResultText.Text = s.CleanupEnabled ? "自动清理已开启。" : "自动清理已关闭，历史文件将一直保留直到手动删除。";
    }

    private void CleanupNumber_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading) return;
        var s = App.Instance.Store.Settings;
        int days = double.IsNaN(KeepDaysBox.Value) ? s.KeepDays : Math.Clamp((int)Math.Round(KeepDaysBox.Value), 1, 3650);
        int max = double.IsNaN(MaxFilesBox.Value) ? s.MaxFilesPerTask : Math.Clamp((int)Math.Round(MaxFilesBox.Value), 5, 100000);
        if (days == s.KeepDays && max == s.MaxFilesPerTask) return;
        s.KeepDays = days;
        s.MaxFilesPerTask = max;
        App.Instance.Store.SaveSettings();
    }

    private async void CleanupNow_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance;
        if (!app.Store.Settings.CleanupEnabled)
        {
            CleanupResultText.Text = "自动清理已关闭，请先开启后再清理（或手动删除截图/录像文件夹中的文件）。";
            return;
        }
        CleanupNowButton.IsEnabled = false;
        CleanupResultText.Text = "正在清理…";
        try
        {
            var res = await System.Threading.Tasks.Task.Run(() => app.Store.RunCleanup());
            CleanupResultText.Text = res.Summary + "。";
            UpdatePathText();
        }
        catch (Exception ex)
        {
            CleanupResultText.Text = "清理失败：" + ex.Message;
        }
        finally { CleanupNowButton.IsEnabled = true; }
    }

    // ---------------- 目录 ----------------

    private void OpenDir_Click(object sender, RoutedEventArgs e)
    {
        string? dir = (sender as FrameworkElement)?.Tag as string;
        dir = dir switch
        {
            "program" => AppPaths.BaseDir,
            "shots" => AppPaths.ShotsDir,
            "videos" => AppPaths.VideosDir,
            "camera" => AppPaths.CameraRootDir,
            "data" => AppPaths.DataDir,
            _ => null
        };
        if (dir == null) return;
        Directory.CreateDirectory(dir);
        Ui.OpenInExplorer(dir);
    }

    // ---------------- 安全与加密（应用锁） ----------------

    private void ShowSecurityNotice(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        SecurityNoticeBar.Severity = severity;
        SecurityNoticeBar.Message = message;
        SecurityNoticeBar.IsOpen = true;
    }

    private void UpdateSecurityUi()
    {
        if (SecurityStatusText == null) return;
        bool enabled = SecurityService.IsEnabled;
        SecurityDisabledPanel.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        SecurityEnabledPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!enabled)
        {
            SecurityStatusText.Text = "当前状态：未启用应用锁。数据与媒体文件以普通格式保存在程序目录中。";
            return;
        }
        string exp = "";
        if (SecurityService.IsUnlocked && SecurityService.UnlockExpiresAt.HasValue)
            exp = $"；本次解锁剩余约 {Math.Max(0, Math.Ceiling((SecurityService.UnlockExpiresAt.Value - DateTime.Now).TotalMinutes)):0} 分钟";
        SecurityStatusText.Text = $"当前状态：已启用应用锁（数据、历史、截图与录像均以 AES-256-GCM 加密存储）；{(SecurityService.IsUnlocked ? "已解锁" : "已锁定")}{exp}。";
        _loadingPrivacy = true;
        try { PrivacyModeSwitch.IsOn = SecurityService.PrivacyModeWhenLocked; } finally { _loadingPrivacy = false; }
        SyncDurationUi();
    }

    private void PrivacyModeSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingPrivacy || !SecurityService.IsEnabled) return;
        SecurityService.PrivacyModeWhenLocked = PrivacyModeSwitch.IsOn;
        ShowSecurityNotice(PrivacyModeSwitch.IsOn
            ? "已开启锁定隐私模式：界面锁定后会隐藏托盘图标与全部通知，已运行的监控仍在后台加密保存；需要解锁时重新运行桌面「Guanlan Vigil」快捷方式即可唤出锁屏界面。"
            : "已关闭锁定隐私模式：锁定后托盘图标保留，可双击托盘图标打开锁屏界面。", InfoBarSeverity.Informational);
    }

    private void SyncDurationUi()
    {
        if (DurationBox == null) return;
        _loadingDuration = true;
        try
        {
            int cur = SecurityService.UnlockDurationMinutes;
            int[] presets = { 10, 20, 30, 60, 120 };
            int idx = Array.IndexOf(presets, cur);
            bool custom = idx < 0;
            DurationBox.SelectedIndex = custom ? 5 : idx;
            CustomDurationBox.Value = cur;
            CustomDurationBox.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
            DurationUnitText.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _loadingDuration = false; }
    }

    private void DurationBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingDuration || !SecurityService.IsEnabled) return;
        string tag = (DurationBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "10";
        if (tag == "custom")
        {
            _loadingDuration = true;
            CustomDurationBox.Value = SecurityService.UnlockDurationMinutes;
            CustomDurationBox.Visibility = Visibility.Visible;
            DurationUnitText.Visibility = Visibility.Visible;
            _loadingDuration = false;
            return;
        }
        CustomDurationBox.Visibility = Visibility.Collapsed;
        DurationUnitText.Visibility = Visibility.Collapsed;
        if (int.TryParse(tag, out int minutes)) SetUnlockDuration(minutes);
    }

    private void CustomDurationBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loadingDuration || !SecurityService.IsEnabled) return;
        if ((DurationBox.SelectedItem as ComboBoxItem)?.Tag as string != "custom") return;
        if (double.IsNaN(CustomDurationBox.Value)) return;
        SetUnlockDuration((int)Math.Round(CustomDurationBox.Value));
    }

    private void SetUnlockDuration(int minutes)
    {
        int m = Math.Clamp(minutes, 1, 1440);
        if (m == SecurityService.UnlockDurationMinutes) return;
        SecurityService.SetUnlockDuration(m);
        ShowSecurityNotice($"解锁有效时长已设为 {m} 分钟（当前解锁会话已按新时长顺延），超时后自动锁定。", InfoBarSeverity.Success);
    }

    private static TextBlock DialogError(string text = "") => new()
    {
        Text = text, Foreground = Ui.Bad,
        FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible
    };

    private async void EnableSecurity_Click(object sender, RoutedEventArgs e)
    {
        if (SecurityService.IsEnabled) return;
        var pwd1 = new PasswordBox { PlaceholderText = "新密码（至少 6 位，建议字母+数字）" };
        var pwd2 = new PasswordBox { PlaceholderText = "再次输入密码" };
        var err = DialogError();
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = "启用后，所有设置、任务、历史、截图、录像与摄像头记录都会立即使用 AES-256-GCM 加密存储；密码仅用于派生密钥来包裹随机主密钥，不会以明文或可逆形式保存。\n请先停止正在运行的监控任务，并牢记密码。\n启用完成后，会立即生成你的「个人恢复密钥」（25 位）并只显示这一次，请务必抄写或保存好；忘记密码时可用它解锁，也可联系 Vigil Dev Team 使用「开发者恢复密钥」或「开发者一次性验证码」应急解锁（个人恢复密钥与开发者密钥都不会保存明文，开发者密钥不在软件界面显示）。",
            TextWrapping = TextWrapping.Wrap, Foreground = Ui.Soft, FontSize = 12.5
        });
        panel.Children.Add(pwd1);
        panel.Children.Add(pwd2);
        panel.Children.Add(err);
        string? chosen = null;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "设置应用密码并启用加密", PrimaryButtonText = "启用加密",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary, Content = panel
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            string p = pwd1.Password ?? "";
            if (p.Length < 6) { args.Cancel = true; err.Text = "密码长度至少 6 位。"; err.Visibility = Visibility.Visible; return; }
            if (p != (pwd2.Password ?? "")) { args.Cancel = true; err.Text = "两次输入的密码不一致，请重新输入。"; err.Visibility = Visibility.Visible; return; }
            chosen = p;
        };
        if (await dialog.ShowThemedAsync() != ContentDialogResult.Primary || chosen == null) return;

        var app = App.Instance;
        app.StopActive();
        ShowSecurityNotice("正在加密已有数据与媒体文件，请稍候…", InfoBarSeverity.Informational);
        var result = await SecurityService.EnableAsync(chosen, 10);
        ShowSecurityNotice(result.Message, result.Ok && result.Errors == 0 ? InfoBarSeverity.Success : (result.Ok ? InfoBarSeverity.Warning : InfoBarSeverity.Error));
        UpdateSecurityUi();
        UpdatePathText();
        if (result.Ok)
        {
            app.ShowNotice("应用锁已启用，数据与媒体文件已加密存储。请妥善保存个人恢复密钥。");
            if (!string.IsNullOrEmpty(result.UserRecoveryKey))
                await RecoveryKeyDialog.ShowOnceAsync(XamlRoot, result.UserRecoveryKey, false);
        }
    }

    private sealed class AuthUi
    {
        public ComboBox MethodBox = null!;
        public PasswordBox PasswordBox = null!;
        public TextBox RecoveryBox = null!;
        public TextBox TotpBox = null!;
        public StackPanel Panel = null!;

        public AuthMethod Method => (MethodBox.SelectedItem as ComboBoxItem)?.Tag is AuthMethod m ? m : AuthMethod.Password;

        /// <summary>读取用户填写的凭据：密码保留原始字符（不裁剪空格），恢复密钥/验证码去除首尾空白</summary>
        public string Credential => Method switch
        {
            AuthMethod.Password => PasswordBox.Password ?? "",
            AuthMethod.RecoveryKey => (RecoveryBox.Text ?? "").Trim(),
            _ => (TotpBox.Text ?? "").Trim()
        };

        public string EmptyMessage => Method switch
        {
            AuthMethod.Password => "请输入当前密码。",
            AuthMethod.RecoveryKey => "请输入恢复密钥（个人恢复密钥或开发者恢复密钥）。",
            _ => "请输入开发者验证器当前显示的 6 位验证码。"
        };
    }

    /// <summary>构建「验证身份」输入面板：支持当前密码 / 恢复密钥（个人或开发者）/ 开发者验证码 三种方式任选其一</summary>
    private static AuthUi BuildAuthPanel(string actionHint)
    {
        var ui = new AuthUi();
        ui.MethodBox = new ComboBox { Header = "验证方式（任选一种）", HorizontalAlignment = HorizontalAlignment.Stretch };
        ui.MethodBox.Items.Add(new ComboBoxItem { Content = "当前密码", Tag = AuthMethod.Password });
        ui.MethodBox.Items.Add(new ComboBoxItem { Content = "恢复密钥（个人恢复密钥 / 开发者恢复密钥）", Tag = AuthMethod.RecoveryKey });
        ui.MethodBox.Items.Add(new ComboBoxItem { Content = "开发者验证器一次性验证码（6 位）", Tag = AuthMethod.Totp });
        ui.PasswordBox = new PasswordBox { Header = "当前密码", PlaceholderText = "请输入当前应用密码" };
        ui.RecoveryBox = new TextBox { Header = "恢复密钥", PlaceholderText = "25 位恢复密钥（个人恢复密钥或开发者恢复密钥，可含连字符/空格）", MaxLength = 40, Visibility = Visibility.Collapsed };
        ui.TotpBox = new TextBox { Header = "开发者验证码", PlaceholderText = "开发者验证器当前显示的 6 位数字", MaxLength = 6, Visibility = Visibility.Collapsed };
        ui.MethodBox.SelectionChanged += (_, _) =>
        {
            var m = ui.Method;
            ui.PasswordBox.Visibility = m == AuthMethod.Password ? Visibility.Visible : Visibility.Collapsed;
            ui.RecoveryBox.Visibility = m == AuthMethod.RecoveryKey ? Visibility.Visible : Visibility.Collapsed;
            ui.TotpBox.Visibility = m == AuthMethod.Totp ? Visibility.Visible : Visibility.Collapsed;
        };
        ui.MethodBox.SelectedIndex = 0;
        ui.Panel = new StackPanel { Spacing = 8 };
        ui.Panel.Children.Add(new TextBlock
        {
            Text = actionHint,
            TextWrapping = TextWrapping.Wrap, Foreground = Ui.Muted, FontSize = 12
        });
        ui.Panel.Children.Add(ui.MethodBox);
        ui.Panel.Children.Add(ui.PasswordBox);
        ui.Panel.Children.Add(ui.RecoveryBox);
        ui.Panel.Children.Add(ui.TotpBox);
        return ui;
    }

    private async void ChangePassword_Click(object sender, RoutedEventArgs e)
    {
        if (!SecurityService.IsEnabled) return;
        var auth = BuildAuthPanel("为防止他人误操作，修改密码前需要验证身份：可使用「当前密码」「恢复密钥」（个人恢复密钥或开发者恢复密钥）或「开发者验证器一次性验证码」中的任意一种。验证失败会计入失败次数与安全告警日志。");
        var pwd1 = new PasswordBox { Header = "新密码", PlaceholderText = "新密码（至少 6 位）" };
        var pwd2 = new PasswordBox { Header = "确认新密码", PlaceholderText = "再次输入新密码" };
        var err = DialogError();
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(auth.Panel);
        panel.Children.Add(pwd1);
        panel.Children.Add(pwd2);
        panel.Children.Add(err);
        panel.Children.Add(new TextBlock
        {
            Text = "如忘记密码，可使用个人恢复密钥、开发者恢复密钥或开发者验证器一次性验证码解锁；如无法解锁，请联系开发者：QQ 18065868，手机 15160487503（紧急时使用）。",
            TextWrapping = TextWrapping.Wrap, Foreground = Ui.Soft, FontSize = 11.5
        });
        string? chosenNew = null;
        AuthMethod chosenMethod = AuthMethod.Password;
        string chosenCred = "";
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "修改应用密码", PrimaryButtonText = "修改密码",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary, Content = panel
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            string cred = auth.Credential;
            if (cred.Length == 0) { args.Cancel = true; err.Text = auth.EmptyMessage; err.Visibility = Visibility.Visible; return; }
            string p = pwd1.Password ?? "";
            if (p.Length < 6) { args.Cancel = true; err.Text = "新密码长度至少 6 位。"; err.Visibility = Visibility.Visible; return; }
            if (p != (pwd2.Password ?? "")) { args.Cancel = true; err.Text = "两次输入的新密码不一致。"; err.Visibility = Visibility.Visible; return; }
            chosenNew = p;
            chosenMethod = auth.Method;
            chosenCred = cred;
        };
        if (await dialog.ShowThemedAsync() != ContentDialogResult.Primary || chosenNew == null) return;
        NoticeBar.IsOpen = false;
        var result = await SecurityService.ChangePasswordWithAuthAsync(chosenMethod, chosenCred, chosenNew);
        ShowSecurityNotice(result.Message, result.Ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        UpdateSecurityUi();
        App.Instance.ShowNotice(result.Ok ? "应用密码已修改，数据无需重新加密。" : "修改密码失败：" + result.Message);
    }

    private async void DisableSecurity_Click(object sender, RoutedEventArgs e)
    {
        if (!SecurityService.IsEnabled) return;
        var auth = BuildAuthPanel("为防止他人误操作，关闭加密前需要验证身份：可使用「当前密码」「恢复密钥」（个人恢复密钥或开发者恢复密钥）或「开发者验证器一次性验证码」中的任意一种。验证失败不会关闭加密，但会计入失败次数与安全告警日志。");
        var confirm = new CheckBox { Content = "我确认关闭应用锁并解密所有文件（恢复为普通文件保存）" };
        var err = DialogError();
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = "关闭加密后，所有任务、历史、截图与录像将解密为普通文件保存在程序目录中，启动时也不再需要密码。请确认当前电脑与程序目录由你控制。",
            TextWrapping = TextWrapping.Wrap, Foreground = Ui.Soft, FontSize = 12.5
        });
        panel.Children.Add(auth.Panel);
        panel.Children.Add(confirm);
        panel.Children.Add(err);
        AuthMethod chosenMethod = AuthMethod.Password;
        string chosenCred = "";
        bool confirmed = false;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "关闭加密（应用锁）", PrimaryButtonText = "关闭加密并解密文件",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary, Content = panel
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (confirm.IsChecked != true) { args.Cancel = true; err.Text = "请先勾选确认项。"; err.Visibility = Visibility.Visible; return; }
            string cred = auth.Credential;
            if (cred.Length == 0) { args.Cancel = true; err.Text = auth.EmptyMessage; err.Visibility = Visibility.Visible; return; }
            chosenMethod = auth.Method;
            chosenCred = cred;
            confirmed = true;
        };
        if (await dialog.ShowThemedAsync() != ContentDialogResult.Primary || !confirmed) return;
        var app = App.Instance;
        app.StopActive();
        ShowSecurityNotice("正在验证并解密文件，请稍候…", InfoBarSeverity.Informational);
        var result = await SecurityService.DisableAsync(chosenMethod, chosenCred);
        ShowSecurityNotice(result.Message, result.Ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        UpdateSecurityUi();
        UpdatePathText();
        if (result.Ok) app.ShowNotice("应用锁已关闭，文件已恢复为普通格式。");
    }

    private void LockNow_Click(object sender, RoutedEventArgs e)
    {
        if (!SecurityService.IsEnabled) return;
        App.Instance.LockApplicationNow();
    }
}
