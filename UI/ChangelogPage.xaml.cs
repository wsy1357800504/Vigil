using Guanlan.Services;
using Microsoft.UI.Xaml.Controls;

namespace Guanlan.UI;

/// <summary>更新日志页：按版本展示各版本的更新与修复记录（数据来自 ProjectInfo.Changelog）</summary>
public sealed partial class ChangelogPage : Page
{
    public ChangelogPage()
    {
        InitializeComponent();
        EntriesList.ItemsSource = ProjectInfo.Changelog;
        ChangelogSubtitle.Text = $"Guanlan Vigil 各版本的更新与修复记录 · 当前版本 {App.VersionLabel} · 共 {ProjectInfo.Changelog.Length} 个版本（历史工程版均已标注）";
    }
}
