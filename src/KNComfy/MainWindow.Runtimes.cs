using System.Windows;
using System.Windows.Controls;

namespace KNComfy;

public partial class MainWindow
{
    private ManagedRuntime? runtime;
    private string? runtimeError;
    private RuntimeManager Environments => new(bundle!, profiles.Folder(bundle!), selection.Active);

    private void SetupRuntimeChoices()
    {
        PythonChoice.ItemsSource = RuntimeSpec.Packages.Keys;
        TorchChoice.ItemsSource = RuntimeSpec.Vision.Keys;
        Backend.ItemsSource = RuntimeSpec.Builds.Values;
        PythonChoice.SelectedIndex = TorchChoice.SelectedIndex = Backend.SelectedIndex = 0;
    }

    private void LoadRuntime(Bundle selected)
    {
        runtime = null;
        runtimeError = null;
        repairPlan = null;
        RepairPanel.Visibility = Visibility.Collapsed;
        RuntimeChoices.ItemsSource = null;
        Issues.ItemsSource = null;
        AuditStatus.Text = "按当前解释器核对核心、已安装包及启用插件的依赖，含启动时全局禁用的插件。仅检查声明，不执行插件脚本。";
        RuntimeCore.Text = selection.Active == null ? Cores.Original : "独立核心   /   " + selection.Active;
        RuntimeTitle.Text = $"整合包   ·   Python {selected.PythonVersion}   ·   PyTorch {selected.Torch}";
        RuntimePath.Text = selected.Python;
        RuntimeStatus.Text = "环境选择按核心保存，切换或回滚核心时自动跟随。";
        RuntimeCount.Text = "尚未为此核心安装独立环境。";
        try
        {
            RuntimeChoices.ItemsSource = Environments.Installed();
            runtime = Environments.Active();
            if (runtime != null)
            {
                RuntimeTitle.Text = runtime.Spec.ToString();
                RuntimePath.Text = runtime.Interpreter;
                PythonVersion.Text = runtime.Spec.Python;
                TorchVersion.Text = $"{runtime.Spec.Torch}+{runtime.Spec.Build}";
                if (runtime.Spec.Build == "cpu") RuntimeStatus.Text = "CPU 环境启动时固定使用 --cpu，忽略显存模式。";
            }
        }
        catch (Exception ex)
        {
            runtimeError = RuntimeStatus.Text = ex.Message;
            RuntimeTitle.Text = "无法读取所选环境";
            RuntimePath.Text = "";
        }
        RuntimePicker.Visibility = RuntimeChoices.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (RuntimeChoices.Items.Count > 0)
        {
            RuntimeCount.Text = $"本核心有 {RuntimeChoices.Items.Count} 个独立环境。恢复整合包 Python 会保留所有独立环境。";
            RuntimeChoices.SelectedIndex = 0;
        }
        LoadSnapshots();
    }

    private void RuntimeState()
    {
        var idle = CanManage && !invalidSelection;
        RuntimeOptions.IsEnabled = RuntimeChoices.IsEnabled = idle;
        InspectRuntime.IsEnabled = idle && runtimeError == null;
        PreviewFix.IsEnabled = CreateBackup.IsEnabled = InspectRuntime.IsEnabled;
        ApplyFix.IsEnabled = idle && repairPlan?.Available == true;
        RecoverBackup.IsEnabled = SnapshotChoice.IsEnabled = idle && SnapshotChoice.Items.Count > 0;
        BindRuntime.IsEnabled = idle && RuntimeChoices.SelectedItem is ManagedRuntime item && item.Id != runtime?.Id;
        UseBundled.IsEnabled = idle && (runtime != null || runtimeError != null);
        CancelRuntime.Visibility = operation == null ? Visibility.Collapsed : Visibility.Visible;
        RuntimeProgress.Visibility = CancelRuntime.Visibility;
        RuntimeProgress.IsIndeterminate = operation != null;
    }

    private void RuntimeChosen(object sender, SelectionChangedEventArgs e) => RuntimeState();

    private async void InstallRuntime(object sender, RoutedEventArgs e)
    {
        if (PythonChoice.SelectedItem is not string python || TorchChoice.SelectedItem is not string torch ||
            Backend.SelectedItem is not string label) return;
        var backend = RuntimeSpec.Builds.Single(x => x.Value == label).Key;
        var spec = new RuntimeSpec(python, torch, backend);
        var manager = Environments;
        var progress = new Progress<string>(message =>
        {
            if (operation == null) return;
            RuntimeStatus.Text = message;
            if (!message.EndsWith('%')) Write(message);
        });
        await ExecuteJob("安装独立环境", $"{RuntimeCore.Text}\n{spec}\n\n将从 NuGet、PyPI 和 PyTorch 官方源下载到 KNComfy 本地目录，用 uv 解析依赖。GPU 环境可能占用十余 GB，需要兼容的 NVIDIA 驱动。安装期间将运行新解释器并测试张量计算。现有环境保持不变。",
            async (_, token) =>
            {
                await manager.CreateAsync(spec, ((IProgress<string>)progress).Report, token);
                return "安装及验证完成。点击「启用所选环境」用于下次启动。";
            }, RuntimeStatus, 120);
    }

    private async void ChooseInterpreter(object sender, RoutedEventArgs e)
    {
        if (RuntimeChoices.SelectedItem is not ManagedRuntime item) return;
        var manager = Environments;
        await ExecuteJob("启用独立环境", $"{RuntimeCore.Text}\n{item}\n{item.Interpreter}\n\n建议先检测插件依赖冲突。",
            (_, _) =>
            {
                manager.Select(item.Id);
                return Task.FromResult("已绑定独立环境，下次启动生效。");
            }, RuntimeStatus);
    }

    private async void RestoreInterpreter(object sender, RoutedEventArgs e)
    {
        var manager = Environments;
        await ExecuteJob("恢复整合包 Python", $"仅取消当前核心的独立环境绑定。\n{bundle?.Python}",
            (_, _) => { manager.Select(null); return Task.FromResult("已恢复使用整合包 Python。"); }, RuntimeStatus);
    }

    private async void InspectDependencies(object sender, RoutedEventArgs e) => await Audit(false);
    private async void ReviewRepair(object sender, RoutedEventArgs e) => await Audit(true);

    private async Task Audit(bool preview)
    {
        if (!CanManage || bundle == null) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        operation = cts;
        repairPlan = null;
        RepairPanel.Visibility = Visibility.Collapsed;
        ManagementState();
        AuditStatus.Text = "正在读取包元数据与依赖清单…";
        Issues.ItemsSource = null;
        try
        {
            if (preview)
            {
                repairPlan = await Environments.PlanRepairsAsync(cts.Token);
                RepairPanel.Visibility = Visibility.Visible;
                RepairDescription.Text = repairPlan.Description;
                ApplyFix.Visibility = repairPlan.Available ? Visibility.Visible : Visibility.Collapsed;
            }
            var result = repairPlan?.Before ?? await DependencyCheck.InspectAsync(bundle, profiles.Folder(bundle), cts.Token);
            Issues.ItemsSource = result.Issues;
            AuditStatus.Text = result.Summary;
            if (preview) RepairPanel.BringIntoView();
            else AuditStatus.BringIntoView();
            Write(result.Summary);
            foreach (var issue in result.Issues) Write($"{issue.Source}  ·  {issue.Requirement}  ·  {issue.Problem}");
        }
        catch (OperationCanceledException) { AuditStatus.Text = "已取消或超时。"; }
        catch (Exception ex) { AuditStatus.Text = "检测失败，详情见运行日志。"; Write(ex.Message); }
        finally { operation = null; UpdatePreview(); ManagementState(); }
    }
}
