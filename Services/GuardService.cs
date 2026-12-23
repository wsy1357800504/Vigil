using Microsoft.Win32;
using System.IO;

namespace Guanlan.Services;

/// <summary>
/// 看门狗服务（GuanlanVigilGuard）与主程序之间的约定：
/// · 服务（LocalSystem，开机自动启动）负责在活动用户会话中拉起 Guanlan.exe（--minimized），并在主程序被任务管理器结束后 3 秒内自动重启；
/// · 主程序通过写入 C:\ProgramData\GuanlanVigilGuard\allow_exit.flag 告知服务“本次退出已获允许”，服务消费该标记后不重启；
/// · 主程序通过 no_autostart.flag 控制开机时是否自动拉起（应用内“开机自启”开关同步写此文件）；
/// · 该标记文件不是安全边界：拥有管理员权限的用户仍可停止服务或删除文件。
/// </summary>
public static class GuardService
{
    public const string ServiceName = "GuanlanVigilGuard";
    public const string ServiceDisplayName = "Guanlan Vigil Guard";

    public static string Dir
    {
        get
        {
            try { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GuanlanVigilGuard"); }
            catch { return @"C:\ProgramData\GuanlanVigilGuard"; }
        }
    }

    public static string AllowExitFile => Path.Combine(Dir, "allow_exit.flag");
    public static string NoAutoStartFile => Path.Combine(Dir, "no_autostart.flag");

    public static bool IsServiceInstalled()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceName, false);
            return k != null;
        }
        catch { return false; }
    }

    public static bool AllowExit()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(AllowExitFile, DateTime.Now.ToString("O"));
            return true;
        }
        catch { return false; }
    }

    public static bool IsAutoStartPaused()
    {
        try { return File.Exists(NoAutoStartFile); } catch { return false; }
    }

    public static bool SetAutoStartPaused(bool paused)
    {
        try
        {
            if (paused)
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(NoAutoStartFile, DateTime.Now.ToString("O"));
            }
            else if (File.Exists(NoAutoStartFile))
            {
                File.Delete(NoAutoStartFile);
            }
            return true;
        }
        catch { return false; }
    }
}
