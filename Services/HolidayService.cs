using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Guanlan.Services;

public sealed class HolidayDayInfo
{
    public string Date { get; set; } = "";
    public bool IsOffDay { get; set; }
    public string Name { get; set; } = "";
}

public sealed class HolidayYearCache
{
    public int Year { get; set; }
    public DateTime FetchedAt { get; set; }
    public List<HolidayDayInfo> Days { get; set; } = new();
}

/// <summary>
/// 法定节假日服务：内置 2026/2027 兜底数据，联网自动获取当年及次年法定节假日与调休安排（holiday-cn），缓存到 数据\holidays.json；
/// 支持用户手动修正（数据\holiday_overrides.json，true=放假，false=调休补班）。断网时自动使用缓存/内置表。
/// </summary>
public static class HolidayService
{
    private static readonly object _gate = new();
    private static readonly Dictionary<int, HolidayYearCache> _years = new();
    private static readonly Dictionary<string, bool> _overrides = new(StringComparer.Ordinal);
    private static readonly HttpClient Http = CreateHttp();
    private static bool _loaded;
    private static int _refreshing;

    public static event Action? Changed;
    public static DateTime LastUpdated { get; private set; } = DateTime.MinValue;
    public static string LastMessage { get; private set; } = "尚未更新";

    // 内置兜底（holiday-cn：date:isOffDay，1=法定放假日，0=调休补班日）
    private static readonly Dictionary<int, string> Embedded = new()
    {
        [2026] = "2026-01-01:1,2026-01-02:1,2026-01-03:1,2026-01-04:0,2026-02-14:0,2026-02-15:1,2026-02-16:1,2026-02-17:1,2026-02-18:1,2026-02-19:1,2026-02-20:1,2026-02-21:1,2026-02-22:1,2026-02-23:1,2026-02-28:0,2026-04-04:1,2026-04-05:1,2026-04-06:1,2026-05-01:1,2026-05-02:1,2026-05-03:1,2026-05-04:1,2026-05-05:1,2026-05-09:0,2026-06-19:1,2026-06-20:1,2026-06-21:1,2026-09-20:0,2026-09-25:1,2026-09-26:1,2026-09-27:1,2026-10-01:1,2026-10-02:1,2026-10-03:1,2026-10-04:1,2026-10-05:1,2026-10-06:1,2026-10-07:1,2026-10-10:0",
        [2027] = "2027-01-01:1,2027-01-02:1,2027-01-03:1,2027-01-31:0,2027-02-05:1,2027-02-06:1,2027-02-07:1,2027-02-08:1,2027-02-09:1,2027-02-10:1,2027-02-11:1,2027-02-12:1,2027-02-13:1,2027-02-14:0,2027-04-03:1,2027-04-04:1,2027-04-05:1,2027-05-01:1,2027-05-02:1,2027-05-03:1,2027-05-04:1,2027-05-05:1,2027-05-08:0,2027-06-09:1,2027-09-15:1,2027-09-26:0,2027-10-01:1,2027-10-02:1,2027-10-03:1,2027-10-04:1,2027-10-05:1,2027-10-06:1,2027-10-07:1,2027-10-09:0"
    };

    private static HttpClient CreateHttp()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        try { c.DefaultRequestHeaders.UserAgent.ParseAdd("GuanlanVigil/1.2.1"); } catch { }
        return c;
    }

    private static string CacheFile => Path.Combine(AppPaths.DataDir, "holidays.json");
    private static string OverrideFile => Path.Combine(AppPaths.DataDir, "holiday_overrides.json");

    public static void Load()
    {
        lock (_gate)
        {
            if (_loaded) return;
            _loaded = true;
            _years.Clear();
            _overrides.Clear();
            foreach (var kv in Embedded) _years[kv.Key] = ParseEmbedded(kv.Key, kv.Value);
            try
            {
                if (File.Exists(CacheFile))
                {
                    var arr = JsonSerializer.Deserialize<List<HolidayYearCache>>(File.ReadAllText(CacheFile, Encoding.UTF8));
                    if (arr != null)
                        foreach (var y in arr)
                            if (y != null && y.Year > 2000 && y.Days.Count > 0)
                            {
                                _years[y.Year] = y;
                                if (y.FetchedAt > LastUpdated) LastUpdated = y.FetchedAt;
                            }
                }
            }
            catch { }
            try
            {
                if (File.Exists(OverrideFile))
                {
                    var d = JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(OverrideFile, Encoding.UTF8));
                    if (d != null) foreach (var kv in d) _overrides[kv.Key] = kv.Value;
                }
            }
            catch { }
            LastMessage = LastUpdated == DateTime.MinValue ? "使用内置节假日表（2026–2027）" : $"上次更新：{LastUpdated:yyyy-MM-dd HH:mm}";
        }
    }

    private static HolidayYearCache ParseEmbedded(int year, string spec)
    {
        var y = new HolidayYearCache { Year = year, FetchedAt = DateTime.MinValue };
        foreach (var part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split(':');
            if (kv.Length != 2) continue;
            y.Days.Add(new HolidayDayInfo { Date = kv[0], IsOffDay = kv[1] == "1" });
        }
        return y;
    }

    public static void SaveOverrides()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(OverrideFile, JsonSerializer.Serialize(_overrides), new UTF8Encoding(false));
        }
        catch { }
    }

    public static Dictionary<string, bool> GetOverrides()
    {
        Load();
        lock (_gate) return new Dictionary<string, bool>(_overrides);
    }

    public static void SetOverride(DateOnly date, bool isOffDay)
    {
        Load();
        lock (_gate) { _overrides[date.ToString("yyyy-MM-dd")] = isOffDay; SaveOverrides(); }
        Changed?.Invoke();
    }

    public static void RemoveOverride(string date)
    {
        Load();
        lock (_gate) { if (_overrides.Remove(date)) SaveOverrides(); }
        Changed?.Invoke();
    }

    private static bool? Lookup(DateOnly date, out string name)
    {
        Load();
        string key = date.ToString("yyyy-MM-dd");
        lock (_gate)
        {
            if (_overrides.TryGetValue(key, out bool ov)) { name = ov ? "手动修正：法定节假日（放假）" : "手动修正：调休补班日"; return ov; }
            if (_years.TryGetValue(date.Year, out var y))
            {
                var d = y.Days.FirstOrDefault(x => x.Date == key);
                if (d != null) { name = string.IsNullOrEmpty(d.Name) ? (d.IsOffDay ? "法定节假日" : "调休补班日") : d.Name + (d.IsOffDay ? "" : "（调休补班）"); return d.IsOffDay; }
            }
        }
        name = "";
        return null;
    }

    /// <summary>是否为法定放假日（含调休形成的连休日与手动修正）</summary>
    public static bool IsStatutoryHoliday(DateOnly date) => Lookup(date, out _) == true;

    /// <summary>是否为调休补班日（周末但需要上班）</summary>
    public static bool IsMakeupWorkday(DateOnly date) => Lookup(date, out _) == false;

    public static string DescribeDay(DateOnly date)
    {
        var v = Lookup(date, out string name);
        if (v == true) return name;
        if (v == false) return name;
        return date.DayOfWeek switch
        {
            DayOfWeek.Saturday or DayOfWeek.Sunday => "周末",
            _ => "工作日"
        };
    }

    /// <summary>
    /// 定时日期判定（所有定时任务共用）：
    /// · 法定放假日：按该时段的“法定节假日运行 / 不运行”选项（holidayRun）决定，运行时不看星期；
    /// · 调休补班日：按工作日处理——周一至周五有勾选任一天即运行，否则回退到实际星期勾选；
    /// · 普通日期：按实际星期的勾选。
    /// </summary>
    public static bool IsScheduleDayAllowed(bool[]? days, DayOfWeek actualDay, DateTime date, bool holidayRun)
    {
        var d = DateOnly.FromDateTime(date);
        if (IsStatutoryHoliday(d)) return holidayRun;
        bool[] arr = (days != null && days.Length == 7) ? days : new[] { true, true, true, true, true, true, true };
        if (IsMakeupWorkday(d))
        {
            bool anyWeekday = arr[1] || arr[2] || arr[3] || arr[4] || arr[5];
            return anyWeekday ? true : arr[(int)actualDay];
        }
        return arr[(int)actualDay];
    }

    /// <summary>联网获取当年及次年法定节假日（jsDelivr 优先，GitHub API 兜底）；失败保留缓存/内置表</summary>
    public static async Task<(bool Ok, string Message)> RefreshAsync(bool force = false)
    {
        Load();
        int year = DateTime.Now.Year;
        if (!force && LastUpdated.Date == DateTime.Today && _years.ContainsKey(year) && _years.ContainsKey(year + 1) && _years[year].FetchedAt > DateTime.MinValue)
            return (true, LastMessage);
        if (Interlocked.Exchange(ref _refreshing, 1) != 0) return (false, "正在更新法定节假日…");
        try
        {
            var fetched = new List<HolidayYearCache>();
            var errors = new List<string>();
            foreach (int y in new[] { year, year + 1 })
            {
                var data = await TryFetchYearAsync(y).ConfigureAwait(false);
                if (data != null && data.Days.Count > 0) fetched.Add(data);
                else errors.Add(y.ToString());
            }
            if (fetched.Count > 0)
            {
                lock (_gate)
                {
                    foreach (var f in fetched) _years[f.Year] = f;
                    LastUpdated = DateTime.Now;
                    try
                    {
                        Directory.CreateDirectory(AppPaths.DataDir);
                        File.WriteAllText(CacheFile, JsonSerializer.Serialize(_years.Values.ToList()), new UTF8Encoding(false));
                    }
                    catch { }
                }
                LastMessage = errors.Count == 0 ? $"已更新 {year}/{year + 1} 年法定节假日（{DateTime.Now:MM-dd HH:mm}）" : $"已更新部分年份（{string.Join("、", errors)} 获取失败，使用缓存/内置表）";
                Changed?.Invoke();
                return (true, LastMessage);
            }
            LastMessage = "联网获取法定节假日失败，继续使用缓存/内置表";
            Changed?.Invoke();
            return (false, LastMessage);
        }
        catch (Exception ex)
        {
            LastMessage = "获取法定节假日失败：" + ex.Message + "（继续使用缓存/内置表）";
            Changed?.Invoke();
            return (false, LastMessage);
        }
        finally { Interlocked.Exchange(ref _refreshing, 0); }
    }

    private static async Task<HolidayYearCache?> TryFetchYearAsync(int year)
    {
        // 1) jsDelivr 镜像（holiday-cn 数据）
        try
        {
            string url = $"https://cdn.jsdelivr.net/gh/NateScarlet/holiday-cn@master/{year}.json";
            using var resp = await Http.GetAsync(url).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                var parsed = ParseHolidayCn(json, year);
                if (parsed != null) return parsed;
            }
        }
        catch { }
        // 2) GitHub API contents 兜底（base64）
        try
        {
            string url = $"https://api.github.com/repos/NateScarlet/holiday-cn/contents/{year}.json";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "GuanlanVigil/1.2.1");
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var resp = await Http.SendAsync(req).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
                if (doc.RootElement.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                {
                    var b64 = (c.GetString() ?? "").Replace("\n", "").Replace("\r", "");
                    var json = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                    var parsed = ParseHolidayCn(json, year);
                    if (parsed != null) return parsed;
                }
            }
        }
        catch { }
        return null;
    }

    private static HolidayYearCache? ParseHolidayCn(string json, int year)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("days", out var days) || days.ValueKind != JsonValueKind.Array) return null;
            var result = new HolidayYearCache { Year = year, FetchedAt = DateTime.Now };
            foreach (var d in days.EnumerateArray())
            {
                string date = d.TryGetProperty("date", out var de) ? (de.GetString() ?? "") : "";
                if (date.Length != 10) continue;
                bool off = d.TryGetProperty("isOffDay", out var oe) && oe.ValueKind == JsonValueKind.True;
                string name = d.TryGetProperty("name", out var ne) ? (ne.GetString() ?? "") : "";
                result.Days.Add(new HolidayDayInfo { Date = date, IsOffDay = off, Name = name });
            }
            return result.Days.Count > 0 ? result : null;
        }
        catch { return null; }
    }
}
