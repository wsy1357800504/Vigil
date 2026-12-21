using Microsoft.UI.Xaml;

namespace Guanlan.Services;

/// <summary>更新日志条目（「更新日志」页使用）</summary>
public sealed class ChangelogEntry
{
    public string Version { get; init; } = "";
    public string Title { get; init; } = "";
    public string Summary { get; init; } = "";
    public string[] Items { get; init; } = Array.Empty<string>();
    public bool IsCurrent { get; init; }
    /// <summary>版本标签：历史工程版为「工程版」，内测版本为「内测版」，当前正式版本为空（显示「当前版本」徽标）</summary>
    public string Tag { get; init; } = "";
    public Visibility CurrentVisibility => IsCurrent ? Visibility.Visible : Visibility.Collapsed;
    public Visibility TagVisibility => string.IsNullOrEmpty(Tag) ? Visibility.Collapsed : Visibility.Visible;
}

/// <summary>项目信息、链接与各版本更新亮点（「关于」页、首次启动欢迎向导与版本更新亮点页共用）</summary>
public static class ProjectInfo
{
    public const string AppName = "Guanlan Vigil";
    public const string ShortName = "Vigil";
    public const string RepoUrl = "https://github.com/wsy1357800504/Vigil";
    public const string DocsUrl = "https://wsy1357800504.github.io/Vigil/";
    public const string ReleasesUrl = "https://github.com/wsy1357800504/Vigil/releases";
    public const string IssuesUrl = "https://github.com/wsy1357800504/Vigil/issues";
    public const string LicenseUrl = "https://github.com/wsy1357800504/Vigil/blob/main/LICENSE";
    public const string LicenseName = "GNU General Public License v3.0（GPL-3.0）";
    public const string LicenseShort = "GPL-3.0";
    public const string LicenseSummary = "Guanlan Vigil 是自由软件：你可以依照自由软件基金会发布的 GNU 通用公共许可证第 3 版（GPL-3.0）使用、研究、修改和再分发本程序；分发本程序或其衍生作品时，必须同样以 GPL-3.0 许可开源并提供完整对应源代码；本程序不提供任何明示或暗示的担保。";
    public const string RepoNote = "公开仓库为源代码仓库，包含完整源码、README、docs/ 官方文档与 GPL-3.0 许可证；安装包与便携版请从 GitHub Releases 下载。公开仓库中的 Services/DeveloperKey.cs 为占位实现，不包含真实开发者密钥。";

    /// <summary>当前版本的更新亮点（欢迎页「本版亮点」与版本更新后首次启动的亮点页）</summary>
    public static readonly string[] CurrentHighlights =
    {
        "Guanlan Vigil 正式公开发行（dv1.2.0）：源代码、官方文档与 GPL-3.0 许可在 GitHub 仓库公开，完整版安装程序与便携精简版同步发布到 GitHub Releases。",
        "全部二级窗口与对话框跟随主窗口深浅色：默认深色下不再弹出浅色窗口，实时预览窗口与悬浮窗的原生标题栏 / 边框同步主题，对话框弹出时背景遮罩统一为自然压暗。",
        "「更新日志」独立成页并保留全部历史版本记录：当前版本为 dv1.2.0，历史工程版条目均标注「工程版」标签；「关于」页可一键跳转到更新日志。",
        "完整包含首次启动初始设置向导（紧凑窗口、手写体问候、默认深色与柔和渐变背景）、「关于」页开源许可与仓库信息、品牌化安装程序、两种预警模式、实时预览框选区域与 H.265 预览修复。"
    };

    /// <summary>各版本更新日志（最新版本在前；「更新日志」页展示）</summary>
    public static readonly ChangelogEntry[] Changelog =
    {
        new()
        {
            Version = "dv1.2.0", Title = "公开发行版 · 二级窗口主题统一 · 独立更新日志页", IsCurrent = true,
            Summary = "Guanlan Vigil 首个公开发行版本（内部版本 1.2.0）：全部二级窗口主题与主窗口统一、独立更新日志页，保留全部历史版本记录并为工程版打上标签。",
            Items = new[]
            {
                "Guanlan Vigil 正式公开发布：源代码、官方文档与 GPL-3.0 许可在 GitHub 仓库公开，完整版安装程序与便携精简版同步发布到 GitHub Releases。",
                "二级窗口主题统一：添加 / 编辑任务、实时预览窗口、实时检测任务编辑、设备扫描、快捷键录制、恢复密钥、删除确认、设置密码、证据包导出 / 打开等全部对话框显式使用与主窗口一致的主题，修复默认深色主题下弹出浅色对话框的问题；主窗口切换为浅色或深色后同步生效。",
                "实时预览窗口与悬浮窗的原生标题栏、窗口边框也随应用主题切换；对话框弹出时的背景遮罩统一为半透明黑色（30%），不再出现深色界面被遮成灰白色或配浅色标题栏的情况。",
                "新增独立「更新日志」页面（左侧导航栏单独一栏），按版本汇总各版本的更新与修复记录，当前版本以「当前版本」徽标高亮，历史工程版条目均标注「工程版」标签；「使用说明」与「关于」页不再包含更新日志，可在「关于」页一键跳转到更新日志。",
                "完整包含此前全部功能：首次启动初始设置向导（紧凑窗口、手写体问候、默认深色与柔和渐变背景）、「关于」页开源许可与仓库信息、品牌化安装程序、两种预警模式、实时预览框选区域与 H.265 预览修复。"
            }
        },
        new()
        {
            Version = "dv1.0.8-Engineering", Title = "二级窗口主题统一 · 独立更新日志页", Tag = "工程版",
            Summary = "所有二级窗口与对话框跟随主窗口深浅色；更新日志从使用说明与关于页独立成页。",
            Items = new[]
            {
                "二级窗口主题统一：添加 / 编辑任务、实时预览窗口、实时检测任务编辑、设备扫描、快捷键录制、恢复密钥、删除确认、设置密码、证据包导出 / 打开等全部对话框显式使用与主窗口一致的主题，修复默认深色主题下弹出浅色对话框的问题；主窗口切换为浅色或深色后同步生效。",
                "实时预览窗口与悬浮窗的原生标题栏、窗口边框也随应用主题切换为深色或浅色，不再出现深色界面配浅色标题栏。",
                "新增独立「更新日志」页面（左侧导航栏单独一栏），按版本汇总各版本的更新与修复记录，当前版本以徽标高亮；「使用说明」与「关于」页不再包含更新日志，可在「关于」页一键跳转到更新日志。",
                "其余功能与 dv1.0.7-Engineering 保持一致：首次启动初始设置向导（紧凑窗口、手写体问候、默认深色与柔和渐变背景）、「关于」页开源许可与仓库信息、品牌化安装程序、两种预警模式、实时预览框选区域与 H.265 预览修复。"
            }
        },
        new()
        {
            Version = "dv1.0.7-Engineering", Title = "初始设置向导 · 开源信息 · 品牌化安装程序", Tag = "工程版",
            Summary = "现代风格初始设置向导、默认深色主题、紧凑窗口与手写体问候、关于页开源信息、全英文命名。",
            Items = new[]
            {
                "首次启动初始设置向导（6 步）：欢迎、外观、基础偏好、功能导览、隐私与开源、完成；默认使用深色主题（可主动切换浅色），背景为柔和深蓝灰渐变；窗口 840×556 紧凑布局，「你好」使用中文手写风格字体（华文行楷，缺失时回退方正舒体 / 楷体）；向导显示期间不显示主窗口。",
                "版本更新后首次启动只展示本版「更新亮点」页，不重复完整向导；「关于」页可重新打开完整配置向导。",
                "「关于」页新增 GPL-3.0 开源许可说明、GitHub 仓库、官方文档、Releases、Issues、许可证全文链接与第三方组件许可。",
                "全新品牌化安装程序 UI：自绘欢迎页、专属侧栏插画、浅色 / 深色背景与品牌完成页。",
                "应用显示名称、快捷方式、安装目录与安装包文件名全部改为英文（Guanlan Vigil / Vigil Dev Team / dv1.0.x-Engineering）。"
            }
        },
        new()
        {
            Version = "dv1.0.6-Engineering", Title = "向导不提前弹出主窗口 · 背景提亮", Tag = "工程版",
            Summary = "初始设置向导显示期间不再显示主窗口，背景由接近纯黑改为柔和深蓝灰渐变。",
            Items = new[]
            {
                "初始设置向导显示期间隐藏主窗口，仅在向导完成、跳过或关闭后才显示主窗口。",
                "向导深色背景由接近纯黑调整为更柔和的深蓝灰渐变，卡片与分隔线同步提亮。",
                "向导窗口按系统 DPI 缩放，高分屏下尺寸与布局更协调。"
            }
        },
        new()
        {
            Version = "dv1.0.5-Engineering", Title = "初始设置向导 · 开源信息 · 英文命名", Tag = "工程版",
            Summary = "首次引入现代风格初始设置与版本更新亮点页，默认深色主题，应用与安装包统一英文命名。",
            Items = new[]
            {
                "首次引入现代风格初始设置向导（无系统标题栏、Mica / 亚克力外壳、大圆角卡片与 Fluent 控件）与版本更新亮点页。",
                "默认主题改为深色（可主动切换浅色）；初始设置窗口采用更紧凑的布局。",
                "「关于」页新增开源许可与仓库信息；全部界面品牌、快捷方式、目录与安装包改为英文名。"
            }
        },
        new()
        {
            Version = "dv1.0.4-Engineering", Title = "两种预警模式 · 降低误判 · 实时预览框选区域", Tag = "工程版",
            Summary = "新增智能动作识别与人员进入识别两种预警模式，优化危险动作识别，实时预览可直接框选检测区域。",
            Items = new[]
            {
                "新增两种预警模式：① 智能动作识别（翻越越界、打架冲突、人员跌倒、攀爬、快速奔跑、徘徊滞留、人群聚集、人员进入 / 离开、抛掷物品）；② 人员进入识别（有人进入检测区域即触发，稳定且误报少）。",
                "危险动作识别优化、降低误判：过滤过小 / 异常框，要求多帧与时间窗口持续成立。",
                "实时预览支持在画面上框选检测区域与清除区域，顶部可快速切换预警模式与预警选项，「更多预警设置…」打开完整编辑窗口；任务编辑窗口新增「写入报警信息」开关。",
                "修复实时预览偶发花屏（H.265 缺参考帧灰屏 / 绿色块）：高优先级读帧线程、全链路复用缓冲、坏帧丢弃与自动重连。"
            }
        },
        new()
        {
            Version = "dv1.0.3-Engineering", Title = "实时预览花屏修复 · 读帧与性能优化", Tag = "工程版",
            Summary = "双缓冲显示与独立读帧线程修复预览花屏、撕裂与延迟，并显著降低 CPU 占用。",
            Items = new[]
            {
                "卡片缩略图与实时预览窗口改用双缓冲位图，修复实时预览花屏与撕裂。",
                "RTSP 新增独立读帧线程，始终处理最新一帧；丢弃不稳定半帧 / 灰帧与解码坏帧。",
                "限制 OpenCV 并行线程数（2–4 线程），1440p 主码流叠加人员 / 行为检测时 CPU 占用约由 9 个核心降至约 3–4 个核心。"
            }
        },
        new()
        {
            Version = "dv1.0.2-Engineering", Title = "实时预览横屏放大 · 主/子码流切换", Tag = "工程版",
            Summary = "实时预览升级为独立横屏窗口，支持缩放、置顶与主 / 子码流一键切换。",
            Items = new[]
            {
                "实时预览改为独立横屏窗口：按摄像头原始比例显示，支持 100%–400% 缩放、适应窗口、双击放大与置顶。",
                "任务卡片与预览窗口均可切换主码流 101（高清）/ 子码流 102（流畅），运行中切换自动重连并保存到任务配置。",
                "自本版本起，未特别说明的构建统一标注为 Engineering 版。"
            }
        },
        new()
        {
            Version = "dv1.0.1-insider1.0", Title = "实时检测（海康）· 行为判定 · 报警信息", Tag = "内测版",
            Summary = "新增海康 RTSP 实时检测分区、人员行为判定、报警信息板块、网段扫描与时间水印。",
            Items = new[]
            {
                "新增「实时检测」分区（海康 RTSP）：多任务并行、批量管理，可与屏幕监控、摄像头监控任务同时运行。",
                "新增人员行为判定（10 类动作，可调灵敏度、滞留秒数与警戒线位置）与「报警信息」板块。",
                "实时检测时间水印：联网且可读取摄像头时间时标注 NT，断网回退电脑时间并标注 LT，截图与视频同步标注。",
                "新增 IP 网段批量添加与设备扫描（只读探测端口与 HTTP 指纹）；安装向导支持自选安装路径。"
            }
        },
        new()
        {
            Version = "dv1.0.0", Title = "首个版本", Tag = "内测版",
            Summary = "屏幕监控、事件历史与证据包导出等基础功能。",
            Items = new[]
            {
                "屏幕监控：框选矩形 / 多边形检测区域与时间区域，支持检测人（离线 AI）或检测物体移动（轻量剪影）。",
                "触发截图 / 短视频、时间条、持续录像与间隔抓拍、隐私遮挡、画面静止 / 断流提醒、事件历史、内置播放器与 ZIP 证据包导出。",
                "系统托盘、开机自启、悬浮窗、全局快捷键与偏好设置。"
            }
        }
    };

    /// <summary>欢迎向导「功能导览」页的功能卡片（FullOnly=true 的卡片在便携精简版中隐藏）</summary>
    public static readonly (string Icon, string Title, string Desc, bool FullOnly)[] TourFeatures =
    {
        ("\uE7F4", "屏幕监控", "框选检测区域与时间区域，检测人或检测物体移动；支持时间条、隐私遮挡、持续录像、画面冻结提醒与证据包导出。", false),
        ("\uE722", "摄像头监控（本机）", "本机 USB / 内置摄像头多任务并行，移动侦测或 AI 人形识别、低照度夜视增强、遮挡/离线提醒、多时段定时与开机自启。", true),
        ("\uE714", "实时检测（海康）", "标准 RTSP 实时预览：横屏比例可放大、主/子码流一键切换、在画面上直接框选检测区域；多任务并行且可与屏幕/摄像头任务同时运行。", true),
        ("\uE8EA", "两种预警模式", "① 智能动作识别：按需勾选翻越越界、打架冲突、人员跌倒、攀爬、抛掷物品等危险动作；② 人员进入识别：只要有人进入检测区域就触发，稳定且误报少。", false),
        ("\uEA8F", "报警信息", "统一汇总屏幕、摄像头、实时检测的行为报警与监测提醒（遮挡/离线/断流等），可按来源、类别、处理状态筛选并批量标记已处理或删除。", true),
        ("\uE81C", "历史与安全", "三类事件历史、内置播放器回放、行为标签筛选、证据包导出（普通 ZIP / 加密 .glvpkg）；完整版支持应用锁与 AES-256-GCM 本地加密。", false)
    };
}
