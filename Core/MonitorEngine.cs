using System.Diagnostics;
using System.Runtime.InteropServices;
using Guanlan.Models;
using Guanlan.Native;
using Guanlan.Services;
using OpenCvSharp;

namespace Guanlan.Core;

/// <summary>监控引擎：单任务运行、区域抓帧、检测、触发连拍/短视频、定时计划与清理调度</summary>
public sealed class MonitorEngine : IDisposable
{
    private sealed class RingFrame
    {
        public byte[] Bgr = Array.Empty<byte>();
        public byte[]? Strip;
        public int W, H;
    }

    private readonly Store _store;
    private readonly string _modelPath;
    private readonly string _anchorsPath;
    private readonly object _gate = new();
    private readonly object _cleanupGate = new();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _disposed;

    private EngineState _state = EngineState.Stopped;
    private MonitorTask? _current;
    private int _sessionId;
    private int _triggerCount;
    private DateTime _cooldownUntil = DateTime.MinValue;
    private DateTime _lastTriggerAt = DateTime.MinValue;
    private bool _resumeSoftReset;

    // 以下运行时资源仅由引擎循环线程访问
    private int _runtimeSession = -1;
    private bool _videoFullScreen;
    private PersonDetectorAi? _ai;
    private SilhouetteDetector? _sil;
    private BehaviorAnalyzer? _behavior;
    private List<DetectionBox> _behaviorWorkBoxes = new();
    private int _entryHits; // 人员进入识别：连续检出人员的次数（降低单帧误检）
    private readonly MotionAnalyzer _motion = new();
    private Mat? _maskFull;
    private Mat? _maskWork;
    private int _workW, _workH;
    private double _workScale = 1.0;
    private int _videoW, _videoH;
    private int _videoStripH;
    private bool _videoAppend = true, _videoStripTop = true;
    private Scalar _videoStripBg = new(8, 14, 24);
    private bool _analyzersPrimed;
    private bool _lastCondActive;
    private Mat? _frozenPrev;
    private DateTime _frozenSince = DateTime.MinValue;
    private bool _frozenAlerted;
    private DateTime _lastDetectAt = DateTime.MinValue;
    private DateTime _lastHogAt = DateTime.MinValue;
    private DateTime _ignoreUntil = DateTime.MinValue;
    private bool _classPaused; // 上课期间不检测：仅预览、不检测
    private DateTime _lastPreviewAt = DateTime.MinValue;
    private List<DetectionBox> _lastBoxes = new();
    private DateTime _lastBoxesAt = DateTime.MinValue;
    private readonly Queue<RingFrame> _ring = new();
    private const int RingCapacity = 8;
    private const double VideoFps = 5.0;

    private readonly Dictionary<string, string> _scheduleMarks = new();
    private DateTime _lastCleanupCheck = DateTime.MinValue;
    private int _cleanupRunning;
    private string _lastError = "";
    private DateTime _lastErrorAt = DateTime.MinValue;
    private DateTime _lastErrorLogAt = DateTime.MinValue;

    public event Action? StateChanged;
    public event Action<PreviewFrame>? PreviewUpdated;
    public event Action<MonitorTask, TriggerEvent>? Triggered;
    public event Action<string>? ErrorOccurred;

    /// <summary>截屏前隐藏悬浮窗/主窗口（由 UI 层注入，需在 UI 线程执行并等待完成）</summary>
    public Func<Task>? HideWindowsForCaptureAsync { get; set; }
    /// <summary>截屏后恢复窗口显示</summary>
    public Func<Task>? RestoreWindowsAfterCaptureAsync { get; set; }

    public MonitorEngine(Store store, string modelPath, string anchorsPath)
    {
        _store = store;
        _modelPath = modelPath;
        _anchorsPath = anchorsPath;
    }

    public EngineState State { get { lock (_gate) return _state; } }
    public string CurrentTaskId { get { lock (_gate) return _current?.Id ?? ""; } }
    public int TriggerCount { get { lock (_gate) return _triggerCount; } }
    public TimeSpan CooldownRemaining
    {
        get
        {
            lock (_gate)
            {
                var remain = _cooldownUntil - DateTime.Now;
                return remain > TimeSpan.Zero ? remain : TimeSpan.Zero;
            }
        }
    }
    public bool IsCapturing { get; private set; }

    public MonitorTask? CurrentTask
    {
        get { lock (_gate) return _current?.Clone(); }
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
            try { await TickAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { ReportError("引擎循环异常：" + ex.Message, true); }
            try { await Task.Delay(160, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    // ---------------- 状态控制 ----------------

    public void Start(MonitorTask task)
    {
        bool changed;
        lock (_gate)
        {
            _sessionId++;
            _current = task.Clone();
            _state = EngineState.Running;
            _triggerCount = 0;
            _cooldownUntil = DateTime.MinValue;
            _lastTriggerAt = DateTime.MinValue;
            _resumeSoftReset = false;
            changed = true;
        }
        if (changed)
        {
            try
            {
                _store.Settings.LastTaskId = task.Id;
                _store.SaveSettings();
            }
            catch { }
            StateChanged?.Invoke();
        }
    }

    public bool StartLast()
    {
        var lastId = _store.Settings.LastTaskId;
        var task = !string.IsNullOrEmpty(lastId) ? _store.FindTask(lastId) : null;
        task ??= _store.SnapshotTasks().FirstOrDefault();
        if (task == null) return false;
        Start(task);
        return true;
    }

    public void Stop()
    {
        bool changed;
        lock (_gate)
        {
            if (_state == EngineState.Stopped && _current == null) return;
            _state = EngineState.Stopped;
            _current = null;
            _sessionId++;
            _cooldownUntil = DateTime.MinValue;
            changed = true;
        }
        if (changed) StateChanged?.Invoke();
    }

    public void Pause()
    {
        bool changed = false;
        lock (_gate)
        {
            if (_state == EngineState.Running)
            {
                _state = EngineState.Paused;
                changed = true;
            }
        }
        if (changed) StateChanged?.Invoke();
    }

    public void Resume()
    {
        bool changed = false;
        lock (_gate)
        {
            if (_state == EngineState.Paused)
            {
                _state = EngineState.Running;
                _resumeSoftReset = true;
                changed = true;
            }
        }
        if (changed) StateChanged?.Invoke();
    }

    public void TogglePause()
    {
        var s = State;
        if (s == EngineState.Running) Pause();
        else if (s == EngineState.Paused) Resume();
    }

    private bool IsSessionActive(int sessionId)
    {
        lock (_gate) return _sessionId == sessionId && _current != null;
    }

    // ---------------- 引擎心跳 ----------------

    private async Task TickAsync(CancellationToken ct)
    {
        var now = DateTime.Now;

        // 定时计划（空闲时也要检查）
        if (!IsCapturing)
        {
            try { CheckSchedules(now); } catch { }
            MaybeRunPeriodicCleanup(now);
        }

        EngineState state;
        MonitorTask? task;
        int session;
        lock (_gate)
        {
            state = _state;
            task = _current?.Clone();
            session = _sessionId;
        }
        if (task == null || state == EngineState.Stopped) return;

        if (_runtimeSession != session)
        {
            InitRuntime(task, session);
        }
        if (_maskFull == null || _maskWork == null) return;

        // 抓取监控区域画面
        byte[] bgra;
        try
        {
            bgra = ScreenCapture.CaptureBgra(task.Region.X, task.Region.Y, task.Region.W, task.Region.H);
        }
        catch (Exception ex)
        {
            ReportError("屏幕抓取失败：" + ex.Message, false);
            return;
        }

        using var bgrFull = Imaging.BgraToBgr(bgra, task.Region.W, task.Region.H);
        using var work = MakeWorkMat(bgrFull);

        if (state == EngineState.Paused)
        {
            EmitPreview(bgrFull, task.Region, new List<DetectionBox>(), now);
            return;
        }

        // 上课期间不检测：当前正在上课（ClassIsland 课表）时仅保持预览、不检测不触发，下课后自动恢复
        if (ClassIslandService.ShouldPauseDetection())
        {
            if (!_classPaused)
            {
                _classPaused = true;
                SoftResetAnalyzers();
            }
            EmitPreview(bgrFull, task.Region, new List<DetectionBox>(), now);
            return;
        }
        if (_classPaused)
        {
            _classPaused = false;
            SoftResetAnalyzers();
            _ignoreUntil = now.AddMilliseconds(220);
            EmitPreview(bgrFull, task.Region, new List<DetectionBox>(), now);
            return;
        }

        // 从暂停恢复或忽略期：仅预览，不检测
        if (_resumeSoftReset)
        {
            _resumeSoftReset = false;
            SoftResetAnalyzers();
            _ignoreUntil = now.AddMilliseconds(220);
        }
        if (now < _ignoreUntil)
        {
            EmitPreview(bgrFull, task.Region, _lastBoxes, now);
            return;
        }

        var settings = _store.Settings;

        bool hasPrev = _analyzersPrimed;
        MotionStats stats;
        try { stats = _motion.Analyze(work, _maskWork, task.IgnoreLightChanges, hasPrev); }
        catch { stats = new MotionStats(); }

        string? triggerReason = null;
        double triggerScore = 0;
        string triggerBehavior = "";
        bool cooldown = now < CooldownEnd();
        bool lightSuppressed = task.IgnoreLightChanges && stats.IsLightChange;
        int sens = EffectiveSensitivity(task);

        try
        {
            MaskOutsideRegion(work, _maskWork);

            if (task.BehaviorEnabled)
            {
                bool entryMode = BehaviorModes.IsIntrusion(task.BehaviorMode);
                // 人员行为 / 人员进入识别：离线 AI 人物框（进入识别模式下额外要求连续 2 次检出）
                bool run = !hasPrev || stats.IsMotion || (now - _lastDetectAt).TotalMilliseconds > (entryMode ? 500 : 260) || _behaviorWorkBoxes.Count == 0;
                if (run)
                {
                    _ai ??= new PersonDetectorAi(_modelPath, _anchorsPath);
                    float threshold = PersonDetectorAi.ScoreThresholdFor(Math.Clamp(task.BehaviorSensitivity, 0, 100));
                    _behaviorWorkBoxes = _ai.Detect(work, threshold);
                    _lastDetectAt = now;
                    var boxes = FilterBoxes(_behaviorWorkBoxes, _maskWork, _workScale, task.Region);
                    _lastBoxes = boxes;
                    _lastBoxesAt = now;
                }
                if (entryMode)
                {
                    // 人员进入识别：只要检测区域内有人员即触发，不判定具体动作（稳定、误报少）
                    if (_lastBoxes.Count > 0) _entryHits++; else _entryHits = 0;
                    if (!cooldown && !lightSuppressed && _entryHits >= 2)
                    {
                        triggerReason = "检测到人员进入监控区域";
                        triggerScore = _lastBoxes.Max(b => b.Score);
                        triggerBehavior = "Enter";
                        _entryHits = 0;
                    }
                }
                else
                {
                    _entryHits = 0;
                    _behavior ??= new BehaviorAnalyzer();
                    var hits = _behavior.Process(work, _behaviorWorkBoxes, task.BehaviorFlags, task.BehaviorSensitivity, task.BehaviorDwellSeconds, task.GuardLinePercent, now);
                    if (!cooldown && !lightSuppressed && hits.Count > 0)
                    {
                        var hit = hits.OrderByDescending(h => h.Score).First();
                        triggerReason = hit.Reason;
                        triggerScore = hit.Score;
                        triggerBehavior = hit.Key;
                    }
                }
            }
            else if (task.DetectionMode == DetectionMode.Ai)
            {
                bool run = !hasPrev || stats.IsMotion || (now - _lastDetectAt).TotalMilliseconds > 1700;
                if (lightSuppressed || cooldown)
                {
                    // 冷却/光线突变期间仍低频更新画面框，用于预览
                    if (!run) run = (now - _lastDetectAt).TotalMilliseconds > 900;
                }
                if (run)
                {
                    _ai ??= new PersonDetectorAi(_modelPath, _anchorsPath);
                    float threshold = PersonDetectorAi.ScoreThresholdFor(sens);
                    var raw = _ai.Detect(work, threshold);
                    var boxes = FilterBoxes(raw, _maskWork, _workScale, task.Region);
                    _lastBoxes = boxes;
                    _lastBoxesAt = now;
                    _lastDetectAt = now;
                    if (!cooldown && !lightSuppressed && boxes.Count > 0)
                    {
                        triggerReason = "检测到人员";
                        triggerScore = boxes.Max(b => b.Score);
                    }
                }
            }
            else
            {
                _sil ??= new SilhouetteDetector();
                bool runHog = stats.IsMotion || (now - _lastHogAt).TotalMilliseconds > 1800;
                var raw = _sil.Detect(work, _maskWork, sens, runHog, out bool personHit);
                if (runHog) _lastHogAt = now;
                var boxes = FilterBoxes(raw, _maskWork, _workScale, task.Region);
                _lastBoxes = boxes;
                _lastBoxesAt = now;
                _lastDetectAt = now;
                if (!cooldown && !lightSuppressed && boxes.Count > 0)
                {
                    if (personHit)
                    {
                        triggerReason = "检测到人形（剪影）";
                        triggerScore = boxes.Where(b => b.Kind == "person").Select(b => b.Score).DefaultIfEmpty(0.9).Max();
                    }
                    else if (boxes.Any(b => b.Kind == "motion"))
                    {
                        triggerReason = "检测到画面变化（剪影）";
                        triggerScore = boxes.Where(b => b.Kind == "motion").Max(b => b.Score);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            ReportError("检测失败：" + ex.Message, false);
        }

        // 画面静止 / 断流提醒（检测区域长时间几乎无变化时提醒一次）
        if (task.FrozenCheckEnabled) CheckFrozen(task, work, now);

        _analyzersPrimed = true;

        // 视频环形缓冲（仅运行中；全屏截图模式下短视频也录制整个屏幕）
        PushVideoRing(task, bgrFull);

        var stale = now - _lastBoxesAt > TimeSpan.FromMilliseconds(1600);
        EmitPreview(bgrFull, task.Region, stale ? new List<DetectionBox>() : _lastBoxes, now);

        if (triggerReason != null && IsSessionActive(session))
        {
            var trigNow = DateTime.Now;
            lock (_gate)
            {
                _triggerCount++;
                _lastTriggerAt = trigNow;
                _cooldownUntil = trigNow.AddSeconds(Math.Clamp(task.CooldownSeconds, 0, 3600));
            }
            await HandleTriggerAsync(task, session, triggerReason, triggerScore, trigNow, ct, triggerBehavior).ConfigureAwait(false);
        }
    }

    private DateTime CooldownEnd()
    {
        lock (_gate) return _cooldownUntil;
    }

    private Mat MakeWorkMat(Mat bgrFull)
    {
        if (_workScale >= 0.999) return bgrFull.Clone();
        var work = new Mat();
        Cv2.Resize(bgrFull, work, new Size(_workW, _workH), 0, 0, InterpolationFlags.Area);
        return work;
    }

    private void InitRuntime(MonitorTask task, int session)
    {
        DisposeRuntime();
        _runtimeSession = session;
        var region = task.Region;
        _workScale = Math.Min(1.0, Math.Min(640.0 / region.W, 480.0 / region.H));
        _workW = Math.Max(2, (int)Math.Round(region.W * _workScale));
        _workH = Math.Max(2, (int)Math.Round(region.H * _workScale));
        _maskFull = RegionMask.Build(region, region.W, region.H);
        _maskWork = RegionMask.Build(region, _workW, _workH);

        // 短视频录制范围：选择“全屏截图”时录制整个虚拟屏幕，其余模式录制检测区域
        _videoFullScreen = task.CaptureMode == CaptureMode.FullScreenScreenshot;
        if (_videoFullScreen)
        {
            var (_, _, vw, vh) = ScreenCapture.GetVirtualScreen();
            SetVideoSize(vw, vh);
        }
        else
        {
            SetVideoSize(region.W, region.H);
        }
        // 视频时间条样式（只有设置时间区域时才会实际绘制）
        var stripStyle = TimeOverlay.StyleFor(task);
        _videoStripH = task.TimeRegion is { IsValid: true } ? TimeOverlay.EvenStripHeightFor(_videoH, stripStyle.HeightPercent) : 0;
        _videoAppend = TimeOverlay.IsAppend(stripStyle.Layout);
        _videoStripTop = TimeOverlay.IsTop(stripStyle.Layout);
        _videoStripBg = stripStyle.Background;
        _ring.Clear();
        SoftResetAnalyzers();
        _classPaused = false;
        _lastPreviewAt = DateTime.MinValue;
    }

    private void SoftResetAnalyzers()
    {
        _motion.Reset();
        _sil?.Reset();
        _behavior?.Reset();
        _behaviorWorkBoxes = new List<DetectionBox>();
        _entryHits = 0;
        _analyzersPrimed = false;
        _lastCondActive = false;
        _lastBoxes = new List<DetectionBox>();
        _lastBoxesAt = DateTime.MinValue;
        _lastDetectAt = DateTime.MinValue;
        _lastHogAt = DateTime.MinValue;
        _ring.Clear();
        ResetFrozen();
    }

    private void ResetFrozen()
    {
        try { _frozenPrev?.Dispose(); } catch { }
        _frozenPrev = null;
        _frozenSince = DateTime.MinValue;
        _frozenAlerted = false;
    }

    private void DisposeRuntime()
    {
        _ai?.Dispose(); _ai = null;
        _sil?.Dispose(); _sil = null;
        _behavior?.Dispose(); _behavior = null;
        _behaviorWorkBoxes = new List<DetectionBox>();
        _entryHits = 0;
        _maskFull?.Dispose(); _maskFull = null;
        _maskWork?.Dispose(); _maskWork = null;
        _motion.Reset();
        _ring.Clear();
        _analyzersPrimed = false;
        _lastCondActive = false;
        _lastBoxes = new List<DetectionBox>();
        ResetFrozen();
    }

    private int EffectiveSensitivity(MonitorTask task)
    {
        if (task.UseCustomSensitivity) return Math.Clamp(task.CustomSensitivity, 0, 100);
        return Math.Clamp(_store.Settings.Sensitivity, 0, 100);
    }

    private static void MaskOutsideRegion(Mat work, Mat maskWork)
    {
        // 非区域像素置黑，不参与检测
        using var masked = new Mat();
        work.CopyTo(masked, maskWork);
        masked.CopyTo(work);
    }

    private static List<DetectionBox> FilterBoxes(List<DetectionBox> raw, Mat maskWork, double workScale, MonitorRegion region)
    {
        var list = new List<DetectionBox>();
        int mw = maskWork.Width, mh = maskWork.Height;
        foreach (var b in raw)
        {
            double cxWork = b.X + b.W / 2, cyWork = b.Y + b.H / 2;
            int mx = Math.Clamp((int)Math.Round(cxWork), 0, mw - 1), my = Math.Clamp((int)Math.Round(cyWork), 0, mh - 1);
            if (maskWork.At<byte>(my, mx) == 0) continue;
            double x = b.X / workScale, y = b.Y / workScale, w = b.W / workScale, h = b.H / workScale;
            x = Math.Clamp(x, 0, region.W); y = Math.Clamp(y, 0, region.H);
            w = Math.Min(w, region.W - x); h = Math.Min(h, region.H - y);
            if (w < 8 || h < 8) continue;
            list.Add(new DetectionBox { X = x, Y = y, W = w, H = h, Score = b.Score, Kind = b.Kind });
        }
        return list;
    }

    private void EmitPreview(Mat bgrFull, MonitorRegion region, List<DetectionBox> boxes, DateTime now)
    {
        int fps = Math.Clamp(_store.Settings.PreviewFps, 2, 15);
        if ((now - _lastPreviewAt).TotalMilliseconds < 1000.0 / fps) return;
        _lastPreviewAt = now;
        try
        {
            var bytes = Imaging.BgrToBgraBytes(bgrFull, 360, 240, out int pw, out int ph);
            var frame = new PreviewFrame
            {
                Bgra = bytes, Width = pw, Height = ph, RegionW = region.W, RegionH = region.H,
                Boxes = boxes.Select(b => new DetectionBox { X = b.X, Y = b.Y, W = b.W, H = b.H, Score = b.Score, Kind = b.Kind }).ToList()
            };
            PreviewUpdated?.Invoke(frame);
        }
        catch { }
    }

    private void SetVideoSize(int srcW, int srcH)
    {
        double vs = Math.Min(1.0, Math.Min(640.0 / Math.Max(1, srcW), 480.0 / Math.Max(1, srcH)));
        _videoW = Math.Max(2, ((int)Math.Round(srcW * vs)) & ~1);
        _videoH = Math.Max(2, ((int)Math.Round(srcH * vs)) & ~1);
    }

    private byte[]? CaptureVideoStrip(MonitorTask task)
    {
        if (_videoStripH <= 0 || task.TimeRegion is not { IsValid: true }) return null;
        using var crop = TryCaptureTimeCrop(task, null);
        return crop != null ? TimeOverlay.BuildVideoStripFromCrop(crop, _videoW, _videoStripH, _videoStripBg) : null;
    }

    /// <summary>按任务配置推送视频预录帧：全屏截图模式推送全屏画面，其余模式推送检测区域画面；时间条与隐私遮挡在此应用</summary>
    private void PushVideoRing(MonitorTask task, Mat regionBgr)
    {
        if (!task.RecordVideo) return;
        byte[]? strip = CaptureVideoStrip(task);
        if (_videoFullScreen)
        {
            try
            {
                var (vx, vy, vw, vh) = ScreenCapture.GetVirtualScreen();
                var bytes = ScreenCapture.CaptureBgra(vx, vy, vw, vh);
                using var full = Imaging.BgraToBgr(bytes, vw, vh);
                PrivacyRedactor.ApplyAll(task, full, vx, vy);
                PushRingFrame(full, strip);
            }
            catch { }
        }
        else
        {
            try
            {
                using var redacted = regionBgr.Clone();
                PrivacyRedactor.ApplyAll(task, redacted, task.Region.X, task.Region.Y);
                PushRingFrame(redacted, strip);
            }
            catch { }
        }
    }

    private void PushRingFrame(Mat bgrFull, byte[]? strip)
    {
        if (_videoW <= 1 || _videoH <= 1) return;
        try
        {
            using var resized = new Mat();
            Cv2.Resize(bgrFull, resized, new Size(_videoW, _videoH), 0, 0, InterpolationFlags.Area);
            var bytes = new byte[_videoW * _videoH * 3];
            Marshal.Copy(resized.Data, bytes, 0, bytes.Length);
            _ring.Enqueue(new RingFrame { Bgr = bytes, Strip = strip, W = _videoW, H = _videoH });
            while (_ring.Count > RingCapacity) _ring.Dequeue();
        }
        catch { }
    }

    // ---------------- 触发处理 ----------------

    private async Task HandleTriggerAsync(MonitorTask task, int session, string reason, double score, DateTime triggerTime, CancellationToken ct, string behavior = "")
    {
        IsCapturing = true;
        try
        {
            if (HideWindowsForCaptureAsync != null)
            {
                try { await HideWindowsForCaptureAsync().ConfigureAwait(false); } catch { }
            }
            await Task.Delay(220, ct).ConfigureAwait(false);
            if (!IsSessionActive(session)) return;

            var ev = new TriggerEvent
            {
                TaskId = task.Id,
                TaskName = task.Name,
                Time = triggerTime,
                Reason = reason,
                Score = score,
                Note = task.Note,
                Behavior = behavior ?? "",
                DetectionMode = (task.BehaviorEnabled ? (BehaviorModes.IsIntrusion(task.BehaviorMode) ? "屏幕 · 人员进入识别" : "屏幕 · 智能动作识别") : task.DetectionMode == DetectionMode.Ai ? "检测人（离线 AI）" : "检测物体移动（剪影）"),
                CaptureMode = task.CaptureMode switch
                {
                    CaptureMode.RegionScreenshot => "监控区域截图",
                    CaptureMode.FullScreenScreenshot => "全屏截图",
                    _ => "仅记录触发时间"
                }
            };
            string stamp = triggerTime.ToString("yyyyMMdd_HHmmss_fff");
            string shotDir = AppPaths.ShotFolder(task.Name);
            string videoDir = AppPaths.VideoFolder(task.Name);
            string safe = AppPaths.SafeName(task.Name);
            var style = TimeOverlay.StyleFor(task);
            bool hasTimeRegion = task.TimeRegion is { IsValid: true };

            // 0) “仅记录触发时间”且未开启录像、但设置了时间区域：没有截图/视频可合并，单独保存一张时间区域截图
            if (hasTimeRegion && task.CaptureMode == CaptureMode.TimeOnly && !task.RecordVideo)
            {
                using var tcropOnly = TryCaptureTimeCrop(task, ev);
                if (tcropOnly != null)
                {
                    try
                    {
                        string tabs = AppPaths.UniqueFile(shotDir, $"{safe}_{stamp}_time", ".png");
                        Imaging.SavePng(tcropOnly, tabs);
                        ev.TimeImage = AppPaths.ToRel(tabs);
                    }
                    catch (Exception ex)
                    {
                        ev.Note = AppendNote(ev.Note, "时间区域截图失败：" + ex.Message);
                    }
                }
            }

            // 1) 初始截图（连拍）：时间条按任务样式合并到截图，隐私遮挡在保存前应用
            if (task.CaptureMode != CaptureMode.TimeOnly)
            {
                int count = Math.Clamp(task.BurstCount <= 0 ? 1 : task.BurstCount, 1, 10);
                int interval = Math.Clamp(task.BurstIntervalMs, 100, 2000);
                for (int i = 0; i < count; i++)
                {
                    if (i > 0) await Task.Delay(interval, ct).ConfigureAwait(false);
                    if (!IsSessionActive(session)) return;
                    string suffix = count > 1 ? $"_{i + 1}" : "";
                    string rel = CaptureScreenshot(task, ev, shotDir, safe, stamp, suffix, style);
                    ev.Files.Add(rel);
                    if (string.IsNullOrEmpty(ev.Thumbnail)) ev.Thumbnail = rel;
                }
            }

            // 2) 短视频 / 持续录像 / 连续抓拍
            if (task.ContinuousEnabled && (task.RecordVideo || task.CaptureMode != CaptureMode.TimeOnly))
            {
                await ContinuousSessionAsync(task, ev, stamp, videoDir, shotDir, session, style, ct).ConfigureAwait(false);
            }
            else if (task.RecordVideo)
            {
                await RecordVideoAsync(task, ev, stamp, videoDir, shotDir, ct).ConfigureAwait(false);
            }

            // 没有任何监控画面截图/视频封面时，用单独保存的时间区域截图充当缩略图（“仅记录触发时间”+时间区域）
            if (string.IsNullOrEmpty(ev.Thumbnail) && !string.IsNullOrEmpty(ev.TimeImage))
                ev.Thumbnail = ev.TimeImage;

            ev.Score = Math.Round(ev.Score, 3);
            _store.AddEvent(ev);
            try { Triggered?.Invoke(task, ev); } catch { }

            // 异步清理旧文件（不阻塞引擎）
            KickCleanup();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ReportError("保存触发结果失败：" + ex.Message, true);
        }
        finally
        {
            if (RestoreWindowsAfterCaptureAsync != null)
            {
                try { await RestoreWindowsAfterCaptureAsync().ConfigureAwait(false); } catch { }
            }
            SoftResetAnalyzers();
            _ignoreUntil = DateTime.Now.AddMilliseconds(420);
            IsCapturing = false;
        }
    }

    /// <summary>保存一张截图（应用隐私遮挡与时间条样式），返回相对程序目录的路径</summary>
    private string CaptureScreenshot(MonitorTask task, TriggerEvent ev, string shotDir, string safe, string stamp, string suffix, TimeStripStyle style)
    {
        bool hasTime = task.TimeRegion is { IsValid: true };
        using var timeCrop = hasTime ? TryCaptureTimeCrop(task, ev) : null;
        if (task.CaptureMode == CaptureMode.RegionScreenshot)
        {
            var bytes = ScreenCapture.CaptureBgra(task.Region.X, task.Region.Y, task.Region.W, task.Region.H);
            using var bgr = Imaging.BgraToBgr(bytes, task.Region.W, task.Region.H);
            PrivacyRedactor.ApplyAll(task, bgr, task.Region.X, task.Region.Y);
            string absPath = AppPaths.UniqueFile(shotDir, $"{safe}_{stamp}{suffix}", ".png");
            if (task.Region.Shape == RegionShape.Polygon)
            {
                using var final = _maskFull != null
                    ? TimeOverlay.ApplyPolygonBgra(bgr, _maskFull, timeCrop, style)
                    : TimeOverlay.ApplyBgr(bgr, timeCrop, style);
                Imaging.SavePng(final, absPath);
            }
            else
            {
                using var final = TimeOverlay.ApplyBgr(bgr, timeCrop, style);
                Imaging.SavePng(final, absPath);
            }
            if (timeCrop != null) ev.TimeOverlay = true;
            return AppPaths.ToRel(absPath);
        }
        else
        {
            var (vx, vy, vw, vh) = ScreenCapture.GetVirtualScreen();
            var bytes = ScreenCapture.CaptureBgra(vx, vy, vw, vh);
            using var bgr = Imaging.BgraToBgr(bytes, vw, vh);
            PrivacyRedactor.ApplyAll(task, bgr, vx, vy);
            string absPath = AppPaths.UniqueFile(shotDir, $"full_{safe}_{stamp}{suffix}", ".png");
            using var final = TimeOverlay.ApplyBgr(bgr, timeCrop, style);
            Imaging.SavePng(final, absPath);
            if (timeCrop != null) ev.TimeOverlay = true;
            return AppPaths.ToRel(absPath);
        }
    }

    private static Mat? TryCaptureTimeCrop(MonitorTask task, TriggerEvent? ev)
    {
        if (task.TimeRegion is not { IsValid: true } tr) return null;
        try
        {
            var bytes = ScreenCapture.CaptureBgra(tr.X, tr.Y, tr.W, tr.H);
            var crop = Imaging.BgraToBgr(bytes, tr.W, tr.H);
            PrivacyRedactor.ApplyAll(task, crop, tr.X, tr.Y);
            return crop;
        }
        catch (Exception ex)
        {
            if (ev != null) ev.Note = AppendNote(ev.Note, "时间区域截图失败：" + ex.Message);
            return null;
        }
    }

    private bool IsSessionRunning(int session)
    {
        lock (_gate) return _sessionId == session && _current != null && _state == EngineState.Running;
    }

    /// <summary>持续录像/连续抓拍期间判断触发条件是否仍然成立（目标是否仍在画面中）</summary>
    private bool EvaluateConditionActive(MonitorTask task, Mat work, int iter, int sens)
    {
        if (task.DetectionMode == DetectionMode.Ai)
        {
            if (iter != 1 && iter % 3 != 1) return _lastCondActive;
            try
            {
                _ai ??= new PersonDetectorAi(_modelPath, _anchorsPath);
                float threshold = PersonDetectorAi.ScoreThresholdFor(sens);
                var boxes = _ai.Detect(work, threshold);
                _lastCondActive = boxes.Count > 0;
            }
            catch { _lastCondActive = false; }
            return _lastCondActive;
        }
        else
        {
            try
            {
                _sil ??= new SilhouetteDetector();
                var boxes = _sil.Detect(work, _maskWork!, sens, false, out _);
                _lastCondActive = boxes.Count > 0;
            }
            catch { _lastCondActive = false; }
            return _lastCondActive;
        }
    }

    private async Task RecordVideoAsync(MonitorTask task, TriggerEvent ev, string stamp, string videoDir, string shotDir, CancellationToken ct)
    {
        int seconds = Math.Clamp(task.VideoSeconds <= 0 ? 6 : task.VideoSeconds, 1, 30);
        int vw = _videoW, vh = _videoH, stripH = _videoStripH;
        if (vw <= 1 || vh <= 1) return;
        var ringFrames = _ring.ToList();
        _ring.Clear();

        string? videoAbs = null;
        VideoWriter? writer = null;
        try
        {
            videoAbs = AppPaths.UniqueFile(videoDir, $"{AppPaths.SafeName(task.Name)}_{stamp}", ".mp4");
            Directory.CreateDirectory(videoDir);
            int outH = vh + (_videoAppend ? stripH : 0);
            writer = new VideoWriter(videoAbs, FourCC.FromString("mp4v"), VideoFps, new Size(vw, outH));
            if (!writer.IsOpened())
            {
                writer.Dispose(); writer = null;
                ev.Note = AppendNote(ev.Note, "无法初始化 MP4 编码器");
                videoAbs = null;
                return;
            }

            // 封面/缩略图（没有截图时取预录第一帧，带时间条与隐私遮挡）
            if (string.IsNullOrEmpty(ev.Thumbnail) && ringFrames.Count > 0)
            {
                var rf0 = ringFrames[0];
                using var m0 = Mat.FromPixelData(vh, vw, MatType.CV_8UC3, rf0.Bgr, vw * 3L);
                using var composed0 = TimeOverlay.ComposeVideoFrame(m0, rf0.Strip, vw, vh, stripH, _videoAppend, _videoStripTop, _videoStripBg);
                SaveThumbFromBgrMat(composed0, shotDir, stamp, ev);
                if (rf0.Strip != null) ev.TimeOverlay = true;
            }

            foreach (var rf in ringFrames)
            {
                using var m = Mat.FromPixelData(vh, vw, MatType.CV_8UC3, rf.Bgr, vw * 3L);
                using var composed = TimeOverlay.ComposeVideoFrame(m, rf.Strip, vw, vh, stripH, _videoAppend, _videoStripTop, _videoStripBg);
                writer.Write(composed);
            }

            int postCount = (int)Math.Round(seconds * VideoFps);
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < postCount; i++)
            {
                long targetMs = (long)((i + 1) * 1000.0 / VideoFps);
                long wait = targetMs - sw.ElapsedMilliseconds;
                if (wait > 0) await Task.Delay((int)wait, ct).ConfigureAwait(false);
                Mat bgr;
                if (_videoFullScreen)
                {
                    var (fx, fy, fw, fh) = ScreenCapture.GetVirtualScreen();
                    var fbytes = ScreenCapture.CaptureBgra(fx, fy, fw, fh);
                    bgr = Imaging.BgraToBgr(fbytes, fw, fh);
                    PrivacyRedactor.ApplyAll(task, bgr, fx, fy);
                }
                else
                {
                    var rbytes = ScreenCapture.CaptureBgra(task.Region.X, task.Region.Y, task.Region.W, task.Region.H);
                    bgr = Imaging.BgraToBgr(rbytes, task.Region.W, task.Region.H);
                    PrivacyRedactor.ApplyAll(task, bgr, task.Region.X, task.Region.Y);
                }
                using (bgr)
                {
                    using var small = new Mat();
                    Cv2.Resize(bgr, small, new Size(vw, vh), 0, 0, InterpolationFlags.Area);
                    using var crop = stripH > 0 ? TryCaptureTimeCrop(task, ev) : null;
                    byte[]? strip = crop != null ? TimeOverlay.BuildVideoStripFromCrop(crop, vw, stripH, _videoStripBg) : null;
                    if (strip != null) ev.TimeOverlay = true;
                    using var finalFrame = TimeOverlay.ComposeVideoFrame(small, strip, vw, vh, stripH, _videoAppend, _videoStripTop, _videoStripBg);
                    if (string.IsNullOrEmpty(ev.Thumbnail) && i == 0)
                        SaveThumbFromBgrMat(finalFrame, shotDir, stamp, ev);
                    writer.Write(finalFrame);
                }
            }
            writer.Release();
            writer = null;
            SecureFiles.ProtectInPlace(videoAbs);

            if (File.Exists(videoAbs) && new FileInfo(videoAbs).Length > 1024)
                ev.Video = AppPaths.ToRel(videoAbs);
            else
                ev.Note = AppendNote(ev.Note, "视频文件写入失败");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            ev.Note = AppendNote(ev.Note, "录像失败：" + ex.Message);
        }
        finally
        {
            try { writer?.Release(); writer?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 持续录像 / 连续抓拍：触发后按 5 帧/秒循环录制，目标仍在画面中就一直延长；
    /// 目标消失达到“继续等待秒数”、达到“最长持续秒数”或用户停止/暂停时结束，整段只生成一次事件和一段视频。
    /// </summary>
    private async Task ContinuousSessionAsync(MonitorTask task, TriggerEvent ev, string stamp, string videoDir, string shotDir, int session, TimeStripStyle style, CancellationToken ct)
    {
        int holdSec = Math.Clamp(task.ContinuousHoldSeconds <= 0 ? 5 : task.ContinuousHoldSeconds, 1, 120);
        int maxSec = Math.Clamp(task.ContinuousMaxSeconds <= 0 ? 180 : task.ContinuousMaxSeconds, 5, 3600);
        int intervalSec = Math.Clamp(task.IntervalShotSeconds, 0, 3600);
        bool canIntervalShots = intervalSec > 0 && task.CaptureMode != CaptureMode.TimeOnly;
        int vw = _videoW, vh = _videoH, stripH = _videoStripH;
        bool recordVideo = task.RecordVideo && vw > 1 && vh > 1;
        int sens = EffectiveSensitivity(task);
        string safe = AppPaths.SafeName(task.Name);
        _lastCondActive = false;

        var ringFrames = recordVideo ? _ring.ToList() : new List<RingFrame>();
        _ring.Clear();
        VideoWriter? writer = null;
        string? videoAbs = null;
        var sw = Stopwatch.StartNew();
        DateTime lastActive = DateTime.Now;
        DateTime lastShot = DateTime.Now;
        int shotIndex = 0, iter = 0;

        try
        {
            if (recordVideo)
            {
                videoAbs = AppPaths.UniqueFile(videoDir, $"{safe}_{stamp}", ".mp4");
                Directory.CreateDirectory(videoDir);
                int outH = vh + (_videoAppend ? stripH : 0);
                writer = new VideoWriter(videoAbs, FourCC.FromString("mp4v"), VideoFps, new Size(vw, outH));
                if (!writer.IsOpened())
                {
                    writer.Dispose(); writer = null;
                    ev.Note = AppendNote(ev.Note, "无法初始化 MP4 编码器");
                    recordVideo = false; videoAbs = null;
                }
            }

            if (recordVideo && writer != null)
            {
                if (string.IsNullOrEmpty(ev.Thumbnail) && ringFrames.Count > 0)
                {
                    var rf0 = ringFrames[0];
                    using var m0 = Mat.FromPixelData(vh, vw, MatType.CV_8UC3, rf0.Bgr, vw * 3L);
                    using var composed0 = TimeOverlay.ComposeVideoFrame(m0, rf0.Strip, vw, vh, stripH, _videoAppend, _videoStripTop, _videoStripBg);
                    SaveThumbFromBgrMat(composed0, shotDir, stamp, ev);
                    if (rf0.Strip != null) ev.TimeOverlay = true;
                }
                foreach (var rf in ringFrames)
                {
                    using var m = Mat.FromPixelData(vh, vw, MatType.CV_8UC3, rf.Bgr, vw * 3L);
                    using var composed = TimeOverlay.ComposeVideoFrame(m, rf.Strip, vw, vh, stripH, _videoAppend, _videoStripTop, _videoStripBg);
                    writer.Write(composed);
                }
            }
            ringFrames.Clear();

            const int stepMs = 200; // 5 帧/秒
            while (IsSessionRunning(session))
            {
                long targetMs = (long)((iter + 1) * stepMs);
                long wait = targetMs - sw.ElapsedMilliseconds;
                if (wait > 0) await Task.Delay((int)wait, ct).ConfigureAwait(false);
                iter++;
                if (!IsSessionRunning(session)) break;
                if (sw.Elapsed.TotalSeconds >= maxSec) break;

                DateTime now = DateTime.Now;
                Mat regionBgr = new();
                try
                {
                    var rbytes = ScreenCapture.CaptureBgra(task.Region.X, task.Region.Y, task.Region.W, task.Region.H);
                    regionBgr = Imaging.BgraToBgr(rbytes, task.Region.W, task.Region.H);
                    using var work = MakeWorkMat(regionBgr);
                    MaskOutsideRegion(work, _maskWork!);
                    if (EvaluateConditionActive(task, work, iter, sens)) lastActive = now;
                }
                catch { }

                if (recordVideo && writer != null)
                {
                    Mat frameBase;
                    if (_videoFullScreen)
                    {
                        try
                        {
                            var (fx, fy, fw, fh) = ScreenCapture.GetVirtualScreen();
                            var fbytes = ScreenCapture.CaptureBgra(fx, fy, fw, fh);
                            frameBase = Imaging.BgraToBgr(fbytes, fw, fh);
                            PrivacyRedactor.ApplyAll(task, frameBase, fx, fy);
                        }
                        catch
                        {
                            frameBase = regionBgr.Empty() ? new Mat() : regionBgr.Clone();
                            if (!frameBase.Empty()) PrivacyRedactor.ApplyAll(task, frameBase, task.Region.X, task.Region.Y);
                        }
                    }
                    else
                    {
                        frameBase = regionBgr.Empty() ? new Mat() : regionBgr.Clone();
                        if (!frameBase.Empty()) PrivacyRedactor.ApplyAll(task, frameBase, task.Region.X, task.Region.Y);
                    }
                    using (frameBase)
                    {
                        if (!frameBase.Empty())
                        {
                            using var small = new Mat();
                            Cv2.Resize(frameBase, small, new Size(vw, vh), 0, 0, InterpolationFlags.Area);
                            using var crop = stripH > 0 ? TryCaptureTimeCrop(task, ev) : null;
                            byte[]? strip = crop != null ? TimeOverlay.BuildVideoStripFromCrop(crop, vw, stripH, _videoStripBg) : null;
                            if (strip != null) ev.TimeOverlay = true;
                            using var finalFrame = TimeOverlay.ComposeVideoFrame(small, strip, vw, vh, stripH, _videoAppend, _videoStripTop, _videoStripBg);
                            if (string.IsNullOrEmpty(ev.Thumbnail)) SaveThumbFromBgrMat(finalFrame, shotDir, stamp, ev);
                            writer.Write(finalFrame);
                        }
                    }
                }
                regionBgr.Dispose();

                // 按间隔额外抓拍并合并到同一个事件
                if (canIntervalShots && (now - lastShot).TotalSeconds >= intervalSec)
                {
                    lastShot = now;
                    shotIndex++;
                    try
                    {
                        string rel = CaptureScreenshot(task, ev, shotDir, safe, stamp, $"_c{shotIndex}", style);
                        ev.Files.Add(rel);
                        if (string.IsNullOrEmpty(ev.Thumbnail)) ev.Thumbnail = rel;
                    }
                    catch (Exception ex) { ev.Note = AppendNote(ev.Note, "连续抓拍失败：" + ex.Message); }
                }

                if ((DateTime.Now - lastActive).TotalSeconds >= holdSec) break;
            }

            if (writer != null)
            {
                writer.Release();
                writer = null;
                if (videoAbs != null) SecureFiles.ProtectInPlace(videoAbs);
                if (videoAbs != null && File.Exists(videoAbs) && new FileInfo(videoAbs).Length > 1024)
                    ev.Video = AppPaths.ToRel(videoAbs);
                else
                    ev.Note = AppendNote(ev.Note, "视频文件写入失败");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ev.Note = AppendNote(ev.Note, "持续录像/连续抓拍失败：" + ex.Message);
        }
        finally
        {
            try { writer?.Release(); writer?.Dispose(); } catch { }
        }
    }

    /// <summary>画面静止 / 断流提醒：检测区域画面连续指定秒数几乎无变化时生成一条提醒记录并通知一次，直到画面重新变化</summary>
    private void CheckFrozen(MonitorTask task, Mat work, DateTime now)
    {
        try
        {
            int secs = Math.Clamp(task.FrozenThresholdSeconds <= 0 ? 30 : task.FrozenThresholdSeconds, 5, 3600);
            using var gray = new Mat();
            Cv2.CvtColor(work, gray, ColorConversionCodes.BGR2GRAY);
            using var small = new Mat();
            Cv2.Resize(gray, small, new Size(32, 32), 0, 0, InterpolationFlags.Area);
            if (_frozenPrev == null || _frozenPrev.Width != small.Width || _frozenPrev.Height != small.Height)
            {
                ResetFrozen();
                _frozenPrev = small.Clone();
                _frozenSince = now;
                return;
            }
            using var diff = new Mat();
            Cv2.Absdiff(small, _frozenPrev, diff);
            double mad = Cv2.Mean(diff).Val0;
            small.CopyTo(_frozenPrev);
            if (mad > 0.6)
            {
                _frozenSince = now;
                _frozenAlerted = false;
                return;
            }
            if (_frozenAlerted) return;
            if ((now - _frozenSince).TotalSeconds < secs) return;
            _frozenAlerted = true;

            var ev = new TriggerEvent
            {
                TaskId = task.Id,
                TaskName = task.Name,
                Time = now,
                Reason = "画面静止 / 疑似断流提醒",
                CaptureMode = "画面监测提醒",
                DetectionMode = task.DetectionMode == DetectionMode.Ai ? "检测人（离线 AI）" : "检测物体移动（剪影）",
                Note = $"检测区域画面已连续 {secs} 秒几乎无变化，可能视频卡死、暂停或断流。"
            };
            _store.AddEvent(ev);
            try { Triggered?.Invoke(task, ev); } catch { }
        }
        catch { }
    }

    private static void SaveThumbFromBgr(byte[] bgr, int w, int h, string shotDir, string stamp, TriggerEvent ev)
    {
        try
        {
            using var m = Mat.FromPixelData(h, w, MatType.CV_8UC3, bgr, w * 3L);
            SaveThumbFromBgrMat(m, shotDir, stamp, ev);
        }
        catch { }
    }

    private static void SaveThumbFromBgrMat(Mat bgr, string shotDir, string stamp, TriggerEvent ev)
    {
        try
        {
            string abs = AppPaths.UniqueFile(shotDir, $"{stamp}_video_thumb", ".jpg");
            double scale = Math.Min(1.0, 480.0 / Math.Max(1, Math.Max(bgr.Width, bgr.Height)));
            using var small = new Mat();
            if (scale < 0.999)
            {
                Cv2.Resize(bgr, small, new Size(Math.Max(1, (int)Math.Round(bgr.Width * scale)), Math.Max(1, (int)Math.Round(bgr.Height * scale))), 0, 0, InterpolationFlags.Area);
                Imaging.SaveJpg(small, abs, 90);
            }
            else
            {
                Imaging.SaveJpg(bgr, abs, 90);
            }
            ev.Thumbnail = AppPaths.ToRel(abs);
        }
        catch { }
    }

    private static string AppendNote(string note, string extra) => string.IsNullOrEmpty(note) ? extra : note + "；" + extra;

    // ---------------- 定时计划 ----------------

    private static bool TryParseHm(string? text, out int minutes)
    {
        minutes = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Split(':');
        if (parts.Length < 2) return false;
        if (!int.TryParse(parts[0], out int h) || !int.TryParse(parts[1], out int m)) return false;
        if (h < 0 || h > 23 || m < 0 || m > 59) return false;
        minutes = h * 60 + m;
        return true;
    }

    private void CheckSchedules(DateTime now)
    {
        var tasks = _store.SnapshotTasks();
        int nowMin = now.Hour * 60 + now.Minute;
        string dateKey = now.ToString("yyyyMMdd");
        var currentId = CurrentTaskId;
        var state = State;

        foreach (var t in tasks)
        {
            if (!t.ScheduleEnabled) continue;
            if (!TryParseHm(t.ScheduleStart, out int sm) || !TryParseHm(t.ScheduleStop, out int em)) continue;

            // 开始：在开始分钟（含 2 分钟宽限，避免被录像阻塞错过）触发
            if (IsWithinWindow(nowMin, sm, 2) && HolidayService.IsScheduleDayAllowed(t.ScheduleDays, now.DayOfWeek, now, t.ScheduleHolidayRun))
            {
                string key = t.Id + "|S";
                string mark = dateKey + "_" + sm;
                if (!_scheduleMarks.TryGetValue(key, out var last) || last != mark)
                {
                    _scheduleMarks[key] = mark;
                    bool alreadyThis = currentId == t.Id && state != EngineState.Stopped;
                    if (!alreadyThis) Start(t);
                    currentId = CurrentTaskId;
                    state = State;
                }
            }

            // 停止：普通计划在停止日判断当天；跨夜计划（开始>停止）判断前一天是否为启用日
            bool overnight = sm > em;
            var stopDate = overnight ? now.AddDays(-1) : now;
            if (IsWithinWindow(nowMin, em, 2) && HolidayService.IsScheduleDayAllowed(t.ScheduleDays, stopDate.DayOfWeek, stopDate, t.ScheduleHolidayRun))
            {
                string key = t.Id + "|E";
                string mark = dateKey + "_" + em;
                if (!_scheduleMarks.TryGetValue(key, out var last) || last != mark)
                {
                    _scheduleMarks[key] = mark;
                    if (CurrentTaskId == t.Id && State != EngineState.Stopped) Stop();
                    currentId = CurrentTaskId;
                    state = State;
                }
            }
        }
    }

    private static bool IsWithinWindow(int nowMin, int targetMin, int windowMinutes)
    {
        if (nowMin >= targetMin && nowMin < targetMin + windowMinutes) return true;
        // 跨午夜窗口
        if (targetMin + windowMinutes > 24 * 60 && nowMin < targetMin + windowMinutes - 24 * 60) return true;
        return false;
    }

    // ---------------- 清理 ----------------

    private void MaybeRunPeriodicCleanup(DateTime now)
    {
        if (!_store.Settings.CleanupEnabled) return;
        if ((now - _lastCleanupCheck).TotalMinutes < 10) return;
        _lastCleanupCheck = now;
        KickCleanup();
    }

    private void KickCleanup()
    {
        if (!_store.Settings.CleanupEnabled) return;
        if (Interlocked.CompareExchange(ref _cleanupRunning, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try { _store.RunCleanup(); }
            catch { }
            finally { Interlocked.Exchange(ref _cleanupRunning, 0); }
        });
    }

    // ---------------- 错误上报 ----------------

    private void ReportError(string message, bool show)
    {
        var now = DateTime.Now;
        lock (_gate)
        {
            if (message == _lastError && (now - _lastErrorAt).TotalSeconds < 8) return;
            _lastError = message;
            _lastErrorAt = now;
        }
        if (show || (now - _lastErrorLogAt).TotalSeconds >= 8)
        {
            _lastErrorLogAt = now;
            try { ErrorOccurred?.Invoke(message); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        try { _loopTask?.Wait(1500); } catch { }
        try { DisposeRuntime(); } catch { }
        _motion.Dispose();
    }
}
