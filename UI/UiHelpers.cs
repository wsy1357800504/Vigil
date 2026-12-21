using System.Diagnostics;
using System.IO;
using Guanlan.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace Guanlan.UI;

public static class Ui
{
    public static SolidColorBrush Brush(byte r, byte g, byte b, byte a = 255) => new(Color.FromArgb(a, r, g, b));

    // 当前主题调色板（由 App.ApplyThemeFlags / SetLight 更新；代码创建的元素在页面重建后使用新配色）
    private static bool _isLight;
    private static SolidColorBrush _good = Brush(74, 222, 128);
    private static SolidColorBrush _warn = Brush(251, 191, 36);
    private static SolidColorBrush _bad = Brush(248, 113, 113);
    private static SolidColorBrush _muted = Brush(148, 163, 184);
    private static SolidColorBrush _soft = Brush(203, 213, 225);
    private static SolidColorBrush _light = Brush(241, 245, 249);
    private static SolidColorBrush _accent = Brush(56, 189, 248);
    private static SolidColorBrush _grayDot = Brush(100, 116, 139);
    private static SolidColorBrush _subtleFill = Brush(255, 255, 255, 22);
    private static SolidColorBrush _subtleBorder = Brush(255, 255, 255, 28);

    public static bool IsLightTheme => _isLight;
    public static SolidColorBrush Good => _good;
    public static SolidColorBrush Warn => _warn;
    public static SolidColorBrush Bad => _bad;
    public static SolidColorBrush Muted => _muted;
    public static SolidColorBrush Soft => _soft;
    public static SolidColorBrush Light => _light;
    public static SolidColorBrush Accent => _accent;
    public static SolidColorBrush GrayDot => _grayDot;
    /// <summary>主题适配的浅色填充（如标签背景、编辑器时间段卡片背景）</summary>
    public static SolidColorBrush SubtleFill => _subtleFill;
    /// <summary>主题适配的浅色描边</summary>
    public static SolidColorBrush SubtleBorder => _subtleBorder;

    public static void SetLight(bool light)
    {
        if (_isLight == light) return;
        _isLight = light;
        if (light)
        {
            _good = Brush(22, 163, 74);
            _warn = Brush(217, 119, 6);
            _bad = Brush(220, 38, 38);
            _muted = Brush(100, 116, 139);
            _soft = Brush(51, 65, 85);
            _light = Brush(15, 23, 42);
            _accent = Brush(2, 132, 199);
            _grayDot = Brush(148, 163, 184);
            _subtleFill = Brush(15, 23, 42, 14);
            _subtleBorder = Brush(15, 23, 42, 30);
        }
        else
        {
            _good = Brush(74, 222, 128);
            _warn = Brush(251, 191, 36);
            _bad = Brush(248, 113, 113);
            _muted = Brush(148, 163, 184);
            _soft = Brush(203, 213, 225);
            _light = Brush(241, 245, 249);
            _accent = Brush(56, 189, 248);
            _grayDot = Brush(100, 116, 139);
            _subtleFill = Brush(255, 255, 255, 22);
            _subtleBorder = Brush(255, 255, 255, 28);
        }
    }

    public static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    public static BitmapImage? LoadBitmap(string absPath, int decodeWidth = 0)
    {
        try
        {
            if (string.IsNullOrEmpty(absPath) || !File.Exists(absPath)) return null;
            if (SecurityService.IsEnabled && VaultCrypto.HasMagic(absPath))
            {
                var enc = new BitmapImage();
                if (decodeWidth > 0) enc.DecodePixelWidth = decodeWidth;
                _ = FillEncryptedBitmapAsync(enc, absPath);
                return enc;
            }
            var bmp = new BitmapImage { UriSource = new Uri(Path.GetFullPath(absPath)) };
            if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
            return bmp;
        }
        catch { return null; }
    }

    private static async Task FillEncryptedBitmapAsync(BitmapImage bmp, string absPath)
    {
        try
        {
            byte[] bytes = SecureFiles.ReadAllBytes(absPath);
            using var ras = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            using (var dw = new Windows.Storage.Streams.DataWriter(ras.GetOutputStreamAt(0)))
            {
                dw.WriteBytes(bytes);
                await dw.StoreAsync();
                await dw.FlushAsync();
                dw.DetachStream();
            }
            ras.Seek(0);
            await bmp.SetSourceAsync(ras);
        }
        catch { }
    }

    public static void OpenInExplorer(string absPath)
    {
        try
        {
            if (!string.IsNullOrEmpty(absPath) && File.Exists(absPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{absPath}\"") { UseShellExecute = true });
                return;
            }
            string? dir = null;
            if (!string.IsNullOrEmpty(absPath))
            {
                if (Directory.Exists(absPath)) dir = absPath;
                else dir = Path.GetDirectoryName(absPath);
            }
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
                return;
            }
            if (!string.IsNullOrEmpty(dir))
            {
                var parent = Path.GetDirectoryName(dir);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{parent}\"") { UseShellExecute = true });
            }
        }
        catch { }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024 / 1024:F2} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / 1024.0 / 1024:F1} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }
}
