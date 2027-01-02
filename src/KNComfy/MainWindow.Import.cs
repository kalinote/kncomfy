using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace KNComfy;

public partial class MainWindow
{
    BundleMigration? import;
    bool importing;

    void SetImportState()
    {
        OpenImport.IsEnabled = ImportSourceFields.IsEnabled = ImportChoices.IsEnabled = ImportPlugins.IsEnabled = CanManage;
        ExitImport.IsEnabled = !importing;
        ChangeSource.IsEnabled = !importing;
        StopImport.Visibility = importing ? Visibility.Visible : Visibility.Collapsed;
    }

    void ResetImport()
    {
        ImportPanel.Visibility = Visibility.Collapsed;
        InstanceOverview.Visibility = Visibility.Visible;
        ClearReview();
    }

    void ClearReview()
    {
        import = null;
        ImportFiles.ItemsSource = null;
        ImportSourceCard.Visibility = Visibility.Visible;
        ImportReview.Visibility = ImportResults.Visibility = Visibility.Collapsed;
        ImportStatus.Text = "";
    }

    void BeginImport(object sender, RoutedEventArgs e)
    {
        if (!CanManage || bundle == null) return;
        ClearReview();
        ImportTarget.Text = "接收实例   " + bundle.Root;
        WorkflowLocation.SelectedIndex = 0;
        WorkflowCustom.Text = "";
        WorkflowCustom.Visibility = Visibility.Collapsed;
        ImportRoot.Text = "";
        try
        {
            var other = instances.Read().Items.FirstOrDefault(i => !InstanceCatalog.Same(i.Root, bundle.Root) &&
                File.Exists(Path.Combine(i.Root, ".launcher", "StableDiffusionWebUILauncher.exe")));
            if (other != null) ImportRoot.Text = other.Root;
        }
        catch (Exception ex) { ImportStatus.Text = ex.Message; }
        InstanceOverview.Visibility = Visibility.Collapsed;
        ImportPanel.Visibility = Visibility.Visible;
        ImportPanel.ScrollToTop();
    }

    void EndImport(object sender, RoutedEventArgs e) => ResetImport();

    void BackToSource(object sender, RoutedEventArgs e)
    {
        ClearReview();
        ImportPanel.ScrollToTop();
    }

    void ImportSourceChanged(object sender, RoutedEventArgs e)
    {
        if (ImportPanel == null || ImportFiles == null) return;
        ClearReview();
        WorkflowCustom.Visibility = WorkflowLocation.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    void ChooseImportSource(object sender, RoutedEventArgs e)
    {
        var pick = new OpenFolderDialog { Title = "选择旧整合包或 ComfyUI 核心目录" };
        if (pick.ShowDialog(this) != true) return;
        ImportRoot.Text = pick.FolderName;
        WorkflowLocation.SelectedIndex = 0;
        WorkflowCustom.Text = "";
    }

    void ChooseWorkflowSource(object sender, RoutedEventArgs e)
    {
        var pick = new OpenFolderDialog { Title = "选择已有的 workflows 文件夹" };
        if (pick.ShowDialog(this) != true) return;
        ClearReview();
        WorkflowLocation.SelectedIndex = 2;
        WorkflowCustom.Text = pick.FolderName;
    }

    async void ScanSource(object sender, RoutedEventArgs e)
    {
        if (!CanManage || bundle is not { } target) return;
        ClearReview();
        var root = ImportRoot.Text.Trim();
        int mode = WorkflowLocation.SelectedIndex;
        var custom = WorkflowCustom.Text;
        if (!Path.IsPathFullyQualified(root) || mode == 2 && !Path.IsPathFullyQualified(custom))
        {
            ImportStatus.Text = "请选择完整的来源路径。";
            return;
        }
        using var cancel = new CancellationTokenSource();
        operation = cancel;
        importing = true;
        ManagementState();
        ImportStatus.Text = "正在检查来源、模型和工作流…";
        try
        {
            var plan = await Task.Run(() =>
            {
                string? folder = mode == 2 ? custom : null;
                if (mode == 1)
                {
                    var from = Bundle.Scan(root);
                    var profile = profiles.Folder(from);
                    var core = new CoreManager(from, profile).Resolve();
                    var user = core.Release == null ? Path.Combine(profile, "user") : core.UserDirectory;
                    folder = Path.Combine(user, "default", "workflows");
                }
                var preview = new BundleMigration(target, profiles.Folder(target), root, folder);
                preview.Scan(cancel.Token);
                return preview;
            }, cancel.Token);
            import = plan;
            var flows = plan.Items.Count(i => i.Kind == ImportKind.Workflow);
            ImportSummary.Text = $"来源   {plan.Source}\n工作流 {flows}   ·   模型及配套文件 {plan.Items.Count - flows}   ·   未纳入 {plan.Skipped.Count}   ·   旧组件线索 {plan.Components.Count}" +
                (plan.Shared ? "\n当前仍共享来源模型库。核对迁移结果后再决定是否取消共享。" : "") +
                (flows == 0 ? "\n未找到工作流，可指定其他 workflows 文件夹。" : "");
            ImportDetails.Text = $"模型目标  {plan.Models}\n工作流目标  {plan.Workflows}\n" +
                "旧启动器组件仅作提示，不迁移或删除。Python、Git 和插件运行库可能仍有用途。\n" +
                string.Join("\n", plan.Components.Concat(plan.Skipped.Take(100))) +
                (plan.Skipped.Count > 100 ? "\n仅显示前 100 个未纳入项。" : "");
            ImportFiles.ItemsSource = plan.Items;
            ImportStatus.Text = "";
            ImportSourceCard.Visibility = Visibility.Collapsed;
            ImportReview.Visibility = ImportChoices.Visibility = Visibility.Visible;
            UpdateImportCount();
            ImportPanel.ScrollToTop();
        }
        catch (OperationCanceledException) { ImportStatus.Text = "已取消扫描。"; }
        catch (Exception ex) { ImportStatus.Text = ex.Message; }
        finally { EndImportOperation(); }
    }

    void EndImportOperation()
    {
        importing = false;
        operation = null;
        UpdatePreview();
        ManagementState();
    }

    void ImportCountChanged(object sender, RoutedEventArgs e) => UpdateImportCount();

    void UpdateImportCount()
    {
        if (import == null) return;
        var chosen = import.Items.Where(i => i.Selected).ToArray();
        ImportCount.Text = $"已选 {chosen.Length}   ·   新增 {StorageEntry.Format(chosen.Where(i => !i.Exists).Sum(i => i.Size))}   ·   已有 {chosen.Count(i => i.Exists)}";
        CopyImport.IsEnabled = chosen.Length > 0;
    }

    void SelectImportGroup(object sender, RoutedEventArgs e)
    {
        if (import == null || sender is not Button { Tag: string group }) return;
        foreach (var item in import.Items)
        {
            if (group == "None") item.Selected = false;
            else if (group == "Workflow" && item.Kind == ImportKind.Workflow ||
                     group == "Model" && item.Kind is ImportKind.Model or ImportKind.Companion)
                item.Selected = true;
        }
        ImportFiles.Items.Refresh();
        UpdateImportCount();
    }

    async void ImportFromSource(object sender, RoutedEventArgs e)
    {
        if (import is not { } plan || !CanManage) return;
        Nav.SelectedIndex = Array.IndexOf(pages, Nodes);
        await MigratePlugins(plan.Source);
    }

    async void RunImport(object sender, RoutedEventArgs e)
    {
        if (!CanManage || bundle == null || import is not { } plan) return;
        var selected = plan.Items.Where(i => i.Selected).ToArray();
        if (selected.Length == 0) return;
        string warning = selected.Any(i => i.Kind == ImportKind.LegacyWeight) ?
            "\n包含可能在加载时执行代码的权重。请只迁移可信文件。\n" : "";
        if (MessageBox.Show(this, $"来源  {plan.Source}\n模型目标  {plan.Models}\n工作流目标  {plan.Workflows}\n\n{ImportCount.Text}\n{warning}\n请停止两个实例。逐项校验，不会覆盖或删除现有文件。取消时保留已完成项。继续吗？",
            "确认迁移", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        using var cancel = new CancellationTokenSource();
        operation = cancel;
        importing = true;
        ManagementState();
        ImportStatus.Text = "准备复制并校验…";
        ImportStatus.BringIntoView();
        try
        {
            if (!InstanceCatalog.Same(plan.Workflows, BundleMigration.WorkflowFolder(bundle, profiles.Folder(bundle))))
                throw new IOException("工作流目标已变化，请重新扫描。");
            IProgress<string> progress = new Progress<string>(line => { if (operation == cancel) ImportStatus.Text = line; });
            var result = await Task.Run(() => plan.Copy(selected, progress.Report, cancel.Token), cancel.Token);
            ImportStatus.Text = result.Summary;
            ImportResults.Text = "请启动接收实例核对模型和工作流。插件需要单独迁移，工作流里的绝对路径和输入图片需要自行核对。" +
                (plan.Shared ? "\n共享模型库仍指向旧目录。确认所需资源已独立可用前请保留旧目录。" : "") +
                (result.Conflicts.Count > 0 ? "\n保留目标原文件\n" + string.Join("\n", result.Conflicts) : "");
            ImportResults.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) { ImportStatus.Text = "已取消。已校验的文件保留，可重新扫描继续。"; }
        catch (Exception ex) { ImportStatus.Text = ex.Message + "\n已完成项保留，请重新扫描。"; }
        finally
        {
            ImportChoices.Visibility = Visibility.Collapsed;
            EndImportOperation();
            ImportPanel.ScrollToEnd();
        }
    }
}
