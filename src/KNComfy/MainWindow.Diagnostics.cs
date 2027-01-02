using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace KNComfy;

public partial class MainWindow
{
    StartupAnalyzer startup = new();
    CompatibilityResult? compatibility;
    List<Diagnosis> diagnostics = [];
    (string Port, Options Options)? undo;
    int? lastExit;
    Diagnosis? SelectedDiagnosis => Report.SelectedItem as Diagnosis;
    void OpenDiagnosticLog(object sender, RoutedEventArgs e) => Nav.SelectedIndex = Array.IndexOf(pages, Logs);

    void ResetDiagnostics(bool keepSettings)
    {
        startup = new();
        lastExit = null;
        if (!keepSettings) undo = null;
        compatibility = null;
        DiagnosticStatus.Text = "按 F1 打开此页。日志和路径仅在本机查看，导出只包含诊断摘要。";
    }

    void Checks()
    {
        if (bundle == null) return;
        var items = new List<Diagnosis>();
        try
        {
            var components = LegacyComponents.Inspect(bundle.Root);
            if (components.Count > 0)
                items.Add(new("LEGACY_FILES", "旧整合包组件识别",
                    "只读检查。切换到新实例后，可用迁移向导复制数据。请保留原有目录，直到完成验证。",
                    Remedy.Instance, string.Join("\n", components)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { items.Add(new("LEGACY_FILES", "旧组件检查未完成", "请核对目录访问权限。", Remedy.Logs, ex.Message)); }
        var port = (active ?? Current())?.Port;
        bool ok = port.HasValue && (session != null || Launch.Available(port.Value));
        items.Add(new("PORT", ok ? "本机端口" : "端口无效或已被占用",
            ok ? "仅监听本机回环地址。" : "换用附近的空闲端口，保留占用当前端口的进程。",
            ok ? Remedy.None : Remedy.Port, port == null ? "请输入 1 到 65535 的整数" :
                $"127.0.0.1:{port}" + (session != null ? "  ·  本次会话" : ""), !ok));

        if (invalidSelection)
            items.Add(new("CORE", "核心选择无效", "核对核心文件，或从核心版本页切回安装目录中的核心。", Remedy.Core, CoreStatus.Text));
        if (runtimeError != null)
            items.Add(new("RUNTIME", "环境绑定无效", "选择有效的环境，或恢复实例自带的 Python。", Remedy.Runtime, runtimeError));
        else if (runtime != null)
            items.Add(new("RUNTIME", "托管环境", "当前核心已绑定独立解释器。", Evidence: runtime.ToString(), Warning: false));
        try
        {
            if (PromptResources.Locate(bundle) is { } prompt) items.Add(prompt.Inspect());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            items.Add(new("PROMPT_FILES", "插件资源无法检查", "请核对文件权限。", Remedy.Plugins, ex.Message));
        }
        foreach (var item in startup.Issues)
        {
            if (item.Code == "PORT") continue; // Always test the currently selected port.
            if (item.Code == "PROMPT_FILES") items.RemoveAll(i => i.Code == item.Code && !i.Warning);
            items.Add(item);
        }

        if (compatibility != null) items.AddRange(compatibility.Items);
        foreach (var f in bundle.Findings)
        {
            if (runtime != null && f.Title is "Python 解释器" or "PyTorch" or "CUDA 优化" or "ONNX Runtime 包重叠" or "插件兼容依赖")
                continue;
            var (code, fix, tip) = f.Title switch
            {
                "核心入口" => ("ENTRY", Remedy.Instance, "确认实例包含 ComfyUI 主程序。"),
                "Python 解释器" => ("PYTHON", Remedy.Instance, "核对当前实例的解释器。"),
                "PyTorch" => ("TORCH", Remedy.Runtime, "深度检测可以验证实际张量运算。"),
                "CUDA 优化" => ("CUDA_HINT", Remedy.Runtime, "可在独立环境中验证其他 PyTorch 构建。"),
                "ONNX Runtime 包重叠" => ("ONNX", Remedy.Runtime, "多个发行包共享同一模块，避免直接卸载。"),
                "节点预启动脚本" => ("SCRIPTS", Remedy.Plugins, "启用第三方节点前请确认来源。预启动脚本可能写入依赖。"),
                "旧版兼容" => ("LEGACY", Remedy.Settings, "检查是否识别到旧启动偏好。"),
                "Git for Windows" => ("GIT", Remedy.None, "在线克隆及更新核心和插件需要 Git for Windows。"),
                "插件兼容依赖" => ("LAYER", Remedy.Runtime, "核对旧版整合包的独立依赖层。"),
                _ => ("OTHER", Remedy.None, "请核对本机环境。")
            };
            items.Add(new(code, f.Title, tip, f.Warning ? fix : Remedy.None, f.Detail, f.Warning));
        }
        try
        {
            var roots = Models.Roots();
            var missing = roots.Where(path => !Directory.Exists(path)).ToList();
            items.Add(new("SHARED", missing.Count == 0 ? "共享模型目录" : "共享模型库不可用",
                "检查共享路径和磁盘是否可访问。不会改动模型文件。",
                missing.Count > 0 ? Remedy.Models : Remedy.None,
                missing.Count > 0 ? string.Join("\n", missing.Take(4)) : $"已登记 {roots.Count} 个目录", missing.Count > 0));
        }
        catch (Exception ex)
        {
            items.Add(new("SHARED_CONFIG", "共享配置异常", "检查模型库配置文件和访问权限。", Remedy.Models, ex.Message));
        }
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(profiles.Folder(bundle))!);
            bool low = drive.AvailableFreeSpace < 5L * 1024 * 1024 * 1024;
            items.Add(new("SPACE", "托管环境所在磁盘", "创建环境副本或快照前请按未压缩大小预留空间。",
                low ? Remedy.Storage : Remedy.None, "可用 " + StorageEntry.Format(drive.AvailableFreeSpace), low));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        { items.Add(new("SPACE", "无法读取磁盘信息", "检查磁盘和访问权限。", Remedy.Storage, ex.Message)); }

        diagnostics = items.DistinctBy(i => i.Code).OrderByDescending(i => i.Warning)
            .ThenByDescending(i => i.Temporary).ToList();
        int count = diagnostics.Count(i => i.Warning);
        CheckTitle.Text = count > 0 ? $"环境检查  ·  {count} 项需关注" : "基础检查通过";
        DiagnosticTitle.Text = count > 0 ? $"{count} 项需关注" : "未发现异常";
        DiagnosticCount.Text = $"共 {diagnostics.Count} 项   ·   " +
            (compatibility == null ? "未深度检测" : $"上次检测 {compatibility.Time:HH:mm:ss}");
        FilterDiagnostic(this, null);
    }

    void FilterDiagnostic(object sender, RoutedEventArgs? e)
    {
        if (Report == null) return;
        var keep = SelectedDiagnosis?.Code;
        var visible = diagnostics.Where(x => WarningsOnly.IsChecked != true || x.Warning).ToList();
        Report.ItemsSource = visible;
        Report.SelectedItem = visible.Find(x => x.Code == keep && x.Warning) ?? visible.FirstOrDefault();
        NoFindings.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticPicked(this, null);
    }

    void DiagnosticPicked(object sender, SelectionChangedEventArgs? e)
    {
        var row = SelectedDiagnosis;
        FindingTitle.Text = row?.Title ?? "暂无需关注项";
        FindingCode.Text = row?.Code ?? "";
        FindingHelp.Text = row?.Advice ?? "可以取消筛选查看全部检查项，或进行深度检测。";
        FindingEvidence.Text = row?.Evidence ?? "";
        FindingEvidence.Visibility = string.IsNullOrEmpty(row?.Evidence) ? Visibility.Collapsed : Visibility.Visible;
        FindingAction.Content = row?.Button;
        FindingAction.Visibility = row == null || row.Action is Remedy.None or Remedy.Safe ? Visibility.Collapsed : Visibility.Visible;
        DiagnosticState();
    }

    void DiagnosticState()
    {
        var idle = session == null && operation == null;
        var row = SelectedDiagnosis;
        CheckDeep.IsEnabled = CanManage && runtimeError == null && !invalidSelection && Current() != null;
        SafeStart.IsEnabled = CanManage && runtimeError == null && !invalidSelection;
        RefreshChecks.IsEnabled = idle;
        ExportChecks.IsEnabled = bundle != null && operation == null;
        StopChecks.Visibility = operation == null ? Visibility.Collapsed : Visibility.Visible;
        FixChecks.IsEnabled = idle && bundle != null && (QuickActions().Count > 0 ||
            CheckDeep.IsEnabled && diagnostics.Any(x => x.Action == Remedy.Dependencies));
        UndoChecks.Visibility = undo == null ? Visibility.Collapsed : Visibility.Visible;
        UndoChecks.IsEnabled = idle;
        FindingAction.IsEnabled = row != null && (row.Temporary ? idle && CanAdjust(row.Action) :
            row.Action == Remedy.Dependencies ? CheckDeep.IsEnabled :
            row.Action == Remedy.PromptFiles ? CanManage : operation == null);
    }

    void RescanDiagnostic(object sender, RoutedEventArgs e)
    {
        if (bundle == null || session != null || operation != null) return;
        LoadBundle(bundle.Root, true);
        DiagnosticStatus.Text = "已重新扫描实例，清除上次启动和深度检测结果。";
    }

    async void InspectCompatibility(object sender, RoutedEventArgs e)
    {
        if (!CheckDeep.IsEnabled || bundle == null || Current() is not { } options) return;
        if (MessageBox.Show(this, "将运行当前 Python 和核心代码，核对包声明并进行张量计算。核心自检将禁用第三方节点并使用临时目录。请仅检测可信实例。继续吗？",
            "深度检测", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        operation = cts;
        compatibility = null;
        ManagementState();
        try
        {
            compatibility = await CompatibilityCheck.RunAsync(bundle, profiles.Folder(bundle), options, selection.Active,
                runtime?.Interpreter ?? bundle.Python, ShowProgress(DiagnosticStatus), cts.Token);
            DiagnosticStatus.Text = compatibility.Dependencies?.Summary ?? "检测结束，请查看结果。";
            if (compatibility.Dependencies is { } report)
            {
                Issues.ItemsSource = report.Issues;
                AuditStatus.Text = report.Summary;
            }
        }
        catch (OperationCanceledException) { DiagnosticStatus.Text = "检测已取消或超时。"; }
        catch (Exception ex) { DiagnosticStatus.Text = ex.Message; }
        finally { operation = null; UpdatePreview(); Checks(); ManagementState(); }
    }

    void StartSafe(object sender, RoutedEventArgs e)
    {
        if (!SafeStart.IsEnabled || session != null || operation != null) return;
        try
        {
            var options = Diagnosis.Adjust(Current() ?? ReadOptions(0), Remedy.Safe);
            Nav.SelectedIndex = Array.IndexOf(pages, Home);
            StartSession(options);
        }
        catch (Exception ex) { Error(ex); }
    }

    void StageOptions(Options proposed, string? port = null)
    {
        loading = true;
        try
        {
            Port.Text = port ?? proposed.Port.ToString();
            Memory.SelectedIndex = proposed.Memory;
            AutoOpenBrowser.IsChecked = proposed.AutoOpenBrowser;
            CpuVae.IsChecked = proposed.CpuVae;
        }
        finally { loading = false; }
        compatibility = null;
        UpdatePreview();
        Checks();
        ManagementState();
    }

    void AdjustStartup(IEnumerable<Remedy> changes)
    {
        if (session != null || operation != null) return;
        try
        {
            var before = Current() ?? ReadOptions(0);
            var next = before;
            var actions = changes.Distinct().ToList();
            if (!before.Valid && !actions.Contains(Remedy.Port)) actions.Insert(0, Remedy.Port);
            if (actions.Contains(Remedy.Cpu) || before.Memory == 4) actions.Remove(Remedy.LowMemory);
            foreach (var action in actions) next = Diagnosis.Adjust(next, action);
            if (next == before) { DiagnosticStatus.Text = "已使用建议设置。请核对其他诊断项。"; return; }
            undo ??= (Port.Text, before);
            StageOptions(next);
            DiagnosticStatus.Text = $"临时设置已生效   ·   端口 {next.Port}   ·   {((ComboBoxItem)Memory.SelectedItem).Content}。请重新启动验证。仅点击「保存设置」才会记住设置。";
        }
        catch (Exception ex) { DiagnosticStatus.Text = ex.Message; }
    }

    void UndoDiagnostics(object sender, RoutedEventArgs e)
    {
        if (undo is not { } previous || session != null || operation != null) return;
        undo = null;
        StageOptions(previous.Options, previous.Port);
        DiagnosticStatus.Text = "已撤销本轮临时设置。";
    }

    async Task RepairDependencies()
    {
        if (!CheckDeep.IsEnabled || bundle == null) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        operation = cts;
        ManagementState();
        DiagnosticStatus.Text = "正在核对真实依赖声明，准备修复方案…";
        RepairPlan? plan = null;
        try
        {
            plan = await Environments.PlanRepairsAsync(cts.Token);
            Issues.ItemsSource = plan.Before.Issues;
            AuditStatus.Text = plan.Before.Summary;
            DiagnosticStatus.Text = plan.Available ? "方案已准备，确认后才会创建副本。" : plan.Description;
        }
        catch (OperationCanceledException) { DiagnosticStatus.Text = "已取消检查。"; }
        catch (Exception ex) { DiagnosticStatus.Text = ex.Message; }
        finally { operation = null; UpdatePreview(); ManagementState(); }
        if (plan is { Available: true }) await RepairCopy(plan, DiagnosticStatus);
    }

    bool CanAdjust(Remedy action)
    {
        if (Current() is not { } before || action == Remedy.Port) return true;
        if (action == Remedy.LowMemory && before.Memory == 4) return false;
        return Diagnosis.Adjust(before, action, _ => true) != before;
    }

    List<Remedy> QuickActions()
    {
        var actions = diagnostics.Where(x => x.Warning && x.Temporary).Select(x => x.Action).ToList();
        return actions.Where(CanAdjust).ToList();
    }

    async void FixDiagnostic(object sender, RoutedEventArgs e)
    {
        var actions = QuickActions();
        if (actions.Count != 0) AdjustStartup(actions);
        else if (diagnostics.Any(i => i.Action == Remedy.Dependencies)) await RepairDependencies();
    }

    async void FollowDiagnosis(object sender, RoutedEventArgs e)
    {
        if (SelectedDiagnosis is not { } row) return;
        if (row.Temporary) { AdjustStartup([row.Action]); return; }
        if (row.Action == Remedy.Dependencies) { await RepairDependencies(); return; }
        if (row.Action == Remedy.PromptFiles)
        {
            try { await RestorePromptResources(); }
            catch (Exception ex) { Error(ex); }
            return;
        }
        var page = row.Action switch
        {
            Remedy.Runtime => Runtimes, Remedy.Core => Versions, Remedy.Models or Remedy.Instance => Instances,
            Remedy.Plugins => Nodes, Remedy.Storage => Disk, Remedy.Downloads => Downloads,
            Remedy.Settings => Settings, _ => (UIElement)Logs
        };
        Nav.SelectedIndex = Array.IndexOf(pages, page);
    }

    async Task RestorePromptResources()
    {
        if (!CanManage || bundle is not { } current || PromptResources.Locate(current) is not { } files) return;
        string? source = null;
        var summary = new List<string>();
        if (files.NeedModel)
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择已有的提示词插件 GGUF 权重",
                FileName = Path.GetFileName(files.Model), Filter = "GGUF 权重|*.gguf"
            };
            if (dialog.ShowDialog(this) != true) return;
            source = dialog.FileName;
            summary.Add($"复制本机 GGUF 权重（约 2.52 GiB）到\n{files.Model}");
        }
        if (files.NeedRuntime)
            summary.Add($"从 llama.cpp 官方 GitHub 下载 CPU 运行库（约 18 MiB）\n{PromptResources.Url}\n安装到 {files.Runtime}");
        if (summary.Count == 0) { Checks(); return; }
        var profile = profiles.Folder(current);
        await ExecuteJob("补齐本地推理组件", string.Join("\n\n", summary) +
            "\n\n校验权重和下载包的 SHA-256，不覆盖原文件。请仅为可信插件安装。",
            (_, token) => files.InstallAsync(current, profile, source, ShowProgress(DiagnosticStatus), token),
            DiagnosticStatus);
    }

    async void ExportDiagnostic(object sender, RoutedEventArgs e)
    {
        if (bundle == null || operation != null) return;
        Checks();
        var report = DiagnosticReport.Build(bundle, selection.Active, runtime, active ?? Current(), diagnostics, compatibility,
            lastExit, session?.Running == true);
        var dialog = new SaveFileDialog
        {
            FileName = $"KNComfy-{DateTime.Now:yyyyMMdd-HHmmss}", AddExtension = true,
            Filter = "Markdown 报告|*.md|JSON 报告|*.json", OverwritePrompt = true, Title = "导出脱敏诊断报告"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await Task.Run(() => report.Save(dialog.FileName));
            DiagnosticStatus.Text = "诊断报告已保存到本机。分享前请核对内容。";
        }
        catch (Exception ex) { Error(ex); }
    }
}
