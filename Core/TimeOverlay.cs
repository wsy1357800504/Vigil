using Guanlan.Models;
using OpenCvSharp;

namespace Guanlan.Core;

/// <summary>时间条样式（按任务配置）</summary>
public sealed class TimeStripStyle
{
    public TimeStripLayout Layout { get; init; } = TimeStripLayout.TopAppend;
    public int HeightPercent { get; init; } = 16;
    /// <summary>BGR 背景色</summary>
    public Scalar Background { get; init; } = new(8, 14, 24);
}

/// <summary>把时间区域画面作为“时间条”合并到截图/视频（支持顶部/底部、附加/叠加、高度比例与背景色）</summary>
public static class TimeOverlay
{
    private static readonly Scalar Divider = new(90, 70, 40);

    public static TimeStripStyle StyleFor(MonitorTask task) => new()
    {
        Layout = task.TimeStripLayout,
        HeightPercent = Math.Clamp(task.TimeStripHeightPercent <= 0 ? 16 : task.TimeStripHeightPercent, 5, 40),
        Background = ParseColor(task.TimeStripColor)
    };

    /// <summary>解析 #RRGGBB 颜色为 BGR Scalar；无效时回退默认深蓝黑 #0B1220</summary>
    public static Scalar ParseColor(string? hex)
    {
        var fallback = new Scalar(8, 14, 24);
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        var s = hex.Trim().TrimStart('#');
        if (s.Length != 6 || !int.TryParse(s, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int v))
            return fallback;
        int r = (v >> 16) & 0xFF, g = (v >> 8) & 0xFF, b = v & 0xFF;
        return new Scalar(b, g, r);
    }

    public static bool IsAppend(TimeStripLayout layout) => layout is TimeStripLayout.TopAppend or TimeStripLayout.BottomAppend;
    public static bool IsTop(TimeStripLayout layout) => layout is TimeStripLayout.TopAppend or TimeStripLayout.TopOverlay;

    /// <summary>截图时间条高度：原图高度的百分比（5–40%），限制在 20–220 像素</summary>
    public static int StripHeightFor(int baseHeight, int percent) =>
        Math.Clamp((int)Math.Round(baseHeight * Math.Clamp(percent, 5, 40) / 100.0), 20, 220);

    /// <summary>视频时间条高度（偶数，便于 MP4 编码）</summary>
    public static int EvenStripHeightFor(int baseHeight, int percent)
    {
        int h = StripHeightFor(baseHeight, percent);
        if ((h & 1) != 0) h++;
        return Math.Max(20, Math.Min(220, h));
    }

    /// <summary>在画布指定位置绘制时间条：背景色 + 居中放大的时间画面 + 分隔线</summary>
    public static void DrawStripBgr(Mat canvas, Mat timeCrop, int y, int width, int stripH, Scalar background)
    {
        if (timeCrop.Empty() || stripH <= 0 || width <= 0) return;
        using (var strip = new Mat(canvas, new Rect(0, y, width, stripH)))
            strip.SetTo(background);

        double scale = Math.Min((double)stripH / timeCrop.Height, (double)width / timeCrop.Width);
        int dw = Math.Clamp((int)Math.Round(timeCrop.Width * scale), 1, width);
        int dh = Math.Clamp((int)Math.Round(timeCrop.Height * scale), 1, stripH);
        using var resized = new Mat();
        Cv2.Resize(timeCrop, resized, new Size(dw, dh), 0, 0,
            scale > 1.05 ? InterpolationFlags.Cubic : InterpolationFlags.Area);
        int x = Math.Max(0, (width - dw) / 2);
        int yy = y + Math.Max(0, (stripH - dh) / 2);
        using (var roi = new Mat(canvas, new Rect(x, yy, dw, dh)))
            resized.CopyTo(roi);

        int lineH = Math.Min(2, stripH);
        if (lineH > 0)
        {
            using var line = new Mat(canvas, new Rect(0, y + stripH - lineH, width, lineH));
            line.SetTo(Divider);
        }
    }

    /// <summary>BGR 画面 + 时间条（根据样式附加或叠加）→ 新图像。timeCrop 为空时返回原图副本</summary>
    public static Mat ApplyBgr(Mat baseBgr, Mat? timeCrop, TimeStripStyle style)
    {
        int w = baseBgr.Width, h = baseBgr.Height;
        if (timeCrop == null || timeCrop.Empty()) return baseBgr.Clone();
        int stripH = StripHeightFor(h, style.HeightPercent);
        bool top = IsTop(style.Layout);
        if (IsAppend(style.Layout))
        {
            var result = new Mat(h + stripH, w, MatType.CV_8UC3, style.Background);
            int baseY = top ? stripH : 0;
            using (var bottom = new Mat(result, new Rect(0, baseY, w, h)))
                baseBgr.CopyTo(bottom);
            DrawStripBgr(result, timeCrop, top ? 0 : h, w, stripH, style.Background);
            return result;
        }
        else
        {
            var result = baseBgr.Clone();
            DrawStripBgr(result, timeCrop, top ? 0 : Math.Max(0, h - stripH), w, stripH, style.Background);
            return result;
        }
    }

    private static void DrawStripOnBgra(Mat bgraCanvas, Mat timeCrop, int y, int width, int stripH, Scalar background)
    {
        using var topBgr = new Mat(stripH, width, MatType.CV_8UC3, background);
        DrawStripBgr(topBgr, timeCrop, 0, width, stripH, background);
        using var topBgra = new Mat();
        Cv2.CvtColor(topBgr, topBgra, ColorConversionCodes.BGR2BGRA);
        using var roi = new Mat(bgraCanvas, new Rect(0, y, width, stripH));
        topBgra.CopyTo(roi);
    }

    /// <summary>多边形区域截图（区域外透明）+ 时间条 → BGRA 图像；时间条附加时为不透明，叠加时覆盖对应区域</summary>
    public static Mat ApplyPolygonBgra(Mat baseBgr, Mat? maskFull, Mat? timeCrop, TimeStripStyle style)
    {
        int w = baseBgr.Width, h = baseBgr.Height;
        using var bgra = new Mat();
        Cv2.CvtColor(baseBgr, bgra, ColorConversionCodes.BGR2BGRA);
        if (maskFull != null)
        {
            var ch = Cv2.Split(bgra);
            ch[3].Dispose();
            ch[3] = maskFull.Clone();
            Cv2.Merge(ch, bgra);
            foreach (var c in ch) c.Dispose();
        }
        if (timeCrop == null || timeCrop.Empty()) return bgra.Clone();
        int stripH = StripHeightFor(h, style.HeightPercent);
        bool top = IsTop(style.Layout);
        if (IsAppend(style.Layout))
        {
            var bg = style.Background;
            var result = new Mat(h + stripH, w, MatType.CV_8UC4, new Scalar(bg.Val0, bg.Val1, bg.Val2, 255));
            int baseY = top ? stripH : 0;
            using (var bottom = new Mat(result, new Rect(0, baseY, w, h)))
                bgra.CopyTo(bottom);
            DrawStripOnBgra(result, timeCrop, top ? 0 : h, w, stripH, style.Background);
            return result;
        }
        else
        {
            var result = bgra.Clone();
            DrawStripOnBgra(result, timeCrop, top ? 0 : Math.Max(0, h - stripH), w, stripH, style.Background);
            return result;
        }
    }

    /// <summary>把缩放后的视频帧与预处理好的时间条字节（BGR，vw×stripH）合成为最终视频帧</summary>
    public static Mat ComposeVideoFrame(Mat smallFrame, byte[]? strip, int vw, int vh, int stripH, bool append, bool top, Scalar background)
    {
        if (stripH <= 0) return smallFrame.Clone();
        bool hasStrip = strip != null && strip.Length >= vw * stripH * 3;
        int stripY;
        Mat result;
        if (append)
        {
            result = new Mat(vh + stripH, vw, MatType.CV_8UC3, background);
            int frameY = top ? stripH : 0;
            using (var bottom = new Mat(result, new Rect(0, frameY, vw, vh)))
                smallFrame.CopyTo(bottom);
            stripY = top ? 0 : vh;
        }
        else
        {
            result = smallFrame.Clone();
            stripY = top ? 0 : Math.Max(0, vh - stripH);
        }
        if (hasStrip)
        {
            using var stripMat = Mat.FromPixelData(stripH, vw, MatType.CV_8UC3, strip!, vw * 3L);
            using var dst = new Mat(result, new Rect(0, stripY, vw, stripH));
            stripMat.CopyTo(dst);
        }
        return result;
    }

    /// <summary>把已截取的时间区域画面做成宽 vw、高 stripH 的时间条字节（BGR）</summary>
    public static byte[]? BuildVideoStripFromCrop(Mat crop, int vw, int stripH, Scalar background)
    {
        if (crop.Empty() || stripH <= 0 || vw <= 1) return null;
        try
        {
            using var strip = new Mat(stripH, vw, MatType.CV_8UC3, background);
            DrawStripBgr(strip, crop, 0, vw, stripH, background);
            var buf = new byte[vw * stripH * 3];
            System.Runtime.InteropServices.Marshal.Copy(strip.Data, buf, 0, buf.Length);
            return buf;
        }
        catch { return null; }
    }
}
