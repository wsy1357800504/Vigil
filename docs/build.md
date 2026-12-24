---
title: 从源码构建
---

[← 返回文档中心](index.md)

# 从源码构建

## 开发环境

- Windows 10 2004（19041）及以上 / Windows 11，x64
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Windows App SDK（WinUI 3）构建支持：随 `Microsoft.WindowsAppSDK` NuGet 包自动还原
- 打包（可选）：[Inno Setup 6](https://jrsoftware.org/isinfo.php)、7-Zip

主要 NuGet 依赖（见 `Guanlan.csproj`）：

| 包 | 版本 | 用途 |
| --- | --- | --- |
| `Microsoft.WindowsAppSDK` | 1.8.x | WinUI 3 界面与窗口能力 |
| `OpenCvSharp4` + `OpenCvSharp4.runtime.win` | 4.11.0.x | 图像处理、视频编码、DirectShow 摄像头采集、RTSP（FFmpeg）解码 |
| `NAudio` | 2.2.1 | 麦克风声音监测 |

模型文件位于 `Models/`：`person_detection_mediapipe.onnx`（OpenCV Zoo MediaPipe Person Detection，Apache-2.0）与 `anchors.txt`，随项目输出目录自动复制，不依赖外部网络或 GPU。

## 构建与发布

在仓库根目录（`Guanlan.csproj` 所在目录）打开 PowerShell：

```powershell
# 调试构建（完整版）
dotnet build Guanlan.csproj -c Debug -p:Platform=x64 -p:Edition=Full

# 发布完整版（自包含 win-x64）
dotnet publish Guanlan.csproj -c Release -p:Platform=x64 -p:Edition=Full -r win-x64 --self-contained true -o publish

# 发布便携精简版（Lite：仅屏幕监控、事件历史与证据包导出）
dotnet publish Guanlan.csproj -c Release -p:Platform=x64 -p:Edition=Lite -r win-x64 --self-contained true -o publish_lite
```

- 完整版与精简版通过 `-p:Edition=Full` / `-p:Edition=Lite` 区分；Lite 会定义 `LITE_EDITION` 编译常量，运行时 `App.IsLiteEdition` 为真。
- 项目已在 `CopyXamlResourcesToPublish` 目标中把 `Guanlan.pri`、`*.xbf` 等 WinUI 资源自动复制到发布目录，发布目录中应包含 `Guanlan.pri` 与根级及 `UI\` 下的 21 个 `.xbf` 文件（新增页面后请确认数量随之增加）。
- 切换完整版 / 精简版发布前，建议先删除 `obj\x64\Release`、`bin\x64\Release` 与旧发布目录，避免残留文件混淆。

## 发布目录补充文件

1. **VC++ x64 运行库（app-local）**：将以下 DLL 从 `C:\Windows\System32` 复制到发布目录（完整版与精简版都需要），保证未安装 VC++ 运行库的电脑也能启动：

   ```text
   concrt140.dll  msvcp140.dll  msvcp140_1.dll  msvcp140_2.dll
   msvcp140_atomic_wait.dll  msvcp140_codecvt_ids.dll  vccorlib140.dll
   vcruntime140.dll  vcruntime140_1.dll  vcruntime140_threads.dll  vcruntime140_cor3.dll
   ```

   > `vcruntime140_cor3.dll` 可从 .NET 8 WindowsDesktop 运行时目录（`%USERPROFILE%\.dotnet8\shared\Microsoft.WindowsDesktop.App\<版本>\`）复制。

2. **使用说明**：在发布目录放入 `使用说明.txt`（UTF-8，可带 BOM）。
3. 发布目录约 626 个文件（完整版，含看门狗程序 `GuanlanGuard.exe`）；便携精简版约 625 个文件（不含 `GuanlanGuard.exe`）。包含 .NET 8 与 Windows App SDK 自包含运行时、OpenCV 原生库、模型与资源，以及 `Guanlan.pri`、21 个 `.xbf`（根级与 `UI\` 下，含 `WelcomeWindow.xbf` 与 `ChangelogPage.xbf`）。
4. **看门狗**：`GuanlanGuard/` 为独立单文件自包含项目，发布命令：

   ```powershell
   dotnet publish GuanlanGuard\GuanlanGuard.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=none -o GuanlanGuard\publish
   ```

   将 `GuanlanGuard\publish\GuanlanGuard.exe` 复制到完整版发布目录。

## 制作安装程序（Inno Setup）

安装包由 Inno Setup 6.7 脚本生成，采用品牌化向导界面（`WizardStyle=modern dynamic windows11 includetitlebar`，浅色 / 深色自适应）：

- 自绘欢迎页（`CreateCustomPage(wpWelcome, ...)`）：品牌横幅图、双列功能亮点与 GPL-3.0 仓库说明；
- 专属侧栏插画（`WizardImageFile`）、浅色 / 深色背景插画（`WizardBackImageFile` / `WizardBackImageFileDynamicDark`）与应用图标；
- `[Messages]` 中文化安装完成页文案，仍保留「选择目标位置」页（`DisableDirPage=no`）。

关键配置如下（完整脚本见发行版内的 `Guanlan_eng.iss`）：

```ini
#define MyAppName "Guanlan Vigil"
#define MyAppVersion "dv1.2.1"
#define MyAppPublisher "Vigil Dev Team"
#define MyAppExeName "Guanlan.exe"

[Setup]
AppId=固定 GUID（按 Inno Setup 语法用双大括号包裹，沿用 dv1.2.0 的 AppId，新版本覆盖升级旧版本）
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
VersionInfoVersion=1.2.1.0
DefaultDirName=F:\GuanlanVigil
DisableDirPage=no
UsePreviousAppDir=yes
PrivilegesRequired=admin
OutputBaseFilename=GuanlanVigil_Setup_dv1.2.1
WizardStyle=modern dynamic windows11 includetitlebar
DisableWelcomePage=yes
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Files]
Source: "publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
```

- 安装包文件名使用英文（`GuanlanVigil_Setup_dv1.2.1.exe`），默认目录 `F:\GuanlanVigil`，可在向导中自选路径；固定 AppId 覆盖升级旧版本（`PrivilegesRequired=admin`，`[Run]` 中执行 `GuanlanGuard.exe --install "{app}\Guanlan.exe"` 注册看门狗隐藏计划任务，`PrepareToInstall` 中停止旧服务 / 旧计划任务 / 旧守护进程并迁移卸载旧版，`[UninstallRun]` 中执行 `GuanlanGuard.exe --uninstall` 清理任务与旧服务）。
- 看门狗不再注册为 Windows 服务，改为任务计划程序中的隐藏任务 `\Microsoft\Windows\GuanlanVigil\Guard`（`Hidden=true`、SYSTEM 身份、最高权限、开机与登录触发器 + 每分钟重复触发兜底、`IgnoreNew`）；该位置不在火绒启动项管理的「启动项」「服务项」「计划任务」列表中显示。`GuanlanGuard.exe` 同时支持 `--daemon`（守护循环）、`--install`、`--uninstall`，并兼容清理旧版 `GuanlanVigilGuard` Windows 服务。
- 静默安装可用参数：`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR="目标目录" /TASKS="desktopicon"`。
- 便携精简版压缩包：把 `publish_lite` 复制为 `GuanlanVigil_PortableLite` 文件夹后，在上级目录执行 `7z a -tzip -mx=5 -mmt=on GuanlanVigil_PortableLite_dv1.2.1.zip GuanlanVigil_PortableLite`。
- 发布到 **Gitee Releases（优先，https://gitee.com/wsy1357800504/waking-vigil/releases）** 与 **GitHub Releases（回退，https://github.com/wsy1357800504/Vigil/releases）** 时，同时上传安装包、便携精简版压缩包与 `SHA256SUMS.txt`；正式版（如 `dv1.2.1`）创建为正式发行版（非 prerelease），Insider 版本（如 `dv1.2.1-insider1.0`）标记为预发布（prerelease）。Gitee 单个附件上限 100 MB，超过时使用 `.001` / `.002` 分卷（`split` / 7-Zip 分卷）上传，更新器会自动下载合并并校验 SHA-256。

## 测试

仓库历史开发过程中使用了独立的控制台测试工程验证以下内容（位于开发者本地，不随仓库发布）：

- 安全与加密回归测试（密码 / 恢复密钥 / TOTP / 加密容器 / 证据包等 91 项用例）；
- ClassIsland 课表解析测试（当天课表选择、多周轮换、预定课表覆盖、禁用课程折叠、课间 / 放学判定等 13 项用例）；
- 行为检测：10 类行为的中文标签映射、各类行为触发用例、RTSP 地址 URL 编码与密码隐藏、ISAPI 时间解析与 IPv4 校验；
- 实时引擎：真实海康摄像头 RTSP 拉流、H.265 预览帧输出、NT 时间源读取、非阻塞停止；
- 界面：初始设置向导各步骤与主题切换、更新日志页与「工程版」标签、二级窗口与对话框深浅色一致性、关于页链接、品牌化安装向导界面；
- 摄像头多任务与多时段、低照度增强、打包产物（`.pri`、`.xbf`）完整性等检查。

## 关于开发者密钥

`Services/DeveloperKey.cs` 在公开仓库中是**无效占位实现**（`SecretBase32` 为全 `A`，`DevRecoveryKeyRaw` 为占位串），仅用于编译通过。如需使用开发者应急解锁（TOTP / 开发者恢复密钥），请在本地构建前将其替换为自己私密保存的真实密钥材料，并**不要**提交回公开仓库。

下一步：[架构概览](architecture.md) · [版本记录](changelog.md)
