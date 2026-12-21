using System.Runtime.InteropServices;
using OpenCvSharp;

namespace Guanlan.Core;

/// <summary>摄像头低照度增强（软件夜视增强）：Gamma 提亮 + LAB 空间 CLAHE 局部对比度增强。仅提升暗光可见度，不采集新光线。</summary>
public static class LowLightEnhancer
{
    /// <summary>计算画面平均亮度（0–255，越小越暗）</summary>
    public static double MeanLuma(Mat bgr)
    {
        try
        {
            using var gray = new Mat();
            Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
            using var small = new Mat();
            Cv2.Resize(gray, small, new Size(32, 18), 0, 0, InterpolationFlags.Area);
            return Cv2.Mean(small).Val0;
        }
        catch { return 128; }
    }

    public static void Apply(Mat bgr, int strength)
    {
        if (bgr.Empty()) return;
        int str = Math.Clamp(strength <= 0 ? 60 : strength, 10, 100);
        double s = str / 100.0;
        try
        {
            double mean = MeanLuma(bgr);
            // 几乎纯黑的画面（镜头被遮挡/关闭）不做增强，避免把全黑放大成灰雾
            if (mean < 1.5) return;
            double darkness = Math.Clamp(1.0 - mean / 255.0, 0.0, 1.0);
            // 越暗、强度越高，Gamma 越小（提亮越明显），限制在 0.35–1.0 之间避免过度发灰
            double gamma = Math.Clamp(1.0 - 0.60 * s * (0.40 + 0.60 * darkness), 0.35, 1.0);
            if (gamma < 0.995)
            {
                var lut = new byte[256];
                for (int i = 0; i < 256; i++)
                    lut[i] = (byte)Math.Clamp((int)Math.Round(255.0 * Math.Pow(i / 255.0, gamma)), 0, 255);
                using var lutMat = new Mat(1, 256, MatType.CV_8UC1);
                Marshal.Copy(lut, 0, lutMat.Data, 256);
                Cv2.LUT(bgr, lutMat, bgr);
            }
            // LAB 空间对亮度通道做 CLAHE，增强暗部细节
            using var lab = new Mat();
            Cv2.CvtColor(bgr, lab, ColorConversionCodes.BGR2Lab);
            var ch = Cv2.Split(lab);
            try
            {
                using var clahe = Cv2.CreateCLAHE(1.2 + 2.0 * s, new Size(8, 8));
                clahe.Apply(ch[0], ch[0]);
                Cv2.Merge(ch, lab);
                Cv2.CvtColor(lab, bgr, ColorConversionCodes.Lab2BGR);
            }
            finally
            {
                foreach (var c in ch) c.Dispose();
            }
        }
        catch { }
    }
}
