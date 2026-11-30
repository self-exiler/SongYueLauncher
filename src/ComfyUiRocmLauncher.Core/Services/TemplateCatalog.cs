using ComfyUiRocmLauncher.Core.Models;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// GPU 模板（SRS FR-7，界面位于主页启动控制区）：内置模板（附录 B）+ 用户自定义模板的统一解析、应用（全量替换）与捕获。
/// </summary>
public sealed class TemplateCatalog
{
    // 静态字段初始化由运行时保证线程安全（等价于此前的 Lazy，少一层包装）。
    private static readonly TemplateCatalog Shared = new(EmbeddedJson.Load<GpuTemplateFile>(
        typeof(TemplateCatalog).Assembly, "Resources.gpu-templates.json", "gpu-templates.json"));

    private TemplateCatalog(GpuTemplateFile file)
    {
        Templates = file.Templates;
        CommonEnvVars = file.CommonEnvVars;
    }

    /// <summary>内置 GPU 模板（只读）。</summary>
    public IReadOnlyList<GpuTemplate> BuiltinTemplates => Templates;

    private IReadOnlyList<GpuTemplate> Templates { get; }

    private IReadOnlyDictionary<string, string> CommonEnvVars { get; }

    /// <summary>进程内单例。</summary>
    public static TemplateCatalog Instance => Shared;

    private GpuTemplate? Get(string id) =>
        Templates.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 展开模板环境变量（公共层 - 排除项 + 模板追加项），并替换 {comfyUiDir} / {venvDir} 占位符。
    /// </summary>
    public Dictionary<string, string> ExpandEnvVars(string templateId, string comfyUiDir, string venvDir)
    {
        var tpl = Get(templateId) ?? throw new ArgumentException($"未知模板 {templateId}", nameof(templateId));
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var excluded = new HashSet<string>(tpl.ExcludeCommonEnvVars, StringComparer.OrdinalIgnoreCase);

        foreach (var kv in CommonEnvVars)
        {
            if (excluded.Contains(kv.Key)) continue;
            result[kv.Key] = Expand(kv.Value, comfyUiDir, venvDir);
        }
        foreach (var kv in tpl.ExtraEnvVars)
        {
            result[kv.Key] = Expand(kv.Value, comfyUiDir, venvDir);
        }
        return result;
    }

    /// <summary>
    /// 把模板的启动参数写入结构化参数；会先关闭同互斥组的冲突项。
    /// </summary>
    public void ApplyArgs(string templateId, StructuredArgs args)
    {
        var tpl = Get(templateId) ?? throw new ArgumentException($"未知模板 {templateId}", nameof(templateId));
        var catalog = CliArgsCatalog.Instance;
        foreach (var a in tpl.Args)
        {
            catalog.EnforceMutex(args, a.Name);
            args.Enable(a.Name, true);
            if (!string.IsNullOrEmpty(a.Value)) args.SetValue(a.Name, a.Value!);
        }
    }

    /// <summary>内置 + 自定义模板的合并列表（供主页启动控制区下拉）。</summary>
    public IReadOnlyList<GpuTemplate> AllTemplates(AppConfig config) =>
        BuiltinTemplates.Concat(config.CustomTemplates).ToList();

    /// <summary>展开模板环境变量：内置走公共层组合，自定义取快照并替换占位符。</summary>
    public Dictionary<string, string> ResolveEnv(GpuTemplate tpl, AppConfig config)
    {
        var comfyDir = config.ComfyUiDir;
        var venvDir = LaunchEnvBuilder.VenvDirFrom(config.PythonExe);
        if (tpl.IsCustom)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in tpl.EnvSnapshot!)
                result[kv.Key] = Expand(kv.Value, comfyDir, venvDir);
            return result;
        }
        return ExpandEnvVars(tpl.Id, comfyDir, venvDir);
    }

    /// <summary>预览和实际应用共用解析结果，不修改模板或当前配置。</summary>
    public (Dictionary<string, string> Env, StructuredArgs Args) Preview(GpuTemplate tpl, AppConfig config)
    {
        var env = ResolveEnv(tpl, config);
        var args = tpl.ArgsSnapshot?.Clone() ?? new StructuredArgs();
        if (!tpl.IsCustom) ApplyArgs(tpl.Id, args);
        return (env, args);
    }

    /// <summary>全量替换自定义环境变量与结构化启动参数；额外参数不属于模板。</summary>
    public void ApplyTo(GpuTemplate tpl, AppConfig config)
    {
        var (env, args) = Preview(tpl, config);
        config.CustomEnvVars.Clear();
        foreach (var kv in env) config.CustomEnvVars[kv.Key] = kv.Value;
        config.Args.CopyFrom(args);
    }

    /// <summary>把当前配置捕获为自定义模板（FR-7.3）：环境变量反写占位符 + 参数深拷贝。</summary>
    public GpuTemplate CaptureAsTemplate(AppConfig config, string title, string id)
    {
        var template = new GpuTemplate { Id = id, Title = title };
        CaptureSettings(config, template);
        return template;
    }

    /// <summary>原位更新所选自定义模板；同名模板、内置模板和当前配置不受影响。</summary>
    public bool TryUpdateCustomTemplate(AppConfig config, GpuTemplate template)
    {
        if (!template.IsCustom || !config.CustomTemplates.Contains(template)) return false;
        CaptureSettings(config, template);
        return true;
    }

    private void CaptureSettings(AppConfig config, GpuTemplate template)
    {
        template.EnvSnapshot = CaptureEnvSnapshot(config);
        template.ArgsSnapshot = config.Args.Clone();
    }

    /// <summary>把 CustomEnvVars 中的 ComfyUI / venv 绝对路径反写为 {comfyUiDir}/{venvDir} 占位符。</summary>
    public Dictionary<string, string> CaptureEnvSnapshot(AppConfig config)
    {
        var comfyDir = config.ComfyUiDir;
        var venvDir = LaunchEnvBuilder.VenvDirFrom(config.PythonExe);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in config.CustomEnvVars)
        {
            var value = kv.Value;
            // venvDir 通常以 comfyDir 为前缀，先替换较长的 venvDir
            if (!string.IsNullOrEmpty(venvDir)) value = value.Replace(venvDir, "{venvDir}", StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(comfyDir)) value = value.Replace(comfyDir, "{comfyUiDir}", StringComparison.Ordinal);
            result[kv.Key] = value;
        }
        return result;
    }

    /// <summary>由标题生成模板 id，重名追加 _2 / _3 …</summary>
    public static string CaptureId(string title, AppConfig config)
    {
        var slug = new string(title.Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
        if (slug.Length == 0) slug = "custom";
        var id = slug;
        var used = Instance.AllTemplates(config).Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 2; used.Contains(id); i++)
            id = slug + "_" + i;
        return id;
    }

    private static string Expand(string value, string comfyUiDir, string venvDir) =>
        value.Replace("{comfyUiDir}", comfyUiDir, StringComparison.Ordinal)
             .Replace("{venvDir}", venvDir, StringComparison.Ordinal);
}
