using Microsoft.Win32;
using System.IO;

namespace Guanlan.Services;

/// <summary>开机自动启动（HKCU Run 键，无需管理员权限）</summary>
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

    public static bool IsEnabled()
    {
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
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (key == null)
            {
                error = "无法打开注册表启动项（HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run）。";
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
