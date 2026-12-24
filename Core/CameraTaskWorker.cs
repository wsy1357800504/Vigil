using System.Diagnostics;
using System.Runtime.InteropServices;
using Guanlan.Models;
using Guanlan.Services;
using OpenCvSharp;

namespace Guanlan.Core;

/// <summary>单个摄像头任务的运行实例（工作器）：调用系统摄像头，移动侦测 / AI 人形识别，触发时保存带系统时间水印的截图与短视频。
/// 多个摄像头任务同时运行时，每个任务对应一个独立的 CameraTaskWorker，由 CameraEngine（管理器）统一调度。</summary>
public sealed class CameraTaskWorker : IDisposable
{
    private const int RingCapacity = 8;
    private const double VideoFps = 10.0;
    private const int MaxVideoWidth = 960, MaxVideoHeight = 540;

    private readonly Store _store;
    private readonly string _modelPath;
    private readonly string _anchorsPath;
    private readonly object _gate = new();
    private readonly object _cleanupGate = new();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _disposed;

    private EngineState _state = EngineState.Stopped;
    private CameraTask? _current;
    private int _sessionId;
    private int _triggerCount;
    private DateTime _cooldownUntil = DateTime.MinValue;
    private string _statusMessage = "";

    // 运行时资源（仅引擎循环线程访问）
    private int _runtimeSession = -1;
    private VideoCapture? _cap;
    private CameraTestPattern? _testPattern;
    private int _frameW = 640, _frameH = 480;
    private long _frameNo;
    private int _workW = 640, _workH = 480;
    private double _workScale = 1.0;
    private Mat? _maskAll;
    private int _videoW = 640, _videoH = 360;
    private readonly Queue<byte[]> _ring = new();
    private PersonDetectorAi? _ai;
    private SilhouetteDetector? _sil;
    private readonly MotionAnalyzer _motion = new();
    private bool _analyzersPrimed;
    private List<DetectionBox> _lastBoxes = new();
    private DateTime _lastBoxesAt = DateTime.MinValue;
    private DateTime _lastAiAt = DateTime.MinValue;
    private DateTime _lastPreviewAt = DateTime.MinValue;
    private DateTime _ignoreUntil = DateTime.MinValue;
    private bool _classPaused; // 上课期间不检测：仅预览、不检测
    private BehaviorAnalyzer? _behavior;
    private List<DetectionBox> _behaviorWorkBoxes = new();
    private int _entryHits; // 人员进入识别：连续检出人员的次数

    // 录像状态机
    private bool _recording;
    private VideoWriter? _writer;
    private TriggerEvent? _recEvent;
    private CameraTask? _recTask;
    private string? _recVideoAbs;
    private int _recTotalFrames;
    private int _recFramesWritten;
    private int _recSession;

    // 遮挡 / 离线状态
    private DateTime? _offlineSince;
    private bool _offlineAlerted;
    private DateTime _reopenAfter = DateTime.MinValue;
    private DateTime? _occludedSince;
    private bool _occludedAlerted;
    private CameraSoundMonitor? _soundMonitor;
    private DateTime _pendingSoundAt = DateTime.MinValue;
    private double _pendingSoundLevel;
    private bool _lowLightActive;

    private int _cleanupRunning;
    private string _lastError = "";
    private DateTime _lastErrorAt = DateTime.MinValue;
    private DateTime _lastErrorLogAt = DateTime.MinValue;

    public event Action? StateChanged;
    public event Action<PreviewFrame>? PreviewUpdated;
    public event Action<CameraTask, TriggerEvent>? Triggered;
    public event Action<string>? ErrorOccurred;

    public CameraTaskWorker(Store store, string modelPath, string anchorsPath)
    {
        _store = store;
        _modelPath = modelPath;
        _anchorsPath = anchorsPath;
    }

    public string TaskId { get { lock (_gate) return _current?.Id ?? ""; } }
    public EngineState State { get { lock (_gate) return _state; } }
    public string CurrentTaskId { get { lock (_gate) return _current?.Id ?? ""; } }
    public int TriggerCount { get { lock (_gate) return _triggerCount; } }
    public bool IsRecording { get { lock (_gate) return _recording; } }
    public string StatusMessage { get { lock (_gate) return _statusMessage; } }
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
    public CameraTask? CurrentTask { get { lock (_gate) return _current?.Clone(); } }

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
            catch (Exception ex) { ReportError("摄像头引擎循环异常：" + ex.Message, true); }
            try { await Task.Delay(10, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    // ---------------- 状态控制 ----------------

    public void Start(CameraTask task)
    {
        lock (_gate)
        {
            _sessionId++;
            _current = task.Clone();
            _state = EngineState.Running;
            _triggerCount = 0;
            _cooldownUntil = DateTime.MinValue;
            _statusMessage = "";
        }
        try
        {
            _store.CameraSettingsData.LastTaskId = task.Id;
            _store.SaveCameraSettings();
            _store.Settings.LastMonitorKind = "camera";
            _store.SaveSettings();
        }
        catch { }
        StateChanged?.Invoke();
    }

    public void Stop()
    {
        bool changed = false;
        lock (_gate)
        {
            if (_state == EngineState.Stopped && _current == null) return;
            _state = EngineState.Stopped;
            _current = null;
            _sessionId++;
            _cooldownUntil = DateTime.MinValue;
            _statusMessage = "";
            changed = true;
        }
        if (changed) StateChanged?.Invoke();
    }

    public void Pause()
    {
        bool changed = false;
        lock (_gate)
        {
            if (_state == EngineState.Running) { _state = EngineState.Paused; changed = true; }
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
                _ignoreUntil = DateTime.Now.AddMilliseconds(250);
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

    private bool IsSessionActive(int session)
    {
        lock (_gate) return _sessionId == session && _current != null;
    }

    private bool IsSessionRunning(int session)
    {
        lock (_gate) return _sessionId == session && _current != null && _state == EngineState.Running;
    }

    private DateTime CooldownEnd()
    {
        lock (_gate) return _cooldownUntil;
    }

    // ---------------- 初始化 / 释放 ----------------

    private void InitRuntime(CameraTask task, int session)
    {
        DisposeRuntime();
        _runtimeSession = session;
        _frameNo = 0;
        _maskAll?.Dispose();
        _maskAll = null;
        _offlineSince = null;
        _offlineAlerted = false;
        _occludedSince = null;
        _occludedAlerted = false;
        _lowLightActive = false;
        _classPaused = false;
        _ignoreUntil = DateTime.Now.AddMilliseconds(150);

        int reqW = task.RequestedWidth > 0 ? task.RequestedWidth : 0;
        int reqH = task.RequestedHeight > 0 ? task.RequestedHeight : 0;

        if (task.CameraIndex == CameraDevices.TestIndex)
        {
            _testPattern = new CameraTestPattern();
            _frameW = reqW > 0 ? reqW : 640;
            _frameH = reqH > 0 ? reqH : 480;
        }
        else
        {
            _cap = CameraDevices.TryOpen(task.CameraIndex, reqW, reqH);
            if (_cap != null)
            {
                int w = (int)_cap.Get(VideoCaptureProperties.FrameWidth);
                int h = (int)_cap.Get(VideoCaptureProperties.FrameHeight);
                _frameW = w > 0 ? w : (reqW > 0 ? reqW : 640);
                _frameH = h > 0 ? h : (reqH > 0 ? reqH : 480);
            }
            else
            {
                _frameW = reqW > 0 ? reqW : 640;
                _frameH = reqH > 0 ? reqH : 480;
            }
        }

        _workScale = Math.Min(1.0, Math.Min(640.0 / _frameW, 480.0 / _frameH));
        _workW = Math.Max(2, (int)Math.Round(_frameW * _workScale));
        _workH = Math.Max(2, (int)Math.Round(_frameH * _workScale));
        _maskAll = new Mat(_workH, _workW, MatType.CV_8UC1, new Scalar(255));

        double vs = Math.Min(1.0, Math.Min((double)MaxVideoWidth / _frameW, (double)MaxVideoHeight / _frameH));
        _videoW = Math.Max(2, ((int)Math.Round(_frameW * vs)) & ~1);
        _videoH = Math.Max(2, ((int)Math.Round(_frameH * vs)) & ~1);
        _ring.Clear();
        _analyzersPrimed = false;
        _lastBoxes = new List<DetectionBox>();
        _lastBoxesAt = DateTime.MinValue;
        _lastAiAt = DateTime.MinValue;
        _lastPreviewAt = DateTime.MinValue;
        _sil?.Reset();
        _motion.Reset();
        _behavior?.Reset();
        _behaviorWorkBoxes = new List<DetectionBox>();
        _entryHits = 0;
        lock (_gate) { _pendingSoundAt = DateTime.MinValue; _pendingSoundLevel = 0; }
        if (task.SoundCheckEnabled)
        {
            try
            {
                _soundMonitor = new CameraSoundMonitor { Sensitivity = Math.Clamp(task.SoundSensitivity <= 0 ? 60 : task.SoundSensitivity, 0, 100) };
                _soundMonitor.LoudDetected += OnLoudDetected;
                if (!_soundMonitor.Start())
                {
                    _soundMonitor.Dispose();
                    _soundMonitor = null;
                    ReportError("无法打开麦克风，声音异常检测暂不可用（请检查麦克风设备或系统隐私权限）。", false);
                }
            }
            catch { _soundMonitor = null; }
        }

        if (task.CameraIndex != CameraDevices.TestIndex && _cap == null)
        {
            _offlineSince = DateTime.Now;
            _offlineAlerted = false;
            _reopenAfter = DateTime.Now.AddSeconds(3);
            SetStatus("摄像头离线 / 无法打开");
        }
        else
        {
            SetStatus("");
        }
    }

    private void DisposeRuntime()
    {
        if (_recording) FinishRecording();
        try { _writer?.Release(); _writer?.Dispose(); } catch { }
        _writer = null;
        _recording = false;
        _recEvent = null;
        _recTask = null;
        _recVideoAbs = null;
        CloseCameraQuiet();
        try { if (_soundMonitor != null) { _soundMonitor.LoudDetected -= OnLoudDetected; _soundMonitor.Dispose(); } } catch { }
        _soundMonitor = null;
        lock (_gate) { _pendingSoundAt = DateTime.MinValue; _pendingSoundLevel = 0; }
        try { _testPattern?.Dispose(); } catch { }
        _testPattern = null;
        _ai?.Dispose(); _ai = null;
        _sil?.Dispose(); _sil = null;
        _behavior?.Dispose(); _behavior = null;
        _behaviorWorkBoxes = new List<DetectionBox>();
        _entryHits = 0;
        _maskAll?.Dispose(); _maskAll = null;
        _motion.Reset();
        _ring.Clear();
        _analyzersPrimed = false;
        _lastCondReset();
        _runtimeSession = -1;
    }

    private void _lastCondReset()
    {
        _lastBoxes = new List<DetectionBox>();
        _lastBoxesAt = DateTime.MinValue;
        _lastAiAt = DateTime.MinValue;
        _lastPreviewAt = DateTime.MinValue;
    }

    private void CloseCameraQuiet()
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
        _entryHits = 0;
        _analyzersPrimed = false;
        _ring.Clear();
        _lastBoxes = new List<DetectionBox>();
        _lastBoxesAt = DateTime.MinValue;
        _lastAiAt = DateTime.MinValue;
    }

    private void SetStatus(string? message)
    {
        lock (_gate) _statusMessage = message ?? "";
    }

    // ---------------- 引擎心跳 ----------------

    private async Task TickAsync(CancellationToken ct)
    {
        var now = DateTime.Now;

        EngineState state;
        CameraTask? task;
        int session;
        lock (_gate)
        {
            state = _state;
            task = _current?.Clone();
            session = _sessionId;
        }

        if (task == null || state == EngineState.Stopped)
        {
            if (_runtimeSession != -1)
            {
                DisposeRuntime();
                _offlineSince = null;
                _offlineAlerted = false;
                SetStatus("");
            }
            await Task.Delay(80, ct).ConfigureAwait(false);
            return;
        }

        if (_ignoreUntil > now)
        {
            await Task.Delay(15, ct).ConfigureAwait(false);
            return;
        }

        if (_runtimeSession != session)
        {
            if (_recording) FinishRecording();
            InitRuntime(task, session);
        }

        // 暂停：只保持预览，不检测、不触发（正在录像时先结束并保存当前片段）
        if (state == EngineState.Paused)
        {
            if (_recording) FinishRecording();
            if (TryReadFrame(task, out var pframe, out _))
            {
                using (pframe)
                {
                    if (task.LowLightMode == LowLightMode.On || (task.LowLightMode == LowLightMode.Auto && LowLightEnhancer.MeanLuma(pframe) < 80))
                        LowLightEnhancer.Apply(pframe, task.LowLightStrength);
                    CameraOverlay.DrawTimestamp(pframe, now);
                    EmitPreview(pframe, new List<DetectionBox>(), now);
                }
            }
            await Task.Delay(40, ct).ConfigureAwait(false);
            return;
        }

        // 上课期间不检测：当前正在上课（ClassIsland 课表）时仅保持预览、不检测不触发（含遮挡/离线/声音提醒），下课后自动恢复
        if (ClassIslandService.ShouldPauseDetection())
        {
            if (_recording) FinishRecording();
            if (!_classPaused)
            {
                _classPaused = true;
                ResetAnalyzers();
                lock (_gate) { _pendingSoundAt = DateTime.MinValue; _pendingSoundLevel = 0; }
            }
            if (TryReadFrame(task, out var classFrame, out _))
            {
                using (classFrame)
                {
                    if (task.LowLightMode == LowLightMode.On || (task.LowLightMode == LowLightMode.Auto && LowLightEnhancer.MeanLuma(classFrame) < 80))
                        LowLightEnhancer.Apply(classFrame, task.LowLightStrength);
                    CameraOverlay.DrawTimestamp(classFrame, now);
                    EmitPreview(classFrame, new List<DetectionBox>(), now);
                }
            }
            await Task.Delay(50, ct).ConfigureAwait(false);
            return;
        }
        if (_classPaused)
        {
            _classPaused = false;
            ResetAnalyzers();
            _ignoreUntil = now.AddMilliseconds(220);
        }

        // 摄像头不可用（打开失败 / 断线）：离线提醒 + 定时尝试重连
        if (_cap == null && _testPattern == null)
        {
            HandleOffline(task, session, now);
            await Task.Delay(180, ct).ConfigureAwait(false);
            return;
        }

        if (!TryReadFrame(task, out var frame, out _))
        {
            HandleReadFailure(task, session, now);
            await Task.Delay(160, ct).ConfigureAwait(false);
            return;
        }

        using (frame)
        {
            // 摄像头恢复在线
            if (_offlineSince != null)
            {
                _offlineSince = null;
                _offlineAlerted = false;
                SetStatus("");
                ResetAnalyzers();
                _ignoreUntil = now.AddMilliseconds(220);
            }

            bool rawOccluded = false;
            if (task.OcclusionCheckEnabled)
            {
                using var rawWork = MakeWork(frame);
                rawOccluded = IsOccluded(rawWork);
            }
            // 画面遮挡 / 变黑检测（在低照度增强之前用原始画面判断，避免把纯黑画面“增强”成有噪点画面）
            if (rawOccluded)
            {
                _occludedSince ??= now;
                _analyzersPrimed = false;
                _sil?.Reset();
                _motion.Reset();
                _ring.Clear();
                _lastBoxes = new List<DetectionBox>();
                CameraOverlay.DrawTimestamp(frame, now);
                EmitPreview(frame, new List<DetectionBox>(), now);
                if (_recording) WriteRecordingFrame(frame);
                if (!_occludedAlerted && (now - _occludedSince.Value).TotalSeconds >= Math.Clamp(task.OcclusionThresholdSeconds, 3, 3600))
                {
                    _occludedAlerted = true;
                    int secs = Math.Clamp(task.OcclusionThresholdSeconds, 3, 3600);
                    RaiseAlert(task, "摄像头画面被遮挡 / 无法观看", $"摄像头画面已连续 {secs} 秒过暗或几乎无变化，可能镜头被遮挡、关闭或视频中断。", now);
                    SetStatus("画面可能被遮挡");
                }
                return;
            }
            _occludedSince = null;
            _occludedAlerted = false;

            // 低照度增强（软件夜视增强）：关闭 / 自动（带迟滞，避免在阈值附近反复开关）/ 始终开启
            if (task.LowLightMode == LowLightMode.On)
            {
                LowLightEnhancer.Apply(frame, task.LowLightStrength);
                _lowLightActive = true;
            }
            else if (task.LowLightMode == LowLightMode.Auto)
            {
                double rawLuma = LowLightEnhancer.MeanLuma(frame);
                if (!_lowLightActive && rawLuma < 72.0) _lowLightActive = true;
                else if (_lowLightActive && rawLuma > 95.0) _lowLightActive = false;
                if (_lowLightActive) LowLightEnhancer.Apply(frame, task.LowLightStrength);
            }
            else
            {
                _lowLightActive = false;
            }

            using var work = MakeWork(frame);
            bool hasPrev = _analyzersPrimed;
            int sens = Math.Clamp(task.Sensitivity, 0, 100);
            MotionStats stats;
            try { stats = _motion.Analyze(work, _maskAll!, task.IgnoreLightChanges, hasPrev); }
            catch { stats = new MotionStats(); }
            bool lightSuppressed = task.IgnoreLightChanges && stats.IsLightChange;
            bool cooldown = now < CooldownEnd();

            string? triggerReason = null;
            double triggerScore = 0;
            string triggerBehavior = "";
            try
            {
                if (task.BehaviorEnabled)
                {
                    bool entryMode = BehaviorModes.IsIntrusion(task.BehaviorMode);
                    // 行为 / 进入识别：始终使用离线 AI 人物框（移动侦测模式下也会运行人物识别）
                    bool run = !hasPrev || stats.IsMotion || (now - _lastAiAt).TotalMilliseconds > (entryMode ? 500 : 260) || _behaviorWorkBoxes.Count == 0;
                    if (run)
                    {
                        _ai ??= new PersonDetectorAi(_modelPath, _anchorsPath);
                        float threshold = PersonDetectorAi.ScoreThresholdFor(Math.Clamp(task.BehaviorSensitivity, 0, 100));
                        _behaviorWorkBoxes = _ai.Detect(work, threshold);
                        _lastAiAt = now;
                        var boxes = MapBoxes(_behaviorWorkBoxes, work, frame.Width, frame.Height);
                        _lastBoxes = boxes;
                        _lastBoxesAt = now;
                    }
                    if (entryMode)
                    {
                        // 人员进入识别：只要画面中出现人员（连续 2 次检出）即触发，不判定具体动作
                        if (_lastBoxes.Count > 0) _entryHits++; else _entryHits = 0;
                        if (!cooldown && !_recording && _entryHits >= 2)
                        {
                            triggerReason = "摄像头检测到人员进入";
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
                        if (!cooldown && !_recording && hits.Count > 0)
                        {
                            var hit = hits.OrderByDescending(h => h.Score).First();
                            triggerReason = hit.Reason;
                            triggerScore = hit.Score;
                            triggerBehavior = hit.Key;
                        }
                    }
                }
                else if (task.DetectionMode == CameraDetectionMode.AiPerson)
                {
                    bool run = !hasPrev || stats.IsMotion || (now - _lastAiAt).TotalMilliseconds > 900;
                    if (run)
                    {
                        _ai ??= new PersonDetectorAi(_modelPath, _anchorsPath);
                        float threshold = PersonDetectorAi.ScoreThresholdFor(sens);
                        var raw = _ai.Detect(work, threshold);
                        var boxes = MapBoxes(raw, work, frame.Width, frame.Height);
                        _lastBoxes = boxes;
                        _lastBoxesAt = now;
                        _lastAiAt = now;
                        if (!cooldown && !_recording && boxes.Count > 0)
                        {
                            triggerReason = "摄像头检测到人员";
                            triggerScore = boxes.Max(b => b.Score);
                        }
                    }
                }
                else
                {
                    _sil ??= new SilhouetteDetector();
                    var raw = _sil.Detect(work, _maskAll!, sens, false, out _);
                    var boxes = MapBoxes(raw, work, frame.Width, frame.Height);
                    _lastBoxes = boxes;
                    _lastBoxesAt = now;
                    if (!cooldown && !_recording && !lightSuppressed && boxes.Count > 0)
                    {
                        triggerReason = "摄像头检测到画面变化";
                        triggerScore = boxes.Max(b => b.Score);
                    }
                }
            }
            catch (Exception ex)
            {
                ReportError("摄像头检测失败：" + ex.Message, false);
            }
            _analyzersPrimed = true;

            // 声音异常检测：麦克风音量突增时也触发（不录音、不保存音频）
            if (task.SoundCheckEnabled && !_recording && !cooldown)
            {
                bool loud = false;
                double level = 0;
                lock (_gate)
                {
                    if (_pendingSoundAt != DateTime.MinValue && (DateTime.Now - _pendingSoundAt).TotalSeconds <= 1.2)
                    {
                        loud = true;
                        level = _pendingSoundLevel;
                    }
                    _pendingSoundAt = DateTime.MinValue;
                    _pendingSoundLevel = 0;
                }
                if (loud && triggerReason == null)
                {
                    triggerReason = "摄像头检测到声音异常（环境音量突增）";
                    triggerScore = Math.Clamp(level * 8.0, 0.15, 1.0);
                }
            }
            else
            {
                lock (_gate) { _pendingSoundAt = DateTime.MinValue; _pendingSoundLevel = 0; }
            }

            // 在画面上叠加当前系统时间（截图/视频/预览统一使用）
            CameraOverlay.DrawTimestamp(frame, now);

            if (task.RecordVideo && !_recording) PushRing(frame);
            var stale = now - _lastBoxesAt > TimeSpan.FromMilliseconds(1000);
            EmitPreview(frame, stale ? new List<DetectionBox>() : _lastBoxes, now);

            if (_recording)
            {
                WriteRecordingFrame(frame);
                return;
            }

            if (triggerReason != null && IsSessionActive(session))
            {
                var trigNow = DateTime.Now;
                lock (_gate)
                {
                    _triggerCount++;
                    _cooldownUntil = trigNow.AddSeconds(Math.Clamp(task.CooldownSeconds, 0, 3600));
                }
                HandleCaptureTrigger(task, session, triggerReason, triggerScore, trigNow, frame, triggerBehavior);
            }
        }
        await Task.Delay(1, ct).ConfigureAwait(false);
    }

    // ---------------- 取帧 / 预览 / 检测辅助 ----------------

    private bool TryReadFrame(CameraTask task, out Mat frame, out string error)
    {
        error = "";
        frame = new Mat();
        try
        {
            if (_testPattern != null)
            {
                _testPattern.Render(frame, _frameNo++, _frameW, _frameH);
            }
            else
            {
                if (_cap == null) { error = "摄像头未打开"; frame.Dispose(); return false; }
                bool ok = _cap.Read(frame);
                if (!ok || frame.Empty()) { error = "读取画面失败"; frame.Dispose(); return false; }
            }
            if (task.MirrorHorizontal)
            {
                Cv2.Flip(frame, frame, FlipMode.Y);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            frame.Dispose();
            return false;
        }
    }

    private Mat MakeWork(Mat frame)
    {
        if (_workScale >= 0.999 && frame.Width == _workW && frame.Height == _workH) return frame.Clone();
        var work = new Mat();
        Cv2.Resize(frame, work, new Size(_workW, _workH), 0, 0, InterpolationFlags.Area);
        return work;
    }

    private List<DetectionBox> MapBoxes(List<DetectionBox> raw, Mat work, int frameW, int frameH)
    {
        var list = new List<DetectionBox>();
        double sx = frameW / (double)work.Width, sy = frameH / (double)work.Height;
        foreach (var b in raw)
        {
            double x = Math.Clamp(b.X * sx, 0, frameW), y = Math.Clamp(b.Y * sy, 0, frameH);
            double w = Math.Min(b.W * sx, frameW - x), h = Math.Min(b.H * sy, frameH - y);
            if (w < 6 || h < 6) continue;
            list.Add(new DetectionBox { X = x, Y = y, W = w, H = h, Score = b.Score, Kind = b.Kind });
        }
        return list;
    }

    private void EmitPreview(Mat frame, List<DetectionBox> boxes, DateTime now)
    {
        if ((now - _lastPreviewAt).TotalMilliseconds < 110) return;
        _lastPreviewAt = now;
        try
        {
            var bytes = Imaging.BgrToBgraBytes(frame, 360, 240, out int pw, out int ph);
            var pf = new PreviewFrame
            {
                Bgra = bytes, Width = pw, Height = ph,
                RegionW = frame.Width, RegionH = frame.Height,
                Boxes = boxes.Select(b => new DetectionBox { X = b.X, Y = b.Y, W = b.W, H = b.H, Score = b.Score, Kind = b.Kind }).ToList()
            };
            PreviewUpdated?.Invoke(pf);
        }
        catch { }
    }

    private void PushRing(Mat frameWithTimestamp)
    {
        if (_videoW <= 1 || _videoH <= 1) return;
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

    private static bool IsOccluded(Mat work)
    {
        try
        {
            using var gray = new Mat();
            Cv2.CvtColor(work, gray, ColorConversionCodes.BGR2GRAY);
            using var small = new Mat();
            Cv2.Resize(gray, small, new Size(64, 36), 0, 0, InterpolationFlags.Area);
            Cv2.MeanStdDev(small, out var mean, out var std);
            return mean.Val0 < 10.0 || std.Val0 < 4.0;
        }
        catch { return false; }
    }

    // ---------------- 遮挡 / 离线提醒 ----------------

    private void OnLoudDetected(double rms)
    {
        lock (_gate)
        {
            _pendingSoundAt = DateTime.Now;
            if (rms > _pendingSoundLevel) _pendingSoundLevel = rms;
        }
    }

    private void HandleOffline(CameraTask task, int session, DateTime now)
    {
        if (_offlineSince == null)
        {
            _offlineSince = now;
            _offlineAlerted = false;
            ResetAnalyzers();
        }
        SetStatus("摄像头离线 / 无法打开");
        if (task.OcclusionCheckEnabled && !_offlineAlerted &&
            (now - _offlineSince.Value).TotalSeconds >= Math.Clamp(task.OcclusionThresholdSeconds, 3, 3600))
        {
            _offlineAlerted = true;
            int secs = Math.Clamp(task.OcclusionThresholdSeconds, 3, 3600);
            RaiseAlert(task, "摄像头离线 / 无法读取画面", $"摄像头已连续 {secs} 秒无法打开或读取画面，请检查连接、是否被其他程序占用或设备是否被禁用。", now);
        }
        if (now >= _reopenAfter)
        {
            _reopenAfter = now.AddSeconds(3);
            if (task.CameraIndex != CameraDevices.TestIndex)
            {
                var cap = CameraDevices.TryOpen(task.CameraIndex, task.RequestedWidth, task.RequestedHeight);
                if (cap != null)
                {
                    _cap = cap;
                    int w = (int)cap.Get(VideoCaptureProperties.FrameWidth);
                    int h = (int)cap.Get(VideoCaptureProperties.FrameHeight);
                    _frameW = w > 0 ? w : (task.RequestedWidth > 0 ? task.RequestedWidth : 640);
                    _frameH = h > 0 ? h : (task.RequestedHeight > 0 ? task.RequestedHeight : 480);
                    _workScale = Math.Min(1.0, Math.Min(640.0 / _frameW, 480.0 / _frameH));
                    _workW = Math.Max(2, (int)Math.Round(_frameW * _workScale));
                    _workH = Math.Max(2, (int)Math.Round(_frameH * _workScale));
                    _maskAll?.Dispose();
                    _maskAll = new Mat(_workH, _workW, MatType.CV_8UC1, new Scalar(255));
                    double vs = Math.Min(1.0, Math.Min((double)MaxVideoWidth / _frameW, (double)MaxVideoHeight / _frameH));
                    _videoW = Math.Max(2, ((int)Math.Round(_frameW * vs)) & ~1);
                    _videoH = Math.Max(2, ((int)Math.Round(_frameH * vs)) & ~1);
                    _ring.Clear();
                    _ignoreUntil = now.AddMilliseconds(250);
                    ReportError("摄像头已重新连接。", false);
                }
            }
        }
    }

    private void HandleReadFailure(CameraTask task, int session, DateTime now)
    {
        CloseCameraQuiet();
        if (_offlineSince == null)
        {
            _offlineSince = now;
            _offlineAlerted = false;
            ResetAnalyzers();
            _reopenAfter = now.AddSeconds(3);
        }
        SetStatus("摄像头离线 / 无法读取画面");
        if (task.OcclusionCheckEnabled && !_offlineAlerted &&
            (now - _offlineSince.Value).TotalSeconds >= Math.Clamp(task.OcclusionThresholdSeconds, 3, 3600))
        {
            _offlineAlerted = true;
            int secs = Math.Clamp(task.OcclusionThresholdSeconds, 3, 3600);
            RaiseAlert(task, "摄像头离线 / 无法读取画面", $"摄像头已连续 {secs} 秒无法打开或读取画面，请检查连接、是否被其他程序占用或设备是否被禁用。", now);
        }
    }

    private void RaiseAlert(CameraTask task, string reason, string note, DateTime now)
    {
        var ev = new TriggerEvent
        {
            TaskId = task.Id,
            TaskName = task.Name,
            Time = now,
            Reason = reason,
            CaptureMode = "摄像头监测提醒",
            DetectionMode = task.DetectionMode == CameraDetectionMode.AiPerson ? "摄像头 · AI 人形识别" : "摄像头 · 移动侦测",
            Note = note
        };
        _store.AddCameraEvent(ev);
        try { Triggered?.Invoke(task, ev); } catch { }
    }

    // ---------------- 触发 / 录像 ----------------

    private void HandleCaptureTrigger(CameraTask task, int session, string reason, double score, DateTime triggerTime, Mat frameWithTimestamp, string behavior = "")
    {
        string stamp = triggerTime.ToString("yyyyMMdd_HHmmss_fff");
        string safe = AppPaths.SafeName(task.Name);
        string shotDir = AppPaths.CameraShotFolder(task.Name);
        string videoDir = AppPaths.CameraVideoFolder(task.Name);
        string captureDesc = task.RecordScreenshots && task.RecordVideo ? "摄像头截图 + 短视频（系统时间水印）"
            : task.RecordScreenshots ? "摄像头截图（系统时间水印）" : "摄像头短视频（系统时间水印）";
        var ev = new TriggerEvent
        {
            TaskId = task.Id,
            TaskName = task.Name,
            Time = triggerTime,
            Reason = reason,
            Score = Math.Round(score, 3),
            Note = task.Note,
            Behavior = behavior ?? "",
            DetectionMode = (task.BehaviorEnabled ? (BehaviorModes.IsIntrusion(task.BehaviorMode) ? "摄像头 · 人员进入识别" : "摄像头 · 智能动作识别") : task.DetectionMode == CameraDetectionMode.AiPerson ? "摄像头 · AI 人形识别" : "摄像头 · 移动侦测") + (task.SoundCheckEnabled ? " + 声音异常" : ""),
            CaptureMode = captureDesc
        };

        try
        {
            if (task.RecordScreenshots)
            {
                string abs = AppPaths.UniqueFile(shotDir, $"{safe}_{stamp}", ".png");
                Imaging.SavePng(frameWithTimestamp, abs);
                string rel = AppPaths.ToRel(abs);
                ev.Files.Add(rel);
                ev.Thumbnail = rel;
            }

            if (task.RecordVideo)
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
                        // 预录帧（最近约 1 秒，自带各自时刻的系统时间水印）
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
                        _recTask = task;
                        _recVideoAbs = vabs;
                        _recTotalFrames = Math.Max(1, (int)Math.Round(Math.Clamp(task.VideoSeconds, 1, 30) * VideoFps));
                        _recFramesWritten = 0;
                        _recSession = session;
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

            FinalizeEvent(task, ev);
        }
        catch (Exception ex)
        {
            ReportError("保存摄像头触发结果失败：" + ex.Message, true);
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
        if (_recFramesWritten >= _recTotalFrames) FinishRecording();
    }

    private void FinishRecording()
    {
        if (!_recording) return;
        _recording = false;
        var writer = _writer;
        _writer = null;
        var ev = _recEvent;
        _recEvent = null;
        var task = _recTask;
        _recTask = null;
        var videoAbs = _recVideoAbs;
        _recVideoAbs = null;
        try { writer?.Release(); writer?.Dispose(); } catch { }
        if (ev == null || task == null) return;
        try
        {
            if (videoAbs != null) SecureFiles.ProtectInPlace(videoAbs);
            if (videoAbs != null && File.Exists(videoAbs) && new FileInfo(videoAbs).Length > 1024)
                ev.Video = AppPaths.ToRel(videoAbs);
            else
                ev.Note = AppendNote(ev.Note, "视频文件写入失败");
        }
        catch { }
        FinalizeEvent(task, ev);
    }

    private void FinalizeEvent(CameraTask task, TriggerEvent ev)
    {
        lock (_gate)
        {
            _cooldownUntil = DateTime.Now.AddSeconds(Math.Clamp(task.CooldownSeconds, 0, 3600));
        }
        ev.Score = Math.Round(ev.Score, 3);
        _store.AddCameraEvent(ev);
        try { Triggered?.Invoke(task, ev); } catch { }
        KickCleanup();
        _ignoreUntil = DateTime.Now.AddMilliseconds(250);
    }

    private static string AppendNote(string note, string extra) => string.IsNullOrEmpty(note) ? extra : note + "；" + extra;

    // ---------------- 清理 / 错误 ----------------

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
        try { _loopTask?.Wait(2000); } catch { }
        try { DisposeRuntime(); } catch { }
        _motion.Dispose();
    }
}
