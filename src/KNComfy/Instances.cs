using System.IO;
using System.Text.Json;

namespace KNComfy;

public sealed record InstanceEntry(string Name, string Root)
{
    public override string ToString() => Name;
}

public sealed record InstanceList(string? Selected, List<InstanceEntry> Items);

public sealed class InstanceCatalog(string home)
{
    readonly string file = Path.Combine(home, "instances.json");
    public static bool Same(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(a),
        Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

    public InstanceList Read()
    {
        if (!File.Exists(file)) return new(null, []);
        InstanceList? state;
        try { state = JsonSerializer.Deserialize<InstanceList>(File.ReadAllText(file)); }
        catch (JsonException ex) { throw new IOException("实例列表格式错误，已保留原文件。", ex); }
        if (state?.Items == null || state.Items.Any(i => i == null || string.IsNullOrWhiteSpace(i.Name)
            || string.IsNullOrWhiteSpace(i.Root) || !Path.IsPathFullyQualified(i.Root)) ||
            state.Selected != null && !state.Items.Any(i => Same(i.Root, state.Selected)))
            throw new IOException("实例记录不完整，已保留原文件。");
        return state;
    }

    public string Startup(string fallback)
    {
        var last = Read().Selected;
        return last != null && Directory.Exists(last) && Bundle.Scan(last).Ready ? last : fallback;
    }

    void Edit(Func<InstanceList, InstanceList> update)
    {
        Directory.CreateDirectory(home);
        using var guard = File.Open(file + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var next = update(Read());
        var temp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(next));
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }

    public void Remember(Bundle bundle, string? name = null, bool select = true)
    {
        if (!bundle.Ready) throw new IOException("请选择包含 ComfyUI 和 Python 的有效实例。");
        if (name != null && (string.IsNullOrWhiteSpace(name) || name.Length > 60 || name.Any(char.IsControl)))
            throw new IOException("请填写 1 至 60 个字符的实例名称。");
        Edit(state =>
        {
            var i = state.Items.FindIndex(item => Same(item.Root, bundle.Root));
            var item = new InstanceEntry(name?.Trim() ?? (i >= 0 ? state.Items[i].Name : new DirectoryInfo(bundle.Root).Name),
                bundle.Root);
            if (i < 0) state.Items.Add(item);
            else state.Items[i] = item;
            return select ? state with { Selected = bundle.Root } : state;
        });
    }

    public void Forget(string root) => Edit(state =>
    {
        state.Items.RemoveAll(item => Same(item.Root, root));
        return state.Selected != null && Same(state.Selected, root) ? state with { Selected = null } : state;
    });
}

// JSON is also valid YAML. Only model search categories go into this separate file.
// ComfyUI keeps its local folders first. Never share custom_nodes, user, input or output.
public sealed class ModelSharing(Bundle bundle, string profile)
{
    static readonly string[] Categories = [
        "checkpoints", "configs", "loras", "vae", "clip_vision", "style_models", "embeddings", "diffusers",
        "vae_approx", "gligen", "upscale_models", "latent_upscale_models", "hypernetworks", "photomaker",
        "classifiers", "model_patches", "audio_encoders", "background_removal", "frame_interpolation",
        "geometry_estimation", "optical_flow", "detection", "ipadapter", "onnx", "sams"
    ];
    internal static string Config(string profile) => Path.Combine(profile, "shared-models.yaml");
    static Dictionary<string, string> Map(string root)
    {
        var fields = Categories.ToDictionary(c => c, c => c);
        fields["base_path"] = root;
        fields["text_encoders"] = "text_encoders\nclip";
        fields["diffusion_models"] = "diffusion_models\nunet";
        fields["controlnet"] = "controlnet\nt2i_adapter";
        return fields;
    }

    public List<string> Roots()
    {
        string file = Config(profile);
        if (!File.Exists(file)) return [];
        LocalFiles.Plain(file);
        try
        {
            var data = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(file));
            if (data != null && data.Values.All(m => m != null && m.TryGetValue("base_path", out var path) &&
                !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
                m.OrderBy(x => x.Key).SequenceEqual(Map(path).OrderBy(x => x.Key))))
                return data.Values.Select(m => m["base_path"]).ToList();
        }
        catch (JsonException) { }
        throw new IOException("共享配置异常，请核对 " + file);
    }

    public void Add(string directory)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Directory.Exists(path) || InstanceCatalog.Same(path, Path.Combine(bundle.Core, "models")))
            throw new IOException("请选择其他实例的 models 或公共模型库目录。");
        if (path.Contains('%') || path.Contains('$') || path.Any(char.IsControl))
            throw new IOException("模型路径不能含环境变量标记或控制字符。");
        if (!Map(path).Where(p => p.Key != "base_path").SelectMany(p => p.Value.Split('\n'))
            .Any(name => Directory.Exists(Path.Combine(path, name))))
            throw new IOException("请选择包含 checkpoints、loras、vae 等分类子目录的模型库根目录。");
        Change(paths =>
        {
            if (paths.Any(p => InstanceCatalog.Same(p, path))) throw new IOException("已共享此目录。");
            paths.Add(path);
        });
    }

    public void Remove(string path) => Change(paths => paths.RemoveAll(p => InstanceCatalog.Same(p, path)));

    void Change(Action<List<string>> change)
    {
        using var guard = new PluginManager(bundle, profile).Acquire();
        var paths = Roots();
        change(paths);
        var file = Config(profile);
        if (paths.Count == 0) { File.Delete(file); return; }
        var maps = paths.Select((p, i) => (key: "kncomfy_" + i, map: Map(p))).ToDictionary(x => x.key, x => x.map);
        var temp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(maps));
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }
}
