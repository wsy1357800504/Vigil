using Microsoft.Win32;
using System.IO;

namespace Guanlan.Services;

/// <summary>
/// 开机自启：
/// · 已安装看门狗（GuanlanVigilGuard 隐藏计划任务，或旧版同名服务）时，由看门狗负责开机自启与进程守护，应用内开关通过 no_autostart.flag 控制是否在开机时自动拉起主程序；
/// · 未安装看门狗（便携版 / 开发运行）时回退为当前用户 HKCU Run 启动项（无需管理员权限）。
/// </summary>
public static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Guanlan";

    public static string CommandLine
    {
        get
        {
            string exe = Path.Combine(AppPaths.BaseDir, "Guanlan.exe");
            return $"\"{exe}\" --minimized";
        }
    }

    public static bool ServiceMode => GuardService.IsServiceInstalled();

    public static bool IsEnabled()
    {
        if (ServiceMode) return !GuardService.IsAutoStartPaused();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            var val = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch { return false; }
    }

    public static bool SetEnabled(bool enabled, out string error)
    {
        error = "";
        if (ServiceMode)
        {
            if (!GuardService.SetAutoStartPaused(!enabled))
            {
                error = "无法写入看门狗配置（C:\\ProgramData\\GuanlanVigilGuard），请确认看门狗已正确安装。";
                return false;
            }
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
                k?.DeleteValue(ValueName, false);
            }
            catch { }
            return true;
        }
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (key == null)
            {
                error = "无法写入注册表启动项（HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run）。";
                return false;
            }
            if (enabled) key.SetValue(ValueName, CommandLine, RegistryValueKind.String);
            else key.DeleteValue(ValueName, false);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
