using Guanlan.Services;
using OpenCvSharp;

namespace Guanlan.Core;

public sealed class CameraDeviceInfo
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Display => string.IsNullOrEmpty(Detail) ? Name : $"{Name}（{Detail}）";
}

/// <summary>系统摄像头枚举与打开（OpenCV VideoCapture）</summary>
public static class CameraDevices
{
    public const int TestIndex = -1;
    public const string TestName = "测试画面（无摄像头时体验）";

    public static VideoCapture? TryOpen(int index, int width, int height)
    {
        if (index < 0) return null;
        foreach (var api in new[] { VideoCaptureAPIs.DSHOW, VideoCaptureAPIs.MSMF, VideoCaptureAPIs.ANY })
        {
            VideoCapture? cap = null;
            try
            {
                cap = new VideoCapture(index, api);
                if (!cap.IsOpened()) { cap.Dispose(); continue; }
                if (width > 0) cap.Set(VideoCaptureProperties.FrameWidth, width);
                if (height > 0) cap.Set(VideoCaptureProperties.FrameHeight, height);
                try { cap.Set(VideoCaptureProperties.BufferSize, 1); } catch { }
                return cap;
            }
            catch
            {
                try { cap?.Dispose(); } catch { }
            }
        }
        return null;
    }

    /// <summary>探测本机可用摄像头（阻塞调用，请在后台线程执行）</summary>
    public static List<CameraDeviceInfo> Probe(int maxDevices = 5)
    {
        var list = new List<CameraDeviceInfo>();
        for (int i = 0; i < maxDevices; i++)
        {
            VideoCapture? cap = null;
            try
            {
                cap = TryOpen(i, 640, 480);
                if (cap == null) continue;
                using var frame = new Mat();
                bool ok = false;
                for (int k = 0; k < 6 && !ok; k++)
                {
                    try { if (cap.Read(frame) && !frame.Empty()) ok = true; } catch { }
                }
                if (!ok) continue;
                int w = (int)cap.Get(VideoCaptureProperties.FrameWidth);
                int h = (int)cap.Get(VideoCaptureProperties.FrameHeight);
                list.Add(new CameraDeviceInfo
                {
                    Index = i,
                    Name = $"摄像头 {i + 1}",
                    Detail = w > 0 && h > 0 ? $"{w}×{h}" : "可用"
                });
            }
            catch { }
            finally
            {
                try { cap?.Release(); cap?.Dispose(); } catch { }
            }
        }
        return list;
    }
}

/// <summary>摄像头画面叠加当前系统时间（yyyy-MM-dd HH:mm:ss）；sourceTag 为时间来源简称（NT=网络/设备时间，LT=电脑本地时间）</summary>
public static class CameraOverlay
{
    public static void DrawTimestamp(Mat bgr, DateTime time, string? sourceTag = null)
    {
        if (bgr.Empty()) return;
        try
        {
            string text = time.ToString("yyyy-MM-dd HH:mm:ss");
            if (!string.IsNullOrEmpty(sourceTag)) text += " " + sourceTag;
            int w = bgr.Width, h = bgr.Height;
            double scale = Math.Clamp(w / 1050.0, 0.55, 1.35);
            int thickness = Math.Max(1, (int)Math.Round(scale * 2.0));
            var size = Cv2.GetTextSize(text, HersheyFonts.HersheyDuplex, scale, thickness, out int baseline);
            int pad = Math.Max(6, (int)Math.Round(9 * scale));
            int barW = Math.Min(w, size.Width + pad * 2 + 8);
            int barH = Math.Min(h, size.Height + baseline + pad * 2);
            using (var roi = new Mat(bgr, new Rect(0, 0, barW, barH)))
            {
                using var dark = new Mat(roi.Size(), roi.Type(), new Scalar(0, 0, 0));
                Cv2.AddWeighted(roi, 0.32, dark, 0.68, 0, roi);
            }
            Cv2.PutText(bgr, text, new Point(pad + 2, pad + size.Height), HersheyFonts.HersheyDuplex, scale,
                new Scalar(70, 235, 255), thickness, LineTypes.AntiAlias);
        }
        catch { }
    }
}

/// <summary>无摄像头时使用的测试画面（带移动目标；若 Assets\camera_test_person.png 存在则显示该示例人像）</summary>
public sealed class CameraTestPattern : IDisposable
{
    private Mat? _person;
    private bool _triedPerson;

    public void Render(Mat frame, long frameNo, int width, int height)
    {
        width = Math.Max(160, width); height = Math.Max(120, height);
        if (frame.Empty() || frame.Width != width || frame.Height != height)
            frame.Create(height, width, MatType.CV_8UC3);
        frame.SetTo(new Scalar(42, 38, 34));
        // 简单的教室背景（黑板/地面/课桌）
        Cv2.Rectangle(frame, new Rect(0, (int)(height * 0.72), width, height - (int)(height * 0.72)), new Scalar(56, 50, 46), -1);
        Cv2.Rectangle(frame, new Rect((int)(width * 0.06), (int)(height * 0.12), (int)(width * 0.26), (int)(height * 0.26)), new Scalar(60, 70, 62), -1);
        Cv2.Rectangle(frame, new Rect((int)(width * 0.08), (int)(height * 0.60), (int)(width * 0.20), (int)(height * 0.10)), new Scalar(74, 96, 128), -1);
        Cv2.Rectangle(frame, new Rect((int)(width * 0.70), (int)(height * 0.58), (int)(width * 0.22), (int)(height * 0.12)), new Scalar(74, 96, 128), -1);

        if (TryLoadPerson())
        {
            int th = (int)(height * 0.70);
            int tw = (int)(th * _person!.Width / (double)_person.Height);
            if (tw > width * 0.72) { tw = (int)(width * 0.72); th = (int)(tw * _person.Height / (double)_person.Width); }
            double phase = Math.Sin(frameNo * 0.055);
            int x = (int)((width - tw) / 2.0 + phase * width * 0.12);
            int y = (int)(height * 0.88) - th;
            x = Math.Clamp(x, 0, Math.Max(0, width - tw));
            y = Math.Clamp(y, 0, Math.Max(0, height - th));
            using var resized = new Mat();
            Cv2.Resize(_person, resized, new Size(tw, th), 0, 0, InterpolationFlags.Area);
            using var roi = new Mat(frame, new Rect(x, y, Math.Min(tw, width - x), Math.Min(th, height - y)));
            if (roi.Width == resized.Width && roi.Height == resized.Height) resized.CopyTo(roi);
        }
        else
        {
            // 三个来回移动的方块，用于验证移动侦测/抓拍/录像
            double t = frameNo * 0.045;
            for (int i = 0; i < 3; i++)
            {
                int bw = (int)(width * 0.09), bh = (int)(height * 0.28);
                double p = Math.Sin(t + i * 1.7);
                int bx = Math.Clamp((int)((width - bw) * (0.5 + 0.42 * p)), 0, Math.Max(0, width - bw));
                int by = Math.Clamp((int)(height * (0.40 + 0.08 * i)), 0, Math.Max(0, height - bh));
                var col = i == 0 ? new Scalar(235, 235, 235) : (i == 1 ? new Scalar(120, 200, 250) : new Scalar(140, 230, 160));
                Cv2.Rectangle(frame, new Rect(bx, by, bw, bh), col, -1);
                Cv2.Rectangle(frame, new Rect(bx, by, bw, bh), new Scalar(40, 40, 40), 2);
            }
        }
        Cv2.PutText(frame, "TEST CAMERA  frame " + frameNo, new Point(16, height - 16), HersheyFonts.HersheySimplex,
            Math.Max(0.45, width / 1400.0), new Scalar(205, 205, 205), 1, LineTypes.AntiAlias);
    }

    private bool TryLoadPerson()
    {
        if (_triedPerson) return _person != null;
        _triedPerson = true;
        try
        {
            string p = Path.Combine(AppPaths.AssetsDir, "camera_test_person.png");
            if (File.Exists(p))
            {
                _person = Cv2.ImRead(p, ImreadModes.Color);
                if (_person != null && _person.Empty()) { _person.Dispose(); _person = null; }
            }
        }
        catch { _person = null; }
        return _person != null;
    }

    public void Dispose()
    {
        try { _person?.Dispose(); } catch { }
        _person = null;
    }
}
