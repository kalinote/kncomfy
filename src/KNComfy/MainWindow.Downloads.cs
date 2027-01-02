using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace KNComfy;

public partial class MainWindow
{
    readonly DispatcherTimer downloadTimer = new() { Interval = TimeSpan.FromMilliseconds(650) };
    string? installingDownloads;
    string? TransferFolder => installingDownloads ?? (bundle == null ? null : Path.Combine(profiles.Folder(bundle), "downloads"));
    DownloadTask? SelectedTransfer => DownloadList.SelectedItem as DownloadTask;
    List<DownloadTask> transfers = [];
    bool readingDownloads, manualDownload;
    long seenRevision = -1;
    string? displayedFolder;
    string transferMessage = "";

    void SetupDownloads()
    {
        downloadTimer.Tick += async (_, _) => await RefreshTransfers();
        DownloadFilter.SelectedIndex = 0;
        PreloadPython.ItemsSource = RuntimeSpec.Packages.Keys.Select(x => "Python " + x).ToList();
        PreloadPython.SelectedIndex = 0;
        ReadNetwork();
    }

    void ResetDownloads()
    {
        displayedFolder = null;
        transfers = [];
        transferMessage = "";
        DownloadSearch.Clear();
        DownloadFilter.SelectedIndex = 0;
        CloseTransferPanel(this, new RoutedEventArgs());
        FilterTransfers(this, null);
        if (Downloads.IsVisible) _ = RefreshTransfers();
    }

    void WatchDownloads(bool enabled)
    {
        downloadTimer.Stop();
        if (!enabled || !IsLoaded) return;
        ReadNetwork();
        displayedFolder = null;
        downloadTimer.Start();
        _ = RefreshTransfers();
    }

    void DownloadState()
    {
        var idle = operation == null;
        var row = SelectedTransfer;
        OpenNetwork.IsEnabled = idle;
        NewDownload.IsEnabled = StartPreload.IsEnabled = CanManage;
        ResumeBatch.IsEnabled = CanManage && DownloadList.Items.Cast<DownloadTask>().Any(t => t.Pending);
        ResumeOne.IsEnabled = CanManage && row != null;
        ForgetOne.IsEnabled = ResumeOne.IsEnabled;
        ResumeOne.Content = row?.State switch
        {
            TransferState.Failed => "重试下载", TransferState.Paused => "继续下载", _ => "重新获取"
        };
        CheckOne.IsEnabled = CanManage && row != null && TransferFolder != null &&
            File.Exists(Path.Combine(TransferFolder, row.Name));
        CacheDirectory.IsEnabled = Directory.Exists(TransferFolder);
        StopTransfers.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
        StopTransfers.Content = manualDownload ? "暂停" : "停止操作";
        if (!idle) CloseTransferPanel(this, new RoutedEventArgs());
    }

    async Task RefreshTransfers()
    {
        if (readingDownloads || TransferFolder is not { } folder) return;
        var external = DownloadActivity.Summary;
        var revision = DownloadCenter.Revision;
        DownloadStatus.Text = external != "" ? external :
            transferMessage != "" ? transferMessage : "任务按实例保存。恢复下载只会补齐缓存，安装中断后请重新发起安装。";
        DownloadStatus.ToolTip = DownloadStatus.Text;
        if (revision == seenRevision && displayedFolder == folder) return;
        readingDownloads = true;
        try
        {
            var items = await Task.Run(() => new DownloadCenter(folder).Read());
            if (TransferFolder != folder) return;
            seenRevision = revision;
            displayedFolder = folder;
            transfers = items;
            FilterTransfers(this, null);
        }
        catch (Exception ex) { transferMessage = ex.Message; }
        finally { readingDownloads = false; }
    }

    void FilterTransfers(object sender, RoutedEventArgs? e)
    {
        if (DownloadList == null) return;
        var keep = SelectedTransfer;
        var term = DownloadSearch.Text.Trim();
        bool Match(DownloadTask item) => DownloadFilter.SelectedIndex switch
        {
            1 => item.State is TransferState.Downloading or TransferState.Checking or TransferState.Waiting,
            2 => item.Pending, 3 => item.State == TransferState.Complete, 4 => item.State == TransferState.Missing,
            _ => true
        };
        var visible = transfers.Where(x => Match(x) && $"{x.Name} {x.Host} {x.Url}".Contains(term,
            StringComparison.OrdinalIgnoreCase)).ToList();
        DownloadCount.Text = $"{transfers.Count} 个任务   ·   {transfers.Count(i => i.Pending)} 个未完成";
        DownloadList.ItemsSource = visible;
        DownloadList.SelectedItem = visible.Find(x => x.Name == keep?.Name && x.Sha == keep.Sha) ?? visible.FirstOrDefault();
        DownloadEmpty.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTransferText.Text = transfers.Count == 0 ? "暂无下载任务" : "没有符合条件的任务";
        DownloadPicked(this, null);
    }

    void DownloadPicked(object sender, SelectionChangedEventArgs? e)
    {
        var row = SelectedTransfer;
        DownloadNote.Text = row == null ? "预下载只写入本实例缓存。" : $"{row.Status}   ·   {row.Note}";
        DownloadNote.ToolTip = row == null ? null : row.Note + "\n" + row.Url;
        DownloadDigest.Text = row == null ? "" : "SHA-256  " + row.Sha;
        DownloadState();
    }

    void ReadNetwork()
    {
        DownloadSettings settings;
        try { settings = DownloadSettings.Read(); NetworkError.Text = ""; }
        catch (Exception ex) { settings = new(); NetworkError.Text = ex.Message; }
        ProxyKind.SelectedIndex = (int)settings.Mode;
        ProxyAddress.Text = settings.Proxy;
        IndexMirror.SelectedIndex = settings.PyPI switch
        {
            "" => 0, DownloadSettings.Tsinghua => 1, DownloadSettings.Aliyun => 2, DownloadSettings.Ustc => 3, _ => 4
        };
        IndexAddress.Text = settings.PyPI;
        TorchMirror.SelectedIndex = settings.Torch == "" ? 0 : 1;
        TorchAddress.Text = settings.Torch;
        RetryCount.Text = settings.Retries.ToString();
        NetworkChanged(this, null);
        var source = settings.PyPI == "" && settings.Torch == "" ? "官方源" : "镜像优先";
        var transferSummary = $"{((ComboBoxItem)ProxyKind.SelectedItem).Content}   ·   {source}   ·   重试 {settings.Retries} 次";
        NetworkSummary.Text = NetworkError.Text == "" ? transferSummary : NetworkError.Text;
    }

    void NetworkChanged(object sender, SelectionChangedEventArgs? e)
    {
        ProxyAddress.IsEnabled = ProxyKind.SelectedIndex == 2;
        IndexAddress.IsEnabled = IndexMirror.SelectedIndex == 4;
        if (!IndexAddress.IsEnabled) IndexAddress.Text = IndexMirror.SelectedIndex switch
        {
            1 => DownloadSettings.Tsinghua, 2 => DownloadSettings.Aliyun, 3 => DownloadSettings.Ustc, _ => ""
        };
        TorchAddress.IsEnabled = TorchMirror.SelectedIndex == 1;
        if (!TorchAddress.IsEnabled) TorchAddress.Clear();
    }

    void EditNetwork(object sender, RoutedEventArgs e)
    {
        ReadNetwork();
        NetworkPanel.Visibility = Visibility.Visible;
    }

    void SaveNetwork(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!int.TryParse(RetryCount.Text, out var count) || count is < 0 or > 5)
                throw new IOException("重试次数应为 0 到 5。");
            if ((IndexAddress.IsEnabled && IndexAddress.Text.Trim() == "") ||
                (TorchAddress.IsEnabled && TorchAddress.Text.Trim() == "")) throw new IOException("请填写镜像根地址。");
            new DownloadSettings((ProxyMode)ProxyKind.SelectedIndex, ProxyAddress.IsEnabled ? ProxyAddress.Text.Trim() : "",
                IndexAddress.Text.Trim(), TorchAddress.Text.Trim(), count).Save();
            ReadNetwork();
            CloseTransferPanel(sender, e);
            transferMessage = "已保存，后续联网任务将使用新设置。";
        }
        catch (Exception ex) { NetworkError.Text = ex.Message; }
    }

    void CloseTransferPanel(object sender, RoutedEventArgs e) =>
        NetworkPanel.Visibility = PreloadPanel.Visibility = Visibility.Collapsed;

    void ShowDownload(object sender, RoutedEventArgs e)
    {
        PreloadPanel.Visibility = Visibility.Visible;
        UsePythonDownload(sender, e);
    }

    void UsePythonDownload(object sender, RoutedEventArgs e)
    {
        var item = DownloadTask.Python(RuntimeSpec.Packages.Keys.ElementAt(PreloadPython.SelectedIndex));
        PreloadUrl.Text = item.Url;
        PreloadHash.Text = item.Sha;
        PreloadError.Text = "";
    }

    async void Preload(object sender, RoutedEventArgs e)
    {
        try
        {
            var row = DownloadTask.FromUrl(PreloadUrl.Text.Trim(), PreloadHash.Text.Trim());
            DownloadSearch.Clear();
            DownloadFilter.SelectedIndex = 0;
            await RunDownloads([row]);
        }
        catch (Exception ex) { PreloadError.Text = ex.Message; }
    }

    async void RetryOne(object sender, RoutedEventArgs e)
    {
        if (SelectedTransfer is { } row) await RunDownloads([row]);
    }

    async void RetryDownloads(object sender, RoutedEventArgs e) =>
        await RunDownloads(DownloadList.Items.Cast<DownloadTask>().Where(t => t.Pending).ToArray());

    async void VerifyOne(object sender, RoutedEventArgs e)
    {
        if (SelectedTransfer is { } row) await RunDownloads([row], true);
    }

    void ShowCache(object sender, RoutedEventArgs e)
    {
        if (TransferFolder is string folder) Open(folder);
    }

    async void ForgetDownload(object sender, RoutedEventArgs e)
    {
        if (!CanManage || bundle == null || SelectedTransfer is not { } row || TransferFolder is not string folder) return;
        if (MessageBox.Show(this, row.Name + "\n\n仅移除此任务记录，保留缓存和断点文件。确认继续吗？",
            "移除记录", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            using var guard = new PluginManager(bundle, profiles.Folder(bundle)).Acquire();
            new DownloadCenter(folder).Forget(row);
            transferMessage = "已移除记录。需要释放磁盘空间时，请在「存储管理」清理缓存。";
        }
        catch (Exception ex) { transferMessage = ex.Message; }
        await RefreshTransfers();
    }

    void PauseTransfers(object sender, RoutedEventArgs e)
    {
        if (manualDownload || MessageBox.Show(this, "将停止当前整个管理操作，保留下载断点。继续吗？",
            "确认停止", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            operation?.Cancel();
    }

    async Task RunDownloads(DownloadTask[] items, bool verify = false)
    {
        if (!CanManage || bundle is not { } current || TransferFolder is not string folder || items.Length == 0) return;
        using var cts = new CancellationTokenSource();
        operation = cts;
        manualDownload = true;
        transferMessage = verify ? "正在校验本地文件…" : $"正在处理 {items.Length} 个文件…";
        ManagementState();
        try
        {
            var failures = await Task.Run(async () =>
            {
                using var guard = new PluginManager(current, profiles.Folder(current)).Acquire();
                var cache = new WheelCache(folder, _ => { });
                var center = new DownloadCenter(folder);
                List<string> errors = [];
                foreach (var item in items)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    try
                    {
                        if (verify) await center.VerifyAsync(item, cts.Token);
                        else await cache.FetchAsync(new Uri(item.Url), item.Name, item.Sha, cts.Token);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { errors.Add(item.Name + "  ·  " + ex.Message); }
                }
                return errors;
            });
            transferMessage = failures.Count == 0 ? $"已完成 {items.Length} 项 SHA-256 校验。" :
                $"{failures.Count} 项失败   ·   {failures[0]}";
            foreach (var error in failures) Write(error);
        }
        catch (OperationCanceledException) { transferMessage = "已停止。下载断点已保留。"; }
        catch (Exception ex) { transferMessage = ex.Message; }
        finally
        {
            manualDownload = false;
            operation = null;
            displayedFolder = null;
            ResetStorage();
            UpdatePreview();
            ManagementState();
            await RefreshTransfers();
            if (Disk.IsVisible) await ScanStorage();
        }
    }
}
