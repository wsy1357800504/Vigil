using System.Diagnostics;
using System.IO;
using Guanlan.Services;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Graphics;

namespace Guanlan.UI;

/// <summary>
/// 首次启动初始设置（欢迎向导）/ 版本更新亮点页：
/// 无系统标题栏 + Mica/亚克力外壳、大圆角卡片与 Fluent 控件的现代初始设置界面（跟随应用主题）。
/// 首次使用展示完整 6 步配置向导；版本更新后首次启动仅展示本版更新亮点页，不重复完整向导。
/// </summary>
public sealed partial class WelcomeWindow : Window
{
    private static readonly string[] StepShortNames = { "欢迎", "外观", "基础偏好", "功能导览", "隐私与开源", "完成" };

    // 第 1..5 步（外观 → 完成）的页眉：图标、标题、副标题
    private static readonly (string Icon, string Title, string Subtitle)[] BodyHeaders =
    {
        ("", "", ""),
        ("\uE790", "外观", "选择主题与透明材质，修改会立即生效；之后可在「偏好设置 → 外观与通知」中随时修改。"),
        ("\uE713", "基础偏好", "让 Guanlan Vigil 按你的习惯在后台安静值守；所有开关都可以随时再调整。"),
        ("\uE8A9", "功能导览", "快速了解各个分区与两种预警模式；开始使用后可在「使用说明」查看完整手册。"),
        ("\uE72E", "隐私与开源", "本地处理、数据自持；Guanlan Vigil 以 GPL-3.0 开源，欢迎查看源码与文档。"),
        ("\uE73E", "完成", "配置已保存。下面是一些快速开始入口，也可以直接完成并进入主界面。")
    };

    private readonly bool _updateMode;
    private readonly FrameworkElement?[] _bodyPanels;
    private int _step;
    private bool _loading;
    private bool _seenMarked;
    private bool _isLight = true;
    private bool _micaActive;

    public WelcomeWindow(bool updateMode)
    {
        _updateMode = updateMode;
        InitializeComponent();
        _bodyPanels = new FrameworkElement?[] { null, StepAppearance, StepPrefs, StepTour, StepPrivacy, StepFinish };

        _isLight = App.Instance?.IsLightTheme ?? false;
        Title = updateMode ? "Guanlan Vigil 更新亮点" : "Guanlan Vigil 初始设置";
        TitleBarText.Text = updateMode ? "Guanlan Vigil 更新亮点" : "Guanlan Vigil 初始设置";

        // 外壳：应用主题与系统一致时使用 Mica / 亚克力，主题与系统不一致或系统不支持时使用主题纯色背景（避免浅色云母配深色内容）
        try
        {
            Root.RequestedTheme = _isLight ? ElementTheme.Light : ElementTheme.Dark;
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(TitleDragRegion);
        }
        catch { }
        ApplyShellBackdrop();
        ApplyTitleBarColors();
        try
        {
            // AppWindow.Resize 使用物理像素：按系统 DPI 缩放，确保窗口在各缩放比例下保持约 840×556 逻辑尺寸（更紧凑的小窗口）
            double scale = 1.0;
            try
            {
                IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                uint dpi = Native.NativeMethods.GetDpiForWindow(hwnd);
                if (dpi > 0) scale = dpi / 96.0;
            }
            catch { scale = 1.0; }
            AppWindow.Resize(new SizeInt32((int)Math.Round(840 * scale), (int)Math.Round(556 * scale)));
            CenterOnScreen();
            if (AppWindow.Presenter is OverlappedPresenter op)
            {
                op.IsResizable = false;
                op.IsMaximizable = false;
                op.IsMinimizable = true;
            }
        }
        catch { }

        try
        {
            string icon = System.IO.Path.Combine(AppPaths.AssetsDir, "guanlan_256.png");
            if (File.Exists(icon))
            {
                TitleBarIcon.Source = new BitmapImage(new Uri(icon)) { DecodePixelWidth = 32 };
            }
        }
        catch { }

        InitStaticContent();
        LoadSettingsToUi();

        Closed += (_, _) =>
        {
            if (_seenMarked) return;
            try
            {
                var s = App.Instance?.Store?.Settings;
                if (s == null) return;
                if (!_updateMode) s.OnboardingCompleted = true;
                s.LastWelcomeVersion = App.VersionLabel;
                App.Instance!.Store.SaveSettings();
            }
            catch { }
        };

        if (_updateMode) ShowUpdateMode();
        else Go(0);
    }

    private void ApplyShellBackdrop()
    {
        try
        {
            bool sameAsSystem = _isLight == App.SystemPrefersLight();
            if (sameAsSystem && MicaController.IsSupported())
            {
                if (SystemBackdrop is not MicaBackdrop) SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
                _micaActive = true;
            }
            else if (sameAsSystem && DesktopAcrylicController.IsSupported())
            {
                if (SystemBackdrop is not DesktopAcrylicBackdrop) SystemBackdrop = new DesktopAcrylicBackdrop();
                _micaActive = true;
            }
            else
            {
                SystemBackdrop = null;
                _micaActive = false;
            }
        }
        catch
        {
            _micaActive = false;
            try { SystemBackdrop = null; } catch { }
        }
        try
        {
            if (_micaActive)
            {
                Root.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }
            else
            {
                // 非透明外壳：使用柔和的深蓝灰渐变（不偏纯黑），浅色为柔和蓝白渐变
                var grad = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1) };
                if (_isLight)
                {
                    grad.GradientStops.Add(new GradientStop { Color = C(0xFFFAFCFE), Offset = 0 });
                    grad.GradientStops.Add(new GradientStop { Color = C(0xFFEDF3F9), Offset = 1 });
                }
                else
                {
                    grad.GradientStops.Add(new GradientStop { Color = C(0xFF2A3849), Offset = 0 });
                    grad.GradientStops.Add(new GradientStop { Color = C(0xFF1E2938), Offset = 1 });
                }
                Root.Background = grad;
            }
        }
        catch { }
    }

    private void ApplyTitleBarColors()
    {
        try
        {
            var tb = AppWindow.TitleBar;
            tb.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            if (_isLight)
            {
                tb.ButtonForegroundColor = Windows.UI.Color.FromArgb(255, 0x1A, 0x1A, 0x1A);
                tb.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(150, 0x1A, 0x1A, 0x1A);
                tb.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(18, 0, 0, 0);
                tb.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(30, 0, 0, 0);
            }
            else
            {
                tb.ButtonForegroundColor = Microsoft.UI.Colors.White;
                tb.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(150, 255, 255, 255);
                tb.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(22, 255, 255, 255);
                tb.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(34, 255, 255, 255);
            }
        }
        catch { }
    }

    private void CenterOnScreen()
    {
        try
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var wa = area.WorkArea;
            var size = AppWindow.Size;
            int x = wa.X + Math.Max(0, (wa.Width - size.Width) / 2);
            int y = wa.Y + Math.Max(0, (wa.Height - size.Height) / 2);
            AppWindow.Move(new PointInt32(x, y));
        }
        catch { }
    }

    private static Windows.UI.Color C(uint argb) => Windows.UI.Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    /// <summary>欢迎窗口专用调色板（显式跟随本窗口的深色/浅色，不依赖应用级资源字典的解析时机）：默认深色，主动切换浅色时同步更新</summary>
    private Brush PB(string role)
    {
        bool l = _isLight;
        return role switch
        {
            "PageBg" => new SolidColorBrush(l ? C(0xFFF8FAFD) : C(0xFF1E2938)),
            "CardBg" => new SolidColorBrush(l ? C(0xE6FFFFFF) : C(0x16FFFFFF)),
            "CardStroke" => new SolidColorBrush(l ? C(0x240F172A) : C(0x2EFFFFFF)),
            "SubtleFill" => new SolidColorBrush(l ? C(0x0D0F172A) : C(0x16FFFFFF)),
            "Divider" => new SolidColorBrush(l ? C(0x260F172A) : C(0x3AFFFFFF)),
            "TextTitle" => new SolidColorBrush(l ? C(0xFF0F172A) : C(0xFFF1F5F9)),
            "TextBody" => new SolidColorBrush(l ? C(0xFF1E293B) : C(0xFFE2E8F0)),
            "Muted" => new SolidColorBrush(l ? C(0xFF64748B) : C(0xFF94A3B8)),
            "Accent" => new SolidColorBrush(l ? C(0xFF0284C7) : C(0xFF38BDF8)),
            "AccentSoft" => new SolidColorBrush(l ? C(0xFF0369A1) : C(0xFF7DD3FC)),
            "BadgeAccentBg" => new SolidColorBrush(l ? C(0x1A0284C7) : C(0x1F38BDF8)),
            _ => new SolidColorBrush(l ? C(0xFF1E293B) : C(0xFFE2E8F0))
        };
    }

    private void InitStaticContent()
    {
        HelloLine.Text = "欢迎使用 Guanlan Vigil";
        WelcomeSubText.Text = "离线 AI 屏幕 / 摄像头 / 海康实时检测智能监控 —— 本地处理、不上传。"
            + (App.IsLiteEdition ? "\n当前为便携精简版：包含屏幕监控、事件历史与证据包导出。" : "")
            + "\n本版亮点：Guanlan Vigil 正式公开发行（dv1.2.0）· 二级窗口主题统一 · 独立「更新日志」页（历史工程版标注）· 紧凑初始设置与手写体问候 · 关于页开源信息。"
            + "\n接下来约 1 分钟完成外观、基础偏好与功能导览配置，之后可在「偏好设置」中随时修改。";

        BuildTourCards();
        LicenseText.Text = ProjectInfo.LicenseSummary;
        RepoNoteText.Text = ProjectInfo.RepoNote;
        RepoUrlText.Text = $"仓库：{ProjectInfo.RepoUrl}\n文档：{ProjectInfo.DocsUrl}\nReleases：{ProjectInfo.ReleasesUrl}  ·  Issues：{ProjectInfo.IssuesUrl}";
        DataDirText.Text = $"数据保存位置：{AppPaths.DataDir}（删除程序目录即可移除全部本地数据）";
        QuickLiveBtn.Visibility = App.IsLiteEdition ? Visibility.Collapsed : Visibility.Visible;

        UpdateIntroText.Text = $"欢迎回来！Guanlan Vigil 已更新到 {App.VersionLabel}。以下是本次版本的新增与改进亮点，不再重复首次配置向导；主界面与所有历史数据、任务配置保持不变。";
        UpdateHighlightsPanel.Children.Clear();
        var cardBg = PB("CardBg");
        var cardStroke = PB("CardStroke");
        var badgeBg = PB("BadgeAccentBg");
        var accent = PB("Accent");
        var body = PB("TextBody");
        int idx = 1;
        foreach (var h in ProjectInfo.CurrentHighlights)
        {
            var card = new Border
            {
                Background = cardBg, BorderBrush = cardStroke, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 7, 12, 7)
            };
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var badge = new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(11), VerticalAlignment = VerticalAlignment.Top, Background = badgeBg,
                Child = new TextBlock { Text = idx.ToString(), FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = accent, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            var tb = new TextBlock { Text = h, FontSize = 11.5, Foreground = body, TextWrapping = TextWrapping.Wrap, LineHeight = 17, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(tb, 1);
            row.Children.Add(badge);
            row.Children.Add(tb);
            card.Child = row;
            UpdateHighlightsPanel.Children.Add(card);
            idx++;
        }
    }

    private void BuildTourCards()
    {
        TourGrid.Children.Clear();
        TourGrid.RowDefinitions.Clear();
        TourGrid.ColumnDefinitions.Clear();
        TourGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        TourGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var items = ProjectInfo.TourFeatures.Where(f => !(App.IsLiteEdition && f.FullOnly)).ToList();
        int rows = (items.Count + 1) / 2;
        for (int r = 0; r < rows; r++) TourGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var accent = PB("Accent");
        var titleBrush = PB("TextTitle");
        var muted = PB("Muted");
        for (int i = 0; i < items.Count; i++)
        {
            var f = items[i];
            var card = new Border
            {
                Background = PB("CardBg"),
                BorderBrush = PB("CardStroke"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(11, 6, 11, 6)
            };
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var iconTile = new Border
            {
                Width = 30, Height = 30, CornerRadius = new CornerRadius(7), VerticalAlignment = VerticalAlignment.Top,
                Background = PB("BadgeAccentBg"),
                Child = new FontIcon { Glyph = f.Icon, FontSize = 14, Foreground = accent }
            };
            var texts = new StackPanel { Spacing = 2 };
            texts.Children.Add(new TextBlock { Text = f.Title, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = titleBrush });
            texts.Children.Add(new TextBlock { Text = f.Desc, FontSize = 10.5, Foreground = muted, TextWrapping = TextWrapping.Wrap, LineHeight = 15 });
            Grid.SetColumn(texts, 1);
            row.Children.Add(iconTile);
            row.Children.Add(texts);
            card.Child = row;
            Grid.SetRow(card, i / 2);
            Grid.SetColumn(card, i % 2);
            TourGrid.Children.Add(card);
        }
    }

    private void RefreshThemeDependentUi()
    {
        _isLight = App.Instance?.IsLightTheme ?? false;
        try { Root.RequestedTheme = _isLight ? ElementTheme.Light : ElementTheme.Dark; } catch { }
        ApplyShellBackdrop();
        ApplyTitleBarColors();
        InitStaticContent();
        if (_updateMode) ShowUpdateMode();
        else
        {
            UpdateHeaderAndFooter();
            BuildWelcomeStepBars();
        }
        UpdateThemeHint();
    }

    private void LoadSettingsToUi()
    {
        _loading = true;
        try
        {
            var app = App.Instance;
            var s = app.Store.Settings;
            bool lightMode = string.Equals((s.ThemeMode ?? "Dark").Trim(), "Light", StringComparison.OrdinalIgnoreCase);
            ThemeLightBtn.IsChecked = lightMode;
            ThemeDarkBtn.IsChecked = !lightMode;
            AcrylicSwitch.IsOn = s.AcrylicEnabled;
            AutoStartSwitch.IsOn = AutoStart.IsEnabled();
            CloseToTraySwitch.IsOn = s.CloseToTray;
            NotifySwitch.IsOn = !s.NotificationsDisabled;
            FloatingSwitch.IsOn = s.ShowFloatingOnStart;
        }
        finally { _loading = false; }
        UpdateThemeHint();
    }

    private void UpdateThemeHint()
    {
        try
        {
            var s = App.Instance.Store.Settings;
            string theme = string.Equals((s.ThemeMode ?? "Dark").Trim(), "Light", StringComparison.OrdinalIgnoreCase) ? "浅色" : "深色（默认）";
            ThemeHint.Text = $"当前外观：主题 {theme} · 亚克力透明背景 {(s.AcrylicEnabled ? "开启" : "关闭")}";
        }
        catch { }
    }

    // ---------------- 欢迎页右侧步骤条 ----------------

    private void BuildWelcomeStepBars()
    {
        WelcomeStepBars.Children.Clear();
        var accent = PB("Accent");
        var cardBg = PB("CardBg");
        var cardStroke = PB("CardStroke");
        var titleBrush = PB("TextTitle");
        var muted = PB("Muted");
        var accentContrast = new SolidColorBrush(_isLight ? Microsoft.UI.Colors.White : Windows.UI.Color.FromArgb(255, 0x08, 0x16, 0x2A));
        for (int i = 0; i < StepShortNames.Length; i++)
        {
            bool active = i == 0;
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var dot = new Ellipse { Width = 5, Height = 5, Fill = active ? accentContrast : cardStroke, VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { Text = StepShortNames[i], FontSize = 12, FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal, Foreground = active ? accentContrast : titleBrush, VerticalAlignment = VerticalAlignment.Center };
            var num = new TextBlock { Text = (i + 1).ToString("00"), FontSize = 10.5, Foreground = active ? accentContrast : muted, VerticalAlignment = VerticalAlignment.Center, Opacity = active ? 0.85 : 0.9 };
            Grid.SetColumn(name, 1);
            Grid.SetColumn(num, 2);
            row.Children.Add(dot);
            row.Children.Add(name);
            row.Children.Add(num);
            var bar = new Border
            {
                Height = 35, CornerRadius = new CornerRadius(9), Padding = new Thickness(12, 0, 12, 0),
                Background = active ? accent : cardBg, BorderBrush = active ? accent : cardStroke, BorderThickness = new Thickness(1),
                Child = row
            };
            int target = i;
            bar.Tapped += (_, _) => Go(target);
            WelcomeStepBars.Children.Add(bar);
        }
    }

    // ---------------- 向导流程 ----------------

    private void Go(int step)
    {
        _step = Math.Clamp(step, 0, 5);
        UpdatePanel.Visibility = Visibility.Collapsed;
        if (_step == 0)
        {
            StepWelcome.Visibility = Visibility.Visible;
            StepBody.Visibility = Visibility.Collapsed;
            BuildWelcomeStepBars();
        }
        else
        {
            StepWelcome.Visibility = Visibility.Collapsed;
            StepBody.Visibility = Visibility.Visible;
            for (int i = 1; i <= 5; i++)
            {
                if (_bodyPanels[i] != null) _bodyPanels[i]!.Visibility = i == _step ? Visibility.Visible : Visibility.Collapsed;
            }
            var h = BodyHeaders[_step];
            HeaderIcon.Glyph = h.Icon;
            HeaderTitle.Text = h.Title;
            HeaderSubtitle.Text = h.Subtitle;
            if (_step == 5) UpdateFinishSummary();
        }
        UpdateHeaderAndFooter();
    }

    private void ShowUpdateMode()
    {
        StepWelcome.Visibility = Visibility.Collapsed;
        StepBody.Visibility = Visibility.Visible;
        foreach (var p in _bodyPanels) { if (p != null) p.Visibility = Visibility.Collapsed; }
        UpdatePanel.Visibility = Visibility.Visible;
        HeaderIcon.Glyph = "\uE735";
        HeaderTitle.Text = $"{App.VersionLabel} 更新亮点";
        HeaderSubtitle.Text = "欢迎回来！每次版本更新后首次启动只展示本版亮点，不重复首次设置向导。";
        UpdateHeaderAndFooter();
    }

    private void UpdateHeaderAndFooter()
    {
        FooterLeftHost.Children.Clear();
        var muted = PB("Muted");
        var subtle = PB("SubtleFill");
        var accent = PB("Accent");

        if (_updateMode)
        {
            var link = MakeFooterLink("开源许可 · GPL-3.0  ↗", () => OpenUrl(ProjectInfo.DocsUrl));
            FooterLeftHost.Children.Add(link);
            SkipBtn.Visibility = Visibility.Collapsed;
            BackBtn.Visibility = Visibility.Collapsed;
            NextBtn.Content = "开始使用";
            return;
        }

        if (_step == 0)
        {
            // 参考现代初始设置：左下角提供隐私政策与开源许可入口
            FooterLeftHost.Children.Add(MakeFooterLink("隐私政策与开源许可  ↗", () => Go(4)));
            SkipBtn.Visibility = Visibility.Visible;
            SkipBtn.Content = "跳过";
            BackBtn.Visibility = Visibility.Collapsed;
            NextBtn.Content = "开始";
            return;
        }

        // 步骤 N / 6 + 细进度条
        var prog = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        prog.Children.Add(new TextBlock { Text = $"步骤 {_step + 1} / 6", FontSize = 12, Foreground = muted, VerticalAlignment = VerticalAlignment.Center });
        var track = new Border { Width = 60, Height = 3, CornerRadius = new CornerRadius(2), Background = subtle, VerticalAlignment = VerticalAlignment.Center };
        var fill = new Border { Width = Math.Max(8, 60.0 * (_step + 1) / 6.0), Height = 3, CornerRadius = new CornerRadius(2), Background = accent, HorizontalAlignment = HorizontalAlignment.Left };
        track.Child = fill;
        prog.Children.Add(track);
        FooterLeftHost.Children.Add(prog);

        SkipBtn.Visibility = Visibility.Collapsed;
        BackBtn.Visibility = Visibility.Visible;
        BackBtn.IsEnabled = true;
        NextBtn.Content = _step == 5 ? "完成并开始使用" : "下一步";
    }

    private Button MakeFooterLink(string text, Action onClick)
    {
        var b = new Button
        {
            Content = text, FontSize = 11.5, Padding = new Thickness(8, 5, 8, 5), CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
            Foreground = PB("TextBody")
        };
        b.Click += (_, _) => { try { onClick(); } catch { } };
        return b;
    }

    private void UpdateFinishSummary()
    {
        try
        {
            var s = App.Instance.Store.Settings;
            string theme = string.Equals((s.ThemeMode ?? "Dark").Trim(), "Light", StringComparison.OrdinalIgnoreCase) ? "浅色" : "深色（默认）";
            FinishSummaryText.Text = $"当前配置：主题 {theme} · 亚克力 {(s.AcrylicEnabled ? "开启" : "关闭")} · 开机自启 {(AutoStart.IsEnabled() ? "开启" : "关闭")} · 关闭到托盘 {(s.CloseToTray ? "开启" : "关闭")} · 全局通知 {(s.NotificationsDisabled ? "关闭" : "开启")} · 悬浮窗 {(s.ShowFloatingOnStart ? "开启" : "关闭")}\n版本 {App.VersionLabel}（{(App.IsLiteEdition ? "便携精简版" : "完整版")}）";
        }
        catch { FinishSummaryText.Text = $"版本 {App.VersionLabel}"; }
    }

    private void MarkSeen()
    {
        if (_seenMarked) return;
        _seenMarked = true;
        try
        {
            var s = App.Instance.Store.Settings;
            if (!_updateMode) s.OnboardingCompleted = true;
            s.LastWelcomeVersion = App.VersionLabel;
            App.Instance.Store.SaveSettings();
        }
        catch { }
    }

    private void FinishAndClose(string? navigateTag = null)
    {
        MarkSeen();
        if (navigateTag != null)
        {
            try
            {
                var app = App.Instance;
                app?.ShowMainWindow();
                app?.MainWindow?.NavigateTo(navigateTag);
            }
            catch { }
        }
        try { Close(); } catch { }
    }

    // ---------------- 按钮事件 ----------------

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_updateMode) { FinishAndClose(); return; }
        if (_step >= 5) FinishAndClose();
        else Go(_step + 1);
    }

    private void Back_Click(object sender, RoutedEventArgs e) { if (_step > 0) Go(_step - 1); }
    private void Skip_Click(object sender, RoutedEventArgs e) => FinishAndClose();

    private void ThemeBtn_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not ToggleButton tb || tb.Tag is not string mode) return;
        try
        {
            var app = App.Instance;
            if (string.Equals(app.Store.Settings.ThemeMode, mode, StringComparison.OrdinalIgnoreCase)) return;
            app.Store.Settings.ThemeMode = mode;
            app.Store.SaveSettings();
            app.ApplyAppearance(reloadPage: true);
        }
        catch { }
        DispatcherQueue.TryEnqueue(RefreshThemeDependentUi);
    }

    private void AcrylicSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            var app = App.Instance;
            bool on = AcrylicSwitch.IsOn;
            if (app.Store.Settings.AcrylicEnabled == on) return;
            app.Store.Settings.AcrylicEnabled = on;
            app.Store.SaveSettings();
            app.ApplyAppearance(reloadPage: false);
        }
        catch { }
        UpdateThemeHint();
    }

    private void AutoStartSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool want = AutoStartSwitch.IsOn;
        try
        {
            if (!AutoStart.SetEnabled(want, out string error))
            {
                _loading = true;
                AutoStartSwitch.IsOn = !want;
                _loading = false;
                PrefsNoticeText.Text = "设置开机自启失败：" + error;
                PrefsNoticeText.Visibility = Visibility.Visible;
                return;
            }
            PrefsNoticeText.Visibility = Visibility.Collapsed;
            var app = App.Instance;
            app.Store.Settings.AutoStart = want;
            app.Store.SaveSettings();
        }
        catch (Exception ex)
        {
            PrefsNoticeText.Text = "设置开机自启失败：" + ex.Message;
            PrefsNoticeText.Visibility = Visibility.Visible;
        }
    }

    private void CloseToTraySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            var app = App.Instance;
            if (app.Store.Settings.CloseToTray == CloseToTraySwitch.IsOn) return;
            app.Store.Settings.CloseToTray = CloseToTraySwitch.IsOn;
            app.Store.SaveSettings();
        }
        catch { }
    }

    private void NotifySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            var app = App.Instance;
            bool enable = NotifySwitch.IsOn;
            if ((!app.Store.Settings.NotificationsDisabled) == enable) return;
            app.SetGlobalNotificationsEnabled(enable, false);
        }
        catch { }
    }

    private void FloatingSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            var app = App.Instance;
            if (app.Store.Settings.ShowFloatingOnStart == FloatingSwitch.IsOn) return;
            app.Store.Settings.ShowFloatingOnStart = FloatingSwitch.IsOn;
            app.Store.SaveSettings();
        }
        catch { }
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private void OpenRepo_Click(object sender, RoutedEventArgs e) => OpenUrl(ProjectInfo.RepoUrl);
    private void OpenDocs_Click(object sender, RoutedEventArgs e) => OpenUrl(ProjectInfo.DocsUrl);
    private void OpenReleases_Click(object sender, RoutedEventArgs e) => OpenUrl(ProjectInfo.ReleasesUrl);
    private void OpenLicense_Click(object sender, RoutedEventArgs e) => OpenUrl(ProjectInfo.LicenseUrl);

    private void TourHelp_Click(object sender, RoutedEventArgs e) => FinishAndClose("help");
    private void QuickScreen_Click(object sender, RoutedEventArgs e) => FinishAndClose("screen");
    private void QuickLive_Click(object sender, RoutedEventArgs e) => FinishAndClose(App.IsLiteEdition ? "screen" : "live");
}
