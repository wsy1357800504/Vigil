using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Guanlan.Services;

/// <summary>
/// 安装包下载渠道。检查更新（GitHub API）始终直连，不受渠道影响；
/// 只有「下载安装包」这一步按用户选择的渠道进行，失败自动回退 GitHub 直连。
/// </summary>
public static class DownloadChannel
{
    public const string Vigil = "vigil";          // 加速下载节点（csh-vigil-stream，默认）
    public const string GitHub = "github";        // GitHub 直连
    public const string Ghfast = "ghfast";        // ghfast.top
    public const string GhProxy = "ghproxy";      // gh-proxy.com
    public const string GhproxyNet = "ghproxynet";// ghproxy.net
    public const string Custom = "custom";        // 用户自定义前缀（Settings.MirrorPrefix）

    /// <summary>规范渠道 id：未知值回退默认（加速下载节点）</summary>
    public static string Normalize(string? id)
    {
        return id switch
        {
            GitHub => GitHub,
            Ghfast => Ghfast,
            GhProxy => GhProxy,
            GhproxyNet => GhproxyNet,
            Custom => Custom,
            _ => Vigil
        };
    }

    public static string DisplayName(string id) => id switch
    {
        GitHub => "GitHub 直连",
        Ghfast => "ghfast.top",
        GhProxy => "gh-proxy.com",
        GhproxyNet => "ghproxy.net",
        Custom => "自定义镜像前缀",
        _ => "加速下载节点"
    };

    /// <summary>下拉框顺序（默认渠道在最上）</summary>
    public static readonly string[] AllIds = { Vigil, GitHub, Ghfast, GhProxy, GhproxyNet, Custom };

    // ── 公共镜像（前缀拼接式） ────────────────────────────────────────
    private const string GhfastPrefix = "https://ghfast.top/";
    private const string GhProxyPrefix = "https://gh-proxy.com/";
    private const string GhproxyNetPrefix = "https://ghproxy.net/";

    public static string PrefixOf(string id, string customPrefix) => id switch
    {
        Ghfast => GhfastPrefix,
        GhProxy => GhProxyPrefix,
        GhproxyNet => GhproxyNetPrefix,
        Custom => string.IsNullOrWhiteSpace(customPrefix) ? "" : customPrefix.Trim(),
        _ => ""
    };

    // ── 加速节点（csh-vigil-stream） ─────────────────────────────────
    // 详见《Vigil 专用加速下载通道·使用文档》：仅服务 wsy1357800504/Vigil 仓库文件；
    // 两步调用：/auth 换限时签名直链（默认 30 分钟）→ 用 url_ipv4 下载（支持 Range 多次使用）。
    internal const string StreamBaseV4 = "http://209.33.174.187:8096";
    internal const string StreamBaseV6 = "http://[2602:fd6f:1f:2e2::71]:8096";
    internal const string StreamPathD = "/d?";
    /// <summary>换链 TTL（秒）：向服务端申请 30 分钟，客户端按 29 分钟缓存留余量</summary>
    internal const int AuthTtlSeconds = 1800;
    private static readonly TimeSpan CacheMargin = TimeSpan.FromMinutes(1);

    // 调用 KEY（32 位十六进制，按 0x37 / 0x9B 拆分混淆保存，与 DeveloperKey.cs 同一套做法；
    // 密钥轮换：替换两组字节后重新发布即可，服务端侧轮换见使用文档 §五）
    private static readonly byte[] K1 = { 0x00, 0x52, 0x01, 0x51, 0x52, 0x51, 0x04, 0x55, 0x55, 0x53, 0x07, 0x55, 0x54, 0x56, 0x0F, 0x07 };
    private static readonly byte[] K2 = { 0xAD, 0xAA, 0xFF, 0xAD, 0xF8, 0xA9, 0xF8, 0xAA, 0xAD, 0xA3, 0xA8, 0xFA, 0xA8, 0xFD, 0xA9, 0xA2 };

    internal static string AuthKey
    {
        get
        {
            var b = new byte[32];
            for (int i = 0; i < 16; i++) b[i] = (byte)(K1[i] ^ 0x37);
            for (int i = 0; i < 16; i++) b[16 + i] = (byte)(K2[i] ^ 0x9B);
            return System.Text.Encoding.ASCII.GetString(b);
        }
    }

    private static readonly HttpClient AuthHttp = CreateAuthHttp();

    private static HttpClient CreateAuthHttp()
    {
        var c = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };
        try { c.DefaultRequestHeaders.UserAgent.ParseAdd("GuanlanVigil/1.2.2"); } catch { }
        return c;
    }

    /// <summary>
    /// 目标直链能否交给加速节点：仅限 wsy1357800504/Vigil 仓库的 Release 资产 / 归档 / raw
    /// （服务端也做同样白名单，客户端预校验可避免无谓请求）。
    /// </summary>
    public static bool IsAcceleratable(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https") return false;
        if (!string.Equals(u.Host, "github.com", StringComparison.OrdinalIgnoreCase)) return false;
        string p = u.AbsolutePath;
        if (!p.StartsWith("/wsy1357800504/Vigil/", StringComparison.OrdinalIgnoreCase)) return false;
        return p.Contains("/releases/download/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/archive/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/raw/", StringComparison.OrdinalIgnoreCase);
    }

    // 票据缓存（仅内存，不落盘）：目标直链 → (签名直链, 过期时刻)
    private static readonly ConcurrentDictionary<string, (string Url, DateTime ExpiresAt)> Tickets = new();

    /// <summary>清除指定目标的缓存票据（下载遇 410 过期时调用）</summary>
    public static void InvalidateTicket(string target) => Tickets.TryRemove(target, out _);

    /// <summary>
    /// 换取限时签名直链。返回 (成功, 签名直链或 null, 失败原因)。
    /// 401/403/429/超时等一律失败返回，由调用方按方案 §3.2 回退 GitHub 直连，绝不在此重试。
    /// </summary>
    public static async Task<(bool Ok, string? Url, string? Error)> GetAcceleratedUrlAsync(string target, CancellationToken ct = default)
    {
        if (!IsAcceleratable(target)) return (false, null, "目标直链不在加速范围（仅限本仓库 Release 资产）");

        if (Tickets.TryGetValue(target, out var cached) && DateTime.UtcNow < cached.ExpiresAt)
            return (true, cached.Url, null);

        try
        {
            string authUrl = $"{StreamBaseV4}/auth?key={Uri.EscapeDataString(AuthKey)}&u={Uri.EscapeDataString(target)}&ttl={AuthTtlSeconds}";
            using var resp = await AuthHttp.GetAsync(authUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.Unauthorized) return (false, null, "加速节点鉴权失败（KEY 无效）");
            if (resp.StatusCode == HttpStatusCode.Forbidden) return (false, null, "加速节点拒绝（签名无效）");
            if ((int)resp.StatusCode == 429) return (false, null, "加速节点限流中");
            if (resp.StatusCode == HttpStatusCode.BadRequest) return (false, null, "加速节点不接受该直链");
            resp.EnsureSuccessStatusCode();

            // 响应体限制 8 KiB，严格解析，容忍服务端新增字段
            var bytes = new byte[8192];
            await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            int n = await s.ReadAsync(bytes.AsMemory(0, bytes.Length), ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(bytes, 0, n));
            if (!doc.RootElement.TryGetProperty("url_ipv4", out var v4) || v4.ValueKind != JsonValueKind.String)
                return (false, null, "加速节点响应格式异常");
            string? url = v4.GetString();
            // 返回的下载地址必须就是本节点（境内优先 url_ipv4；海外用 v4 同样可用）
            if (string.IsNullOrEmpty(url) ||
                !(url.StartsWith(StreamBaseV4 + StreamPathD, StringComparison.OrdinalIgnoreCase)
               || url.StartsWith(StreamBaseV6 + StreamPathD, StringComparison.OrdinalIgnoreCase)))
                return (false, null, "加速节点返回了非预期地址");

            // 有效期：优先用服务端 expiresAt（Unix 秒），否则按申请 TTL
            DateTime expires = DateTime.UtcNow.AddSeconds(AuthTtlSeconds);
            if (doc.RootElement.TryGetProperty("expiresAt", out var ea) && ea.ValueKind == JsonValueKind.Number && ea.TryGetInt64(out long unix))
            {
                var fromServer = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;
                if (fromServer > DateTime.UtcNow && fromServer < DateTime.UtcNow.AddHours(13)) expires = fromServer;
            }
            expires -= CacheMargin;
            Tickets[target] = (url, expires);
            return (true, url, null);
        }
        catch (OperationCanceledException) { return (false, null, "加速节点连接超时"); }
        catch (Exception ex) { return (false, null, "加速节点不可用：" + ex.Message); }
    }

    /// <summary>测速：对候选地址发 HEAD（3 秒超时），返回耗时毫秒，失败返回 -1</summary>
    public static async Task<long> ProbeAsync(string url, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            var t = System.Diagnostics.Stopwatch.StartNew();
            using var resp = await AuthHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            t.Stop();
            return t.ElapsedMilliseconds;
        }
        catch { return -1; }
    }
}
