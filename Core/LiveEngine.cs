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
            _offlineSince = null;
            _offlineAlerted = false;
            SetStatus("");
            ResetAnalyzers();
            _ignoreUntil = DateTime.Now.AddMilliseconds(200);
        }

        if (now < _ignoreUntil)
        {
            await Task.Delay(15, ct).ConfigureAwait(false);
            return;
        }

        using var raw = new Mat();
        bool ok;
        var activeCap = _cap;
        try { ok = activeCap != null && activeCap.Read(raw); } catch { ok = false; }
        if (!ok || raw.Empty())
        {
            HandleReadFailure(DateTime.Now);
            await Task.Delay(700, ct).ConfigureAwait(false);
            return;
        }

        using var frame = NormalizeFrame(raw);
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

        // 画面遮挡检测（原始画面平均亮度过低或几乎无变化）
        bool occluded = false;
        if (_task.OcclusionCheckEnabled)
        {
            try
            {
                using var small = new Mat();
                Cv2.Resize(frame, small, new Size(64, 36), 0, 0, InterpolationFlags.Area);
                Cv2.MeanStdDev(small, out var mean, out var std);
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
            if (_recording) WriteRecordingFrame(frame);
            EmitPreview(frame, new List<DetectionBox>(), localNow);
            await Task.Delay(60, ct).ConfigureAwait(false);
            return;
        }
        _occludedSince = null;
        _occludedAlerted = false;

        using var work = new Mat();
        if (frame.Width > WorkMaxWidth || frame.Height > WorkMaxHeight)
            Cv2.Resize(frame, work, new Size(_workW, _workH), 0, 0, InterpolationFlags.Area);
        else
            frame.CopyTo(work);

        bool cooldown = localNow < CooldownEnd();
        string? triggerReason = null;
        double triggerScore = 0;
        string triggerBehavior = "";

        try
        {
            bool behaviorOn = _task.BehaviorEnabled;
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
            if (behaviorOn)
            {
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
            else if (_task.DetectPerson && !cooldown && !_recording && _behaviorWorkBoxes.Count > 0)
            {
                triggerReason = "实时检测发现人员";
                triggerScore = _behaviorWorkBoxes.Max(b => b.Score);
            }
        }
        catch (Exception ex)
        {
            ReportError("实时检测失败：" + ex.Message, false);
        }
        _primed = true;

        if (_task.RecordVideo && !_recording) PushRing(frame);
        var stale = localNow - _lastBoxesAt > TimeSpan.FromMilliseconds(1200);
        EmitPreview(frame, stale ? new List<DetectionBox>() : _lastBoxes, localNow);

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

    private Mat NormalizeFrame(Mat raw)
    {
        if (raw.Width <= MaxFrameWidth && raw.Height <= 800) return raw.Clone();
        int w = MaxFrameWidth;
        int h = Math.Max(2, (int)Math.Round(raw.Height * (double)w / raw.Width) & ~1);
        var res = new Mat();
        Cv2.Resize(raw, res, new Size(w, h), 0, 0, InterpolationFlags.Area);
        return res;
    }

    private bool OpenCapture()
    {
        try
        {
            CloseCapture();
            Environment.SetEnvironmentVariable("OPENCV_FFMPEG_CAPTURE_OPTIONS", _task.UseTcp
                ? "rtsp_transport;tcp|stimeout;5000000"
                : "rtsp_transport;udp|stimeout;5000000");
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
        try { _cap?.Release(); _cap?.Dispose(); } catch { }
        _cap = null;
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
            var bytes = Imaging.BgrToBgraBytes(frame, 360, 240, out int pw, out int ph);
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
            using var resized = new Mat();
            Cv2.Resize(frameWithTimestamp, resized, new Size(_videoW, _videoH), 0, 0, InterpolationFlags.Area);
            var bytes = new byte[_videoW * _videoH * 3];
            Marshal.Copy(resized.Data, bytes, 0, bytes.Length);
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
            using var small = new Mat();
            Cv2.Resize(frameWithTimestamp, small, new Size(_videoW, _videoH), 0, 0, InterpolationFlags.Area);
            _writer.Write(small);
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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
