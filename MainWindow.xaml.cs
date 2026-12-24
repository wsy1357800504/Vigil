using System.IO;
using Guanlan.Models;
using Guanlan.Native;
using Guanlan.Services;
using Guanlan.UI;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using WinRT.Interop;

namespace Guanlan;

public sealed partial class MainWindow : Window
{
    private bool _allowClose;
    private DispatcherTimer? _footerTimer;
    public bool IsShown { get; private set; }

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Title = "Guanlan Vigil";
        try { AppWindow.SetIcon(Path.Combine(AppPaths.AssetsDir, "guanlan.ico")); } catch { }
        try { DpiSubclass.Attach(WindowNative.GetWindowHandle(this)); } catch { }

        // WinUI 3 风格自定义标题栏：内容延伸到标题栏区域，系统最小化/最大化/关闭按钮以深色风格叠加在右上角
        try
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
        }
        catch { }
        try
        {
            var img = new BitmapImage(new Uri(Path.Combine(AppPaths.AssetsDir, "guanlan_64.png")));
            TitleBarIcon.Source = img;
        }
        catch { }

        double scale = GetWindowScale();
        int winW = (int)(1140 * scale), winH = (int)(780 * scale);
        try
        {
            var da = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var wa = da.WorkArea;
            winW = Math.Min(winW, Math.Max((int)(760 * scale), wa.Width - (int)(16 * scale)));
            winH = Math.Min(winH, Math.Max((int)(560 * scale), wa.Height - (int)(16 * scale)));
            AppWindow.Resize(new SizeInt32(winW, winH));
            AppWindow.Move(new PointInt32(wa.X + Math.Max(0, (wa.Width - winW) / 2), wa.Y + Math.Max(0, (wa.Height - winH) / 2)));
        }
        catch
        {
            AppWindow.Resize(new SizeInt32(winW, winH));
        }
        AppWindow.Closing += AppWindow_Closing;

        var app = App.Instance;
        if (app != null) app.EngineStateUiChanged += UpdateFooter;
        UpdateFooter();
        // 定时刷新页脚：上课期间不检测状态变化（上课 / 下课）无需等待引擎状态事件即可显示
        _footerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _footerTimer.Tick += (_, _) => UpdateFooter();
        _footerTimer.Start();
        if (App.IsLiteEdition)
        {
            NavClassroom.Visibility = Visibility.Collapsed;
            NavLive.Visibility = Visibility.Collapsed;
            NavAlarms.Visibility = Visibility.Collapsed;
        }
        // 主题与亚克力背景：在创建首个页面前确定元素主题，确保页面与后续对话框使用正确配色
        ApplyAppearance();
        RootGrid.ActualThemeChanged += (_, _) => App.Instance?.OnRootThemeChanged();
        ApplyMainTopMost(App.Instance?.Store.Settings.MainTopMost == true, save: false);
        Nav.SelectedItem = NavScreen;
        try { LockIcon.Source = Ui.LoadBitmap(Path.Combine(AppPaths.AssetsDir, "guanlan_256.png"), 128); } catch { }
        RefreshLockUiTexts();
        RefreshAutoStartToggle();
        RefreshNotifyToggle();
        if (app != null)
        {
            app.SettingsUiChanged += OnSettingsUiChanged;
            app.Store.SettingsChanged += OnSettingsUiChanged;
        }
    }

    private void OnSettingsUiChanged()
    {
        RefreshAutoStartToggle();
        RefreshNotifyToggle();
    }

    // ---------------- 主题（浅色/深色/跟随系统）与亚克力（Acrylic）背景 ----------------

    private static Windows.UI.Color HexColor(uint rgb, byte a = 255) =>
        Windows.UI.Color.FromArgb(a, (byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));

    /// <summary>应用主题与亚克力设置到主窗口（供 App.ApplyAppearance 调用，也可单独调用）</summary>
    public void ApplyAppearance()
    {
        var app = App.Instance;
        var theme = app?.PreferredTheme ?? ElementTheme.Default;
        if (RootGrid.RequestedTheme != theme) RootGrid.RequestedTheme = theme;
        bool light = theme == ElementTheme.Light || (theme == ElementTheme.Default && App.SystemPrefersLight());
        app?.ApplyThemeFlags(light);

        bool acrylicWanted = app?.Store.Settings.AcrylicEnabled == true;
        bool backdropOk = false;
        try
        {
            if (acrylicWanted)
            {
                SystemBackdrop = new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop();
                backdropOk = true;
            }
            else
            {
                SystemBackdrop = null;
            }
        }
        catch
        {
            backdropOk = false;
            try { SystemBackdrop = null; } catch { }
        }
        bool useAcrylic = acrylicWanted && backdropOk;
        var pageBg = light ? HexColor(0xF8FAFD) : HexColor(0x0B1220);
        // 亚克力开启：深色主题完全透明让 Acrylic 透出；浅色主题叠加一层半透明白色薄纱，
        // 既保留透明模糊效果，又让窗口顶部 1px 系统边框（Win10 浅色为白色）与背景更接近、不显眼
        Brush rootBg = useAcrylic
            ? (light ? new SolidColorBrush(HexColor(0xFFFFFF, 0x99)) : new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)))
            : new SolidColorBrush(pageBg);
        RootGrid.Background = rootBg;
        AppTitleBar.Background = useAcrylic ? new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)) : new SolidColorBrush(pageBg);
        ApplyTitleBarColors(light, useAcrylic, pageBg);
        RefreshAutoStartToggle();
        RefreshNotifyToggle();
    }

    private void ApplyTitleBarColors(bool light, bool acrylic, Windows.UI.Color pageBg)
    {
        // DWM 窗口边框/非客户区跟随当前主题：消除深色主题下窗口最上方 1px 白线（浅色主题下也使边框匹配背景）
        try
        {
            IntPtr hwnd = WindowNative.GetWindowHandle(this);
            int useDark = light ? 0 : 1;
            if (NativeMethods.DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int)) != 0)
                NativeMethods.DwmSetWindowAttribute(hwnd, 19, ref useDark, sizeof(int)); // 旧版 Windows 10 兼容
            // DWMWA_BORDER_COLOR(34) / DWMWA_CAPTION_COLOR(35)：Windows 11 及部分新版本支持；失败无副作用
            // DWMWA_BORDER_COLOR(34)：Windows 11 支持；Windows 10 上调用会被忽略（无副作用）。
            // Windows 10 的浅色 1px 边框通过把浅色背景设为接近白色来弱化，深色主题则由上面的沉浸式深色模式变为黑色。
            int border = light ? 0x00FDFAF8 : 0x0020120B; // COLORREF = 0x00BBGGRR（浅色 #F8FAFD / 深色 #0B1220）
            NativeMethods.DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));
        }
        catch { }
        try
        {
            var tb = AppWindow.TitleBar;
            tb.PreferredHeightOption = TitleBarHeightOption.Standard;
            var transparent = Windows.UI.Color.FromArgb(0, 0, 0, 0);
            var fg = light ? HexColor(0x0F172A) : HexColor(0xE2E8F0);
            var muted = light ? HexColor(0x64748B) : HexColor(0x94A3B8);
            Windows.UI.Color bg = acrylic ? transparent : pageBg;
            Windows.UI.Color hover = light
                ? (acrylic ? HexColor(0x0F172A, 22) : HexColor(0xE2E8F0))
                : (acrylic ? HexColor(0xFFFFFF, 30) : HexColor(0x1E293B));
            Windows.UI.Color pressed = light
                ? (acrylic ? HexColor(0x0F172A, 42) : HexColor(0xCBD5E1))
                : (acrylic ? HexColor(0xFFFFFF, 52) : HexColor(0x334155));
            tb.BackgroundColor = bg;
            tb.ForegroundColor = fg;
            tb.InactiveBackgroundColor = bg;
            tb.InactiveForegroundColor = muted;
            tb.ButtonBackgroundColor = acrylic ? transparent : bg;
            tb.ButtonForegroundColor = fg;
            tb.ButtonHoverBackgroundColor = hover;
            tb.ButtonHoverForegroundColor = fg;
            tb.ButtonPressedBackgroundColor = pressed;
            tb.ButtonPressedForegroundColor = fg;
            tb.ButtonInactiveBackgroundColor = acrylic ? transparent : bg;
            tb.ButtonInactiveForegroundColor = muted;
        }
        catch { }
    }

    /// <summary>根元素当前实际主题是否为浅色（供 App 在系统主题切换时同步调色板）</summary>
    public bool IsRootLight => RootGrid.ActualTheme == ElementTheme.Light;

    /// <summary>主题变化后重建当前页面，使代码创建的画刷跟随新主题</summary>
    public void ReloadCurrentPage()
    {
        try
        {
            var cur = ContentFrame.CurrentSourcePageType;
            if (cur != null) ContentFrame.Navigate(cur);
        }
        catch { }
    }

    // ---------------- 标题栏全局「通知」开关 ----------------

    private void TitleNotifyToggle_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance;
        if (app == null) return;
        bool disable = TitleNotifyToggle.IsChecked == true;
        app.SetGlobalNotificationsEnabled(!disable, true);
        RefreshNotifyToggle();
    }

    /// <summary>刷新标题栏右上角「通知：开/关」开关（开=允许托盘通知；关=静音全部托盘通知气泡）</summary>
    public void RefreshNotifyToggle()
    {
        try
        {
            var app = App.Instance;
            bool enabled = app == null || !app.Store.Settings.NotificationsDisabled;
            if (TitleNotifyToggle != null) TitleNotifyToggle.IsChecked = !enabled;
            if (TitleNotifyText != null) TitleNotifyText.Text = enabled ? "通知：开" : "通知：关";
        }
        catch { }
    }

    // ---------------- 标题栏全局「开机自启」开关 ----------------

    /// <summary>刷新标题栏右上角「开机自启」开关状态（与偏好设置中的开关、注册表实际状态保持一致）</summary>
    public void RefreshAutoStartToggle()
    {
        try
        {
            bool on = AutoStart.IsEnabled();
            if (TitleAutoStartToggle != null) TitleAutoStartToggle.IsChecked = on;
            if (TitleAutoStartText != null) TitleAutoStartText.Text = on ? "开机自启：开" : "开机自启：关";
        }
        catch { }
    }

    private void TitleAutoStartToggle_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance;
        if (app == null) return;
        bool want = TitleAutoStartToggle.IsChecked == true;
        OnTitleAutoStartChanged(want);
    }

    private void OnTitleAutoStartChanged(bool want)
    {
        var app = App.Instance;
        if (app == null) return;
        if (!AutoStart.SetEnabled(want, out string error))
        {
            RefreshAutoStartToggle();
            app.ShowNotice("设置开机自动启动失败：" + error);
            try { app.Tray.ShowNotification("Guanlan Vigil · 开机自启设置失败", error); } catch { }
            return;
        }
        app.Store.Settings.AutoStart = want;
        app.Store.SaveSettings();
        RefreshAutoStartToggle();
        string msg = want
            ? "已开启开机自启动：登录 Windows 后Guanlan Vigil会自动在系统托盘运行；摄像头/屏幕监控的定时任务到点自动执行（若启用了应用锁，需先解锁一次以加载加密任务）。"
            : "已关闭开机自启动，并移除了当前用户的启动项。";
        app.ShowNotice(msg);
        try { app.Tray.ShowNotification("Guanlan Vigil · 开机自启", want ? "已开启开机自启动（登录 Windows 后自动在托盘运行）。" : "已关闭开机自启动。"); } catch { }
    }

    // ---------------- 应用锁覆盖层 ----------------

    public void ShowLockOverlay()
    {
        if (App.IsLiteEdition) return;
        try
        {
            LockPasswordBox.Password = "";
            LockTotpBox.Text = "";
            LockRecoveryBox.Text = "";
            LockError.Visibility = Visibility.Collapsed;
            RefreshLockUiTexts();
            LockOverlay.Visibility = Visibility.Visible;
            _ = LockPasswordBox.Focus(FocusState.Programmatic);
        }
        catch { }
    }

    public void HideLockOverlay()
    {
        try
        {
            LockOverlay.Visibility = Visibility.Collapsed;
            LockPasswordBox.Password = "";
            LockTotpBox.Text = "";
            LockRecoveryBox.Text = "";
            LockError.Visibility = Visibility.Collapsed;
        }
        catch { }
    }

    /// <summary>解锁后向用户一次性展示个人恢复密钥（旧版本应用锁升级时生成）</summary>
    public async System.Threading.Tasks.Task ShowRecoveryKeyOnceAsync(string key, bool migrated)
    {
        try { await RecoveryKeyDialog.ShowOnceAsync(RootGrid.XamlRoot, key, migrated); } catch { }
    }

    public void RefreshLockUiTexts()
    {
        if (App.IsLiteEdition) return;
        try
        {
            int minutes = SecurityService.UnlockDurationMinutes;
            var exp = SecurityService.UnlockExpiresAt;
            LockSubtitle.Text = "请输入应用密码解锁。";
            string remain = exp.HasValue && SecurityService.IsUnlocked
                ? $"当前解锁剩余约 {Math.Max(0, Math.Ceiling((exp.Value - DateTime.Now).TotalMinutes)):0} 分钟，"
                : "";
            LockHint.Text = $"{remain}解锁有效时长为 {minutes} 分钟，超时后会自动锁定界面；可在「偏好设置 → 安全与加密」中调整时长（1–1440 分钟）。忘记密码时可使用个人恢复密钥（启用时仅显示一次）、开发者恢复密钥，或开发者验证器一次性验证码解锁。";
            _ = RefreshHelloButtonAsync();
        }
        catch { }
    }

    private async Task RefreshHelloButtonAsync()
    {
        try
        {
            bool can = SecurityService.IsEnabled && SecurityService.HasHelloUnlock;
            if (can)
            {
                var avail = await Windows.Security.Credentials.UI.UserConsentVerifier.CheckAvailabilityAsync();
                can = avail == Windows.Security.Credentials.UI.UserConsentVerifierAvailability.Available;
            }
            LockHelloButton.Visibility = can ? Visibility.Visible : Visibility.Collapsed;
        }
        catch { LockHelloButton.Visibility = Visibility.Collapsed; }
    }

    private async void LockHello_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var result = await Windows.Security.Credentials.UI.UserConsentVerifier.RequestVerificationAsync("验证你的身份以解锁 Guanlan Vigil");
            if (result == Windows.Security.Credentials.UI.UserConsentVerificationResult.Verified)
            {
                if (SecurityService.UnlockWithWindowsHello(out string error)) ShowLockError("");
                else { ShowLockError(error); RefreshLockUiTexts(); }
            }
            else if (result != Windows.Security.Credentials.UI.UserConsentVerificationResult.Canceled)
            {
                ShowLockError("Windows Hello 验证未通过（" + result + "），请使用密码或其他方式解锁。");
            }
        }
        catch (Exception ex)
        {
            ShowLockError("Windows Hello 不可用：" + ex.Message + "，请使用密码解锁。");
        }
    }

    private void ShowLockError(string message)
    {
        LockError.Text = message;
        LockError.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void LockUnlock_Click(object sender, RoutedEventArgs e) => TryUnlockPasswordUi();

    private void LockPasswordBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            TryUnlockPasswordUi();
        }
    }

    private void TryUnlockPasswordUi()
    {
        var app = App.Instance;
        if (app == null) return;
        if (SecurityService.UnlockWithPassword(LockPasswordBox.Password, out string error))
        {
            ShowLockError("");
            LockPasswordBox.Password = "";
        }
        else
        {
            ShowLockError(error);
            LockPasswordBox.Password = "";
            RefreshLockUiTexts();
        }
    }

    private void LockTotp_Click(object sender, RoutedEventArgs e)
    {
        if (SecurityService.UnlockWithTotp(LockTotpBox.Text, out string error))
        {
            ShowLockError("");
            LockTotpBox.Text = "";
        }
        else
        {
            ShowLockError(error);
            LockTotpBox.Text = "";
            RefreshLockUiTexts();
        }
    }

    private void LockRecovery_Click(object sender, RoutedEventArgs e)
    {
        if (SecurityService.UnlockWithRecoveryKey(LockRecoveryBox.Text, out string error))
        {
            ShowLockError("");
            LockRecoveryBox.Text = "";
        }
        else
        {
            ShowLockError(error);
            LockRecoveryBox.Text = "";
            RefreshLockUiTexts();
        }
    }

    private double GetWindowScale()
    {
        try
        {
            IntPtr hwnd = WindowNative.GetWindowHandle(this);
            uint dpi = NativeMethods.GetDpiForWindow(hwnd);
            if (dpi > 0) return dpi / 96.0;
        }
        catch { }
        return 1.0;
    }

    public void ShowWindow(bool activate)
    {
        if (!IsShown)
        {
            AppWindow.Show();
            IsShown = true;
        }
        if (activate) Activate();
    }

    public void HideWindow()
    {
        if (!IsShown) return;
        AppWindow.Hide();
        IsShown = false;
    }

    public void CloseForExit()
    {
        _allowClose = true;
        try { Close(); } catch { }
    }

    private void TitleTopMostToggle_Click(object sender, RoutedEventArgs e)
    {
        bool on = TitleTopMostToggle.IsChecked == true;
        ApplyMainTopMost(on, save: true);
    }

    public void ApplyMainTopMost(bool on, bool save)
    {
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter op) op.IsAlwaysOnTop = on;
        }
        catch { }
        try
        {
            TitleTopMostToggle.IsChecked = on;
            TitleTopMostText.Text = on ? "置顶：开" : "置顶：关";
        }
        catch { }
        if (save)
        {
            try
            {
                var app = App.Instance;
                if (app != null)
                {
                    app.Store.Settings.MainTopMost = on;
                    app.Store.SaveSettings();
                }
            }
            catch { }
        }
    }
    public void NavigateTo(string tag)
    {
        if (App.IsLiteEdition && tag == "camera") tag = "screen";
        var item = tag switch
        {
            "camera" => NavCamera,
            "content" => NavContent,
            "live" => NavLive,
            "alarms" => NavAlarms,
            "history" => NavHistory,
            "settings" => NavSettings,
            "help" => NavHelp,
            "changelog" => NavChangelog,
            "about" => NavAbout,
            _ => NavScreen
        };
        Nav.SelectedItem = item;
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose) return;
        var app = App.Instance;
        if (app == null || app.IsExiting) return;
        if (app.Store.Settings.CloseToTray)
        {
            args.Cancel = true;
            app.HideMainWindow();
            app.NotifyMinimizedToTrayOnce();
        }
        else
        {
            DispatcherQueue.TryEnqueue(() => _ = app.RequestExitAsync());
        }
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item) return;
        var tag = item.Tag as string ?? "screen";
        if (App.IsLiteEdition && (tag == "camera" || tag == "live" || tag == "alarms")) tag = "screen";
        Type pageType = tag switch
        {
            "camera" => typeof(CameraPage),
            "content" => typeof(ContentMonitorPage),
            "live" => typeof(LivePage),
            "alarms" => typeof(AlarmPage),
            "history" => typeof(HistoryPage),
            "settings" => typeof(SettingsPage),
            "help" => typeof(HelpPage),
            "changelog" => typeof(ChangelogPage),
            "about" => typeof(AboutPage),
            _ => typeof(TasksPage)
        };
        if (ContentFrame.CurrentSourcePageType != pageType)
            ContentFrame.Navigate(pageType);
    }

    private void UpdateFooter()
    {
        var app = App.Instance;
        if (app?.Engine == null || app.CameraEngine == null) return;
        var state = app.ActiveState;
        bool camera = app.ActiveKind == "camera";
        var taskName = camera ? app.CameraEngine.CurrentTask?.Name : app.Engine.CurrentTask?.Name;
        int camCount = camera ? app.CameraEngine.RunningCount : 0;
        if (camera && camCount > 1) taskName = $"{taskName} 等 {camCount} 个任务";
        switch (state)
        {
            case EngineState.Running:
                if (ClassIslandService.ShouldPauseDetection(out string classReason))
                {
                    FooterDot.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 251, 191, 36));
                    FooterStatus.Text = "上课中 · 暂停检测";
                    FooterTask.Text = (taskName ?? "") + (string.IsNullOrEmpty(classReason) ? "" : " · " + classReason + " · 下课后自动恢复");
                    break;
                }
                FooterDot.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 74, 222, 128));
                FooterStatus.Text = camera ? "摄像头监控中" : "屏幕监控中";
                FooterTask.Text = taskName ?? "";
                break;
            case EngineState.Paused:
                FooterDot.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 251, 191, 36));
                FooterStatus.Text = camera ? "摄像头已暂停" : "屏幕已暂停";
                FooterTask.Text = taskName ?? "";
                break;
            default:
                FooterDot.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 100, 116, 139));
                FooterStatus.Text = "空闲";
                FooterTask.Text = "尚未开始监控";
                break;
        }
    }
}
