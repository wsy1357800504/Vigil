using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Guanlan.Services;

/// <summary>网络设备扫描结果</summary>
public sealed class DeviceScanResult
{
    public string Ip { get; set; } = "";
    public bool HttpOpen { get; set; }
    public bool RtspOpen { get; set; }
    public bool SdkPortOpen { get; set; }
    public bool IsHikvision { get; set; }
    public string Vendor { get; set; } = "";
    public string Model { get; set; } = "";
    public string Detail { get; set; } = "";
    public int HttpPort { get; set; } = 80;
    public int RtspPort { get; set; } = 554;

    public string Display
    {
        get
        {
            var parts = new List<string>();
            if (HttpOpen) parts.Add($"HTTP:{HttpPort}");
            if (RtspOpen) parts.Add($"RTSP:{RtspPort}");
            if (SdkPortOpen) parts.Add("SDK:8000");
            string tag = IsHikvision ? "海康设备" : "网络设备";
            return $"{Ip}  [{tag}]  {(parts.Count > 0 ? string.Join(" / ", parts) : "")}" +
                   (string.IsNullOrEmpty(Model) ? "" : $"  {Model}");
        }
    }
}

/// <summary>
/// 海康威视设备只读访问封装（标准 RTSP + HTTP/ISAPI，不依赖海康 SDK，不修改设备任何配置）：
/// • 设备时间查询：GET /ISAPI/System/time（Digest 认证），失败时回退到 HTTP Date 响应头（网络时间）；
/// • 设备指纹识别：GET / 读取响应头/标题中的 Hikvision 标识；
/// • 实时视频由 OpenCV 通过 RTSP 地址直接播放（见 LiveTask.RtspUrl）。
/// 预留接口：后续其他品牌摄像头可新增对应的协议实现并在 LiveEngine 中按品牌分派。
/// </summary>
public static class HikvisionClient
{
    public static readonly HttpClientHandler Handler = new()
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    };

    /// <summary>查询海康设备时间（只读 GET）：返回设备时间；失败返回 null。</summary>
    public static async Task<DateTime?> QueryDeviceTimeAsync(string ip, int httpPort, string user, string password, int timeoutMs = 2500, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ip)) return null;
        httpPort = Math.Clamp(httpPort <= 0 ? 80 : httpPort, 1, 65535);
        try
        {
            using var handler = new HttpClientHandler
            {
                Credentials = new NetworkCredential(string.IsNullOrEmpty(user) ? "admin" : user, password ?? ""),
                PreAuthenticate = false,
                AllowAutoRedirect = false
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 500, 8000)) };
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{ip}:{httpPort}/ISAPI/System/time");
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                string xml = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var t = ParseIsapiLocalTime(xml);
                if (t.HasValue) return t;
            }
            // 状态码非 200（如 401 未授权）时也尝试从响应头 Date 取网络时间
            if (resp.Headers.Date.HasValue) return resp.Headers.Date.Value.ToLocalTime().DateTime;
        }
        catch { }
        // 回退：GET 根路径，读取 HTTP Date 响应头（无需设备账号）
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 500, 8000)) };
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{ip}:{httpPort}/");
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.Headers.Date.HasValue) return resp.Headers.Date.Value.ToLocalTime().DateTime;
        }
        catch { }
        return null;
    }

    /// <summary>解析海康 ISAPI /ISAPI/System/time 返回的 localTime（如 2026-12-21T08:00:00+08:00）</summary>
    public static DateTime? ParseIsapiLocalTime(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var m = Regex.Match(xml, @"<(?:\w+:)?localTime>\s*([^<]+?)\s*</(?:\w+:)?localTime>", RegexOptions.IgnoreCase);
            if (m.Success && DateTimeOffset.TryParse(m.Groups[1].Value.Trim(), out var dto))
                return dto.LocalDateTime;
            var m2 = Regex.Match(xml, @"<(?:\w+:)?deviceTime>\s*([^<]+?)\s*</(?:\w+:)?deviceTime>", RegexOptions.IgnoreCase);
            if (m2.Success && DateTimeOffset.TryParse(m2.Groups[1].Value.Trim(), out var dto2))
                return dto2.LocalDateTime;
        }
        catch { }
        return null;
    }

    /// <summary>只读探测单个 IP：检查常用端口 + HTTP 指纹（不登录、不修改设备）。</summary>
    public static async Task<DeviceScanResult> ProbeAsync(string ip, int httpPort, int rtspPort, int sdkPort, int timeoutMs, CancellationToken ct)
    {
        var result = new DeviceScanResult { Ip = ip, HttpPort = httpPort, RtspPort = rtspPort };
        var tHttp = TcpOpenAsync(ip, httpPort, timeoutMs, ct);
        var tRtsp = TcpOpenAsync(ip, rtspPort, timeoutMs, ct);
        var tSdk = TcpOpenAsync(ip, sdkPort, timeoutMs, ct);
        try { await Task.WhenAll(tHttp, tRtsp, tSdk).ConfigureAwait(false); } catch { }
        result.HttpOpen = SafeResult(tHttp);
        result.RtspOpen = SafeResult(tRtsp);
        result.SdkPortOpen = SafeResult(tSdk);
        if (!result.HttpOpen && !result.RtspOpen && !result.SdkPortOpen) return result;

        if (result.HttpOpen)
        {
            try
            {
                using var handler = new HttpClientHandler { AllowAutoRedirect = false };
                using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs * 3, 1000, 4000)) };
                using var resp = await http.GetAsync($"http://{ip}:{httpPort}/", HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
                string server = string.Join(" ", resp.Headers.Server.Select(s => s.Product?.ToString() ?? ""));
                string body = "";
                try { body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false); } catch { }
                if (body.Length > 8192) body = body[..8192];
                string auth = string.Join(" ", resp.Headers.WwwAuthenticate.Select(a => a.ToString()));
                string combined = (server + " " + body + " " + auth).ToLowerInvariant();
                if (combined.Contains("hikvision") || combined.Contains("dnvrs") || combined.Contains("app-webs") ||
                    combined.Contains("isapi") || combined.Contains("ds-") || combined.Contains("webplugin"))
                {
                    result.IsHikvision = true;
                    result.Vendor = "Hikvision";
                    var mm = Regex.Match(body, @"<title>\s*([^<]{1,60})\s*</title>", RegexOptions.IgnoreCase);
                    if (mm.Success) result.Model = WebUtility.HtmlDecode(mm.Groups[1].Value.Trim());
                }
                result.Detail = $"HTTP {((int)resp.StatusCode)}" + (string.IsNullOrEmpty(server) ? "" : " · " + server);
                if (string.IsNullOrEmpty(result.Vendor) && (result.RtspOpen && result.HttpOpen)) result.Vendor = "RTSP/HTTP";
            }
            catch (Exception ex) { result.Detail = "HTTP 探测失败：" + ex.Message; }
        }
        // 端口组合启发式：海康常见 80 + 554，或 80 + 8000(SDK) 或 8000 + 554
        if (!result.IsHikvision && result.SdkPortOpen && (result.HttpOpen || result.RtspOpen)) result.IsHikvision = true;
        if (!result.IsHikvision && result.HttpOpen && result.RtspOpen) result.IsHikvision = true;
        if (result.IsHikvision && string.IsNullOrEmpty(result.Vendor)) result.Vendor = "Hikvision";
        return result;
    }

    private static bool SafeResult(Task<bool> t)
    {
        try { return t.IsCompletedSuccessfully && t.Result; } catch { return false; }
    }

    private static async Task<bool> TcpOpenAsync(string ip, int port, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Math.Clamp(timeoutMs, 80, 5000));
            await client.ConnectAsync(IPAddress.Parse(ip), port, cts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch { return false; }
    }

    public static bool IsValidIpv4(string? s, out uint value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        var parts = s.Trim().Split('.');
        if (parts.Length != 4) return false;
        uint v = 0;
        foreach (var p in parts)
        {
            if (!byte.TryParse(p, out byte b)) return false;
            v = (v << 8) | b;
        }
        value = v;
        return true;
    }

    public static string UintToIp(uint v) => $"{(v >> 24) & 0xFF}.{(v >> 16) & 0xFF}.{(v >> 8) & 0xFF}.{v & 0xFF}";
}

/// <summary>IP 网段批量扫描（只读 TCP 端口探测 + HTTP 指纹），可取消、可限制并发。</summary>
public static class NetworkScanner
{
    public const int MaxHosts = 1024;

    public static async Task<List<DeviceScanResult>> ScanAsync(string startIp, string endIp, int httpPort, int rtspPort, int sdkPort,
        int concurrency, int timeoutMs, IProgress<int>? progress, CancellationToken ct)
    {
        if (!HikvisionClient.IsValidIpv4(startIp, out uint start) || !HikvisionClient.IsValidIpv4(endIp, out uint end))
            throw new ArgumentException("请输入正确的 IPv4 地址范围（例如 192.168.1.1 到 192.168.1.254）。");
        if (end < start) (start, end) = (end, start);
        long count = (long)end - start + 1;
        if (count > MaxHosts)
            throw new ArgumentException($"一次最多扫描 {MaxHosts} 个地址，请缩小网段范围。");
        httpPort = Math.Clamp(httpPort <= 0 ? 80 : httpPort, 1, 65535);
        rtspPort = Math.Clamp(rtspPort <= 0 ? 554 : rtspPort, 1, 65535);
        sdkPort = Math.Clamp(sdkPort <= 0 ? 8000 : sdkPort, 1, 65535);
        int parallel = Math.Clamp(concurrency <= 0 ? 48 : concurrency, 4, 256);
        timeoutMs = Math.Clamp(timeoutMs <= 0 ? 350 : timeoutMs, 80, 3000);

        var results = new List<DeviceScanResult>();
        int done = 0;
        using var sem = new SemaphoreSlim(parallel);
        var tasks = new List<Task>();
        for (uint ip = start; ; ip++)
        {
            ct.ThrowIfCancellationRequested();
            string ipStr = HikvisionClient.UintToIp(ip);
            await sem.WaitAsync(ct).ConfigureAwait(false);
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    var r = await HikvisionClient.ProbeAsync(ipStr, httpPort, rtspPort, sdkPort, timeoutMs, ct).ConfigureAwait(false);
                    if (r.HttpOpen || r.RtspOpen || r.SdkPortOpen)
                    {
                        lock (results) results.Add(r);
                    }
                }
                catch { }
                finally
                {
                    sem.Release();
                    int n = Interlocked.Increment(ref done);
                    try { progress?.Report(n); } catch { }
                }
            }, ct));
            if (ip == end) break;
        }
        try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch (OperationCanceledException) { }
        lock (results) return results.OrderBy(r => { HikvisionClient.IsValidIpv4(r.Ip, out uint v); return v; }).ToList();
    }
}
