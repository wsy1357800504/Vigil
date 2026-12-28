using Guanlan.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace Guanlan.UI;

/// <summary>退出软件 / 卸载验证对话框：复用应用锁凭据（密码 / 个人恢复密钥 / 开发者验证器 TOTP 任选其一）</summary>
public static class ExitGuardDialog
{
    public static async Task<bool> VerifyAsync(XamlRoot? xamlRoot, string action)
    {
        if (xamlRoot == null) return false;
        var pwd = new PasswordBox { Header = "应用密码", PlaceholderText = "输入当前应用密码（如使用密码验证）" };
        var rec = new TextBox { Header = "恢复密钥", PlaceholderText = "个人恢复密钥或开发者恢复密钥（25 位，可忽略大小写/空格/连字符）" };
        var totp = new TextBox { Header = "开发者验证器一次性验证码", PlaceholderText = "6 位数字（TOTP）", MaxLength = 6 };
        var err = new TextBlock { Foreground = Ui.Bad, FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var panel = new StackPanel { Spacing = 8, MinWidth = 380 };
        panel.Children.Add(new TextBlock
        {
            Text = $"为保护监控数据，{action}需要验证身份。请任选一种方式填写（密码 / 个人恢复密钥 / 开发者验证器 TOTP）：",
            FontSize = 12.5, Foreground = Ui.Soft, TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(pwd);
        panel.Children.Add(rec);
        panel.Children.Add(totp);
        panel.Children.Add(err);
        panel.Children.Add(new TextBlock
        {
            Text = "如无法验证，请联系开发者：QQ 18065868，手机 15160487503（紧急时使用）。",
            FontSize = 11.5, Foreground = Ui.Soft, TextWrapping = TextWrapping.Wrap
        });
        bool ok = false;
        var dlg = new ContentDialog
        {
            XamlRoot = xamlRoot, Title = action + " · 身份验证",
            PrimaryButtonText = "验证", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary,
            Content = panel
        };
        dlg.PrimaryButtonClick += (_, args) =>
        {
            err.Visibility = Visibility.Collapsed;
            string p = pwd.Password ?? "", r = (rec.Text ?? "").Trim(), t = (totp.Text ?? "").Trim();
            if (p.Length == 0 && r.Length == 0 && t.Length == 0)
            {
                args.Cancel = true;
                err.Text = "请输入应用密码、恢复密钥或开发者验证码。";
                err.Visibility = Visibility.Visible;
                return;
            }
            string lastErr = "";
            if (p.Length > 0 && SecurityService.VerifyCredential(AuthMethod.Password, p, out lastErr)) { ok = true; return; }
            if (r.Length > 0 && SecurityService.VerifyCredential(AuthMethod.RecoveryKey, r, out lastErr)) { ok = true; return; }
            if (t.Length > 0 && SecurityService.VerifyCredential(AuthMethod.Totp, t, out lastErr)) { ok = true; return; }
            args.Cancel = true;
            err.Text = "验证失败：" + (string.IsNullOrWhiteSpace(lastErr) ? "密码、恢复密钥或验证码不正确。" : lastErr);
            err.Visibility = Visibility.Visible;
        };
        try { await dlg.ShowThemedAsync(); } catch { return false; }
        return ok;
    }
}

/// <summary>卸载 / 关闭保护验证窗口（独立进程，供卸载程序调用：Guanlan.exe --verify-exit-guard，验证成功退出码 0，取消或失败退出码 1）</summary>
public sealed class ExitGuardWindow : Window
{
    private readonly PasswordBox _pwd = new() { Header = "应用密码", PlaceholderText = "输入当前应用密码" };
    private readonly TextBox _rec = new() { Header = "恢复密钥", PlaceholderText = "个人恢复密钥或开发者恢复密钥（25 位）" };
    private readonly TextBox _totp = new() { Header = "开发者验证器一次性验证码", PlaceholderText = "6 位数字（TOTP）", MaxLength = 6 };
    private readonly TextBlock _err = new() { Foreground = Ui.Bad, FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private bool _ok;
    private readonly string _action;

    public ExitGuardWindow(string action = "退出 / 卸载验证")
    {
        _action = action;
        Title = "Guanlan Vigil · " + action;
        var root = new Grid { Padding = new Thickness(22, 16, 22, 16), RequestedTheme = Ui.DialogTheme };
        bool light = Ui.IsLightTheme;
        root.Background = new SolidColorBrush(light ? Windows.UI.Color.FromArgb(255, 248, 250, 253) : Windows.UI.Color.FromArgb(255, 30, 41, 56));
        var sp = new StackPanel { Spacing = 8 };
        sp.Children.Add(new TextBlock { Text = action, FontSize = 19, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Ui.Light, TextWrapping = TextWrapping.Wrap });
        sp.Children.Add(new TextBlock { Text = "请任选一种方式验证身份（应用密码 / 个人恢复密钥 / 开发者验证器一次性验证码）：", FontSize = 12.5, Foreground = Ui.Soft, TextWrapping = TextWrapping.Wrap });
        sp.Children.Add(_pwd); sp.Children.Add(_rec); sp.Children.Add(_totp); sp.Children.Add(_err);
        sp.Children.Add(new TextBlock
        {
            Text = "如无法验证，请联系开发者：QQ 18065868，手机 15160487503（紧急时使用）。",
            FontSize = 11.5, Foreground = Ui.Soft, TextWrapping = TextWrapping.Wrap
        });
        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        var cancel = new Button { Content = "取消" };
        var ok = new Button { Content = "验证", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        cancel.Click += (_, _) => { if (!_ok) Environment.Exit(1); };
        ok.Click += (_, _) => Verify();
        btns.Children.Add(cancel); btns.Children.Add(ok);
        sp.Children.Add(btns);
        root.Children.Add(sp);
        Content = root;
        try
        {
            AppWindow.Resize(new SizeInt32(480, 470));
            var da = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var wa = da.WorkArea; var sz = AppWindow.Size;
            AppWindow.Move(new PointInt32(wa.X + Math.Max(0, (wa.Width - sz.Width) / 2), wa.Y + Math.Max(0, (wa.Height - sz.Height) / 2)));
            IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            int useDark = light ? 0 : 1;
            if (Native.NativeMethods.DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int)) != 0)
                Native.NativeMethods.DwmSetWindowAttribute(hwnd, 19, ref useDark, sizeof(int));
        }
        catch { }
        Closed += (_, _) => { if (!_ok) Environment.Exit(1); };
    }

    private void Verify()
    {
        string p = _pwd.Password ?? "", r = (_rec.Text ?? "").Trim(), t = (_totp.Text ?? "").Trim();
        if (p.Length == 0 && r.Length == 0 && t.Length == 0)
        {
            _err.Text = "请输入应用密码、恢复密钥或开发者验证码。"; _err.Visibility = Visibility.Visible; return;
        }
        string lastErr = "";
        if (p.Length > 0 && SecurityService.VerifyCredential(AuthMethod.Password, p, out lastErr)) { _ok = true; Environment.Exit(0); }
        if (r.Length > 0 && SecurityService.VerifyCredential(AuthMethod.RecoveryKey, r, out lastErr)) { _ok = true; Environment.Exit(0); }
        if (t.Length > 0 && SecurityService.VerifyCredential(AuthMethod.Totp, t, out lastErr)) { _ok = true; Environment.Exit(0); }
        _err.Text = "验证失败：" + (string.IsNullOrWhiteSpace(lastErr) ? "密码、恢复密钥或验证码不正确。" : lastErr);
        _err.Visibility = Visibility.Visible;
    }
}
