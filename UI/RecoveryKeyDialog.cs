using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Guanlan.UI;

/// <summary>一次性展示「个人恢复密钥」的对话框：只显示一次，必须勾选“已保存”才能关闭（防止误关后无法找回）。</summary>
public static class RecoveryKeyDialog
{
    public static async System.Threading.Tasks.Task ShowOnceAsync(XamlRoot? xamlRoot, string key, bool migrated)
    {
        if (xamlRoot == null || string.IsNullOrEmpty(key)) return;
        var keyBox = new TextBox
        {
            Text = key,
            IsReadOnly = true,
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
            FontSize = 20,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false
        };
        var copiedHint = new TextBlock { Text = "", FontSize = 12, Foreground = Ui.Good, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var copyBtn = new Button { Content = "复制恢复密钥", HorizontalAlignment = HorizontalAlignment.Left };
        copyBtn.Click += (_, _) =>
        {
            try
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(key);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                copiedHint.Text = "已复制到剪贴板，请立即粘贴到密码管理器或其他安全的地方保存（剪贴板可能被其他程序读取，粘贴后建议清空剪贴板）。";
                copiedHint.Foreground = Ui.Good;
                copiedHint.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                copiedHint.Text = "复制失败：" + ex.Message + "，请手动抄写。";
                copiedHint.Foreground = Ui.Bad;
                copiedHint.Visibility = Visibility.Visible;
            }
        };
        var confirm = new CheckBox { Content = "我已抄写或保存好这串恢复密钥，并明白它以后不会再次显示" };
        var err = new TextBlock
        {
            Foreground = Ui.Bad,
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed
        };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = migrated
                ? "检测到应用锁是在旧版本中启用的，已为你的数据升级保护并生成你的个人恢复密钥（25 位），用于忘记密码时解锁。"
                : "应用锁已启用。下面是你个人的恢复密钥（25 位），用于忘记密码时解锁。",
            TextWrapping = TextWrapping.Wrap, Foreground = Ui.Soft, FontSize = 13
        });
        panel.Children.Add(keyBox);
        panel.Children.Add(copyBtn);
        panel.Children.Add(copiedHint);
        panel.Children.Add(new TextBlock
        {
            Text = "• 这串恢复密钥只显示这一次：关闭后软件不会再显示、复制或导出它，也无法找回。\n• 请抄写到纸上或密码管理器，不要和这台电脑放在一起，也不要发给他人。\n• 输入时可忽略大小写、空格和连字符（格式为 5 组 × 5 位）。\n• 如遗失密码与个人恢复密钥，可联系 Vigil Dev Team 使用「开发者恢复密钥」或「开发者一次性验证码」应急解锁。",
            TextWrapping = TextWrapping.Wrap, Foreground = Ui.Muted, FontSize = 12
        });
        panel.Children.Add(confirm);
        panel.Children.Add(err);
        bool acknowledged = false;
        var dlg = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = migrated ? "账户已升级：请立即保存新的恢复密钥（仅显示一次）" : "请立即保存你的恢复密钥（仅显示一次）",
            PrimaryButtonText = "我已保存，完成",
            DefaultButton = ContentDialogButton.Primary,
            Content = panel
        };
        dlg.PrimaryButtonClick += (_, args) =>
        {
            if (confirm.IsChecked != true)
            {
                args.Cancel = true;
                err.Text = "请先勾选确认已保存恢复密钥。";
                err.Visibility = Visibility.Visible;
                return;
            }
            acknowledged = true;
        };
        dlg.Closing += (_, args) =>
        {
            // 未确认前禁止 Esc / 点击外部关闭，避免误关后无法找回密钥
            if (!acknowledged) args.Cancel = true;
        };
        await dlg.ShowThemedAsync();
    }
}
