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
/// 离线人员行为分析器：基于离线 AI 人物框 + 多目标跟踪 + 轨迹/速度/姿态比例/帧差小目标启发式规则。
/// 支持：人员进入、人员离开、徘徊滞留、人群聚集、快速奔跑、人员跌倒、打架冲突、翻越越界、攀爬、抛掷物品。
/// 属于轻量启发式识别（无需 GPU / 不联网），灵敏度与警戒线可按任务调节；复杂场景需要现场调参。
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
        public bool EnterReported, LoiterReported, FallReported;
        public DateTime LastRunAt = DateTime.MinValue;
        public DateTime LastCrossAt = DateTime.MinValue;
        public DateTime LastClimbAt = DateTime.MinValue;
        public DateTime LastLoiterAt = DateTime.MinValue;

        public double CxNow => X + W / 2;
        public double CyNow => Y + H / 2;
        public double BottomNow => Y + H;
        public double Aspect => W > 1e-6 ? H / W : 1.0;
    }

    private sealed class SmallBlob
    {
        public double Cx, Cy, Area;
        public DateTime Time;
    }

    private readonly Dictionary<int, Track> _tracks = new();
    private readonly Dictionary<(int, int), (DateTime Start, DateTime LastFast)> _pairs = new();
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

        // 1) 当前人物框归一化（过滤过小/异常框）
        var cur = new List<(double X, double Y, double W, double H, double Score)>();
        if (personBoxes != null)
        {
            foreach (var b in personBoxes)
            {
                if (b == null) continue;
                double x = b.X / fw, y = b.Y / fh, w = b.W / fw, h = b.H / fh;
                if (w < 0.015 || h < 0.03) continue;
                x = Math.Clamp(x, 0, 1); y = Math.Clamp(y, 0, 1);
                w = Math.Min(w, 1 - x); h = Math.Min(h, 1 - y);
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
                double maxDist = 0.12 + Math.Min(0.45, Math.Max(0, (now - t.LastSeen).TotalSeconds) * 1.5);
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
            double ncx = c.X + c.W / 2, ncy = c.Y + c.H / 2, nbottom = c.Y + c.H;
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
            double asp = t.Aspect;
            if (t.Hits >= 2) { t.MaxAspect = Math.Max(t.MaxAspect, asp); t.MinAspect = Math.Min(t.MinAspect, asp); }

            // 进入：确认至少 2 帧后在启动宽限（0.8 秒）之后才报告新出现的人
            if ((enabled & (int)BehaviorFlags.Enter) != 0 && !t.EnterReported && t.Hits >= 2 &&
                (now - _startedAt).TotalSeconds > 0.8)
            {
                t.EnterReported = true;
                hits.Add(new BehaviorHit
                {
                    Flag = BehaviorFlags.Enter, Score = Math.Round(Math.Clamp(c.Score, 0.5, 0.99), 3),
                    Reason = "人员进入监控区域"
                });
            }

            double speed = Math.Sqrt(t.Vx * t.Vx + t.Vy * t.Vy);

            // 奔跑：速度明显高于正常行走
            if ((enabled & (int)BehaviorFlags.Run) != 0 && (now - t.LastRunAt).TotalSeconds >= 4.0)
            {
                double runThreshold = 0.90 - 0.45 * sens; // 灵敏度越高门槛越低（约 0.45–0.63 画面宽/秒）
                if (speed > runThreshold && (now - t.FirstSeen).TotalSeconds >= 0.4)
                {
                    t.LastRunAt = now;
                    hits.Add(new BehaviorHit
                    {
                        Flag = BehaviorFlags.Run, Score = Math.Round(Math.Clamp(speed / (runThreshold * 1.6), 0.5, 0.99), 3),
                        Reason = "检测到人员快速奔跑"
                    });
                }
            }

            // 徘徊 / 滞留：停留超过设定秒数且几乎原地不动
            if ((enabled & (int)BehaviorFlags.Loiter) != 0 && !t.LoiterReported && (now - t.FirstSeen).TotalSeconds >= dwell)
            {
                double net = Math.Sqrt((t.Cx - t.StartCx) * (t.Cx - t.StartCx) + (t.Cy - t.StartCy) * (t.Cy - t.StartCy));
                if (net < 0.10 + 0.05 * (1 - sens) && speed < 0.35)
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

            // 跌倒：原本直立（高/宽比大）→ 突然变成扁平（高/宽比小）
            if ((enabled & (int)BehaviorFlags.Fall) != 0 && !t.FallReported && t.Hits >= 3 && (now - t.FirstSeen).TotalSeconds >= 0.7)
            {
                double fallAspect = 0.9 - 0.15 * sens;
                if (t.MaxAspect >= 1.25 && asp <= fallAspect && t.MinAspect <= fallAspect)
                {
                    t.FallReported = true;
                    hits.Add(new BehaviorHit
                    {
                        Flag = BehaviorFlags.Fall, Score = 0.82,
                        Reason = "检测到人员疑似跌倒（人体框由直立变为倒地姿态）"
                    });
                }
            }

            // 翻越 / 越界：脚部（框底边）跨过警戒线
            if ((enabled & (int)BehaviorFlags.Cross) != 0 && (now - t.LastCrossAt).TotalSeconds >= 3.0 && t.Hits >= 2 && t.PrevBottom > 0)
            {
                bool wasAbove = t.PrevBottom < lineY, isAbove = t.BottomNow < lineY;
                if (wasAbove != isAbove)
                {
                    t.LastCrossAt = now;
                    hits.Add(new BehaviorHit
                    {
                        Flag = BehaviorFlags.Cross, Score = 0.8,
                        Reason = isAbove ? "检测到人员翻越警戒线" : "检测到人员跨越警戒线进入下方区域"
                    });
                }
            }

            // 攀爬：人在警戒线附近，持续向上移动且身体较直立
            if ((enabled & (int)BehaviorFlags.Climb) != 0 && (now - t.LastClimbAt).TotalSeconds >= 4.0 && t.Hits >= 3)
            {
                bool nearLine = Math.Abs(t.BottomNow - lineY) < 0.14 || (t.Y < lineY && t.BottomNow > lineY - 0.02 && t.BottomNow < lineY + 0.12);
                double climbSpeed = 0.20 - 0.08 * sens;
                if (nearLine && (t.Vy < -climbSpeed || nvy < -climbSpeed * 1.2) && t.Aspect > 1.25 && (now - t.FirstSeen).TotalSeconds >= 0.6)
                {
                    t.LastClimbAt = now;
                    hits.Add(new BehaviorHit
                    {
                        Flag = BehaviorFlags.Climb, Score = Math.Round(Math.Clamp(Math.Abs(t.Vy) / 0.6, 0.55, 0.95), 3),
                        Reason = "检测到人员在警戒线附近向上攀爬"
                    });
                }
            }
        }

        // 5) 未匹配轨迹：累加丢失计数；丢失超时则判定离开
        var stale = new List<Track>();
        foreach (var t in _tracks.Values)
        {
            if (matchedTracks.Any(m => m.T == t)) continue;
            t.Misses++;
            if ((now - t.LastSeen).TotalSeconds > 1.6)
            {
                if ((enabled & (int)BehaviorFlags.Exit) != 0 && t.Hits >= 2 && (now - t.FirstSeen).TotalSeconds >= 0.8)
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
            var t = new Track
            {
                Id = _nextId++,
                X = c.X, Y = c.Y, W = c.W, H = c.H,
                Cx = c.X + c.W / 2, Cy = c.Y + c.H / 2,
                StartCx = c.X + c.W / 2, StartCy = c.Y + c.H / 2,
                FirstSeen = now, LastSeen = now, Hits = 1, MaxAspect = c.W > 1e-6 ? c.H / c.W : 1.0,
                MinAspect = c.W > 1e-6 ? c.H / c.W : 1.0
            };
            // 若启动宽限期内已有人，视为初始画面中原有人员，不报“进入”
            if ((now - _startedAt).TotalSeconds <= 0.8) t.EnterReported = true;
            _tracks[t.Id] = t;
        }

        // 7) 人群聚集（≥3 人彼此靠近并持续 1.2 秒）
        if ((enabled & (int)BehaviorFlags.Gather) != 0)
        {
            var active = _tracks.Values.Where(t => (now - t.LastSeen).TotalSeconds < 1.0).ToList();
            bool gathered = false;
            foreach (var a in active)
            {
                int near = 0;
                foreach (var b in active)
                {
                    if (Math.Abs(a.CxNow - b.CxNow) < 0.28 && Math.Abs(a.CyNow - b.CyNow) < 0.35) near++;
                }
                if (near >= 3) { gathered = true; break; }
            }
            if (gathered)
            {
                if (_gatherSince == DateTime.MinValue) _gatherSince = now;
                if ((now - _gatherSince).TotalSeconds >= 1.2 && (now - _lastGatherAt).TotalSeconds >= 8.0)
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

        // 8) 打架 / 肢体冲突：两人距离很近且都有较快移动，持续约 0.6 秒
        if ((enabled & (int)BehaviorFlags.Fight) != 0)
        {
            var active = _tracks.Values.Where(t => (now - t.LastSeen).TotalSeconds < 0.9).ToList();
            double fastThreshold = 0.55 - 0.25 * sens; // 灵敏度越高越容易判为剧烈运动
            foreach (var a in active)
            {
                foreach (var b in active)
                {
                    if (b.Id <= a.Id) continue;
                    var key = (a.Id, b.Id);
                    double dist = Math.Sqrt((a.CxNow - b.CxNow) * (a.CxNow - b.CxNow) + (a.CyNow - b.CyNow) * (a.CyNow - b.CyNow));
                    double closeDist = 0.10 + 0.75 * Math.Max(a.W, b.W);
                    double speedSum = a.StepSpeed + b.StepSpeed;
                    bool close = dist < Math.Min(0.26, closeDist) && a.Hits >= 2 && b.Hits >= 2;
                    bool fast = speedSum > fastThreshold;
                    if (close)
                    {
                        if (!_pairs.TryGetValue(key, out var p) || (now - p.LastFast).TotalSeconds > 1.2)
                            p = (now, now);
                        if (fast) p.LastFast = now;
                        _pairs[key] = p;
                        if (fast && (now - p.Start).TotalSeconds >= 0.55 && (now - p.LastFast).TotalSeconds <= 0.6 &&
                            (now - _lastFightAt).TotalSeconds >= 5.0)
                        {
                            _lastFightAt = now;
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

        // 9) 抛掷物品：小尺寸运动斑块从人物上身附近快速离开
        if ((enabled & (int)BehaviorFlags.Throw) != 0 && blobs.Count > 0 && _prevBlobs.Count > 0 &&
            (now - _lastThrowAt).TotalSeconds >= 6.0 && _tracks.Count > 0)
        {
            double throwSpeed = 0.12 - 0.04 * sens;
            bool reported = false;
            foreach (var b in blobs)
            {
                if (reported) break;
                foreach (var pb in _prevBlobs)
                {
                    double dt = Math.Max(0.03, (b.Time - pb.Time).TotalSeconds);
                    double d = Math.Sqrt((b.Cx - pb.Cx) * (b.Cx - pb.Cx) + (b.Cy - pb.Cy) * (b.Cy - pb.Cy));
                    if (d < 0.015 || d / dt < throwSpeed) continue;
                    // 必须靠近某个人的上半身区域，且位于画面上半部/中上部
                    bool nearPerson = false;
                    foreach (var t in _tracks.Values)
                    {
                        double dx = Math.Abs(b.Cx - t.CxNow), dy = b.Cy - (t.Y + t.H * 0.35);
                        if (dx < Math.Max(0.16, t.W * 1.3) && dy > -0.25 && dy < 0.25) { nearPerson = true; break; }
                    }
                    if (nearPerson && b.Cy < 0.72)
                    {
                        _lastThrowAt = now;
                        hits.Add(new BehaviorHit
                        {
                            Flag = BehaviorFlags.Throw, Score = Math.Round(Math.Clamp((d / dt) / 0.8, 0.55, 0.95), 3),
                            Reason = "检测到人员附近有物体被快速抛出"
                        });
                        reported = true;
                        break;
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
            Cv2.Threshold(diff, bin, 28, 255, ThresholdTypes.Binary);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
            Cv2.MorphologyEx(bin, bin, MorphTypes.Open, kernel);
            Cv2.FindContours(bin, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            double frameArea = bgr.Width * bgr.Height;
            double minA = frameArea * 0.0002, maxA = frameArea * 0.035;
            foreach (var c in contours)
            {
                double area = Cv2.ContourArea(c);
                if (area < minA || area > maxA) continue;
                var r = Cv2.BoundingRect(c);
                // 过细长的长条多为整体运动/光照变化，排除
                if (r.Width > bgr.Width * 0.35 || r.Height > bgr.Height * 0.35) continue;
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
