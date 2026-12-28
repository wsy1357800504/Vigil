using System.Diagnostics;
using System.IO;
using Guanlan.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Guanlan.UI;

public sealed partial class AboutPage : Page
{
    public AboutPage()
    {
        InitializeComponent();
        try { AboutIcon.Source = Ui.LoadBitmap(Path.Combine(AppPaths.AssetsDir, "guanlan_256.png"), 176); } catch { }
        AboutVersionText.Text = $"版本 {App.VersionLabel}" + (App.IsLiteEdition ? " · 便携精简版" : "");
        AboutDeveloperText.Text = $"由 {App.DeveloperName} 开发与维护";
        AboutLicenseText.Text = ProjectInfo.LicenseSummary;
        AboutRepoNoteText.Text = ProjectInfo.RepoNote;
        AboutProjectVersionText.Text = $"{App.VersionLabel}（{(App.IsLiteEdition ? "便携精简版" : "完整版")} · 公开发行版）";
        AboutRepoText.Text = ProjectInfo.RepoUrl;
        AboutDocsText.Text = ProjectInfo.DocsUrl;
        AboutReleasesText.Text = ProjectInfo.ReleasesUrl;
        AboutIssuesText.Text = ProjectInfo.IssuesUrl;
        if (App.IsLiteEdition)
        {
            AboutEditionText.Text = "当前为便携精简版：仅包含屏幕监控与历史查看（含截图/短视频/证据包导出），不含应用锁/密码加密与摄像头监控功能。";
            AboutEditionText.Visibility = Visibility.Visible;
            AboutIntroText.Text = "Guanlan Vigil 是一款面向教室大屏、机房、办公等需要长时间运行的 Windows 监控工具。本便携精简版提供屏幕监控：框选屏幕上的矩形/多边形检测区域，按任务选择「检测人（离线 AI）」或「检测物体移动（轻量剪影）」，可框选时间区域并把画面上的时间水印合并为时间条，支持全屏/区域截图、全屏/区域短视频、持续录像与间隔抓拍、隐私遮挡、画面静止提醒、事件历史查看与 ZIP 证据包导出。";
            AboutFeaturesText.Text = "• 离线 AI：人物识别模型随程序提供，不联网、无需账号，画面分析全部在本机完成。\n• 检测方式：检测人（离线 AI 人物识别）或检测物体移动（轻量剪影），按任务单独设置灵敏度与忽略环境光变化。\n• 画面记录：区域/全屏截图、区域/全屏短视频、持续录像与间隔抓拍、隐私遮挡（黑色遮挡/马赛克）、画面静止提醒、时间条合并与样式配置。\n• 证据留存：触发截图、短视频、事件历史、内置播放器回放，以及一键导出的 ZIP 证据包（含 CSV 事件清单）。\n• 便携免安装：所有设置、任务、历史与媒体文件都保存在程序所在目录内，删除文件夹即可彻底移除。";
            AboutSecurityCard.Visibility = Visibility.Collapsed;
        }
        AboutFooterText.Text = $"Guanlan Vigil  ·  版本 {App.VersionLabel}  ·  {App.DeveloperName}。感谢使用本软件，欢迎通过发布渠道向 {App.DeveloperName} 反馈使用体验与功能建议。";
        try
        {
            string ch = string.Equals(App.Instance?.Store.Settings.UpdateChannel, "insider", StringComparison.OrdinalIgnoreCase) ? "insider" : "stable";
            UpdateChannelBox.SelectedIndex = ch == "insider" ? 1 : 0;
        }
        catch { UpdateChannelBox.SelectedIndex = 0; }
        try
        {
            string dc = DownloadChannel.Normalize(App.Instance?.Store.Settings.DownloadChannel);
            int idx = Array.IndexOf(DownloadChannel.AllIds, dc);
            DownloadChannelBox.SelectedIndex = idx >= 0 ? idx : 0;
        }
        catch { DownloadChannelBox.SelectedIndex = 0; }
    }

    private UpdateRelease? _lastUpdate;
    private bool _updateBusy;
    private bool _updateNetNoticeShown;

    private string CurrentUpdateChannel => ((UpdateChannelBox.SelectedItem as ComboBoxItem)?.Tag as string) == "insider" ? "insider" : "stable";
    private string CurrentChannelName => CurrentUpdateChannel == "insider" ? "Insider 通道（含内测版）" : "普通版通道（仅正式版）";

    private void UpdateChannelBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            var app = App.Instance;
            if (app == null || UpdateStatusText == null) return;
            app.Store.Settings.UpdateChannel = CurrentUpdateChannel;
            app.Store.SaveSettings();
            _lastUpdate = null;
            UpdateResultPanel.Visibility = Visibility.Collapsed;
            UpdateProgress.Visibility = Visibility.Collapsed;
            UpdateStatusText.Text = $"已选择「{CurrentChannelName}」，尚未检查更新。点击「检查更新」后会先提示该操作需要联网。";
        }
        catch { }
    }

    private string CurrentDownloadChannel => DownloadChannel.Normalize((DownloadChannelBox.SelectedItem as ComboBoxItem)?.Tag as string);

    private async void DownloadChannelBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            var app = App.Instance;
            if (app == null || DownloadChannelBox.SelectedItem == null) return;
            string ch = CurrentDownloadChannel;
            if (ch == DownloadChannel.Custom)
            {
                string? prefix = await PromptMirrorPrefixAsync(app.Store.Settings.MirrorPrefix);
                if (prefix == null) { DownloadChannelBox.SelectedIndex = 0; return; } // 用户取消 → 回到默认渠道
                app.Store.Settings.MirrorPrefix = prefix;
                if (prefix.Length == 0) { DownloadChannelBox.SelectedIndex = 0; return; }
            }
            app.Store.Settings.DownloadChannel = ch;
            app.Store.SaveSettings();
            SpeedStatusText.Visibility = Visibility.Collapsed;
        }
        catch { }
    }

    /// <summary>输入自定义镜像前缀；返回 null 表示取消，空串表示清除</summary>
    private async Task<string?> PromptMirrorPrefixAsync(string current)
    {
        var box = new TextBox { Text = current, PlaceholderText = "https://your-mirror.example/", FontSize = 13 };
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "自定义镜像前缀",
            Content = new StackPanel { Spacing = 8, Children =
            {
                new TextBlock { Text = "下载时将在 GitHub 直链前拼接此前缀（前缀须以 / 结尾）。加速效果与稳定性取决于该镜像站，仅接受 https；下载完成后仍会校验 SHA-256。", TextWrapping = TextWrapping.Wrap, FontSize = 12.5 },
                box
            }},
            PrimaryButtonText = "确定", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
        };
        while (true)
        {
            if (await dlg.ShowThemedAsync() != ContentDialogResult.Primary) return null;
            string v = (box.Text ?? "").Trim();
            if (v.Length == 0) return ""; // 清除
            if (Uri.TryCreate(v, UriKind.Absolute, out var u) && u.Scheme == "https:")
                return v.EndsWith('/') ? v : v + "/";
            dlg.Title = "前缀无效（须为 https:// 开头的完整地址）";
        }
    }

    private async void SpeedTest_Click(object sender, RoutedEventArgs e)
    {
        if (SpeedRing.IsActive) return;
        var app = App.Instance;
        string customPrefix = app?.Store.Settings.MirrorPrefix ?? "";
        var probes = new List<(string Name, string Url)>
        {
            (DownloadChannel.DisplayName(DownloadChannel.Vigil), DownloadChannel.StreamBaseV4),
            (DownloadChannel.DisplayName(DownloadChannel.Ghfast), DownloadChannel.PrefixOf(DownloadChannel.Ghfast, "")),
            (DownloadChannel.DisplayName(DownloadChannel.GhProxy), DownloadChannel.PrefixOf(DownloadChannel.GhProxy, "")),
            (DownloadChannel.DisplayName(DownloadChannel.GhproxyNet), DownloadChannel.PrefixOf(DownloadChannel.GhproxyNet, ""))
        };
        if (CurrentDownloadChannel == DownloadChannel.Custom && customPrefix.Length > 0)
            probes.Add((DownloadChannel.DisplayName(DownloadChannel.Custom), customPrefix));
        try
        {
            SpeedRing.IsActive = true; SpeedRing.Visibility = Visibility.Visible; SpeedTestBtn.IsEnabled = false;
            SpeedStatusText.Visibility = Visibility.Visible;
            SpeedStatusText.Text = "正在测速（连接耗时，3 秒超时）…";
            var tasks = probes.Select(async p => (p.Name, Ms: await DownloadChannel.ProbeAsync(p.Url))).ToArray();
            await Task.WhenAll(tasks);
            var rows = tasks.Select(t => t.Result).OrderBy(r => r.Ms < 0 ? long.MaxValue : r.Ms)
                .Select(r => $"{r.Name}：{(r.Ms < 0 ? "不可达" : $"{r.Ms} ms")}");
            SpeedStatusText.Text = "测速结果（连接耗时）：" + string.Join(" · ", rows) + "\n注：加速下载节点测的是换链入口可达性，实际下载速度由节点拉取决定。";
        }
        catch (Exception ex) { SpeedStatusText.Text = "测速失败：" + ex.Message; }
        finally
        {
            SpeedRing.IsActive = false; SpeedRing.Visibility = Visibility.Collapsed; SpeedTestBtn.IsEnabled = true;
        }
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updateBusy) return;
        try
        {
            if (!_updateNetNoticeShown)
            {
                var dlg = new ContentDialog
                {
                    XamlRoot = XamlRoot, Title = "检查更新需要联网",
                    Content = new TextBlock
                    {
                        Text = $"检查更新与下载更新需要联网：\n• 访问 GitHub 仓库（{UpdateService.GitHubRepoUrl}）的 Releases 与版本号；\n• 发现新版本后将从发行版下载安装包直链，并校验 SHA-256。\n\n当前通道：{CurrentChannelName}。是否继续联网检查？",
                        TextWrapping = TextWrapping.Wrap, FontSize = 13
                    },
                    PrimaryButtonText = "继续检查", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
                };
                if (await dlg.ShowThemedAsync() != ContentDialogResult.Primary) return;
                _updateNetNoticeShown = true;
            }
            _updateBusy = true;
            UpdateResultPanel.Visibility = Visibility.Collapsed;
            UpdateProgress.Visibility = Visibility.Collapsed;
            UpdateStatusText.Text = $"正在联网检查更新（{CurrentChannelName}，GitHub Releases）…";
            CheckUpdateBtn.IsEnabled = false;
            UpdateRing.Visibility = Visibility.Visible; UpdateRing.IsActive = true;
            _lastUpdate = null;
            var result = await UpdateService.CheckAsync(CurrentUpdateChannel, App.VersionLabel);
            UpdateStatusText.Text = result.Message + (string.IsNullOrEmpty(result.SourcesChecked) ? "" : "\n检查详情：" + result.SourcesChecked);
            if (!result.Ok) return;
            if (!result.HasNewVersion || result.Latest == null) return;
            var rel = result.Latest;
            _lastUpdate = rel;
            UpdateLatestText.Text = $"最新版本：{rel.Version}" + (string.IsNullOrWhiteSpace(rel.Title) || rel.Title == rel.Version ? "" : $"（{rel.Title}）");
            UpdateSourceText.Text = $"来源：GitHub · 通道：{CurrentChannelName} · 当前版本：{App.VersionLabel}" + (rel.PublishedAt.HasValue ? $" · 发布时间：{rel.PublishedAt:yyyy-MM-dd}" : "");
            string notes = (rel.Notes ?? "").Trim();
            UpdateNotesText.Text = notes.Length > 600 ? notes[..600] + "…" : notes;
            UpdateNotesText.Visibility = notes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            bool hasInstaller = rel.HasInstaller;
            UpdateDownloadBtn.Content = hasInstaller ? "下载并安装更新" : "暂无安装包直链（打开发行页）";
            UpdatePageBtn.Content = "打开 GitHub 发行页";
            UpdateResultPanel.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = "检查更新失败：" + ex.Message;
        }
        finally
        {
            _updateBusy = false;
            CheckUpdateBtn.IsEnabled = true;
            UpdateRing.IsActive = false; UpdateRing.Visibility = Visibility.Collapsed;
        }
    }

    private async void UpdateDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_updateBusy) return;
        var rel = _lastUpdate;
        if (rel == null) return;
        if (!rel.HasInstaller)
        {
            OpenUrl(string.IsNullOrEmpty(rel.PageUrl) ? UpdateService.GitHubReleasesUrl : rel.PageUrl);
            return;
        }
        var asset = rel.InstallerAsset!;
        string dlChannel = CurrentDownloadChannel;
        string mirrorPrefix = App.Instance?.Store.Settings.MirrorPrefix ?? "";
        if (dlChannel == DownloadChannel.Custom && mirrorPrefix.Length == 0) dlChannel = DownloadChannel.GitHub;
        try
        {
            if (dlChannel == DownloadChannel.Vigil)
            {
                // 致谢/免责弹窗：每次走加速下载节点都弹出（不做「不再提示」记忆）
                var thanks = new ContentDialog
                {
                    XamlRoot = XamlRoot, Title = "加速下载节点",
                    Content = new StackPanel { Spacing = 8, Children =
                    {
                        new TextBlock { Text = "本次下载将通过「加速下载节点」进行：节点不保证始终可用，失败时会自动改用 GitHub 官方直连；下载完成后仍会校验 SHA-256。\n\n本服务由 ClassSoftwareHub 提供支持，感谢其公益加速。", TextWrapping = TextWrapping.Wrap, FontSize = 13 },
                        new TextBlock { Text = "官网：", FontSize = 12 },
                        Ui.LinkText("https://classsoftwarehub.cn/#/home", "classsoftwarehub.cn（ClassSoftwareHub 官网）", u => OpenUrl(u)),
                        Ui.LinkText("https://github.com/c1201y/ClassSoftwareHub", "github.com/c1201y/ClassSoftwareHub（仓库）", u => OpenUrl(u)),
                        Ui.LinkText("https://ifdian.net/a/TinyNickCSHub", "ifdian.net/a/TinyNickCSHub（爱发电·支持作者）", u => OpenUrl(u))
                    }},
                    PrimaryButtonText = "继续下载（加速）", SecondaryButtonText = "改用官方直连", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
                };
                var r = await thanks.ShowThemedAsync();
                if (r == ContentDialogResult.Primary) { /* 保持加速渠道 */ }
                else if (r == ContentDialogResult.Secondary) dlChannel = DownloadChannel.GitHub;
                else return;
            }
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = "下载并安装更新（需要联网）",
                Content = new TextBlock
                {
                    Text = $"将通过「{DownloadChannel.DisplayName(dlChannel)}」下载安装包：\n{asset.Name}{(asset.Size > 0 ? $"（约 {asset.Size / 1024.0 / 1024.0:F1} MB）" : "")}\n\n下载完成后会校验 SHA-256 并启动安装程序；安装程序会覆盖升级旧版本并保留 数据 / 截图 / 录像 等用户文件（需要管理员权限）。是否继续？",
                    TextWrapping = TextWrapping.Wrap, FontSize = 13
                },
                PrimaryButtonText = "开始下载", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
            };
            if (await confirm.ShowThemedAsync() != ContentDialogResult.Primary) return;
            _updateBusy = true;
            CheckUpdateBtn.IsEnabled = false; UpdateDownloadBtn.IsEnabled = false; UpdatePageBtn.IsEnabled = false;
            UpdateProgress.Visibility = Visibility.Visible; UpdateProgress.Value = 0;
            UpdateStatusText.Text = $"正在从{DownloadChannel.DisplayName(dlChannel)}下载 {asset.Name} …";
            var progress = new Progress<(long Done, long Total)>(p =>
            {
                if (p.Total > 0)
                {
                    double pct = Math.Clamp(p.Done * 100.0 / p.Total, 0, 100);
                    UpdateProgress.Value = pct;
                    UpdateStatusText.Text = $"正在下载 {asset.Name}：{p.Done / 1024.0 / 1024.0:F1} / {p.Total / 1024.0 / 1024.0:F1} MB（{pct:F0}%）";
                }
                else UpdateStatusText.Text = $"正在下载 {asset.Name}：{p.Done / 1024.0 / 1024.0:F1} MB";
            });
            var (ok, pathOrErr, via) = await UpdateService.DownloadInstallerAsync(rel, progress, CancellationToken.None, dlChannel, mirrorPrefix);
            if (!ok)
            {
                UpdateStatusText.Text = "更新失败：" + pathOrErr + (via.Length > 0 ? $"（实际渠道：{via}）" : "");
                return;
            }
            UpdateProgress.Value = 100;
            UpdateStatusText.Text = $"下载完成并通过校验（渠道：{via}）：{pathOrErr}\n正在启动安装程序（覆盖升级旧版本并保留用户数据，请在 UAC 提示中允许）…";
            try
            {
                Process.Start(new ProcessStartInfo(pathOrErr) { UseShellExecute = true });
                UpdateStatusText.Text += "\n已启动安装程序。";
            }
            catch (Exception ex) { UpdateStatusText.Text += "\n无法启动安装程序：" + ex.Message + $"\n请手动运行：{pathOrErr}"; }
        }
        catch (Exception ex) { UpdateStatusText.Text = "下载更新失败：" + ex.Message; }
        finally
        {
            _updateBusy = false;
            CheckUpdateBtn.IsEnabled = true; UpdateDownloadBtn.IsEnabled = true; UpdatePageBtn.IsEnabled = true;
        }
    }

    private void UpdatePage_Click(object sender, RoutedEventArgs e) => OpenUrl(string.IsNullOrEmpty(_lastUpdate?.PageUrl) ? UpdateService.GitHubReleasesUrl : _lastUpdate!.PageUrl);

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private void OpenRepo_Click(object sender, RoutedEventArgs e) => OpenUrl(ProjectInfo.RepoUrl);
    private void OpenDocs_Click(object sender, RoutedEventArgs e) => OpenUrl(ProjectInfo.DocsUrl);
    private void OpenReleases_Click(object sender, RoutedEventArgs e) => OpenUrl(ProjectInfo.ReleasesUrl);
    private void OpenIssues_Click(object sender, RoutedEventArgs e) => OpenUrl(ProjectInfo.IssuesUrl);
    private void OpenLicense_Click(object sender, RoutedEventArgs e) => OpenUrl(ProjectInfo.LicenseUrl);

    private void ReopenWelcome_Click(object sender, RoutedEventArgs e)
    {
        App.Instance?.MaybeShowWelcome(forceFull: true);
    }

    private void OpenChangelog_Click(object sender, RoutedEventArgs e)
    {
        try { App.Instance?.MainWindow?.NavigateTo("changelog"); } catch { }
    }
}
