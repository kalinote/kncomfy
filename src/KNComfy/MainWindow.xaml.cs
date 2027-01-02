using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;

namespace KNComfy;

public partial class MainWindow : Window
{
    private readonly ProfileStore profiles = new(ProfileStore.DefaultHome);
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(750) };
    private static readonly HttpClient probe = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(1) };
    private Bundle? bundle;
    private Session? session;
    private Options? active;
    private bool loading, probing, stopping;
    private readonly string[] headings = ["工作台", "启动设置", "核心版本", "运行环境", "自定义节点", "插件商店", "疑难解答", "运行日志", "实例管理", "Python 包管理", "存储管理", "下载中心"];
    private UIElement[] pages = [];

    public MainWindow() : this(null) { }

    private MainWindow(string? root)
    {
        InitializeComponent();
        StateChanged += (_, _) => UpdateWindowFrame(VisualTreeHelper.GetDpi(this));
        DpiChanged += (_, e) => UpdateWindowFrame(e.NewDpi);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.F1) return;
            DiagnosticsClick(this, new RoutedEventArgs());
            e.Handled = true;
        };
        BrandImage.Source = Icon is System.Windows.Media.Imaging.BitmapFrame { Decoder: { } decoder }
            ? decoder.Frames.MaxBy(frame => frame.PixelWidth) : Icon;
        pages = [Home, Settings, Versions, Runtimes, Nodes, Store, Diagnostics, Logs, Instances, Packages, Disk, Downloads];
        SetupDownloads();
        SetupRuntimeChoices();
        SetupInstaller();
        Nav.SelectedIndex = 0;
        timer.Tick += Poll;
        Power.IsEnabled = false;
        var path = root ?? Bundle.Discover(AppContext.BaseDirectory);
        if (root == null)
            try { path = instances.Startup(path); }
            catch (Exception ex) { Write(ex.Message); }
        LoadBundle(path);
        if (bundle?.Ready != true) ShowInstances(this, new RoutedEventArgs());
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    private void UpdateWindowFrame(DpiScale scale)
    {
        // The native resize frame extends beyond the monitor work area when maximized.
        const int SM_CXFRAME = 32, SM_CXPADDEDBORDER = 92;
        var dpi = (uint)Math.Round(scale.PixelsPerInchX);
        var inset = WindowState == WindowState.Maximized
            ? (GetSystemMetricsForDpi(SM_CXFRAME, dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi)) / scale.DpiScaleX
            : 0;
        WindowLayout.Margin = new Thickness(inset);
        var chrome = WindowChrome.GetWindowChrome(this);
        chrome.CaptionHeight = TitleBar.Height + inset - chrome.ResizeBorderThickness.Top;
    }

    private void MinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void ToggleMaximize(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    private void Navigate(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedIndex < 0 || pages.Length == 0) return;
        Heading.Text = headings[Nav.SelectedIndex];
        for (var i = 0; i < pages.Length; i++) pages[i].Visibility = i == Nav.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        var page = pages[Nav.SelectedIndex];
        WatchDownloads(page == Downloads);
        if (page == Instances) RefreshInstances();
        if (IsLoaded && page == Disk && storageRows == null && CanManage) _ = ScanStorage();
        if (IsLoaded && page == Packages && inventory == null && CanManage) _ = RefreshPackages();
        if (page == Diagnostics) Checks();
        if (page == Logs) Log.ScrollToEnd();
        if (IsLoaded && page == Versions && remote.Count == 0) _ = FetchReleases();
        if (IsLoaded && page == Store && storePage == null) _ = Browse(Query.Text.Trim(), 1);
    }

    private void Choose(object sender, RoutedEventArgs e)
    {
        var pick = new OpenFolderDialog { Title = "选择安装目录或 ComfyUI 核心目录" };
        if (pick.ShowDialog(this) == true) ActivateInstance(pick.FolderName);
    }

    private void Refresh(object sender, RoutedEventArgs e) => LoadBundle(bundle?.Root ?? AppContext.BaseDirectory);
    private void SettingsClick(object sender, RoutedEventArgs e) => Nav.SelectedIndex = 1;
    private void DiagnosticsClick(object sender, RoutedEventArgs e) => Nav.SelectedIndex = Array.IndexOf(pages, Diagnostics);

    private void LoadBundle(string path, bool preserveSettings = false)
    {
        if (session != null || operation != null) return;
        loading = true;
        try
        {
            var result = Bundle.Scan(path);
            ResetImport();
            var saved = preserveSettings ? Current() ?? profiles.Load(result) : profiles.Load(result);
            ResetDiagnostics(preserveSettings && bundle?.Core == result.Core);
            bundle = result;
            Port.Text = saved.Port.ToString();
            Memory.SelectedIndex = saved.Memory;
            AutoOpenBrowser.IsChecked = saved.AutoOpenBrowser;
            CpuVae.IsChecked = saved.CpuVae;
            PythonVersion.Text = result.PythonVersion;
            TorchVersion.Text = result.Torch;
            LoadCatalogs(result);
            LoadRuntime(result);
            ResetPackages();
            ResetStorage();
            ResetDownloads();
            RootText.Text = result.Root;
            NodeCount.Text = result.Nodes.Count.ToString();
            if (!preserveSettings) Search.Clear();
            FilterNodes(this, null);
            State.Text = result.Ready ? "就绪  ·  未启动" : "未找到完整环境";
            Write($"扫描完成  {result.Core}  ·  {result.Nodes.Count} 个节点目录");
            RefreshBackups();
            RefreshInstances();
        }
        catch (Exception ex) { Error(ex); }
        finally { loading = false; }
        UpdatePreview();
        Checks();
        ManagementState();
    }

    private Options? Current()
    {
        if (!int.TryParse(Port.Text, out int port) || port is < 1 or > 65535 || Memory.SelectedIndex < 0) return null;
        return ReadOptions(port);
    }

    private Options ReadOptions(int port) => new(port, Math.Max(0, Memory.SelectedIndex), CpuVae.IsChecked == true,
        AutoOpenBrowser.IsChecked == true);

    private void Edited(object sender, RoutedEventArgs e)
    {
        if (!loading) { compatibility = null; undo = null; UpdatePreview(); Checks(); ManagementState(); }
    }

    private void UpdatePreview()
    {
        if (bundle == null) return;
        var options = active ?? Current();
        Save.IsEnabled = session == null && options != null;
        Power.IsEnabled = session != null || (bundle.Ready && options != null);
        if (options == null)
        {
            Command.Text = SettingStatus.Text = Summary.Text = "请输入 1 到 65535 之间的端口。";
            return;
        }
        try
        {
            var plan = Launch.Plan(bundle, options, profiles.Folder(bundle));
            WorkDir.Text = "工作目录  " + plan.WorkingDirectory;
            Command.Text = Launch.Preview(plan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Command.Text = SettingStatus.Text = Summary.Text = ex.Message;
            Power.IsEnabled = session != null;
            return;
        }
        Summary.Text = bundle.Ready ? $"127.0.0.1:{options.Port}   ·   {options.ModeLabel(selection.Active)}" : "请检查 Python 与 ComfyUI 目录，或重新选择安装目录。";
        SettingStatus.Text = session == null ? "修改对下次启动生效。保存后此实例会记住设置。" :
            options.SafeMode ? "正在安全启动，仅本次使用诊断参数。停止后恢复正常启动。" : "停止实例后才能修改设置。";
    }

    private void SaveOptions(object sender, RoutedEventArgs e)
    {
        if (bundle == null || Current() is not { } options) return;
        try
        {
            profiles.Save(bundle, options);
            undo = null;
            SettingStatus.Text = "已保存至本机的 KNComfy 配置目录。";
            Checks();
        }
        catch (Exception ex) { Error(ex); }
    }


    private void FilterNodes(object sender, TextChangedEventArgs? e)
    {
        if (bundle == null) return;
        var term = Search.Text.Trim();
        var matched = bundle.Nodes.Where(item => $"{item.Name} {item.Source} {item.Scripts}".Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
        Found.Text = $"{matched.Count} / {bundle.Nodes.Count} 个目录    ·    {bundle.Nodes.Count(n => n.Disabled)} 个已禁用    ·    可搜索名称、来源或脚本";
        NodeList.ItemsSource = matched;
    }

    private void ToggleRun(object sender, RoutedEventArgs e)
    {
        if (operation != null) return;
        if (session != null)
        {
            if (ConfirmStop()) Stop();
            return;
        }
        if (bundle == null || Current() is not { } options) return;
        StartSession(options);
    }

    private void StartSession(Options options)
    {
        if (bundle == null || session != null || operation != null) return;
        var run = new Session();
        try
        {
            startup = new();
            lastExit = null;
            Checks();
            run.Start(bundle, options, profiles.Folder(bundle), line => Dispatcher.InvokeAsync(() => ReceiveLog(run, line)),
                selection, runtime?.Interpreter ?? bundle.Python);
            Write((options.SafeMode ? "安全启动  " : "启动  ") + run.Command);
            session = run;
            active = options;
            stopping = false;
            ManagementState();
            Power.Content = "停止实例";
            State.Text = $"正在启动  ·  PID {run.Id}";
            UpdatePreview();
            timer.Start();
        }
        catch (Exception ex)
        {
            run.Dispose();
            startup.Accept(ex.Message);
            State.Text = "启动失败  ·  按 F1 查看诊断";
            Checks();
            DiagnosticsClick(this, new RoutedEventArgs());
            Error(ex);
        }
    }

    private async void Poll(object? sender, EventArgs e)
    {
        var run = session;
        if (run == null || active is not { } options) return;
        if (!run.Running)
        {
            timer.Stop();
            await run.DrainAsync();
            if (session != run || !IsLoaded) return;
            lastExit = stopping ? null : run.ExitCode;
            startup.Finish(run.ExitCode, stopping, Browser.IsEnabled);
            Write($"进程退出  ·  退出码 {run.ExitCode}");
            State.Text = stopping || (run.ExitCode == 0 && Browser.IsEnabled) ?
                "就绪  ·  已停止" : "启动或运行出错  ·  按 F1 查看诊断";
            session = null;
            active = null;
            run.Dispose();
            Power.Content = "启动 ComfyUI";
            Pick.IsEnabled = Rescan.IsEnabled = OptionsPanel.IsEnabled = true;
            Browser.IsEnabled = false;
            UpdatePreview();
            Checks();
            ManagementState();
            return;
        }
        if (probing || Browser.IsEnabled || stopping) return;
        probing = true;
        try
        {
            using var response = await probe.GetAsync(options.Address + "api/system_stats", HttpCompletionOption.ResponseHeadersRead);
            if (session == run && run.Running && !stopping && response.IsSuccessStatusCode &&
                response.Content.Headers.ContentType?.MediaType == "application/json")
                ServiceReady(run.Id, options, Open);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
        finally { probing = false; }
    }

    internal void ServiceReady(int pid, Options options, Action<string> openBrowser)
    {
        if (Browser.IsEnabled) return;
        Browser.IsEnabled = true;
        State.Text = startup.FailedNodes == 0 ? $"运行中  ·  PID {pid}" : $"运行中  ·  {startup.FailedNodes} 个插件加载失败";
        Checks();
        Write($"服务已就绪  ·  {options.Address}");
        if (options.AutoOpenBrowser) openBrowser(options.Address);
    }

    private bool ConfirmStop() => session?.Running != true || stopping ||
        MessageBox.Show(this, "强制停止本次启动的 ComfyUI 及其子进程？未完成的任务将中断。", "停止实例",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private bool Stop()
    {
        try
        {
            session?.Stop();
            stopping = true;
            Browser.IsEnabled = Power.IsEnabled = false;
            State.Text = "正在停止";
            return true;
        }
        catch (Exception ex) { Error(ex); return false; }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (operation != null)
        {
            e.Cancel = true;
            MessageBox.Show(this, "管理操作进行中，请等待完成或先取消操作。", "KNComfy");
            return;
        }
        if (session != null && (!ConfirmStop() || !Stop())) { e.Cancel = true; return; }
        searching?.Cancel();
        downloadTimer.Stop();
        fetching?.Cancel();
        timer.Stop();
        session?.Dispose();
        session = null;
    }

    private void OpenBrowser(object sender, RoutedEventArgs e)
    {
        if (session?.Running == true && active != null) Open(active.Address);
    }
    private void OpenFolder(object sender, RoutedEventArgs e)
    {
        if (bundle == null) return;
        var name = (string)((Button)sender).Tag;
        try { Open(name == "." ? Cores.Resolve().Directory : Path.Combine(bundle.Core, name)); }
        catch (Exception ex) { Error(ex); }
    }
    private void OpenNode(object sender, RoutedEventArgs e) => Open((string)((Button)sender).Tag);

    private void Open(string path)
    {
        try
        {
            if (path != active?.Address && !Directory.Exists(path)) throw new DirectoryNotFoundException("找不到目录 " + path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) { Error(ex); }
    }
    private void Clear(object sender, RoutedEventArgs e) => Log.Clear();
    private void Write(string message)
    {
        if (Log.Text.Length > 160000) Log.Text = Log.Text[^100000..];
        Log.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}\n");
        if (Logs.IsVisible) Log.ScrollToEnd();
    }
    private void Error(Exception ex)
    {
        Write(ex.Message);
        MessageBox.Show(this, ex.Message, "KNComfy", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
