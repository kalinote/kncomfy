using System.IO;
using System.Windows;
using System.Windows.Controls;
using static KNComfy.StorageEntry;

namespace KNComfy;

public partial class MainWindow
{
    public class StorageRow(StorageEntry entry)
    {
        public StorageEntry Entry { get; } = entry;
        public bool Chosen { get; set; }
        public string Color => !Entry.CanDelete ? "#A2B1BD" : Entry.Kind == StorageKind.Orphan ? "#FFCA88" : "#6DE5C0";
    }

    List<StorageRow>? storageRows;
    StorageManager DiskManager => new(bundle!, profiles.Folder(bundle!));
    List<StorageRow> VisibleRows => DiskList.ItemsSource as List<StorageRow> ?? [];
    StorageEntry[] ChosenEntries => VisibleRows.Where(x => x.Chosen && x.Entry.CanDelete).Select(x => x.Entry).ToArray();

    void ResetStorage()
    {
        storageRows = null;
        DiskKind.SelectedIndex = 0;
        DiskSearch.Clear();
        DiskList.ItemsSource = null;
        EnvSize.Text = ArchiveSize.Text = CacheSize.Text = "—";
        EnvHint.Text = ArchiveHint.Text = CacheHint.Text = "尚未扫描";
        DiskLocation.Text = "只统计当前实例的 Python、托管环境、快照及已识别的下载缓存。";
        DiskStatus.Text = "停止实例后可刷新占用。新环境优先使用 NTFS 透明压缩。";
        EmptyDisk.Text = "点击「刷新占用」查看详情";
        EmptyDisk.Visibility = Visibility.Visible;
        StorageState();
    }

    void StorageState()
    {
        var ready = CanManage && storageRows != null;
        ScanDisk.IsEnabled = CanManage;
        DiskKind.IsEnabled = DiskSearch.IsEnabled = DiskList.IsEnabled = ready;
        StopDisk.Visibility = operation == null ? Visibility.Collapsed : Visibility.Visible;
        var selected = ChosenEntries;
        DeleteDisk.IsEnabled = ClearDisk.IsEnabled = ready && selected.Length > 0;
        CompactDisk.IsEnabled = DeleteDisk.IsEnabled && selected.All(x => !x.Cache) && selected.Any(x => x.Compressed < x.Files);
        var cache = DiskKind.SelectedIndex == 3;
        SuggestDisk.Content = cache ? "选择当前缓存" : "选择旧副本";
        SuggestDisk.ToolTip = cache ? "选择当前筛选结果中所有可清理的下载" : "为每个核心保留最新一份历史环境，选择其余可见旧副本";
        SuggestDisk.IsEnabled = ready && Suggestions().Any();
        DiskSelection.Text = $"已选 {selected.Length} 项   ·   预计释放 {Format(selected.Sum(x => x.Allocated))}";
    }

    IEnumerable<StorageEntry> Suggestions()
    {
        if (DiskKind.SelectedIndex == 3) return VisibleRows.Select(x => x.Entry).Where(x => x.CanDelete && x.Cache);
        var older = StorageManager.OlderHistory((storageRows ?? []).Select(x => x.Entry)).ToHashSet();
        return VisibleRows.Select(x => x.Entry).Where(older.Contains);
    }

    async void RescanStorage(object sender, RoutedEventArgs e) => await ScanStorage();

    async Task ScanStorage(string message = "")
    {
        if (!CanManage) return;
        ResetStorage();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        operation = cts;
        ManagementState();
        EmptyDisk.Text = "正在统计磁盘占用…";
        try
        {
            var entries = await DiskManager.ScanAsync(ShowProgress(DiskStatus), cts.Token);
            PopulateStorage(entries, message);
        }
        catch (OperationCanceledException) { DiskStatus.Text = "已停止扫描。"; }
        catch (Exception ex) { DiskStatus.Text = ex.Message; Write(ex.Message); }
        finally
        {
            operation = null;
            if (storageRows == null) EmptyDisk.Text = "请重新扫描";
            UpdatePreview();
            ManagementState();
        }
    }

    void PopulateStorage(List<StorageEntry> entries, string message)
    {
        var envs = entries.Where(x => !x.Cache && x.Kind != StorageKind.Snapshot).ToList();
        var archives = entries.Where(x => x.Kind == StorageKind.Snapshot).ToList();
        var cache = entries.Where(x => x.Cache).ToList();
        EnvSize.Text = Format(envs.Sum(x => x.Allocated));
        EnvHint.Text = $"历史 {envs.Count(x => x.Kind == StorageKind.History)}  ·  孤立 {envs.Count(x => x.Kind == StorageKind.Orphan)}";
        ArchiveSize.Text = Format(archives.Sum(x => x.Allocated));
        ArchiveHint.Text = $"{archives.Count} 份快照  ·  受保护";
        CacheSize.Text = Format(cache.Sum(x => x.Allocated));
        CacheHint.Text = $"{cache.Count} 个文件  ·  按需重下";
        storageRows = entries.Select(x => new StorageRow(x)).ToList();
        FilterStorage(this, null);
        var unknown = entries.Count(x => x.Kind == StorageKind.Unknown);
        DiskStatus.Text = message + $"共占用 {Format(entries.Sum(x => x.Allocated))}。原始 Python、各核心绑定环境和快照受保护。" +
            (unknown > 0 ? $"另有 {unknown} 项需核对，部分占用可能未统计。" : "");
    }

    void FilterStorage(object sender, RoutedEventArgs? e)
    {
        if (storageRows == null) return;
        string term = DiskSearch.Text.Trim();
        bool Matches(StorageEntry x) => DiskKind.SelectedIndex switch
        {
            1 => x.Kind == StorageKind.History,
            2 => x.Kind == StorageKind.Orphan,
            3 => x.Cache,
            4 => !x.CanDelete,
            _ => true
        };
        // Hidden selections must never be submitted after a filter change.
        foreach (var row in storageRows) row.Chosen = false;
        var visible = storageRows.Where(r => Matches(r.Entry) &&
            $"{r.Entry.Category} {r.Entry.Label} {r.Entry.Detail} {r.Entry.Path}".Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
        DiskList.ItemsSource = visible;
        DiskList.SelectedItem = visible.FirstOrDefault();
        EmptyDisk.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyDisk.Text = "没有符合条件的项目";
        DiskStatus.Text = DiskKind.SelectedIndex switch
        {
            1 => "「选择旧副本」为每个核心保留最新一份历史环境。也可逐项勾选。",
            2 => "所属核心目录已缺失，且该核心未被选择或列入回滚历史。请确认不再需要后再清理。",
            3 => "仅清理当前实例的安装包和超过 24 小时的下载残留。后续安装可能需要重新下载。",
            _ => "按磁盘占用从大到小排列。更改筛选条件会取消勾选。"
        };
        StorageState();
    }

    void StorageDetail(object sender, SelectionChangedEventArgs e)
    {
        var item = (DiskList.SelectedItem as StorageRow)?.Entry;
        DiskLocation.Text = item == null ? "" : $"逻辑大小 {Format(item.Logical)}   ·   {item.Path}";
        DiskLocation.ToolTip = item?.Path;
    }

    void StorageChecked(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: StorageRow row } box)
        {
            row.Chosen = box.IsChecked == true;
            DiskList.SelectedItem = row;
            StorageState();
        }
    }

    void ClearStorage(object sender, RoutedEventArgs e) => FilterStorage(this, null);

    void SelectStorage(object sender, RoutedEventArgs e)
    {
        var choices = Suggestions().ToHashSet();
        foreach (var row in VisibleRows) row.Chosen = choices.Contains(row.Entry);
        DiskList.Items.Refresh();
        StorageState();
    }

    async void CompactStorage(object sender, RoutedEventArgs e)
    {
        var selected = ChosenEntries;
        if (!CanManage || selected.Length == 0 || selected.Any(x => x.Cache)) return;
        var manager = DiskManager;
        string? result = null;
        await ExecuteJob("压缩环境副本", $"对所选 {selected.Length} 个未绑定环境启用 NTFS 文件压缩，保留全部内容和路径。读取时会额外消耗 CPU，节省量取决于文件。取消后已压缩的文件仍可使用。",
            async (_, token) =>
            {
                var saved = await manager.CompactAsync(selected, ShowProgress(DiskStatus), token);
                return result = $"压缩完成，节省 {Format(Math.Max(saved, 0))}。";
            }, DiskStatus, 120);
        if (storageRows == null) await ScanStorage(result ?? "压缩未全部完成。");
    }

    async void CleanStorage(object sender, RoutedEventArgs e)
    {
        var selected = ChosenEntries;
        if (!CanManage || selected.Length == 0) return;
        var detail = string.Join("\n", selected.Take(6).Select(x => $"{x.Category}  ·  {x.Core}  ·  {x.Label}"));
        if (selected.Length > 6) detail += $"\n…另有 {selected.Length - 6} 项";
        var summary = $"永久删除 {selected.Count(x => !x.Cache)} 个环境和 {selected.Count(x => x.Cache)} 个缓存文件，预计释放 {Format(selected.Sum(x => x.Allocated))}。";
        var manager = DiskManager;
        string? result = null;
        await ExecuteJob("确认清理存储", summary + "\n\n" + detail +
            "\n\n删除后无法撤销，已删除的环境将无法切回。取消仅停止后续项目。",
            async (_, token) =>
            {
                var size = await manager.DeleteAsync(selected, ShowProgress(DiskStatus), token);
                return result = $"已清理 {selected.Length} 项，估计释放 {Format(size)}。";
            }, DiskStatus, 60);
        if (storageRows == null) await ScanStorage(result ?? "清理未全部完成，请核对剩余项目。");
    }
}
