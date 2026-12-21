using Guanlan.Models;
using Guanlan.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Guanlan.UI;

/// <summary>IP 网段批量扫描 + 海康设备批量添加实时检测任务（只读扫描，不修改摄像头设备）</summary>
public sealed partial class LiveScanDialog : ContentDialog
{
    private readonly List<(CheckBox Box, DeviceScanResult Device)> _results = new();
    private CancellationTokenSource? _cts;
    private bool _scanning;

    public LiveScanDialog()
    {
        InitializeComponent();
    }

    private static int ReadInt(NumberBox box, int fallback, int min, int max)
    {
        double v = box.Value;
        if (double.IsNaN(v)) return fallback;
        return Math.Clamp((int)Math.Round(v), min, max);
    }

    private void ShowResult(string message, InfoBarSeverity severity)
    {
        ResultBar.Severity = severity;
        ResultBar.Message = message;
        ResultBar.IsOpen = true;
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (_scanning) return;
        string startIp = (StartIpBox.Text ?? "").Trim();
        string endIp = (EndIpBox.Text ?? "").Trim();
        if (!HikvisionClient.IsValidIpv4(startIp, out uint s) || !HikvisionClient.IsValidIpv4(endIp, out uint en))
        {
            ShowResult("请输入正确的起始/结束 IPv4 地址，例如 192.168.1.1 到 192.168.1.254。", InfoBarSeverity.Warning);
            return;
        }
        if (en < s) (startIp, endIp) = (endIp, startIp);
        int httpPort = ReadInt(HttpPortBox, 80, 1, 65535);
        int rtspPort = ReadInt(RtspPortBox, 554, 1, 65535);
        int sdkPort = ReadInt(SdkPortBox, 8000, 1, 65535);
        int concurrency = ReadInt(ConcurrencyBox, 48, 4, 128);
        int timeout = ReadInt(TimeoutBox, 350, 80, 3000);
        long totalEst = (long)en - s + 1;

        _scanning = true;
        _cts = new CancellationTokenSource();
        ScanButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        AddSelectedButton.IsEnabled = false;
        SelectAllButton.IsEnabled = false;
        ScanRing.IsActive = true;
        ResultsPanel.Children.Clear();
        _results.Clear();
        ResultBar.IsOpen = false;
        ScanStatusText.Text = $"正在扫描 {startIp} – {endIp}（共 {totalEst} 个地址，并发 {concurrency}，超时 {timeout} ms）…";
        var progress = new Progress<int>(n =>
        {
            DispatcherQueue.TryEnqueue(() => ScanStatusText.Text = $"正在扫描 {startIp} – {endIp}：已完成 {n} / {totalEst} …");
        });
        try
        {
            var list = await NetworkScanner.ScanAsync(startIp, endIp, httpPort, rtspPort, sdkPort, concurrency, timeout, progress, _cts.Token);
            int hik = list.Count(d => d.IsHikvision);
            ScanStatusText.Text = $"扫描完成：发现 {list.Count} 个有开放端口的设备，其中疑似海康/RTSP 设备 {hik} 个。勾选后点击「批量添加所选设备为实时检测任务」。";
            foreach (var d in list)
            {
                var cb = new CheckBox
                {
                    Content = d.Display + (string.IsNullOrEmpty(d.Detail) ? "" : $"  ·  {d.Detail}"),
                    IsChecked = d.IsHikvision,
                    Tag = d
                };
                _results.Add((cb, d));
                ResultsPanel.Children.Add(cb);
            }
            AddSelectedButton.IsEnabled = list.Count > 0;
            SelectAllButton.IsEnabled = list.Count > 0;
            if (list.Count == 0) ShowResult("未发现在线设备（开放 80/554/8000 端口）。请确认本机与摄像头在同一局域网、网段填写正确，或手动新建实时检测任务。", InfoBarSeverity.Warning);
            else ShowResult($"扫描完成：共 {list.Count} 个设备（海康/RTSP {hik} 个）。", InfoBarSeverity.Success);
        }
        catch (OperationCanceledException)
        {
            ScanStatusText.Text = "扫描已停止。";
            ShowResult("已停止扫描。", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            ScanStatusText.Text = "扫描失败：" + ex.Message;
            ShowResult("扫描失败：" + ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _scanning = false;
            ScanRing.IsActive = false;
            ScanButton.IsEnabled = true;
            StopButton.IsEnabled = false;
            try { _cts?.Dispose(); } catch { }
            _cts = null;
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        try { _cts?.Cancel(); } catch { }
        StopButton.IsEnabled = false;
        ScanStatusText.Text = "正在停止扫描…";
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (_results.Count == 0) return;
        bool allChecked = _results.All(r => r.Box.IsChecked == true);
        foreach (var r in _results) r.Box.IsChecked = !allChecked;
    }

    private void AddSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = _results.Where(r => r.Box.IsChecked == true).Select(r => r.Device).ToList();
        if (selected.Count == 0)
        {
            ShowResult("请先勾选要添加的设备。", InfoBarSeverity.Warning);
            return;
        }
        string user = (UserBox.Text ?? "").Trim();
        if (user.Length == 0) user = "admin";
        string pass = PassBox.Password ?? "";
        string channel = (ChannelBox.Text ?? "").Trim();
        if (channel.Length == 0) channel = "102";
        int httpPort = ReadInt(HttpPortBox, 80, 1, 65535);
        int rtspPort = ReadInt(RtspPortBox, 554, 1, 65535);
        var store = Store.Current;
        int added = 0;
        foreach (var d in selected)
        {
            // 已存在相同 IP:端口 的任务则不重复创建
            if (store.SnapshotLiveTasks().Any(t => string.Equals(t.Ip, d.Ip, StringComparison.OrdinalIgnoreCase) && t.RtspPort == rtspPort))
                continue;
            string baseName = $"海康 {d.Ip}";
            string name = baseName;
            int n = 2;
            while (store.SnapshotLiveTasks().Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
                name = $"{baseName} ({n++})";
            var task = new LiveTask
            {
                Name = name,
                Ip = d.Ip,
                RtspPort = rtspPort,
                HttpPort = httpPort,
                UserName = user,
                Password = pass,
                Channel = channel,
                UseTcp = true,
                // 新任务默认「人员进入识别」（有人进入画面即触发，稳定误报少）；需要判定翻越等动作可在任务编辑或预览窗口中改为「智能动作识别」
                BehaviorMode = BehaviorModes.Intrusion
            };
            store.AddOrUpdateLiveTask(task);
            added++;
        }
        ShowResult($"已批量创建 {added} 个实时检测任务" + (added < selected.Count ? $"（跳过 {selected.Count - added} 个已存在/重复设备）" : "") + "，关闭本窗口后可在任务卡片上点击「开始」。",
            added > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        AddSelectedButton.IsEnabled = false;
    }
}
