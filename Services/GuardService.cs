using Microsoft.Win32;
using System.IO;

namespace Guanlan.Services;

/// <summary>
/// 看门狗（GuanlanVigilGuard）与主程序之间的约定：
/// · 看门狗以隐藏的计划任务运行（SYSTEM 身份、开机 / 登录自动启动，不再注册为 Windows 服务，因此不会出现在「服务」列表中），
///   负责在活动用户会话中拉起 Guanlan.exe（--minimized），并在主程序被任务管理器结束后约 1.5 秒内自动重启；
/// · 主程序通过写入 C:\ProgramData\GuanlanVigilGuard\allow_exit.flag 告知看门狗“本次退出已获允许”，看门狗消费该标记后不重启；
/// · 主程序通过 no_autostart.flag 控制开机时是否自动拉起（应用内“开机自启”开关同步写此文件）；
/// · 该标记文件不是安全边界：拥有管理员权限的用户仍可删除任务、结束看门狗或删除文件。
/// </summary>
public static class GuardService
{
    public const string ServiceName = "GuanlanVigilGuard";
    public const string ServiceDisplayName = "Guanlan Vigil Guard";
    /// <summary>隐藏计划任务完整路径（\Microsoft\Windows\GuanlanVigil\Guard，火绒启动项管理不显示该目录下的任务）</summary>
    public const string TaskName = @"\Microsoft\Windows\GuanlanVigil\Guard";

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
            // 新版：隐藏计划任务（任务计划程序任务缓存树中存在该路径的任务；空文件夹不算）
            using (var task = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tree" + TaskName, false))
            {
                if (task != null && (task.GetValue("Id") != null || task.SubKeyCount > 0)) return true;
            }
            // 兼容曾安装过的测试版根目录任务
            using (var legacyTask = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tree\GuanlanVigilGuard", false))
            {
                if (legacyTask != null && (legacyTask.GetValue("Id") != null || legacyTask.SubKeyCount > 0)) return true;
            }
        }
        catch { }
        try
        {
            // 兼容旧版：GuanlanVigilGuard Windows 服务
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
