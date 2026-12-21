using Guanlan.Models;
using OpenCvSharp;

namespace Guanlan.Core;

/// <summary>单条行为检测结果</summary>
public sealed class BehaviorHit
{
    public BehaviorFlags Flag { get; set; }
    public string Key => BehaviorUtil.KeyOf(Flag);
    public string Label => BehaviorUtil.Label(Key);
    public double Score { get; set; }
    public string Reason { get; set; } = "";
}

/// <summary>
/// 离线人员行为分析器（智能动作识别模式）：基于离线 AI 人物框 + 多目标跟踪 + 轨迹窗口/速度/姿态比例/帧差小目标启发式规则。
/// 支持：人员进入、人员离开、徘徊滞留、人群聚集、快速奔跑、人员跌倒、打架冲突、翻越越界、攀爬、抛掷物品。
/// 为降低误判，所有动作类判定都要求轨迹稳定（多帧确认 / 时间窗口内持续成立 / 方向与位移一致），
/// 并在缺少 GPU 的轻量模型下采用较保守的阈值；属于辅助识别，复杂场景仍需现场调参。
/// </summary>
public sealed class BehaviorAnalyzer : IDisposable
{
    private sealed class Track
    {
        public int Id;
        public double X, Y, W, H;          // 归一化框（0..1）
        public double Cx, Cy;
        public double PrevBottom;
        public double Vx, Vy;              // 归一化/秒（平滑）
        public double StepSpeed;           // 最近一次检测间隔内的瞬时速度（归一化/秒）
        public double StartCx, StartCy;
        public DateTime FirstSeen, LastSeen;
        public int Hits, Misses;
        public double MaxAspect = 1.0;
        public double MinAspect = 10.0;
        /// <summary>直立姿态（宽高比≥1.15）时记录的最大高度，用于跌倒判断（倒地后高度显著缩小）</summary>
        public double MaxUprightH;
        public int FlatFrames;
        public DateTime FlatSince = DateTime.MinValue;
        public bool EnterReported, LoiterReported, FallReported;
        public DateTime LastRunAt = DateTime.MinValue;
        public DateTime LastCrossAt = DateTime.MinValue;
        public DateTime LastClimbAt = DateTime.MinValue;
        public DateTime LastLoiterAt = DateTime.MinValue;
        /// <summary>最近约 2 秒的轨迹中心点（位置窗口，用于计算持续速度、位移与方向一致性）</summary>
        public readonly List<(DateTime T, double Cx, double Cy)> Hist = new();

        public double CxNow => X + W / 2;
        public double CyNow => Y + H / 2;
        public double BottomNow => Y + H;
        public double Aspect => W > 1e-6 ? H / W : 1.0;

        public void PushHist(DateTime now, double cx, double cy)
        {
            Hist.Add((now, cx, cy));
            int cut = 0;
            while (cut < Hist.Count - 2 && (now - Hist[cut].T).TotalSeconds > 2.0) cut++;
            if (cut > 0) Hist.RemoveRange(0, cut);
            if (Hist.Count > 30) Hist.RemoveRange(0, Hist.Count - 30);
        }
    }

    private sealed class PairState
    {
        public DateTime Start;
        public DateTime LastFast;
        public int FastFrames;
    }

    private sealed class SmallBlob
    {
        public double Cx, Cy, Area;
        public DateTime Time;
    }

    private readonly Dictionary<int, Track> _tracks = new();
    private readonly Dictionary<(int, int), PairState> _pairs = new();
    private readonly List<SmallBlob> _prevBlobs = new();
    private int _nextId = 1;
    private Mat? _prevGray;
    private DateTime _prevGrayAt = DateTime.MinValue;
    private DateTime _startedAt = DateTime.MinValue;
    private DateTime _lastGatherAt = DateTime.MinValue;
    private DateTime _gatherSince = DateTime.MinValue;
    private DateTime _lastThrowAt = DateTime.MinValue;
    private DateTime _lastFightAt = DateTime.MinValue;

    public void Reset()
    {
        _tracks.Clear();
        _pairs.Clear();
        _prevBlobs.Clear();
        _prevGray?.Dispose();
        _prevGray = null;
        _prevGrayAt = DateTime.MinValue;
        _startedAt = DateTime.MinValue;
        _gatherSince = DateTime.MinValue;
        _lastGatherAt = DateTime.MinValue;
        _lastThrowAt = DateTime.MinValue;
        _lastFightAt = DateTime.MinValue;
        _nextId = 1;
    }

    /// <summary>计算轨迹最近一段窗口内的平均速度、净位移、路径长度与时间跨度（要求窗口至少持续 0.15 秒）</summary>
    private static void WindowStats(Track t, DateTime now, double windowSec, out double vx, out double vy, out double net, out double path, out double span)
    {
        vx = vy = net = path = span = 0;
        var h = t.Hist;
        if (h.Count < 2) return;
        int start = h.Count - 1;
        while (start > 0 && (now - h[start - 1].T).TotalSeconds <= windowSec) start--;
        var a = h[start];
        var b = h[h.Count - 1];
        span = (b.T - a.T).TotalSeconds;
        if (span < 0.15) { span = 0; return; }
        vx = (b.Cx - a.Cx) / span;
        vy = (b.Cy - a.Cy) / span;
        net = Math.Sqrt((b.Cx - a.Cx) * (b.Cx - a.Cx) + (b.Cy - a.Cy) * (b.Cy - a.Cy));
        for (int i = start + 1; i < h.Count; i++)
        {
            double dx = h[i].Cx - h[i - 1].Cx, dy = h[i].Cy - h[i - 1].Cy;
            path += Math.Sqrt(dx * dx + dy * dy);
        }
    }

    /// <summary>
    /// 处理一帧。<paramref name="workBgr"/> 为检测用 BGR 帧；<paramref name="personBoxes"/> 为像素坐标的人物框。
    /// 返回本帧新产生的行为检测结果（可能为空）。
    /// </summary>
    public List<BehaviorHit> Process(Mat workBgr, IReadOnlyList<DetectionBox> personBoxes, int flags, int sensitivity, int dwellSeconds, int guardLinePercent, DateTime now)
    {
        var hits = new List<BehaviorHit>();
        if (workBgr == null || workBgr.Empty()) return hits;
        int enabled = flags & (int)BehaviorFlags.All;
        if (enabled == 0) return hits;

        int fw = workBgr.Width, fh = workBgr.Height;
        if (fw < 16 || fh < 16) return hits;
        if (_startedAt == DateTime.MinValue) _startedAt = now;
        double sens = Math.Clamp(sensitivity, 0, 100) / 100.0; // 0..1
        double dwell = Math.Clamp(dwellSeconds <= 0 ? 8 : dwellSeconds, 2, 120);
        double lineY = Math.Clamp(guardLinePercent <= 0 ? 65 : guardLinePercent, 5, 95) / 100.0;

        // 1) 当前人物框归一化（过滤过小 / 异常 / 越界裁切后无效的框，减少远处噪点与边缘残缺框造成的误判）
        var cur = new List<(double X, double Y, double W, double H, double Score)>();
        if (personBoxes != null)
        {
            foreach (var b in personBoxes)
            {
                if (b == null) continue;
                double x = b.X / fw, y = b.Y / fh, w = b.W / fw, h = b.H / fh;
                if (w < 0.02 || h < 0.05) continue; // 过小目标（远处噪点/海报/反光）不参与行为判定
                x = Math.Clamp(x, 0, 1); y = Math.Clamp(y, 0, 1);
                w = Math.Min(w, 1 - x); h = Math.Min(h, 1 - y);
                if (w < 0.02 || h < 0.05) continue;
                if (w > 0.92 || h > 0.98) continue; // 几乎覆盖整帧的异常框
                cur.Add((x, y, w, h, b.Score));
            }
        }

        // 2) 帧差小目标（仅当启用「抛掷物品」时才计算，降低多任务 CPU 占用）
        bool throwOn = (enabled & (int)BehaviorFlags.Throw) != 0;
        List<SmallBlob> blobs = throwOn ? DetectSmallBlobs(workBgr, now) : new List<SmallBlob>();

        // 3) 关联跟踪：优先 IoU / 中心距离贪心匹配
        var used = new bool[cur.Count];
        var matchedTracks = new List<(Track T, int BoxIdx)>();
        foreach (var t in _tracks.Values.OrderByDescending(t => t.LastSeen))
        {
            int best = -1; double bestScore = 0;
            for (int i = 0; i < cur.Count; i++)
            {
                if (used[i]) continue;
                var c = cur[i];
                double ccx = c.X + c.W / 2, ccy = c.Y + c.H / 2;
                double dist = Math.Sqrt((ccx - t.Cx) * (ccx - t.Cx) + (ccy - t.Cy) * (ccy - t.Cy));
                double iou = Iou(t.X, t.Y, t.W, t.H, c.X, c.Y, c.W, c.H);
                double maxDist = 0.10 + Math.Min(0.40, Math.Max(0, (now - t.LastSeen).TotalSeconds) * 1.3);
                if (iou > 0.03 || dist < maxDist)
                {
                    double score = iou + (1 - Math.Min(1, dist / maxDist)) + 0.001;
                    if (score > bestScore) { bestScore = score; best = i; }
                }
            }
            if (best >= 0)
            {
                used[best] = true;
                matchedTracks.Add((t, best));
            }
        }

        // 4) 更新已匹配轨迹 + 行为判断
        foreach (var (t, bi) in matchedTracks)
        {
            var c = cur[bi];
            double dt = Math.Max(0.05, (now - t.LastSeen).TotalSeconds);
            double ncx = c.X + c.W / 2, ncy = c.Y + c.H / 2;
            double nvx = (ncx - t.Cx) / dt, nvy = (ncy - t.Cy) / dt;
            t.StepSpeed = Math.Sqrt(nvx * nvx + nvy * nvy);
            // 平滑速度，限制异常跳变
            double k = Math.Min(0.65, 0.25 + dt * 1.2);
            t.Vx = Math.Clamp(t.Vx * (1 - k) + nvx * k, -8, 8);
            t.Vy = Math.Clamp(t.Vy * (1 - k) + nvy * k, -8, 8);
            t.PrevBottom = t.BottomNow;
            t.X = c.X; t.Y = c.Y; t.W = c.W; t.H = c.H;
            t.Cx = ncx; t.Cy = ncy;
            t.LastSeen = now;
            t.Hits++;
            t.Misses = 0;
            t.PushHist(now, ncx, ncy);

            double asp = t.Aspect;
            if (t.Hits >= 2) { t.MaxAspect = Math.Max(t.MaxAspect, asp); t.MinAspect = Math.Min(t.MinAspect, asp); }
            if (asp >= 1.15) t.MaxUprightH = Math.Max(t.MaxUprightH, t.H);
            double fallAspect = 0.85 - 0.12 * sens;
            if (asp <= fallAspect)
            {
                t.FlatFrames++;
                if (t.FlatSince == DateTime.MinValue) t.FlatSince = now;
            }
            else
            {
                t.FlatFrames = 0;
                t.FlatSince = DateTime.MinValue;
            }

            // 轨迹窗口统计（约 0.7 秒）：持续速度、净位移与路径长度
            WindowStats(t, now, 0.7, out double wvx, out double wvy, out double wnet, out double wpath, out double wspan);

            // 进入：至少连续 3 次稳定检出（跨度 ≥ 0.4 秒）才算出现，且排除启动初期已在画面中的人
            if ((enabled & (int)BehaviorFlags.Enter) != 0 && !t.EnterReported && t.Hits >= 3 &&
                (now - t.FirstSeen).TotalSeconds >= 0.4 && (now - _startedAt).TotalSeconds > 0.8)
            {
                t.EnterReported = true;
                hits.Add(new BehaviorHit
                {
                    Flag = BehaviorFlags.Enter, Score = Math.Round(Math.Clamp(c.Score, 0.5, 0.99), 3),
                    Reason = "人员进入监控区域"
                });
            }

            double speed = Math.Sqrt(t.Vx * t.Vx + t.Vy * t.Vy);

            // 奔跑：要求在约 0.7 秒窗口内持续高速位移、方向一致（净位移/路径 ≥ 0.7），过滤定位抖动
            if ((enabled & (int)BehaviorFlags.Run) != 0 && (now - t.LastRunAt).TotalSeconds >= 5.0 &&
                t.Hits >= 4 && (now - t.FirstSeen).TotalSeconds >= 0.6 && wspan >= 0.45)
            {
                double runThreshold = 0.95 - 0.45 * sens; // 灵敏度 60 时约 0.68 画面宽/秒
                double wspeed = Math.Sqrt(wvx * wvx + wvy * wvy);
                double straight = wpath > 1e-6 ? wnet / wpath : 0;
                if (wspeed > runThreshold && wnet >= 0.08 && straight >= 0.70 && speed > runThreshold * 0.85)
                {
                    t.LastRunAt = now;
                    hits.Add(new BehaviorHit
                    {
                        Flag = BehaviorFlags.Run, Score = Math.Round(Math.Clamp(wspeed / (runThreshold * 1.6), 0.5, 0.99), 3),
                        Reason = "检测到人员快速奔跑"
                    });
                }
            }

            // 徘徊 / 滞留：停留超过设定秒数且几乎原地不动（需轨迹稳定 ≥ 6 次检出）
            if ((enabled & (int)BehaviorFlags.Loiter) != 0 && !t.LoiterReported && t.Hits >= 6 &&
                (now - t.FirstSeen).TotalSeconds >= dwell)
            {
                double net = Math.Sqrt((t.Cx - t.StartCx) * (t.Cx - t.StartCx) + (t.Cy - t.StartCy) * (t.Cy - t.StartCy));
                double ws = Math.Sqrt(wvx * wvx + wvy * wvy);
                if (net < 0.09 && ws < 0.30)
                {
                    t.LoiterReported = true;
                    t.LastLoiterAt = now;
                    hits.Add(new BehaviorHit
                    {
                        Flag = BehaviorFlags.Loiter, Score = 0.72,
                        Reason = $"人员在区域内徘徊/滞留超过 {Math.Round(dwell):0} 秒"
                    });
                }
            }

            // 跌倒：原本直立（高/宽比大）→ 突然变成扁平并持续 ≥ 3 帧（约 0.5 秒），且框高度明显缩小（过滤短暂弯腰/遮挡）
            if ((enabled & (int)BehaviorFlags.Fall) != 0 && !t.FallReported && t.MaxUprightH > 0 &&
                t.Hits >= 5 && (now - t.FirstSeen).TotalSeconds >= 1.0 &&
                t.FlatFrames >= 3 && (now - t.FlatSince).TotalSeconds >= 0.45)
            {
                if (t.MaxAspect >= 1.35 && asp <= fallAspect && t.H <= t.MaxUprightH * 0.68)
                {
                    t.FallReported = true;
                    hits.Add(new BehaviorHit
                    {
                        Flag = BehaviorFlags.Fall, Score = 0.82,
                        Reason = "检测到人员疑似跌倒（人体框由直立变为倒地姿态并持续）"
                    });
                }
            }

            // 翻越越界：仅判定“由警戒线下方快速向上越过警戒线到上方”（过滤行人迎面走过警戒线造成的误报）
            if ((enabled & (int)BehaviorFlags.Cross) != 0 && (now - t.LastCrossAt).TotalSeconds >= 4.0 &&
                t.Hits >= 4 && (now - t.FirstSeen).TotalSeconds >= 0.6 && t.PrevBottom > 0)
            {
                bool wasAbove = t.PrevBottom < lineY, isAbove = t.BottomNow < lineY;
                double approach = t.PrevBottom - lineY; // 跨越前脚部在警戒线下方多远处（>0）
                double overshoot = lineY - t.BottomNow; // 跨越后脚部越过警戒线上方多少（>0）
                if (!wasAbove && isAbove && approach > 0.02 && approach <= 0.28 && overshoot > 0.005 && overshoot <= 0.38 &&
                    (t.Vy < -0.12 || wvy < -0.12))
                {
                    t.LastCrossAt = now;
                    hits.Add(new BehaviorHit
                    {
                        Flag = BehaviorFlags.Cross, Score = 0.8,
                        Reason = "检测到人员向上翻越警戒线"
                    });
                }
            }

            // 攀爬：人在警戒线附近（脚部贴近警戒线）、窗口内持续向上移动、身体较直立且足够大
            if ((enabled & (int)BehaviorFlags.Climb) != 0 && (now - t.LastClimbAt).TotalSeconds >= 5.0 &&
                t.Hits >= 4 && (now - t.FirstSeen).TotalSeconds >= 0.6 && wspan >= 0.4)
            {
                bool nearLine = t.BottomNow >= lineY - 0.22 && t.BottomNow <= lineY + 0.16;
                double climbSpeed = 0.20 - 0.06 * sens; // 灵敏度 70 时约 0.158 画面高/秒
                if (nearLine && wvy < -climbSpeed && wnet >= 0.06 && asp > 1.25 && t.H >= 0.16)
                {
                    t.LastClimbAt = now;
                    hits.Add(new BehaviorHit
                    {
                        Flag = BehaviorFlags.Climb, Score = Math.Round(Math.Clamp(Math.Abs(wvy) / 0.6, 0.55, 0.95), 3),
                        Reason = "检测到人员在警戒线附近持续向上攀爬"
                    });
                }
            }
        }

        // 5) 未匹配轨迹：累加丢失计数；丢失超时则判定离开（需轨迹稳定存在 ≥ 1.5 秒，避免偶发误检造成“进入-离开”刷屏）
        var stale = new List<Track>();
        foreach (var t in _tracks.Values)
        {
            if (matchedTracks.Any(m => m.T == t)) continue;
            t.Misses++;
            if ((now - t.LastSeen).TotalSeconds > 1.8)
            {
                if ((enabled & (int)BehaviorFlags.Exit) != 0 && t.Hits >= 4 && (now - t.FirstSeen).TotalSeconds >= 1.5)
                {
                    hits.Add(new BehaviorHit
                    {
                        Flag = BehaviorFlags.Exit, Score = 0.7,
                        Reason = "人员离开监控区域"
                    });
                }
                stale.Add(t);
            }
        }
        foreach (var t in stale) _tracks.Remove(t.Id);

        // 6) 新轨迹
        for (int i = 0; i < cur.Count; i++)
        {
            if (used[i]) continue;
            var c = cur[i];
            double cx = c.X + c.W / 2, cy = c.Y + c.H / 2;
            var t = new Track
            {
                Id = _nextId++,
                X = c.X, Y = c.Y, W = c.W, H = c.H,
                Cx = cx, Cy = cy,
                StartCx = cx, StartCy = cy,
                FirstSeen = now, LastSeen = now, Hits = 1,
                MaxAspect = c.W > 1e-6 ? c.H / c.W : 1.0,
                MinAspect = c.W > 1e-6 ? c.H / c.W : 1.0
            };
            t.PushHist(now, cx, cy);
            if ((c.W > 1e-6 ? c.H / c.W : 1.0) >= 1.15) t.MaxUprightH = c.H;
            // 若启动宽限期内已有人，视为初始画面中原有人员，不报“进入”
            if ((now - _startedAt).TotalSeconds <= 0.8) t.EnterReported = true;
            _tracks[t.Id] = t;
        }

        // 7) 人群聚集（≥3 名已确认人员彼此靠近并持续 ≥ 2 秒）
        if ((enabled & (int)BehaviorFlags.Gather) != 0)
        {
            var active = _tracks.Values.Where(t => (now - t.LastSeen).TotalSeconds < 1.0 && t.Hits >= 3).ToList();
            bool gathered = false;
            foreach (var a in active)
            {
                int near = 0;
                foreach (var b in active)
                {
                    if (Math.Abs(a.CxNow - b.CxNow) < 0.26 && Math.Abs(a.CyNow - b.CyNow) < 0.32) near++;
                }
                if (near >= 3) { gathered = true; break; }
            }
            if (gathered)
            {
                if (_gatherSince == DateTime.MinValue) _gatherSince = now;
                if ((now - _gatherSince).TotalSeconds >= 2.0 && (now - _lastGatherAt).TotalSeconds >= 10.0)
                {
                    _lastGatherAt = now;
                    hits.Add(new BehaviorHit { Flag = BehaviorFlags.Gather, Score = 0.78, Reason = "检测到多人在区域内聚集逗留" });
                }
            }
            else
            {
                _gatherSince = DateTime.MinValue;
            }
        }

        // 8) 打架 / 肢体冲突：两名不同的已确认人员距离很近、框不重叠，且持续剧烈运动（至少 4 个快速帧、持续 ≥ 0.8 秒）
        if ((enabled & (int)BehaviorFlags.Fight) != 0)
        {
            var active = _tracks.Values.Where(t => (now - t.LastSeen).TotalSeconds < 0.9 && t.Hits >= 3).ToList();
            double fastThreshold = 0.65 - 0.28 * sens; // 灵敏度 85 时约 0.41
            foreach (var a in active)
            {
                foreach (var b in active)
                {
                    if (b.Id <= a.Id) continue;
                    var key = (a.Id, b.Id);
                    double dist = Math.Sqrt((a.CxNow - b.CxNow) * (a.CxNow - b.CxNow) + (a.CyNow - b.CyNow) * (a.CyNow - b.CyNow));
                    double closeDist = 0.08 + 0.70 * Math.Max(a.W, b.W);
                    double sep = Math.Sqrt((a.CxNow - b.CxNow) * (a.CxNow - b.CxNow) + (a.CyNow - b.CyNow) * (a.CyNow - b.CyNow));
                    double speedSum = a.StepSpeed + b.StepSpeed;
                    bool close = dist < Math.Min(0.24, closeDist) && sep > 0.35 * Math.Min(a.W, b.W) &&
                                 Iou(a.X, a.Y, a.W, a.H, b.X, b.Y, b.W, b.H) < 0.45 &&
                                 (now - a.FirstSeen).TotalSeconds >= 0.6 && (now - b.FirstSeen).TotalSeconds >= 0.6 &&
                                 a.Aspect > 0.75 && b.Aspect > 0.75;
                    bool fast = speedSum > fastThreshold;
                    if (close)
                    {
                        if (!_pairs.TryGetValue(key, out var p) || (now - p.LastFast).TotalSeconds > 1.2)
                            p = new PairState { Start = now, LastFast = now, FastFrames = 0 };
                        if (fast)
                        {
                            p.LastFast = now;
                            if (p.FastFrames < 99) p.FastFrames++;
                        }
                        _pairs[key] = p;
                        if (p.FastFrames >= 4 && (now - p.Start).TotalSeconds >= 0.8 && (now - p.LastFast).TotalSeconds <= 0.6 &&
                            (now - _lastFightAt).TotalSeconds >= 6.0)
                        {
                            _lastFightAt = now;
                            p.FastFrames = 0;
                            hits.Add(new BehaviorHit
                            {
                                Flag = BehaviorFlags.Fight, Score = Math.Round(Math.Clamp(speedSum / 1.6, 0.6, 0.95), 3),
                                Reason = "检测到多人近距离剧烈肢体冲突（疑似打架）"
                            });
                        }
                    }
                    else if (_pairs.TryGetValue(key, out var old) && (now - old.LastFast).TotalSeconds > 1.5)
                    {
                        _pairs.Remove(key);
                    }
                }
            }
            if (_pairs.Count > 64)
            {
                foreach (var k in _pairs.Where(kv => (now - kv.Value.LastFast).TotalSeconds > 3).Select(kv => kv.Key).ToList())
                    _pairs.Remove(k);
            }
        }

        // 9) 抛掷物品：人物上身附近的小尺寸运动斑块快速“远离”人物移动（同时排除单纯位移抖动与整体光照变化）
        if ((enabled & (int)BehaviorFlags.Throw) != 0 && blobs.Count > 0 && _prevBlobs.Count > 0 &&
            (now - _lastThrowAt).TotalSeconds >= 8.0 && _tracks.Count > 0)
        {
            double throwSpeed = 0.42 - 0.12 * sens; // 灵敏度 80 时约 0.32 画面宽/秒
            bool reported = false;
            foreach (var b in blobs)
            {
                if (reported) break;
                foreach (var pb in _prevBlobs)
                {
                    double dt = Math.Max(0.03, (b.Time - pb.Time).TotalSeconds);
                    double d = Math.Sqrt((b.Cx - pb.Cx) * (b.Cx - pb.Cx) + (b.Cy - pb.Cy) * (b.Cy - pb.Cy));
                    if (d < 0.03 || d / dt < throwSpeed) continue;
                    // 必须靠近某个人的上半身区域，且位于画面上半部/中上部
                    Track? nearest = null; double bestDx = 1e9;
                    foreach (var t in _tracks.Values)
                    {
                        double dx = Math.Abs(b.Cx - t.CxNow);
                        double dy = b.Cy - (t.Y + t.H * 0.35);
                        if (dx < Math.Max(0.16, t.W * 1.3) && dy > -0.25 && dy < 0.25 && dx < bestDx) { nearest = t; bestDx = dx; }
                    }
                    if (nearest != null && b.Cy < 0.70)
                    {
                        // 方向校验：物体必须相对该人员“向外远离”（与上一帧相比离人更远）
                        double pdx = b.Cx - nearest.CxNow, pdy = b.Cy - nearest.CyNow;
                        double distNow = Math.Sqrt(pdx * pdx + pdy * pdy);
                        double odx = pb.Cx - nearest.CxNow, ody = pb.Cy - nearest.CyNow;
                        double distPrev = Math.Sqrt(odx * odx + ody * ody);
                        double mdx = b.Cx - pb.Cx, mdy = b.Cy - pb.Cy;
                        double outward = (mdx * pdx + mdy * pdy) / (Math.Sqrt(mdx * mdx + mdy * mdy) * Math.Max(1e-6, distNow));
                        if (distNow > distPrev + 0.012 && outward > 0.25)
                        {
                            _lastThrowAt = now;
                            hits.Add(new BehaviorHit
                            {
                                Flag = BehaviorFlags.Throw, Score = Math.Round(Math.Clamp((d / dt) / 0.9, 0.55, 0.95), 3),
                                Reason = "检测到人员附近有物体被快速抛出"
                            });
                            reported = true;
                            break;
                        }
                    }
                }
            }
        }
        _prevBlobs.Clear();
        if (throwOn)
        {
            _prevBlobs.AddRange(blobs.Take(24));
            _prevGray?.Dispose();
            _prevGray = new Mat();
            Cv2.CvtColor(workBgr, _prevGray, ColorConversionCodes.BGR2GRAY);
            _prevGrayAt = now;
        }
        else if (_prevGray != null)
        {
            _prevGray.Dispose();
            _prevGray = null;
        }
        return hits;
    }

    private List<SmallBlob> DetectSmallBlobs(Mat bgr, DateTime now)
    {
        var list = new List<SmallBlob>();
        if (_prevGray == null || _prevGray.Empty() || _prevGray.Size() != bgr.Size()) return list;
        try
        {
            using var gray = new Mat();
            Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
            using var diff = new Mat();
            Cv2.Absdiff(gray, _prevGray, diff);
            using var bin = new Mat();
            Cv2.Threshold(diff, bin, 32, 255, ThresholdTypes.Binary);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
            Cv2.MorphologyEx(bin, bin, MorphTypes.Open, kernel);
            Cv2.FindContours(bin, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            double frameArea = bgr.Width * bgr.Height;
            double minA = frameArea * 0.0004, maxA = frameArea * 0.025; // 过小的噪点与过大的整体移动/光照变化都排除
            foreach (var c in contours)
            {
                double area = Cv2.ContourArea(c);
                if (area < minA || area > maxA) continue;
                var r = Cv2.BoundingRect(c);
                // 过细长的长条多为整体运动/光照变化，排除
                if (r.Width > bgr.Width * 0.30 || r.Height > bgr.Height * 0.30) continue;
                double aspect = r.Height > 0 ? (double)r.Width / r.Height : 99;
                if (aspect > 5 || aspect < 0.2) continue;
                list.Add(new SmallBlob { Cx = (r.X + r.Width / 2.0) / bgr.Width, Cy = (r.Y + r.Height / 2.0) / bgr.Height, Area = area / frameArea, Time = now });
                if (list.Count >= 24) break;
            }
        }
        catch { }
        return list;
    }

    private static double Iou(double ax, double ay, double aw, double ah, double bx, double by, double bw, double bh)
    {
        double x1 = Math.Max(ax, bx), y1 = Math.Max(ay, by);
        double x2 = Math.Min(ax + aw, bx + bw), y2 = Math.Min(ay + ah, by + bh);
        double iw = Math.Max(0, x2 - x1), ih = Math.Max(0, y2 - y1);
        double inter = iw * ih;
        double uni = aw * ah + bw * bh - inter;
        return uni <= 1e-9 ? 0 : inter / uni;
    }

    public void Dispose()
    {
        try { _prevGray?.Dispose(); } catch { }
        _prevGray = null;
        _tracks.Clear();
        _pairs.Clear();
        _prevBlobs.Clear();
    }
}
