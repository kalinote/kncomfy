using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace KNComfy;

public partial class MainWindow
{
    public record PackageRow(PackageInfo Item, string Label);
    PackageInventory? inventory;
    PackagePlan? pending;
    PackageInfo? SelectedPackage => (PackageList.SelectedItem as PackageRow)?.Item;
    const string Latest = "最新稳定版";

    void ResetPackages()
    {
        inventory = null;
        DismissPlan();
        PackageList.ItemsSource = null;
        PackageSearch.Clear();
        LocksOnly.IsChecked = false;
        IndexName.Clear();
        IndexEdited(this, null);
        PackagePath.Text = runtime?.Interpreter ?? bundle?.Python;
        PackageCount.Text = "已安装包";
        PackageStatus.Text = "停止实例后点击刷新，查看当前 Python 和插件依赖层。";
        ShowDetails();
        PackageState();
    }

    void PackageState()
    {
        bool ready = CanManage && !invalidSelection && runtimeError == null;
        var item = SelectedPackage;
        bool loaded = ready && inventory != null && pending == null;
        ScanPackages.IsEnabled = ready;
        PackageInstallBar.IsEnabled = PickWheel.IsEnabled = PluginDeps.IsEnabled = loaded;
        PackageList.IsEnabled = PackageSearch.IsEnabled = LocksOnly.IsEnabled = operation == null && pending == null;
        PinPackage.IsEnabled = loaded && item != null && !PackagePolicy.Protected(item.Name);
        bool editable = PinPackage.IsEnabled && item is { Layer: false, Duplicate: false } && !inventory!.Pins.ContainsKey(item.Name);
        UpgradePackage.IsEnabled = editable;
        RemovePackage.IsEnabled = editable && !inventory!.UsedBy(item!.Name).Any();
        CancelPackages.Visibility = operation == null ? Visibility.Collapsed : Visibility.Visible;
        ConfirmPackages.IsEnabled = ready && pending != null;
        DiscardPackages.IsEnabled = operation == null;
    }

    async Task PackageJob(string text, Func<RuntimeManager, CancellationToken, Task<string>> run)
    {
        if (!CanManage || invalidSelection || runtimeError != null) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        operation = cts;
        ManagementState();
        PackageStatus.Text = text;
        try { PackageStatus.Text = await run(Environments, cts.Token); }
        catch (OperationCanceledException) { PackageStatus.Text = "已取消或超时。"; }
        catch (Exception ex) { Write(ex.Message); PackageStatus.Text = ex.Message; }
        finally
        {
            operation = null;
            ManagementState();
            UpdatePreview();
        }
    }

    async void ScanPackageList(object sender, RoutedEventArgs e) => await RefreshPackages();

    Task RefreshPackages(string message = "")
    {
        DismissPlan();
        return PackageJob("读取包信息与依赖声明…", async (manager, token) =>
        {
            var data = await manager.PackagesAsync(token);
            if (data.Interpreter != (runtime?.Interpreter ?? bundle!.Python))
                throw new IOException("其他窗口切换了环境，请重新扫描实例。");
            inventory = data;
            PackagePath.Text = data.Interpreter;
            PackageCount.Text = $"已安装 {data.Report.Packages} 个包";
            FilterPackages(this, null);
            return message + data.Report.Summary;
        });
    }

    void FilterPackages(object sender, RoutedEventArgs? e)
    {
        if (inventory == null) return;
        var keep = SelectedPackage?.Name;
        var term = PackageSearch.Text.Trim().Replace('_', '-');
        var rows = inventory.Report.Inventory
            .Where(p => LocksOnly.IsChecked != true || inventory.Pins.ContainsKey(p.Name) || PackagePolicy.Protected(p.Name))
            .Where(p => (p.Name + " " + p.Version).Contains(term, StringComparison.OrdinalIgnoreCase))
            .Select(p => new PackageRow(p, inventory.LockLabel(p))).ToList();
        PackageMatches.Text = $"本地筛选   ·   {rows.Count} 项";
        PackageList.ItemsSource = rows;
        PackageList.SelectedItem = rows.Find(p => p.Item.Name == keep) ?? rows.FirstOrDefault();
        ShowDetails();
    }

    void PickPackage(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedPackage is { } item) IndexName.Text = item.Name;
        ShowDetails();
    }

    void ShowDetails()
    {
        var item = SelectedPackage;
        PackageTitle.Text = item == null ? "选择一个已安装包" : $"{item.Name}   {item.Version}";
        PackageLocation.Text = item?.Location ?? "";
        ReverseDeps.Text = ForwardDeps.Text = "—";
        PackageTip.Text = "在上方输入准确包名可查询 PyPI 版本。";
        if (inventory != null && item != null)
        {
            var locked = inventory.Pins.ContainsKey(item.Name);
            PinPackage.Content = locked ? "解锁" : "锁定";
            var consumers = inventory.UsedBy(item.Name).ToList();
            if (consumers.Count > 0) ReverseDeps.Text = string.Join("\n", consumers.Select(x => $"{x.Owner}  ·  {x.Requirement}"));
            var projects = inventory.IndirectProjects(item.Name).ToList();
            if (projects.Count > 0) ReverseDeps.Text += "\n\n间接影响  ·  " + string.Join("、", projects);
            var deps = inventory.Needs(item.Name).ToList();
            if (deps.Count > 0) ForwardDeps.Text = string.Join("\n", deps.Select(x => x.Requirement));
            PackageTip.Text = PackagePolicy.Protected(item.Name) ? "关键组件受保护，请在「运行环境」调整。" :
                item.Layer || item.Duplicate ? "存在依赖层或重复安装，请先核对覆盖顺序。" :
                locked ? "已锁定版本，解锁后才可更改。" :
                "查询版本后可选择升级或降级。" + (consumers.Count > 0 ? "其他项目依赖此包，禁止卸载。" : "");
        }
        PackageState();
    }

    void IndexEdited(object sender, TextChangedEventArgs? e)
    {
        if (PackageVersions == null) return;
        PackageVersions.ItemsSource = new[] { Latest };
        PackageVersions.SelectedIndex = 0;
    }

    void IndexKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; GetPackageVersions(sender, e); }
    }

    async void GetPackageVersions(object sender, RoutedEventArgs e)
    {
        await PackageJob("正在匹配当前 Python 可用的 PyPI 版本…", async (manager, token) =>
        {
            var versions = await manager.VersionsAsync(IndexName.Text, token);
            PackageVersions.ItemsSource = versions.Prepend(Latest).ToList();
            PackageVersions.SelectedIndex = versions.Length > 0 ? 1 : 0;
            return versions.Length == 0 ? "没有找到适配此解释器的稳定版 wheel。" :
                $"找到 {versions.Length} 个适配版本。选择版本后点击「预览安装」核对变更。";
        });
    }

    async void TogglePin(object sender, RoutedEventArgs e)
    {
        if (inventory == null || SelectedPackage is not { } item) return;
        bool pin = !inventory.Pins.ContainsKey(item.Name);
        await PackageJob("核对当前版本…", async (manager, token) =>
        {
            await manager.SetPinAsync(inventory, item.Name, pin, token);
            inventory = await manager.PackagesAsync(token);
            FilterPackages(this, null);
            return (pin ? "已锁定 " : "已解锁 ") + item.Name + " " + item.Version;
        });
    }

    async void InstallFromIndex(object sender, RoutedEventArgs e)
    {
        var version = PackageVersions.SelectedItem as string;
        var name = IndexName.Text.Trim();
        bool installed = inventory?.Report.Inventory.Any(p => p.Name.Equals(name.Replace('_','-'), StringComparison.OrdinalIgnoreCase)) == true;
        await PreviewPackages(version == null || version == Latest ?
            new(installed ? PackageAction.Upgrade : PackageAction.Install, name) : new(PackageAction.Version, name, version));
    }

    async void UpgradeSelected(object sender, RoutedEventArgs e)
    {
        if (SelectedPackage is { } item) await PreviewPackages(new(PackageAction.Upgrade, item.Name));
    }

    async void UninstallPackage(object sender, RoutedEventArgs e)
    {
        if (SelectedPackage is { } item) await PreviewPackages(new(PackageAction.Remove, item.Name));
    }

    async void ResolvePlugins(object sender, RoutedEventArgs e) =>
        await PreviewPackages(new(PackageAction.PluginDependencies));

    async void InstallWheel(object sender, RoutedEventArgs e)
    {
        var pick = new OpenFileDialog { Title = "选择可信的本地 wheel", Filter = "Python wheel|*.whl" };
        if (pick.ShowDialog(this) == true) await PreviewPackages(new(PackageAction.LocalWheel, File: pick.FileName));
    }

    Task PreviewPackages(PackageRequest request) => PackageJob("正在解析依赖和版本锁…", async (manager, token) =>
    {
        var plan = await manager.PreviewPackagesAsync(inventory!, request, token);
        if (plan.Changes.Count == 0)
            return request.Action == PackageAction.PluginDependencies ?
                "没有可补装的声明。关键包、OpenCV 重叠、Git 或脚本依赖请在运行环境中核对。" : "当前版本已满足要求。";
        pending = plan;
        ChangeTitle.Text = $"待确认   ·   {plan.Changes.Count} 项变更";
        var affected = plan.Changes.SelectMany(change => inventory!.UsedBy(change.Name).Where(d => d.Project)
            .Select(d => d.Owner).Concat(inventory.IndirectProjects(change.Name))).Distinct().ToArray();
        PlanDetails.Text = plan.Summary + "\n\n" + (request.Action == PackageAction.Remove ? "只卸载选定包，保留其子依赖。" :
            request.File == null ? "来源   PyPI" : "本地文件   " + request.File + "\n依赖   PyPI") +
            (affected.Length == 0 ? "" : "\n涉及项目   " + string.Join("、", affected)) +
            (plan.Changes.Any(c => c.Source == "googletrans-py") ? "\nGoogle 翻译组件使用固定哈希的源码包，仅提取模块和许可，离线打包。" : "") +
            (plan.Changes.Any(c => c.Name == "argostranslate") ? "\nArgos 使用 PyPI 版，可能与插件指定的 Git 提交不同。" : "");
        PlanPanel.Visibility = Visibility.Visible;
        return $"按未压缩大小预留 {plan.CopyBytes / 1073741824d:N2} GiB，另需安装与下载空间。旧副本可在「存储管理」清理。";
    });

    void DismissPlan()
    {
        pending = null;
        PlanPanel.Visibility = Visibility.Collapsed;
    }

    void CancelPlan(object sender, RoutedEventArgs e)
    {
        DismissPlan();
        PackageState();
        PackageStatus.Text = "已放弃计划，环境未修改。";
    }

    async void ApplyPackagePlan(object sender, RoutedEventArgs e)
    {
        if (pending is not { } plan || !CanManage) return;
        var manager = Environments;
        var progress = ShowProgress(PackageStatus);
        bool success = false;
        await ExecuteJob("应用软件包变更", $"将执行预览中的 {plan.Changes.Count} 项变更。仅安装可信软件包。\n\n复制当前 Python，校验并在新副本中应用，复检通过后为当前核心启用副本。原环境保留，可在「运行环境」切回。请预留足够磁盘空间。",
            async (_, token) =>
            {
                var result = await manager.ApplyPackagesAsync(plan, progress, token);
                Write(plan.Summary + "\n" + result.Interpreter);
                success = true;
                return "已启用验证通过的副本。";
            }, PackageStatus, 120);
        if (success) await RefreshPackages("已启用新副本。");
    }
}
