using Guanlan.Models;
using OpenCvSharp;
using OpenCvSharp.Dnn;

namespace Guanlan.Core;

/// <summary>离线 AI 人物检测：OpenCV Zoo MediaPipe person_detection_mediapipe (ONNX, 224x224, 2254 anchors)</summary>
public sealed class PersonDetectorAi : IDisposable
{
    private const int InputSize = 224;
    private const int AnchorCount = 2254;
    private const int ValuesPerAnchor = 12;

    private readonly Net _net;
    private readonly string[] _outNames;
    private readonly float[] _anchorX = new float[AnchorCount];
    private readonly float[] _anchorY = new float[AnchorCount];
    private bool _disposed;

    /// <summary>灵敏度 0-100 → 置信度阈值（灵敏度越高阈值越低，推荐 60 约 0.45）</summary>
    public static float ScoreThresholdFor(int sensitivity)
    {
        int s = Math.Clamp(sensitivity, 0, 100);
        return (float)Math.Round(0.92 - 0.0078 * s, 3);
    }

    public PersonDetectorAi(string modelPath, string anchorsPath)
    {
        if (!File.Exists(modelPath)) throw new FileNotFoundException("找不到离线 AI 模型文件", modelPath);
        if (!File.Exists(anchorsPath)) throw new FileNotFoundException("找不到 AI 模型锚点文件", anchorsPath);
        _net = CvDnn.ReadNetFromOnnx(File.ReadAllBytes(modelPath)) ?? throw new InvalidOperationException("无法加载 AI 模型");
        _net.SetPreferableBackend(Backend.DEFAULT);
        _net.SetPreferableTarget(Target.CPU);
        _outNames = _net.GetUnconnectedOutLayersNames()?.Select(n => n ?? "").ToArray() ?? throw new InvalidOperationException("无法读取 AI 模型输出层");
        if (_outNames.Length < 2) throw new InvalidOperationException("AI 模型输出层数量异常");

        var lines = File.ReadAllLines(anchorsPath);
        int n = Math.Min(lines.Length, AnchorCount);
        for (int i = 0; i < AnchorCount; i++)
        {
            if (i < n)
            {
                var parts = lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 &&
                    float.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float ax) &&
                    float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float ay))
                {
                    _anchorX[i] = ax; _anchorY[i] = ay;
                    continue;
                }
            }
            _anchorX[i] = 0.5f; _anchorY[i] = 0.5f;
        }
    }

    /// <summary>在 BGR 图像（工作分辨率，region 外的像素已被置黑）上检测人物，返回工作分辨率坐标框</summary>
    public unsafe List<DetectionBox> Detect(Mat bgr, float scoreThreshold)
    {
        var boxes = new List<DetectionBox>();
        if (_disposed) return boxes;
        int w = bgr.Width, h = bgr.Height;
        if (w < 16 || h < 16) return boxes;

        float ratio = Math.Min((float)InputSize / w, (float)InputSize / h);
        int nw = Math.Max(1, Math.Min(InputSize, (int)Math.Round(w * ratio)));
        int nh = Math.Max(1, Math.Min(InputSize, (int)Math.Round(h * ratio)));
        int left = (InputSize - nw) / 2, top = (InputSize - nh) / 2;

        using var rgb = new Mat();
        Cv2.CvtColor(bgr, rgb, ColorConversionCodes.BGR2RGB);
        using var f32 = new Mat();
        rgb.ConvertTo(f32, MatType.CV_32FC3, 2.0 / 255.0, -1.0);
        using var resized = new Mat();
        Cv2.Resize(f32, resized, new Size(nw, nh), 0, 0, InterpolationFlags.Linear);
        using var padded = new Mat();
        Cv2.CopyMakeBorder(resized, padded, top, InputSize - nh - top, left, InputSize - nw - left, BorderTypes.Constant, new Scalar(0, 0, 0));
        using var blob = CvDnn.BlobFromImage(padded, 1.0, new Size(InputSize, InputSize), new Scalar(0, 0, 0), swapRB: false, crop: false);

        _net.SetInput(blob);
        using var out0 = _net.Forward(_outNames[0]);
        using var out1 = _net.Forward(_outNames[1]);
        if (out0.Empty() || out1.Empty()) return boxes;
        if (out0.Total() < (long)AnchorCount * ValuesPerAnchor || out1.Total() < AnchorCount) return boxes;

        float* d0 = (float*)out0.Data;
        float* d1 = (float*)out1.Data;

        float scale = Math.Max(w, h);
        float padX = left / ratio, padY = top / ratio;
        var rects = new List<Rect2d>();
        var scores = new List<float>();

        for (int i = 0; i < AnchorCount; i++)
        {
            float raw = d1[i];
            float score = 1f / (1f + MathF.Exp(-Math.Clamp(raw, -60f, 60f)));
            if (score < scoreThreshold) continue;

            float* row = d0 + i * ValuesPerAnchor;
            float bx = row[0] / InputSize, by = row[1] / InputSize, bw = row[2] / InputSize, bh = row[3] / InputSize;
            double x1 = (bx - bw / 2f + _anchorX[i]) * scale - padX;
            double y1 = (by - bh / 2f + _anchorY[i]) * scale - padY;
            double x2 = (bx + bw / 2f + _anchorX[i]) * scale - padX;
            double y2 = (by + bh / 2f + _anchorY[i]) * scale - padY;
            x1 = Math.Clamp(x1, 0, w); x2 = Math.Clamp(x2, 0, w);
            y1 = Math.Clamp(y1, 0, h); y2 = Math.Clamp(y2, 0, h);
            double bwPx = x2 - x1, bhPx = y2 - y1;
            if (bwPx < 10 || bhPx < 10) continue;
            rects.Add(new Rect2d(x1, y1, bwPx, bhPx));
            scores.Add(score);
        }

        if (rects.Count == 0) return boxes;
        CvDnn.NMSBoxes(rects, scores, scoreThreshold, 0.35f, out int[] idx, 1f, 0);
        foreach (int id in idx)
        {
            var r = rects[id];
            boxes.Add(new DetectionBox { X = r.X, Y = r.Y, W = r.Width, H = r.Height, Score = scores[id], Kind = "person" });
        }
        boxes.Sort((a, b) => b.Score.CompareTo(a.Score));
        return boxes;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _net.Dispose();
    }
}

/// <summary>轻量剪影算法：帧差 + 轮廓提取运动剪影，并结合 HOG 人形检测（CPU 占用低）</summary>
public sealed class SilhouetteDetector : IDisposable
{
    private readonly HOGDescriptor _hog;
    private Mat? _prevGray;
    private readonly Mat _kernelOpen;
    private readonly Mat _kernelDilate;
    private bool _disposed;

    public SilhouetteDetector()
    {
        _hog = new HOGDescriptor();
        _hog.SetSVMDetector(HOGDescriptor.GetDefaultPeopleDetector());
        _kernelOpen = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        _kernelDilate = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(9, 9));
    }

    public void Reset()
    {
        _prevGray?.Dispose();
        _prevGray = null;
    }

    /// <summary>
    /// 在工作分辨率 BGR 图像上检测。
    /// mask 为工作分辨率区域掩码（255=区域内）。
    /// </summary>
    public List<DetectionBox> Detect(Mat bgr, Mat mask, int sensitivity, bool runHog, out bool personHit)
    {
        var boxes = new List<DetectionBox>();
        personHit = false;
        if (_disposed) return boxes;
        int w = bgr.Width, h = bgr.Height;

        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.GaussianBlur(gray, gray, new Size(5, 5), 0);

        int maskArea = Math.Max(1, Cv2.CountNonZero(mask));
        double minAreaRatio = 0.018 - 0.0155 * (Math.Clamp(sensitivity, 0, 100) / 100.0);
        double minContourArea = Math.Max(80, maskArea * minAreaRatio);

        if (_prevGray != null && _prevGray.Width == w && _prevGray.Height == h)
        {
            using var diff = new Mat();
            Cv2.Absdiff(gray, _prevGray, diff);
            Cv2.Threshold(diff, diff, 22, 255, ThresholdTypes.Binary);
            Cv2.BitwiseAnd(diff, mask, diff);
            Cv2.MorphologyEx(diff, diff, MorphTypes.Open, _kernelOpen);
            Cv2.Dilate(diff, diff, _kernelDilate);
            Cv2.FindContours(diff, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            int added = 0;
            foreach (var c in contours.OrderByDescending(c => Cv2.ContourArea(c)).Take(12))
            {
                double area = Cv2.ContourArea(c);
                if (area < minContourArea) continue;
                var r = Cv2.BoundingRect(c);
                if (r.Width < 8 || r.Height < 8) continue;
                // 中心点必须在监控区域内（多边形外的像素不参与检测）
                int cx = Math.Clamp(r.X + r.Width / 2, 0, w - 1), cy = Math.Clamp(r.Y + r.Height / 2, 0, h - 1);
                if (mask.At<byte>(cy, cx) == 0) continue;
                boxes.Add(new DetectionBox
                {
                    X = r.X, Y = r.Y, W = r.Width, H = r.Height,
                    Score = Math.Min(1.0, area / Math.Max(1.0, maskArea * 0.08)),
                    Kind = "motion"
                });
                if (++added >= 8) break;
            }
        }

        if (runHog && w >= 96 && h >= 64)
        {
            try
            {
                var found = _hog.DetectMultiScale(gray, out double[] weights, 0.0, new Size(8, 8), new Size(8, 8), 1.05, 2);
                for (int i = 0; i < found.Length && i < weights.Length; i++)
                {
                    double weight = weights[i];
                    if (weight < 0.6) continue;
                    var r = found[i];
                    int cx = Math.Clamp(r.X + r.Width / 2, 0, w - 1), cy = Math.Clamp(r.Y + r.Height / 2, 0, h - 1);
                    if (mask.At<byte>(cy, cx) == 0) continue;
                    r = r.Intersect(new Rect(0, 0, w, h));
                    if (r.Width < 20 || r.Height < 32) continue;
                    boxes.Add(new DetectionBox
                    {
                        X = r.X, Y = r.Y, W = r.Width, H = r.Height,
                        Score = Math.Min(1.0, weight / 2.5),
                        Kind = "person"
                    });
                    if (weight >= 0.9) personHit = true;
                }
            }
            catch { }
        }

        _prevGray?.Dispose();
        _prevGray = gray.Clone();
        return boxes;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _prevGray?.Dispose();
        _hog.Dispose();
        _kernelOpen.Dispose();
        _kernelDilate.Dispose();
    }
}

public struct MotionStats
{
    public double ChangedRatio;
    public double BrightnessDelta;
    public bool IsMotion;
    public bool IsLightChange;
}

/// <summary>轻量帧差分析（160px 灰度缩略图，掩码内计算）：运动门控与光线变化抑制</summary>
public sealed class MotionAnalyzer : IDisposable
{
    private const int SmallWidth = 160;
    private Mat? _prevGray;
    private Mat? _maskSmall;

    public void Reset()
    {
        _prevGray?.Dispose();
        _prevGray = null;
    }

    public MotionStats Analyze(Mat bgrWork, Mat maskWork, bool ignoreLightChanges, bool hasPrevFrame)
    {
        var stats = new MotionStats();
        if (!hasPrevFrame) return stats;
        int w = bgrWork.Width, h = bgrWork.Height;
        int sw = Math.Min(SmallWidth, w);
        int sh = Math.Max(1, (int)Math.Round((double)h * sw / w));

        using var small = new Mat();
        Cv2.Resize(bgrWork, small, new Size(sw, sh), 0, 0, InterpolationFlags.Area);
        using var gray = new Mat();
        Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
        if (_maskSmall == null || _maskSmall.Width != sw || _maskSmall.Height != sh)
        {
            _maskSmall?.Dispose();
            _maskSmall = new Mat();
            Cv2.Resize(maskWork, _maskSmall, new Size(sw, sh), 0, 0, InterpolationFlags.Nearest);
        }
        int maskPixels = Math.Max(1, Cv2.CountNonZero(_maskSmall));
        var mean = Cv2.Mean(gray, _maskSmall).Val0;

        if (_prevGray == null || _prevGray.Width != sw || _prevGray.Height != sh)
        {
            _prevGray?.Dispose();
            _prevGray = gray.Clone();
            return stats;
        }

        using var diff = new Mat();
        Cv2.Absdiff(gray, _prevGray, diff);
        Cv2.Threshold(diff, diff, 14, 255, ThresholdTypes.Binary);
        Cv2.BitwiseAnd(diff, _maskSmall, diff);
        int changed = Cv2.CountNonZero(diff);
        stats.ChangedRatio = (double)changed / maskPixels;
        stats.BrightnessDelta = Math.Abs(mean - Cv2.Mean(_prevGray, _maskSmall).Val0);
        stats.IsMotion = stats.ChangedRatio > 0.0022;
        stats.IsLightChange = ignoreLightChanges &&
                              ((stats.ChangedRatio > 0.45 && stats.BrightnessDelta > 6.0) ||
                               (stats.ChangedRatio > 0.3 && stats.BrightnessDelta > 14.0) ||
                               (stats.ChangedRatio > 0.7 && stats.BrightnessDelta > 3.5));

        _prevGray.Dispose();
        _prevGray = gray.Clone();
        return stats;
    }

    public void Dispose()
    {
        _prevGray?.Dispose();
        _maskSmall?.Dispose();
    }
}
