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
- 项目已在 `CopyXamlResourcesToPublish` 目标中把 `Guanlan.pri`、`*.xbf` 等 WinUI 资源自动复制到发布目录，发布目录中应包含 `Guanlan.pri` 与根级及 `UI\` 下的 `.xbf` 文件。
- 切换完整版 / 精简版发布前，建议先删除 `obj\x64\Release`、`bin\x64\Release` 与旧发布目录，避免残留文件混淆。

## 发布目录补充文件

1. **VC++ x64 运行库（app-local）**：将以下 DLL 从 `C:\Windows\System32` 复制到发布目录（完整版与精简版都需要），保证未安装 VC++ 运行库的电脑也能启动：

   ```text
   concrt140.dll  msvcp140.dll  msvcp140_1.dll  msvcp140_2.dll
   msvcp140_atomic_wait.dll  msvcp140_codecvt_ids.dll  vccorlib140.dll
   vcruntime140.dll  vcruntime140_1.dll  vcruntime140_threads.dll
   ```

2. **使用说明**：在发布目录放入 `使用说明.txt`（UTF-8，可带 BOM）。
3. 发布目录约 615 个文件：包含 .NET 8 与 Windows App SDK 自包含运行时、OpenCV 原生库、模型与资源。

## 制作安装程序（Inno Setup）

安装包由 Inno Setup 6 脚本生成，关键配置如下：

```ini
#define MyAppName "观澜 · Vigil"
#define MyAppVersion "dv1.0.1-insider1.0"
#define MyAppExeName "Guanlan.exe"

[Setup]
AppName={#MyAppName}
AppVersion={#MyAppVersion}
; AppId 使用固定的 GUID 常量，升级安装时可正确识别同一应用
DefaultDirName=F:\观澜 dv1.0.1
DisableDirPage=no
UsePreviousAppDir=yes
PrivilegesRequired=lowest
OutputBaseFilename=GuanlanVigil_Setup_{#MyAppVersion}

[Files]
Source: "publish\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs
```

- 安装包文件名使用英文（`GuanlanVigil_Setup_dv1.0.1-insider1.0.exe`），默认目录 `F:\观澜 dv1.0.1`，与旧版 dv1.0.0 并存不覆盖。
- 静默安装可用参数：`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR="目标目录"`。
- 便携精简版压缩包：在 `publish_lite` 的上级目录执行 `7z a -tzip -mx=5 -mmt=on GuanlanVigil_PortableLite_dv1.0.1-insider1.0.zip GuanlanVigil_PortableLite`。

## 测试

仓库历史开发过程中使用了独立的控制台测试工程验证以下内容（位于开发者本地，不随仓库发布）：

- 行为检测：10 类行为的中文标签映射、各类行为触发用例、RTSP 地址 URL 编码与密码隐藏、ISAPI 时间解析与 IPv4 校验；
- 实时引擎：真实海康摄像头 RTSP 拉流、预览帧输出、NT 时间源读取、非阻塞停止；
- 安全与加密、摄像头多任务与多时段、低照度增强等回归用例。

## 关于开发者密钥

`Services/DeveloperKey.cs` 在公开仓库中是**无效占位实现**（`SecretBase32` 为全 `A`，`DevRecoveryKeyRaw` 为占位串），仅用于编译通过。如需使用开发者应急解锁（TOTP / 开发者恢复密钥），请在本地构建前将其替换为自己私密保存的真实密钥材料，并**不要**提交回公开仓库。

下一步：[架构概览](architecture.md) · [版本记录](changelog.md)
