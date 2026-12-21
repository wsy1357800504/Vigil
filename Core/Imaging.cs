using Guanlan.Models;
using Guanlan.Services;
using OpenCvSharp;

namespace Guanlan.Core;

public static class Imaging
{
    /// <summary>BGRA 字节数组（GDI 截图，Alpha 通常为 0）转 3 通道 BGR Mat</summary>
    public static Mat BgraToBgr(byte[] bgra, int w, int h)
    {
        using var m4 = Mat.FromPixelData(h, w, MatType.CV_8UC4, bgra, w * 4L);
        var bgr = new Mat();
        Cv2.CvtColor(m4, bgr, ColorConversionCodes.BGRA2BGR);
        return bgr;
    }

    /// <summary>BGR Mat 转预览用 BGRA 字节（Alpha=255）</summary>
    public static byte[] BgrToBgraBytes(Mat bgr, int maxW, int maxH, out int outW, out int outH)
    {
        Mat src = bgr;
        Mat? resized = null;
        try
        {
            double scale = Math.Min(1.0, Math.Min((double)maxW / bgr.Width, (double)maxH / bgr.Height));
            if (scale < 0.999)
            {
                resized = new Mat();
                Cv2.Resize(bgr, resized, new Size((int)Math.Round(bgr.Width * scale), (int)Math.Round(bgr.Height * scale)), 0, 0, InterpolationFlags.Area);
                src = resized;
            }
            outW = src.Width; outH = src.Height;
            using var bgra = new Mat();
            Cv2.CvtColor(src, bgra, ColorConversionCodes.BGR2BGRA);
            var bytes = new byte[outW * outH * 4];
            System.Runtime.InteropServices.Marshal.Copy(bgra.Data, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { resized?.Dispose(); }
    }

    /// <summary>以 PNG 编码写文件（使用字节写入，支持中文路径）</summary>
    public static void SavePng(Mat mat, string path)
    {
        Cv2.ImEncode(".png", mat, out byte[] buf);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, buf);
        SecureFiles.ProtectInPlace(path);
    }

    public static void SaveJpg(Mat mat, string path, int quality = 88)
    {
        Cv2.ImEncode(".jpg", mat, out byte[] buf, new[] { (int)ImwriteFlags.JpegQuality, quality });
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, buf);
        SecureFiles.ProtectInPlace(path);
    }

    public static Mat? LoadImage(string path, int maxWidth = 0)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var mat = Cv2.ImDecode(SecureFiles.ReadAllBytes(path), ImreadModes.Color);
            if (mat.Empty()) { mat.Dispose(); return null; }
            if (maxWidth > 0 && mat.Width > maxWidth)
            {
                var resized = new Mat();
                double s = (double)maxWidth / mat.Width;
                Cv2.Resize(mat, resized, new Size(maxWidth, (int)Math.Round(mat.Height * s)), 0, 0, InterpolationFlags.Area);
                mat.Dispose();
                return resized;
            }
            return mat;
        }
        catch { return null; }
    }
}

public static class RegionMask
{
    /// <summary>生成区域掩码：区域内 255，区域外 0（尺寸为 w×h，对应区域外接矩形按 scale 缩放后的坐标系）</summary>
    public static Mat Build(MonitorRegion region, int w, int h)
    {
        var mask = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        if (region.Shape == RegionShape.Rectangle || region.Points.Count < 3)
        {
            mask.SetTo(Scalar.All(255));
            return mask;
        }
        int rx = region.X, ry = region.Y;
        if (w <= 0 || h <= 0 || region.W <= 0 || region.H <= 0) return mask;
        double sx = (double)w / region.W, sy = (double)h / region.H;
        var pts = region.Points.Select(p => new Point((int)Math.Round((p.X - rx) * sx), (int)Math.Round((p.Y - ry) * sy))).ToArray();
        Cv2.FillPoly(mask, new[] { pts }, Scalar.All(255));
        return mask;
    }

    /// <summary>屏幕坐标点是否位于监控区域内（多边形按射线法判断）</summary>
    public static bool Contains(MonitorRegion region, double screenX, double screenY)
    {
        if (region.Shape == RegionShape.Rectangle || region.Points.Count < 3)
            return screenX >= region.X && screenX <= region.X + region.W && screenY >= region.Y && screenY <= region.Y + region.H;

        bool inside = false;
        var pts = region.Points;
        for (int i = 0, j = pts.Count - 1; i < pts.Count; j = i++)
        {
            double xi = pts[i].X, yi = pts[i].Y, xj = pts[j].X, yj = pts[j].Y;
            bool intersect = ((yi > screenY) != (yj > screenY)) &&
                             (screenX < (xj - xi) * (screenY - yi) / (yj - yi + 1e-12) + xi);
            if (intersect) inside = !inside;
        }
        return inside;
    }
}
