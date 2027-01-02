using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace KNComfy;

public partial class MainWindow
{
    readonly InstanceCatalog instances = new(ProfileStore.DefaultHome);
    bool installing;
    ModelSharing Models => new(bundle!, profiles.Folder(bundle!));

    void SetupInstaller()
    {
        SetupPython.ItemsSource = RuntimeSpec.Packages.Keys;
        SetupTorch.ItemsSource = RuntimeSpec.Vision.Keys;
        SetupBackend.ItemsSource = RuntimeSpec.Builds.Values;
        SetupPython.SelectedIndex = SetupTorch.SelectedIndex = SetupBackend.SelectedIndex = 0;
        Destination.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "KNComfy", "ComfyUI-local");
    }

    void ShowInstances(object sender, RoutedEventArgs e) => Nav.SelectedIndex = Array.IndexOf(pages, Instances);

    void RefreshInstances()
    {
        var ready = bundle?.Ready == true;
        ActiveRoot.Text = ready ? "当前   " + bundle!.Root : "尚未接管实例。可安装新环境，或添加已有 ComfyUI。";
        InstanceName.Content = "实例管理";
        InstanceHint.Text = "切换会记住选择。并行运行请用新窗口，并为每个实例设置不同端口。";
        InstanceListBox.ItemsSource = null;
        RememberCurrent.Visibility = Visibility.Collapsed;
        try
        {
            var list = instances.Read().Items;
            var current = list.Find(x => bundle != null && InstanceCatalog.Same(x.Root, bundle.Root));
            if (ready && current == null) RememberCurrent.Visibility = Visibility.Visible;
            if (current != null) InstanceName.Content = "实例  ·  " + current.Name;
            InstanceListBox.ItemsSource = list;
            InstanceListBox.SelectedItem = current ?? list.FirstOrDefault();
        }
        catch (Exception ex) { InstanceHint.Text = ex.Message; }
        Libraries.ItemsSource = null;
        LibraryHint.Text = ready ? "选择包含 checkpoints、loras 等子目录的 models 文件夹。本地目录优先，不复制模型，也不共享插件或输出。" :
            "选择实例后即可添加模型库。";
        if (ready)
            try
            {
                var roots = Models.Roots();
                Libraries.ItemsSource = roots;
                if (roots.Any(p => !Directory.Exists(p))) LibraryHint.Text += " 有模型库暂时不可用，请检查路径。";
            }
            catch (Exception ex) { LibraryHint.Text = ex.Message; }
        InstanceState();
    }

    void InstanceState()
    {
        var idle = session == null && operation == null;
        NewInstance.IsEnabled = AddExisting.IsEnabled = SetupFields.IsEnabled = idle;
        SetImportState();
        InstanceActions.IsEnabled = operation == null && InstanceListBox.SelectedItem != null;
        RememberCurrent.IsEnabled = idle;
        SwitchSelected.IsEnabled = RenameSelected.IsEnabled = RemoveSelected.IsEnabled = idle;
        LinkLibrary.IsEnabled = Libraries.IsEnabled = CanManage;
        AbortInstall.Visibility = installing ? Visibility.Visible : Visibility.Collapsed;
        GetInstallerTags.IsEnabled = fetching == null;
    }

    void RegisterCurrent(object sender, RoutedEventArgs e)
    {
        if (bundle?.Ready != true || !CanManage) return;
        try { instances.Remember(bundle); RefreshInstances(); }
        catch (Exception ex) { Error(ex); }
    }

    void InstanceSelected(object sender, SelectionChangedEventArgs e)
    {
        Alias.Text = (InstanceListBox.SelectedItem as InstanceEntry)?.Name ?? "";
        InstanceState();
    }

    void ActivateInstance(string root)
    {
        if (operation != null || session != null) return;
        try
        {
            var chosen = Bundle.Scan(root);
            instances.Remember(chosen);
            LoadBundle(chosen.Root);
            Title = "KNComfy";
            Nav.SelectedIndex = 0;
        }
        catch (Exception ex) { Error(ex); }
    }

    void SwitchInstance(object sender, RoutedEventArgs e)
    {
        if (InstanceListBox.SelectedItem is InstanceEntry item) ActivateInstance(item.Root);
    }

    void OpenInstance(object sender, RoutedEventArgs e)
    {
        if (InstanceListBox.SelectedItem is not InstanceEntry item) return;
        try
        {
            if (!Bundle.Scan(item.Root).Ready) throw new IOException("实例目录不可用，请核对路径。");
            new MainWindow(item.Root) { Title = "KNComfy · " + item.Name }.Show();
        }
        catch (Exception ex) { Error(ex); }
    }

    void RenameInstance(object sender, RoutedEventArgs e)
    {
        if (InstanceListBox.SelectedItem is not InstanceEntry item) return;
        try { instances.Remember(Bundle.Scan(item.Root), Alias.Text, false); RefreshInstances(); }
        catch (Exception ex) { Error(ex); }
    }

    void ForgetInstance(object sender, RoutedEventArgs e)
    {
        if (InstanceListBox.SelectedItem is not InstanceEntry item) return;
        if (MessageBox.Show(this, $"仅从列表移除 {item.Name}？磁盘文件、设置和模型均会保留。",
            "移出列表", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            instances.Forget(item.Root);
            RefreshInstances();
        }
        catch (Exception ex) { Error(ex); }
    }

    void AddModels(object sender, RoutedEventArgs e)
    {
        var pick = new OpenFolderDialog { Title = "选择共享模型库根目录，例如其他实例的 ComfyUI\\models" };
        if (CanManage && pick.ShowDialog(this) == true)
            try { Models.Add(pick.FolderName); RefreshInstances(); UpdatePreview(); }
            catch (Exception ex) { Error(ex); }
    }

    void RemoveModels(object sender, RoutedEventArgs e)
    {
        if (CanManage && sender is Button { Tag: string path })
            try { Models.Remove(path); RefreshInstances(); UpdatePreview(); }
            catch (Exception ex) { Error(ex); }
    }

    void PickDestination(object sender, RoutedEventArgs e)
    {
        var pick = new OpenFolderDialog { Title = "选择独立安装的空目录" };
        if (pick.ShowDialog(this) == true) Destination.Text = pick.FolderName;
    }

    void SyncSetupTags()
    {
        var previous = SetupTag.SelectedItem as CoreRelease;
        SetupTag.ItemsSource = remote;
        SetupTag.SelectedItem = previous != null && remote.Contains(previous) ? previous : remote.FirstOrDefault();
        GetInstallerTags.IsEnabled = fetching == null;
        InstallFreshButton.IsEnabled = remote.Count > 0;
        SetupStatus.Text = remote.Count == 0 ? "未获取到版本，请检查 Git 和网络后刷新。" : "已获取 " + remote.Count + " 个正式版本。";
    }

    async void BeginInstall(object sender, RoutedEventArgs e)
    {
        Wizard.Visibility = Visibility.Visible;
        if (GpuHint.Text.Length == 0) _ = CheckGpu();
        Wizard.BringIntoView();
        if (remote.Count == 0) await LoadSetupTags();
        else SyncSetupTags();
    }

    async Task CheckGpu()
    {
        GpuHint.Text = "正在查询本机 NVIDIA 设备…";
        try
        {
            var exe = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
            if (!File.Exists(exe))
            {
                GpuHint.Text = "未找到 NVIDIA 设备工具，请核实驱动或选择 CPU。";
                SetupBackend.SelectedItem = RuntimeSpec.Builds["cpu"];
                return;
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var gpu = Process.Start(new ProcessStartInfo(exe)
            {
                Arguments = "--query-gpu=name,driver_version,memory.total --format=csv,noheader",
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true
            }) ?? throw new IOException();
            var output = gpu.StandardOutput.ReadToEndAsync();
            try { await gpu.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { if (!gpu.HasExited) gpu.Kill(); throw; }
            var text = (await output).Trim();
            if (gpu.ExitCode != 0 || text.Length == 0) throw new IOException();
            GpuHint.Text = "显卡 / 驱动 / 显存    " + text;
        }
        catch (Exception) { GpuHint.Text = "未能读取 NVIDIA 设备。请核实驱动或选择 CPU。"; }
    }

    void HideInstaller(object sender, RoutedEventArgs e) => Wizard.Visibility = Visibility.Collapsed;
    async void ReloadInstallerTags(object sender, RoutedEventArgs e) => await LoadSetupTags();

    async Task LoadSetupTags()
    {
        SetupStatus.Text = "正在从 GitHub 获取正式版本…";
        GetInstallerTags.IsEnabled = InstallFreshButton.IsEnabled = false;
        if (fetching == null) await FetchReleases();
    }

    async void InstallFresh(object sender, RoutedEventArgs e)
    {
        if (session != null || operation != null || SetupTag.SelectedItem is not CoreRelease tag ||
            SetupBackend.SelectedItem is not string backend) return;
        var spec = new RuntimeSpec((string)SetupPython.SelectedItem, (string)SetupTorch.SelectedItem,
            RuntimeSpec.Builds.Single(x => x.Value == backend).Key);
        var name = SetupName.Text.Trim();
        var root = Destination.Text.Trim();
        try
        {
            if (name.Length == 0) throw new IOException("请填写实例名称。");
            InstanceInstaller.Validate(root);
            if (MessageBox.Show(this, $"{root}\n{tag}\n{spec}\n\n从 GitHub、NuGet、PyPI 和 PyTorch 下载，安装后运行 Python、设备及核心自检。确认继续吗？",
                "全新安装", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        }
        catch (Exception ex) { SetupStatus.Text = ex.Message; return; }

        using var cts = new CancellationTokenSource(TimeSpan.FromHours(2));
        installing = true;
        installingDownloads = Path.Combine(profiles.Folder(Bundle.Scan(root)), "downloads");
        operation = cts;
        ManagementState();
        SetupStatus.BringIntoView();
        Bundle? created = null;
        try
        {
            created = await new InstanceInstaller(profiles).InstallAsync(root, tag, spec, ShowProgress(SetupStatus), cts.Token);
            var used = instances.Read().Items.Select(i => profiles.SavedPort(i.Root)).ToHashSet();
            if (bundle?.Ready == true && Current() is { } current) used.Add(current.Port);
            int port = Enumerable.Range(8188, 1000).First(p => !used.Contains(p) && Launch.Available(p));
            profiles.Save(created, new(Port: port));
            instances.Remember(created, name);
            Title = "KNComfy";
            SetupStatus.Text = $"已通过自检  ·  {tag.Tag}   /   端口 {port}。可添加模型库或前往工作台启动。";
            Write(SetupStatus.Text);
        }
        catch (OperationCanceledException) { SetupStatus.Text = "已取消或超时，请检查安装目录后重试。"; }
        catch (Exception ex)
        {
            SetupStatus.Text = (created == null ? "安装失败。" : "已安装，登记失败。请从目录重新添加。") + ex.Message;
            Write(SetupStatus.Text);
        }
        finally
        {
            operation = null;
            installing = false;
            installingDownloads = null;
            if (created != null) LoadBundle(created.Root);
            UpdatePreview();
            ManagementState();
            SetupStatus.BringIntoView();
        }
    }
}
