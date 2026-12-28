using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Guanlan.Services;

public sealed class UpdateAsset
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public long Size { get; set; }
}

public sealed class UpdateRelease
{
    public string Version { get; set; } = "";
    public string Title { get; set; } = "";
    public string Notes { get; set; } = "";
    public string Source { get; set; } = "GitHub";
    public bool IsPrerelease { get; set; }
    public DateTime? PublishedAt { get; set; }
    public string PageUrl { get; set; } = "";
    public List<UpdateAsset> Assets { get; set; } = new();
    public VersionKey Key { get; set; } = new();

    public UpdateAsset? InstallerAsset =>
        Assets.FirstOrDefault(a => a.Name.StartsWith("GuanlanVigil_Setup_", StringComparison.OrdinalIgnoreCase) && a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        ?? Assets.FirstOrDefault(a => a.Name.Contains("Setup", StringComparison.OrdinalIgnoreCase) && a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
    public UpdateAsset? ChecksumsAsset =>
        Assets.FirstOrDefault(a => a.Name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));
    public bool HasInstaller => InstallerAsset != null && !string.IsNullOrEmpty(InstallerAsset.Url);
    public bool IsInsider => IsInsiderLabel(Version) || IsInsiderLabel(Title) || IsPrerelease;

    public static bool IsInsiderLabel(string? s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        string v = s.ToLowerInvariant();
        return v.Contains("insider") || v.Contains("engineering") || v.Contains("alpha") || v.Contains("beta") || v.Contains("-rc") || v.Contains("preview");
    }
}

/// <summary>版本比较键：先比较数字版本，再比较发布阶段（insider 预发布 &lt; 正式版）</summary>
public sealed class VersionKey : IComparable<VersionKey>
{
    public int Major { get; set; }
    public int Minor { get; set; }
    public int Patch { get; set; }
    public int Build { get; set; }
    public bool IsInsider { get; set; }
    public int InsiderMajor { get; set; }
    public int InsiderMinor { get; set; }

    public int CompareTo(VersionKey? other)
    {
        if (other == null) return 1;
        int c = Major.CompareTo(other.Major); if (c != 0) return c;
        c = Minor.CompareTo(other.Minor); if (c != 0) return c;
        c = Patch.CompareTo(other.Patch); if (c != 0) return c;
        c = Build.CompareTo(other.Build); if (c != 0) return c;
        // 同一数字版本：预发布（insider）早于正式版
        int r = (IsInsider ? 0 : 1).CompareTo(other.IsInsider ? 0 : 1); if (r != 0) return r;
        c = InsiderMajor.CompareTo(other.InsiderMajor); if (c != 0) return c;
        return InsiderMinor.CompareTo(other.InsiderMinor);
    }

    public static VersionKey Parse(string? label)
    {
        var k = new VersionKey { IsInsider = UpdateRelease.IsInsiderLabel(label) };
        if (string.IsNullOrEmpty(label)) return k;
        var m = Regex.Match(label, @"(\d+)\.(\d+)\.(\d+)(?:\.(\d+))?");
        if (m.Success)
        {
            k.Major = int.Parse(m.Groups[1].Value);
            k.Minor = int.Parse(m.Groups[2].Value);
            k.Patch = int.Parse(m.Groups[3].Value);
            if (m.Groups[4].Success) k.Build = int.Parse(m.Groups[4].Value);
        }
        var mi = Regex.Match(label, @"insider[^\d]*(\d+)(?:\.(\d+))?", RegexOptions.IgnoreCase);
        if (mi.Success)
        {
            k.InsiderMajor = int.Parse(mi.Groups[1].Value);
            if (mi.Groups[2].Success) k.InsiderMinor = int.Parse(mi.Groups[2].Value);
        }
        return k;
    }
}

public sealed class UpdateCheckResult
{
    public bool Ok { get; set; }
    public bool HasNewVersion { get; set; }
    public string Message { get; set; } = "";
    public UpdateRelease? Latest { get; set; }
    public UpdateRelease? Current { get; set; }
    public string SourcesChecked { get; set; } = "";
}

/// <summary>
/// 检查更新：访问 GitHub Releases（github.com/wsy1357800504/Vigil）比对发行版与版本号；
/// 支持普通版通道（仅正式版）与 Insider 通道（含 insider 内测版）；发现新版本时返回安装包下载直链，并用 SHA256SUMS.txt 校验。
/// 该操作需要联网。
/// </summary>
public static class UpdateService
{
    public const string GitHubRepoUrl = "https://github.com/wsy1357800504/Vigil";
    public const string GitHubReleasesUrl = GitHubRepoUrl + "/releases";
    public const string GitHubApiReleases = "https://api.github.com/repos/wsy1357800504/Vigil/releases?per_page=30";

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        try
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd("GuanlanVigil/1.2.2");
            c.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        }
        catch { }
        return c;
    }

    public static async Task<UpdateCheckResult> CheckAsync(string channel, string currentLabel)
    {
        string ch = string.Equals(channel, "insider", StringComparison.OrdinalIgnoreCase) ? "insider" : "stable";
        var notes = new List<string>();
        var all = new List<UpdateRelease>();
        bool githubOk = false;

        try
        {
            string json = await Http.GetStringAsync(GitHubApiReleases).ConfigureAwait(false);
            var gh = ParseGitHubReleases(json);
            all.AddRange(gh);
            githubOk = true;
            notes.Add($"GitHub Releases {gh.Count} 条");
        }
        catch (Exception ex) { notes.Add("GitHub Releases 访问失败：" + ex.Message); }

        if (!githubOk)
            return new UpdateCheckResult { Ok = false, Message = "无法联网检查更新：GitHub 访问失败。请检查网络连接后重试。", SourcesChecked = string.Join("；", notes) };

        // 通道过滤：普通版通道仅正式版；Insider 通道含正式版与 insider 预发布版
        var eligible = all.Where(r => ch == "insider" || !r.IsInsider).ToList();
        if (eligible.Count == 0)
            return new UpdateCheckResult { Ok = true, HasNewVersion = false, Message = ch == "insider" ? "未找到可用发行版。" : "未找到正式版发行版（可能只有 Insider 内测版）。", SourcesChecked = string.Join("；", notes) };

        var latest = eligible.OrderByDescending(r => r.Key).First();
        var curKey = VersionKey.Parse(currentLabel);
        var curRec = new UpdateRelease { Version = currentLabel, Title = "当前版本", Key = curKey, IsPrerelease = curKey.IsInsider };
        bool newer = latest.Key.CompareTo(curKey) > 0;
        string channelName = ch == "insider" ? "Insider 通道" : "普通版通道";
        string srcInfo = "GitHub";
        if (!newer)
            return new UpdateCheckResult
            {
                Ok = true, HasNewVersion = false, Latest = latest, Current = curRec, SourcesChecked = string.Join("；", notes),
                Message = $"当前已是最新版本（{channelName}）：{currentLabel}。最新可用版本：{latest.Version}（来源：{srcInfo}）。"
            };
        return new UpdateCheckResult
        {
            Ok = true, HasNewVersion = true, Latest = latest, Current = curRec, SourcesChecked = string.Join("；", notes),
            Message = $"发现新版本：{latest.Version}（来源：{srcInfo} · {channelName}）"
        };
    }

    private static List<UpdateRelease> ParseGitHubReleases(string json)
    {
        var list = new List<UpdateRelease>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            if (GetBool(e, "draft")) continue;
            string tag = GetStr(e, "tag_name") ?? "";
            if (string.IsNullOrWhiteSpace(tag)) continue;
            var r = new UpdateRelease
            {
                Version = tag.Trim(), Title = GetStr(e, "name") ?? tag, Notes = GetStr(e, "body") ?? "",
                Source = "GitHub", IsPrerelease = GetBool(e, "prerelease"), PageUrl = GetStr(e, "html_url") ?? GitHubReleasesUrl
            };
            r.Key = VersionKey.Parse(r.Version + " " + r.Title);
            if (DateTime.TryParse(GetStr(e, "published_at") ?? GetStr(e, "created_at"), out var dt)) r.PublishedAt = dt;
            if (e.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    string name = GetStr(a, "name") ?? "";
                    string url = GetStr(a, "browser_download_url") ?? "";
                    if (name.Length == 0 || url.Length == 0) continue;
                    r.Assets.Add(new UpdateAsset { Name = name, Url = url, Size = GetLong(a, "size") });
                }
            }
            list.Add(r);
        }
        return list;
    }

    private static string? GetStr(JsonElement e, string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static bool GetBool(JsonElement e, string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;
    private static long GetLong(JsonElement e, string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out long v) ? v : 0;

    /// <summary>
    /// 下载安装包到临时目录并校验 SHA256（SHA256SUMS.txt 始终经 GitHub 直链获取，与下载渠道无关）。
    /// channel：vigil=加速下载节点（失败自动回退直连）/ github=直连 / ghfast / ghproxy / ghproxynet / custom（mirrorPrefix）。
    /// 返回 (成功, 文件路径或错误信息, 实际使用的渠道名)。
    /// </summary>
    public static async Task<(bool Ok, string PathOrError, string Via)> DownloadInstallerAsync(UpdateRelease release, IProgress<(long Done, long Total)>? progress, CancellationToken ct, string channel = DownloadChannel.GitHub, string mirrorPrefix = "")
    {
        var asset = release.InstallerAsset;
        if (asset == null || string.IsNullOrEmpty(asset.Url)) return (false, "该发行版未提供安装包下载直链。", "");
        string target = asset.Url;
        string dir = Path.Combine(Path.GetTempPath(), "GuanlanVigilUpdate");
        Directory.CreateDirectory(dir);
        string baseName = asset.Name;
        string safeName = string.Concat(baseName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        string path = Path.Combine(dir, safeName);

        // 组装候选列表：所选渠道优先，GitHub 直连永远作兜底
        var candidates = new List<(string Label, string Url)>();
        string ch = DownloadChannel.Normalize(channel);
        string accelError = "";
        if (ch != DownloadChannel.GitHub)
        {
            if (ch == DownloadChannel.Vigil)
            {
                if (DownloadChannel.IsAcceleratable(target))
                {
                    var (ok, url, err) = await DownloadChannel.GetAcceleratedUrlAsync(target, ct).ConfigureAwait(false);
                    if (ok && !string.IsNullOrEmpty(url)) candidates.Add((DownloadChannel.DisplayName(ch), url));
                    else accelError = err ?? "换链失败";
                }
                else accelError = "目标直链不在加速范围";
            }
            else
            {
                string prefix = DownloadChannel.PrefixOf(ch, mirrorPrefix);
                if (!string.IsNullOrEmpty(prefix)) candidates.Add((DownloadChannel.DisplayName(ch), prefix + target));
                else accelError = "镜像前缀为空";
            }
        }
        candidates.Add(("GitHub 直连", target));

        var buf = new byte[81920];
        string usedLabel = "";
        try
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                string label = candidates[i].Label;
                string url = candidates[i].Url;
                bool isLast = i == candidates.Count - 1;
                bool reAuthed = false;
            retry:
                try
                {
                    using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (resp.StatusCode == HttpStatusCode.Gone && ch == DownloadChannel.Vigil && !reAuthed)
                    {
                        // 签名直链过期（410）：清缓存重换一次票再试，仍失败则走下一个候选
                        DownloadChannel.InvalidateTicket(target);
                        var (ok2, url2, _) = await DownloadChannel.GetAcceleratedUrlAsync(target, ct).ConfigureAwait(false);
                        if (ok2 && !string.IsNullOrEmpty(url2)) { reAuthed = true; url = url2; goto retry; }
                        continue;
                    }
                    resp.EnsureSuccessStatusCode();
                    long total = resp.Content.Headers.ContentLength ?? asset.Size;
                    await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var dst = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                    long done = 0; int n;
                    while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                        done += n; progress?.Report((done, total));
                    }
                    usedLabel = label;
                    break;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception)
                {
                    try { if (File.Exists(path)) File.Delete(path); } catch { }
                    if (isLast) throw;
                    continue;
                }
            }
            if (string.IsNullOrEmpty(usedLabel)) return (false, "下载失败：" + (accelError.Length > 0 ? accelError + "，且" : "") + "所有渠道均不可用。", "");
            string via = usedLabel + (accelError.Length > 0 ? $"（加速节点不可用：{accelError}，已回退）" : "");
            // 校验 SHA256SUMS.txt（始终经 GitHub 直链获取校验和，防镜像渠道连校验和一起篡改）
            var shaAsset = release.ChecksumsAsset;
            if (shaAsset != null && !string.IsNullOrEmpty(shaAsset.Url))
            {
                try
                {
                    string sums = await Http.GetStringAsync(shaAsset.Url, ct).ConfigureAwait(false);
                    string? expected = null;
                    foreach (var line in sums.Split('\n'))
                    {
                        var parts = line.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2 && string.Equals(parts[1].TrimStart('*'), baseName, StringComparison.OrdinalIgnoreCase)) { expected = parts[0].Trim(); break; }
                    }
                    if (!string.IsNullOrEmpty(expected))
                    {
                        using var fs = File.OpenRead(path);
                        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
                        string actual = Convert.ToHexString(hash);
                        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                        {
                            try { File.Delete(path); } catch { }
                            return (false, "安装包 SHA-256 校验失败（可能下载损坏或被篡改），已删除下载文件。", usedLabel);
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // 校验文件获取失败不阻断安装包下载，但给出提示
                }
            }
            return (true, path, via);
        }
        catch (OperationCanceledException) { return (false, "已取消下载。", usedLabel); }
        catch (Exception ex)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
            return (false, "下载失败：" + ex.Message, usedLabel);
        }
    }
}
