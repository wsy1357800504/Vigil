using System.Runtime.InteropServices;
using Guanlan.Models;
using Guanlan.Services;
using OpenCvSharp;

namespace Guanlan.Core;

/// <summary>单个实时检测任务工作器：海康 RTSP 实时流 → 离线 AI 人员检测 + 行为分析 → 自动截图/录像（带时间来源标记的水印）</summary>
public sealed class LiveTaskWorker : IDisposable
{
    private const int RingCapacity = 8;
    private const double VideoFps = 10.0;
    private const int MaxVideoWidth = 960, MaxVideoHeight = 540;
    private const int MaxFrameWidth = 1280;
    /// <summary>实时预览帧最大尺寸（保持摄像头原始横屏比例等比缩放；放大预览时更清晰）</summary>
    private const int PreviewMaxWidth = 640, PreviewMaxHeight = 360;
    private const int WorkMaxWidth = 480, WorkMaxHeight = 360;
    /// <summary>全局并发推理上限：多个实时检测任务同时运行时限制 AI 推理并发，避免占满 CPU 导致界面卡顿、预览掉帧</summary>
    private static readonly SemaphoreSlim AiGate = new(Math.Max(1, Math.Min(2, Environment.ProcessorCount / 2)));

    private readonly Store _store;
    private readonly string _modelPath;
    private readonly string _anchorsPath;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _loopTask;
    private bool _disposed;

    private EngineState _state = EngineState.Running;
    private LiveTask _task;
    private int _triggerCount;
    private DateTime _cooldownUntil = DateTime.MinValue;
    private string _statusMessage = "";
    private PreviewFrame? _latestPreview;

    private VideoCapture? _cap;
    // 独立读帧线程：持续以摄像头帧率把 RTSP 流读空，只保留最新一帧供处理线程取用，
    // 避免慢速消费（AI 推理 / 写盘）期间相机或网络缓冲区丢帧导致画面花屏、延迟累积。
    private readonly object _frameGate = new();
    private Mat? _latestRaw;          // 共享最新原始帧（预分配复用，避免每帧大对象分配触发 GC 停顿）
    private long _rawSeq;
    private long _processedSeq;
    private DateTime _lastRawAt = DateTime.MinValue;
    private DateTime _lastProcessedAt = DateTime.MinValue;
    private Thread? _readerThread;
    private CancellationTokenSource? _readerCts;
    private volatile bool _readerFailed;
    private volatile bool _readerNeedsReconnect;
    private string _readerError = "";
    private int _warmupFrames;
    private long _goodRawFrames;
    private int _badReconnects;
    private bool _greyGuardCalibrated;
    // 复用缓冲（处理线程独占；全部预分配，稳态下处理一帧不再分配大对象）
    private Mat? _procRaw;
    private Mat? _normFrame;
    private Mat? _workMat;
    private Mat? _smallMat;
    private Mat? _ringMat;
    private Mat? _recSmallMat;
    private Mat? _previewMat;
    private Mat? _previewBgra;
    private byte[][]? _previewPool;
    private int _previewSlot;
    private int _frameW = 1280, _frameH = 720;
    private int _workW = 640, _workH = 360;
    private int _videoW = 960, _videoH = 540;
    private readonly Queue<byte[]> _ring = new();
    private PersonDetectorAi? _ai;
    private SilhouetteDetector? _sil;
    private readonly MotionAnalyzer _motion = new();
    private BehaviorAnalyzer? _behavior;
    private List<DetectionBox> _behaviorWorkBoxes = new();
    private bool _primed;
    private bool _classPaused; // 上课期间不检测：仅预览、不检测
    private DateTime _lastAiAt = DateTime.MinValue;
    private DateTime _lastPreviewAt = DateTime.MinValue;
    private DateTime _ignoreUntil = DateTime.MinValue;
    private List<DetectionBox> _lastBoxes = new();
    private DateTime _lastBoxesAt = DateTime.MinValue;

    // 录像状态机
    private bool _recording;
    private VideoWriter? _writer;
    private TriggerEvent? _recEvent;
    private LiveTask? _recTask;
    private string? _recVideoAbs;
    private int _recTotalFrames, _recFramesWritten;
    private DateTime _recStartedAt = DateTime.MinValue;

    // 时间来源：NT=网络/设备时间，LT=电脑本地时间
    private long _timeOffsetTicks;
    private volatile string _timeSource = "LT";
    private DateTime _lastTimeSync = DateTime.MinValue;
    private int _timeSyncBusy;

    // 人员进入识别：连续检测到人员的起始时间
    private DateTime? _intrusionSince;

    // 离线/遮挡提醒
    private DateTime? _offlineSince;
    private bool _offlineAlerted;
    private DateTime? _occludedSince;
    private bool _occludedAlerted;

    public event Action? StateChanged;
    public event Action<PreviewFrame>? PreviewUpdated;
    public event Action<LiveTask, TriggerEvent>? Triggered;
    public event Action<string>? ErrorOccurred;

    public LiveTaskWorker(Store store, string modelPath, string anchorsPath, LiveTask task)
    {
        _store = store;
        _modelPath = modelPath;
        _anchorsPath = anchorsPath;
        _task = task.Clone();
    }

    public string TaskId { get { lock (_gate) return _task.Id; } }
    public EngineState State { get { lock (_gate) return _state; } }
    public LiveTask CurrentTask { get { lock (_gate) return _task.Clone(); } }
    public int TriggerCount { get { lock (_gate) return _triggerCount; } }
    public bool IsRecording { get { lock (_gate) return _recording; } }
    public string StatusMessage { get { lock (_gate) return _statusMessage; } }
    public string TimeSource => _timeSource;
    public TimeSpan CooldownRemaining
    {
        get { lock (_gate) { var r = _cooldownUntil - DateTime.Now; return r > TimeSpan.Zero ? r : TimeSpan.Zero; } }
    }

    public PreviewFrame? LatestPreview { get { lock (_gate) return _latestPreview; } }

    public void Start()
    {
        _loopTask = Task.Run(() => LoopAsync(_cts.Token));
    }

    public void Pause()
    {
        bool changed = false;
        lock (_gate) { if (_state == EngineState.Running) { _state = EngineState.Paused; changed = true; } }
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
                _ignoreUntil = DateTime.Now.AddMilliseconds(250);
                changed = true;
            }
        }
        if (changed) StateChanged?.Invoke();
    }

    public void Stop()
    {
        bool changed = false;
        lock (_gate)
        {
            if (_state == EngineState.Stopped) return;
            _state = EngineState.Stopped;
            changed = true;
        }
        try { _cts.Cancel(); } catch { }
        if (changed) StateChanged?.Invoke();
    }

    private void SetStatus(string s)
    {
        if (_statusMessage == s) return;
        lock (_gate) _statusMessage = s;
    }

    private bool IsRunningState() { lock (_gate) return _state != EngineState.Stopped; }
    private bool IsPaused() { lock (_gate) return _state == EngineState.Paused; }

    private DateTime DisplayNow(out string sourceTag)
    {
        sourceTag = _timeSource;
        return DateTime.Now.AddTicks(Interlocked.Read(ref _timeOffsetTicks));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && IsRunningState())
            {
                try
                {
                    await TickAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { ReportError("实时检测异常：" + ex.Message, false); try { await Task.Delay(500, ct).ConfigureAwait(false); } catch { break; } }
            }
        }
        finally
        {
            try { FinishRecording(); } catch { }
            DisposeRuntime();
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var now = DateTime.Now;
        MaybeScheduleTimeSync(now);

        if (_cap == null)
        {
            if (!OpenCapture())
            {
                HandleOffline(now);
                await Task.Delay(900, ct).ConfigureAwait(false);
                return;
            }
            StartReader();
            _offlineSince = null;
            _offlineAlerted = false;
            SetStatus("正在缓冲实时画面…");
            ResetAnalyzers();
            _ignoreUntil = DateTime.Now.AddMilliseconds(180);
        }

        // 读帧线程异常退出 / 读帧失败 / 连续损坏帧：按断流处理，释放连接后自动重连（重连可获得新的关键帧，快速恢复画面）
        var readerThread = _readerThread;
        if (_cap != null && (_readerFailed || _readerNeedsReconnect || readerThread == null || !readerThread.IsAlive))
        {
            bool badStream = _readerNeedsReconnect;
            _readerNeedsReconnect = false;
            if (badStream)
            {
                // 连续 2 次刚重连又判定为灰屏损坏：可能画面本身就是大面积灰色场景，停用灰帧重连，避免死循环
                _badReconnects = _goodRawFrames < 40 ? _badReconnects + 1 : 1;
                if (_badReconnects >= 2) _greyGuardCalibrated = true;
            }
            _goodRawFrames = 0;
            HandleReadFailure(DateTime.Now);
            if (badStream) SetStatus("画面解码异常，正在重新连接摄像头…");
            await Task.Delay(400, ct).ConfigureAwait(false);
            return;
        }

        if (now < _ignoreUntil)
        {
            await Task.Delay(15, ct).ConfigureAwait(false);
            return;
        }

        // 限制处理帧率（最高约 20 帧/秒），始终处理最新的一帧；没有新帧时等待相机出帧
        if ((now - _lastProcessedAt).TotalMilliseconds < 45)
        {
            await Task.Delay(10, ct).ConfigureAwait(false);
            return;
        }
        Mat? raw = null;
        long seq;
        lock (_frameGate)
        {
            seq = _rawSeq;
            if (seq != _processedSeq && _latestRaw != null && !_latestRaw.Empty())
            {
                // 复制到处理线程私有缓冲（预分配复用，零大对象分配）
                if (_procRaw == null || _procRaw.Size() != _latestRaw.Size() || _procRaw.Type() != _latestRaw.Type())
                {
                    try { _procRaw?.Dispose(); } catch { }
                    _procRaw = new Mat();
                    _latestRaw.CopyTo(_procRaw);
                }
                else _latestRaw.CopyTo(_procRaw);
                raw = _procRaw;
            }
        }
        if (raw == null)
        {
            DateTime lastRaw;
            lock (_frameGate) lastRaw = _lastRawAt;
            if (lastRaw != DateTime.MinValue && (now - lastRaw).TotalSeconds > 8)
                HandleReadFailure(now); // 相机停止出帧超时：重连
            await Task.Delay(12, ct).ConfigureAwait(false);
            return;
        }
        _processedSeq = seq;
        _lastProcessedAt = DateTime.Now;
        if (_statusMessage == "正在缓冲实时画面…") SetStatus("");

        var frame = NormalizeFrame(raw);
        var localNow = DateTime.Now;
        var displayTime = DisplayNow(out string timeSource);

        // 叠加时间水印（NT=网络/设备时间，LT=电脑本地时间）
        CameraOverlay.DrawTimestamp(frame, displayTime, timeSource);

        if (IsPaused())
        {
            if (_recording) FinishRecording();
            EmitPreview(frame, new List<DetectionBox>(), localNow);
            await Task.Delay(120, ct).ConfigureAwait(false);
            return;
        }

        // 上课期间不检测：当前正在上课（ClassIsland 课表）时仅保持预览、不检测不触发（含遮挡提醒），下课后自动恢复
        if (ClassIslandService.ShouldPauseDetection())
        {
            if (_recording) FinishRecording();
            if (!_classPaused)
            {
                _classPaused = true;
                ResetAnalyzers();
            }
            EmitPreview(frame, new List<DetectionBox>(), localNow);
            if (_task.HasRegion) DrawRegionOverlay(frame);
            await Task.Delay(80, ct).ConfigureAwait(false);
            return;
        }
        if (_classPaused)
        {
            _classPaused = false;
            ResetAnalyzers();
            _ignoreUntil = DateTime.Now.AddMilliseconds(220);
        }

        // 画面遮挡检测（原始画面平均亮度过低或几乎无变化）
        bool occluded = false;
        if (_task.OcclusionCheckEnabled)
        {
            try
            {
                _smallMat ??= new Mat();
                Cv2.Resize(frame, _smallMat, new Size(64, 36), 0, 0, InterpolationFlags.Area);
                Cv2.MeanStdDev(_smallMat, out var mean, out var std);
                occluded = mean.Val0 < 10.0 || std.Val0 < 4.0;
            }
            catch { }
        }
        if (occluded)
        {
            _occludedSince ??= localNow;
            if (!_occludedAlerted && (localNow - _occludedSince.Value).TotalSeconds >= Math.Clamp(_task.OcclusionThresholdSeconds, 3, 3600))
            {
                _occludedAlerted = true;
                int secs = Math.Clamp(_task.OcclusionThresholdSeconds, 3, 3600);
                RaiseAlert("实时画面被遮挡 / 无法观看", $"摄像头画面已连续 {secs} 秒过暗或几乎无变化，可能镜头被遮挡、关闭或视频中断。", localNow, timeSource);
                SetStatus("画面可能被遮挡");
            }
            EmitPreview(frame, new List<DetectionBox>(), localNow);
            if (_task.HasRegion) DrawRegionOverlay(frame);
            if (_recording) WriteRecordingFrame(frame);
            await Task.Delay(60, ct).ConfigureAwait(false);
            return;
        }
        _occludedSince = null;
        _occludedAlerted = false;

        _workMat ??= new Mat();
        var work = _workMat;
        if (frame.Width > WorkMaxWidth || frame.Height > WorkMaxHeight)
            Cv2.Resize(frame, work, new Size(_workW, _workH), 0, 0, InterpolationFlags.Area);
        else
            frame.CopyTo(work);
        // 框选检测区域：区域外置黑，不参与人员识别与行为判定
        if (_task.HasRegion) MaskOutsideRegion(work);

        bool cooldown = localNow < CooldownEnd();
        string? triggerReason = null;
        double triggerScore = 0;
        string triggerBehavior = "";

        try
        {
            bool behaviorOn = _task.BehaviorEnabled;
            bool entryOn = behaviorOn && BehaviorModes.IsIntrusion(_task.BehaviorMode);
            bool smartOn = behaviorOn && !entryOn;
            bool personOn = _task.DetectPerson || behaviorOn;
            if (personOn)
            {
                bool run = !_primed || (localNow - _lastAiAt).TotalMilliseconds > 420 || _behaviorWorkBoxes.Count == 0;
                if (run && AiGate.Wait(0))
                {
                    try
                    {
                        _ai ??= new PersonDetectorAi(_modelPath, _anchorsPath);
                        float thr = PersonDetectorAi.ScoreThresholdFor(Math.Clamp(behaviorOn ? _task.BehaviorSensitivity : _task.Sensitivity, 0, 100));
                        _behaviorWorkBoxes = _ai.Detect(work, thr);
                        _lastAiAt = localNow;
                        _lastBoxes = _behaviorWorkBoxes.Select(b => new DetectionBox { X = b.X, Y = b.Y, W = b.W, H = b.H, Score = b.Score, Kind = "person" }).ToList();
                        _lastBoxesAt = localNow;
                    }
                    finally { AiGate.Release(); }
                }
            }
            if (entryOn)
            {
                // 人员进入识别：只要检测区域内有人员持续出现约 0.6 秒即触发，不判定具体动作（稳定、误报少）
                if (_behaviorWorkBoxes.Count > 0)
                {
                    _intrusionSince ??= localNow;
                    if (!cooldown && !_recording && (localNow - _intrusionSince.Value).TotalSeconds >= 0.6)
                    {
                        triggerReason = _task.HasRegion ? "检测到人员进入检测区域" : "检测到人员进入画面";
                        triggerScore = _behaviorWorkBoxes.Max(b => b.Score);
                        triggerBehavior = "Enter";
                        _intrusionSince = null;
                    }
                }
                else _intrusionSince = null;
            }
            else if (smartOn)
            {
                _intrusionSince = null;
                _behavior ??= new BehaviorAnalyzer();
                var hits = _behavior.Process(work, _behaviorWorkBoxes, _task.BehaviorFlags, _task.BehaviorSensitivity, _task.BehaviorDwellSeconds, _task.GuardLinePercent, localNow);
                if (!cooldown && !_recording && hits.Count > 0)
                {
                    var hit = hits.OrderByDescending(h => h.Score).First();
                    triggerReason = hit.Reason;
                    triggerScore = hit.Score;
                    triggerBehavior = hit.Key;
                }
            }
            else
            {
                _intrusionSince = null;
                if (_task.DetectPerson && !cooldown && !_recording && _behaviorWorkBoxes.Count > 0)
                {
                    _intrusionSince ??= localNow;
                    if ((localNow - _intrusionSince.Value).TotalSeconds >= 0.6)
                    {
                        triggerReason = "实时检测发现人员";
                        triggerScore = _behaviorWorkBoxes.Max(b => b.Score);
                        _intrusionSince = null;
                    }
                }
                else if (_behaviorWorkBoxes.Count == 0) _intrusionSince = null;
            }
        }
        catch (Exception ex)
        {
            ReportError("实时检测失败：" + ex.Message, false);
        }
        _primed = true;

        var stale = localNow - _lastBoxesAt > TimeSpan.FromMilliseconds(1200);
        EmitPreview(frame, stale ? new List<DetectionBox>() : _lastBoxes, localNow);
        // 预览帧不含区域框（界面自行叠加绘制）；保存的截图、录像与预录帧叠加框选区域边框
        if (_task.HasRegion) DrawRegionOverlay(frame);
        if (_task.RecordVideo && !_recording) PushRing(frame);

        if (_recording)
        {
            WriteRecordingFrame(frame);
            await Task.Delay(1, ct).ConfigureAwait(false);
            return;
        }

        if (triggerReason != null && IsRunningState())
        {
            var trigNow = DateTime.Now;
            lock (_gate)
            {
                _triggerCount++;
                _cooldownUntil = trigNow.AddSeconds(Math.Clamp(_task.CooldownSeconds, 0, 3600));
            }
            HandleCaptureTrigger(triggerReason, triggerScore, trigNow, frame, triggerBehavior, TimeSource);
        }
        await Task.Delay(1, ct).ConfigureAwait(false);
    }

    /// <summary>把原始帧归一化到不超过 1280×720 的工作帧；复用预分配缓冲 _normFrame（不产生大对象分配）</summary>
    private Mat NormalizeFrame(Mat raw)
    {
        _normFrame ??= new Mat();
        if (raw.Width <= MaxFrameWidth && raw.Height <= 800)
        {
            raw.CopyTo(_normFrame);
            return _normFrame;
        }
        int w = MaxFrameWidth;
        int h = Math.Max(2, (int)Math.Round(raw.Height * (double)w / raw.Width) & ~1);
        Cv2.Resize(raw, _normFrame, new Size(w, h), 0, 0, InterpolationFlags.Area);
        return _normFrame;
    }

    private bool OpenCapture()
    {
        try
        {
            CloseCapture();
            // fflags;discardcorrupt：让 FFmpeg 丢弃损坏的数据包，减少丢包/坏包造成的花屏帧
            Environment.SetEnvironmentVariable("OPENCV_FFMPEG_CAPTURE_OPTIONS", _task.UseTcp
                ? "rtsp_transport;tcp|stimeout;5000000|fflags;discardcorrupt"
                : "rtsp_transport;udp|stimeout;5000000|fflags;discardcorrupt");
            var cap = new VideoCapture();
            bool opened = false;
            try { opened = cap.Open(_task.RtspUrl, VideoCaptureAPIs.FFMPEG); } catch { opened = false; }
            if (!opened || !cap.IsOpened())
            {
                try { cap.Dispose(); } catch { }
                return false;
            }
            try { cap.Set(VideoCaptureProperties.BufferSize, 1); } catch { }
            _cap = cap;
            int w = (int)cap.Get(VideoCaptureProperties.FrameWidth);
            int h = (int)cap.Get(VideoCaptureProperties.FrameHeight);
            _frameW = w > 0 ? Math.Min(w, MaxFrameWidth) : 1280;
            _frameH = h > 0 ? Math.Max(2, (int)Math.Round((double)_frameW * h / w) & ~1) : 720;
            if (w <= 0 || h <= 0) { _frameW = 1280; _frameH = 720; }
            _workW = Math.Max(2, (int)Math.Round(_frameW * Math.Min(1.0, Math.Min((double)WorkMaxWidth / _frameW, (double)WorkMaxHeight / _frameH))));
            _workH = Math.Max(2, (int)Math.Round(_frameH * Math.Min(1.0, Math.Min((double)WorkMaxWidth / _frameW, (double)WorkMaxHeight / _frameH))));
            double vs = Math.Min(1.0, Math.Min((double)MaxVideoWidth / _frameW, (double)MaxVideoHeight / _frameH));
            _videoW = Math.Max(2, ((int)Math.Round(_frameW * vs)) & ~1);
            _videoH = Math.Max(2, ((int)Math.Round(_frameH * vs)) & ~1);
            _ring.Clear();
            return true;
        }
        catch { return false; }
    }

    private void CloseCapture()
    {
        try { StopReader(); } catch { }
        try { _cap?.Release(); _cap?.Dispose(); } catch { }
        _cap = null;
    }

    /// <summary>启动持续读帧线程（专用高优先级线程）：以摄像头帧率把 RTSP 流读空，校验帧完整性与解码损坏，
    /// 只把最新一帧复制到复用缓冲留给处理线程（读帧线程不分配大对象，避免 GC 停顿造成读帧卡顿与丢帧）。</summary>
    private void StartReader()
    {
        StopReader();
        var cap = _cap;
        if (cap == null) return;
        _readerFailed = false;
        _readerNeedsReconnect = false;
        _readerError = "";
        _rawSeq = 0;
        _processedSeq = 0;
        _goodRawFrames = 0;
        _lastRawAt = DateTime.MinValue;
        _lastProcessedAt = DateTime.MinValue;
        _warmupFrames = 2; // 丢弃连接建立后的前 2 帧，避免显示解码初期的半帧 / 灰帧
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _readerCts = cts;
        var token = cts.Token;
        var th = new Thread(() => ReaderLoop(cap, token))
        {
            IsBackground = true,
            Name = "GuanlanLiveReader",
            Priority = ThreadPriority.AboveNormal
        };
        _readerThread = th;
        try { th.Start(); } catch { _readerFailed = true; }
    }

    private void StopReader()
    {
        var cts = _readerCts;
        _readerCts = null;
        try { cts?.Cancel(); } catch { }
        var t = _readerThread;
        _readerThread = null;
        if (t != null && t.IsAlive)
        {
            try { t.Join(1500); } catch { }
        }
        try { cts?.Dispose(); } catch { }
        lock (_frameGate)
        {
            try { _latestRaw?.Dispose(); } catch { }
            _latestRaw = null;
        }
    }

    private void ReaderLoop(VideoCapture cap, CancellationToken ct)
    {
        int corruptStreak = 0;
        var raw = new Mat();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                bool ok;
                try { ok = cap.Read(raw); }
                catch (Exception ex) { _readerError = ex.Message; ok = false; }
                if (!ok || raw.Empty())
                {
                    if (!ct.IsCancellationRequested) _readerFailed = true;
                    break;
                }
                if (_warmupFrames > 0)
                {
                    _warmupFrames--;
                    continue;
                }
                if (raw.Width < 160 || raw.Height < 120 || raw.Width > 8192 || raw.Height > 8192) continue;
                bool corrupted = IsFrameCorrupted(raw, !_greyGuardCalibrated);
                if (corrupted)
                {
                    corruptStreak++;
                    // 连续损坏帧（HEVC 缺参考帧时解码器输出灰屏 / 绿色块）：先丢弃等待关键帧恢复；
                    // 连续 3 帧仍未恢复则触发重连（重新拉流获取新的关键帧，快速恢复画面）
                    if (corruptStreak >= 3 && !_greyGuardCalibrated)
                    {
                        _readerNeedsReconnect = true;
                        break;
                    }
                    if (corruptStreak <= 12) continue;
                    corruptStreak = 0; // 连续 12 帧仍判定损坏：视为真实画面放行，避免画面卡死
                }
                else corruptStreak = 0;
                lock (_frameGate)
                {
                    if (_latestRaw == null || _latestRaw.Size() != raw.Size() || _latestRaw.Type() != raw.Type())
                    {
                        try { _latestRaw?.Dispose(); } catch { }
                        _latestRaw = raw.Clone();
                    }
                    else raw.CopyTo(_latestRaw);
                    _rawSeq++;
                    _lastRawAt = DateTime.Now;
                }
                _goodRawFrames++;
            }
        }
        catch (Exception ex)
        {
            _readerError = ex.Message;
            if (!ct.IsCancellationRequested) _readerFailed = true;
        }
        finally
        {
            try { raw.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 判断一帧是否为解码损坏帧：
    /// ① 成片亮绿 / 亮洋红宏块（超过约 12% 像素）；② 大面积中性灰（亮度 112–142 且几乎无彩色）且对比度很低——
    /// H.265/HEVC 缺少参考帧时解码器常输出这种灰屏填充帧。greyGuard 用于极少数“画面本来就是大片灰色”的场景保护。
    /// </summary>
    private static bool IsFrameCorrupted(Mat raw, bool greyGuard)
    {
        try
        {
            using var tiny = new Mat();
            Cv2.Resize(raw, tiny, new Size(64, 36), 0, 0, InterpolationFlags.Area);
            var bytes = new byte[64 * 36 * 3];
            Marshal.Copy(tiny.Data, bytes, 0, bytes.Length);
            int n = bytes.Length / 3;
            int chromaHit = 0, greyHit = 0;
            double sum = 0, sum2 = 0;
            for (int i = 0; i < bytes.Length; i += 3)
            {
                int b = bytes[i], g = bytes[i + 1], r = bytes[i + 2];
                if ((g > 160 && r < g * 0.55 && b < g * 0.55) || (r > 160 && b > 160 && g < 80)) chromaHit++;
                if (greyGuard)
                {
                    int lum = (r + g + b) / 3;
                    sum += lum; sum2 += lum * lum;
                    int maxc = Math.Max(r, Math.Max(g, b)), minc = Math.Min(r, Math.Min(g, b));
                    if (lum >= 112 && lum <= 142 && maxc - minc <= 10) greyHit++;
                }
            }
            if (chromaHit > n * 0.12) return true;
            if (greyGuard)
            {
                double mean = sum / n;
                double std = Math.Sqrt(Math.Max(0, sum2 / n - mean * mean));
                if (greyHit > n * 0.72 && std < 28) return true;
            }
            return false;
        }
        catch { return false; }
    }

    private void ResetAnalyzers()
    {
        _sil?.Reset();
        _motion.Reset();
        _behavior?.Reset();
        _behaviorWorkBoxes = new List<DetectionBox>();
        _primed = false;
        _ring.Clear();
        _lastBoxes = new List<DetectionBox>();
        _lastBoxesAt = DateTime.MinValue;
        _intrusionSince = null;
    }

    /// <summary>把检测区域以外的画面置黑（仅影响分析用工作帧，不影响预览、截图与录像）</summary>
    private void MaskOutsideRegion(Mat work)
    {
        if (!_task.HasRegion) return;
        int w = work.Width, h = work.Height;
        if (w < 8 || h < 8) return;
        int x0 = Math.Clamp((int)Math.Round(_task.RegionX * w), 0, w - 1);
        int y0 = Math.Clamp((int)Math.Round(_task.RegionY * h), 0, h - 1);
        int x1 = Math.Clamp((int)Math.Round((_task.RegionX + _task.RegionW) * w), x0 + 1, w);
        int y1 = Math.Clamp((int)Math.Round((_task.RegionY + _task.RegionH) * h), y0 + 1, h);
        if (y0 > 0) Cv2.Rectangle(work, new Rect(0, 0, w, y0), Scalar.All(0), -1);
        if (y1 < h) Cv2.Rectangle(work, new Rect(0, y1, w, h - y1), Scalar.All(0), -1);
        if (x0 > 0) Cv2.Rectangle(work, new Rect(0, y0, x0, y1 - y0), Scalar.All(0), -1);
        if (x1 < w) Cv2.Rectangle(work, new Rect(x1, y0, w - x1, y1 - y0), Scalar.All(0), -1);
    }

    /// <summary>在保存的截图 / 录像画面上绘制框选的检测区域边框（黄色，便于回放核对）</summary>
    private void DrawRegionOverlay(Mat frame)
    {
        if (!_task.HasRegion) return;
        try
        {
            int w = frame.Width, h = frame.Height;
            if (w < 8 || h < 8) return;
            int x0 = Math.Clamp((int)Math.Round(_task.RegionX * w), 0, w - 1);
            int y0 = Math.Clamp((int)Math.Round(_task.RegionY * h), 0, h - 1);
            int x1 = Math.Clamp((int)Math.Round((_task.RegionX + _task.RegionW) * w), x0 + 1, w);
            int y1 = Math.Clamp((int)Math.Round((_task.RegionY + _task.RegionH) * h), y0 + 1, h);
            int thick = Math.Max(2, (int)Math.Round(Math.Min(w, h) / 360.0));
            Cv2.Rectangle(frame, new Rect(x0, y0, x1 - x0, y1 - y0), new Scalar(0, 220, 255), thick);
        }
        catch { }
    }

    private void MaybeScheduleTimeSync(DateTime now)
    {
        if ((now - _lastTimeSync).TotalSeconds < (_timeSource == "NT" ? 60 : 25)) return;
        if (Interlocked.CompareExchange(ref _timeSyncBusy, 1, 0) != 0) return;
        _lastTimeSync = now;
        string ip = _task.Ip, user = _task.UserName, pass = _task.Password;
        int httpPort = _task.HttpPort;
        _ = Task.Run(async () =>
        {
            try
            {
                var t = await HikvisionClient.QueryDeviceTimeAsync(ip, httpPort, user, pass, 2500).ConfigureAwait(false);
                if (t.HasValue)
                {
                    lock (_gate)
                    {
                        // 设备时间与本机时间差值（NT）
                        long off = (t.Value - DateTime.Now).Ticks;
                        Interlocked.Exchange(ref _timeOffsetTicks, off);
                        _timeSource = "NT";
                    }
                }
                else
                {
                    lock (_gate)
                    {
                        Interlocked.Exchange(ref _timeOffsetTicks, 0L);
                        _timeSource = "LT";
                    }
                }
            }
            catch
            {
                lock (_gate) { Interlocked.Exchange(ref _timeOffsetTicks, 0L); _timeSource = "LT"; }
            }
            finally { Interlocked.Exchange(ref _timeSyncBusy, 0); }
        });
    }

    private DateTime CooldownEnd() { lock (_gate) return _cooldownUntil; }

    private void HandleOffline(DateTime now)
    {
        if (_offlineSince == null) { _offlineSince = now; _offlineAlerted = false; ResetAnalyzers(); }
        SetStatus("连接中 / 无法连接摄像头");
        if (_task.OcclusionCheckEnabled && !_offlineAlerted &&
            (now - _offlineSince.Value).TotalSeconds >= Math.Clamp(_task.OcclusionThresholdSeconds, 3, 3600))
        {
            _offlineAlerted = true;
            int secs = Math.Clamp(_task.OcclusionThresholdSeconds, 3, 3600);
            RaiseAlert("实时检测摄像头离线 / 无法连接", $"已连续 {secs} 秒无法连接摄像头 RTSP 实时流，请检查 IP、端口、账号密码、通道号或网络。", now, _timeSource);
        }
    }

    private void HandleReadFailure(DateTime now)
    {
        CloseCapture();
        if (_offlineSince == null) { _offlineSince = now; _offlineAlerted = false; ResetAnalyzers(); }
        SetStatus("实时流中断，正在重连…");
        if (_task.OcclusionCheckEnabled && !_offlineAlerted &&
            (now - _offlineSince.Value).TotalSeconds >= Math.Clamp(_task.OcclusionThresholdSeconds, 3, 3600))
        {
            _offlineAlerted = true;
            int secs = Math.Clamp(_task.OcclusionThresholdSeconds, 3, 3600);
            RaiseAlert("实时检测视频流中断", $"已连续 {secs} 秒无法读取 RTSP 画面，正在自动重连。", now, _timeSource);
        }
    }

    private void RaiseAlert(string reason, string note, DateTime now, string timeSource)
    {
        var ev = new TriggerEvent
        {
            TaskId = _task.Id,
            TaskName = _task.Name,
            Time = now,
            Reason = reason,
            CaptureMode = "实时检测提醒",
            DetectionMode = "实时检测 · " + _task.DescribeDetection(),
            Behavior = "Alert",
            TimeSource = timeSource,
            Note = note
        };
        _store.AddLiveEvent(ev);
        try { Triggered?.Invoke(_task, ev); } catch { }
    }

    private void EmitPreview(Mat frame, List<DetectionBox> boxes, DateTime now)
    {
        if ((now - _lastPreviewAt).TotalMilliseconds < 280) return;
        _lastPreviewAt = now;
        try
        {
            // 预览帧生成同样复用缓冲（4 槽轮换，约 1.1 秒），避免频繁分配大数组引发 GC 停顿
            double scale = Math.Min(1.0, Math.Min((double)PreviewMaxWidth / frame.Width, (double)PreviewMaxHeight / frame.Height));
            int pw = Math.Max(2, (int)Math.Round(frame.Width * scale));
            int ph = Math.Max(2, (int)Math.Round(frame.Height * scale));
            _previewMat ??= new Mat();
            if (scale < 0.999) Cv2.Resize(frame, _previewMat, new Size(pw, ph), 0, 0, InterpolationFlags.Area);
            else frame.CopyTo(_previewMat);
            int len = pw * ph * 4;
            _previewPool ??= new byte[4][];
            _previewSlot = (_previewSlot + 1) % _previewPool.Length;
            byte[]? slotBuf = _previewPool[_previewSlot];

            byte[] bytes;
            if (slotBuf != null && slotBuf.Length == len) bytes = slotBuf;
            else { bytes = new byte[len]; _previewPool[_previewSlot] = bytes; }
            _previewBgra ??= new Mat();
            Cv2.CvtColor(_previewMat, _previewBgra, ColorConversionCodes.BGR2BGRA);
            Marshal.Copy(_previewBgra.Data, bytes, 0, len);
            var pf = new PreviewFrame
            {
                Bgra = bytes, Width = pw, Height = ph, RegionW = frame.Width, RegionH = frame.Height,
                Boxes = boxes.Select(b => new DetectionBox { X = b.X, Y = b.Y, W = b.W, H = b.H, Score = b.Score, Kind = b.Kind }).ToList()
            };
            lock (_gate) _latestPreview = pf;
            PreviewUpdated?.Invoke(pf);
        }
        catch { }
    }

    private void PushRing(Mat frameWithTimestamp)
    {
        try
        {
            _ringMat ??= new Mat();
            Cv2.Resize(frameWithTimestamp, _ringMat, new Size(_videoW, _videoH), 0, 0, InterpolationFlags.Area);
            int len = _videoW * _videoH * 3;
            byte[] bytes = _ring.Count >= RingCapacity ? _ring.Dequeue() : new byte[len];
            if (bytes.Length != len) bytes = new byte[len];
            Marshal.Copy(_ringMat.Data, bytes, 0, len);
            _ring.Enqueue(bytes);
            while (_ring.Count > RingCapacity) _ring.Dequeue();
        }
        catch { }
    }

    private void HandleCaptureTrigger(string reason, double score, DateTime triggerTime, Mat frameWithTimestamp, string behavior, string timeSource)
    {
        string stamp = triggerTime.ToString("yyyyMMdd_HHmmss_fff");
        string safe = AppPaths.SafeName(_task.Name);
        string shotDir = AppPaths.LiveShotFolder(_task.Name);
        string videoDir = AppPaths.LiveVideoFolder(_task.Name);
        string captureDesc = _task.RecordScreenshots && _task.RecordVideo ? "实时检测截图 + 短视频（时间水印）"
            : _task.RecordScreenshots ? "实时检测截图（时间水印）" : "实时检测短视频（时间水印）";
        var ev = new TriggerEvent
        {
            TaskId = _task.Id,
            TaskName = _task.Name,
            Time = triggerTime,
            Reason = reason,
            Score = Math.Round(score, 3),
            Note = _task.Note,
            Behavior = behavior ?? "",
            TimeSource = timeSource,
            DetectionMode = "实时检测 · " + _task.DescribeDetection(),
            CaptureMode = captureDesc
        };
        try
        {
            if (_task.RecordScreenshots)
            {
                string abs = AppPaths.UniqueFile(shotDir, $"{safe}_{stamp}", ".png");
                Imaging.SavePng(frameWithTimestamp, abs);
                string rel = AppPaths.ToRel(abs);
                ev.Files.Add(rel);
                ev.Thumbnail = rel;
            }
            if (_task.RecordVideo)
            {
                VideoWriter? writer = null;
                try
                {
                    string vabs = AppPaths.UniqueFile(videoDir, $"{safe}_{stamp}", ".mp4");
                    Directory.CreateDirectory(videoDir);
                    writer = new VideoWriter(vabs, FourCC.FromString("mp4v"), VideoFps, new Size(_videoW, _videoH));
                    if (!writer.IsOpened())
                    {
                        writer.Dispose(); writer = null;
                        ev.Note = AppendNote(ev.Note, "无法初始化 MP4 编码器");
                    }
                    else
                    {
                        foreach (var rf in _ring)
                        {
                            using var m = Mat.FromPixelData(_videoH, _videoW, MatType.CV_8UC3, rf, _videoW * 3L);
                            writer.Write(m);
                        }
                        _ring.Clear();
                        if (string.IsNullOrEmpty(ev.Thumbnail))
                        {
                            try
                            {
                                using var small = new Mat();
                                Cv2.Resize(frameWithTimestamp, small, new Size(_videoW, _videoH), 0, 0, InterpolationFlags.Area);
                                string tabs = AppPaths.UniqueFile(shotDir, $"{stamp}_video_thumb", ".jpg");
                                Imaging.SaveJpg(small, tabs, 90);
                                ev.Thumbnail = AppPaths.ToRel(tabs);
                            }
                            catch { }
                        }
                        _recording = true;
                        _writer = writer;
                        _recEvent = ev;
                        _recTask = _task.Clone();
                        _recVideoAbs = vabs;
                        _recTotalFrames = Math.Max(1, (int)Math.Round(Math.Clamp(_task.VideoSeconds, 1, 30) * VideoFps));
                        _recFramesWritten = 0;
                        _recStartedAt = triggerTime;
                        WriteRecordingFrame(frameWithTimestamp);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    try { writer?.Release(); writer?.Dispose(); } catch { }
                    ev.Note = AppendNote(ev.Note, "录像失败：" + ex.Message);
                }
            }
            FinalizeEvent(ev);
        }
        catch (Exception ex)
        {
            ReportError("保存实时检测触发结果失败：" + ex.Message, true);
        }
    }

    private void WriteRecordingFrame(Mat frameWithTimestamp)
    {
        if (!_recording || _writer == null) return;
        try
        {
            _recSmallMat ??= new Mat();
            Cv2.Resize(frameWithTimestamp, _recSmallMat, new Size(_videoW, _videoH), 0, 0, InterpolationFlags.Area);
            _writer.Write(_recSmallMat);
        }
        catch (Exception ex)
        {
            if (_recEvent != null) _recEvent.Note = AppendNote(_recEvent.Note, "录像写入失败：" + ex.Message);
        }
        _recFramesWritten++;
        if (_recFramesWritten >= _recTotalFrames || (DateTime.Now - _recStartedAt).TotalSeconds > Math.Clamp(_task.VideoSeconds, 1, 30) + 4)
            FinishRecording();
    }

    private void FinishRecording()
    {
        if (!_recording) return;
        _recording = false;
        var writer = _writer; _writer = null;
        var ev = _recEvent; _recEvent = null;
        var videoAbs = _recVideoAbs; _recVideoAbs = null;
        _recTask = null;
        try { writer?.Release(); writer?.Dispose(); } catch { }
        if (ev == null) return;
        try
        {
            if (videoAbs != null) SecureFiles.ProtectInPlace(videoAbs);
            if (videoAbs != null && File.Exists(videoAbs) && new FileInfo(videoAbs).Length > 1024)
                ev.Video = AppPaths.ToRel(videoAbs);
            else ev.Note = AppendNote(ev.Note, "视频文件写入失败");
        }
        catch { }
        FinalizeEvent(ev);
    }

    private void FinalizeEvent(TriggerEvent ev)
    {
        ev.Score = Math.Round(ev.Score, 3);
        _store.AddLiveEvent(ev);
        try { Triggered?.Invoke(_task, ev); } catch { }
        lock (_gate) { _cooldownUntil = DateTime.Now.AddSeconds(Math.Clamp(_task.CooldownSeconds, 0, 3600)); }
        _ignoreUntil = DateTime.Now.AddMilliseconds(200);
    }

    private static string AppendNote(string note, string extra) => string.IsNullOrEmpty(note) ? extra : note + "；" + extra;

    private void ReportError(string message, bool show)
    {
        if (show || true) { try { ErrorOccurred?.Invoke($"[{_task.Name}] {message}"); } catch { } }
    }

    private void DisposeRuntime()
    {
        try { if (_recording) FinishRecording(); } catch { }
        try { _writer?.Release(); _writer?.Dispose(); } catch { }
        _writer = null; _recording = false;
        CloseCapture();
        try { _ai?.Dispose(); } catch { } _ai = null;
        try { _sil?.Dispose(); } catch { } _sil = null;
        try { _behavior?.Dispose(); } catch { } _behavior = null;
        _ring.Clear();
        // 释放复用缓冲
        foreach (var m in new[] { _procRaw, _normFrame, _workMat, _smallMat, _ringMat, _recSmallMat, _previewMat, _previewBgra })
        {
            try { m?.Dispose(); } catch { }
        }
        _procRaw = _normFrame = _workMat = _smallMat = _ringMat = _recSmallMat = _previewMat = _previewBgra = null;
        _previewPool = null;
        lock (_frameGate)
        {
            try { _latestRaw?.Dispose(); } catch { }
            _latestRaw = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        try { _loopTask?.Wait(2500); } catch { }
        DisposeRuntime();
    }
}

/// <summary>实时检测管理器：支持多个海康实时检测任务同时运行，且独立于屏幕/摄像头任务（可三者同时运行）。</summary>
public sealed class LiveEngine : IDisposable
{
    private readonly Store _store;
    private readonly string _modelPath;
    private readonly string _anchorsPath;
    private readonly object _gate = new();
    private readonly Dictionary<string, LiveTaskWorker> _workers = new();
    private readonly List<string> _order = new();
    private bool _disposed;
    private readonly Dictionary<string, string> _scheduleMarks = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public event Action? StateChanged;
    public event Action<string, PreviewFrame>? PreviewUpdated;
    public event Action<LiveTask, TriggerEvent>? Triggered;
    public event Action<string>? ErrorOccurred;

    public LiveEngine(Store store, string modelPath, string anchorsPath)
    {
        _store = store;
        _modelPath = modelPath;
        _anchorsPath = anchorsPath;
    }

    public bool IsTaskRunning(string taskId)
    {
        lock (_gate) return _workers.TryGetValue(taskId, out var w) && w.State != EngineState.Stopped;
    }

    public EngineState? StateOf(string taskId)
    {
        lock (_gate)
        {
            if (!_workers.TryGetValue(taskId, out var w)) return null;
            var s = w.State;
            return s == EngineState.Stopped ? null : s;
        }
    }

    public int TriggerCountOf(string taskId) { lock (_gate) return _workers.TryGetValue(taskId, out var w) ? w.TriggerCount : 0; }
    public TimeSpan CooldownOf(string taskId) { lock (_gate) return _workers.TryGetValue(taskId, out var w) ? w.CooldownRemaining : TimeSpan.Zero; }
    public string StatusOf(string taskId) { lock (_gate) return _workers.TryGetValue(taskId, out var w) ? w.StatusMessage : ""; }
    public string TimeSourceOf(string taskId) { lock (_gate) return _workers.TryGetValue(taskId, out var w) ? w.TimeSource : "LT"; }

    public int RunningCount
    {
        get { lock (_gate) return _workers.Values.Count(w => w.State != EngineState.Stopped); }
    }

    public List<LiveTask> RunningTasks
    {
        get
        {
            lock (_gate) return _order.Select(id => _workers.TryGetValue(id, out var w) ? w.CurrentTask : null).Where(t => t != null).Select(t => t!).ToList();
        }
    }

    public PreviewFrame? LatestPreviewOf(string taskId)
    {
        lock (_gate) return _workers.TryGetValue(taskId, out var w) ? w.LatestPreview : null;
    }

    public bool Start(LiveTask task)
    {
        if (_disposed) return false;
        LiveTaskWorker? old = null;
        LiveTaskWorker? worker = null;
        lock (_gate)
        {
            if (_workers.TryGetValue(task.Id, out var ex)) { old = ex; _workers.Remove(task.Id); _order.Remove(task.Id); }
            string id = task.Id;
            worker = new LiveTaskWorker(_store, _modelPath, _anchorsPath, task);
            worker.StateChanged += () => OnWorkerChanged(id);
            worker.PreviewUpdated += f => { try { PreviewUpdated?.Invoke(id, f); } catch { } };
            worker.Triggered += (t, ev) => { try { Triggered?.Invoke(t, ev); } catch { } };
            worker.ErrorOccurred += msg => { try { ErrorOccurred?.Invoke(msg); } catch { } };
            _workers[id] = worker;
            _order.Add(id);
        }
        // 旧实例在后台释放，避免阻塞界面线程（RTSP 读取超时/关闭可能耗时数秒）
        if (old != null) _ = Task.Run(() => { try { old.Dispose(); } catch { } });
        worker!.Start();
        StateChanged?.Invoke();
        return true;
    }

    /// <summary>停止指定任务（非阻塞：取消与释放放到后台线程执行，界面立即返回，避免关闭 RTSP 时卡顿）</summary>
    public void Stop(string taskId)
    {
        LiveTaskWorker? worker;
        lock (_gate)
        {
            _workers.TryGetValue(taskId, out worker);
            _workers.Remove(taskId);
            _order.Remove(taskId);
        }
        if (worker == null) return;
        try { worker.Stop(); } catch { }
        _ = Task.Run(() => { try { worker.Dispose(); } catch { } });
        StateChanged?.Invoke();
    }

    public void StopAll()
    {
        List<LiveTaskWorker> ws;
        lock (_gate)
        {
            if (_workers.Count == 0) return;
            ws = _workers.Values.ToList();
            _workers.Clear();
            _order.Clear();
        }
        foreach (var w in ws) { try { w.Stop(); } catch { } }
        foreach (var w in ws)
        {
            var worker = w;
            _ = Task.Run(() => { try { worker.Dispose(); } catch { } });
        }
        StateChanged?.Invoke();
    }

    public void Pause(string taskId)
    {
        LiveTaskWorker? w; lock (_gate) _workers.TryGetValue(taskId, out w); w?.Pause();
    }

    public void Resume(string taskId)
    {
        LiveTaskWorker? w; lock (_gate) _workers.TryGetValue(taskId, out w); w?.Resume();
    }

    public void PauseAll() { List<LiveTaskWorker> ws; lock (_gate) ws = _workers.Values.ToList(); foreach (var w in ws) { try { w.Pause(); } catch { } } }
    public void ResumeAll() { List<LiveTaskWorker> ws; lock (_gate) ws = _workers.Values.ToList(); foreach (var w in ws) { try { w.Resume(); } catch { } } }

    private void OnWorkerChanged(string id)
    {
        bool exists;
        lock (_gate) exists = _workers.ContainsKey(id);
        if (exists) StateChanged?.Invoke();
    }

    // ---------------- 定时计划（多时段 + 法定节假日运行 / 不运行） ----------------

    public void StartLoop()
    {
        if (_loopTask != null) return;
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => ScheduleLoopAsync(_cts.Token));
    }

    private async Task ScheduleLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { CheckSchedules(DateTime.Now); } catch { }
            try { await Task.Delay(500, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    private static bool SchedInWindow(int nowMin, int targetMin, int windowMinutes)
    {
        if (nowMin >= targetMin && nowMin < targetMin + windowMinutes) return true;
        if (targetMin + windowMinutes > 24 * 60 && nowMin < targetMin + windowMinutes - 24 * 60) return true;
        return false;
    }

    private void CheckSchedules(DateTime now)
    {
        var tasks = _store.SnapshotLiveTasks();
        int nowMin = now.Hour * 60 + now.Minute;
        string dateKey = now.ToString("yyyyMMdd");
        foreach (var t in tasks)
        {
            if (!t.ScheduleEnabled) continue;
            var periods = t.SchedulePeriods ?? new List<CameraSchedulePeriod>();
            for (int i = 0; i < periods.Count; i++)
            {
                var p = periods[i];
                if (p == null) continue;
                if (!CameraSchedulePeriod.TryParseMinutes(p.Start, out int sm) || !CameraSchedulePeriod.TryParseMinutes(p.Stop, out int em)) continue;
                if (SchedInWindow(nowMin, sm, 2) && HolidayService.IsScheduleDayAllowed(p.Days, now.DayOfWeek, now, p.HolidayRun))
                {
                    string key = $"L|{t.Id}|S|{i}", mark = dateKey + "_" + sm;
                    if (!_scheduleMarks.TryGetValue(key, out var last) || last != mark)
                    {
                        _scheduleMarks[key] = mark;
                        if (!IsTaskRunning(t.Id))
                        {
                            var latest = _store.FindLiveTask(t.Id) ?? t;
                            Start(latest);
                        }
                    }
                }
                bool overnight = sm > em;
                var stopDate = overnight ? now.AddDays(-1) : now;
                if (SchedInWindow(nowMin, em, 2) && HolidayService.IsScheduleDayAllowed(p.Days, stopDate.DayOfWeek, stopDate, p.HolidayRun))
                {
                    string key = $"L|{t.Id}|E|{i}", mark = dateKey + "_" + em;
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        try { _loopTask?.Wait(1000); } catch { }
        List<LiveTaskWorker> ws;
        lock (_gate)
        {
            ws = _workers.Values.ToList();
            _workers.Clear();
            _order.Clear();
        }
        foreach (var w in ws) { try { w.Stop(); } catch { } }
        try { Task.Run(() => { foreach (var w in ws) { try { w.Dispose(); } catch { } } }).Wait(3500); } catch { }
    }
}
