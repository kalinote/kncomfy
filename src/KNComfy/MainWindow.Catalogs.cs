using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace KNComfy;

public partial class MainWindow
{
    public record ReleaseRow(CoreRelease Release, string Status, bool Local);
    private CoreManager Cores => new(bundle!, profiles.Folder(bundle!));
    private List<CoreRelease> remote = [], local = [];
    private CoreSelection selection = new(null, []);
    private bool invalidSelection;
    private StorePage? storePage;
    private string previousTerm = "";
    private CancellationTokenSource? fetching, searching;

    private void LoadCatalogs(Bundle result)
    {
        CoreVersion.Text = result.Version == "未识别" ? "版本未知" : "v" + result.Version;
        SelectedCore.Text = Cores.Original;
        selection = new(null, []);
        local = [];
        invalidSelection = false;
        try
        {
            selection = Cores.Read();
            if (selection.Active is { } release)
            {
                CoreVersion.Text = release.Tag + "  ·  独立";
                SelectedCore.Text = release.ToString();
            }
            local = Cores.Installed();
            Cores.Resolve();
            CoreStatus.Text = remote.Count == 0 ? "可离线使用已下载版本，点击刷新获取官方列表。" : $"最新正式版   {remote[0].Tag}";
        }
        catch (Exception ex)
        {
            invalidSelection = true;
            SelectedCore.Text = CoreVersion.Text = "版本不可用";
            CoreStatus.Text = ex.Message;
        }
        FilterReleases(this, null);
        DisplayStore();
    }

    private void CatalogState()
    {
        var selected = Releases.SelectedItem as ReleaseRow;
        SwitchButton.Content = selected is { Local: false } ? "下载并切换" : "切换版本";
        SwitchButton.IsEnabled = CanManage && selected != null && selected.Release != selection.Active && !invalidSelection;
        OriginalButton.IsEnabled = CanManage && (invalidSelection || selection.Active != null);
        RollbackButton.IsEnabled = CanManage && selection.History.Count > 0;
        RollbackButton.Content = selection.History.Count == 0 ? "回滚" : "回滚至 " + (selection.History[0]?.Tag ?? "原整合包");
        GetTags.IsEnabled = bundle != null && operation == null && fetching == null;
        Upgrade.IsEnabled = CanManage && !invalidSelection && fetching == null;
        PrevPage.IsEnabled = searching == null && storePage is { Page: > 1 };
        NextPage.IsEnabled = searching == null && storePage != null && storePage.Page < storePage.Pages;
    }

    private void CatalogHints()
    {
        if (operation != null) return;
        StoreStatus.Text = session != null ? "实例运行期间仅可浏览，请停机后再安装。" :
            SkipNodes.IsChecked == true ? "启动设置已全局禁用节点。安装后请按需开启。" :
            "仅安装可信插件。下次启动会执行已启用的代码。";
        if (session != null) CoreStatus.Text = "实例运行期间仅可浏览，请停机后再切换。";
        else if (CoreStatus.Text.Contains("实例运行期间")) CoreStatus.Text = "可选择下次启动的版本。";
    }

    private void ReleaseSelected(object sender, SelectionChangedEventArgs e) => CatalogState();

    private void FilterReleases(object sender, TextChangedEventArgs? e)
    {
        var term = CoreFilter.Text.Trim();
        var previous = (Releases.SelectedItem as ReleaseRow)?.Release;
        var rows = remote.Union(local).OrderByDescending(r => r.Number)
            .Where(r => r.Tag.Contains(term, StringComparison.OrdinalIgnoreCase) || r.Sha.Contains(term, StringComparison.OrdinalIgnoreCase))
            .Select(r => new ReleaseRow(r, r == selection.Active ? "当前选择" : local.Contains(r) ? "已下载" : "在线", local.Contains(r))).ToList();
        Releases.ItemsSource = rows;
        Releases.SelectedItem = rows.FirstOrDefault(r => r.Release == previous) ?? rows.FirstOrDefault();
        SourceInfo.Text = $"GitHub   /   Comfy-Org/ComfyUI     ·     {rows.Count} 个版本     ·     本地 {local.Count} 个";
        CatalogState();
    }

    private async Task<bool> FetchReleases()
    {
        if (fetching != null || operation != null) return false;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        fetching = cts;
        CatalogState();
        CoreStatus.Text = "正在从 GitHub 获取正式版本…";
        try
        {
            remote = await CoreManager.FetchAsync(cts.Token);
            FilterReleases(this, null);
            if (operation == null && !invalidSelection && session == null)
                CoreStatus.Text = $"最新正式版   {remote[0].Tag}    ·    输入版本号或提交号筛选";
            else if (invalidSelection) CoreStatus.Text = "无法使用已选版本，请回滚或恢复原整合包。";
            else if (session != null) CatalogHints();
            return true;
        }
        catch (Exception ex)
        {
            CoreStatus.Text = "获取失败，保留现有列表。请检查 Git 和网络后重试。";
            Write(ex.Message);
            return false;
        }
        finally { fetching = null; CatalogState(); SyncSetupTags(); }
    }

    private async void RefreshReleases(object sender, RoutedEventArgs e) => await FetchReleases();

    private async void UpgradeCore(object sender, RoutedEventArgs e)
    {
        var current = bundle;
        if (await FetchReleases() && current == bundle && CanManage)
        {
            var latest = remote[0];
            var number = selection.Active?.Number;
            if (number == null) Version.TryParse(bundle!.Version, out number);
            if (number != null && number >= latest.Number)
            {
                CoreStatus.Text = $"当前版本已是最新或更高。最新正式版为 {latest.Tag}。";
                return;
            }
            await ChangeCore(latest, true);
        }
    }

    private async void SwitchCore(object sender, RoutedEventArgs e)
    {
        if (Releases.SelectedItem is ReleaseRow row) await ChangeCore(row.Release, false);
    }

    private Task ChangeCore(CoreRelease release, bool update)
    {
        var manager = Cores;
        return ExecuteJob((manager.IsInstalled(release) ? "切换至 " : "下载并切换至 ") + release.Tag,
            $"{CoreManager.Upstream}\n{release.Sha}\n\n保留原核心，独立使用用户目录。优先使用该版本已绑定的 Python，未绑定时沿用整合包环境。依赖不兼容时可回滚。",
            (_, token) => manager.SwitchAsync(release, token, update), CoreStatus);
    }

    private async void RollbackCore(object sender, RoutedEventArgs e) =>
        await ExecuteJob("回滚核心", $"切换至 {selection.History[0]?.ToString() ?? Cores.Original}。用户数据和插件不会回滚。",
            (_, _) => { Cores.Rollback(); return Task.FromResult("已回滚，下次启动生效。"); }, CoreStatus);

    private async void OriginalCore(object sender, RoutedEventArgs e) =>
        await ExecuteJob("恢复原整合包", $"恢复使用 {bundle?.Core}。保留下载的版本和独立用户数据。",
            (_, _) => { Cores.UseOriginal(); return Task.FromResult("已恢复原整合包。"); }, CoreStatus);

    private void DisplayStore()
    {
        if (storePage == null || bundle == null) { PageInfo.Text = "输入关键词搜索，留空浏览目录"; return; }
        StoreList.ItemsSource = NodeStore.Match(storePage, bundle);
        PageInfo.Text = $"{(previousTerm.Length == 0 ? "全部插件" : previousTerm)}    ·    {storePage.Total:N0} 条    ·    {storePage.Page} / {storePage.Pages} 页";
    }

    private async Task Browse(string term, int page)
    {
        searching?.Cancel();
        using var cts = new CancellationTokenSource();
        searching = cts;
        CatalogState();
        PageInfo.Text = "正在查询 Comfy Registry…";
        try
        {
            var result = await NodeStore.Default.SearchAsync(term, page, cts.Token);
            if (cts.IsCancellationRequested) return;
            previousTerm = term;
            storePage = result;
            DisplayStore();
            StoreScroll.ScrollToTop();
            if (result.Nodes.Count == 0) PageInfo.Text = "未找到匹配的插件，请换个关键词。";
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested) return;
            PageInfo.Text = "查询失败，请检查网络后重试。下方保留上次结果。";
            Write(ex.Message);
        }
        finally { if (searching == cts) { searching = null; CatalogState(); } }
    }

    private async void SearchStore(object sender, RoutedEventArgs e) => await Browse(Query.Text.Trim(), 1);

    private async void QueryKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; await Browse(Query.Text.Trim(), 1); }
    }

    private async void PageStore(object sender, RoutedEventArgs e)
    {
        if (storePage == null) return;
        Query.Text = previousTerm;
        await Browse(previousTerm, storePage.Page + (((Button)sender).Tag as string == "1" ? 1 : -1));
    }

    private async void InstallStore(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: StoreNode { Available: true } node }) return;
        var name = PluginManager.NameFromUrl(node.Repository);
        bool dependencies = WithPackages.IsChecked == true;
        var mode = dependencies ? "同时从 PyPI 解析普通依赖及子依赖并安装到独立目录。依赖失败将停止安装。" :
            "仅安装代码，后续可在「自定义节点」补装依赖。";
        await ExecuteJob("安装 " + name,
            $"{node.Repository}\n\n从上述仓库安装默认分支到共享 custom_nodes。{mode}\n不会执行 install.py。加载节点时将运行第三方代码，请确认来源可信。",
            async (manager, token) =>
            {
                var result = await NodeStore.Default.InstallAsync(node, manager, token, dependencies);
                return $"{name} {result}。请在「自定义节点」检查启用状态。";
            }, StoreStatus);
    }
}
