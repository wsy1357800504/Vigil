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
    }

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
