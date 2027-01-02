using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;

namespace KNComfy;

public partial class MainWindow
{
    private RepairPlan? repairPlan;

    private void OpenSnapshots(object sender, RoutedEventArgs e) => Open(Environments.ArchiveRoot);

    private void LoadSnapshots()
    {
        SnapshotChoice.ItemsSource = null;
        try
        {
            var items = Environments.Snapshots();
            SnapshotChoice.ItemsSource = items;
            if (items.Count > 0) SnapshotChoice.SelectedIndex = 0;
            SnapshotHint.Text = $"{items.Count} 份快照   ·   保存解释器、包和依赖层。还原至新目录，保留当前环境。";
        }
        catch (Exception e) { SnapshotHint.Text = e.Message; }
        SnapshotPicker.Visibility = SnapshotChoice.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Action<string> ShowProgress(TextBlock status)
    {
        IProgress<string> progress = new Progress<string>(line =>
        {
            if (operation == null) return;
            status.Text = line;
            if (!line.EndsWith('%')) Write(line);
        });
        return progress.Report;
    }

    private async void SaveRuntime(object sender, RoutedEventArgs e)
    {
        var manager = Environments;
        var show = ShowProgress(RuntimeStatus);
        await ExecuteJob("创建环境快照", $"{RuntimeCore.Text}\n{RuntimePath.Text}\n\n完整复制当前 Python 和依赖层。请预留与环境大小相当的磁盘空间。快照仅保存在本机，不包含插件源码和模型。",
            async (_, token) => "快照已保存  ·  " + await manager.CreateSnapshotAsync(show, token), RuntimeStatus, 120);
    }

    private async void RecoverRuntime(object sender, RoutedEventArgs e)
    {
        if (SnapshotChoice.SelectedItem is not RuntimeSnapshot snapshot) return;
        var manager = Environments;
        var show = ShowProgress(RuntimeStatus);
        await ExecuteJob("还原并启用环境", $"{snapshot}\n\n校验后在新目录还原，并为当前核心启用。不会改动原解释器、插件源码或模型。",
            async (_, token) =>
            {
                var item = await manager.RestoreAsync(snapshot.Id, show, token);
                return $"已还原并启用  ·  {item.Spec}";
            }, RuntimeStatus, 120);
    }

    private async void ApplyRepair(object sender, RoutedEventArgs e)
    {
        if (repairPlan is not { Available: true } plan) return;
        await RepairCopy(plan, RuntimeStatus);
    }

    private async Task RepairCopy(RepairPlan plan, TextBlock status)
    {
        var manager = Environments;
        var show = ShowProgress(status);
        string? repaired = null;
        await ExecuteJob("修复独立副本", $"{plan.Description}\n\n创建完整快照后仅修复新副本。请预留至少两倍环境大小的空间。将联网获取 PyPI wheel，并运行副本中的 Python 验证。当前环境保持不变。",
            async (_, token) =>
            {
                var result = await manager.RepairAsync(plan, show, token);
                repaired = result.Runtime.Id;
                Write(result.After.Summary);
                if (result.Verification.Length > 0) Write(result.Verification);
                Write("修复副本  ·  " + result.Runtime.Interpreter);
                foreach (var issue in result.After.Issues)
                    Write($"副本复检  ·  {issue.Source}  ·  {issue.Requirement}  ·  {issue.Problem}");
                var cv = result.After.Issues.Count(i => i.OpenCv);
                return $"副本复检  ·  {result.Before.Issues.Count} → {result.After.Issues.Count} 项，含 {cv} 项 OpenCV 声明。详情见运行日志。点击「启用所选环境」使用副本。";
            }, status, 120);
        if (repaired != null && status == DiagnosticStatus && Diagnostics.IsVisible)
        {
            Nav.SelectedIndex = Array.IndexOf(pages, Runtimes);
            RuntimeStatus.Text = status.Text;
            RuntimeChoices.SelectedItem = RuntimeChoices.Items.OfType<ManagedRuntime>().FirstOrDefault(r => r.Id == repaired);
            RuntimePicker.BringIntoView();
        }
    }

    private async void PickMigration(object sender, RoutedEventArgs e)
    {
        if (bundle == null || !CanManage) return;
        var pick = new OpenFolderDialog { Title = "选择来源整合包、核心或 custom_nodes 目录" };
        if (pick.ShowDialog(this) != true) return;
        await MigratePlugins(pick.FolderName);
    }

    private async Task MigratePlugins(string source)
    {
        if (bundle == null || !CanManage) return;
        try
        {
            var manager = new PluginManager(bundle, profiles.Folder(bundle));
            var list = manager.PreviewMigration(source);
            var dialog = new MigrationWindow(list, source, bundle.Core) { Owner = this, Icon = Icon };
            if (dialog.ShowDialog() != true) return;
            var selected = list.Where(x => x.Available && x.Chosen).Select(x => x.Folder).ToArray();
            var show = ShowProgress(JobStatus);
            await ExecuteJob("批量迁移插件", $"从 {source}\n复制 {selected.Length} 个插件到 {bundle.Core}\\custom_nodes。\n\n包含插件目录内的配置、脚本和 Git 历史，保留启用状态。请只复制可信来源。迁移期间不会运行安装脚本，启用后会执行第三方代码。",
                async (m, token) =>
                {
                    var count = await m.MigrateAsync(source, selected, show, token);
                    return $"已迁移 {count} 个插件。请到「运行环境」检测依赖。";
                }, JobStatus, 120);
        }
        catch (Exception ex) { Error(ex); }
    }
}
