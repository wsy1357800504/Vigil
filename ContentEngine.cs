using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Guanlan.Models;
using Guanlan.Native;
using Guanlan.Services;
using OpenCvSharp;

namespace Guanlan.Core;

/// <summary>内容检测内置预设（常见娱乐网站 / 应用；用户可在任务中启停或编辑自己的黑名单）</summary>
public static class ContentPresets
{
    public const string SitePreset = "bilibili.com\n哔哩哔哩\nb23.tv\ndouyin.com\n抖音\nkuaishou.com\n快手\niqiyi.com\n爱奇艺\nyouku.com\n优酷\nv.qq.com\n腾讯视频\nmgtv.com\n芒果tv\nyoutube.com\nyoutu.be\ntwitch.tv\nhuya.com\n虎牙\ndouyu.com\n斗鱼\nweibo.com\n微博\nxiaohongshu.com\n小红书\nxhslink.com\n4399.com\n7k7k.com\nsteampowered.com\nsteamcommunity.com\nqqmusic.qq.com\nmusic.163.com\nkugou.com\nchangba.com\nixigua.com\nhaokan.baidu.com\nacfun.cn\nzhihu.com\n";
    public const string AppPreset = "抖音\n快手\n哔哩哔哩\nbilibili\n爱奇艺\niqiyi\n优酷\nyouku\n腾讯视频\nQQMusic\n网易云音乐\ncloudmusic\n酷狗音乐\nkugou\n酷我音乐\nkwmusic\n全民K歌\nweibo\n微博\n小红书\nSteam\nsteam\nWeGame\n英雄联盟\nLeague of Legends\n王者荣耀\n原神\nGenshin\n崩坏\n虎牙\nhuya\n斗鱼\ndouyu\nYY语音\n直播\n游戏\n视频";
}

internal static class ContentForeground
{
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    public static (string Title, string Process) Get()
    {
        try
        {
            IntPtr h = GetForegroundWindow();
            if (h == IntPtr.Zero) return ("", "");
            var sb = new StringBuilder(512);
            GetWindowText(h, sb, sb.Capacity);
            GetWindowThreadProcessId(h, out uint pid);
            string proc = "";
            try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); proc = p.ProcessName; } catch { }
            return (sb.ToString(), proc);
        }
        catch { return ("", ""); }
    }
}

internal static class ContentOcr
{
    public static bool IsAvailable => true;

    public static async Task<string> RecognizeAsync(byte[] bgra, int w, int h)
    {
        try
        {
            if (bgra == null || bgra.Length < w * h * 4 || w <= 0 || h <= 0) return "";
            // 超过 OCR 引擎上限时等比缩小
            int maxDim = 1900;
            byte[] use = bgra; int uw = w, uh = h;
            if (Math.Max(w, h) > maxDim)
            {
                double s = (double)maxDim / Math.Max(w, h);
                int nw = Math.Max(2, (int)(w * s)), nh = Math.Max(2, (int)(h * s));
                using var mat = new Mat(h, w, MatType.CV_8UC4);
                Marshal.Copy(bgra, 0, mat.Data, w * h * 4);
                using var small = new Mat();
                Cv2.Resize(mat, small, new OpenCvSharp.Size(nw, nh), 0, 0, InterpolationFlags.Area);
                use = new byte[nw * nh * 4];
                Marshal.Copy(small.Data, use, 0, use.Length);
                uw = nw; uh = nh;
            }
            var engine = Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("zh-Hans-CN"))
                ?? Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine == null) return "";
            var buf = Windows.Security.Cryptography.CryptographicBuffer.CreateFromByteArray(use);
            using var sbmp = Windows.Graphics.Imaging.SoftwareBitmap.CreateCopyFromBuffer(buf, Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, uw, uh, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
            var result = await engine.RecognizeAsync(sbmp).AsTask().ConfigureAwait(false);
            return result?.Text ?? "";
        }
        catch { return ""; }
    }
}

/// <summary>
/// 教室监控 · 内容检测引擎：按任务（可多个）运行，按间隔检测前台窗口 / 进程 / 地址栏 URL / OCR 文字 / 娱乐网站识别（规则、规则+OCR、联网 AI 视觉接口），
/// 命中黑名单或疑似娱乐网站时保存屏幕截图并按任务设置录制摄像头（自带摄像头或联动摄像头检测任务的摄像头参数），事件写入内容检测历史与报警信息。
/// 内容检测与屏幕监控互斥；可与摄像头检测、实时检测同时运行。
/// </summary>
public sealed class ContentEngine : IDisposable
{
    private readonly Store _store;
    private readonly object _gate = new();
    private readonly Dictionary<string, Worker> _workers = new();
    private readonly Dictionary<string, string> _scheduleMarks = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _disposed;

    public event Action? StateChanged;
    public event Action<ContentTask, TriggerEvent>? Triggered;
    public event Action<string>? ErrorOccurred;
    public ContentEngine(Store store) { _store = store; }

    public bool IsTaskRunning(string id) { lock (_gate) return _workers.ContainsKey(id); }
    public int RunningCount { get { lock (_gate) return _workers.Count; } }
    public List<ContentTask> RunningTasks { get { lock (_gate) return _workers.Values.Select(w => w.TaskData.Clone()).ToList(); } }

    public bool CanStart(ContentTask task, out string reason)
    {
        reason = "";
        // 同一物理摄像头只允许一个任务使用：若自带/联动摄像头模式且该摄像头已被其他内容检测任务占用，仍允许截图但录像可能失败；启动仅检查任务 ID 去重
        return true;
    }

    public bool Start(ContentTask task)
    {
        if (_disposed) return false;
        Worker? old = null;
        lock (_gate)
        {
            if (_workers.Remove(task.Id, out var ex)) { old = ex; old.Cancel(); }
            var w = new Worker(_store, task.Clone(), (t, ev) => Triggered?.Invoke(t, ev), msg => ErrorOccurred?.Invoke(msg));
            w.StateChanged += () => { try { StateChanged?.Invoke(); } catch { } };
            _workers[task.Id] = w;
        }
        try { old?.Dispose(); } catch { }
        Worker nw; lock (_gate) nw = _workers[task.Id];
        nw.Start();
        StateChanged?.Invoke();
        return true;
    }

    public void UpdateRunning(ContentTask task)
    {
        bool run; lock (_gate) run = _workers.ContainsKey(task.Id);
        if (run) Start(task);
    }

    public void Stop(string taskId)
    {
        Worker? w = null;
        lock (_gate) { if (_workers.Remove(taskId, out var ex)) w = ex; }
        if (w == null) return;
        try { w.Dispose(); } catch { }
        StateChanged?.Invoke();
    }

    public void StopAll()
    {
        List<Worker> ws;
        lock (_gate) { if (_workers.Count == 0) return; ws = _workers.Values.ToList(); _workers.Clear(); }
        foreach (var w in ws) { try { w.Dispose(); } catch { } }
        StateChanged?.Invoke();
    }

    public void StartLoop()
    {
        if (_loopTask != null) return;
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => LoopAsync(_cts.Token));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { CheckSchedules(DateTime.Now); } catch { }
            try { await Task.Delay(500, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    private static bool IsWithinWindow(int nowMin, int targetMin, int windowMinutes)
    {
        if (nowMin >= targetMin && nowMin < targetMin + windowMinutes) return true;
        if (targetMin + windowMinutes > 24 * 60 && nowMin < targetMin + windowMinutes - 24 * 60) return true;
        return false;
    }

    private void CheckSchedules(DateTime now)
    {
        var tasks = _store.SnapshotContentTasks();
        int nowMin = now.Hour * 60 + now.Minute;
        string dateKey = now.ToString("yyyyMMdd");
        foreach (var t in tasks)
        {
            if (t.TimetableDutyEnabled) { HandleTimetableDuty(t, now, dateKey); continue; }
            if (!t.ScheduleEnabled) continue;
            var periods = t.SchedulePeriods ?? new();
            for (int i = 0; i < periods.Count; i++)
            {
                var p = periods[i];
                if (p == null) continue;
                if (!CameraSchedulePeriod.TryParseMinutes(p.Start, out int sm) || !CameraSchedulePeriod.TryParseMinutes(p.Stop, out int em)) continue;
                if (IsWithinWindow(nowMin, sm, 2) && HolidayService.IsScheduleDayAllowed(p.Days, now.DayOfWeek, now, p.HolidayRun))
                {
                    string key = $"T|{t.Id}|S|{i}", mark = dateKey + "_" + sm;
                    if (!_scheduleMarks.TryGetValue(key, out var last) || last != mark)
                    {
                        _scheduleMarks[key] = mark;
                        if (!IsTaskRunning(t.Id))
                        {
                            var latest = _store.FindContentTask(t.Id) ?? t;
                            Start(latest);
                        }
                    }
                }
                bool overnight = sm > em;
                var stopDate = overnight ? now.AddDays(-1) : now;
                var stopDay = stopDate.DayOfWeek;
                if (IsWithinWindow(nowMin, em, 2) && HolidayService.IsScheduleDayAllowed(p.Days, stopDay, stopDate, p.HolidayRun))
                {
                    string key = $"T|{t.Id}|E|{i}", mark = dateKey + "_" + em;
                    if (!_scheduleMarks.TryGetValue(key, out var last) || last != mark)
                    {
                        _scheduleMarks[key] = mark;
                        bool anyActive = periods.Any(x => x != null && x.IsInWindow(now));
                        if (IsTaskRunning(t.Id) && !anyActive) Stop(t.Id);
                    }
                }
            }
        }
    }

    /// <summary>课表值守：按 ClassIsland 课表自动启停（除上课外全时段；状态变化时才动作，手动停止在下次状态切换前不被覆盖）</summary>
    private void HandleTimetableDuty(ContentTask t, DateTime now, string dateKey)
    {
        bool active = ClassIslandDuty.IsActive(now, t.DutyStopBeforeClassMinutes, t.DutyStartAfterSchoolMinutes, out string reason);
        string key = $"T|{t.Id}|DUTY";
        string mark = dateKey + "_" + (active ? "1" : "0");
        if (_scheduleMarks.TryGetValue(key, out var last) && last == mark) return;
        _scheduleMarks[key] = mark;
        try
        {
            if (active)
            {
                if (!IsTaskRunning(t.Id))
                {
                    var latest = _store.FindContentTask(t.Id) ?? t;
                    Start(latest);
                }
            }
            else
            {
                if (IsTaskRunning(t.Id)) Stop(t.Id);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        try { _loopTask?.Wait(1500); } catch { }
        StopAll();
    }

    // ======================= 单个内容检测任务工作器 =======================

    private sealed class Worker : IDisposable
    {
        private readonly Store _store;
        private readonly ContentTask _task;
        private readonly Action<ContentTask, TriggerEvent> _onTriggered;
        private readonly Action<string> _onError;
        private readonly CancellationTokenSource _cts = new();
        private Task? _loop;
        private DateTime _lastTrigger = DateTime.MinValue;
        private volatile int _recordUntilTicks;
        private volatile int _recordStartTicks;
        private Task? _recTask;
        private bool _cameraErrorReported;
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
        public event Action? StateChanged;
        public ContentTask TaskData => _task;
        public Worker(Store store, ContentTask task, Action<ContentTask, TriggerEvent> onTriggered, Action<string> onError)
        { _store = store; _task = task; _onTriggered = onTriggered; _onError = onError; }

        public void Start() { _loop = Task.Run(() => LoopAsync(_cts.Token)); }
        public void Cancel() { try { _cts.Cancel(); } catch { } }
        public void Dispose() { try { _cts.Cancel(); } catch { } try { _loop?.Wait(1200); } catch { } try { _recTask?.Wait(1200); } catch { } try { _cts.Dispose(); } catch { } }

        private static bool ContainsAny(string text, string keywords)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(keywords)) return false;
            foreach (var raw in keywords.Split(new[] { '\r', '\n', ';', '；' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string k = raw.Trim().ToLowerInvariant();
                if (k.Length == 0) continue;
                if (text.Contains(k, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static string[] Lines(string? s) => (s ?? "").Split(new[] { '\r', '\n', ';', '；' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();

        private static bool IsBrowser(string proc)
        {
            string p = proc.ToLowerInvariant();
            return p is "msedge" or "chrome" or "firefox" or "360se" or "360chrome" or "360chromex" or "qqbrowser" or "brave" or "opera" or "sogouexplorer" or "liebao" or "2345explorer" or "iexplore";
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            int interval = Math.Clamp(_task.CheckIntervalSeconds, 2, 3600);
            while (!ct.IsCancellationRequested)
            {
                try { await CheckOnceAsync(ct).ConfigureAwait(false); } catch (Exception ex) { try { _onError($"[{_task.Name}] {ex.Message}"); } catch { } }
                for (int s = 0; s < interval && !ct.IsCancellationRequested; s++)
                {
                    try { await System.Threading.Tasks.Task.Delay(1000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                }
            }
        }

        private async Task CheckOnceAsync(CancellationToken ct)
        {
            // 上课期间不检测：当前正在上课（ClassIsland 课表）时跳过本轮检测（不截屏、不上传联网 AI、不录像、不触发）
            if (ClassIslandService.ShouldPauseDetection()) return;
            var (title, proc) = ContentForeground.Get();
            var (vx, vy, vw, vh) = ScreenCapture.GetVirtualScreen();
            byte[]? bgra = null;
            try { bgra = ScreenCapture.CaptureBgra(vx, vy, vw, vh); } catch { }
            bool needOcr = _task.ScanOcr || _task.RecognitionMode == EntertainmentRecognitionMode.RuleWithOcr || _task.RecognitionMode == EntertainmentRecognitionMode.OnlineAi
                || (_task.ScanBrowserUrl && IsBrowser(proc));
            string ocrText = "";
            if (needOcr && bgra != null && bgra.Length >= vw * vh * 4)
                ocrText = await ContentOcr.RecognizeAsync(bgra, vw, vh).ConfigureAwait(false);
            string urlText = "";
            if (_task.ScanBrowserUrl && IsBrowser(proc))
            {
                // 地址栏位于屏幕顶部区域：从 OCR 文本中寻找 URL / 域名
                foreach (Match m in Regex.Matches(ocrText, @"(https?://[^\s]+|(?:www\.)?[a-z0-9\-]+(?:\.[a-z0-9\-]+)+(?:/[^\s]*)?)", RegexOptions.IgnoreCase))
                {
                    string v = m.Value.ToLowerInvariant();
                    if (v.Contains('.') && !v.EndsWith(".exe")) { urlText += " " + v; }
                }
            }
            string allText = (title + "\n" + proc + "\n" + urlText + "\n" + ocrText).ToLowerInvariant();

            string siteList = (_task.UseBuiltinPresets ? ContentPresets.SitePreset + "\n" : "") + (_task.SiteBlacklist ?? "");
            string appList = (_task.UseBuiltinPresets ? ContentPresets.AppPreset + "\n" : "") + (_task.AppBlacklist ?? "");

            var reasons = new List<string>();
            string category = "";

            // 黑名单命中：窗口标题 + 进程名 + 地址栏 URL + OCR
            if (_task.ScanWindowTitle && ContainsAny(title, siteList)) { reasons.Add("黑名单网站（窗口标题）"); category = "Blacklist"; }
            if (_task.ScanWindowTitle && ContainsAny(title, appList)) { reasons.Add("黑名单软件（窗口标题）"); category = "Blacklist"; }
            if (_task.ScanProcessName && ContainsAny(proc, appList)) { reasons.Add($"黑名单软件（进程 {proc}）"); category = "Blacklist"; }
            if (_task.ScanBrowserUrl && urlText.Length > 0 && ContainsAny(urlText, siteList)) { reasons.Add("黑名单网站（浏览器地址栏）"); category = "Blacklist"; }
            if (_task.ScanOcr && ContainsAny(ocrText, siteList + "\n" + appList)) { reasons.Add("黑名单（屏幕文字识别）"); category = "Blacklist"; }

            // 娱乐网站识别（仅判断是否为疑似娱乐网站）
            string entKeywords = (_task.UseBuiltinPresets ? ContentPresets.SitePreset + "\n" + ContentPresets.AppPreset + "\n" : "") + (_task.EntertainmentKeywords ?? "");
            bool entHit = false;
            string entHow = "";
            if (_task.RecognitionMode == EntertainmentRecognitionMode.RuleOnly)
            {
                if (ContainsAny(title + "\n" + proc + "\n" + urlText, entKeywords)) { entHit = true; entHow = "规则判定"; }
            }
            else if (_task.RecognitionMode == EntertainmentRecognitionMode.RuleWithOcr)
            {
                if (ContainsAny(title + "\n" + proc + "\n" + urlText, entKeywords)) { entHit = true; entHow = "规则判定"; }
                else if (ContainsAny(ocrText, entKeywords)) { entHit = true; entHow = "屏幕 OCR 识别"; }
            }
            else if (_task.RecognitionMode == EntertainmentRecognitionMode.OnlineAi)
            {
                if (ContainsAny(title + "\n" + proc + "\n" + urlText, entKeywords)) { entHit = true; entHow = "规则判定"; }
                else if (bgra != null) { var (ok, msg) = await AskOnlineAiAsync(bgra, vw, vh, title, ct).ConfigureAwait(false); if (ok) { entHit = true; entHow = "联网 AI 视觉识别"; } else if (!string.IsNullOrEmpty(msg) && !_cameraErrorReported) { _cameraErrorReported = true; try { _onError($"[{_task.Name}] 联网 AI 识别失败：{msg}"); } catch { } } }
            }
            if (entHit)
            {
                reasons.Add($"疑似娱乐网站（{entHow}）：{Trim(title, 30)}");
                category = "Entertainment";
            }

            if (reasons.Count == 0) return;
            if (_task.CooldownSeconds > 0 && (DateTime.Now - _lastTrigger).TotalSeconds < _task.CooldownSeconds && _recordUntilTicks == 0) return;
            _lastTrigger = DateTime.Now;

            var ev = new TriggerEvent
            {
                TaskId = _task.Id, TaskName = _task.Name, Time = DateTime.Now,
                Reason = string.Join("；", reasons.Distinct()), Behavior = category, CaptureMode = "内容检测",
                DetectionMode = _task.RecognitionMode switch { EntertainmentRecognitionMode.RuleOnly => "规则检测", EntertainmentRecognitionMode.RuleWithOcr => "规则+OCR", _ => "联网AI识别" },
                Note = $"前台窗口：{Trim(title, 50)} · 进程：{proc}{(ocrText.Length > 0 ? " · OCR " + ocrText.Length + " 字" : "")}"
            };
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");

            // 截屏
            if (_task.CaptureScreenshot && bgra != null && vw > 0 && vh > 0)
            {
                try
                {
                    string dir = AppPaths.ContentShotFolder(_task.Name);
                    Directory.CreateDirectory(dir);
                    string path = Path.Combine(dir, $"屏幕_{stamp}.png");
                    SavePng(bgra, vw, vh, path);
                    ev.Files.Add(AppPaths.ToRel(path));
                    ev.Thumbnail = AppPaths.ToRel(path);
                }
                catch (Exception ex) { ev.Note += " · 截图失败：" + ex.Message; }
            }

            // 摄像头同步录像（自带或联动摄像头检测任务参数）
            if (_task.RecordCamera)
            {
                try
                {
                    int camIdx = _task.CameraIndex; string camName = _task.CameraName;
                    if (_task.RecordMode == ContentRecordMode.LinkedCameraTask)
                    {
                        var linked = _store.FindCameraTask(_task.LinkedCameraTaskId);
                        if (linked != null) { camIdx = linked.CameraIndex; camName = linked.CameraName; }
                        else { ev.Note += " · 联动摄像头任务不存在，已改用自带摄像头"; }
                    }
                    EnsureRecorder(camIdx, camName, ev, stamp);
                    ev.Note += $" · 摄像头录像：{camName}";
                }
                catch (Exception ex) { ev.Note += " · 录像启动失败：" + ex.Message; }
            }

            _store.AddContentEvent(ev);
            try { _onTriggered(_task, ev); } catch { }
        }

        private static string Trim(string s, int n) => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s[..n] + "…");

        private static void SavePng(byte[] bgra, int w, int h, string path)
        {
            using var mat = new Mat(h, w, MatType.CV_8UC4);
            Marshal.Copy(bgra, 0, mat.Data, w * h * 4);
            Cv2.ImWrite(path, mat);
        }

        private void EnsureRecorder(int camIdx, string camName, TriggerEvent ev, string stamp)
        {
            int nowTicks = Environment.TickCount;
            int until = nowTicks + Math.Clamp(_task.AfterLeaveSeconds, 0, 120) * 1000;
            lock (_cts)
            {
                if (_recTask == null || _recTask.IsCompleted)
                {
                    string dir = AppPaths.ContentVideoFolder(_task.Name);
                    Directory.CreateDirectory(dir);
                    string vpath = Path.Combine(dir, $"摄像头_{stamp}.mp4");
                    ev.Video = AppPaths.ToRel(vpath);
                    ev.Files.Add(ev.Video);
                    _recordStartTicks = nowTicks;
                    _recordUntilTicks = until;
                    _cameraErrorReported = false;
                    _recTask = Task.Run(() => RecordLoopAsync(camIdx, camName, vpath, _cts.Token));
                }
                else
                {
                    _recordUntilTicks = until;
                    // 续录到当前正在录制的文件（如本事件无视频，则指向上一次录制文件路径不可知；简单起见新增事件仍带截图）
                }
            }
        }

        private async Task RecordLoopAsync(int camIdx, string camName, string vpath, CancellationToken ct)
        {
            VideoCapture? cap = null; VideoWriter? writer = null;
            try
            {
                if (camIdx < 0) { try { _onError($"[{_task.Name}] 摄像头录像：未选择有效的本机摄像头"); } catch { } return; }
                cap = CameraDevices.TryOpen(camIdx, _task.RequestedWidth, _task.RequestedHeight);
                if (cap == null || !cap.IsOpened()) { try { _onError($"[{_task.Name}] 摄像头「{camName}」打开失败（可能被其他任务占用），本次仅保存屏幕截图"); } catch { } return; }
                int fw = (int)cap.Get(VideoCaptureProperties.FrameWidth);
                int fh = (int)cap.Get(VideoCaptureProperties.FrameHeight);
                if (fw <= 0 || fh <= 0) return;
                int w = fw, h = fh; if (w % 2 != 0) w--; if (h % 2 != 0) h--;
                double fps = 10;
                writer = new VideoWriter(vpath, FourCC.FromString("mp4v"), fps, new OpenCvSharp.Size(w, h));
                if (!writer.IsOpened()) { try { _onError($"[{_task.Name}] 无法创建录像文件：{vpath}"); } catch { } return; }
                using var frame = new Mat();
                var delay = TimeSpan.FromMilliseconds(1000 / fps);
                while (!ct.IsCancellationRequested)
                {
                    int now = Environment.TickCount;
                    int until = _recordUntilTicks;
                    int elapsed = unchecked(now - _recordStartTicks);
                    if (elapsed > Math.Clamp(_task.MaxRecordSeconds, 5, 600) * 1000 || unchecked(until - now) < -250) break;
                    if (!cap.Read(frame) || frame.Empty()) { await System.Threading.Tasks.Task.Delay(120, ct).ConfigureAwait(false); continue; }
                    Mat use = frame;
                    Mat? flipped = null;
                    try
                    {
                        if (_task.MirrorHorizontal) { flipped = new Mat(); Cv2.Flip(frame, flipped, FlipMode.Y); use = flipped; }
                        if (use.Width != w || use.Height != h) { var rs = new Mat(); Cv2.Resize(use, rs, new OpenCvSharp.Size(w, h)); use = rs; }
                        writer.Write(use);
                    }
                    finally { flipped?.Dispose(); }
                    await System.Threading.Tasks.Task.Delay(delay, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { try { _onError($"[{_task.Name}] 摄像头录像出错：{ex.Message}"); } catch { } }
            finally
            {
                try { writer?.Release(); writer?.Dispose(); } catch { }
                try { cap?.Release(); cap?.Dispose(); } catch { }
                lock (_cts) { if (_recTask != null && _recTask.IsCompleted) _recordUntilTicks = 0; else _recordUntilTicks = 0; }
                StateChanged?.Invoke();
            }
        }

        private async Task<(bool Hit, string Error)> AskOnlineAiAsync(byte[] bgra, int w, int h, string title, CancellationToken ct)
        {
            try
            {
                var s = _store.Settings;
                string endpoint = (s.OnlineAiEndpoint ?? "").Trim();
                string model = (s.OnlineAiModel ?? "").Trim();
                string key = (s.OnlineAiApiKey ?? "").Trim();
                if (endpoint.Length == 0 || model.Length == 0) return (false, "未配置联网 AI 接口（偏好设置 → 内容检测与联网 AI）");
                string jpgB64;
                using (var mat = new Mat(h, w, MatType.CV_8UC4))
                {
                    Marshal.Copy(bgra, 0, mat.Data, w * h * 4);
                    Cv2.ImEncode(".jpg", mat, out byte[] jpg, new ImageEncodingParam(ImwriteFlags.JpegQuality, 65));
                    jpgB64 = Convert.ToBase64String(jpg);
                }
                var payload = new
                {
                    model,
                    max_tokens = 8,
                    temperature = 0,
                    messages = new object[]
                    {
                        new { role = "user", content = new object[]
                            {
                                new { type = "text", text = "只回答一个字：是 或 否。这张屏幕截图是否正在浏览娱乐网站或运行娱乐应用（视频、短视频、游戏、直播、社交娱乐）？当前窗口标题：" + title },
                                new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + jpgB64 } }
                            }
                        }
                    }
                };
                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
                req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                if (key.Length > 0) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return (false, $"HTTP {(int)resp.StatusCode}");
                using var doc = JsonDocument.Parse(body);
                string content = doc.RootElement.TryGetProperty("choices", out var ch) && ch.GetArrayLength() > 0
                    && ch[0].TryGetProperty("message", out var m) && m.TryGetProperty("content", out var cc) && cc.ValueKind == JsonValueKind.String
                    ? (cc.GetString() ?? "") : "";
                return (content.Contains("是") && !content.StartsWith("否"), "");
            }
            catch (Exception ex) { return (false, ex.Message); }
        }
    }
}
