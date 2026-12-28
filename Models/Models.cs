using System.Text.Json.Serialization;

namespace Guanlan.Models;

public enum RegionShape
{
    Rectangle,
    Polygon
}

public enum CaptureMode
{
    RegionScreenshot,
    FullScreenScreenshot,
    TimeOnly
}

public enum DetectionMode
{
    Ai,
    Silhouette
}

/// <summary>时间条合并样式</summary>
public enum TimeStripLayout
{
    /// <summary>附加在原图/视频上方（默认）</summary>
    TopAppend,
    /// <summary>附加在原图/视频下方</summary>
    BottomAppend,
    /// <summary>叠加在原图/视频顶部（不改变尺寸，会遮挡顶部一条画面）</summary>
    TopOverlay,
    /// <summary>叠加在原图/视频底部（不改变尺寸，会遮挡底部一条画面）</summary>
    BottomOverlay
}

public sealed class PointI
{
    public int X { get; set; }
    public int Y { get; set; }
}

public sealed class MonitorRegion
{
    public RegionShape Shape { get; set; } = RegionShape.Rectangle;

    /// <summary>区域外接矩形（虚拟屏幕物理像素坐标）</summary>
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; }
    public int H { get; set; }

    /// <summary>多边形顶点（虚拟屏幕物理像素坐标，仅多边形使用）</summary>
    public List<PointI> Points { get; set; } = new();

    [JsonIgnore]
    public bool IsValid => W >= 8 && H >= 8 && (Shape == RegionShape.Rectangle || Points.Count >= 3);

    public MonitorRegion Clone() => new()
    {
        Shape = Shape,
        X = X,
        Y = Y,
        W = W,
        H = H,
        Points = Points.Select(p => new PointI { X = p.X, Y = p.Y }).ToList()
    };

    public static MonitorRegion FromRectangle(int x, int y, int w, int h) => new()
    {
        Shape = RegionShape.Rectangle, X = x, Y = y, W = w, H = h
    };

    public static MonitorRegion FromPolygon(IReadOnlyList<PointI> points)
    {
        var xs = points.Select(p => p.X).ToArray();
        var ys = points.Select(p => p.Y).ToArray();
        int minX = xs.Min(), minY = ys.Min(), maxX = xs.Max(), maxY = ys.Max();
        return new MonitorRegion
        {
            Shape = RegionShape.Polygon,
            X = minX, Y = minY, W = maxX - minX, H = maxY - minY,
            Points = points.Select(p => new PointI { X = p.X, Y = p.Y }).ToList()
        };
    }

    public string Describe()
    {
        if (Shape == RegionShape.Polygon)
            return $"多边形（{Points.Count} 个顶点）  范围 {W}×{H} @ ({X},{Y})";
        return $"矩形  {W}×{H} @ ({X},{Y})";
    }
}

public sealed class HotkeyConfig
{
    /// <summary>MOD_ALT=1, MOD_CONTROL=2, MOD_SHIFT=4, MOD_WIN=8</summary>
    public int Modifiers { get; set; }
    public int Key { get; set; }

    public HotkeyConfig() { }
    public HotkeyConfig(int modifiers, int key) { Modifiers = modifiers; Key = key; }

    public HotkeyConfig Clone() => new(Modifiers, Key);

    [JsonIgnore]
    public string Display => HotkeyUtil.Describe(Modifiers, Key);

    [JsonIgnore]
    public bool IsValid => Key != 0 && Modifiers != 0;
}

public static class HotkeyUtil
{
    public const int ModAlt = 0x1;
    public const int ModControl = 0x2;
    public const int ModShift = 0x4;
    public const int ModWin = 0x8;

    public static string Describe(int modifiers, int key)
    {
        if (key == 0) return "未设置";
        var parts = new List<string>();
        if ((modifiers & ModControl) != 0) parts.Add("Ctrl");
        if ((modifiers & ModAlt) != 0) parts.Add("Alt");
        if ((modifiers & ModShift) != 0) parts.Add("Shift");
        if ((modifiers & ModWin) != 0) parts.Add("Win");
        parts.Add(KeyName(key));
        return string.Join("+", parts);
    }

    public static string KeyName(int vk)
    {
        if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
        if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
        if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x70 + 1);
        return vk switch
        {
            0x08 => "Backspace",
            0x09 => "Tab",
            0x0D => "Enter",
            0x13 => "Pause",
            0x14 => "CapsLock",
            0x1B => "Esc",
            0x20 => "Space",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x23 => "End",
            0x24 => "Home",
            0x25 => "←",
            0x26 => "↑",
            0x27 => "→",
            0x28 => "↓",
            0x2C => "PrintScreen",
            0x2D => "Insert",
            0x2E => "Delete",
            0x90 => "NumLock",
            0x91 => "ScrollLock",
            0xA0 => "左Shift",
            0xA1 => "右Shift",
            0xA2 => "左Ctrl",
            0xA3 => "右Ctrl",
            0xA4 => "左Alt",
            0xA5 => "右Alt",
            0x5B => "左Win",
            0x5C => "右Win",
            >= 0x60 and <= 0x69 => "小键盘" + (vk - 0x60),
            _ => "按键" + vk
        };
    }
}

/// <summary>人员行为检测类别（可多选，按位组合）</summary>
[Flags]
public enum BehaviorFlags
{
    None = 0,
    /// <summary>人员进入</summary>
    Enter = 1,
    /// <summary>人员离开</summary>
    Exit = 2,
    /// <summary>徘徊 / 滞留</summary>
    Loiter = 4,
    /// <summary>人群聚集</summary>
    Gather = 8,
    /// <summary>快速奔跑</summary>
    Run = 16,
    /// <summary>跌倒</summary>
    Fall = 32,
    /// <summary>打架 / 肢体冲突</summary>
    Fight = 64,
    /// <summary>翻越 / 越界（跨过警戒线）</summary>
    Cross = 128,
    /// <summary>攀爬</summary>
    Climb = 256,
    /// <summary>抛掷物品</summary>
    Throw = 512,
    All = Enter | Exit | Loiter | Gather | Run | Fall | Fight | Cross | Climb | Throw
}

/// <summary>行为标签显示与工具方法（历史/回放/报警筛选共用）</summary>
public static class BehaviorUtil
{
    public static readonly (BehaviorFlags Flag, string Key, string Label)[] Categories =
    {
        (BehaviorFlags.Enter, "Enter", "人员进入"),
        (BehaviorFlags.Exit, "Exit", "人员离开"),
        (BehaviorFlags.Loiter, "Loiter", "徘徊滞留"),
        (BehaviorFlags.Gather, "Gather", "人群聚集"),
        (BehaviorFlags.Run, "Run", "快速奔跑"),
        (BehaviorFlags.Fall, "Fall", "人员跌倒"),
        (BehaviorFlags.Fight, "Fight", "打架冲突"),
        (BehaviorFlags.Cross, "Cross", "翻越越界"),
        (BehaviorFlags.Climb, "Climb", "攀爬"),
        (BehaviorFlags.Throw, "Throw", "抛掷物品")
    };

    public static string Label(string? key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        foreach (var (_, k, label) in Categories)
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return label;
        return key == "Alert" ? "监测提醒" : key;
    }

    public static string KeyOf(BehaviorFlags flag)
    {
        foreach (var (f, k, _) in Categories)
            if (f == flag) return k;
        return "";
    }

    public static bool IsKnownKey(string? key) => !string.IsNullOrEmpty(key) && Categories.Any(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase));

    public static string Summary(int flags)
    {
        if ((flags & (int)BehaviorFlags.All) == 0) return "未选择行为";
        var labels = Categories.Where(c => (flags & (int)c.Flag) != 0).Select(c => c.Label).ToList();
        return string.Join("、", labels);
    }
}

/// <summary>
/// 人员检测预警模式：
/// smart = 智能动作识别（选择需要预警的危险动作，如翻越、打架、跌倒等）；
/// intrusion = 人员进入识别（只要有人进入检测区域就触发，不判定具体动作）。
/// </summary>
public static class BehaviorModes
{
    public const string Smart = "smart";
    public const string Intrusion = "intrusion";

    public static string Normalize(string? mode) =>
        string.Equals((mode ?? "").Trim(), Intrusion, StringComparison.OrdinalIgnoreCase) ? Intrusion : Smart;

    public static bool IsIntrusion(string? mode) => Normalize(mode) == Intrusion;

    public static string Label(string? mode) => IsIntrusion(mode) ? "人员进入识别" : "智能动作识别";

    public static string Describe(string? mode)
    {
        return IsIntrusion(mode)
            ? "人员进入识别（只要有人进入检测区域即触发）"
            : "智能动作识别（判定所选危险动作）";
    }
}

public sealed class MonitorTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "新任务";

    /// <summary>每个任务独立选择检测方式：检测人（离线 AI）或检测物体移动（轻量剪影）</summary>
    public DetectionMode DetectionMode { get; set; } = DetectionMode.Ai;

    /// <summary>检测区域（必选：只有该区域内的像素参与人员/移动检测）</summary>
    public MonitorRegion Region { get; set; } = new();

    /// <summary>时间区域（可选：每次触发时额外截取该区域，用于保存监控画面上的时间水印）</summary>
    public MonitorRegion? TimeRegion { get; set; }

    public CaptureMode CaptureMode { get; set; } = CaptureMode.RegionScreenshot;

    /// <summary>触发时录制短视频（MP4）</summary>
    public bool RecordVideo { get; set; }
    public int VideoSeconds { get; set; } = 6;

    /// <summary>触发时连续截图张数</summary>
    public int BurstCount { get; set; } = 1;
    public int BurstIntervalMs { get; set; } = 300;

    /// <summary>触发后的冷却时间（秒），期间不再重复截图</summary>
    public int CooldownSeconds { get; set; } = 10;

    public string Note { get; set; } = "";

    public bool ScheduleEnabled { get; set; }
    /// <summary>法定节假日是否运行（默认不运行；调休补班日按工作日处理）</summary>
    public bool ScheduleHolidayRun { get; set; }
    public string ScheduleStart { get; set; } = "09:00";
    public string ScheduleStop { get; set; } = "18:00";
    /// <summary>下标与 DayOfWeek 一致：0=周日, 1=周一 ... 6=周六</summary>
    public bool[] ScheduleDays { get; set; } = { true, true, true, true, true, true, true };

    /// <summary>触发时播放提示音（按任务单独设置）</summary>
    public bool SoundEnabled { get; set; } = true;
    /// <summary>触发时显示系统通知（按任务单独设置）</summary>
    public bool NotificationEnabled { get; set; } = true;
    /// <summary>忽略环境光变化（按任务单独设置）</summary>
    public bool IgnoreLightChanges { get; set; } = true;

    /// <summary>是否为本任务单独设置检测灵敏度（否则使用全局灵敏度）</summary>
    public bool UseCustomSensitivity { get; set; }
    public int CustomSensitivity { get; set; } = 60;

    /// <summary>时间条样式：位置、按原画面高度的百分比、背景色（#RRGGBB）</summary>
    public TimeStripLayout TimeStripLayout { get; set; } = TimeStripLayout.TopAppend;
    public int TimeStripHeightPercent { get; set; } = 16;
    public string TimeStripColor { get; set; } = "#0B1220";

    /// <summary>持续录像 / 连续抓拍：触发后目标仍存在时自动延长录制并合并为一次事件</summary>
    public bool ContinuousEnabled { get; set; }
    /// <summary>目标消失后继续录制/等待的秒数</summary>
    public int ContinuousHoldSeconds { get; set; } = 5;
    /// <summary>单次持续录像/连续抓拍的最长秒数</summary>
    public int ContinuousMaxSeconds { get; set; } = 180;
    /// <summary>持续期间每隔多少秒额外抓拍一张截图（0=不额外抓拍）</summary>
    public int IntervalShotSeconds { get; set; }

    /// <summary>隐私遮挡区域（保存截图/视频前对屏幕坐标的这些区域打黑块或马赛克；不影响检测）</summary>
    public List<MonitorRegion> PrivacyRegions { get; set; } = new();
    /// <summary>隐私遮挡方式：false=黑色遮挡，true=马赛克</summary>
    public bool PrivacyMosaic { get; set; }

    /// <summary>画面静止 / 断流提醒：检测区域画面连续指定秒数几乎无变化时提醒</summary>
    public bool FrozenCheckEnabled { get; set; }
    public int FrozenThresholdSeconds { get; set; } = 30;

    /// <summary>人员行为检测（打架/翻越/抛掷/进入等）：开启后在检测画面上运行离线 AI 人物识别 + 行为规则</summary>
    public bool BehaviorEnabled { get; set; }
    /// <summary>预警模式：smart=智能动作识别（判定所选动作类别）；intrusion=人员进入识别（有人进入检测区域即触发）</summary>
    public string BehaviorMode { get; set; } = BehaviorModes.Smart;
    public int BehaviorFlags { get; set; } = (int)Guanlan.Models.BehaviorFlags.All;
    public int BehaviorSensitivity { get; set; } = 60;
    public int BehaviorDwellSeconds { get; set; } = 8;
    /// <summary>警戒线位置（占画面高度百分比，用于翻越/越界/攀爬判断）</summary>
    public int GuardLinePercent { get; set; } = 65;
    /// <summary>是否把触发记录写入「报警信息」板块</summary>
    public bool AlarmRecordEnabled { get; set; } = true;

    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public bool IsDayEnabled(DayOfWeek day)
    {
        if (ScheduleDays == null || ScheduleDays.Length != 7) return true;
        return ScheduleDays[(int)day];
    }

    public string DescribeCapture(out bool video)
    {
        video = RecordVideo;
        string shot = CaptureMode switch
        {
            CaptureMode.RegionScreenshot => "监控区域截图",
            CaptureMode.FullScreenScreenshot => "全屏截图",
            _ => "仅记录触发时间"
        };
        if (RecordVideo)
        {
            string scope = CaptureMode == CaptureMode.FullScreenScreenshot ? "全屏" : "检测区域";
            shot += $" + {VideoSeconds} 秒{scope}短视频";
        }
        return shot;
    }

    public string DescribeSchedule()
    {
        if (!ScheduleEnabled) return "手动";
        var days = ScheduleDays ?? Array.Empty<bool>();
        string dayText;
        if (days.Length == 7 && days.All(d => d)) dayText = "每天";
        else
        {
            string[] names = { "日", "一", "二", "三", "四", "五", "六" };
            var on = Enumerable.Range(0, Math.Min(7, days.Length)).Where(i => days[i]).Select(i => names[i]).ToList();
            dayText = on.Count == 0 ? "未选日期" : "周" + string.Join("、", on);
        }
        return $"{dayText} {ScheduleStart} → {ScheduleStop}";
    }

    public MonitorTask Clone()
    {
        var t = (MonitorTask)MemberwiseClone();
        t.Region = Region.Clone();
        t.TimeRegion = TimeRegion?.Clone();
        t.ScheduleDays = (bool[])ScheduleDays.Clone();
        t.PrivacyRegions = (PrivacyRegions ?? new List<MonitorRegion>()).Select(r => r.Clone()).ToList();
        return t;
    }
}

public sealed class AppSettings
{
    public int Sensitivity { get; set; } = 60;

    /// <summary>主题模式：默认 "Dark"（深色）/ "Light"（浅色）；旧版本保存的 "System" 读取时统一迁移为深色</summary>
    public string ThemeMode { get; set; } = "Dark";
    /// <summary>是否启用 WinUI 3 亚克力（Acrylic）透明模糊背景；默认开启，可关闭</summary>
    public bool AcrylicEnabled { get; set; } = true;
    /// <summary>全局通知关闭：静音全部托盘通知气泡（包括开机自启提示、触发提醒、安全提醒等）</summary>
    public bool NotificationsDisabled { get; set; }

    public bool CloseToTray { get; set; } = true;
    public bool ShowFloatingOnStart { get; set; } = true;
    public bool AutoStart { get; set; }
    public bool StartMinimized { get; set; }

    public HotkeyConfig HotkeyStop { get; set; } = new(HotkeyUtil.ModControl | HotkeyUtil.ModAlt, 0x53);   // Ctrl+Alt+S
    public HotkeyConfig HotkeyPause { get; set; } = new(HotkeyUtil.ModControl | HotkeyUtil.ModAlt, 0x50);  // Ctrl+Alt+P
    public HotkeyConfig HotkeyResume { get; set; } = new(HotkeyUtil.ModControl | HotkeyUtil.ModAlt, 0x52); // Ctrl+Alt+R

    public bool CleanupEnabled { get; set; } = true;
    public int KeepDays { get; set; } = 30;
    public int MaxFilesPerTask { get; set; } = 500;
    /// <summary>媒体文件总容量上限（MB，0=不限制），超过时按时间从旧到新清理（重要事件除外）</summary>
    public long CleanupMaxTotalMB { get; set; } = 0;

    public int PreviewFps { get; set; } = 6;
    public string LastTaskId { get; set; } = "";
    /// <summary>上次运行的监控分区："screen" 或 "camera"</summary>
    public string LastMonitorKind { get; set; } = "screen";
    public DateTime LastCleanupAt { get; set; } = DateTime.MinValue;

    /// <summary>首次启动配置向导（完整欢迎页）是否已完成</summary>
    public bool OnboardingCompleted { get; set; }
    /// <summary>已展示过欢迎页 / 更新亮点页的版本号（App.VersionLabel）：版本变化后首次启动展示本版更新亮点</summary>
    public string LastWelcomeVersion { get; set; } = "";

    /// <summary>主窗口是否置顶（标题栏图钉按钮，记住上次状态）</summary>
    public bool MainTopMost { get; set; }
    /// <summary>退出程序 / 卸载需要验证（复用应用锁凭据：密码 / 个人恢复密钥 / 开发者验证器 TOTP）；可选开启</summary>
    public bool ExitGuardEnabled { get; set; }
    /// <summary>内容检测·联网 AI 识别接口设置（仅当任务选择联网 AI 识别时使用；选择时会弹窗警告）</summary>
    public string OnlineAiEndpoint { get; set; } = "";
    public string OnlineAiModel { get; set; } = "";
    public string OnlineAiApiKey { get; set; } = "";

    /// <summary>检查更新通道：stable=普通版通道（仅正式版）/ insider=Insider 通道（含内测版）</summary>
    public string UpdateChannel { get; set; } = "stable";

    /// <summary>安装包下载渠道：vigil=加速下载节点（默认）/ github=GitHub 直连 / ghfast / ghproxy / ghproxynet=公共镜像 / custom=自定义前缀（见 MirrorPrefix）。检查更新始终直连 GitHub，不受此项影响</summary>
    public string DownloadChannel { get; set; } = "vigil";
    /// <summary>自定义镜像下载前缀（DownloadChannel=custom 时使用，须为 https:// 且以 / 结尾）</summary>
    public string MirrorPrefix { get; set; } = "";

    /// <summary>上课期间不检测：读取本机 ClassIsland 课表，上课时间段内暂停全部监控检测，下课后自动恢复</summary>
    public bool PauseDetectionDuringClass { get; set; }
    /// <summary>手动指定的 ClassIsland 程序目录或 data 目录（留空则自动检索）</summary>
    public string ClassIslandDir { get; set; } = "";
}

/// <summary>内容检测的录像来源：自带摄像头（自行选择本机摄像头）或联动教室监控·摄像头检测任务（沿用其摄像头参数）</summary>
public enum ContentRecordMode
{
    OwnCamera,
    LinkedCameraTask
}

/// <summary>疑似娱乐网站的识别方式</summary>
public enum EntertainmentRecognitionMode
{
    /// <summary>规则判定（离线：窗口标题 / 地址栏 URL / 进程名 / OCR 关键词）</summary>
    RuleOnly,
    /// <summary>规则 + 定时截屏 OCR 文字识别（离线）</summary>
    RuleWithOcr,
    /// <summary>调用联网 AI 视觉接口判断（需配置接口；选择时弹出联网警告）</summary>
    OnlineAi
}

/// <summary>教室监控·内容检测任务：网站/软件黑名单命中或疑似娱乐网站时，自动截屏并按所选方式同步摄像头录像，写入报警与事件历史</summary>
public sealed class ContentTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "内容检测任务";

    // 黑名单识别方式（用户可自选；内置常见预设可编辑）
    public bool ScanWindowTitle { get; set; } = true;
    public bool ScanProcessName { get; set; } = true;
    public bool ScanBrowserUrl { get; set; } = true;
    public bool ScanOcr { get; set; } = true;
    public bool UseBuiltinPresets { get; set; } = true;
    /// <summary>网站黑名单（每行一个域名或关键词）</summary>
    public string SiteBlacklist { get; set; } = "";
    /// <summary>软件黑名单（每行一个进程名或窗口标题关键词）</summary>
    public string AppBlacklist { get; set; } = "";

    // 娱乐网站识别
    public EntertainmentRecognitionMode RecognitionMode { get; set; } = EntertainmentRecognitionMode.RuleOnly;
    /// <summary>定时检测间隔（秒，2–3600）</summary>
    public int CheckIntervalSeconds { get; set; } = 5;
    /// <summary>用户追加的娱乐网站关键词（每行一个）</summary>
    public string EntertainmentKeywords { get; set; } = "";

    // 触发动作
    public bool CaptureScreenshot { get; set; } = true;
    public bool RecordCamera { get; set; } = true;
    public ContentRecordMode RecordMode { get; set; } = ContentRecordMode.OwnCamera;
    public int CameraIndex { get; set; } = 0;
    public string CameraName { get; set; } = "摄像头 1";
    public int RequestedWidth { get; set; }
    public int RequestedHeight { get; set; }
    public bool MirrorHorizontal { get; set; }
    public string LinkedCameraTaskId { get; set; } = "";
    public int AfterLeaveSeconds { get; set; } = 5;
    public int MaxRecordSeconds { get; set; } = 60;
    public int CooldownSeconds { get; set; } = 30;
    public bool SoundEnabled { get; set; } = true;
    public bool NotificationEnabled { get; set; } = true;
    public bool AlarmRecordEnabled { get; set; } = true;

    // 定时（法定节假日默认不运行，可勾选运行；调休补班日按工作日）
    public bool ScheduleEnabled { get; set; }
    public List<CameraSchedulePeriod> SchedulePeriods { get; set; } = new();

    /// <summary>课表值守（除上课外全时段）：依据 ClassIsland 课表自动启停，上课（含提前停止）暂停、课间与放学后值守</summary>
    public bool TimetableDutyEnabled { get; set; }
    /// <summary>课表值守：放学（最后一节课结束）后延迟开始值守的分钟数</summary>
    public int DutyStartAfterSchoolMinutes { get; set; } = 10;
    /// <summary>课表值守：每节课开始前提前停止值守的分钟数</summary>
    public int DutyStopBeforeClassMinutes { get; set; } = 5;

    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public ContentTask Clone()
    {
        var t = (ContentTask)MemberwiseClone();
        t.SchedulePeriods = (SchedulePeriods ?? new()).Select(p => p.Clone()).ToList();
        return t;
    }
}

public enum CameraDetectionMode
{
    /// <summary>移动侦测（画面有物体移动/变化即触发）</summary>
    Motion,
    /// <summary>AI 识别人形（离线人物识别模型，只对画面中的人触发）</summary>
    AiPerson
}

/// <summary>摄像头低照度增强（软件夜视增强）工作模式</summary>
public enum LowLightMode
{
    /// <summary>关闭</summary>
    Off,
    /// <summary>自动：画面偏暗时启用，环境变亮后自动关闭</summary>
    Auto,
    /// <summary>始终开启</summary>
    On
}

/// <summary>摄像头任务的一个定时时段（开始时间、停止时间与生效星期；支持跨夜，如 18:00 → 次日 08:00）</summary>
/// <summary>法定节假日判定钩子（由 App 启动时注入 HolidayService.IsScheduleDayAllowed；模型层保持独立可测试）</summary>
public static class ScheduleHoliday
{
    public static Func<DateTime, bool[], bool, bool>? DayAllowed { get; set; }
}

public sealed class CameraSchedulePeriod
{
    public string Start { get; set; } = "08:00";
    public string Stop { get; set; } = "18:00";
    /// <summary>下标与 DayOfWeek 一致：0=周日, 1=周一 ... 6=周六</summary>
    public bool[] Days { get; set; } = { true, true, true, true, true, true, true };
    /// <summary>法定节假日是否运行（默认不运行；调休补班日按工作日处理）</summary>
    public bool HolidayRun { get; set; }

    public CameraSchedulePeriod Clone()
    {
        var p = (CameraSchedulePeriod)MemberwiseClone();
        p.Days = (Days ?? new[] { true, true, true, true, true, true, true }).ToArray();
        return p;
    }

    public bool IsDayEnabled(DayOfWeek day)
    {
        if (Days == null || Days.Length != 7) return true;
        return Days[(int)day];
    }

    public static bool TryParseMinutes(string? hm, out int minutes)
    {
        minutes = 0;
        if (string.IsNullOrWhiteSpace(hm)) return false;
        var parts = hm.Trim().Split(':');
        if (parts.Length < 2) return false;
        if (!int.TryParse(parts[0], out int h) || !int.TryParse(parts[1], out int m)) return false;
        if (h < 0 || h > 23 || m < 0 || m > 59) return false;
        minutes = h * 60 + m;
        return true;
    }

    /// <summary>该时段在给定本地时间是否处于生效区间（含跨夜与星期判断）</summary>
    public bool IsInWindow(DateTime now)
    {
        if (!TryParseMinutes(Start, out int sm) || !TryParseMinutes(Stop, out int em)) return false;
        int nowMin = now.Hour * 60 + now.Minute;
        bool DayOk(DateTime dt) => ScheduleHoliday.DayAllowed?.Invoke(dt, Days ?? new[] { true, true, true, true, true, true, true }, HolidayRun) ?? IsDayEnabled(dt.DayOfWeek);
        if (sm <= em)
            return nowMin >= sm && nowMin < em && DayOk(now);
        // 跨夜：开始日 sm–24:00 与次日 00:00–em
        if (nowMin >= sm) return DayOk(now);
        if (nowMin < em) return DayOk(now.AddDays(-1));
        return false;
    }

    public string Describe()
    {
        string daysText;
        if (Days == null || Days.Length != 7 || Days.All(d => d)) daysText = "每天";
        else
        {
            string[] names = { "日", "一", "二", "三", "四", "五", "六" };
            var on = Enumerable.Range(0, Math.Min(7, Days.Length)).Where(i => Days[i]).Select(i => names[i]).ToList();
            daysText = on.Count == 0 ? "未选日期" : "周" + string.Join("、", on);
        }
        bool overnight = TryParseMinutes(Start, out int sm) && TryParseMinutes(Stop, out int em) && sm > em;
        return $"{daysText} {Start} → {(overnight ? "次日 " : "")}{Stop}";
    }
}

/// <summary>摄像头监控任务（与屏幕监控任务完全独立）</summary>
public sealed class CameraTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "新摄像头任务";

    /// <summary>摄像头序号（OpenCV 设备索引）；-1 表示内置测试画面（无摄像头时体验用）</summary>
    public int CameraIndex { get; set; } = 0;
    public string CameraName { get; set; } = "摄像头 1";
    /// <summary>请求的分辨率（0 表示使用摄像头默认）</summary>
    public int RequestedWidth { get; set; }
    public int RequestedHeight { get; set; }
    /// <summary>水平镜像画面</summary>
    public bool MirrorHorizontal { get; set; }

    public CameraDetectionMode DetectionMode { get; set; } = CameraDetectionMode.Motion;
    public int Sensitivity { get; set; } = 60;
    public bool IgnoreLightChanges { get; set; } = true;

    /// <summary>声音异常检测：麦克风检测到音量突增时也触发摄像头抓拍/录像（不录音）</summary>
    public bool SoundCheckEnabled { get; set; }
    public int SoundSensitivity { get; set; } = 60;

    /// <summary>低照度增强（软件夜视增强）：关闭 / 自动 / 始终开启；强度 10–100</summary>
    public LowLightMode LowLightMode { get; set; } = LowLightMode.Off;
    public int LowLightStrength { get; set; } = 60;

    /// <summary>人员行为检测（打架/翻越/抛掷/进入等）</summary>
    public bool BehaviorEnabled { get; set; }
    /// <summary>预警模式：smart=智能动作识别（判定所选动作类别）；intrusion=人员进入识别（有人进入画面即触发）</summary>
    public string BehaviorMode { get; set; } = BehaviorModes.Smart;
    public int BehaviorFlags { get; set; } = (int)Guanlan.Models.BehaviorFlags.All;
    public int BehaviorSensitivity { get; set; } = 60;
    public int BehaviorDwellSeconds { get; set; } = 8;
    public int GuardLinePercent { get; set; } = 65;
    /// <summary>是否把触发记录写入「报警信息」板块</summary>
    public bool AlarmRecordEnabled { get; set; } = true;

    public bool RecordScreenshots { get; set; } = true;
    public bool RecordVideo { get; set; } = true;
    public int VideoSeconds { get; set; } = 6;
    public int CooldownSeconds { get; set; } = 9;

    public bool SoundEnabled { get; set; } = true;
    public bool NotificationEnabled { get; set; } = true;

    /// <summary>画面遮挡 / 摄像头断线提醒</summary>
    public bool OcclusionCheckEnabled { get; set; } = true;
    public int OcclusionThresholdSeconds { get; set; } = 8;

    public bool ScheduleEnabled { get; set; }
    /// <summary>多个定时时段（支持单个任务添加多个时间段；每个时段可单独设置开始/停止时间与生效星期）</summary>
    public List<CameraSchedulePeriod> SchedulePeriods { get; set; } = new();
    // 以下为旧版单时段字段：仅用于兼容旧数据迁移，保存时同步为第一个时段
    public string ScheduleStart { get; set; } = "08:00";
    public string ScheduleStop { get; set; } = "18:00";
    public bool[] ScheduleDays { get; set; } = { true, true, true, true, true, true, true };

    /// <summary>课表值守（除上课外全时段）：依据 ClassIsland 课表自动启停，上课（含提前停止）暂停、课间与放学后值守</summary>
    public bool TimetableDutyEnabled { get; set; }
    /// <summary>课表值守：放学（最后一节课结束）后延迟开始值守的分钟数</summary>
    public int DutyStartAfterSchoolMinutes { get; set; } = 10;
    /// <summary>课表值守：每节课开始前提前停止值守的分钟数</summary>
    public int DutyStopBeforeClassMinutes { get; set; } = 5;

    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public bool IsDayEnabled(DayOfWeek day)
    {
        if (ScheduleDays == null || ScheduleDays.Length != 7) return true;
        return ScheduleDays[(int)day];
    }

    public string DescribeDetection()
    {
        string mode = DetectionMode == CameraDetectionMode.AiPerson ? "AI 识别人形" : "移动侦测";
        return $"{mode}（灵敏度 {Math.Clamp(Sensitivity, 0, 100)}）";
    }

    public string DescribeLowLight()
    {
        if (LowLightMode == LowLightMode.Off) return "关闭";
        string mode = LowLightMode == LowLightMode.Auto ? "自动（画面偏暗时启用）" : "始终开启";
        return $"{mode}（强度 {Math.Clamp(LowLightStrength <= 0 ? 60 : LowLightStrength, 10, 100)}）";
    }

    public string DescribeCapture()
    {
        var parts = new List<string>();
        if (RecordScreenshots) parts.Add("截图");
        if (RecordVideo) parts.Add($"{Math.Clamp(VideoSeconds, 1, 30)} 秒短视频");
        return parts.Count == 0 ? "未设置记录内容" : string.Join(" + ", parts) + "（叠加系统时间）";
    }

    public string DescribeSchedule()
    {
        if (TimetableDutyEnabled) return "课表值守（除上课外全时段）";
        if (!ScheduleEnabled) return "手动";
        var periods = SchedulePeriods ?? new List<CameraSchedulePeriod>();
        if (periods.Count == 0) return "未设置时段";
        return string.Join("；", periods.Select(p => p.Describe()));
    }

    public CameraTask Clone()
    {
        var t = (CameraTask)MemberwiseClone();
        t.ScheduleDays = (bool[])(ScheduleDays ?? new[] { true, true, true, true, true, true, true }).Clone();
        t.SchedulePeriods = (SchedulePeriods ?? new List<CameraSchedulePeriod>()).Where(p => p != null).Select(p => p.Clone()).ToList();
        return t;
    }
}

/// <summary>实时检测任务（海康网络摄像头 RTSP 实时流；可与屏幕/摄像头任务同时运行）</summary>
public sealed class LiveTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "新实时检测任务";
    public string Ip { get; set; } = "";
    public int RtspPort { get; set; } = 554;
    public int HttpPort { get; set; } = 80;
    public string UserName { get; set; } = "admin";
    public string Password { get; set; } = "";
    /// <summary>海康通道号：101=主码流，102=子码流（也可自定义 201/202 等）</summary>
    public string Channel { get; set; } = "102";
    public bool UseTcp { get; set; } = true;

    /// <summary>人员检测（出现即触发；未开启行为预警时的普通人员检测）</summary>
    public bool DetectPerson { get; set; } = true;
    /// <summary>人员/行为预警（预警模式由 BehaviorMode 决定）</summary>
    public bool BehaviorEnabled { get; set; } = true;
    /// <summary>预警模式：smart=智能动作识别（可勾选翻越/打架/跌倒等危险动作）；intrusion=人员进入识别（只要有人进入检测区域即触发）</summary>
    public string BehaviorMode { get; set; } = BehaviorModes.Smart;
    public int BehaviorFlags { get; set; } = (int)Guanlan.Models.BehaviorFlags.All;
    public int BehaviorSensitivity { get; set; } = 60;
    public int BehaviorDwellSeconds { get; set; } = 8;
    public int GuardLinePercent { get; set; } = 65;
    public int Sensitivity { get; set; } = 60;
    public bool IgnoreLightChanges { get; set; } = true;

    /// <summary>框选检测区域（归一化坐标 0..1，相对完整画面；为空时检测整个画面）</summary>
    public bool RegionEnabled { get; set; }
    public double RegionX { get; set; }
    public double RegionY { get; set; }
    public double RegionW { get; set; }
    public double RegionH { get; set; }
    public bool HasRegion => RegionEnabled && RegionW > 0.01 && RegionH > 0.01;
    public string DescribeRegion() => HasRegion
        ? $"区域 左 {RegionX * 100:0}% 上 {RegionY * 100:0}% 宽 {RegionW * 100:0}% 高 {RegionH * 100:0}%"
        : "全画面";

    public bool RecordScreenshots { get; set; } = true;
    public bool RecordVideo { get; set; } = true;
    public int VideoSeconds { get; set; } = 6;
    public int CooldownSeconds { get; set; } = 9;
    public bool SoundEnabled { get; set; } = true;
    public bool NotificationEnabled { get; set; } = true;
    /// <summary>是否把触发记录写入「报警信息」板块</summary>
    public bool AlarmRecordEnabled { get; set; } = true;

    public bool OcclusionCheckEnabled { get; set; } = true;
    public int OcclusionThresholdSeconds { get; set; } = 8;

    /// <summary>定时自动开始 / 停止（多时段，每时段可选法定节假日运行 / 不运行）</summary>
    public bool ScheduleEnabled { get; set; }
    public List<CameraSchedulePeriod> SchedulePeriods { get; set; } = new();

    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public string RtspUrl => RtspUrlFor(Ip, RtspPort, UserName, Password, Channel);

    /// <summary>标准海康 RTSP 实时流地址（账号密码自动 URL 编码）；后续其他品牌可在此扩展/分派</summary>
    public static string RtspUrlFor(string? ip, int port, string? userName, string? password, string? channel)
    {
        string user = Uri.EscapeDataString(userName ?? "");
        string pass = Uri.EscapeDataString(password ?? "");
        string auth = string.IsNullOrEmpty(pass) ? user : $"{user}:{pass}";
        string ch = string.IsNullOrWhiteSpace(channel) ? "102" : channel.Trim();
        string host = string.IsNullOrWhiteSpace(ip) ? "127.0.0.1" : ip.Trim();
        return $"rtsp://{auth}@{host}:{Math.Clamp(port <= 0 ? 554 : port, 1, 65535)}/Streaming/Channels/{ch}";
    }

    public string MaskedRtspUrl
    {
        get
        {
            string channel = string.IsNullOrWhiteSpace(Channel) ? "102" : Channel.Trim();
            string host = string.IsNullOrWhiteSpace(Ip) ? "127.0.0.1" : Ip.Trim();
            return $"rtsp://{UserName}:***@{host}:{Math.Clamp(RtspPort, 1, 65535)}/Streaming/Channels/{channel}";
        }
    }

    public string DescribeDetection()
    {
        var parts = new List<string>();
        if (BehaviorEnabled)
        {
            if (BehaviorModes.IsIntrusion(BehaviorMode)) parts.Add("人员进入识别（进入区域即触发）");
            else parts.Add("智能动作识别（" + BehaviorUtil.Summary(BehaviorFlags) + "）");
        }
        else if (DetectPerson) parts.Add("人员检测（发现人员即触发）");
        if (HasRegion) parts.Add("限定检测区域");
        return parts.Count == 0 ? "未启用检测" : string.Join(" + ", parts);
    }

    public LiveTask Clone()
    {
        var t = (LiveTask)MemberwiseClone();
        t.SchedulePeriods = (SchedulePeriods ?? new()).Select(p => p.Clone()).ToList();
        return t;
    }
}

/// <summary>报警记录（报警信息板块；汇总屏幕/摄像头/实时检测的行为与监测提醒）</summary>
public sealed class AlarmRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public DateTime Time { get; set; } = DateTime.Now;
    /// <summary>来源分区："screen" / "camera" / "live"</summary>
    public string Source { get; set; } = "screen";
    public string TaskId { get; set; } = "";
    public string TaskName { get; set; } = "";
    /// <summary>行为类别 key（Enter/Exit/.../Throw）或 "Alert"（监测提醒：遮挡/离线/静止等）或 "Person"（仅检测到人员）</summary>
    public string Category { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Thumbnail { get; set; } = "";
    public string EventId { get; set; } = "";
    public bool Acknowledged { get; set; }
    public DateTime? AcknowledgedAt { get; set; }

    [JsonIgnore]
    public string SourceLabel => Source switch { "camera" => "摄像头检测", "live" => "实时检测", "content" => "内容检测", _ => "屏幕监控" };

    [JsonIgnore]
    public string CategoryLabel => Category == "Alert" ? "监测提醒" : Category == "Person" ? "发现人员" : (Category == "Content" || Category == "Entertainment" || Category == "Blacklist") ? (Category == "Entertainment" ? "疑似娱乐网站" : "黑名单命中") : BehaviorUtil.Label(Category);
}

/// <summary>摄像头分区的独立设置（目前仅记录上次使用的摄像头任务）</summary>
public sealed class CameraSettings
{
    public string LastTaskId { get; set; } = "";
}

public sealed class TriggerEvent
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string TaskId { get; set; } = "";
    public string TaskName { get; set; } = "";
    public DateTime Time { get; set; } = DateTime.Now;
    public string Reason { get; set; } = "";
    public double Score { get; set; }
    public string CaptureMode { get; set; } = "";
    public string DetectionMode { get; set; } = "";
    /// <summary>缩略图/首图（相对程序目录路径）</summary>
    public string Thumbnail { get; set; } = "";
    /// <summary>本次事件产生的文件（相对程序目录路径）</summary>
    public List<string> Files { get; set; } = new();
    /// <summary>时间区域截图（相对程序目录路径；仅“仅记录触发时间”且未录像时单独保存；旧版本历史记录也使用此字段）</summary>
    public string TimeImage { get; set; } = "";
    /// <summary>时间区域画面是否已合并到截图/视频顶部（作为时间条）</summary>
    public bool TimeOverlay { get; set; }
    public string Video { get; set; } = "";
    public string Note { get; set; } = "";
    /// <summary>人员行为标签 key（Enter/Exit/Loiter/Gather/Run/Fall/Fight/Cross/Climb/Throw）；空表示普通触发</summary>
    public string Behavior { get; set; } = "";
    /// <summary>时间来源标记（实时检测：NT=网络/设备时间，LT=电脑本地时间；其余为空）</summary>
    public string TimeSource { get; set; } = "";
    /// <summary>重要事件：标记后自动清理时保留，不随保留天数/容量上限删除</summary>
    public bool IsLocked { get; set; }

    [JsonIgnore]
    public bool IsTimeOnly => string.IsNullOrEmpty(Video) && Files.Count == 0 && string.IsNullOrEmpty(TimeImage);
    [JsonIgnore]
    public string BehaviorLabel => BehaviorUtil.Label(Behavior);
}

public sealed class DetectionBox
{
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; }
    public double H { get; set; }
    public double Score { get; set; }
    public string Kind { get; set; } = "person";
}

public sealed class PreviewFrame
{
    public byte[] Bgra { get; set; } = Array.Empty<byte>();
    public int Width { get; set; }
    public int Height { get; set; }
    public int RegionW { get; set; }
    public int RegionH { get; set; }
    public List<DetectionBox> Boxes { get; set; } = new();
}

public enum EngineState
{
    Stopped,
    Running,
    Paused
}

public sealed class CleanupResult
{
    public int FilesDeleted { get; set; }
    public int EventsRemoved { get; set; }
    public long BytesFreed { get; set; }
    public string Summary => FilesDeleted == 0 && EventsRemoved == 0
        ? "没有需要清理的文件"
        : $"已清理 {FilesDeleted} 个文件（{BytesFreed / 1024.0 / 1024.0:F1} MB），移除 {EventsRemoved} 条过期记录";
}
