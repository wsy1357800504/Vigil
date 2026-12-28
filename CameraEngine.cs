using Guanlan.Models;
using Guanlan.Services;

namespace Guanlan.Core;

/// <summary>
/// 摄像头监控管理器：支持多个摄像头任务同时运行（每个运行中的任务对应一个独立的 CameraTaskWorker）。
/// • 同一物理摄像头（CameraIndex ≥ 0）同一时间只能被一个任务使用；「测试画面」（-1）可同时被多个任务使用。
/// • 摄像头分区与屏幕监控仍互斥：开始摄像头任务/摄像头定时启动前会停止屏幕监控；开始屏幕监控会停止全部摄像头任务。
/// • 定时计划支持单个任务设置多个时间段（每个时段单独的开始/停止时间与生效星期，支持跨夜）。
/// </summary>
public sealed class CameraEngine : IDisposable
{
    private readonly Store _store;
    private readonly string _modelPath;
    private readonly string _anchorsPath;
    private readonly object _gate = new();
    private readonly Dictionary<string, CameraTaskWorker> _workers = new();
    /// <summary>启动顺序：最近启动的任务排在最后，作为「主任务」（悬浮窗/托盘/页脚显示其预览与状态）</summary>
    private readonly List<string> _order = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _disposed;

    private readonly Dictionary<string, string> _scheduleMarks = new();
    private DateTime _lastCleanupCheck = DateTime.MinValue;
    private int _cleanupRunning;

    public event Action? StateChanged;
    /// <summary>主任务（最近启动且仍在运行的任务）的预览帧</summary>
    public event Action<PreviewFrame>? PreviewUpdated;
    public event Action<CameraTask, TriggerEvent>? Triggered;
    public event Action<string>? ErrorOccurred;

    /// <summary>定时自动开始摄像头任务前回调（由 App 注入：用于停止屏幕监控任务）</summary>
    public Action? BeforeScheduleStart { get; set; }

    public CameraEngine(Store store, string modelPath, string anchorsPath)
    {
        _store = store;
        _modelPath = modelPath;
        _anchorsPath = anchorsPath;
    }

    // ---------------- 查询（按任务） ----------------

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

    public int TriggerCountOf(string taskId)
    {
        lock (_gate) return _workers.TryGetValue(taskId, out var w) ? w.TriggerCount : 0;
    }

    public TimeSpan CooldownOf(string taskId)
    {
        lock (_gate) return _workers.TryGetValue(taskId, out var w) ? w.CooldownRemaining : TimeSpan.Zero;
    }

    public string StatusOf(string taskId)
    {
        lock (_gate) return _workers.TryGetValue(taskId, out var w) ? w.StatusMessage : "";
    }

    public int RunningCount
    {
        get { lock (_gate) return _workers.Values.Count(w => w.State != EngineState.Stopped); }
    }

    public List<CameraTask> RunningTasks
    {
        get
        {
            lock (_gate)
            {
                var list = new List<CameraTask>();
                foreach (var id in _order)
                {
                    if (_workers.TryGetValue(id, out var w) && w.State != EngineState.Stopped)
                    {
                        var t = w.CurrentTask;
                        if (t != null) list.Add(t);
                    }
                }
                return list;
            }
        }
    }

    private CameraTaskWorker? PrimaryLocked()
    {
        for (int i = _order.Count - 1; i >= 0; i--)
        {
            if (_workers.TryGetValue(_order[i], out var w) && w.State != EngineState.Stopped) return w;
        }
        return null;
    }

    /// <summary>把指定运行中的摄像头任务设为主任务（监控窗/悬浮窗显示其预览与状态），不重启任务</summary>
    public void PromoteToPrimary(string taskId)
    {
        bool changed = false;
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(taskId) && _workers.TryGetValue(taskId, out var w) && w.State != EngineState.Stopped
                && _order.Count > 0 && _order[^1] != taskId)
            {
                _order.Remove(taskId);
                _order.Add(taskId);
                changed = true;
            }
        }
        if (changed) StateChanged?.Invoke();
    }

    // ---------------- 兼容单引擎语义的聚合属性（主任务） ----------------

    /// <summary>聚合状态：只要有任务在运行即为 Running；否则有暂停任务即为 Paused；否则为 Stopped</summary>
    public EngineState State
    {
        get
        {
            lock (_gate)
            {
                bool anyPaused = false;
                foreach (var w in _workers.Values)
                {
                    var s = w.State;
                    if (s == EngineState.Running) return EngineState.Running;
                    if (s == EngineState.Paused) anyPaused = true;
                }
                return anyPaused ? EngineState.Paused : EngineState.Stopped;
            }
        }
    }

    public string CurrentTaskId
    {
        get { lock (_gate) return PrimaryLocked()?.TaskId ?? ""; }
    }

    public CameraTask? CurrentTask
    {
        get { lock (_gate) return PrimaryLocked()?.CurrentTask; }
    }

    public int TriggerCount
    {
        get { lock (_gate) return PrimaryLocked()?.TriggerCount ?? 0; }
    }

    public bool IsRecording
    {
        get { lock (_gate) return _workers.Values.Any(w => w.IsRecording); }
    }

    public string StatusMessage
    {
        get { lock (_gate) return PrimaryLocked()?.StatusMessage ?? ""; }
    }

    public TimeSpan CooldownRemaining
    {
        get { lock (_gate) return PrimaryLocked()?.CooldownRemaining ?? TimeSpan.Zero; }
    }

    // ---------------- 启动 / 停止（按任务） ----------------

    /// <summary>检查该任务能否启动：同一物理摄像头（CameraIndex ≥ 0）同时只能被一个任务使用；测试画面可多个任务同时使用。</summary>
    public bool CanStart(CameraTask task, out string reason)
    {
        reason = "";
        lock (_gate)
        {
            if (task.CameraIndex < 0) return true;
            foreach (var kv in _workers)
            {
                if (kv.Key == task.Id || kv.Value.State == EngineState.Stopped) continue;
                var other = kv.Value.CurrentTask;
                if (other != null && other.CameraIndex == task.CameraIndex)
                {
                    reason = $"摄像头「{other.CameraName}」正被任务「{other.Name}」使用：同一物理摄像头同一时间只能被一个任务使用，请为该任务选择其他摄像头（或改用测试画面）。";
                    return false;
                }
            }
            return true;
        }
    }

    /// <summary>启动一个摄像头任务（不影响其他正在运行的摄像头任务；若该任务已在运行则按新配置重启）。
    /// 返回 false 表示启动被拒绝（例如同一物理摄像头已被其他任务占用），原因通过 ErrorOccurred 事件给出。</summary>
    public bool Start(CameraTask task)
    {
        if (_disposed) return false;
        if (!CanStart(task, out string rejectReason))
        {
            try { ErrorOccurred?.Invoke(rejectReason); } catch { }
            return false;
        }
        CameraTaskWorker? old = null;
        CameraTaskWorker worker;
        lock (_gate)
        {
            if (_workers.TryGetValue(task.Id, out var ex))
            {
                old = ex;
                _workers.Remove(task.Id);
                _order.Remove(task.Id);
            }
            string id = task.Id;
            worker = new CameraTaskWorker(_store, _modelPath, _anchorsPath);
            worker.StateChanged += () => OnWorkerStateChanged(id);
            worker.PreviewUpdated += f => OnWorkerPreview(id, f);
            worker.Triggered += (t, ev) => { try { Triggered?.Invoke(t, ev); } catch { } };
            worker.ErrorOccurred += msg => { try { ErrorOccurred?.Invoke($"[{task.Name}] {msg}"); } catch { } };
            _workers[id] = worker;
            _order.Add(id);
        }
        try { old?.Dispose(); } catch { }
        worker.Start(task);
        worker.StartLoop();
        StateChanged?.Invoke();
        return true;
    }

    public void Stop(string taskId)
    {
        CameraTaskWorker? worker = null;
        lock (_gate)
        {
            if (_workers.TryGetValue(taskId, out var w))
            {
                worker = w;
                _workers.Remove(taskId);
            }
            _order.Remove(taskId);
        }
        if (worker == null) return;
        try { worker.Dispose(); } catch { }
        StateChanged?.Invoke();
    }

    /// <summary>停止全部正在运行的摄像头任务</summary>
    public void StopAll()
    {
        List<CameraTaskWorker> workers;
        lock (_gate)
        {
            if (_workers.Count == 0) return;
            workers = _workers.Values.ToList();
            _workers.Clear();
            _order.Clear();
        }
        foreach (var w in workers) { try { w.Dispose(); } catch { } }
        StateChanged?.Invoke();
    }

    /// <summary>兼容旧调用：停止全部摄像头任务</summary>
    public void Stop() => StopAll();

    public void Pause(string taskId)
    {
        CameraTaskWorker? w;
        lock (_gate) _workers.TryGetValue(taskId, out w);
        w?.Pause();
    }

    public void Resume(string taskId)
    {
        CameraTaskWorker? w;
        lock (_gate) _workers.TryGetValue(taskId, out w);
        w?.Resume();
    }

    /// <summary>暂停全部正在运行的摄像头任务</summary>
    public void Pause()
    {
        List<CameraTaskWorker> ws;
        lock (_gate) ws = _workers.Values.ToList();
        foreach (var w in ws) { try { w.Pause(); } catch { } }
    }

    /// <summary>继续全部已暂停的摄像头任务</summary>
    public void Resume()
    {
        List<CameraTaskWorker> ws;
        lock (_gate) ws = _workers.Values.ToList();
        foreach (var w in ws) { try { w.Resume(); } catch { } }
    }

    public void TogglePause()
    {
        var s = State;
        if (s == EngineState.Running) Pause();
        else if (s == EngineState.Paused) Resume();
    }

    public bool StartLast()
    {
        if (_disposed) return false;
        if (RunningCount > 0) return true;
        var lastId = _store.CameraSettingsData.LastTaskId;
        var task = !string.IsNullOrEmpty(lastId) ? _store.FindCameraTask(lastId) : null;
        task ??= _store.SnapshotCameraTasks().FirstOrDefault();
        if (task == null) return false;
        return Start(task);
    }

    private void OnWorkerStateChanged(string id)
    {
        bool exists;
        lock (_gate) exists = _workers.ContainsKey(id);
        if (exists) StateChanged?.Invoke();
    }

    private void OnWorkerPreview(string id, PreviewFrame frame)
    {
        bool primary;
        lock (_gate) primary = PrimaryLocked()?.TaskId == id;
        if (primary) PreviewUpdated?.Invoke(frame);
    }

    // ---------------- 管理器循环：定时计划 + 定期清理 ----------------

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
            try
            {
                var now = DateTime.Now;
                try { CheckSchedules(now); } catch { }
                MaybeRunPeriodicCleanup(now);
            }
            catch { }
            try { await Task.Delay(250, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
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
        var tasks = _store.SnapshotCameraTasks();
        int nowMin = now.Hour * 60 + now.Minute;
        string dateKey = now.ToString("yyyyMMdd");

        foreach (var t in tasks)
        {
            if (t.TimetableDutyEnabled) { HandleTimetableDuty(t, now, dateKey); continue; }
            if (!t.ScheduleEnabled) continue;
            var periods = t.SchedulePeriods ?? new List<CameraSchedulePeriod>();
            for (int i = 0; i < periods.Count; i++)
            {
                var p = periods[i];
                if (p == null) continue;
                if (!CameraSchedulePeriod.TryParseMinutes(p.Start, out int sm) || !CameraSchedulePeriod.TryParseMinutes(p.Stop, out int em)) continue;

                // 开始：时段开始日的 [sm, sm+2) 分钟窗口内触发一次（每个时段单独记录，多个时段互不影响）
                if (IsWithinWindow(nowMin, sm, 2) && HolidayService.IsScheduleDayAllowed(p.Days, now.DayOfWeek, now, p.HolidayRun))
                {
                    string key = $"C|{t.Id}|S|{i}";
                    string mark = dateKey + "_" + sm;
                    if (!_scheduleMarks.TryGetValue(key, out var last) || last != mark)
                    {
                        _scheduleMarks[key] = mark;
                        if (!IsTaskRunning(t.Id))
                        {
                            // 摄像头任务按计划自动开始时，先停止屏幕监控任务（屏幕监控与摄像头监控仍互斥）
                            if (BeforeScheduleStart != null) { try { BeforeScheduleStart(); } catch { } }
                            var latest = _store.FindCameraTask(t.Id) ?? t;
                            Start(latest);
                        }
                    }
                }

                // 停止：跨夜时段的停止日按开始日的次日判断
                bool overnight = sm > em;
                var stopDate = overnight ? now.AddDays(-1) : now; var stopDay = stopDate.DayOfWeek;
                if (IsWithinWindow(nowMin, em, 2) && HolidayService.IsScheduleDayAllowed(p.Days, stopDay, stopDate, p.HolidayRun))
                {
                    string key = $"C|{t.Id}|E|{i}";
                    string mark = dateKey + "_" + em;
                    if (!_scheduleMarks.TryGetValue(key, out var last) || last != mark)
                    {
                        _scheduleMarks[key] = mark;
                        // 若该任务的其他时段此刻正处于生效区间（时段重叠/无缝衔接），则不停止
                        if (IsTaskRunning(t.Id) && !IsAnyPeriodActive(t, now))
                            Stop(t.Id);
                    }
                }
            }
        }
    }

    private static bool IsAnyPeriodActive(CameraTask task, DateTime now)
    {
        var periods = task.SchedulePeriods;
        if (periods == null) return false;
        return periods.Any(p => p != null && p.IsInWindow(now));
    }

    /// <summary>课表值守：按 ClassIsland 课表自动启停（除上课外全时段；状态变化时才动作，手动停止在下次状态切换前不被覆盖）</summary>
    private void HandleTimetableDuty(CameraTask t, DateTime now, string dateKey)
    {
        bool active = ClassIslandDuty.IsActive(now, t.DutyStopBeforeClassMinutes, t.DutyStartAfterSchoolMinutes, out string reason);
        string key = $"C|{t.Id}|DUTY";
        string mark = dateKey + "_" + (active ? "1" : "0");
        if (_scheduleMarks.TryGetValue(key, out var last) && last == mark) return;
        _scheduleMarks[key] = mark;
        try
        {
            if (active)
            {
                if (!IsTaskRunning(t.Id))
                {
                    // 屏幕任务如被课表值守的摄像头任务拉起，先停屏幕任务（与定时启动一致，避免画面互抢）
                    if (BeforeScheduleStart != null) { try { BeforeScheduleStart(); } catch { } }
                    var latest = _store.FindCameraTask(t.Id) ?? t;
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

    private void MaybeRunPeriodicCleanup(DateTime now)
    {
        if (!_store.Settings.CleanupEnabled) return;
        if ((now - _lastCleanupCheck).TotalMinutes < 10) return;
        _lastCleanupCheck = now;
        if (Interlocked.CompareExchange(ref _cleanupRunning, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try { _store.RunCleanup(); }
            catch { }
            finally { Interlocked.Exchange(ref _cleanupRunning, 0); }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        try { _loopTask?.Wait(2000); } catch { }
        List<CameraTaskWorker> workers;
        lock (_gate)
        {
            workers = _workers.Values.ToList();
            _workers.Clear();
            _order.Clear();
        }
        foreach (var w in workers) { try { w.Dispose(); } catch { } }
    }
}
