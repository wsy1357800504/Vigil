using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Guanlan.Services;

/// <summary>ClassIsland 课表解析结果（供界面展示与「上课期间不检测」判断）</summary>
public sealed class ClassIslandTimetableStatus
{
    public bool Found { get; init; }
    public string SourcePath { get; init; } = "";
    public string DataDir { get; init; } = "";
    public string ProfilePath { get; init; } = "";
    public string ProfileName { get; init; } = "";
    public string TodayPlanName { get; init; } = "";
    public bool InClass { get; init; }
    public string StateLabel { get; init; } = "";
    /// <summary>当前时段文本，例如「第2节 08:55–09:40 数学」或「课间 09:40–10:00」</summary>
    public string CurrentText { get; init; } = "";
    /// <summary>下节课程文本，例如「下节：第3节 10:00–10:45 英语」</summary>
    public string NextText { get; init; } = "";
    public string Detail { get; init; } = "";

    /// <summary>今日课表时段（TimeType：0=上课 1=课间 2=其它），供课表值守等自动化计算使用</summary>
    public List<DutyPeriod> Periods { get; init; } = new();
}

/// <summary>课表值守用的单个课表时段</summary>
public sealed class DutyPeriod
{
    public TimeSpan Start { get; init; }
    public TimeSpan End { get; init; }
    /// <summary>0=上课 1=课间 2=其它</summary>
    public int Type { get; init; }
}

/// <summary>
/// ClassIsland（2.x）课表读取器：直接读取本机 ClassIsland 档案文件（Profiles\*.json 与 Settings.json），
/// 复刻 ClassIsland 的「当天课表选择 + 当前时间点」判定逻辑，用于判断当前是否正在上课。
/// 纯读取逻辑，不依赖界面与配置；支持便携版（&lt;程序目录&gt;\data）与安装版（%APPDATA%\ClassIsland\Data）。
/// </summary>
public static class ClassIslandTimetable
{
    private static readonly Guid DefaultGroupGuid = new("ACAF4EF0-E261-4262-B941-34EA93CB4369");

    private sealed class TlItem
    {
        public TimeSpan Start;
        public TimeSpan End;
        public int TimeType;
        public Guid DefaultClassId;
    }

    private sealed class TimeLayout
    {
        public string Name = "";
        public List<TlItem> Items = new();
    }

    private sealed class ClassEntry
    {
        public Guid SubjectId;
        public bool Enabled = true;
    }

    private sealed class ClassPlan
    {
        public Guid Id = Guid.Empty;
        public string Name = "";
        public Guid TimeLayoutId = Guid.Empty;
        public int WeekDay;
        public int WeekCountDiv;
        public int WeekCountDivTotal = 2;
        public bool IsOverlay;
        public bool IsEnabled = true;
        public Guid Group = DefaultGroupGuid;
        public List<ClassEntry> Classes = new();
    }

    private sealed class SettingsData
    {
        public string SelectedProfile = "Default.json";
        public DateTime SingleWeekStartTime = DateTime.Today.AddDays(-(int)DateTime.Today.DayOfWeek);
        public int MultiWeekRotationMaxCycle = 4;
        public List<int> RotationOffset = new() { -1, -1, 0, 0, 0 };

        public int GetOffset(int cycleLength)
        {
            if (RotationOffset == null || cycleLength < 0 || cycleLength >= RotationOffset.Count) return 0;
            return RotationOffset[cycleLength];
        }
    }

    /// <summary>从命令行字符串中提取可执行文件路径（支持带引号或空格路径）</summary>
    public static string ParseExeFromCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return "";
        string s = command.Trim();
        if (s.StartsWith("\""))
        {
            int end = s.IndexOf('"', 1);
            return end > 1 ? s.Substring(1, end - 1) : "";
        }
        int idx = 0;
        while (idx < s.Length && !char.IsWhiteSpace(s[idx])) idx++;
        return s.Substring(0, idx).Trim('"');
    }

    public static bool LooksLikeDataRoot(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return false;
            return File.Exists(Path.Combine(dir, "Settings.json")) || Directory.Exists(Path.Combine(dir, "Profiles"));
        }
        catch { return false; }
    }

    /// <summary>在给定目录（ClassIsland 程序目录、data 目录或可执行文件路径）下定位数据根目录</summary>
    public static string? FindDataRoot(string? baseDir)
    {
        if (string.IsNullOrWhiteSpace(baseDir)) return null;
        try
        {
            string dir = baseDir.Trim().Trim('"');
            if (dir.Length == 0) return null;
            if (dir.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                dir = Path.GetDirectoryName(dir) ?? dir;
            else if (File.Exists(dir))
                dir = Path.GetDirectoryName(dir) ?? dir;
            foreach (var cand in new[] { Path.Combine(dir, "data"), dir })
            {
                try
                {
                    if (LooksLikeDataRoot(cand)) return Path.GetFullPath(cand);
                }
                catch { }
            }
        }
        catch { }
        return null;
    }

    /// <summary>解析并判断指定 ClassIsland 数据目录在 now 时刻是否正在上课</summary>
    public static ClassIslandTimetableStatus Evaluate(string dataRoot, DateTime now, string sourcePath = "")
    {
        if (string.IsNullOrWhiteSpace(dataRoot) || !Directory.Exists(dataRoot))
            return NotFound("未找到 ClassIsland 数据目录", dataRoot, sourcePath);
        try
        {
            var settings = ReadSettings(Path.Combine(dataRoot, "Settings.json"));
            string profilesDir = Path.Combine(dataRoot, "Profiles");
            string? profilePath = PickProfileFile(profilesDir, settings.SelectedProfile);
            if (profilePath == null)
                return NotFound("已找到 ClassIsland 目录，但未找到课表档案（Profiles）", dataRoot, sourcePath);
            using var doc = TryLoadJson(profilePath, out string loadError);
            if (doc == null)
                return NotFound("读取 ClassIsland 课表档案失败：" + loadError, dataRoot, sourcePath, profilePath);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return NotFound("ClassIsland 课表档案格式无法识别", dataRoot, sourcePath, profilePath);

            var layouts = ParseTimeLayouts(root);
            var plans = ParseClassPlans(root, out var plansById);
            var subjects = ParseSubjects(root);
            var ordered = ParseOrderedSchedules(root);

            Guid selectedGroup = GetGuid(root, "SelectedClassPlanGroupId", DefaultGroupGuid);
            bool overlayEnabled = GetBool(root, "IsOverlayClassPlanEnabled", false);
            Guid? tempPlanId = GetNullableGuid(root, "TempClassPlanId");
            DateTime tempSetup = GetDateTime(root, "TempClassPlanSetupTime") ?? DateTime.MinValue;
            bool tempGroupEnabled = GetBool(root, "IsTempClassPlanGroupEnabled", false);
            Guid? tempGroupId = GetNullableGuid(root, "TempClassPlanGroupId");
            DateTime tempGroupExpire = GetDateTime(root, "TempClassPlanGroupExpireTime") ?? DateTime.MinValue;
            int tempGroupType = GetInt(root, "TempClassPlanGroupType", 1); // 0=Override, 1=Inherit

            DateTime date = now.Date;
            ClassPlan? plan = null;

            // 1) 预定课表（OrderedSchedules）
            if (ordered.TryGetValue(date, out var orderedId) && plansById.TryGetValue(orderedId, out var orderedPlan)
                && (!orderedPlan.IsOverlay || overlayEnabled))
                plan = orderedPlan;

            // 2) 临时课表（TempClassPlanId，设置当天有效）
            if (plan == null && tempPlanId is Guid tpid && plansById.TryGetValue(tpid, out var tempPlan)
                && tempSetup.Date >= date)
                plan = tempPlan;

            // 3) 按课表群 / 星期 / 多周轮换规则匹配当天课表
            if (plan == null)
            {
                var candidates = new List<(int Rank, int Index, ClassPlan Plan)>();
                for (int i = 0; i < plans.Count; i++)
                {
                    var p = plans[i];
                    Guid g = p.Group;
                    bool matchGlobal = g == Guid.Empty;
                    bool matchDefault = g == selectedGroup;
                    bool matchTemp = tempGroupId.HasValue && g == tempGroupId.Value;
                    bool include;
                    if (tempGroupEnabled && tempGroupId.HasValue && tempGroupExpire.Date >= date)
                        include = tempGroupType == 1 ? (matchDefault || matchTemp || matchGlobal) : (matchTemp || matchGlobal);
                    else
                        include = matchDefault || matchGlobal;
                    if (!include) continue;
                    int rank = tempGroupId.HasValue && g == tempGroupId.Value ? 3 : (g == selectedGroup ? 2 : (g == Guid.Empty ? 1 : 0));
                    candidates.Add((rank, i, p));
                }
                foreach (var c in candidates.OrderByDescending(x => x.Rank).ThenBy(x => x.Index))
                {
                    if (CheckClassPlan(c.Plan, date, selectedGroup, tempGroupId, settings))
                    {
                        plan = c.Plan;
                        break;
                    }
                }
            }

            string profileName = Path.GetFileName(profilePath);
            if (plan == null)
            {
                return new ClassIslandTimetableStatus
                {
                    Found = true,
                    SourcePath = sourcePath,
                    DataDir = dataRoot,
                    ProfilePath = profilePath,
                    ProfileName = profileName,
                    TodayPlanName = "",
                    InClass = false,
                    StateLabel = "今日无课表",
                    Detail = "今日没有适用的课表安排（周末 / 节假日 / 未设置当天课表）"
                };
            }

            var todayPlan = plan;
            if (todayPlan.TimeLayoutId == Guid.Empty || !layouts.TryGetValue(todayPlan.TimeLayoutId, out var layout) || layout.Items.Count == 0)
            {
                return new ClassIslandTimetableStatus
                {
                    Found = true,
                    SourcePath = sourcePath,
                    DataDir = dataRoot,
                    ProfilePath = profilePath,
                    ProfileName = profileName,
                    TodayPlanName = todayPlan.Name,
                    InClass = false,
                    StateLabel = "今日无课表",
                    Detail = "今日课表没有可用的时间表"
                };
            }

            // 复刻 ClassIsland 的有效时间点：禁用课程（ClassInfo.IsEnabled=false）本身及相邻课间会被折叠掉
            var classIndex = new Dictionary<TlItem, int>();
            var type0 = new List<TlItem>();
            foreach (var it in layout.Items)
            {
                if (it.TimeType == 0)
                {
                    classIndex[it] = type0.Count;
                    type0.Add(it);
                }
            }
            bool IsClassEnabled(TlItem it)
            {
                if (!classIndex.TryGetValue(it, out int ci)) return true;
                return ci < todayPlan.Classes.Count ? todayPlan.Classes[ci].Enabled : true;
            }
            var display = layout.Items.Where(x => x.TimeType is 0 or 1 or 2).ToList();
            var removed = new HashSet<TlItem>();
            bool prevEnabled = true;
            foreach (var it in display)
            {
                if (classIndex.ContainsKey(it)) prevEnabled = IsClassEnabled(it);
                if (!prevEnabled) removed.Add(it);
            }
            prevEnabled = true;
            for (int i = display.Count - 1; i >= 0; i--)
            {
                var it = display[i];
                if (classIndex.ContainsKey(it)) prevEnabled = IsClassEnabled(it);
                if (!prevEnabled) removed.Add(it);
            }
            var valid = display.Where(x => !removed.Contains(x)).ToList();

            string SubjectName(TlItem item)
            {
                if (!classIndex.TryGetValue(item, out int ci)) return "";
                Guid sid = ci < todayPlan.Classes.Count ? todayPlan.Classes[ci].SubjectId : Guid.Empty;
                if (sid == Guid.Empty) sid = item.DefaultClassId;
                if (sid != Guid.Empty && subjects.TryGetValue(sid, out string? n) && !string.IsNullOrWhiteSpace(n)) return n;
                return "";
            }
            static string Fmt(TimeSpan t) => t.ToString(@"hh\:mm", CultureInfo.InvariantCulture);

            TimeSpan nowTod = now.TimeOfDay;
            TlItem? current = valid.FirstOrDefault(i => i.TimeType is 0 or 1 && i.Start <= nowTod && nowTod <= i.End);

            bool inClass = false;
            string stateLabel;
            string currentText = "";
            if (current != null && current.TimeType == 0)
            {
                int ci = classIndex.TryGetValue(current, out int idx) ? idx : -1;
                string subj = SubjectName(current);
                inClass = true;
                stateLabel = "上课中";
                currentText = $"第{Math.Max(1, ci + 1)}节 {Fmt(current.Start)}–{Fmt(current.End)}" + (subj.Length > 0 ? " " + subj : "");
            }
            else if (current != null && current.TimeType == 1)
            {
                stateLabel = "课间";
                currentText = $"课间 {Fmt(current.Start)}–{Fmt(current.End)}";
            }
            else
            {
                var nextClass = valid.FirstOrDefault(i => i.TimeType == 0 && i.Start > nowTod);
                stateLabel = nextClass != null ? "未到上课时间" : "已放学";
            }

            var next = valid.FirstOrDefault(i => i.TimeType == 0 && i.Start > nowTod);
            string nextText = "";
            if (next != null)
            {
                int ni = classIndex.TryGetValue(next, out int nidx) ? nidx : -1;
                string subj = SubjectName(next);
                nextText = $"下节：第{Math.Max(1, ni + 1)}节 {Fmt(next.Start)}–{Fmt(next.End)}" + (subj.Length > 0 ? " " + subj : "");
            }

            // 汇总今日有效时段（剔除被折叠/禁用的项），供课表值守自动启停计算
            var periods = new List<DutyPeriod>();
            foreach (var it in display)
            {
                if (removed.Contains(it)) continue;
                periods.Add(new DutyPeriod { Start = it.Start, End = it.End, Type = it.TimeType });
            }

            return new ClassIslandTimetableStatus
            {
                Found = true,
                SourcePath = sourcePath,
                DataDir = dataRoot,
                ProfilePath = profilePath,
                ProfileName = profileName,
                TodayPlanName = todayPlan.Name,
                InClass = inClass,
                StateLabel = stateLabel,
                CurrentText = currentText,
                NextText = nextText,
                Periods = periods
            };
        }
        catch (Exception ex)
        {
            return NotFound("读取 ClassIsland 课表失败：" + ex.Message, dataRoot, sourcePath);
        }
    }

    private static ClassIslandTimetableStatus NotFound(string detail, string dataRoot, string sourcePath, string profilePath = "") => new()
    {
        Found = false,
        SourcePath = sourcePath,
        DataDir = dataRoot ?? "",
        ProfilePath = profilePath ?? "",
        StateLabel = "未检测到 ClassIsland",
        Detail = detail
    };

    private static bool CheckClassPlan(ClassPlan plan, DateTime date, Guid selectedGroup, Guid? tempGroupId, SettingsData settings)
    {
        if (plan.IsOverlay || !plan.IsEnabled) return false;
        if (plan.WeekDay != (int)date.DayOfWeek) return false;
        if (plan.Group != Guid.Empty && plan.Group != selectedGroup
            && !(tempGroupId.HasValue && plan.Group == tempGroupId.Value)) return false;
        if (plan.WeekCountDivTotal > settings.MultiWeekRotationMaxCycle) return false;
        if (plan.WeekCountDiv == 0) return true;
        int cycle = plan.WeekCountDivTotal;
        if (cycle < 2) return false;
        int totalElapsedWeeks = (int)Math.Floor((date.Date - settings.SingleWeekStartTime.Date).TotalDays / 7.0);
        int offset = settings.GetOffset(cycle);
        int pos = (totalElapsedWeeks + offset) % cycle;
        if (pos < 0) pos += cycle;
        return plan.WeekCountDiv == pos + 1;
    }

    private static string? PickProfileFile(string profilesDir, string selectedProfile)
    {
        if (!Directory.Exists(profilesDir)) return null;
        var candidates = new List<string>();
        try
        {
            if (IsManagementEnabled())
                candidates.Add(Path.Combine(profilesDir, "_management-profile.json"));
            if (!string.IsNullOrWhiteSpace(selectedProfile))
                candidates.Add(Path.Combine(profilesDir, Path.GetFileName(selectedProfile.Trim())));
            candidates.Add(Path.Combine(profilesDir, "Default.json"));
            candidates.Add(Path.Combine(profilesDir, "_management-profile.json"));
            foreach (var c in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
                if (File.Exists(c)) return c;
            var first = Directory.GetFiles(profilesDir, "*.json").OrderBy(x => x, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (first != null) return first;
        }
        catch { }
        return null;
    }

    private static bool IsManagementEnabled()
    {
        try
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string p = Path.Combine(local, "ClassIsland", "Management", "Settings.json");
            if (!File.Exists(p)) return false;
            using var doc = TryLoadJson(p, out _);
            if (doc == null) return false;
            return GetBool(doc.RootElement, "IsManagementEnabled", false);
        }
        catch { return false; }
    }

    private static SettingsData ReadSettings(string path)
    {
        var s = new SettingsData();
        try
        {
            if (!File.Exists(path)) return s;
            using var doc = TryLoadJson(path, out _);
            if (doc == null) return s;
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return s;
            s.SelectedProfile = GetString(root, "SelectedProfile", s.SelectedProfile);
            var start = GetDateTime(root, "SingleWeekStartTime");
            if (start.HasValue && start.Value.Year > 1900) s.SingleWeekStartTime = start.Value;
            s.MultiWeekRotationMaxCycle = Math.Clamp(GetInt(root, "MultiWeekRotationMaxCycle", 4), 2, 100);
            if (Prop(root, "MultiWeekRotationOffset", out var off) && off.ValueKind == JsonValueKind.Array)
            {
                var list = new List<int>();
                foreach (var x in off.EnumerateArray())
                {
                    if (x.ValueKind == JsonValueKind.Number && x.TryGetInt32(out int v)) list.Add(v);
                    else list.Add(0);
                }
                if (list.Count > 0) s.RotationOffset = list;
            }
        }
        catch { }
        return s;
    }

    private static Dictionary<Guid, TimeLayout> ParseTimeLayouts(JsonElement root)
    {
        var layouts = new Dictionary<Guid, TimeLayout>();
        if (!Prop(root, "TimeLayouts", out var tls) || tls.ValueKind != JsonValueKind.Object) return layouts;
        foreach (var p in tls.EnumerateObject())
        {
            if (!Guid.TryParse(p.Name, out var id) || p.Value.ValueKind != JsonValueKind.Object) continue;
            var tl = new TimeLayout { Name = GetString(p.Value, "Name") };
            if (Prop(p.Value, "Layouts", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in arr.EnumerateArray())
                {
                    if (it.ValueKind != JsonValueKind.Object) continue;
                    if (!TryParseTime(GetString(it, "StartTime"), out var st) || !TryParseTime(GetString(it, "EndTime"), out var en)) continue;
                    tl.Items.Add(new TlItem
                    {
                        Start = st,
                        End = en,
                        TimeType = GetInt(it, "TimeType", 0),
                        DefaultClassId = GetGuid(it, "DefaultClassId", Guid.Empty)
                    });
                }
            }
            layouts[id] = tl;
        }
        return layouts;
    }

    private static List<ClassPlan> ParseClassPlans(JsonElement root, out Dictionary<Guid, ClassPlan> byId)
    {
        var plans = new List<ClassPlan>();
        byId = new Dictionary<Guid, ClassPlan>();
        if (!Prop(root, "ClassPlans", out var cps) || cps.ValueKind != JsonValueKind.Object) return plans;
        foreach (var p in cps.EnumerateObject())
        {
            if (!Guid.TryParse(p.Name, out var id) || p.Value.ValueKind != JsonValueKind.Object) continue;
            var plan = new ClassPlan
            {
                Id = id,
                Name = GetString(p.Value, "Name"),
                TimeLayoutId = GetGuid(p.Value, "TimeLayoutId", Guid.Empty),
                IsOverlay = GetBool(p.Value, "IsOverlay", false),
                IsEnabled = GetBool(p.Value, "IsEnabled", true),
                Group = GetGuid(p.Value, "AssociatedGroup", DefaultGroupGuid)
            };
            if (Prop(p.Value, "TimeRule", out var tr) && tr.ValueKind == JsonValueKind.Object)
            {
                plan.WeekDay = GetInt(tr, "WeekDay", 0);
                plan.WeekCountDiv = GetInt(tr, "WeekCountDiv", 0);
                plan.WeekCountDivTotal = Math.Max(1, GetInt(tr, "WeekCountDivTotal", 2));
            }
            if (Prop(p.Value, "Classes", out var ca) && ca.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in ca.EnumerateArray())
                {
                    if (c.ValueKind != JsonValueKind.Object) continue;
                    plan.Classes.Add(new ClassEntry
                    {
                        SubjectId = GetGuid(c, "SubjectId", Guid.Empty),
                        Enabled = GetBool(c, "IsEnabled", true)
                    });
                }
            }
            plans.Add(plan);
            byId[id] = plan;
        }
        return plans;
    }

    private static Dictionary<Guid, string> ParseSubjects(JsonElement root)
    {
        var subjects = new Dictionary<Guid, string>();
        if (!Prop(root, "Subjects", out var subs) || subs.ValueKind != JsonValueKind.Object) return subjects;
        foreach (var p in subs.EnumerateObject())
        {
            if (!Guid.TryParse(p.Name, out var sid) || p.Value.ValueKind != JsonValueKind.Object) continue;
            subjects[sid] = GetString(p.Value, "Name");
        }
        return subjects;
    }

    private static Dictionary<DateTime, Guid> ParseOrderedSchedules(JsonElement root)
    {
        var ordered = new Dictionary<DateTime, Guid>();
        if (!Prop(root, "OrderedSchedules", out var os) || os.ValueKind != JsonValueKind.Object) return ordered;
        foreach (var p in os.EnumerateObject())
        {
            if (!DateTime.TryParse(p.Name, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
                if (!DateTime.TryParse(p.Name, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt)) continue;
            Guid id = GetGuid(p.Value, "ClassPlanId", Guid.Empty);
            if (id != Guid.Empty) ordered[dt.Date] = id;
        }
        return ordered;
    }

    // ---------------- JSON 读取辅助 ----------------

    private static JsonDocument? TryLoadJson(string path, out string error)
    {
        error = "";
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonDocument.Parse(fs, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            }
            catch (IOException)
            {
                if (attempt == 0) { try { Thread.Sleep(60); } catch { } continue; }
                error = "文件被占用";
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }
        return null;
    }

    private static bool Prop(JsonElement obj, string name, out JsonElement value)
    {
        value = default;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }
        return false;
    }

    private static string GetString(JsonElement obj, string name, string def = "")
    {
        if (Prop(obj, name, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString() ?? def;
        return def;
    }

    private static bool GetBool(JsonElement obj, string name, bool def)
    {
        if (!Prop(obj, name, out var v)) return def;
        if (v.ValueKind == JsonValueKind.True) return true;
        if (v.ValueKind == JsonValueKind.False) return false;
        return def;
    }

    private static int GetInt(JsonElement obj, string name, int def)
    {
        if (!Prop(obj, name, out var v)) return def;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return n;
        return def;
    }

    private static Guid GetGuid(JsonElement obj, string name, Guid def)
    {
        if (Prop(obj, name, out var v) && v.ValueKind == JsonValueKind.String && Guid.TryParse(v.GetString(), out var g)) return g;
        return def;
    }

    private static Guid? GetNullableGuid(JsonElement obj, string name)
    {
        if (Prop(obj, name, out var v) && v.ValueKind == JsonValueKind.String && Guid.TryParse(v.GetString(), out var g) && g != Guid.Empty) return g;
        return null;
    }

    private static DateTime? GetDateTime(JsonElement obj, string name)
    {
        if (!Prop(obj, name, out var v) || v.ValueKind != JsonValueKind.String) return null;
        string s = v.GetString() ?? "";
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)) return dt;
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt)) return dt;
        return null;
    }

    private static bool TryParseTime(string? s, out TimeSpan t)
    {
        t = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        if (TimeSpan.TryParse(s.Trim(), CultureInfo.InvariantCulture, out t)) return true;
        if (DateTime.TryParse(s.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            t = dt.TimeOfDay;
            return true;
        }
        return false;
    }
}
