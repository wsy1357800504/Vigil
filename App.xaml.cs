using System.IO;
using Guanlan.Core;
using Guanlan.Models;
using Guanlan.Native;
using Guanlan.Services;
using Guanlan.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Guanlan;

public partial class App : Application
{
    public static App Instance { get; private set; } = null!;
    public const string BrandName = "Guanlan Vigil";
    public const string VersionLabel = "dv1.2.3-insider1.0";
    public const string DeveloperName = "Vigil Dev Team";
    public const string Tagline = "屏幕与摄像头智能监控";


    public MainWindow MainWindow { get; private set; } = null!;
    public FloatingWindow Floating { get; private set; } = null!;
    public TrayIcon Tray { get; private set; } = null!;
    /// <summary>屏幕监控引擎</summary>
    public MonitorEngine Engine { get; private set; } = null!;
    /// <summary>摄像头监控引擎（与屏幕监控相互独立，同时只运行一个）</summary>
    public CameraEngine CameraEngine { get; private set; } = null!;
    /// <summary>实时检测引擎（海康 RTSP 多任务并行，独立于屏幕/摄像头任务，可与两者同时运行）</summary>
    public LiveEngine LiveEngine { get; private set; } = null!;
    /// <summary>教室监控·内容检测引擎（与屏幕监控互斥；可与摄像头检测、实时检测同时运行）</summary>
    public ContentEngine ContentEngine { get; private set; } = null!;
    public bool ExitGuardBusy { get; private set; }
    public Store Store => Store.Current;
    public DispatcherQueue UI => MainWindow.DispatcherQueue;

    public bool HotkeyStopOk { get; private set; } = true;
    public bool HotkeyPauseOk { get; private set; } = true;
    public bool HotkeyResumeOk { get; private set; } = true;
    public string HotkeyStatusText { get; private set; } = "";
    public string LastNotice { get; private set; } = "";
    public string PendingHistoryFilter { get; set; } = "";
    public string PendingCameraHistoryFilter { get; set; } = "";
    public string PendingLiveHistoryFilter { get; set; } = "";
    public string PendingHistoryKind { get; set; } = "";
    public string PendingContentHistoryFilter { get; set; } = "";

    public event Action? EngineStateUiChanged;
    public event Action? NoticeChanged;
    public event Action? SettingsUiChanged;

    private Mutex? _instanceMutex;
    private bool _exiting;
    private bool _mainShown;
    private bool _floatingShown;
    private bool _trayHintShown;
    private bool _capFloatWasShown;
    private bool _capMainWasShown;
    private string _lastStartedTaskKey = "";

    private List<CameraDeviceInfo>? _cameraDeviceCache;
    private Task<List<CameraDeviceInfo>>? _cameraProbeTask;
    private bool _vaultReloadNeeded;
    private Microsoft.UI.Xaml.DispatcherTimer? _lockTimer;

    public App()
    {
        Instance = this;
        // 限制 OpenCV 并行线程数：AI 推理 / 图像处理不再占满全部 CPU 核心，给实时预览渲染与 RTSP 读帧留出余量，避免界面卡顿与掉帧
        try { OpenCvSharp.Cv2.SetNumThreads(Math.Clamp(Environment.ProcessorCount / 2, 2, 4)); } catch { }
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            ShowNotice("发生未处理异常：" + e.Exception?.Message);
            e.Handled = true;
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // 卸载程序验证模式：Guanlan.exe --verify-exit-guard（不创建主窗口、不占用单实例互斥体）
        try
        {
            if (Environment.GetCommandLineArgs().Any(a => a.Equals("--verify-exit-guard", StringComparison.OrdinalIgnoreCase)))
            {
                SecurityService.Initialize();
                string flag = Path.Combine(AppPaths.DataDir, "exit_guard.flag");
                string v = File.Exists(flag) ? File.ReadAllText(flag).Trim() : "0";
                if (v != "1" || !SecurityService.IsEnabled) { Environment.Exit(0); return; }
                var gw = new ExitGuardWindow("卸载 / 退出验证");
                gw.Activate();
                return;
            }
        }
        catch { Environment.Exit(1); return; }

        _instanceMutex = new Mutex(true, @"Local\Guanlan_SingleInstance_7F3A", out bool createdNew);
        if (!createdNew)
        {
            TrayIcon.NotifyExistingInstance();
            try { _instanceMutex.Dispose(); } catch { }
            _instanceMutex = null;
            Application.Current.Exit();
            return;
        }

        if (!IsLiteEdition)
        {
            SecurityService.Initialize();
            Store.Current.Load();
            _vaultReloadNeeded = SecurityService.IsEnabled && !SecurityService.IsUnlocked;
            SecurityService.Unlocked += OnVaultUnlocked;
            SecurityService.Locked += OnVaultLocked;
            SecurityService.AuthFailed += method => UIEnqueue(() =>
            {
                if (Tray == null || !Tray.IsIconVisible) return;
                if (SecurityService.PrivacyModeWhenLocked && !SecurityService.IsUnlocked) return;
                Tray.ShowNotification("Guanlan Vigil · 安全提醒", $"解锁失败（{method}）。如非本人操作，请注意电脑安全；失败记录已写入 数据\\security_alerts.log。");
            });
            SecurityService.StateChanged += () => UIEnqueue(() => { SettingsUiChanged?.Invoke(); MainWindow?.RefreshLockUiTexts(); });
        }
        else
        {
            Store.Current.Load();
        }
        try
        {
            HolidayService.Load();
            ScheduleHoliday.DayAllowed = (dt, days, holidayRun) => HolidayService.IsScheduleDayAllowed(days, dt.DayOfWeek, dt, holidayRun);
        }
        catch { }
        string modelPath = Path.Combine(AppPaths.ModelsDir, "person_detection_mediapipe.onnx");
        string anchorsPath = Path.Combine(AppPaths.ModelsDir, "anchors.txt");

        Engine = new MonitorEngine(Store.Current, modelPath, anchorsPath);
        CameraEngine = new CameraEngine(Store.Current, modelPath, anchorsPath);
        LiveEngine = new LiveEngine(Store.Current, modelPath, anchorsPath);
        LiveEngine.StateChanged += () => UIEnqueue(() => { SettingsUiChanged?.Invoke(); EngineStateUiChanged?.Invoke(); });
        LiveEngine.ErrorOccurred += msg => UIEnqueue(() => ShowNotice("⚠ " + msg));
        LiveEngine.Triggered += OnLiveTriggered;
        ContentEngine = new ContentEngine(Store.Current);
        ContentEngine.Triggered += OnContentTriggered;
        ContentEngine.ErrorOccurred += msg => UIEnqueue(() => ShowNotice("⚠ " + msg));
        if (!IsLiteEdition)
        {
            ContentEngine.StateChanged += () => UIEnqueue(() =>
            {
                if (ContentEngine.RunningCount > 0 && Engine.State != EngineState.Stopped) { try { Engine.Stop(); } catch { } }
                EngineStateUiChanged?.Invoke();
            });
        }

        Engine.StateChanged += () => UIEnqueue(() => HandleEngineStateUi("screen"));
        Engine.PreviewUpdated += f => Floating?.EnqueuePreview(f, "screen");
        Engine.Triggered += OnEngineTriggered;
        Engine.ErrorOccurred += msg => UIEnqueue(() => ShowNotice("⚠ " + msg));
        Engine.HideWindowsForCaptureAsync = HideForCaptureAsync;
        Engine.RestoreWindowsAfterCaptureAsync = RestoreAfterCaptureAsync;
        if (!IsLiteEdition)
        {
            CameraEngine.StateChanged += () => UIEnqueue(() => HandleEngineStateUi("camera"));
            CameraEngine.PreviewUpdated += f => Floating?.EnqueuePreview(f, "camera");
            CameraEngine.Triggered += OnCameraTriggered;
            CameraEngine.ErrorOccurred += msg => UIEnqueue(() => ShowNotice((msg.StartsWith("摄像头已重新连接") ? "✓ " : "⚠ ") + msg));
            // 摄像头检测可与屏幕监控、内容检测、实时检测同时运行（不再互斥）
        }

        SetupTray();
        TrayIcon.GlobalNotificationsEnabled = !Store.Current.Settings.NotificationsDisabled;
        if (!IsLiteEdition && SecurityService.IsEnabled && !SecurityService.IsUnlocked && SecurityService.PrivacyModeWhenLocked) Tray.SetVisible(false);

        MainWindow = new MainWindow();
        Floating = new FloatingWindow();
        ApplyHotkeys();
        Store.Current.SettingsChanged += () => UIEnqueue(() => SettingsUiChanged?.Invoke());
        if (!IsLiteEdition && SecurityService.IsEnabled && !SecurityService.IsUnlocked) MainWindow.ShowLockOverlay();

        var cmdArgs = Environment.GetCommandLineArgs();
        bool minimized = cmdArgs.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase)) || Store.Current.Settings.StartMinimized;
        if (!minimized)
        {
            // 需要显示初始设置 / 更新亮点时先不显示主窗口，只显示向导窗口；向导完成、跳过或关闭后再显示主窗口
            bool pendingWelcome = !_vaultReloadNeeded && ShouldShowWelcome(out _);
            if (!pendingWelcome) MainWindow.ShowWindow(true);
            if (!_vaultReloadNeeded && pendingWelcome) MaybeShowWelcome();
        }

        if (!IsLiteEdition)
        {
            _lockTimer = new Microsoft.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _lockTimer.Tick += (_, _) =>
            {
                if (SecurityService.IsEnabled && SecurityService.IsUnlocked) SecurityService.CheckAutoLock();
            };
            _lockTimer.Start();
        }

        Engine.StartLoop();
        if (!IsLiteEdition)
        {
            CameraEngine.StartLoop();
            LiveEngine.StartLoop();
            ContentEngine.StartLoop();
        }
        // 后台智能获取法定节假日（不阻塞界面；失败时使用缓存/内置表）
        Task.Run(async () =>
        {
            try
            {
                var r = await HolidayService.RefreshAsync().ConfigureAwait(false);
                UIEnqueue(() => SettingsUiChanged?.Invoke());
            }
            catch { }
        });
        if (!_vaultReloadNeeded)
        {
            Task.Run(() =>
            {
                try { Store.Current.RunCleanup(); } catch { }
            });
        }
    }

    // ---------------- 应用锁（安全与加密） ----------------

    private void OnVaultUnlocked()
    {
        if (IsLiteEdition) return;
        UIEnqueue(() =>
        {
            try { Tray?.SetVisible(true); } catch { }
            if (_vaultReloadNeeded)
            {
                _vaultReloadNeeded = false;
                Store.Current.Load();
                Store.Current.NotifyReloaded();
                try { ApplyHotkeys(); } catch { }
            }
            MainWindow?.HideLockOverlay();
            UpdateActiveUi();
            SettingsUiChanged?.Invoke();
            EngineStateUiChanged?.Invoke();
            string warning = SecurityService.ConsumeUnlockWarning();
            if (!string.IsNullOrEmpty(warning))
            {
                try { Tray?.ShowNotification("Guanlan Vigil · 解锁成功", warning); } catch { }
            }
            string migratedKey = SecurityService.ConsumeMigratedRecoveryKey();
            if (!string.IsNullOrEmpty(migratedKey))
            {
                try { _ = MainWindow?.ShowRecoveryKeyOnceAsync(migratedKey, true); } catch { }
            }
            MaybeShowWelcome();
        });
    }

    private void OnVaultLocked()
    {
        if (IsLiteEdition) return;
        UIEnqueue(() =>
        {
            if (_floatingShown) HideFloating();
            try { SecureFiles.CleanupTempFiles(); } catch { }
            try
            {
                if (SecurityService.PrivacyModeWhenLocked) Tray?.SetVisible(false);
            }
            catch { }
            MainWindow?.ShowLockOverlay();
            SettingsUiChanged?.Invoke();
            EngineStateUiChanged?.Invoke();
        });
    }

    // ---------------- 外观（主题 / 亚克力）与全局通知 ----------------

    public bool IsLightTheme { get; private set; } = true;

    public ElementTheme PreferredTheme
    {
        get
        {
            // 默认深色主题；只有用户主动切换为浅色时才使用浅色
            string mode = Store.Current.Settings.ThemeMode;
            if (string.Equals(mode, "Light", StringComparison.OrdinalIgnoreCase)) return ElementTheme.Light;
            return ElementTheme.Dark;
        }
    }

    /// <summary>读取系统「应用使用浅色主题」偏好（用于跟随系统时初始化代码侧调色板）</summary>
    public static bool SystemPrefersLight()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int v) return v != 0;
        }
        catch { }
        return false;
    }

    public void ApplyThemeFlags(bool light)
    {
        IsLightTheme = light;
        Ui.SetLight(light);
        TrayIcon.GlobalNotificationsEnabled = !Store.Current.Settings.NotificationsDisabled;
    }

    /// <summary>应用主题（浅色/深色/跟随系统）与亚克力背景到主窗口和悬浮窗；reloadPage=true 时重建当前页面使代码侧颜色同步</summary>
    public void ApplyAppearance(bool reloadPage = false)
    {
        if (MainWindow != null)
        {
            try { MainWindow.ApplyAppearance(); } catch { }
            try { Floating?.ApplyAppearance(); } catch { }
            if (reloadPage) UIEnqueue(() => MainWindow?.ReloadCurrentPage());
        }
        TrayIcon.GlobalNotificationsEnabled = !Store.Current.Settings.NotificationsDisabled;
        try { SettingsUiChanged?.Invoke(); } catch { }
        try { EngineStateUiChanged?.Invoke(); } catch { }
    }

    /// <summary>根元素实际主题变化（跟随系统时系统切换深浅色）</summary>
    public void OnRootThemeChanged()
    {
        if (MainWindow == null) return;
        bool light = MainWindow.IsRootLight;
        if (light == IsLightTheme) return;
        ApplyThemeFlags(light);
        try { MainWindow.ApplyAppearance(); } catch { }
        try { Floating?.ApplyAppearance(); } catch { }
        UIEnqueue(() => MainWindow?.ReloadCurrentPage());
        try { SettingsUiChanged?.Invoke(); } catch { }
        try { EngineStateUiChanged?.Invoke(); } catch { }
    }

    /// <summary>全局托盘通知开关：关闭后不再弹出任何托盘通知气泡（开机自启、触发提醒、安全提醒、解锁提醒等）；任务提示音不受影响</summary>
    public void SetGlobalNotificationsEnabled(bool enabled, bool showNotice = false)
    {
        Store.Current.Settings.NotificationsDisabled = !enabled;
        try { Store.Current.SaveSettings(); } catch { }
        TrayIcon.GlobalNotificationsEnabled = enabled;
        if (showNotice)
        {
            ShowNotice(enabled
                ? "已开启全局通知：开机自启、触发提醒、安全提醒等会正常弹出托盘通知气泡。"
                : "已关闭全局通知：不再弹出任何托盘通知气泡（包括开机自启提示、触发提醒、安全提醒等）；监控、截图录像与任务提示音不受影响。可在主窗口右上角或偏好设置中重新开启。");
            try { if (enabled) Tray?.ShowNotification("Guanlan Vigil · 全局通知", "已重新开启全局通知。"); } catch { }
        }
        try { SettingsUiChanged?.Invoke(); } catch { }
    }

    /// <summary>立即锁定界面（手动或自动锁定）；正在运行的监控继续在后台加密保存</summary>
    public void LockApplicationNow()
    {
        if (IsLiteEdition || !SecurityService.IsEnabled) return;
        SecurityService.LockUi();
        ShowMainWindow();
    }

    // ---------------- 摄像头设备枚举（缓存） ----------------

    public async Task<List<CameraDeviceInfo>> GetCameraDevicesAsync(bool refresh = false)
    {
        if (refresh) _cameraDeviceCache = null;
        if (_cameraDeviceCache != null) return _cameraDeviceCache.ToList();
        try
        {
            _cameraProbeTask ??= Task.Run(() => CameraDevices.Probe(5));
            var list = await _cameraProbeTask.ConfigureAwait(true);
            _cameraDeviceCache = list;
            return list.ToList();
        }
        catch
        {
            return _cameraDeviceCache?.ToList() ?? new List<CameraDeviceInfo>();
        }
        finally
        {
            _cameraProbeTask = null;
        }
    }

    private void SetupTray()
    {
        Tray = new TrayIcon(Path.Combine(AppPaths.AssetsDir, "guanlan.ico"));
        Tray.StateProvider = () =>
        {
            var kind = ActiveKind;
            var state = ActiveState;
            bool has = kind == "camera"
                ? Store.Current.SnapshotCameraTasks().Count > 0
                : Store.Current.SnapshotTasks().Count > 0;
            return (state, _floatingShown, has);
        };
        Tray.ShowMainRequested += () => UIEnqueue(ShowMainWindow);
        Tray.ToggleFloatingRequested += () => UIEnqueue(() => { if (!SecurityService.IsUnlocked) { ShowMainWindow(); return; } ToggleFloating(); });
        Tray.StartLastRequested += () => UIEnqueue(() => { if (!SecurityService.IsUnlocked) { ShowMainWindow(); return; } if (!StartLastActive()) ShowMainWindow(); });
        Tray.PauseRequested += () => PauseActive();
        Tray.ResumeRequested += () => ResumeActive();
        Tray.StopRequested += () => StopActive();
        Tray.ExitRequested += () => UIEnqueue(() => _ = RequestExitAsync());
    }

    public void UIEnqueue(Action action)
    {
        try
        {
            if (MainWindow == null || !MainWindow.DispatcherQueue.TryEnqueue(() => action()))
                action();
        }
        catch { }
    }

    // ---------------- 活动监控（屏幕 / 摄像头 二选一） ----------------

    /// <summary>当前活动分区："screen" 或 "camera"（无任务运行时返回上次使用的分区）</summary>
    public string ActiveKind
    {
        get
        {
            if (IsLiteEdition) return "screen";
            if (ContentEngine != null && ContentEngine.RunningCount > 0 && Engine.State == EngineState.Stopped) return "content";
            if (CameraEngine != null && CameraEngine.State != EngineState.Stopped) return "camera";
            if (Engine != null && Engine.State != EngineState.Stopped) return "screen";
            if (ContentEngine != null && ContentEngine.RunningCount > 0) return "content";
            return Store?.Settings.LastMonitorKind == "camera" ? "camera" : "screen";
        }
    }

    public EngineState ActiveState => ActiveKind == "camera" ? CameraEngine.State : ActiveKind == "content" ? (ContentEngine != null && ContentEngine.RunningCount > 0 ? EngineState.Running : EngineState.Stopped) : Engine.State;
    public bool HasActiveMonitor => ActiveState != EngineState.Stopped;

    public void StartScreenTask(MonitorTask task)
    {
        // 屏幕监控与内容检测互斥（内容检测运行时停止它）；摄像头检测、实时检测可与屏幕监控同时运行
        try { if (!IsLiteEdition && ContentEngine.RunningCount > 0) ContentEngine.StopAll(); } catch { }
        Store.Settings.LastMonitorKind = "screen";
        try { Store.SaveSettings(); } catch { }
        Engine.Start(task);
    }

    public void StartCameraTask(CameraTask task)
    {
        if (IsLiteEdition) return;
        // 摄像头检测可与其他功能同时运行；同一物理摄像头同时只能被一个任务使用
        if (!CameraEngine.CanStart(task, out string reason))
        {
            ShowNotice("⚠ " + reason);
            try { Tray?.ShowNotification("Guanlan Vigil · 摄像头任务无法启动", reason); } catch { }
            return;
        }
        Store.Settings.LastMonitorKind = "camera";
        try { Store.SaveSettings(); } catch { }
        CameraEngine.Start(task);
    }

    public void StartContentTask(ContentTask task)
    {
        if (IsLiteEdition) return;
        // 内容检测只与屏幕监控互斥；可与摄像头检测、实时检测同时运行
        try { if (Engine.State != EngineState.Stopped) Engine.Stop(); } catch { }
        ContentEngine.Start(task);
    }

    public bool StartLastActive()
    {
        if (!SecurityService.IsUnlocked)
        {
            ShowMainWindow();
            return false;
        }
        if (IsLiteEdition)
        {
            if (Engine.StartLast()) return true;
            return false;
        }
        if (ActiveKind == "camera")
        {
            if (CameraEngine.StartLast()) return true;
            return Engine.StartLast();
        }
        if (Engine.StartLast()) return true;
        return CameraEngine.StartLast();
    }

    public void StopActive()
    {
        if (CameraEngine.State != EngineState.Stopped) CameraEngine.Stop();
        if (Engine.State != EngineState.Stopped) Engine.Stop();
        try { if (!IsLiteEdition && ContentEngine != null) ContentEngine.StopAll(); } catch { }
        try { if (!IsLiteEdition && LiveEngine != null) LiveEngine.StopAll(); } catch { }
    }

    public void PauseActive()
    {
        if (CameraEngine.State == EngineState.Running) CameraEngine.Pause();
        else if (Engine.State == EngineState.Running) Engine.Pause();
    }

    public void ResumeActive()
    {
        if (CameraEngine.State == EngineState.Paused) CameraEngine.Resume();
        else if (Engine.State == EngineState.Paused) Engine.Resume();
    }

    public void TogglePauseActive()
    {
        if (CameraEngine.State == EngineState.Paused) CameraEngine.Resume();
        else if (CameraEngine.State == EngineState.Running) CameraEngine.Pause();
        else if (Engine.State == EngineState.Paused) Engine.Resume();
        else if (Engine.State == EngineState.Running) Engine.Pause();
    }

    // ---------------- 热键 ----------------

    private const int DefaultKeyStop = 0x53;   // S
    private const int DefaultKeyPause = 0x50;  // P
    private const int DefaultKeyResume = 0x52; // R

    private static bool IsDefaultHotkey(HotkeyConfig? cfg, int key) =>
        cfg != null && cfg.Modifiers == (HotkeyUtil.ModControl | HotkeyUtil.ModAlt) && cfg.Key == key;

    /// <summary>默认快捷键被其他程序占用时的自动避让候选（仅当用户尚未自定义该快捷键时使用）</summary>
    private static (int Mods, int Key)[] FallbackCandidates(int defaultKey)
    {
        int ctrlAlt = HotkeyUtil.ModControl | HotkeyUtil.ModAlt;
        int ctrlShift = HotkeyUtil.ModControl | HotkeyUtil.ModShift;
        int altShift = HotkeyUtil.ModAlt | HotkeyUtil.ModShift;
        int f8 = 0x77, f9 = 0x78, f10 = 0x79, f11 = 0x7A;
        return defaultKey switch
        {
            DefaultKeyPause => new[] { (ctrlShift, 0x50), (ctrlAlt, f8), (ctrlShift, f8), (altShift, 0x50), (ctrlAlt, f9), (ctrlShift, f9) },
            DefaultKeyStop => new[] { (ctrlShift, 0x53), (ctrlAlt, f9), (ctrlShift, f9), (altShift, 0x53), (ctrlAlt, f10), (ctrlShift, f10) },
            DefaultKeyResume => new[] { (ctrlShift, 0x52), (ctrlAlt, f10), (ctrlShift, f10), (altShift, 0x52), (ctrlAlt, f11), (ctrlShift, f11) },
            _ => Array.Empty<(int, int)>()
        };
    }

    /// <summary>默认快捷键被自动避让的说明（空字符串表示没有发生避让）</summary>
    public string HotkeyAutoAdjustedNote { get; private set; } = "";

    /// <summary>
    /// 注册全部全局快捷键。autoFallbackDefaults=true 时：如果某个仍为默认预设的快捷键被其他程序占用，
    /// 会自动改用同类的空闲候选组合键并保存（并给出提示），避免一直提示默认快捷键注册失败；
    /// 用户自定义的快捷键注册失败则保留失败提示（修改时由设置页恢复原快捷键）。
    /// </summary>
    public void ApplyHotkeys(bool autoFallbackDefaults = true, bool showFallbackNotice = true)
    {
        var s = Store.Current.Settings;
        bool stop = false, pause = false, resume = false;
        void RegisterCurrent() => (stop, pause, resume) = Tray.ApplyHotkeys(s.HotkeyStop, s.HotkeyPause, s.HotkeyResume);
        RegisterCurrent();

        var notes = new List<string>();
        bool changed = false;
        if (autoFallbackDefaults)
        {
            bool SameAsOthers((int Mods, int Key) cand, params HotkeyConfig[] others) =>
                others.Any(o => o != null && o.Modifiers == cand.Mods && o.Key == cand.Key);

            bool TryFallback(HotkeyConfig? current, int defaultKey, HotkeyConfig[] others, out HotkeyConfig? replacement)
            {
                replacement = null;
                if (!IsDefaultHotkey(current, defaultKey)) return false;
                foreach (var cand in FallbackCandidates(defaultKey))
                {
                    if (SameAsOthers(cand, others)) continue;
                    var cfg = new HotkeyConfig(cand.Mods, cand.Key);
                    bool ok;
                    if (defaultKey == DefaultKeyStop) (ok, _, _) = Tray.ApplyHotkeys(cfg, s.HotkeyPause, s.HotkeyResume);
                    else if (defaultKey == DefaultKeyPause) (_, ok, _) = Tray.ApplyHotkeys(s.HotkeyStop, cfg, s.HotkeyResume);
                    else (_, _, ok) = Tray.ApplyHotkeys(s.HotkeyStop, s.HotkeyPause, cfg);
                    if (ok) { replacement = cfg; return true; }
                }
                return false;
            }

            if (!pause && TryFallback(s.HotkeyPause, DefaultKeyPause, new[] { s.HotkeyStop, s.HotkeyResume }, out var newPause) && newPause != null)
            {
                notes.Add($"暂停监控（{s.HotkeyPause.Display} → {newPause.Display}）");
                s.HotkeyPause = newPause; changed = true;
            }
            if (!stop && TryFallback(s.HotkeyStop, DefaultKeyStop, new[] { s.HotkeyPause, s.HotkeyResume }, out var newStop) && newStop != null)
            {
                notes.Add($"停止监控（{s.HotkeyStop.Display} → {newStop.Display}）");
                s.HotkeyStop = newStop; changed = true;
            }
            if (!resume && TryFallback(s.HotkeyResume, DefaultKeyResume, new[] { s.HotkeyStop, s.HotkeyPause }, out var newResume) && newResume != null)
            {
                notes.Add($"继续监控（{s.HotkeyResume.Display} → {newResume.Display}）");
                s.HotkeyResume = newResume; changed = true;
            }
            if (changed)
            {
                try { Store.SaveSettings(); } catch { }
                RegisterCurrent();
            }
        }

        HotkeyStopOk = stop; HotkeyPauseOk = pause; HotkeyResumeOk = resume;
        var fails = new List<string>();
        if (!stop) fails.Add($"停止（{s.HotkeyStop.Display}）");
        if (!pause) fails.Add($"暂停（{s.HotkeyPause.Display}）");
        if (!resume) fails.Add($"继续（{s.HotkeyResume.Display}）");
        HotkeyStatusText = fails.Count == 0 ? "" : "以下快捷键注册失败，可能已被其他程序占用：" + string.Join("、", fails);
        if (notes.Count > 0)
        {
            HotkeyAutoAdjustedNote = "默认快捷键被其他程序占用，已自动避让：" + string.Join("、", notes) + "（可在偏好设置 → 全局快捷键中修改）";
            if (showFallbackNotice) ShowNotice(HotkeyAutoAdjustedNote);
        }
        else if (autoFallbackDefaults)
        {
            HotkeyAutoAdjustedNote = "";
        }
        try { SettingsUiChanged?.Invoke(); } catch { }
    }

    // ---------------- 窗口显示 ----------------

    public void ShowMainWindow()
    {
        if (MainWindow == null) return;
        MainWindow.ShowWindow(true);
        _mainShown = true;
        MaybeShowWelcome();
    }

    // ---------------- 首次启动欢迎向导 / 版本更新亮点 ----------------

    private WelcomeWindow? _welcomeWindow;

    /// <summary>当前是否需要展示初始设置 / 更新亮点（未解锁、正在退出时不展示）</summary>
    private bool ShouldShowWelcome(out bool updateMode)
    {
        updateMode = false;
        try
        {
            if (IsExiting || MainWindow == null) return false;
            if (!IsLiteEdition && SecurityService.IsEnabled && !SecurityService.IsUnlocked) return false;
            var s = Store.Current.Settings;
            bool first = !s.OnboardingCompleted;
            bool versionChanged = !string.Equals(s.LastWelcomeVersion ?? "", VersionLabel, StringComparison.Ordinal);
            if (!first && !versionChanged) return false;
            updateMode = !first;
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// 首次启动或版本更新后展示初始设置窗口：
    /// 首次使用（OnboardingCompleted=false）展示完整配置向导；之后每个新版本首次启动只展示「更新亮点」页；
    /// forceFull=true 时强制重新打开完整配置向导（「关于」页的「重新打开欢迎页」按钮）。
    /// 展示期间隐藏主窗口，向导结束 / 跳过 / 关闭后再显示主窗口。
    /// </summary>
    public void MaybeShowWelcome(bool forceFull = false)
    {
        try
        {
            if (IsExiting || MainWindow == null) return;
            if (!IsLiteEdition && SecurityService.IsEnabled && !SecurityService.IsUnlocked) return;
            var s = Store.Current.Settings;
            bool first = !s.OnboardingCompleted;
            bool versionChanged = !string.Equals(s.LastWelcomeVersion ?? "", VersionLabel, StringComparison.Ordinal);
            if (!first && !versionChanged && !forceFull) return;
            if (_welcomeWindow != null)
            {
                try { _welcomeWindow.Activate(); } catch { }
                return;
            }
            // 任何情况下向导显示期间都隐藏主窗口（包括解锁后弹出、开机自启后从托盘打开等场景）
            if (MainWindow.IsShown)
            {
                MainWindow.HideWindow();
                _mainShown = false;
            }
            bool updateMode = !first && !forceFull;
            var win = new WelcomeWindow(updateMode);
            _welcomeWindow = win;
            win.Closed += (_, _) =>
            {
                _welcomeWindow = null;
                // 向导完成、跳过或直接关闭后，显示主窗口（若向导内已通过快速入口显示并跳转则不会重复显示）
                try
                {
                    if (IsExiting || MainWindow == null || MainWindow.IsShown) return;
                    if (!IsLiteEdition && SecurityService.IsEnabled && !SecurityService.IsUnlocked) return;
                    MainWindow.ShowWindow(true);
                    _mainShown = true;
                }
                catch { }
            };
            win.Activate();
        }
        catch (Exception ex)
        {
            try { ShowNotice("打开欢迎页失败：" + ex.Message); } catch { }
            try { if (MainWindow != null && !MainWindow.IsShown) { MainWindow.ShowWindow(true); _mainShown = true; } } catch { }
        }
    }

    public void HideMainWindow()
    {
        if (MainWindow == null) return;
        MainWindow.HideWindow();
        _mainShown = false;
    }

    public void NotifyMinimizedToTrayOnce()
    {
        if (_trayHintShown) return;
        _trayHintShown = true;
        Tray.ShowNotification(BrandName, "已最小化到系统托盘，监控仍在后台继续运行。双击托盘图标可重新打开主界面。");
    }

    public void ShowFloating()
    {
        if (Floating == null) return;
        if (!SecurityService.IsUnlocked)
        {
            ShowMainWindow();
            return;
        }
        _floatingShown = true;
        Floating.ShowWindow();
        Floating.UpdateStateUi();
    }

    public void HideFloating()
    {
        if (Floating == null) return;
        _floatingShown = false;
        Floating.HideWindow();
    }

    public void ToggleFloating()
    {
        if (_floatingShown) HideFloating(); else ShowFloating();
    }

    public bool IsFloatingShown => _floatingShown;
    public bool IsMainShown => _mainShown;

    /// <summary>任务卡片上的「监控窗」按钮：手动打开监控窗（悬浮窗）；摄像头任务可同时切换监控窗显示的任务，误关闭后可随时重新打开。</summary>
    public void ShowMonitorWindowForTask(string kind, string taskId)
    {
        if (Floating == null) return;
        if (!SecurityService.IsUnlocked)
        {
            ShowMainWindow();
            return;
        }
        if (kind == "camera" && !IsLiteEdition)
        {
            bool active = CameraEngine != null && CameraEngine.StateOf(taskId).HasValue;
            if (active) CameraEngine!.PromoteToPrimary(taskId);
            ShowFloating();
            if (!active) ShowNotice("该摄像头任务当前未在运行，已打开监控窗（显示当前监控状态）。");
            return;
        }
        bool screenActive = Engine != null && Engine.State != EngineState.Stopped && Engine.CurrentTaskId == taskId;
        ShowFloating();
        if (!screenActive) ShowNotice("该任务当前未在运行，已打开监控窗（显示当前监控状态）。");
    }

    public void ShowNotice(string message)
    {
        LastNotice = message ?? "";
        NoticeChanged?.Invoke();
    }

    // ---------------- 截屏时隐藏窗口（仅屏幕监控需要） ----------------

    private async Task HideForCaptureAsync()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (MainWindow == null || !MainWindow.DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    _capFloatWasShown = _floatingShown;
                    _capMainWasShown = _mainShown;
                    if (_capFloatWasShown) Floating.HideWindow();
                    if (_capMainWasShown) MainWindow.HideWindow();
                }
                finally { tcs.TrySetResult(); }
            }))
        {
            tcs.TrySetResult();
        }
        await tcs.Task.ConfigureAwait(false);
    }

    private async Task RestoreAfterCaptureAsync()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (MainWindow == null || !MainWindow.DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    if (_capMainWasShown) MainWindow.ShowWindow(false);
                    if (_capFloatWasShown) Floating.ShowWindow();
                }
                finally { tcs.TrySetResult(); }
            }))
        {
            tcs.TrySetResult();
        }
        await tcs.Task.ConfigureAwait(false);
    }

    // ---------------- 引擎状态与触发事件 ----------------

    private void HandleEngineStateUi(string kind)
    {
        if (kind == "screen" && Engine.State != EngineState.Stopped)
        {
            // 屏幕监控只与内容检测互斥；摄像头检测、实时检测可同时运行
            try { if (!IsLiteEdition && ContentEngine != null && ContentEngine.RunningCount > 0) ContentEngine.StopAll(); } catch { }
            if (Store.Settings.LastMonitorKind != "screen")
            {
                Store.Settings.LastMonitorKind = "screen";
                try { Store.SaveSettings(); } catch { }
            }
        }
        else if (kind == "camera" && CameraEngine.State != EngineState.Stopped)
        {
            if (Store.Settings.LastMonitorKind != "camera")
            {
                Store.Settings.LastMonitorKind = "camera";
                try { Store.SaveSettings(); } catch { }
            }
        }
        UpdateActiveUi();
    }

    private void UpdateActiveUi()
    {
        string kind = ActiveKind;
        var state = ActiveState;
        if (state != EngineState.Stopped)
        {
            string taskId, name, key;
            if (kind == "content")
            {
                var tt = ContentEngine?.RunningTasks?.FirstOrDefault();
                taskId = tt?.Id ?? ""; name = tt?.Name ?? "";
                key = $"T|{taskId}|{tt?.CheckIntervalSeconds}|{tt?.RecognitionMode}|{tt?.RecordMode}";
            }
            else if (kind == "camera")
            {
                var ct = CameraEngine.CurrentTask;
                taskId = ct?.Id ?? ""; name = ct?.Name ?? "";
                key = $"C|{taskId}|{ct?.CameraIndex}|{ct?.CameraName}|{ct?.DetectionMode}|{ct?.MirrorHorizontal}|{ct?.RecordScreenshots}|{ct?.RecordVideo}|{ct?.VideoSeconds}";
            }
            else
            {
                var st = Engine.CurrentTask;
                taskId = st?.Id ?? ""; name = st?.Name ?? "";
                key = $"S|{taskId}|{st?.Region.X},{st?.Region.Y},{st?.Region.W},{st?.Region.H}|{st?.CaptureMode}|{st?.RecordVideo}|{st?.VideoSeconds}|{st?.CooldownSeconds}";
            }
            if (key != _lastStartedTaskKey)
            {
                _lastStartedTaskKey = key;
                if (Store.Current.Settings.ShowFloatingOnStart && !_floatingShown && SecurityService.IsUnlocked) ShowFloating();
                if (_floatingShown && kind == "screen")
                {
                    var st = Engine.CurrentTask;
                    if (st != null) Floating.PlaceAvoiding(st.Region);
                }
            }
            int camCount = kind == "camera" ? CameraEngine.RunningCount : 0;
            string nameSuffix = camCount > 1 ? $" 等 {camCount} 个任务" : "";
            Tray.UpdateTip($"Guanlan Vigil - {(state == EngineState.Paused ? "已暂停" : "正在监控")}：{name}{nameSuffix}");
        }
        else
        {
            _lastStartedTaskKey = "";
            Tray.UpdateTip("Guanlan Vigil - 屏幕与摄像头智能监控（空闲）");
        }
        Floating.UpdateStateUi();
        EngineStateUiChanged?.Invoke();
    }

    private void OnEngineTriggered(MonitorTask task, TriggerEvent ev)
    {
        if (SecurityService.IsEnabled && !SecurityService.IsUnlocked && SecurityService.PrivacyModeWhenLocked) return;
        if (task.AlarmRecordEnabled) RecordAlarm("screen", task.Id, task.Name, ev);
        if (task.SoundEnabled)
        {
            try { NativeMethods.MessageBeep(NativeMethods.MB_ICONEXCLAMATION); } catch { }
        }
        if (task.NotificationEnabled)
        {
            if (ev.CaptureMode == "画面监测提醒")
            {
                Tray.ShowNotification($"Guanlan Vigil · {task.Name}", $"{ev.Time:HH:mm:ss} {ev.Note}");
            }
            else
            {
                var parts = new List<string>();
                if (ev.Files.Count > 0) parts.Add($"{ev.Files.Count} 张截图");
                if (!string.IsNullOrEmpty(ev.TimeImage)) parts.Add("时间区域截图");
                if (!string.IsNullOrEmpty(ev.Video)) parts.Add(ev.CaptureMode.Contains("全屏") ? "全屏短视频" : "短视频");
                string what = parts.Count > 0 ? "已保存 " + string.Join("、", parts) : $"已记录时间 {ev.Time:HH:mm:ss}";
                if (ev.TimeOverlay) what += "（时间条已合并到画面顶部）";
                Tray.ShowNotification($"Guanlan Vigil · {task.Name}", $"{ev.Time:HH:mm:ss} {ev.Reason}，{what}");
            }
        }
        UIEnqueue(() =>
        {
            Floating.UpdateStateUi();
            EngineStateUiChanged?.Invoke();
        });
    }

    private void OnCameraTriggered(CameraTask task, TriggerEvent ev)
    {
        if (SecurityService.IsEnabled && !SecurityService.IsUnlocked && SecurityService.PrivacyModeWhenLocked) return;
        if (task.AlarmRecordEnabled) RecordAlarm("camera", task.Id, task.Name, ev);
        if (task.SoundEnabled)
        {
            try { NativeMethods.MessageBeep(NativeMethods.MB_ICONEXCLAMATION); } catch { }
        }
        if (task.NotificationEnabled)
        {
            if (ev.CaptureMode == "摄像头监测提醒")
            {
                Tray.ShowNotification($"Guanlan Vigil · {task.Name}", $"{ev.Time:HH:mm:ss} {ev.Note}");
            }
            else
            {
                var parts = new List<string>();
                if (ev.Files.Count > 0) parts.Add($"{ev.Files.Count} 张摄像头截图");
                if (!string.IsNullOrEmpty(ev.Video)) parts.Add("短视频");
                string what = parts.Count > 0 ? "已保存 " + string.Join("、", parts) : "已记录";
                Tray.ShowNotification($"Guanlan Vigil · {task.Name}", $"{ev.Time:HH:mm:ss} {ev.Reason}，{what}（系统时间水印）");
            }
        }
        UIEnqueue(() =>
        {
            Floating.UpdateStateUi();
            EngineStateUiChanged?.Invoke();
        });
    }

    private void OnLiveTriggered(LiveTask task, TriggerEvent ev)
    {
        if (SecurityService.IsEnabled && !SecurityService.IsUnlocked && SecurityService.PrivacyModeWhenLocked) return;
        if (task.AlarmRecordEnabled) RecordAlarm("live", task.Id, task.Name, ev, ev.Behavior == "" && ev.Reason.Contains("发现人员") ? "Person" : null);
        if (task.SoundEnabled)
        {
            try { NativeMethods.MessageBeep(NativeMethods.MB_ICONEXCLAMATION); } catch { }
        }
        if (task.NotificationEnabled)
        {
            string tag = string.IsNullOrEmpty(ev.BehaviorLabel) ? "" : $"【{ev.BehaviorLabel}】";
            if (ev.CaptureMode == "实时检测提醒")
                Tray.ShowNotification($"Guanlan Vigil · {task.Name}（实时检测）", $"{ev.Time:HH:mm:ss} {ev.Reason}");
            else
            {
                var parts = new List<string>();
                if (ev.Files.Count > 0) parts.Add($"{ev.Files.Count} 张截图");
                if (!string.IsNullOrEmpty(ev.Video)) parts.Add("短视频");
                string what = parts.Count > 0 ? "已保存 " + string.Join("、", parts) : "已记录";
                string ts = string.IsNullOrEmpty(ev.TimeSource) ? "" : $"（时间源 {ev.TimeSource}）";
                Tray.ShowNotification($"Guanlan Vigil · {task.Name}（实时检测）", $"{ev.Time:HH:mm:ss} {tag}{ev.Reason}，{what}{ts}");
            }
        }
        UIEnqueue(() => EngineStateUiChanged?.Invoke());
    }

    private void OnContentTriggered(ContentTask task, TriggerEvent ev)
    {
        if (SecurityService.IsEnabled && !SecurityService.IsUnlocked && SecurityService.PrivacyModeWhenLocked) return;
        if (task.AlarmRecordEnabled) RecordAlarm("content", task.Id, task.Name, ev, string.IsNullOrEmpty(ev.Behavior) ? "Content" : ev.Behavior);
        if (task.SoundEnabled) { try { NativeMethods.MessageBeep(NativeMethods.MB_ICONEXCLAMATION); } catch { } }
        if (task.NotificationEnabled)
        {
            var parts = new List<string>();
            if (ev.Files.Count > 0) parts.Add($"{ev.Files.Count} 个文件");
            if (!string.IsNullOrEmpty(ev.Video)) parts.Add("摄像头录像");
            string what = parts.Count > 0 ? "已保存 " + string.Join("、", parts) : "已记录";
            Tray.ShowNotification($"Guanlan Vigil · {task.Name}（内容检测）", $"{ev.Time:HH:mm:ss} {ev.Reason}，{what}");
        }
        UIEnqueue(() => EngineStateUiChanged?.Invoke());
    }

    /// <summary>把行为触发或监测提醒写入「报警信息」板块（屏幕/摄像头/实时检测/内容检测统一汇总）</summary>
    private void RecordAlarm(string source, string taskId, string taskName, TriggerEvent ev, string? categoryOverride = null)
    {
        try
        {
            string cat = categoryOverride ?? "";
            if (string.IsNullOrEmpty(cat))
            {
                if (ev.Behavior == "Alert" || ev.CaptureMode.EndsWith("监测提醒", StringComparison.Ordinal)) cat = "Alert";
                else if (!string.IsNullOrEmpty(ev.Behavior)) cat = ev.Behavior;
            }
            if (string.IsNullOrEmpty(cat)) return;
            string detail = ev.Reason;
            if (!string.IsNullOrEmpty(ev.BehaviorLabel)) detail = $"【{ev.BehaviorLabel}】{detail}";
            if (!string.IsNullOrEmpty(ev.TimeSource)) detail += $"（{ev.TimeSource}）";
            if (!string.IsNullOrEmpty(ev.Note)) detail += " · " + ev.Note;
            Store.Current.AddAlarm(new AlarmRecord
            {
                Time = ev.Time, Source = source, TaskId = taskId, TaskName = taskName, Category = cat,
                Detail = detail, Thumbnail = ev.Thumbnail, EventId = ev.Id
            });
        }
        catch { }
    }

    // ---------------- 退出（可选：需要密码 / 恢复密钥 / 开发者验证器 TOTP 验证） ----------------

    public void RequestExit(bool systemShutdown = false)
    {
        _ = RequestExitAsync(systemShutdown);
    }

    public async Task RequestExitAsync(bool skipGuard = false)
    {
        if (_exiting || ExitGuardBusy) return;
        try
        {
            if (!skipGuard && Store.Settings.ExitGuardEnabled && !IsLiteEdition && SecurityService.IsEnabled && SecurityService.IsUnlocked)
            {
                if (MainWindow == null) { ExitApp(); return; }
                // 显示主窗口（若在托盘）以便授权对话框可见
                if (!MainWindow.IsShown) ShowMainWindow();
                ExitGuardBusy = true;
                bool ok = false;
                try { ok = await ExitGuardDialog.VerifyAsync(MainWindow.Content.XamlRoot, "退出 Guanlan Vigil"); }
                finally { ExitGuardBusy = false; }
                if (!ok) return;
            }
            try { GuardService.AllowExit(); } catch { }
            ExitApp();
        }
        catch { try { GuardService.AllowExit(); } catch { } ExitApp(); }
    }

    public void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        try { GuardService.AllowExit(); } catch { }
        try { Engine?.Dispose(); } catch { }
        try { CameraEngine?.Dispose(); } catch { }
        try { LiveEngine?.Dispose(); } catch { }
        try { ContentEngine?.Dispose(); } catch { }
        try { _lockTimer?.Stop(); } catch { }
        try { SecureFiles.CleanupTempFiles(); } catch { }
        try { SecurityService.ClearKeyOnExit(); } catch { }
        try { Tray?.Dispose(); } catch { }
        try { Floating?.CloseForExit(); } catch { }
        try { MainWindow?.CloseForExit(); } catch { }
        try
        {
            if (_instanceMutex != null)
            {
                _instanceMutex.ReleaseMutex();
                _instanceMutex.Dispose();
                _instanceMutex = null;
            }
        }
        catch { }
        Application.Current.Exit();
    }

    public bool IsExiting => _exiting;
}
