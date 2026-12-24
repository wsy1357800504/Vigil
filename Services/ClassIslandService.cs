using System.Diagnostics;
using System.IO;
using System.Text;
using Guanlan.Models;
using Microsoft.Win32;

namespace Guanlan.Services;

/// <summary>
/// 上课期间不检测：自动检索本机 ClassIsland（运行进程 → classisland 协议关联 → 常见安装/数据目录 → 手动指定目录），
/// 读取课表判断当前是否正在上课；开启开关后，上课期间所有监控引擎暂停检测，下课自动恢复。
/// </summary>
public static class ClassIslandService
{
    private static readonly object _gate = new();
    private static ClassIslandTimetableStatus _cached = new() { StateLabel = "尚未检测" };
    private static DateTime _cachedAt = DateTime.MinValue;
    private static string _cachedKey = "";
    private const int CacheMs = 2500;

    private static AppSettings CurrentSettings
    {
        get
        {
            try { return App.Instance?.Store?.Settings ?? new AppSettings(); }
            catch { return new AppSettings(); }
        }
    }

    public static bool PauseEnabled
    {
        get
        {
            try { return App.Instance?.Store?.Settings?.PauseDetectionDuringClass == true; }
            catch { return false; }
        }
    }

    /// <summary>获取 ClassIsland 课表状态（带短时缓存）</summary>
    public static ClassIslandTimetableStatus GetStatus(bool force = false)
    {
        lock (_gate)
        {
            var now = DateTime.Now;
            var s = CurrentSettings;
            string key = (s.ClassIslandDir ?? "").Trim() + "|" + (s.PauseDetectionDuringClass ? "1" : "0");
            if (!force && key == _cachedKey && (now - _cachedAt).TotalMilliseconds < CacheMs) return _cached;
            _cached = Detect(s, now);
            _cachedAt = now;
            _cachedKey = key;
            return _cached;
        }
    }

    /// <summary>上课期间不检测是否正在生效（已开启该偏好 + 检测到 ClassIsland 课表 + 当前处于上课时间段）</summary>
    public static bool ShouldPauseDetection(out string reason)
    {
        reason = "";
        if (!PauseEnabled) return false;
        var st = GetStatus();
        if (!st.Found || !st.InClass) return false;
        reason = string.IsNullOrEmpty(st.CurrentText) ? "上课中" : st.CurrentText;
        return true;
    }

    public static bool ShouldPauseDetection() => ShouldPauseDetection(out _);

    /// <summary>偏好设置页 / 状态栏使用的多行说明文字</summary>
    public static string DescribeForUi(bool force = false)
    {
        try
        {
            bool enabled = PauseEnabled;
            var st = GetStatus(force);
            if (!st.Found)
            {
                string d = string.IsNullOrEmpty(st.Detail) ? "未检测到 ClassIsland 课表" : st.Detail;
                return d + (enabled ? "\n上课期间不检测已开启，但未检测到可读取的 ClassIsland 课表，当前不会暂停检测。" : "\n上课期间不检测未开启。");
            }
            var sb = new StringBuilder();
            string src = string.IsNullOrEmpty(st.SourcePath) ? "" : "（来源：" + st.SourcePath + "）";
            sb.Append("已检测到 ClassIsland 课表：").Append(st.DataDir).Append(src).Append('\n');
            sb.Append("档案：").Append(st.ProfileName).Append(" · 今日课表：").Append(string.IsNullOrEmpty(st.TodayPlanName) ? "无" : st.TodayPlanName)
              .Append(" · 当前：").Append(st.StateLabel);
            if (!string.IsNullOrEmpty(st.CurrentText)) sb.Append("（").Append(st.CurrentText).Append("）");
            if (!string.IsNullOrEmpty(st.NextText)) sb.Append(" · ").Append(st.NextText);
            sb.Append('\n');
            if (enabled)
            {
                sb.Append(st.InClass
                    ? "上课期间不检测已开启：当前正在上课，屏幕监控 / 摄像头检测 / 实时检测 / 内容检测全部暂停，下课后自动恢复。"
                    : "上课期间不检测已开启：当前未在上课，监控检测正常运行。");
            }
            else sb.Append("上课期间不检测未开启：监控检测正常运行。");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return "读取 ClassIsland 课表状态失败：" + ex.Message;
        }
    }

    private static ClassIslandTimetableStatus Detect(AppSettings s, DateTime now)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirs = new List<string>();

        void Add(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                string d = dir.Trim().Trim('"');
                if (d.Length == 0) return;
                if (seen.Add(d)) dirs.Add(d);
            }
            catch { }
        }

        // 手动指定优先
        Add(s.ClassIslandDir);

        // 1) 正在运行的 ClassIsland 进程
        try
        {
            foreach (var p in Process.GetProcessesByName("ClassIsland"))
            {
                try
                {
                    string? path = p.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(path)) Add(Path.GetDirectoryName(path));
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
        }
        catch { }

        // 2) classisland:// 协议关联（便携版 / U 盘版通常会写入）
        try
        {
            using var k = Registry.ClassesRoot.OpenSubKey(@"classisland\shell\open\command", false);
            if (k?.GetValue(null) is string cmd)
            {
                string exe = ClassIslandTimetable.ParseExeFromCommand(cmd);
                if (!string.IsNullOrEmpty(exe)) Add(Path.GetDirectoryName(exe));
            }
        }
        catch { }

        // 3) 常见安装 / 数据目录
        try
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            Add(Path.Combine(appData, "ClassIsland", "Data"));
            Add(Path.Combine(appData, "ClassIsland"));
        }
        catch { }
        try { Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "ClassIsland")); } catch { }
        try { Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClassIsland")); } catch { }
        try { Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ClassIsland")); } catch { }

        foreach (var d in dirs)
        {
            string? root = ClassIslandTimetable.FindDataRoot(d);
            if (root == null) continue;
            string source = d;
            var st = ClassIslandTimetable.Evaluate(root, now, source);
            if (st.Found) return st;
        }

        string detail = "未检测到 ClassIsland 课表：未找到正在运行的 ClassIsland 或有效的课表档案（已检查 classisland 协议关联、%APPDATA%\\ClassIsland\\Data 与手动指定目录）。";
        if (!string.IsNullOrWhiteSpace(s.ClassIslandDir))
            detail += " 当前手动指定目录无效：" + s.ClassIslandDir.Trim();
        return new ClassIslandTimetableStatus { Found = false, StateLabel = "未检测到 ClassIsland", Detail = detail };
    }
}
