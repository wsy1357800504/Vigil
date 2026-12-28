using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Guanlan.Models;
using Guanlan.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace Guanlan.UI;

public static class Ui
{
    public static SolidColorBrush Brush(byte r, byte g, byte b, byte a = 255) => new(Color.FromArgb(a, r, g, b));

    /// <summary>创建一行超链接文本（代码构建弹窗内容用），点击以系统默认方式打开</summary>
    public static HyperlinkButton LinkText(string url, string text, Action<string>? onClick = null)
    {
        var b = new HyperlinkButton
        {
            Content = text,
            NavigateUri = new Uri(url),
            FontSize = 12.5,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        b.Click += (_, _) => onClick?.Invoke(url);
        return b;
    }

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
        // 原地修改画刷颜色（不替换画刷对象）：已构建的二级窗口（如实时预览窗口）持有的画刷引用会同步更新
        if (light)
        {
            _good.Color = Color.FromArgb(255, 22, 163, 74);
            _warn.Color = Color.FromArgb(255, 217, 119, 6);
            _bad.Color = Color.FromArgb(255, 220, 38, 38);
            _muted.Color = Color.FromArgb(255, 100, 116, 139);
            _soft.Color = Color.FromArgb(255, 51, 65, 85);
            _light.Color = Color.FromArgb(255, 15, 23, 42);
            _accent.Color = Color.FromArgb(255, 2, 132, 199);
            _grayDot.Color = Color.FromArgb(255, 148, 163, 184);
            _subtleFill.Color = Color.FromArgb(14, 15, 23, 42);
            _subtleBorder.Color = Color.FromArgb(30, 15, 23, 42);
        }
        else
        {
            _good.Color = Color.FromArgb(255, 74, 222, 128);
            _warn.Color = Color.FromArgb(255, 251, 191, 36);
            _bad.Color = Color.FromArgb(255, 248, 113, 113);
            _muted.Color = Color.FromArgb(255, 148, 163, 184);
            _soft.Color = Color.FromArgb(255, 203, 213, 225);
            _light.Color = Color.FromArgb(255, 241, 245, 249);
            _accent.Color = Color.FromArgb(255, 56, 189, 248);
            _grayDot.Color = Color.FromArgb(255, 100, 116, 139);
            _subtleFill.Color = Color.FromArgb(22, 255, 255, 255);
            _subtleBorder.Color = Color.FromArgb(28, 255, 255, 255);
        }
    }

    /// <summary>当前应用主题（深色 / 浅色），供二级窗口与对话框显式设置 RequestedTheme，避免跟随系统而与主窗口不一致</summary>
    public static ElementTheme DialogTheme => App.Instance?.PreferredTheme ?? ElementTheme.Dark;

    /// <summary>为对话框设置与主窗口一致的主题（ContentDialog 位于独立弹出层，不会自动继承主窗口元素的 RequestedTheme）</summary>
    public static T Themed<T>(this T dialog) where T : ContentDialog
    {
        try { dialog.RequestedTheme = DialogTheme; } catch { }
        return dialog;
    }

    /// <summary>对话框遮罩颜色：半透明黑色（30%）</summary>
    private static readonly SolidColorBrush DialogDimBrush = new(Color.FromArgb(0x4D, 0, 0, 0));

    /// <summary>以与主窗口一致的主题显示对话框（自动补齐 XamlRoot 与 RequestedTheme，并统一背景遮罩为半透明黑色）</summary>
    public static async Task<ContentDialogResult> ShowThemedAsync(this ContentDialog dialog, XamlRoot? xamlRoot = null)
    {
        try
        {
            if (xamlRoot != null) dialog.XamlRoot = xamlRoot;
            if (dialog.XamlRoot == null) dialog.XamlRoot = App.Instance?.MainWindow?.Content?.XamlRoot;
            dialog.RequestedTheme = DialogTheme;
            dialog.Resources["ContentDialogSmokeFill"] = DialogDimBrush;
            dialog.Resources["ContentDialogDimmingThemeBrush"] = DialogDimBrush;
        }
        catch { }
        dialog.Opened += (_, _) => ApplyDialogDimming(dialog);
        return await dialog.ShowAsync();
    }

    /// <summary>开启「课表值守（除上课外全时段）」后的提示弹窗：建议搭配 ClassIsland 集控使用</summary>
    public static async Task ShowTimetableDutyHintAsync(Page page)
    {
        try
        {
            var dlg = new ContentDialog
            {
                Title = "课表值守（除上课外全时段）已开启",
                Content = "本任务将依据本机 ClassIsland 课表自动启停：上课（含每节课开始前提前停止的分钟数）暂停监控，课间与放学（最后一节课结束后延迟设定分钟数）自动值守；未检测到课表或当日无课时全天监控。\n\n此功能建议搭配 ClassIsland 集控使用，以确保教室端课表数据准确、统一；未部署集控时，请确认教室电脑上的 ClassIsland 课表为最新。",
                PrimaryButtonText = "知道了",
            }.Themed();
            dlg.Resources["ContentDialogSmokeFill"] = DialogDimBrush;
            dlg.Resources["ContentDialogDimmingThemeBrush"] = DialogDimBrush;
            dlg.Opened += (_, _) => ApplyDialogDimming(dlg);
            dlg.XamlRoot ??= page.XamlRoot ?? App.Instance?.MainWindow?.Content?.XamlRoot;
            await dlg.ShowAsync();
        }
        catch { }
    }

    /// <summary>
    /// WinUI 3 的 ContentDialog 弹出层在对话框尺寸较大时会额外放置一层浅色遮罩（#99FFFFFF），
    /// 在深色主题下会把主窗口遮成灰白色。这里在对话框打开后把弹出层中的遮罩矩形统一改为半透明黑色，
    /// 使深色 / 浅色主题下对话框外的背景都自然压暗。
    /// </summary>
    private static void ApplyDialogDimming(ContentDialog dialog)
    {
        try
        {
            if (VisualTreeHelper.GetParent(dialog) is not Panel host) return;
            foreach (var child in host.Children)
            {
                if (child is Microsoft.UI.Xaml.Shapes.Rectangle r && r.Fill is SolidColorBrush b && b.Color.A > 0
                    && b.Color.R > 0x80 && b.Color.G > 0x80 && b.Color.B > 0x80)
                {
                    r.Fill = DialogDimBrush;
                }
            }
        }
        catch { }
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

/// <summary>
/// 实时预览帧显示绑定器：双缓冲 WriteableBitmap，每帧写入当前未显示的“后台”位图后再切换 Image.Source，
/// 避免在正在显示的位图上原地改写（与界面合成线程竞争）导致的画面撕裂、半帧、花屏。
/// </summary>
public sealed class PreviewImageBinder
{
    private readonly Image _image;
    private readonly WriteableBitmap?[] _buffers = new WriteableBitmap?[2];
    private int _front = -1;
    private int _w, _h;
    private PreviewFrame? _last;

    public PreviewImageBinder(Image image) { _image = image; }

    public bool Update(PreviewFrame? pf)
    {
        if (pf == null || pf.Bgra.Length == 0) return false;
        if (ReferenceEquals(pf, _last)) return false;
        int w = pf.Width, h = pf.Height;
        int n = Math.Min(pf.Bgra.Length, w * h * 4);
        if (w <= 0 || h <= 0 || n <= 0) return false;
        _last = pf;
        try
        {
            if (_front < 0 || _w != w || _h != h || _buffers[_front] == null)
            {
                // 首次显示或尺寸变化：先解绑旧位图，新建缓冲并写入后再显示
                _image.Source = null;
                _w = w; _h = h;
                _buffers[0] = new WriteableBitmap(w, h);
                _buffers[1] = null;
                using (var s = _buffers[0]!.PixelBuffer.AsStream()) s.Write(pf.Bgra, 0, n);
                _image.Source = _buffers[0];
                _front = 0;
                return true;
            }
            int back = 1 - _front;
            var wb = _buffers[back];
            if (wb == null || wb.PixelWidth != w || wb.PixelHeight != h)
            {
                wb = new WriteableBitmap(w, h);
                _buffers[back] = wb;
            }
            using (var s = wb.PixelBuffer.AsStream()) s.Write(pf.Bgra, 0, n);
            wb.Invalidate();
            _image.Source = wb;
            _front = back;
            return true;
        }
        catch { return false; }
    }
}
