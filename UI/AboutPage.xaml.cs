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
                        Text = $"检查更新与下载更新需要联网：\n• 优先访问 Gitee 仓库（{UpdateService.GiteeRepoUrl}）的发行版与标签；\n• 未找到可用发行版时回退到 GitHub 仓库（{UpdateService.GitHubRepoUrl}）；\n• 发现新版本后将从对应发行版下载安装包直链，并校验 SHA-256。\n\n当前通道：{CurrentChannelName}。是否继续联网检查？",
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
            UpdateStatusText.Text = $"正在联网检查更新（{CurrentChannelName}，Gitee 优先 / GitHub 回退）…";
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
            UpdateSourceText.Text = $"来源：{(rel.Source == "Gitee" ? "Gitee（优先）" : "GitHub（回退）")} · 通道：{CurrentChannelName} · 当前版本：{App.VersionLabel}" + (rel.PublishedAt.HasValue ? $" · 发布时间：{rel.PublishedAt:yyyy-MM-dd}" : "");
            string notes = (rel.Notes ?? "").Trim();
            UpdateNotesText.Text = notes.Length > 600 ? notes[..600] + "…" : notes;
            UpdateNotesText.Visibility = notes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            bool hasInstaller = rel.HasInstaller;
            UpdateDownloadBtn.Content = hasInstaller ? "下载并安装更新" : "暂无安装包直链（打开发行页）";
            UpdatePageBtn.Content = rel.Source == "Gitee" ? "打开 Gitee 发行页" : "打开 GitHub 发行页";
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
            OpenUrl(string.IsNullOrEmpty(rel.PageUrl) ? UpdateService.GiteeReleasesUrl : rel.PageUrl);
            return;
        }
        var asset = rel.InstallerAsset!;
        try
        {
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = "下载并安装更新（需要联网）",
                Content = new TextBlock
                {
                    Text = $"将从{ (rel.Source == "Gitee" ? " Gitee（优先）" : " GitHub（Gitee 无可用发行版，已回退）") }下载安装包直链：\n{asset.Name}{(asset.Size > 0 ? $"（约 {asset.Size / 1024.0 / 1024.0:F1} MB）" : "")}\n\n下载完成后会校验 SHA-256 并启动安装程序；安装程序会覆盖升级旧版本并保留 数据 / 截图 / 录像 等用户文件（需要管理员权限）。是否继续？",
                    TextWrapping = TextWrapping.Wrap, FontSize = 13
                },
                PrimaryButtonText = "开始下载", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
            };
            if (await confirm.ShowThemedAsync() != ContentDialogResult.Primary) return;
            _updateBusy = true;
            CheckUpdateBtn.IsEnabled = false; UpdateDownloadBtn.IsEnabled = false; UpdatePageBtn.IsEnabled = false;
            UpdateProgress.Visibility = Visibility.Visible; UpdateProgress.Value = 0;
            UpdateStatusText.Text = $"正在从 {(rel.Source == "Gitee" ? "Gitee" : "GitHub")} 下载 {asset.Name} …";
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
            var (ok, pathOrErr) = await UpdateService.DownloadInstallerAsync(rel, progress, CancellationToken.None);
            if (!ok)
            {
                UpdateStatusText.Text = "更新失败：" + pathOrErr;
                return;
            }
            UpdateProgress.Value = 100;
            UpdateStatusText.Text = $"下载完成并通过校验：{pathOrErr}\n正在启动安装程序（覆盖升级旧版本并保留用户数据，请在 UAC 提示中允许）…";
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

    private void UpdatePage_Click(object sender, RoutedEventArgs e) => OpenUrl(string.IsNullOrEmpty(_lastUpdate?.PageUrl) ? UpdateService.GiteeReleasesUrl : _lastUpdate!.PageUrl);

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
