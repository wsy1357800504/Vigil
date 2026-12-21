using Guanlan.Models;
using OpenCvSharp;

namespace Guanlan.Core;

/// <summary>保存前对隐私遮挡区域打黑块或马赛克（不影响检测与预览）</summary>
public static class PrivacyRedactor
{
    /// <summary>对 BGR 图像应用一个隐私区域；offsetX/offsetY 为该图像左上角对应的屏幕坐标</summary>
    public static void Apply(Mat bgr, MonitorRegion region, double offsetX, double offsetY, bool mosaic)
    {
        if (bgr.Empty() || region == null || !region.IsValid) return;
        int iw = bgr.Width, ih = bgr.Height;
        try
        {
            using var mask = new Mat(ih, iw, MatType.CV_8UC1, new Scalar(0));
            bool any = false;
            if (region.Shape == RegionShape.Polygon && region.Points != null && region.Points.Count >= 3)
            {
                var pts = new List<Point>();
                foreach (var p in region.Points)
                {
                    double x = p.X - offsetX, y = p.Y - offsetY;
                    if (x < -20000 || x > 20000 || y < -20000 || y > 20000) continue;
                    pts.Add(new Point((int)Math.Round(x), (int)Math.Round(y)));
                }
                if (pts.Count >= 3)
                {
                    Cv2.FillPoly(mask, new[] { pts.ToArray() }, new Scalar(255));
                    any = Cv2.CountNonZero(mask) > 0;
                }
            }
            else
            {
                double x1 = region.X - offsetX, y1 = region.Y - offsetY;
                double x2 = x1 + region.W, y2 = y1 + region.H;
                int rx1 = (int)Math.Round(Math.Max(0, x1)), ry1 = (int)Math.Round(Math.Max(0, y1));
                int rx2 = (int)Math.Round(Math.Min(iw, x2)), ry2 = (int)Math.Round(Math.Min(ih, y2));
                if (rx2 - rx1 >= 1 && ry2 - ry1 >= 1)
                {
                    Cv2.Rectangle(mask, new Rect(rx1, ry1, rx2 - rx1, ry2 - ry1), new Scalar(255), -1);
                    any = true;
                }
            }
            if (!any) return;

            if (mosaic)
            {
                int block = Math.Max(6, (int)Math.Round(Math.Min(iw, ih) * 0.035));
                int sw = Math.Max(1, iw / block), sh = Math.Max(1, ih / block);
                using var small = new Mat();
                using var pixel = new Mat();
                Cv2.Resize(bgr, small, new Size(sw, sh), 0, 0, InterpolationFlags.Area);
                Cv2.Resize(small, pixel, new Size(iw, ih), 0, 0, InterpolationFlags.Nearest);
                pixel.CopyTo(bgr, mask);
            }
            else
            {
                bgr.SetTo(new Scalar(12, 12, 12), mask);
            }
        }
        catch { }
    }

    /// <summary>依次应用任务的全部隐私遮挡区域</summary>
    public static void ApplyAll(MonitorTask task, Mat bgr, double offsetX, double offsetY)
    {
        if (task.PrivacyRegions == null || task.PrivacyRegions.Count == 0) return;
        foreach (var r in task.PrivacyRegions)
        {
            if (r != null && r.IsValid) Apply(bgr, r, offsetX, offsetY, task.PrivacyMosaic);
        }
    }
}
