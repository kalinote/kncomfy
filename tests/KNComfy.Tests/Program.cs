using KNComfy;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;

internal static class Program
{
    static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        Console.WriteLine($"PASS  {name}");
    }

    [STAThread]
    static void Main(string[] args)
    {
        var scratch = Directory.CreateTempSubdirectory("kncomfy-tests-").FullName;
        try
        {
            var root = Path.Combine(scratch, "离线 测试");
            var core = Path.Combine(root, "ComfyUI");
            var home = Path.Combine(scratch, "profiles");
            var profiles = new ProfileStore(home);
            void Put(string path, string value)
            {
                path = Path.Combine(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, value);
            }

            Check(!Bundle.Scan(root).Ready, "Missing environment");
            Put(".app_path", "../outside");
            Put("../outside/main.py", "");
            Check(!Bundle.Scan(root).Ready && Bundle.Scan(root).Core == core, "Ignore escaping path hint");
            Put("ComfyUI/main.py", "# test");
            Put("ComfyUI/comfyui_version.py", "__version__ = \"0.50.0\"");
            Put("python_embeded/python.exe", "");
            Put("python_embeded/Lib/site-packages/torch/version.py", "__version__ = '2.8.0+cu129'");
            Put("ComfyUI/custom_nodes/example/.git/config", "[remote \"origin\"]\nurl = https://name:private@example.org/project/repo.git");
            Put("ComfyUI/custom_nodes/example/prestartup_script.py", "raise Exception()");
            Put("ComfyUI/custom_nodes/__pycache__/ignore", "");
            Put(".launcher/preference.json", "bad json");
            Check(!Bundle.Scan(root).LegacyCpuVae, "Malformed legacy settings");
            Put(".launcher/preference.json", """{"args":{"cpu_vae":true,"port":9000}}""");
            var before = Snapshot(root);
            var bundle = Bundle.Scan(core);
            Check(bundle.Ready && bundle.Root == root && bundle.Version == "0.50.0" && bundle.Torch == "2.8.0+cu129", "Bundle and portable Python");
            Check(bundle.Nodes.Count == 1 && bundle.Nodes[0].Source == "example.org" && bundle.Nodes[0].Scripts == "prestartup_script.py", "No URL credentials or cache folders");
            var defaults = profiles.Load(bundle);
            Check(defaults == new Options(CpuVae: true), "Legacy CPU VAE only");
            var plan = Launch.Plan(bundle, defaults, home);
            Check(!plan.ArgumentList.Contains("--disable-all-custom-nodes") && !plan.ArgumentList.Contains("--user-directory") &&
                  plan.ArgumentList.Contains("127.0.0.1") && plan.ArgumentList.Contains("--cpu-vae") &&
                  plan.WorkingDirectory == core && !plan.Environment.ContainsKey("PYTHONPATH") &&
                  !plan.Environment.ContainsKey("SITE_ENHANCED_EXPERIENCE_OPTS"), "Normal start uses enabled plugins and the default user directory");
            Directory.CreateDirectory(profiles.Folder(bundle));
            File.WriteAllText(Path.Combine(profiles.Folder(bundle), "settings.json"),
                """{"Port":9123,"Memory":0,"CpuVae":true,"SkipNodes":true,"SeparateUser":true,"SafeMode":true}""");
            Check(profiles.Load(bundle) == defaults with { Port = 9123 } && defaults.AutoOpenBrowser &&
                plan.ArgumentList.Contains("--disable-auto-launch"), "Old profiles opt in and only KNComfy opens the browser");
            var changed = new Options(9001, 4, false, AutoOpenBrowser: false);
            profiles.Save(bundle, changed);
            var safe = Diagnosis.Adjust(changed, Remedy.Safe, _ => true);
            try { profiles.Save(bundle, safe); throw new Exception("Persisted safe mode"); }
            catch (ArgumentOutOfRangeException) { Check(profiles.Load(bundle) == changed, "Safe start cannot replace a normal profile"); }
            var changedPlan = Launch.Plan(bundle, profiles.Load(bundle), home);
            Check(profiles.Load(bundle) == changed && changedPlan.ArgumentList.Contains("--cpu") &&
                !changedPlan.ArgumentList.Contains("--disable-all-custom-nodes") && !changedPlan.ArgumentList.Contains("--user-directory"), "Independent saved profile");
            Check(!new Options(65536).Valid && !new Options(0).Valid && !new Options(Memory: -1).Valid, "Invalid port and memory mode");
            using (var listener = new TcpListener(IPAddress.Loopback, 0))
            {
                listener.Start();
                var busy = ((IPEndPoint)listener.LocalEndpoint).Port;
                using var session = new Session();
                bool rejected = false;
                try { session.Start(bundle, new(busy), home, Console.WriteLine); }
                catch (IOException ex) { rejected = ex.Message.Contains(busy.ToString()); }
                Check(rejected && listener.Server.IsBound, "Do not take over or kill a busy port");
            }
            Check(Snapshot(root) == before, "Scanning, settings and busy-port checks left all bundle files intact");

            CatalogTests.Run(bundle, home, Check);
            RuntimeTests.Run(bundle, home, Check);
            RecoveryTests.Run(bundle, home, Check);
            InstanceTests.Run(home, Check);
            ImportTests.Run(home, Check);
            PackageTests.Run(Check);
            StorageTests.Run(bundle, home, Check);
            DownloadTests.Run(home, Check).GetAwaiter().GetResult();
            DiagnosticTests.Run(bundle, home, Check);
            if (args.Length >= 2 && args[0] == "--python") DiagnosticTests.FailureAsync(home, args[1], Check).GetAwaiter().GetResult();
            Check(Snapshot(root) == before, "Core switching and store browsing preserved the entire original fixture");
            if (args.Length >= 2 && args[0] == "--python") ProcessTest(bundle, home, args[1]);
            PluginTests.Run(bundle, home, Check);
            if (args.Length >= 2 && args[0] == "--python") RuntimeTests.CheckMetadata(bundle, home, args[1], Check);
            if (args.Length >= 2 && args[0] == "--python") PackageTests.Inspect(home, args[1], Check);
            if (args.Contains("--render")) Render();
        }
        finally
        {
            foreach (var f in Directory.EnumerateFiles(scratch, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(scratch, true);
        }
    }

    static string Snapshot(string root) => string.Join('|', Directory.GetFiles(root, "*", SearchOption.AllDirectories)
        .Order().Select(f => f + ":" + Convert.ToHexString(File.ReadAllBytes(f))));

    static void ProcessTest(Bundle bundle, string home, string interpreter)
    {
        // Never invoke the test target's bundled Python or any real custom nodes.
        File.WriteAllText(bundle.Entry, """
            import sys, http.server
            safe = False
            assert ('--disable-all-custom-nodes' in sys.argv) == safe
            assert ('--user-directory' in sys.argv) == safe
            if safe:
                assert '--cpu' in sys.argv and 'diagnostic-user' in sys.argv[sys.argv.index('--user-directory')+1]
            port = int(sys.argv[sys.argv.index('--port')+1])
            class Handler(http.server.BaseHTTPRequestHandler):
                def do_GET(self):
                    self.send_response(200)
                    self.send_header('Content-Type','application/json')
                    self.end_headers()
                    self.wfile.write(b'{}')
            server = http.server.HTTPServer(('127.0.0.1',port), Handler)
            print('ready')
            server.serve_forever()
            """);
        using var temp = new TcpListener(IPAddress.Loopback, 0);
        temp.Start();
        var port = ((IPEndPoint)temp.LocalEndpoint).Port;
        temp.Stop();
        using var session = new Session();
        using var ready = new ManualResetEventSlim();
        var snapshot = Snapshot(bundle.Root);
        try
        {
            session.Start(bundle with { Python = Path.GetFullPath(interpreter) }, new(port), home,
                line => { Console.WriteLine(line); if (line == "ready") ready.Set(); });
            Check(ready.Wait(10000) && session.Running && !Launch.Available(port), "Temporary server started and logs received");
            using var other = new Session();
            using var nextPort = new TcpListener(IPAddress.Loopback, 0);
            nextPort.Start();
            var available = ((IPEndPoint)nextPort.LocalEndpoint).Port;
            nextPort.Stop();
            bool locked = false;
            try { other.Start(bundle, new(available), home, Console.WriteLine); }
            catch (IOException ex) { locked = ex.Message.Contains("锁定"); }
            Check(locked && session.Running, "Reject duplicate instance on another port");
            var parallelRoot = Directory.CreateDirectory(Path.Combine(home, "parallel", "ComfyUI")).FullName;
            File.WriteAllText(Path.Combine(parallelRoot, "main.py"),
                File.ReadAllText(bundle.Entry).Replace("safe = False", "safe = True"));
            var b = Bundle.Scan(parallelRoot);
            using var parallel = new Session();
            using var secondReady = new ManualResetEventSlim();
            try
            {
                parallel.Start(b with { Python = Path.GetFullPath(interpreter) }, Diagnosis.Adjust(new(available), Remedy.Safe),
                    new ProfileStore(home).Folder(b), line => { if (line == "ready") secondReady.Set(); });
                Check(secondReady.Wait(10000) && parallel.Running && session.Running && !Launch.Available(available),
                    "Normal and diagnostic servers can run simultaneously on different ports");
            }
            finally { parallel.Stop(); }
            Check(SpinWait.SpinUntil(() => !parallel.Running, 5000) && session.Running,
                "Stopping second instance preserves first server");
        }
        finally { session.Stop(); }
        Check(SpinWait.SpinUntil(() => !session.Running && Launch.Available(port), 5000), "Stopped owned process and released port");
        Check(Snapshot(bundle.Root) == snapshot, "Server smoke test left fixture unchanged");
    }

    static void Render()
    {
        var app = new Application();
        var available = new MigrationEntry("one", "one", false, "");
        var skipped = new MigrationEntry("two", "two", false, "同名节点");
        var migration = new MigrationWindow([available, skipped], "source", "target");
        var selectAll = (CheckBox)migration.FindName("SelectAll");
        var confirm = (Button)migration.FindName("Confirm");
        Check(selectAll.IsChecked == true && confirm.IsEnabled && available.Chosen && !skipped.Chosen,
            "Migration dialog selects only available entries");
        selectAll.IsChecked = false;
        selectAll.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Check(!confirm.IsEnabled && !available.Chosen, "Migration dialog prevents empty submissions");
        selectAll.IsChecked = true;
        selectAll.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Check(confirm.IsEnabled && available.Chosen && !skipped.Chosen, "Select all preserves skipped entries");
        migration.Close();
        var window = new MainWindow();
        var opened = new List<string>();
        var settings = new Options(9210);
        window.ServiceReady(1, settings, opened.Add);
        window.ServiceReady(1, settings, opened.Add);
        Check(window.Browser.IsEnabled && opened.SequenceEqual(["http://127.0.0.1:9210/"]),
            "Repeated readiness opens the configured local URL exactly once");
        window.Browser.IsEnabled = false;
        window.ServiceReady(2, settings with { AutoOpenBrowser = false }, opened.Add);
        Check(window.Browser.IsEnabled && opened.Count == 1, "Opt-out preserves manual browser access");
        window.Browser.IsEnabled = false;
        Check(window.Icon != null, "Application window has an embedded icon");
        var chrome = WindowChrome.GetWindowChrome(window);
        Check(!chrome.UseAeroCaptionButtons && chrome.ResizeBorderThickness.Top > 0 &&
            chrome.CaptionHeight + chrome.ResizeBorderThickness.Top == window.TitleBar.Height,
            "Custom title bar keeps native dragging and resize zones");
        Check(new[] { window.MinimizeButton, window.MaximizeButton, window.CloseButton }.All(button =>
            WindowChrome.GetIsHitTestVisibleInChrome(button) && !string.IsNullOrEmpty(AutomationProperties.GetName(button))),
            "Caption buttons are interactive and have accessible names");
        var body = (FrameworkElement)window.Content;
        var nav = (ListBox)window.FindName("Nav");
        Check(window.FindName("SkipNodes") == null && window.FindName("SeparateUser") == null &&
            window.Diagnostics.IsAncestorOf(window.SafeStart), "Only troubleshooting offers safe start");
        nav.SelectedIndex = 8;
        if (window.CanManage)
        {
            window.OpenImport.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(window.ImportPanel.Visibility == Visibility.Visible && window.ImportReview.Visibility == Visibility.Collapsed &&
                window.InstanceOverview.Visibility == Visibility.Collapsed, "Import wizard opens at source selection without writing files");
            window.ExitImport.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(window.InstanceOverview.Visibility == Visibility.Visible, "Return to instance management from migration");
        }
        nav.SelectedIndex = 6;
        var edit = (TextBox)window.FindName("Port");
        var oldPort = edit.Text;
        var autoOpen = window.AutoOpenBrowser.IsChecked;
        window.AutoOpenBrowser.IsChecked = false;
        edit.Text = "0";
        var fix = (Button)window.FindName("FixChecks");
        Check(fix.IsEnabled, "Troubleshooting offers one-click repair for invalid port");
        fix.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(int.TryParse(edit.Text, out var newPort) && newPort > 0 && Launch.Available(newPort),
            "One-click repair stages a usable port");
        var undo = (Button)window.FindName("UndoChecks");
        undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(edit.Text == "0" && window.AutoOpenBrowser.IsChecked == false, "Undo restores exact draft without persisting it");
        window.AutoOpenBrowser.IsChecked = autoOpen;
        edit.Text = oldPort;
        nav.SelectedIndex = 10;
        Check(((Grid)window.FindName("Disk")).Visibility == Visibility.Visible &&
            !((Button)window.FindName("DeleteDisk")).IsEnabled, "Storage starts without a destructive selection");
        var samples = new List<StorageEntry>
        {
            new("envs/original/active", StorageKind.Bound, "Python 3.12.10   ·   PyTorch 2.11.0   ·   CUDA 13.0", "安装目录中的核心",
                DateTime.Today, 5600000000, 4400000000, 63000, 63000, "", "核心正在使用"),
            new("envs/original/history", StorageKind.History, "Python 3.12.10   ·   PyTorch 2.10.0   ·   CPU", "安装目录中的核心",
                DateTime.Today, 1900000000, 1900000000, 52000, 0, "", ""),
            new("downloads/torch.whl", StorageKind.Download, "torch-2.11.0+cu130-cp312-cp312-win_amd64.whl", "实例缓存",
                DateTime.Today, 1800000000, 1800000000, 1, 0, "", "")
        };
        typeof(MainWindow).GetMethod("PopulateStorage", System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance)!.Invoke(window, [samples, ""]);
        var kind = (ComboBox)window.FindName("DiskKind");
        kind.SelectedIndex = 3;
        ((Button)window.FindName("SuggestDisk")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(((Button)window.FindName("DeleteDisk")).IsEnabled == window.CanManage && !((Button)window.FindName("CompactDisk")).IsEnabled,
            "Filtered cache selection permits cleanup only");
        kind.SelectedIndex = 0;
        Check(!((Button)window.FindName("DeleteDisk")).IsEnabled, "Changing filters clears previous selections");
        nav.SelectedIndex = 11;
        Check(((Grid)window.FindName("Downloads")).Visibility == Visibility.Visible &&
            !((Button)window.FindName("ForgetOne")).IsEnabled, "Download center opens with no implicit selection");
        ((Button)window.FindName("OpenNetwork")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ((ComboBox)window.FindName("IndexMirror")).SelectedIndex = 2;
        Check(((TextBox)window.FindName("IndexAddress")).Text == DownloadSettings.Aliyun &&
            !((TextBox)window.FindName("IndexAddress")).IsEnabled, "Preset mirror fills a read-only HTTPS address");
        ((ComboBox)window.FindName("IndexMirror")).SelectedIndex = 4;
        ((ComboBox)window.FindName("ProxyKind")).SelectedIndex = 2;
        Check(((TextBox)window.FindName("IndexAddress")).IsEnabled && ((TextBox)window.FindName("ProxyAddress")).IsEnabled,
            "Allow custom HTTPS mirror and proxy configuration");
        ((Border)window.FindName("NetworkPanel")).Visibility = Visibility.Collapsed;
        ((ItemsControl)window.FindName("StoreList")).ItemsSource = CatalogTests.Samples();
        ((ListBox)window.FindName("Releases")).ItemsSource = CatalogTests.Versions();
        for (int i = 0; i < nav.Items.Count; i++)
        {
            nav.SelectedIndex = i;
            body.Measure(new Size(1060, 690));
            body.Arrange(new Rect(0, 0, 1060, 690));
            body.UpdateLayout();
            var bitmap = new RenderTargetBitmap(1060, 690, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(body);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            Directory.CreateDirectory(".dev");
            using var file = File.Create($".dev/page-{i}.png");
            encoder.Save(file);
        }
        Console.WriteLine($"Detected {((TextBlock)window.FindName("CoreVersion")).Text} / {((TextBlock)window.FindName("PythonVersion")).Text} / {((TextBlock)window.FindName("TorchVersion")).Text} / nodes {((TextBlock)window.FindName("NodeCount")).Text}");
        bool closing = false, closed = false;
        window.Closing += (_, e) => { e.Cancel = !closing; closing = true; };
        window.Closed += (_, _) => closed = true;
        window.CloseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(closing && !closed, "Custom close button respects canceled closing");
        window.Close();
        Check(closed, "Window closes after the veto is lifted");
        app.Shutdown();
    }
}
