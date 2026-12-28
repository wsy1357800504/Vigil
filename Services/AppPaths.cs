using System.IO;
using Guanlan.Models;

namespace Guanlan.Services;

public static class AppPaths
{
    public static string BaseDir { get; private set; } = AppContext.BaseDirectory.TrimEnd('\\', '/');
    public static string DataDir => Path.Combine(BaseDir, "数据");
    public static string ShotsDir => Path.Combine(BaseDir, "截图");
    public static string VideosDir => Path.Combine(BaseDir, "录像");
    public static string CameraRootDir => Path.Combine(BaseDir, "摄像头");
    public static string CameraShotsDir => Path.Combine(CameraRootDir, "截图");
    public static string CameraVideosDir => Path.Combine(CameraRootDir, "录像");
    public static string LiveRootDir => Path.Combine(BaseDir, "实时检测");
    public static string LiveShotsDir => Path.Combine(LiveRootDir, "截图");
    public static string LiveVideosDir => Path.Combine(LiveRootDir, "录像");
    public static string ContentRootDir => Path.Combine(BaseDir, "内容检测");
    public static string ContentShotsDir => Path.Combine(ContentRootDir, "截图");
    public static string ContentVideosDir => Path.Combine(ContentRootDir, "录像");
    public static string AssetsDir => Path.Combine(BaseDir, "Assets");
    public static string ModelsDir => Path.Combine(BaseDir, "Models");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string TasksFile => Path.Combine(DataDir, "tasks.json");
    public static string HistoryFile => Path.Combine(DataDir, "history.json");
    public static string CameraTasksFile => Path.Combine(DataDir, "camera_tasks.json");
    public static string CameraHistoryFile => Path.Combine(DataDir, "camera_history.json");
    public static string CameraSettingsFile => Path.Combine(DataDir, "camera_settings.json");
    public static string LiveTasksFile => Path.Combine(DataDir, "live_tasks.json");
    public static string LiveHistoryFile => Path.Combine(DataDir, "live_history.json");
    public static string ContentTasksFile => Path.Combine(DataDir, "content_tasks.json");
    public static string ContentHistoryFile => Path.Combine(DataDir, "content_history.json");
    public static string AlarmsFile => Path.Combine(DataDir, "alarms.json");
    public static string SecurityFile => Path.Combine(DataDir, "security.json");
    public static string SecurityAlertsFile => Path.Combine(DataDir, "security_alerts.log");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(BaseDir);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(ShotsDir);
        Directory.CreateDirectory(VideosDir);
        Directory.CreateDirectory(CameraShotsDir);
        Directory.CreateDirectory(CameraVideosDir);
        Directory.CreateDirectory(LiveShotsDir);
        Directory.CreateDirectory(LiveVideosDir);
        Directory.CreateDirectory(ContentShotsDir);
        Directory.CreateDirectory(ContentVideosDir);
    }

    public static string SafeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "任务";
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var s = new string(chars).TrimEnd('.', ' ');
        if (s.Length > 40) s = s[..40];
        return string.IsNullOrWhiteSpace(s) ? "任务" : s;
    }

    public static string ShotFolder(string taskName) => Path.Combine(ShotsDir, SafeName(taskName));
    public static string VideoFolder(string taskName) => Path.Combine(VideosDir, SafeName(taskName));
    public static string CameraShotFolder(string taskName) => Path.Combine(CameraShotsDir, SafeName(taskName));
    public static string CameraVideoFolder(string taskName) => Path.Combine(CameraVideosDir, SafeName(taskName));
    public static string LiveShotFolder(string taskName) => Path.Combine(LiveShotsDir, SafeName(taskName));
    public static string LiveVideoFolder(string taskName) => Path.Combine(LiveVideosDir, SafeName(taskName));
    public static string ContentShotFolder(string taskName) => Path.Combine(ContentShotsDir, SafeName(taskName));
    public static string ContentVideoFolder(string taskName) => Path.Combine(ContentVideosDir, SafeName(taskName));
    public static string ExportDir => Path.Combine(BaseDir, "导出");

    public static string ToRel(string absPath)
    {
        try
        {
            if (string.IsNullOrEmpty(absPath)) return "";
            var full = Path.GetFullPath(absPath);
            var rel = Path.GetRelativePath(BaseDir, full);
            if (rel.StartsWith("..", StringComparison.Ordinal)) return full;
            return rel;
        }
        catch { return absPath; }
    }

    public static string ToAbs(string relPath)
    {
        if (string.IsNullOrEmpty(relPath)) return "";
        try
        {
            return Path.IsPathRooted(relPath) ? relPath : Path.GetFullPath(Path.Combine(BaseDir, relPath));
        }
        catch { return relPath; }
    }

    public static string UniqueFile(string dir, string baseName, string ext)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, baseName + ext);
        int n = 2;
        while (File.Exists(path))
        {
            path = Path.Combine(dir, $"{baseName}_{n}{ext}");
            n++;
        }
        return path;
    }
}

public sealed class Store
{
    public static Store Current { get; } = new();

    private static readonly System.Text.Json.JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _lock = new();
    private readonly object _cleanupLock = new();

    public AppSettings Settings { get; private set; } = new();
    public List<MonitorTask> Tasks { get; private set; } = new();
    public List<TriggerEvent> History { get; private set; } = new();
    public CameraSettings CameraSettingsData { get; private set; } = new();
    public List<CameraTask> CameraTasks { get; private set; } = new();
    public List<TriggerEvent> CameraHistory { get; private set; } = new();
    public List<LiveTask> LiveTasks { get; private set; } = new();
    public List<TriggerEvent> LiveHistory { get; private set; } = new();
    public List<ContentTask> ContentTasks { get; private set; } = new();
    public List<TriggerEvent> ContentHistory { get; private set; } = new();
    public List<AlarmRecord> Alarms { get; private set; } = new();

    /// <summary>设置被替换或修改（任意线程）</summary>
    public event Action? SettingsChanged;
    public event Action? TasksChanged;
    public event Action? HistoryChanged;
    public event Action? CameraTasksChanged;
    public event Action? CameraHistoryChanged;
    public event Action? LiveTasksChanged;
    public event Action? LiveHistoryChanged;
    public event Action? ContentTasksChanged;
    public event Action? ContentHistoryChanged;
    public event Action? AlarmsChanged;

    private Store() { }

    public void Load()
    {
        AppPaths.EnsureCreated();
        lock (_lock)
        {
            // 已启用应用锁但尚未解锁（主密钥不在内存）：不读取加密数据，保持空数据直到解锁后重新 Load
            if (SecurityService.IsEnabled && !SecurityService.HasKey)
            {
                Settings = new AppSettings();
                Tasks = new List<MonitorTask>();
                History = new List<TriggerEvent>();
                CameraSettingsData = new CameraSettings();
                CameraTasks = new List<CameraTask>();
                CameraHistory = new List<TriggerEvent>();
                LiveTasks = new List<LiveTask>();
                LiveHistory = new List<TriggerEvent>();
                ContentTasks = new List<ContentTask>();
                ContentHistory = new List<TriggerEvent>();
                Alarms = new List<AlarmRecord>();
                return;
            }
            Settings = ReadJson<AppSettings>(AppPaths.SettingsFile) ?? new AppSettings();
            Tasks = ReadJson<List<MonitorTask>>(AppPaths.TasksFile) ?? new List<MonitorTask>();
            History = ReadJson<List<TriggerEvent>>(AppPaths.HistoryFile) ?? new List<TriggerEvent>();
            if (App.IsLiteEdition)
            {
                // 便携精简版：仅屏幕监控，不读取摄像头/实时检测数据
                CameraSettingsData = new CameraSettings();
                CameraTasks = new List<CameraTask>();
                CameraHistory = new List<TriggerEvent>();
                LiveTasks = new List<LiveTask>();
                LiveHistory = new List<TriggerEvent>();
                ContentTasks = new List<ContentTask>();
                ContentHistory = new List<TriggerEvent>();
                Alarms = new List<AlarmRecord>();
            }
            else
            {
                CameraSettingsData = ReadJson<CameraSettings>(AppPaths.CameraSettingsFile) ?? new CameraSettings();
                CameraTasks = ReadJson<List<CameraTask>>(AppPaths.CameraTasksFile) ?? new List<CameraTask>();
                CameraHistory = ReadJson<List<TriggerEvent>>(AppPaths.CameraHistoryFile) ?? new List<TriggerEvent>();
                LiveTasks = ReadJson<List<LiveTask>>(AppPaths.LiveTasksFile) ?? new List<LiveTask>();
                LiveHistory = ReadJson<List<TriggerEvent>>(AppPaths.LiveHistoryFile) ?? new List<TriggerEvent>();
                ContentTasks = ReadJson<List<ContentTask>>(AppPaths.ContentTasksFile) ?? new List<ContentTask>();
                ContentHistory = ReadJson<List<TriggerEvent>>(AppPaths.ContentHistoryFile) ?? new List<TriggerEvent>();
                Alarms = ReadJson<List<AlarmRecord>>(AppPaths.AlarmsFile) ?? new List<AlarmRecord>();
            }
            if (string.IsNullOrEmpty(Settings.LastMonitorKind)) Settings.LastMonitorKind = "screen";
            foreach (var ct in CameraTasks)
            {
                if (ct.ScheduleDays == null || ct.ScheduleDays.Length != 7) ct.ScheduleDays = new[] { true, true, true, true, true, true, true };
                ct.CameraIndex = ct.CameraIndex < 0 ? -1 : ct.CameraIndex;
                ct.Sensitivity = Math.Clamp(ct.Sensitivity, 0, 100);
                ct.VideoSeconds = Math.Clamp(ct.VideoSeconds <= 0 ? 6 : ct.VideoSeconds, 1, 30);
                ct.CooldownSeconds = Math.Clamp(ct.CooldownSeconds, 0, 3600);
                ct.OcclusionThresholdSeconds = Math.Clamp(ct.OcclusionThresholdSeconds < 3 ? 8 : ct.OcclusionThresholdSeconds, 3, 3600);
                ct.SoundSensitivity = Math.Clamp(ct.SoundSensitivity <= 0 ? 60 : ct.SoundSensitivity, 0, 100);
                ct.LowLightStrength = Math.Clamp(ct.LowLightStrength <= 0 ? 60 : ct.LowLightStrength, 10, 100);
                ct.BehaviorFlags = NormalizeBehaviorFlags(ct.BehaviorFlags);
                ct.BehaviorSensitivity = Math.Clamp(ct.BehaviorSensitivity <= 0 ? 60 : ct.BehaviorSensitivity, 0, 100);
                ct.BehaviorDwellSeconds = Math.Clamp(ct.BehaviorDwellSeconds <= 0 ? 8 : ct.BehaviorDwellSeconds, 2, 120);
                ct.GuardLinePercent = Math.Clamp(ct.GuardLinePercent <= 0 ? 65 : ct.GuardLinePercent, 5, 95);
                if (ct.RequestedWidth > 0 && ct.RequestedHeight <= 0) ct.RequestedHeight = ct.RequestedWidth * 9 / 16;
                NormalizeCameraSchedule(ct);
            }
            foreach (var t in Tasks)
            {
                if (t.ScheduleDays == null || t.ScheduleDays.Length != 7) t.ScheduleDays = new[] { true, true, true, true, true, true, true };
                t.Region ??= new MonitorRegion();
                if (t.Region.Points == null) t.Region.Points = new List<PointI>();
                t.PrivacyRegions ??= new List<MonitorRegion>();
                t.PrivacyRegions.RemoveAll(r => r == null || !r.IsValid);
                t.CustomSensitivity = Math.Clamp(t.CustomSensitivity, 0, 100);
                t.TimeStripHeightPercent = Math.Clamp(t.TimeStripHeightPercent <= 0 ? 16 : t.TimeStripHeightPercent, 5, 40);
                if (string.IsNullOrWhiteSpace(t.TimeStripColor)) t.TimeStripColor = "#0B1220";
                t.ContinuousHoldSeconds = Math.Clamp(t.ContinuousHoldSeconds <= 0 ? 5 : t.ContinuousHoldSeconds, 1, 120);
                t.ContinuousMaxSeconds = Math.Clamp(t.ContinuousMaxSeconds <= 0 ? 180 : t.ContinuousMaxSeconds, 5, 3600);
                t.IntervalShotSeconds = Math.Clamp(t.IntervalShotSeconds, 0, 3600);
                t.FrozenThresholdSeconds = Math.Clamp(t.FrozenThresholdSeconds <= 0 ? 30 : t.FrozenThresholdSeconds, 5, 3600);
                t.BehaviorFlags = NormalizeBehaviorFlags(t.BehaviorFlags);
                t.BehaviorSensitivity = Math.Clamp(t.BehaviorSensitivity <= 0 ? 60 : t.BehaviorSensitivity, 0, 100);
                t.BehaviorDwellSeconds = Math.Clamp(t.BehaviorDwellSeconds <= 0 ? 8 : t.BehaviorDwellSeconds, 2, 120);
                t.GuardLinePercent = Math.Clamp(t.GuardLinePercent <= 0 ? 65 : t.GuardLinePercent, 5, 95);
            }
            foreach (var lt in LiveTasks)
            {
                if (string.IsNullOrWhiteSpace(lt.Id)) lt.Id = Guid.NewGuid().ToString("N")[..10];
                lt.RtspPort = Math.Clamp(lt.RtspPort <= 0 ? 554 : lt.RtspPort, 1, 65535);
                lt.HttpPort = Math.Clamp(lt.HttpPort <= 0 ? 80 : lt.HttpPort, 1, 65535);
                if (string.IsNullOrWhiteSpace(lt.Channel)) lt.Channel = "102";
                lt.Sensitivity = Math.Clamp(lt.Sensitivity <= 0 ? 60 : lt.Sensitivity, 0, 100);
                lt.BehaviorFlags = NormalizeBehaviorFlags(lt.BehaviorFlags);
                lt.BehaviorSensitivity = Math.Clamp(lt.BehaviorSensitivity <= 0 ? 60 : lt.BehaviorSensitivity, 0, 100);
                lt.BehaviorDwellSeconds = Math.Clamp(lt.BehaviorDwellSeconds <= 0 ? 8 : lt.BehaviorDwellSeconds, 2, 120);
                lt.GuardLinePercent = Math.Clamp(lt.GuardLinePercent <= 0 ? 65 : lt.GuardLinePercent, 5, 95);
                lt.VideoSeconds = Math.Clamp(lt.VideoSeconds <= 0 ? 6 : lt.VideoSeconds, 1, 30);
                lt.CooldownSeconds = Math.Clamp(lt.CooldownSeconds, 0, 3600);
                lt.OcclusionThresholdSeconds = Math.Clamp(lt.OcclusionThresholdSeconds < 3 ? 8 : lt.OcclusionThresholdSeconds, 3, 3600);
                NormalizePeriods(lt.SchedulePeriods);
            }
            foreach (var ct in ContentTasks)
            {
                if (string.IsNullOrWhiteSpace(ct.Id)) ct.Id = Guid.NewGuid().ToString("N")[..10];
                ct.CheckIntervalSeconds = Math.Clamp(ct.CheckIntervalSeconds <= 0 ? 5 : ct.CheckIntervalSeconds, 2, 3600);
                ct.AfterLeaveSeconds = Math.Clamp(ct.AfterLeaveSeconds <= 0 ? 5 : ct.AfterLeaveSeconds, 0, 120);
                ct.MaxRecordSeconds = Math.Clamp(ct.MaxRecordSeconds <= 0 ? 60 : ct.MaxRecordSeconds, 5, 600);
                ct.CooldownSeconds = Math.Clamp(ct.CooldownSeconds, 0, 3600);
                ct.SiteBlacklist ??= "";
                ct.AppBlacklist ??= "";
                ct.EntertainmentKeywords ??= "";
                NormalizePeriods(ct.SchedulePeriods);
            }
            foreach (var a in Alarms)
            {
                if (string.IsNullOrWhiteSpace(a.Id)) a.Id = Guid.NewGuid().ToString("N")[..12];
                if (string.IsNullOrWhiteSpace(a.Source)) a.Source = "screen";
            }
            Settings.Sensitivity = Math.Clamp(Settings.Sensitivity, 0, 100);
            // 默认深色：旧版本默认值 "System" 或任何无效值统一迁移为 "Dark"，只有用户主动选择过浅色才保留 "Light"
        if (Settings.ThemeMode != "Light") Settings.ThemeMode = "Dark";
            Settings.KeepDays = Math.Clamp(Settings.KeepDays, 1, 3650);
            Settings.MaxFilesPerTask = Math.Clamp(Settings.MaxFilesPerTask, 5, 100000);
            Settings.HotkeyStop ??= new HotkeyConfig(HotkeyUtil.ModControl | HotkeyUtil.ModAlt, 0x53);
            Settings.HotkeyPause ??= new HotkeyConfig(HotkeyUtil.ModControl | HotkeyUtil.ModAlt, 0x50);
            Settings.HotkeyResume ??= new HotkeyConfig(HotkeyUtil.ModControl | HotkeyUtil.ModAlt, 0x52);
        }
    }

    private static int NormalizeBehaviorFlags(int flags) => flags & (int)BehaviorFlags.All;

    private static void NormalizePeriods(List<CameraSchedulePeriod>? periods)
    {
        if (periods == null) return;
        periods.RemoveAll(p => p == null);
        foreach (var p in periods)
        {
            p.Start = CameraSchedulePeriod.TryParseMinutes(p.Start, out _) ? p.Start : "08:00";
            p.Stop = CameraSchedulePeriod.TryParseMinutes(p.Stop, out _) ? p.Stop : "18:00";
            if (p.Days == null || p.Days.Length != 7) p.Days = new[] { true, true, true, true, true, true, true };
            if (!p.Days.Any(d => d)) p.Days = new[] { true, true, true, true, true, true, true };
        }
    }

    private static void NormalizeCameraSchedule(CameraTask ct)
    {
        if (ct.ScheduleDays == null || ct.ScheduleDays.Length != 7) ct.ScheduleDays = new[] { true, true, true, true, true, true, true };
        if (ct.SchedulePeriods == null) ct.SchedulePeriods = new List<CameraSchedulePeriod>();
        ct.SchedulePeriods.RemoveAll(p => p == null);
        if (ct.SchedulePeriods.Count == 0)
        {
            // 旧版单时段数据迁移：启用定时的旧任务沿用旧起止时间与生效星期；未启用定时的给一个默认时段
            string oldStart = CameraSchedulePeriod.TryParseMinutes(ct.ScheduleStart, out _) ? ct.ScheduleStart : "08:00";
            string oldStop = CameraSchedulePeriod.TryParseMinutes(ct.ScheduleStop, out _) ? ct.ScheduleStop : "18:00";
            ct.SchedulePeriods.Add(new CameraSchedulePeriod
            {
                Start = ct.ScheduleEnabled ? oldStart : "08:00",
                Stop = ct.ScheduleEnabled ? oldStop : "18:00",
                Days = ct.ScheduleEnabled ? (bool[])ct.ScheduleDays.Clone() : new[] { true, true, true, true, true, true, true }
            });
        }
        foreach (var p in ct.SchedulePeriods)
        {
            p.Start = CameraSchedulePeriod.TryParseMinutes(p.Start, out _) ? p.Start : "08:00";
            p.Stop = CameraSchedulePeriod.TryParseMinutes(p.Stop, out _) ? p.Stop : "18:00";
            if (p.Days == null || p.Days.Length != 7) p.Days = new[] { true, true, true, true, true, true, true };
            if (!p.Days.Any(d => d)) p.Days = new[] { true, true, true, true, true, true, true };
        }
    }

    private static T? ReadJson<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            string text;
            if (SecurityService.IsEnabled)
            {
                var key = SecurityService.MasterKey;
                if (key == null) return null;
                var raw = File.ReadAllBytes(path);
                var plain = VaultCrypto.HasMagic(path) ? VaultCrypto.DecryptBytes(raw, key) : raw;
                text = System.Text.Encoding.UTF8.GetString(plain);
            }
            else
            {
                text = File.ReadAllText(path);
            }
            if (string.IsNullOrWhiteSpace(text)) return null;
            return System.Text.Json.JsonSerializer.Deserialize<T>(text, JsonOpts);
        }
        catch
        {
            try
            {
                var bak = path + ".broken_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                File.Copy(path, bak, true);
            }
            catch { }
            return null;
        }
    }

    private static void WriteJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        var json = System.Text.Json.JsonSerializer.Serialize(value, JsonOpts);
        byte[] bytes = new System.Text.UTF8Encoding(false).GetBytes(json);
        if (SecurityService.IsEnabled)
        {
            var key = SecurityService.MasterKey;
            if (key == null) return; // 已锁定且无主密钥：禁止写出明文
            bytes = VaultCrypto.EncryptBytes(bytes, key);
        }
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, true);
    }

    public void SaveSettings()
    {
        lock (_lock) WriteJson(AppPaths.SettingsFile, Settings);
        SettingsChanged?.Invoke();
    }

    public void SaveTasks()
    {
        lock (_lock) WriteJson(AppPaths.TasksFile, Tasks);
        TasksChanged?.Invoke();
    }

    public void SaveHistory()
    {
        lock (_lock) WriteJson(AppPaths.HistoryFile, History);
        HistoryChanged?.Invoke();
    }

    public void NotifySettingsChanged() => SettingsChanged?.Invoke();
    public void NotifyHistoryChanged() => HistoryChanged?.Invoke();
    public void NotifyReloaded()
    {
        SettingsChanged?.Invoke();
        TasksChanged?.Invoke();
        HistoryChanged?.Invoke();
        CameraTasksChanged?.Invoke();
        CameraHistoryChanged?.Invoke();
        LiveTasksChanged?.Invoke();
        LiveHistoryChanged?.Invoke();
        AlarmsChanged?.Invoke();
    }

    public void SaveCameraSettings()
    {
        lock (_lock) WriteJson(AppPaths.CameraSettingsFile, CameraSettingsData);
    }

    public void SaveCameraTasks()
    {
        lock (_lock) WriteJson(AppPaths.CameraTasksFile, CameraTasks);
        CameraTasksChanged?.Invoke();
    }

    public void SaveCameraHistory()
    {
        lock (_lock) WriteJson(AppPaths.CameraHistoryFile, CameraHistory);
        CameraHistoryChanged?.Invoke();
    }

    public List<CameraTask> SnapshotCameraTasks()
    {
        lock (_lock) return CameraTasks.Select(t => t.Clone()).ToList();
    }

    public CameraTask? FindCameraTask(string id)
    {
        lock (_lock) return CameraTasks.FirstOrDefault(t => t.Id == id)?.Clone();
    }

    public void AddOrUpdateCameraTask(CameraTask task)
    {
        CameraTask? old;
        lock (_lock)
        {
            var idx = CameraTasks.FindIndex(t => t.Id == task.Id);
            if (idx >= 0) { old = CameraTasks[idx].Clone(); CameraTasks[idx] = task; }
            else { old = null; CameraTasks.Add(task); }
            WriteJson(AppPaths.CameraTasksFile, CameraTasks);
        }
        if (old != null && !string.Equals(old.Name, task.Name, StringComparison.Ordinal))
            RenameCameraTaskFolders(old.Name, task.Name);
        CameraTasksChanged?.Invoke();
    }

    private static void RenameCameraTaskFolders(string oldName, string newName)
    {
        if (string.Equals(AppPaths.SafeName(oldName), AppPaths.SafeName(newName), StringComparison.Ordinal)) return;
        foreach (var root in new[] { AppPaths.CameraShotsDir, AppPaths.CameraVideosDir })
        {
            var oldDir = Path.Combine(root, AppPaths.SafeName(oldName));
            var newDir = Path.Combine(root, AppPaths.SafeName(newName));
            if (!Directory.Exists(oldDir) || Directory.Exists(newDir)) continue;
            try { Directory.Move(oldDir, newDir); } catch { }
        }
    }

    public void RenameCameraTaskInHistory(string taskId, string newName)
    {
        bool changed = false;
        lock (_lock)
        {
            foreach (var ev in CameraHistory)
                if (ev.TaskId == taskId) { ev.TaskName = newName; changed = true; }
        }
        if (changed) SaveCameraHistory();
    }

    public void DeleteCameraTask(string taskId, bool removeFiles)
    {
        string? name = null;
        lock (_lock)
        {
            var t = CameraTasks.FirstOrDefault(x => x.Id == taskId);
            if (t == null) return;
            name = t.Name;
            CameraTasks.Remove(t);
            WriteJson(AppPaths.CameraTasksFile, CameraTasks);
            if (removeFiles)
            {
                CameraHistory.RemoveAll(e => e.TaskId == taskId);
                WriteJson(AppPaths.CameraHistoryFile, CameraHistory);
            }
        }
        if (removeFiles && name != null)
        {
            TryDeleteDir(AppPaths.CameraShotFolder(name));
            TryDeleteDir(AppPaths.CameraVideoFolder(name));
        }
        CameraTasksChanged?.Invoke();
        if (removeFiles) CameraHistoryChanged?.Invoke();
    }

    public void AddCameraEvent(TriggerEvent ev)
    {
        lock (_lock)
        {
            CameraHistory.Insert(0, ev);
            if (CameraHistory.Count > 3000) CameraHistory.RemoveRange(3000, CameraHistory.Count - 3000);
            WriteJson(AppPaths.CameraHistoryFile, CameraHistory);
        }
        CameraHistoryChanged?.Invoke();
    }

    public void RemoveCameraEvent(string eventId)
    {
        bool changed;
        lock (_lock)
        {
            changed = CameraHistory.RemoveAll(e => e.Id == eventId) > 0;
            if (changed) WriteJson(AppPaths.CameraHistoryFile, CameraHistory);
        }
        if (changed) CameraHistoryChanged?.Invoke();
    }

    public List<TriggerEvent> SnapshotCameraHistory()
    {
        lock (_lock) return CameraHistory.Select(CloneEvent).ToList();
    }

    public TriggerEvent? LatestCameraEventForTask(string taskId)
    {
        lock (_lock)
        {
            var e = CameraHistory.FirstOrDefault(x => x.TaskId == taskId && x.CaptureMode != "摄像头监测提醒");
            e ??= CameraHistory.FirstOrDefault(x => x.TaskId == taskId);
            return e == null ? null : CloneEvent(e);
        }
    }

    public int CountCameraEventsForTask(string taskId)
    {
        lock (_lock) return CameraHistory.Count(x => x.TaskId == taskId);
    }

    // ---------------- 实时检测（海康 RTSP）与报警信息 ----------------

    public void SaveLiveTasks()
    {
        lock (_lock) WriteJson(AppPaths.LiveTasksFile, LiveTasks);
        LiveTasksChanged?.Invoke();
    }

    public void SaveLiveHistory()
    {
        lock (_lock) WriteJson(AppPaths.LiveHistoryFile, LiveHistory);
        LiveHistoryChanged?.Invoke();
    }

    public void SaveAlarms()
    {
        lock (_lock) WriteJson(AppPaths.AlarmsFile, Alarms);
        AlarmsChanged?.Invoke();
    }

    public List<LiveTask> SnapshotLiveTasks()
    {
        lock (_lock) return LiveTasks.Select(t => t.Clone()).ToList();
    }

    public LiveTask? FindLiveTask(string id)
    {
        lock (_lock) return LiveTasks.FirstOrDefault(t => t.Id == id)?.Clone();
    }

    public void AddOrUpdateLiveTask(LiveTask task)
    {
        LiveTask? old;
        lock (_lock)
        {
            var idx = LiveTasks.FindIndex(t => t.Id == task.Id);
            if (idx >= 0) { old = LiveTasks[idx].Clone(); LiveTasks[idx] = task.Clone(); }
            else { old = null; LiveTasks.Add(task.Clone()); }
            WriteJson(AppPaths.LiveTasksFile, LiveTasks);
        }
        if (old != null && !string.Equals(old.Name, task.Name, StringComparison.Ordinal))
            RenameLiveTaskFolders(old.Name, task.Name);
        LiveTasksChanged?.Invoke();
    }

    private static void RenameLiveTaskFolders(string oldName, string newName)
    {
        if (string.Equals(AppPaths.SafeName(oldName), AppPaths.SafeName(newName), StringComparison.Ordinal)) return;
        foreach (var root in new[] { AppPaths.LiveShotsDir, AppPaths.LiveVideosDir })
        {
            var oldDir = Path.Combine(root, AppPaths.SafeName(oldName));
            var newDir = Path.Combine(root, AppPaths.SafeName(newName));
            if (!Directory.Exists(oldDir) || Directory.Exists(newDir)) continue;
            try { Directory.Move(oldDir, newDir); } catch { }
        }
    }

    public void RenameLiveTaskInHistory(string taskId, string newName)
    {
        bool changed = false;
        lock (_lock)
        {
            foreach (var ev in LiveHistory)
                if (ev.TaskId == taskId) { ev.TaskName = newName; changed = true; }
        }
        if (changed) SaveLiveHistory();
    }

    public void DeleteLiveTask(string taskId, bool removeFiles)
    {
        string? name = null;
        lock (_lock)
        {
            var t = LiveTasks.FirstOrDefault(x => x.Id == taskId);
            if (t == null) return;
            name = t.Name;
            LiveTasks.Remove(t);
            WriteJson(AppPaths.LiveTasksFile, LiveTasks);
            if (removeFiles)
            {
                LiveHistory.RemoveAll(e => e.TaskId == taskId);
                WriteJson(AppPaths.LiveHistoryFile, LiveHistory);
                Alarms.RemoveAll(a => a.Source == "live" && a.TaskId == taskId);
                WriteJson(AppPaths.AlarmsFile, Alarms);
            }
        }
        if (removeFiles && name != null)
        {
            TryDeleteDir(AppPaths.LiveShotFolder(name));
            TryDeleteDir(AppPaths.LiveVideoFolder(name));
        }
        LiveTasksChanged?.Invoke();
        if (removeFiles) { LiveHistoryChanged?.Invoke(); AlarmsChanged?.Invoke(); }
    }

    public void AddLiveEvent(TriggerEvent ev)
    {
        lock (_lock)
        {
            LiveHistory.Insert(0, ev);
            if (LiveHistory.Count > 3000) LiveHistory.RemoveRange(3000, LiveHistory.Count - 3000);
            WriteJson(AppPaths.LiveHistoryFile, LiveHistory);
        }
        LiveHistoryChanged?.Invoke();
    }

    public void RemoveLiveEvent(string eventId)
    {
        bool changed;
        lock (_lock)
        {
            changed = LiveHistory.RemoveAll(e => e.Id == eventId) > 0;
            if (changed) WriteJson(AppPaths.LiveHistoryFile, LiveHistory);
        }
        if (changed) LiveHistoryChanged?.Invoke();
    }

    public List<TriggerEvent> SnapshotLiveHistory()
    {
        lock (_lock) return LiveHistory.Select(CloneEvent).ToList();
    }

    public TriggerEvent? LatestLiveEventForTask(string taskId)
    {
        lock (_lock)
        {
            var e = LiveHistory.FirstOrDefault(x => x.TaskId == taskId && x.CaptureMode != "实时检测提醒");
            e ??= LiveHistory.FirstOrDefault(x => x.TaskId == taskId);
            return e == null ? null : CloneEvent(e);
        }
    }

    public int CountLiveEventsForTask(string taskId)
    {
        lock (_lock) return LiveHistory.Count(x => x.TaskId == taskId);
    }

    // ---------------- 内容检测任务与历史（教室监控 → 内容检测） ----------------

    public void SaveContentTasks()
    {
        lock (_lock) WriteJson(AppPaths.ContentTasksFile, ContentTasks);
        ContentTasksChanged?.Invoke();
    }

    public void SaveContentHistory()
    {
        lock (_lock) WriteJson(AppPaths.ContentHistoryFile, ContentHistory);
        ContentHistoryChanged?.Invoke();
    }

    public List<ContentTask> SnapshotContentTasks()
    {
        lock (_lock) return ContentTasks.Select(t => t.Clone()).ToList();
    }

    public ContentTask? FindContentTask(string id)
    {
        lock (_lock) return ContentTasks.FirstOrDefault(t => t.Id == id)?.Clone();
    }

    public void AddOrUpdateContentTask(ContentTask task)
    {
        string? oldName = null;
        lock (_lock)
        {
            var idx = ContentTasks.FindIndex(t => t.Id == task.Id);
            if (idx >= 0) { oldName = ContentTasks[idx].Name; ContentTasks[idx] = task.Clone(); }
            else ContentTasks.Add(task.Clone());
            WriteJson(AppPaths.ContentTasksFile, ContentTasks);
        }
        if (oldName != null && !string.Equals(oldName, task.Name, StringComparison.Ordinal))
        {
            if (!string.Equals(AppPaths.SafeName(oldName), AppPaths.SafeName(task.Name), StringComparison.Ordinal))
            {
                foreach (var root in new[] { AppPaths.ContentShotsDir, AppPaths.ContentVideosDir })
                {
                    var oldDir = Path.Combine(root, AppPaths.SafeName(oldName));
                    var newDir = Path.Combine(root, AppPaths.SafeName(task.Name));
                    if (Directory.Exists(oldDir) && !Directory.Exists(newDir)) { try { Directory.Move(oldDir, newDir); } catch { } }
                }
            }
            bool changed = false;
            lock (_lock)
            {
                foreach (var ev in ContentHistory) if (ev.TaskId == task.Id) { ev.TaskName = task.Name; changed = true; }
                if (changed) WriteJson(AppPaths.ContentHistoryFile, ContentHistory);
            }
        }
        ContentTasksChanged?.Invoke();
    }

    public void DeleteContentTask(string taskId, bool removeFiles)
    {
        string? name = null;
        lock (_lock)
        {
            var t = ContentTasks.FirstOrDefault(x => x.Id == taskId);
            if (t == null) return;
            name = t.Name;
            ContentTasks.Remove(t);
            WriteJson(AppPaths.ContentTasksFile, ContentTasks);
            if (removeFiles)
            {
                ContentHistory.RemoveAll(e => e.TaskId == taskId);
                WriteJson(AppPaths.ContentHistoryFile, ContentHistory);
                Alarms.RemoveAll(a => a.Source == "content" && a.TaskId == taskId);
                WriteJson(AppPaths.AlarmsFile, Alarms);
            }
        }
        if (removeFiles && name != null)
        {
            try { if (Directory.Exists(AppPaths.ContentShotFolder(name))) Directory.Delete(AppPaths.ContentShotFolder(name), true); } catch { }
            try { if (Directory.Exists(AppPaths.ContentVideoFolder(name))) Directory.Delete(AppPaths.ContentVideoFolder(name), true); } catch { }
        }
        ContentTasksChanged?.Invoke();
        if (removeFiles) { ContentHistoryChanged?.Invoke(); AlarmsChanged?.Invoke(); }
    }

    public void AddContentEvent(TriggerEvent ev)
    {
        lock (_lock)
        {
            ContentHistory.Insert(0, ev);
            if (ContentHistory.Count > 3000) ContentHistory.RemoveRange(3000, ContentHistory.Count - 3000);
            WriteJson(AppPaths.ContentHistoryFile, ContentHistory);
        }
        ContentHistoryChanged?.Invoke();
    }

    public void RemoveContentEvent(string eventId)
    {
        bool changed;
        lock (_lock)
        {
            changed = ContentHistory.RemoveAll(e => e.Id == eventId) > 0;
            if (changed) WriteJson(AppPaths.ContentHistoryFile, ContentHistory);
        }
        if (changed) ContentHistoryChanged?.Invoke();
    }

    public List<TriggerEvent> SnapshotContentHistory()
    {
        lock (_lock) return ContentHistory.Select(CloneEvent).ToList();
    }

    public void AddAlarm(AlarmRecord alarm)
    {
        lock (_lock)
        {
            Alarms.Insert(0, alarm);
            if (Alarms.Count > 3000) Alarms.RemoveRange(3000, Alarms.Count - 3000);
            WriteJson(AppPaths.AlarmsFile, Alarms);
        }
        AlarmsChanged?.Invoke();
    }

    public List<AlarmRecord> SnapshotAlarms()
    {
        lock (_lock) return Alarms.Select(a => new AlarmRecord
        {
            Id = a.Id, Time = a.Time, Source = a.Source, TaskId = a.TaskId, TaskName = a.TaskName,
            Category = a.Category, Detail = a.Detail, Thumbnail = a.Thumbnail, EventId = a.EventId,
            Acknowledged = a.Acknowledged, AcknowledgedAt = a.AcknowledgedAt
        }).ToList();
    }

    public bool SetAlarmAcknowledged(string alarmId, bool acknowledged)
    {
        bool changed = false;
        lock (_lock)
        {
            var a = Alarms.FirstOrDefault(x => x.Id == alarmId);
            if (a != null)
            {
                a.Acknowledged = acknowledged;
                a.AcknowledgedAt = acknowledged ? DateTime.Now : null;
                WriteJson(AppPaths.AlarmsFile, Alarms);
                changed = true;
            }
        }
        if (changed) AlarmsChanged?.Invoke();
        return changed;
    }

    public int MarkAllAlarmsAcknowledged()
    {
        int n = 0;
        lock (_lock)
        {
            foreach (var a in Alarms.Where(a => !a.Acknowledged))
            {
                a.Acknowledged = true;
                a.AcknowledgedAt = DateTime.Now;
                n++;
            }
            if (n > 0) WriteJson(AppPaths.AlarmsFile, Alarms);
        }
        if (n > 0) AlarmsChanged?.Invoke();
        return n;
    }

    public bool RemoveAlarm(string alarmId)
    {
        bool changed;
        lock (_lock)
        {
            changed = Alarms.RemoveAll(a => a.Id == alarmId) > 0;
            if (changed) WriteJson(AppPaths.AlarmsFile, Alarms);
        }
        if (changed) AlarmsChanged?.Invoke();
        return changed;
    }

    public int ClearAcknowledgedAlarms()
    {
        int n;
        lock (_lock)
        {
            n = Alarms.RemoveAll(a => a.Acknowledged);
            if (n > 0) WriteJson(AppPaths.AlarmsFile, Alarms);
        }
        if (n > 0) AlarmsChanged?.Invoke();
        return n;
    }

    public List<MonitorTask> SnapshotTasks()
    {
        lock (_lock) return Tasks.Select(t => t.Clone()).ToList();
    }

    public MonitorTask? FindTask(string id)
    {
        lock (_lock) return Tasks.FirstOrDefault(t => t.Id == id)?.Clone();
    }

    public void AddOrUpdateTask(MonitorTask task)
    {
        MonitorTask? old;
        lock (_lock)
        {
            var idx = Tasks.FindIndex(t => t.Id == task.Id);
            if (idx >= 0)
            {
                old = Tasks[idx].Clone();
                Tasks[idx] = task;
            }
            else
            {
                old = null;
                Tasks.Add(task);
            }
            WriteJson(AppPaths.TasksFile, Tasks);
        }
        if (old != null && !string.Equals(old.Name, task.Name, StringComparison.Ordinal))
            RenameTaskFolders(old.Name, task.Name);
        TasksChanged?.Invoke();
    }

    private static void RenameTaskFolders(string oldName, string newName)
    {
        if (string.Equals(AppPaths.SafeName(oldName), AppPaths.SafeName(newName), StringComparison.Ordinal)) return;
        foreach (var (root, sub) in new[] { (AppPaths.ShotsDir, "截图"), (AppPaths.VideosDir, "录像") })
        {
            var oldDir = Path.Combine(root, AppPaths.SafeName(oldName));
            var newDir = Path.Combine(root, AppPaths.SafeName(newName));
            if (!Directory.Exists(oldDir) || Directory.Exists(newDir)) continue;
            try { Directory.Move(oldDir, newDir); }
            catch { /* 文件夹被占用时保留原目录，不影响后续截图 */ }
        }
    }

    public void RenameTaskInHistory(string taskId, string newName)
    {
        bool changed = false;
        lock (_lock)
        {
            foreach (var ev in History)
            {
                if (ev.TaskId == taskId) { ev.TaskName = newName; changed = true; }
            }
        }
        if (changed) SaveHistory();
    }

    /// <summary>删除任务；removeFiles=true 时同时删除其截图、录像与历史记录</summary>
    public void DeleteTask(string taskId, bool removeFiles)
    {
        string? name = null;
        lock (_lock)
        {
            var t = Tasks.FirstOrDefault(x => x.Id == taskId);
            if (t == null) return;
            name = t.Name;
            Tasks.Remove(t);
            WriteJson(AppPaths.TasksFile, Tasks);
            if (removeFiles)
            {
                History.RemoveAll(e => e.TaskId == taskId);
                WriteJson(AppPaths.HistoryFile, History);
            }
        }
        if (removeFiles && name != null)
        {
            TryDeleteDir(AppPaths.ShotFolder(name));
            TryDeleteDir(AppPaths.VideoFolder(name));
        }
        TasksChanged?.Invoke();
        if (removeFiles) HistoryChanged?.Invoke();
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    public void AddEvent(TriggerEvent ev)
    {
        lock (_lock)
        {
            History.Insert(0, ev);
            if (History.Count > 3000) History.RemoveRange(3000, History.Count - 3000);
            WriteJson(AppPaths.HistoryFile, History);
        }
        HistoryChanged?.Invoke();
    }

    public void RemoveEvent(string eventId)
    {
        bool changed;
        lock (_lock)
        {
            changed = History.RemoveAll(e => e.Id == eventId) > 0;
            if (changed) WriteJson(AppPaths.HistoryFile, History);
        }
        if (changed) HistoryChanged?.Invoke();
    }

    public List<TriggerEvent> SnapshotHistory()
    {
        lock (_lock) return History.Select(CloneEvent).ToList();
    }

    private static TriggerEvent CloneEvent(TriggerEvent e) => new()
    {
        Id = e.Id, TaskId = e.TaskId, TaskName = e.TaskName, Time = e.Time, Reason = e.Reason,
        Score = e.Score, CaptureMode = e.CaptureMode, DetectionMode = e.DetectionMode,
        Thumbnail = e.Thumbnail, Files = new List<string>(e.Files), TimeImage = e.TimeImage, TimeOverlay = e.TimeOverlay, Video = e.Video, Note = e.Note,
        Behavior = e.Behavior, TimeSource = e.TimeSource
    };

    public TriggerEvent? LatestEventForTask(string taskId)
    {
        lock (_lock)
        {
            var e = History.FirstOrDefault(x => x.TaskId == taskId);
            return e == null ? null : CloneEvent(e);
        }
    }

    public int CountEventsForTask(string taskId)
    {
        lock (_lock) return History.Count(x => x.TaskId == taskId);
    }

    /// <summary>清理过期/超出数量上限的文件，并同步移除失效的历史记录</summary>
    public CleanupResult RunCleanup()
    {
        lock (_cleanupLock)
        {
            var settings = Settings;
            var result = new CleanupResult();
            if (!settings.CleanupEnabled) return result;
            if (SecurityService.IsEnabled && (SecurityService.MasterKey == null || !SecurityService.IsUnlocked)) return result;

            var cutoff = DateTime.Now.AddDays(-settings.KeepDays);
            var perTaskFiles = new Dictionary<string, List<FileInfo>>(StringComparer.OrdinalIgnoreCase);

            void Collect(string root, string prefix)
            {
                try
                {
                    if (!Directory.Exists(root)) return;
                    foreach (var dir in Directory.EnumerateDirectories(root))
                    {
                        // 屏幕分区与摄像头分区各自按任务文件夹独立统计
                        var key = prefix + ":" + Path.GetFileName(dir);
                        List<FileInfo>? list;
                        if (!perTaskFiles.TryGetValue(key, out list))
                        {
                            list = new List<FileInfo>();
                            perTaskFiles[key] = list;
                        }
                        foreach (var f in Directory.EnumerateFiles(dir))
                        {
                            var fi = new FileInfo(f);
                            if (fi.Exists) list.Add(fi);
                        }
                    }
                }
                catch { }
            }

            Collect(AppPaths.ShotsDir, "S");
            Collect(AppPaths.VideosDir, "S");
            Collect(AppPaths.CameraShotsDir, "C");
            Collect(AppPaths.CameraVideosDir, "C");
            Collect(AppPaths.LiveShotsDir, "L");
            Collect(AppPaths.LiveVideosDir, "L");

            foreach (var kv in perTaskFiles)
            {
                var files = kv.Value.OrderBy(f => f.LastWriteTimeUtc).ToList();
                // 1) 超过保留天数的文件
                foreach (var f in files.Where(f => f.LastWriteTime < cutoff).ToList())
                {
                    try
                    {
                        long len = f.Length;
                        f.Delete();
                        files.Remove(f);
                        result.FilesDeleted++;
                        result.BytesFreed += len;
                    }
                    catch { }
                }
                // 2) 超过每个任务最大保留数量的最旧文件
                int max = settings.MaxFilesPerTask;
                while (files.Count > max)
                {
                    var f = files[0];
                    files.RemoveAt(0);
                    try
                    {
                        long len = f.Length;
                        f.Delete();
                        result.FilesDeleted++;
                        result.BytesFreed += len;
                    }
                    catch { }
                }
            }

            bool cameraHistoryChanged = false;
            bool liveHistoryChanged = false;
            // 3) 同步屏幕监控、摄像头监控与实时检测的历史记录
            lock (_lock)
            {
                List<TriggerEvent> CleanList(List<TriggerEvent> source, out int removed)
                {
                    var kept = new List<TriggerEvent>(source.Count);
                    foreach (var ev in source)
                    {
                        if (!ev.IsLocked && ev.Time < cutoff) continue;
                        if (ev.IsTimeOnly) { kept.Add(ev); continue; }
                        ev.Files = ev.Files.Where(rel => File.Exists(AppPaths.ToAbs(rel))).ToList();
                        bool videoOk = !string.IsNullOrEmpty(ev.Video) && File.Exists(AppPaths.ToAbs(ev.Video));
                        if (!videoOk) ev.Video = "";
                        bool timeOk = !string.IsNullOrEmpty(ev.TimeImage) && File.Exists(AppPaths.ToAbs(ev.TimeImage));
                        if (!timeOk) ev.TimeImage = "";
                        bool thumbOk = !string.IsNullOrEmpty(ev.Thumbnail) && File.Exists(AppPaths.ToAbs(ev.Thumbnail));
                        if (!thumbOk) ev.Thumbnail = ev.Files.FirstOrDefault() ?? (timeOk ? ev.TimeImage : "");
                        if (ev.Files.Count == 0 && !videoOk && !timeOk) continue;
                        kept.Add(ev);
                    }
                    removed = source.Count - kept.Count;
                    return kept;
                }

                var keptScreen = CleanList(History, out int removedScreen);
                result.EventsRemoved = removedScreen;
                bool screenChanged = removedScreen > 0;
                if (screenChanged)
                {
                    History = keptScreen;
                    WriteJson(AppPaths.HistoryFile, History);
                }

                var keptCamera = CleanList(CameraHistory, out int removedCamera);
                result.EventsRemoved += removedCamera;
                cameraHistoryChanged = removedCamera > 0;
                if (cameraHistoryChanged)
                {
                    CameraHistory = keptCamera;
                    WriteJson(AppPaths.CameraHistoryFile, CameraHistory);
                }

                var keptLive = CleanList(LiveHistory, out int removedLive);
                result.EventsRemoved += removedLive;
                liveHistoryChanged = removedLive > 0;
                if (liveHistoryChanged)
                {
                    LiveHistory = keptLive;
                    WriteJson(AppPaths.LiveHistoryFile, LiveHistory);
                }

                int removedAlarms = Alarms.RemoveAll(a => a.Time < cutoff);
                if (removedAlarms > 0) WriteJson(AppPaths.AlarmsFile, Alarms);

                // 总容量上限兜底：超出上限时，按文件时间从旧到新清理（已锁定的重要事件及其文件不参与清理）
                long maxTotal = settings.CleanupMaxTotalMB;
                if (maxTotal > 0)
                {
                    var lockedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var ev in History.Concat(CameraHistory).Concat(LiveHistory).Where(e => e.IsLocked))
                    {
                        foreach (var rel in ev.Files)
                        {
                            var abs = AppPaths.ToAbs(rel);
                            if (!string.IsNullOrEmpty(abs)) lockedFiles.Add(abs);
                        }
                        foreach (var rel in new[] { ev.Video, ev.TimeImage, ev.Thumbnail })
                        {
                            var abs = AppPaths.ToAbs(rel);
                            if (!string.IsNullOrEmpty(abs)) lockedFiles.Add(abs);
                        }
                    }
                    var allFiles = new List<FileInfo>();
                    foreach (var root in new[] { AppPaths.ShotsDir, AppPaths.VideosDir, AppPaths.CameraShotsDir, AppPaths.CameraVideosDir, AppPaths.LiveShotsDir, AppPaths.LiveVideosDir })
                    {
                        try
                        {
                            if (!Directory.Exists(root)) continue;
                            foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                                allFiles.Add(new FileInfo(f));
                        }
                        catch { }
                    }
                    long total = 0;
                    foreach (var f in allFiles.OrderBy(f => f.LastWriteTimeUtc))
                    {
                        try
                        {
                            if (!f.Exists) continue;
                            if (lockedFiles.Contains(f.FullName)) continue;
                            total += f.Length;
                            if (total <= maxTotal * 1024L * 1024L) continue;
                            f.Delete();
                            result.FilesDeleted++;
                            result.BytesFreed += f.Length;
                        }
                        catch { }
                    }
                }

                Settings.LastCleanupAt = DateTime.Now;
                WriteJson(AppPaths.SettingsFile, Settings);
            }

            if (result.FilesDeleted > 0 || result.EventsRemoved > 0) HistoryChanged?.Invoke();
            if (cameraHistoryChanged) CameraHistoryChanged?.Invoke();
            if (liveHistoryChanged) LiveHistoryChanged?.Invoke();
            return result;
        }
    }

    /// <summary>获取某任务文件夹下的所有文件信息（截图 + 录像）</summary>
    public static List<FileInfo> GetTaskFiles(string taskName)
    {
        var list = new List<FileInfo>();
        foreach (var root in new[] { AppPaths.ShotFolder(taskName), AppPaths.VideoFolder(taskName) })
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var f in Directory.EnumerateFiles(root))
                {
                    var fi = new FileInfo(f);
                    if (fi.Exists) list.Add(fi);
                }
            }
            catch { }
        }
        return list;
    }
}
