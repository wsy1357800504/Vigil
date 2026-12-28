---
title: 架构概览
---

[← 返回文档中心](index.md)

# 架构概览

Guanlan Vigil 是一个单进程 WinUI 3 桌面应用（.NET 8，x64 自包含），所有处理都在本机完成。本文概览模块划分、数据流、性能设计、界面主题与扩展点。

## 目录与模块

```text
Guanlan/
├─ App.xaml / App.xaml.cs      应用入口：全局状态、Store、LiveEngine、报警记录、快捷键、安全流程、主题外观与初始设置触发
├─ MainWindow.xaml(.cs)        主窗口、导航（屏幕监控/摄像头监控/实时检测/报警信息/事件历史/偏好设置/使用说明/更新日志/关于）与标题栏全局开关
├─ Models/Models.cs            数据模型：BehaviorFlags/BehaviorUtil、MonitorTask、CameraTask、LiveTask、
│                               TriggerEvent、AlarmRecord、AppSettings 等
├─ Core/
│  ├─ MonitorEngine.cs         屏幕监控引擎（单任务）：抓屏、检测、触发、截图/录像、行为检测
│  ├─ CameraEngine.cs          摄像头任务管理器（多任务并行）
│  ├─ CameraTaskWorker.cs      单个摄像头任务工作线程（采集、检测、录像、行为检测）
│  ├─ LiveEngine.cs            实时检测：LiveEngine 管理器 + LiveTaskWorker（RTSP 拉流、预览、行为、录像、校时）
│  ├─ BehaviorAnalyzer.cs      多目标跟踪与 10 类行为启发式判定
│  ├─ CameraSupport.cs         摄像头绘制（CameraOverlay.DrawTimestamp 等）
│  ├─ Detectors.cs             离线人物 AI 推理（PersonDetectorAi）、变化检测
│  ├─ Imaging.cs / TimeOverlay.cs / PrivacyRedactor.cs / LowLightEnhancer.cs / CameraSoundMonitor.cs
├─ Services/
│  ├─ AppPaths.cs              路径、Store（JSON 加密存储、任务/历史/报警 CRUD 与事件、自动清理）
│  ├─ Hikvision.cs             海康 ISAPI 只读校时（HikvisionClient）与网段扫描（NetworkScanner）
│  ├─ SecurityService.cs       应用锁、密码/恢复密钥/TOTP 验证、受管文件与清理
│  ├─ VaultCrypto.cs / SecureFiles.cs / Totp.cs / DeveloperKey.cs
│  ├─ ProjectInfo.cs           项目链接、GPL-3.0 开源信息、当前版本亮点与全部历史更新日志数据（ChangelogEntry）
│  ├─ EvidenceExporter.cs      证据包导出
│  └─ AutoStart.cs             开机自启
├─ Native/                     Win32：屏幕捕获（ScreenCapture）、区域选择器（RegionSelector）、托盘（TrayIcon）
└─ UI/                         各页面（TasksPage/CameraPage/LivePage/AlarmPage/HistoryPage/SettingsPage/
                               HelpPage/ChangelogPage/AboutPage、WelcomeWindow 初始设置向导、FloatingWindow、
                               LivePreviewWindow 独立实时预览窗口）与编辑对话框（TaskEditorDialog、
                               CameraTaskEditorDialog、LiveTaskEditorDialog、LiveScanDialog、BehaviorPanel 等）
```

### 界面主题与入口流程

- **主题**：`AppSettings.ThemeMode` 默认 `"Dark"`（旧数据中的 `"System"` 或无效值读取时统一迁移为深色），仅主动选择 `"Light"` 时使用浅色。`App.PreferredTheme` 给出 `ElementTheme`；`MainWindow.RootGrid.RequestedTheme`、`FloatingWindow.Root`、`WelcomeWindow.Root` 与 `LivePreviewWindow._root` 均显式设置主题并同步原生标题栏 / 边框（DWM 深色属性）。
- **对话框主题**：`ContentDialog` 位于独立弹出层，不会自动继承主窗口元素的主题。全部对话框统一通过 `Ui.ShowThemedAsync()` 显示：补齐 `XamlRoot`、设置 `RequestedTheme = Ui.DialogTheme`，并在 `Opened` 时把弹出层中 WinUI 默认的浅色遮罩 Rectangle 替换为半透明黑色（30%）。`Ui.SetLight()` 原地修改调色板画刷颜色，已打开的实时预览窗口持有的画刷引用会同步刷新。
- **初始设置**：`App.MaybeShowWelcome()` 在首次使用（`OnboardingCompleted=false`）时显示 6 步完整向导，版本变化时只显示「更新亮点」页，向导显示期间隐藏主窗口，关闭后再显示；`ProjectInfo.CurrentHighlights` 提供当前版本亮点，`ProjectInfo.Changelog` 同时驱动「更新日志」页（当前版本以「当前版本」徽标显示，历史工程版 / 内测版通过 `Tag` 显示标签）。
- **主题切换**：主窗口主题变化后 `App.ApplyAppearance(reloadPage: true)` 重建当前页面（代码侧画刷与 `ThemeResource` 一致刷新），并同步悬浮窗 / 实时预览窗口与系统托盘外观。

## 教室监控 · 内容检测引擎（ContentEngine）

- `ContentEngine` / `ContentEngine.Worker` 与 `CameraEngine` 并列：内容检测任务按 `CheckIntervalSeconds` 周期运行；每次检查读取前台窗口标题、进程名，并在需要时对全屏截图执行 Windows 自带 OCR（`Windows.Media.Ocr`，中文语言包），匹配窗口标题 / 进程名 / 浏览器地址栏 URL / OCR 文字中的网站或软件黑名单，并按 `RecognitionMode`（规则判定 / 规则+定时 OCR / 联网 AI 视觉接口）判断疑似娱乐网站。
- 命中时保存屏幕截图到 `内容检测\截图\任务名\`，并在后台线程用 OpenCV `VideoCapture` 打开任务摄像头（自带或联动摄像头检测任务的参数）写入 `内容检测\录像\任务名\*.mp4`（离开命中后延时停止、有最长时长限制）；事件写入 `content_history.json` 与 `alarms.json`（来源 `content`）。
- 并发约束：内容检测与屏幕监控互斥（启动一方会停止另一方），可与摄像头检测、实时检测同时运行；摄像头检测可与所有功能同时运行（同一物理摄像头仍互斥）。
- 定时：内容检测 / 摄像头检测 / 实时检测 / 屏幕监控共用 `HolidayService.IsScheduleDayAllowed` 判定——法定放假日按该时段 `HolidayRun` 选项（默认不运行），调休补班日按工作日处理；`App` 启动时把该函数注入 `ScheduleHoliday.DayAllowed` 供 `CameraSchedulePeriod.IsInWindow` 使用。

## 法定节假日、上课期间不检测、检查更新与看门狗

- `HolidayService`：内置 2026–2027 节假日表 + `数据\holidays.json` 缓存（jsDelivr 优先、GitHub API content 兜底）；`数据\holiday_overrides.json` 保存手动修正；`App` 启动后台刷新。
- `ClassIslandService` / `ClassIslandTimetable`：上课期间不检测。自动检索本机 ClassIsland（运行进程 → 注册表 `classisland` 协议关联 → `%APPDATA%\ClassIsland\Data` 与常见安装目录 → 手动指定 `AppSettings.ClassIslandDir`），只读 `Settings.json` 与 `Profiles`（支持 `data` 子目录与集控档案 `_management-profile.json`）；`ClassIslandTimetable` 复刻当天课表选择（预定课表 `OrderedSchedules`、临时课表、课表群、多周轮换、禁用课程折叠）与当前时间点判定，返回上课中 / 课间 / 未到上课时间 / 已放学 / 今日无课表与下节课程。`ClassIslandService.ShouldPauseDetection()` 带 2.5 秒缓存；开启 `PauseDetectionDuringClass` 且当前上课时，`MonitorEngine`、`CameraTaskWorker`、`LiveTaskWorker`、`ContentEngine` 在检测入口仅保持预览（或跳过本轮检测），不触发、不截图、不录像、不提醒；恢复时软重置分析器避免跨段误报。
- `UpdateService`：请求 GitHub Releases（`api.github.com/repos/wsy1357800504/Vigil/releases`）比对发行版与版本号（自 dv1.2.2 起仅使用 GitHub，不再访问 Gitee）；通道过滤（stable 仅正式版，insider 含 insider 预发布）；`VersionKey` 负责版本比较；`DownloadInstallerAsync` 下载安装包到 `%TEMP%\GuanlanVigilUpdate` 并按 `SHA256SUMS.txt` 校验。
- `DownloadChannel`（dv1.2.2 新增）：安装包下载渠道定义与加速换链。检查更新始终直连 GitHub，仅下载按用户所选渠道进行：加速下载节点（ClassSoftwareHub 项目组的 Vigil 专用加速通道，`/auth` 换取限时签名直链，内存缓存票据、过期自动重换）、GitHub 直连（兜底，任何渠道失败自动回退）、公共镜像前缀拼接与自定义前缀；`SHA256SUMS.txt` 始终经 GitHub 直链获取，保证跨渠道完整性校验。
- `ExitGuardDialog` / `ExitGuardWindow`：退出与卸载验证（复用 `SecurityService.VerifyCredential` 的密码 / 恢复密钥 / TOTP）；`Guanlan.exe --verify-exit-guard` 供卸载程序调用，`数据\exit_guard.flag` 记录是否开启。
- `GuardService` 与独立程序 `GuanlanGuard.exe`：隐藏计划任务 `\Microsoft\Windows\GuanlanVigil\Guard`（Hidden=true、SYSTEM 身份、最高权限、BootTrigger + LogonTrigger 并每分钟重复触发兜底、IgnoreNew；`WTSQueryUserToken` + `CreateProcessAsUser` 在活动会话以 High 优先级启动 `Guanlan.exe --minimized`）；不再注册为 Windows 服务，安装时清理旧版 `GuanlanVigilGuard` 服务。主程序退出前写入 `C:\ProgramData\GuanlanVigilGuard\allow_exit.flag`，看门狗消费后不重启；`no_autostart.flag` 控制开机是否自动拉起；未登录时会持续重试拉起；任务管理器「描述」由 csproj `AssemblyTitle` 自定义为「教室监控」。`GuardService.IsServiceInstalled()` 通过 `TaskCache\Tree\Microsoft\Windows\GuanlanVigil\Guard`（或旧服务注册表项）判断看门狗是否已安装。
- **监控窗按钮**：`App.ShowMonitorWindowForTask(kind, taskId)` 供任务卡片「监控窗」按钮调用；摄像头任务通过 `CameraEngine.PromoteToPrimary(taskId)` 把该任务设为主任务以切换监控窗预览；`FloatingWindow` 每 250ms 刷新状态并显示「上课中 · 暂停检测」。

## 三类监控引擎

| 引擎 | 并发模型 | 互斥关系 |
| --- | --- | --- |
| 屏幕监控 `MonitorEngine` | 单任务；后台线程抓取检测区域画面 | 与内容检测互斥；与摄像头检测、实时检测可同时运行 |
| 摄像头检测 `CameraEngine` + `CameraTaskWorker` | 多任务并行；每个任务独立线程采集本机摄像头 | 与其他功能可同时运行；同一物理摄像头只允许一个任务占用 |
| 内容检测 `ContentEngine` | 多任务并行；按检查间隔读取前台窗口 / OCR / 联网 AI | 与屏幕监控互斥；与摄像头检测、实时检测可同时运行 |
| 实时检测 `LiveEngine` + `LiveTaskWorker` | 多任务并行；每个任务独立线程拉取 RTSP 流 | 与屏幕、摄像头、内容检测完全独立，可任意同时运行 |

`App.StopActive()` 会在停止主监控时一并停止实时检测任务；`LiveEngine.Dispose()` 在退出时后台释放所有连接。

### 实时检测工作线程（LiveTaskWorker）

1. 通过 OpenCV `VideoCapture` + FFmpeg 后端打开 RTSP（可配置 TCP / UDP），失败时进入重试 / 离线提醒流程；**独立高优先级读帧线程**以摄像头帧率持续读空流并只保留最新一帧，处理线程等待新帧后再处理，避免 AI 推理或写盘期间缓冲堆积造成丢帧、花屏与延迟。读帧与处理全链路复用帧缓冲，减少大对象 GC 停顿。
2. 每帧依次进行：原始帧读取（校验并丢弃解码灰屏 / 绿色坏帧，连续损坏时自动重连获取新关键帧，连接初期丢弃前 2 帧不稳定半帧）→ 工作帧缩放（≤ 480×360）→ 预警判定（**人员进入识别**：只要检测区域出现人员即触发；**智能动作识别**：人员 AI 推理 + 行为分析）→ 遮挡 / 离线判定 → 水印绘制（时间 + NT/LT）→ 预览输出（≤ 360×240，约 0.28 秒间隔）→ 录像环形缓冲 / 编码 → 触发处理（截图 / 短视频 / 历史 / 报警记录可选）。
3. 时间源协程：每 25 秒（LT）或 60 秒（NT）调用 `HikvisionClient.QueryDeviceTimeAsync` 只读校时，成功后记录本地时间偏移并标记 `NT`，失败回退 `LT`。
4. OpenCV 并行线程数限制为 2–4 线程；实时预览处理帧率上限约 20 帧/秒，预览位图采用双缓冲（`PreviewImageBinder`），每帧写入后台位图后再切换 `Image.Source`，避免撕裂 / 花屏。
5. 实时预览的检测区域（ROI）与预警模式 / 预警选项（提示音、系统通知、写入报警信息）可在独立预览窗口（`LivePreviewWindow`）中直接调整并保存到任务；截图 / 录像 / 预录帧叠加黄色 ROI 区域框。

### 行为识别流水线（BehaviorAnalyzer）

- 输入：工作帧 BGR、人物框列表（归一化坐标）、启用类别位掩码、灵敏度、滞留秒数、警戒线百分比、时间戳。
- 步骤：更新已有轨迹（位置 / 速度 / 宽高比 / 底部位置 / 首次出现时间）→ 未匹配的框新建轨迹 → 根据最近帧关联 IoU 与运动距离（按帧间隔自适应）→ 在各轨迹与轨迹对上评估 10 类规则（过滤过小 / 异常框，进入需连续 3 次稳定检出，跌倒 / 奔跑 / 打架 / 翻越 / 攀爬 / 聚集 / 抛掷均要求多帧与时间窗口持续成立）→ 输出 `BehaviorHit` 列表。
- 「抛掷物品」所需帧差小目标仅在启用该类别时计算并保留上一帧灰度图，降低多任务 CPU 占用。
- 屏幕、摄像头、实时检测三个引擎共用同一 `BehaviorAnalyzer` 实现，行为类别与标签统一由 `BehaviorFlags` / `BehaviorUtil` 定义。

## 性能设计要点

- **全局推理限流**：`LiveTaskWorker.AiGate` 为全局信号量，并发数 `max(1, min(2, CPU 逻辑核数/2))`，多任务同时运行时不会瞬间占满 CPU。
- **预览降频与双缓冲位图**：工作线程约每 280 ms 生成一帧 360×240 预览；界面使用双缓冲 `WriteableBitmap`，每帧写入后台缓冲后切换显示，避免重复拷贝同一帧及原地改写导致的花屏 / 撕裂。
- **界面刷新合并**：`LivePage` 将短时间内的多次状态事件合并为一次卡片重建；签名未变化时只更新工具栏与预览。
- **非阻塞停止**：`LiveEngine.Stop/StopAll/Start` 将旧 worker 的释放放到线程池，界面调用立即返回；退出时最多等待约 3.5 秒。
- **录像降载**：实时检测录像分辨率上限 960×540、约 10 fps；屏幕视频 640 长边、5 fps；摄像头视频 960 长边、10 fps。

## 存储与数据流

- `AppPaths` 统一管理路径；`Store` 负责 JSON 读写、lite 版本数据屏蔽与自动清理。
- 事件触发链路：引擎保存截图 / 视频 → 写入对应历史（`history.json` / `camera_history.json` / `live_history.json`）→ 触发 `App` 事件 → `App.RecordAlarm` 生成 `AlarmRecord` 写入 `alarms.json` → 通知 UI 刷新。
- 加密存储：启用应用锁后，JSON 与媒体文件由 `SecureFiles` / `VaultCrypto` 以 AES-256-GCM 处理；`SecurityService.EnumerateManagedFiles` 的受管根目录包含屏幕截图 / 录像、摄像头、`实时检测` 等目录，清理任务时可按受管范围删除。

## 扩展点：接入其他品牌摄像头

实时检测的厂商相关逻辑集中在两处，接入新品牌时可在此基础上扩展：

1. **取流地址**：`LiveTask` 的 `RtspUrl` 目前按海康标准通道路径 `Streaming/Channels/{channel}` 构造（账号密码 URL 编码，`MaskedRtspUrl` 隐藏密码）。新品牌可在任务模型中加入厂商 / 协议字段并生成各自的 RTSP / ONVIF 地址。
2. **只读校时**：`HikvisionClient.QueryDeviceTimeAsync` 实现 ISAPI `/ISAPI/System/time`（Digest）与 HTTP `Date` 回退；`LiveEngine` 中 `MaybeScheduleTimeSync` 按时间源调用它，新品牌可扩展各自的校时实现。
3. 网段扫描结果中的设备指纹（`NetworkScanner`）也可按品牌追加识别规则。

下一步：[从源码构建](build.md) · [版本记录](changelog.md)


## 课表值守与存储治理（dv1.2.3-insider1.0 新增）

### 课表值守
- 依赖 ClassIslandTimetable 服务读取本机 ClassIsland 课表档案（Profiles\*.json 与 Settings.json），汇总今日有效时段（上课 / 课间 / 其它）。
- ClassIslandDuty 服务按当前时刻判定是否应处于值守状态：上课（含每节课开始前 DutyStopBeforeClassMinutes 分钟提前停止）暂停；课间与放学（最后一节课结束后延迟 DutyStartAfterSchoolMinutes 分钟）自动值守；未检测到课表或当日无课时全天值守。
- CameraEngine 与 ContentEngine 的 CheckSchedules 中接入 HandleTimetableDuty，仅在状态变化时启动 / 停止任务，避免频繁重复操作；与「定时自动开始 / 停止」互斥，课表值守优先。

### 存储治理
- RunCleanup 中新增 IsLocked 字段判定：锁定的重要事件及其媒体文件不参与自动清理。
- 新增 CleanupMaxTotalMB 媒体文件总容量上限，超出时按文件时间从旧到新兜底清理（跳过已锁定文件）。
- 原有 KeepDays（保留天数）与 MaxFilesPerTask（每任务最大文件数）继续生效。
