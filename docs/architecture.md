---
title: 架构概览
---

[← 返回文档中心](index.md)

# 架构概览

观澜 · Vigil 是一个单进程 WinUI 3 桌面应用（.NET 8，x64 自包含），所有处理都在本机完成。本文概览模块划分、数据流、性能设计与扩展点。

## 目录与模块

```text
Guanlan/
├─ App.xaml.cs                 应用入口：全局状态、Store、LiveEngine、报警记录、快捷键、安全流程
├─ MainWindow.xaml(.cs)        主窗口、导航（屏幕监控/摄像头监控/实时检测/报警信息/事件历史/偏好设置/帮助/关于）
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
│  ├─ EvidenceExporter.cs      证据包导出
│  └─ AutoStart.cs             开机自启
├─ Native/                     Win32：屏幕捕获（ScreenCapture）、区域选择器（RegionSelector）、托盘（TrayIcon）
└─ UI/                         各页面（TasksPage/CameraPage/LivePage/AlarmPage/HistoryPage/SettingsPage/
                               HelpPage/AboutPage/FloatingWindow）与编辑对话框（TaskEditorDialog、
                               CameraTaskEditorDialog、LiveTaskEditorDialog、LiveScanDialog、BehaviorPanel 等）
```

## 三类监控引擎

| 引擎 | 并发模型 | 互斥关系 |
| --- | --- | --- |
| 屏幕监控 `MonitorEngine` | 单任务；后台线程抓取检测区域画面 | 启动屏幕任务会停止运行中的摄像头任务；不影响实时检测 |
| 摄像头监控 `CameraEngine` + `CameraTaskWorker` | 多任务并行；每个任务独立线程采集本机摄像头 | 启动摄像头任务会停止屏幕任务；同一物理摄像头只允许一个任务占用；不影响实时检测 |
| 实时检测 `LiveEngine` + `LiveTaskWorker` | 多任务并行；每个任务独立线程拉取 RTSP 流 | 与屏幕、摄像头任务完全独立，可任意同时运行 |

`App.StopActive()` 会在停止主监控时一并停止实时检测任务；`LiveEngine.Dispose()` 在退出时后台释放所有连接。

### 实时检测工作线程（LiveTaskWorker）

1. 通过 OpenCV `VideoCapture` + FFmpeg 后端打开 RTSP（可配置 TCP / UDP），失败时进入重试 / 离线提醒流程。
2. 每帧依次进行：原始帧读取 → 工作帧缩放（≤ 480×360）→ 人员 AI 推理（受限流控制，约 0.42 秒间隔）→ 行为分析 → 遮挡 / 离线判定 → 水印绘制（时间 + NT/LT）→ 预览输出（≤ 360×240，约 0.28 秒间隔）→ 录像环形缓冲 / 编码 → 触发处理（截图 / 短视频 / 历史 / 报警）。
3. 时间源协程：每 25 秒（LT）或 60 秒（NT）调用 `HikvisionClient.QueryDeviceTimeAsync` 只读校时，成功后记录本地时间偏移并标记 `NT`，失败回退 `LT`。

### 行为识别流水线（BehaviorAnalyzer）

- 输入：工作帧 BGR、人物框列表（归一化坐标）、启用类别位掩码、灵敏度、滞留秒数、警戒线百分比、时间戳。
- 步骤：更新已有轨迹（位置 / 速度 / 宽高比 / 底部位置 / 首次出现时间）→ 未匹配的框新建轨迹 → 根据最近帧关联 IoU 与运动距离（按帧间隔自适应）→ 在各轨迹与轨迹对上评估 10 类规则 → 输出 `BehaviorHit` 列表。
- 「抛掷物品」所需帧差小目标仅在启用该类别时计算并保留上一帧灰度图，降低多任务 CPU 占用。
- 屏幕、摄像头、实时检测三个引擎共用同一 `BehaviorAnalyzer` 实现，行为类别与标签统一由 `BehaviorFlags` / `BehaviorUtil` 定义。

## 性能设计要点

- **全局推理限流**：`LiveTaskWorker.AiGate` 为全局信号量，并发数 `max(1, min(2, CPU 逻辑核数/2))`，多任务同时运行时不会瞬间占满 CPU。
- **预览降频与位图复用**：工作线程约每 280 ms 生成一帧 360×240 预览；界面使用 `WriteableBitmap` 仅在收到新帧对象时写入并 `Invalidate`，避免重复拷贝同一帧。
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
