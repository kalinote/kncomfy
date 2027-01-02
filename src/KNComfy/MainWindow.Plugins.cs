using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace KNComfy;

public partial class MainWindow
{
    public static readonly DependencyProperty CanManageProperty =
        DependencyProperty.Register(nameof(CanManage), typeof(bool), typeof(MainWindow), new PropertyMetadata(false));
    public bool CanManage
    {
        get => (bool)GetValue(CanManageProperty);
        private set => SetValue(CanManageProperty, value);
    }

    private CancellationTokenSource? operation;
    private readonly HashSet<string> importFailures = new(StringComparer.OrdinalIgnoreCase);

    private void ManagementState()
    {
        bool idle = operation == null && session == null;
        InstallPanel.IsEnabled = CanManage = idle && bundle?.Ready == true;
        RestoreButton.IsEnabled = CanManage && SavedNodes.SelectedIndex >= 0;
        CancelJob.Visibility = operation == null ? Visibility.Collapsed : Visibility.Visible;
        CancelCore.Visibility = CancelStore.Visibility = CancelJob.Visibility;
        CatalogState();
        CatalogHints();
        RuntimeState();
        OptionsPanel.IsEnabled = Pick.IsEnabled = Rescan.IsEnabled = idle;
        InstanceState();
        PackageState();
        StorageState();
        DownloadState();
        if (operation != null) Power.IsEnabled = false;
        if (bundle != null)
        {
            var count = bundle.Nodes.Count(x => !x.Disabled);
            JobStatus.Text = session != null ? "实例运行期间仅可查看。请停止实例后再管理插件。" :
                !bundle.Ready ? "请先选择完整的整合包。" :
                SkipNodes.IsChecked == true ? "启动设置已全局禁用节点。取消该选项后才会加载已启用项。" :
                $"下次启动将加载 {count} 个已启用的目录。";
        }
    }

    private void RefreshBackups()
    {
        if (bundle == null) return;
        var list = new PluginManager(bundle, profiles.Folder(bundle)).Backups();
        SavedNodes.ItemsSource = list;
        SavedNodes.SelectedIndex = list.Count == 0 ? -1 : 0;
        RestoreButton.IsEnabled = CanManage && list.Count > 0;
        ShowBackups.Content = $"备份与还原  ({list.Count})";
    }

    private void ToggleBackups(object sender, RoutedEventArgs e)
    {
        try
        {
            RefreshBackups();
            BackupPanel.Visibility = BackupPanel.IsVisible ? Visibility.Collapsed : Visibility.Visible;
            if (SavedNodes.Items.Count == 0) JobStatus.Text = "暂无备份。卸载、更新和覆盖还原前会自动保留旧目录。";
        }
        catch (Exception ex) { Error(ex); }
    }

    private void CancelOperation(object sender, RoutedEventArgs e) => operation?.Cancel();

    private async Task ExecuteJob(string title, string description,
        Func<PluginManager, CancellationToken, Task<string>> execute, TextBlock? feedback = null, int minutes = 10)
    {
        if (!CanManage || bundle == null) return;
        if (MessageBox.Show(this, description + "\n\n请先关闭外部启动的 ComfyUI。确认继续吗？",
            title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(minutes));
        operation = cts;
        ManagementState();
        JobStatus.Text = title + "…";
        if (feedback != null)
        {
            feedback.Text = JobStatus.Text;
            feedback.BringIntoView();
        }
        Write(JobStatus.Text);
        string result;
        try
        {
            result = await execute(new PluginManager(bundle, profiles.Folder(bundle)), cts.Token);
            importFailures.Clear();
        }
        catch (OperationCanceledException) { result = "任务已取消或超时。"; }
        catch (Exception ex) { result = "操作失败，请查看日志。"; Error(ex); }
        finally
        {
            operation = null;
            LoadBundle(bundle.Root, preserveSettings: true);
        }
        JobStatus.Text = result + "  ·  " + JobStatus.Text;
        if (feedback != null)
        {
            feedback.Text = result;
            feedback.BringIntoView();
        }
        Write(result);
    }

    private async void InstallUrl(object sender, RoutedEventArgs e)
    {
        var url = Repository.Text.Trim();
        try
        {
            var name = PluginManager.NameFromUrl(url);
            await ExecuteJob("安装 " + name, $"{url}\n将下载仓库代码。启动时会执行启用的第三方插件，安装时不运行其脚本。",
                (manager, token) => manager.InstallAsync(url, token));
        }
        catch (Exception ex) { Error(ex); }
    }

    private async void InstallLocal(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择本地 Git 仓库（仅安装已提交的内容）" };
        if (dialog.ShowDialog(this) == true)
            await ExecuteJob("从本地仓库安装", dialog.FolderName + "\n仅克隆已提交内容，不运行安装脚本。",
                (manager, token) => manager.InstallLocalAsync(dialog.FolderName, token));
    }

    private async void Restore(object sender, RoutedEventArgs e)
    {
        if (SavedNodes.SelectedItem is NodeBackup backup)
            await ExecuteJob("还原节点", backup.Label + "\n同名节点会先备份。将恢复此版本当时的启用状态。",
                (manager, _) => { manager.Restore(backup); return Task.FromResult("已还原 " + backup.Name); });
    }

    private async void NodeCommand(object sender, RoutedEventArgs e)
    {
        if (bundle == null || sender is not Button { DataContext: NodeInfo node, Tag: string action }) return;
        var selected = bundle;
        try
        {
            switch (action)
            {
                case "toggle":
                    await ExecuteJob(node.ToggleLabel + " " + node.Name, "通过添加或移除 .disabled 目录后缀切换状态。这也会影响其他启动器。",
                        (manager, _) => { manager.Toggle(node); return Task.FromResult("已" + node.ToggleLabel + " " + node.Name); });
                    break;
                case "remove":
                    await ExecuteJob("卸载 " + node.Name, "节点目录将移入 ComfyUI\\.kncomfy\\backups，可在「备份与还原」中恢复。不会卸载共享依赖。",
                        (manager, _) => { manager.Remove(node); return Task.FromResult("已移至备份 " + node.Name); });
                    break;
                case "update":
                    await ExecuteJob("更新 " + node.Name, $"从 {node.Source} 更新当前分支，保留原启用状态并备份旧目录。更新后请检查依赖。",
                        (manager, token) => manager.UpdateAsync(node, token));
                    break;
                case "packages":
                    if (node.Disabled) { JobStatus.Text = "请先启用该插件再补装依赖。"; return; }
                    var packages = Layers.Requirements(node);
                    await ExecuteJob("补装依赖 · " + node.Name,
                        "从 PyPI 解析下列依赖及其子依赖，只安装 wheel 到独立目录。加载插件时可能影响其他节点的包版本，不执行 install.py。\n\n" +
                        string.Join(", ", packages.Take(16)) + (packages.Length > 16 ? $" 等 {packages.Length} 项" : ""),
                        (_, token) => Layers.InstallAsync(selected, node, profiles.Folder(selected), token));
                    break;
            }
        }
        catch (Exception ex) { Error(ex); }
    }

    private void ReceiveLog(Session run, string line)
    {
        if (run != session) return;
        Write(line);
        if (line.Contains("(IMPORT FAILED)") || line.Contains("(PRESTARTUP FAILED)"))
        {
            var clean = System.Text.RegularExpressions.Regex.Replace(line, @"\x1B\[[0-9;]*m", "");
            importFailures.Add(Path.GetFileName(clean.Trim()));
            Checks();
        }
    }
}
