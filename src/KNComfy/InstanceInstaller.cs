using System.IO;

namespace KNComfy;

public sealed class InstanceInstaller(ProfileStore profiles)
{
    public static string Validate(string destination)
    {
        if (!Path.IsPathFullyQualified(destination) || destination.Contains(';'))
            throw new IOException("请选择不含分号的绝对路径。");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (Path.GetDirectoryName(root) == null || File.Exists(root)) throw new IOException("请选择空文件夹。");
        for (var d = new DirectoryInfo(root); d != null; d = d.Parent)
        {
            if (!d.Exists) continue;
            LocalFiles.Plain(d.FullName);
            var core = Bundle.Locate(d.FullName).Core;
            if (File.Exists(Path.Combine(core, "main.py")) &&
                (core != d.FullName || Directory.Exists(Path.Combine(core, "comfy"))))
                throw new IOException("请在已有实例之外选择新目录。");
        }
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new IOException("目标目录必须为空，不能包含隐藏文件。");
        return root;
    }

    public Task<Bundle> InstallAsync(string destination, CoreRelease release, RuntimeSpec spec,
        Action<string> progress, CancellationToken token) => Task.Run(async () =>
    {
        if (!release.Valid || !spec.Valid) throw new IOException("版本组合无效。");
        var root = Validate(destination);
        Directory.CreateDirectory(root);
        using var guard = new FileStream(Path.Combine(root, ".install.lock"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        if (Directory.EnumerateFileSystemEntries(root).Count() != 1) throw new IOException("安装目录已变化。");
        var original = Bundle.Scan(root);
        var profile = profiles.Folder(original);
        if (Directory.Exists(profile)) LocalFiles.Plain(profile);
        var downloads = Path.Combine(profile, "downloads");
        if (Directory.Exists(downloads)) LocalFiles.Plain(downloads);
        if (File.Exists(Path.Combine(profile, "settings.json")) ||
            File.Exists(Path.Combine(profile, "shared-models.yaml")) ||
            File.Exists(Path.Combine(profile, "core-selection.json")) ||
            File.Exists(Path.Combine(profile, "envs", "original", "active.txt")))
            throw new IOException("该位置已有实例配置，请选择未使用的目录。");
        var stage = Directory.CreateDirectory(Path.Combine(root, ".install-" + Guid.NewGuid().ToString("N"))).FullName;
        var core = Path.Combine(stage, "ComfyUI");
        var python = Path.Combine(root, "python");
        bool placed = false;
        try
        {
            progress("克隆官方核心并核对提交  ·  " + release);
            CoreManager.Clone(core, release, token);
            await new RuntimeInstaller(profile, progress).Install(Path.Combine(stage, "runtime"), core, spec, token, tools =>
            {
                // Generate pip entry points at their final absolute path.
                Directory.Move(tools, python);
                placed = true;
                return python;
            });
            progress("启动核心自检  ·  禁用第三方节点");
            var check = Directory.CreateDirectory(Path.Combine(stage, "check")).FullName;
            var user = Directory.CreateDirectory(Path.Combine(check, "user")).FullName;
            List<string> args = ["-c", "import runpy,sys,os; sys.path.insert(0,os.getcwd()); runpy.run_path('main.py',run_name='__main__')",
                "--disable-all-custom-nodes", "--disable-auto-launch", "--quick-test-for-ci",
                "--user-directory", user, "--temp-directory", Path.Combine(check, "temp")];
            if (spec.Build == "cpu") args.Add("--cpu");
            await RuntimeInstaller.Run(Path.Combine(python, "python.exe"), core, token, args.ToArray());
            token.ThrowIfCancellationRequested();
            Directory.Move(core, original.Core);
            placed = false;
            return Bundle.Scan(root);
        }
        catch
        {
            if (placed) Directory.Move(python, Path.Combine(stage, "failed-python"));
            throw;
        }
        finally { LocalFiles.Discard(stage); }
    }, token);
}
