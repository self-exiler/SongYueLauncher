using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace QqComfyBot.Config;

public sealed class WorkflowPatch
{
    /// <summary>点号路径, 例如 "11.inputs.text"。</summary>
    public string Path { get; set; } = "";

    /// <summary>prompt / negative / seed / width / height / filenamePrefix, 其余走 Value。</summary>
    public string? From { get; set; }

    public JsonNode? Value { get; set; }
}

public sealed class WorkflowDefinition
{
    public string Command { get; init; } = "";
    public string DisplayName { get; init; } = "";

    /// <summary>相对项目根的路径, 用于回写配置。</summary>
    public string TemplateRelative { get; init; } = "";

    /// <summary>绝对路径, 用于读文件。</summary>
    public string TemplatePath { get; init; } = "";

    public int EstimatedSeconds { get; init; } = 90;
    public int TimeoutSeconds { get; init; } = 420;

    /// <summary>禁用后不再响应指令, 但仍保留在配置里。</summary>
    public bool Enabled { get; init; } = true;

    public IReadOnlyList<WorkflowPatch> Patches { get; init; } = [];

    /// <summary>模板原文, 每次任务克隆一份再打补丁, 避免并发共享可变状态。</summary>
    public string TemplateJson { get; init; } = "";
}

public sealed class WorkflowInputs
{
    public string Prompt { get; init; } = "";
    public string? Negative { get; init; }
    public long? Seed { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public string? FilenamePrefix { get; init; }
}

/// <summary>
/// 指令注册表。核心目标: 代码里不出现任何 node id, 换工作流只改 config/workflows.json。
/// 加载时会先把每个 patch 路径在模板上试跑一遍, 配错了立刻报错, 而不是等用户 @ 了才炸。
/// </summary>
public sealed class WorkflowRegistry
{
    private readonly Dictionary<string, WorkflowDefinition> _commands;

    private WorkflowRegistry(Dictionary<string, WorkflowDefinition> commands) => _commands = commands;

    /// <summary>全部条目(含已禁用), 面板用来展示。</summary>
    public IReadOnlyCollection<WorkflowDefinition> All => _commands.Values;

    /// <summary>仅启用的条目, 用于解析指令与生成 help。</summary>
    public IEnumerable<WorkflowDefinition> Enabled =>
        _commands.Values.Where(w => w.Enabled).OrderBy(w => w.Command, StringComparer.OrdinalIgnoreCase);

    public bool TryGet(string command, out WorkflowDefinition definition)
    {
        if (_commands.TryGetValue(command, out definition!) && definition.Enabled)
            return true;

        definition = null!;
        return false;
    }

    public static WorkflowRegistry Load(string root)
    {
        var path = Path.Combine(root, "config", "workflows.json");
        if (!File.Exists(path))
            return new WorkflowRegistry(new(StringComparer.OrdinalIgnoreCase));

        var doc = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        })!.AsObject();

        var defaults = doc["defaults"]?.AsObject();
        var defaultEstimate = defaults?["estimatedSeconds"]?.GetValue<int>() ?? 90;
        var defaultTimeout = defaults?["timeoutSeconds"]?.GetValue<int>() ?? 420;

        var commands = new Dictionary<string, WorkflowDefinition>(StringComparer.OrdinalIgnoreCase);
        var entries = doc["commands"]?.AsObject()
            ?? throw new InvalidOperationException($"{path} 缺少 commands 节点");

        foreach (var (name, node) in entries)
        {
            if (node is not JsonObject cfg) continue;

            var templateRel = cfg["template"]?.GetValue<string>()
                ?? throw new InvalidOperationException($"指令 '{name}' 缺少 template");
            var templatePath = Path.GetFullPath(templateRel.Replace('/', Path.DirectorySeparatorChar), Path.GetFullPath(root));

            if (!File.Exists(templatePath))
                throw new FileNotFoundException($"指令 '{name}' 的模板不存在: {templatePath}");

            var patches = new List<WorkflowPatch>();
            if (cfg["patches"] is JsonArray arr)
            {
                foreach (var p in arr)
                {
                    if (p is not JsonObject po) continue;
                    var patchPath = po["path"]?.GetValue<string>()
                        ?? throw new InvalidOperationException($"指令 '{name}' 有 patch 缺少 path");
                    patches.Add(new WorkflowPatch
                    {
                        Path = patchPath,
                        From = po["from"]?.GetValue<string>(),
                        Value = po["value"]?.DeepClone(),
                    });
                }
            }

            var definition = new WorkflowDefinition
            {
                Command = name,
                DisplayName = cfg["displayName"]?.GetValue<string>() ?? name,
                TemplateRelative = templateRel,
                TemplatePath = templatePath,
                EstimatedSeconds = cfg["estimatedSeconds"]?.GetValue<int>() ?? defaultEstimate,
                TimeoutSeconds = cfg["timeoutSeconds"]?.GetValue<int>() ?? defaultTimeout,
                Enabled = cfg["enabled"]?.GetValue<bool>() ?? true,
                Patches = patches,
                TemplateJson = File.ReadAllText(templatePath),
            };

            Validate(definition);
            if (!commands.TryAdd(name, definition)) throw new InvalidOperationException($"工作流指令重复: {name}");
        }

        return new WorkflowRegistry(commands);
    }

    /// <summary>把当前条目写回 config/workflows.json（面板编辑后调用）。</summary>
    public static void Save(string root, IEnumerable<WorkflowDefinition> definitions)
    {
        var commands = new JsonObject();

        foreach (var def in definitions.OrderBy(d => d.Command, StringComparer.OrdinalIgnoreCase))
        {
            Validate(def);
            var patches = new JsonArray();
            foreach (var patch in def.Patches)
            {
                var item = new JsonObject { ["path"] = patch.Path };
                if (!string.IsNullOrEmpty(patch.From)) item["from"] = patch.From;
                if (patch.Value is not null) item["value"] = patch.Value.DeepClone();
                // 显式转成 JsonNode, 走 Add(JsonNode?) 而非泛型 Add<T>(T);
                // 后者在 NativeAOT 下会触发 IL2026/IL3050(需要运行时生成代码)
                patches.Add((JsonNode)item);
            }

            if (commands.Any(kv => string.Equals(kv.Key, def.Command, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"工作流指令重复: {def.Command}");
            commands[def.Command] = new JsonObject
            {
                ["displayName"] = def.DisplayName,
                ["template"] = def.TemplateRelative.Replace('\\', '/'),
                ["estimatedSeconds"] = def.EstimatedSeconds,
                ["timeoutSeconds"] = def.TimeoutSeconds,
                ["enabled"] = def.Enabled,
                ["patches"] = patches,
            };
        }

        var doc = new JsonObject
        {
            ["//"] = "指令 -> 工作流模板 + 提示词注入点。由管理面板生成, 也可手改。",
            ["//patch"] = "path 用 a.b.c 语法定位到 API 格式 JSON 的字段; from 取值 prompt/negative/seed/width/height/filenamePrefix, 其余用 value 写死。",
            ["defaults"] = new JsonObject { ["estimatedSeconds"] = 90, ["timeoutSeconds"] = 420 },
            ["commands"] = commands,
        };

        var path = Path.Combine(root, "config", "workflows.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>启动期自检: patch 路径必须能在模板上解析, 否则直接报错。</summary>
    internal static void Validate(WorkflowDefinition definition)
    {
        if (!Regex.IsMatch(definition.Command, @"\A[a-z0-9][a-z0-9_-]{0,31}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
            definition.Command.Equals("help", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("指令须以字母或数字开头，可包含 - 和 _，不能使用 help。");
        if (definition.EstimatedSeconds is < 1 or > 3600 || definition.TimeoutSeconds is < 1 or > 3600)
            throw new InvalidOperationException("预计用时和超时必须在 1–3600 秒之间。");
        var root = WorkflowInspector.ParseApiTemplate(definition.TemplateJson);

        foreach (var patch in definition.Patches)
        {
            if (!TryResolve(root, patch.Path, out _))
                throw new InvalidOperationException(
                    $"指令 '{definition.Command}' 的 patch 路径 '{patch.Path}' 在模板 {Path.GetFileName(definition.TemplatePath)} 中不存在");

            var known = new[] { "prompt", "negative", "seed", "width", "height", "filenamePrefix" };
            if (patch.From is not null && !known.Contains(patch.From, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"指令 '{definition.Command}' 的 patch '{patch.Path}' 使用了未知来源 '{patch.From}', 可选: {string.Join('/', known)}");
        }
    }

    /// <summary>把模板克隆一份, 按 patch 表写入提示词/seed 等, 产出可直接 POST /prompt 的 API JSON。</summary>
    public string BuildPrompt(WorkflowDefinition definition, WorkflowInputs inputs)
    {
        var root = JsonNode.Parse(definition.TemplateJson)!.AsObject();

        foreach (var patch in definition.Patches)
        {
            if (!TryResolve(root, patch.Path, out var container, out var key))
                throw new InvalidOperationException($"patch 路径 '{patch.Path}' 解析失败");

            // 既没有 from 也没有固定值 -> 这条 patch 是空操作, 直接跳过而不是把字段写成 null
            if (patch.From is null && patch.Value is null) continue;

            var value = patch.From?.ToLowerInvariant() switch
            {
                "prompt" => JsonValue.Create(inputs.Prompt),
                "negative" => inputs.Negative is null ? null : JsonValue.Create(inputs.Negative),
                "seed" => inputs.Seed is null ? null : JsonValue.Create(inputs.Seed.Value),
                "width" => inputs.Width is null ? null : JsonValue.Create(inputs.Width.Value),
                "height" => inputs.Height is null ? null : JsonValue.Create(inputs.Height.Value),
                "filenameprefix" => inputs.FilenamePrefix is null ? null : JsonValue.Create(inputs.FilenamePrefix),
                null => patch.Value?.DeepClone(),
                _ => throw new InvalidOperationException($"未知来源 '{patch.From}'"),
            };

            // from 有值但本次没提供 -> 保留模板原值, 不做覆盖
            if (value is null && patch.From is not null) continue;

            container![key!] = value;
        }

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    private static bool TryResolve(JsonNode root, string path, out JsonNode? result)
        => TryResolve(root, path, out result, out _);

    /// <summary>沿点号路径走到倒数第二层, 回传容器与末级 key。</summary>
    private static bool TryResolve(JsonNode root, string path, out JsonNode? container, out string? key)
    {
        container = null;
        key = null;

        var parts = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;

        JsonNode? current = root;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (current is not JsonObject obj || !obj.TryGetPropertyValue(parts[i], out current))
                return false;
        }

        container = current;
        key = parts[^1];
        return current is JsonObject parent && parent.ContainsKey(key);
    }
}

/// <summary>
/// 自动探测 API 格式工作流里的注入点: 正向/负向提示词、seed、batch_size。
/// 面板添加新工作流时用它给出建议值, 省得手工数 node id。
/// </summary>
public sealed class WorkflowDetection
{
    public string? PositivePath { get; init; }
    public string? NegativePath { get; init; }
    public string? SeedPath { get; init; }
    public string? BatchPath { get; init; }

    /// <summary>标题里没写 Positive/Negative, 只能按节点顺序猜 —— 界面要提示用户核对。</summary>
    public bool PositiveGuessed { get; init; }

    public IEnumerable<string> Describe()
    {
        if (PositivePath is not null)
            yield return $"正向提示词 -> {PositivePath}" + (PositiveGuessed ? "（按节点顺序推断，请核对）" : "");
        if (NegativePath is not null) yield return $"负向提示词 -> {NegativePath}（默认不改）";
        if (SeedPath is not null) yield return $"随机种子   -> {SeedPath}";
        if (BatchPath is not null) yield return $"出图张数   -> {BatchPath}";
    }
}

public static class WorkflowInspector
{
    private static readonly string[] PositiveWords = ["positive", "正向", "正面", "正"];
    private static readonly string[] NegativeWords = ["negative", "负向", "负面", "反向", "负"];

    /// <summary>
    /// 兼容 ComfyUI「导出(API)」产物: {节点id: {inputs, class_type, _meta}}。
    /// 额外字段(cnr_id / ver 等)一律忽略, 不影响识别。
    /// </summary>
    public static WorkflowDetection Detect(string templateJson)
    {
        var root = ParseApiTemplate(templateJson);

        var textEncoders = new List<(string Id, string Title)>();
        var seedCandidates = new List<(string ClassType, string Path)>();
        var batchCandidates = new List<(string ClassType, string Path)>();

        foreach (var (id, node) in root)
        {
            if (node is not JsonObject obj) continue;
            var classType = obj["class_type"]?.GetValue<string>() ?? "";
            var title = obj["_meta"]?["title"]?.GetValue<string>() ?? "";
            var inputs = obj["inputs"] as JsonObject;

            if (classType.Contains("CLIPTextEncode", StringComparison.OrdinalIgnoreCase))
                textEncoders.Add((id, title));

            if (inputs is null) continue;

            if (inputs.ContainsKey("seed") || inputs.ContainsKey("noise_seed"))
            {
                var key = inputs.ContainsKey("seed") ? "seed" : "noise_seed";
                seedCandidates.Add((classType, $"{id}.inputs.{key}"));
            }

            if (inputs.ContainsKey("batch_size"))
                batchCandidates.Add((classType, $"{id}.inputs.batch_size"));
        }

        // ---- 提示词: 先按标题认出正负向 ----
        var positive = textEncoders.FirstOrDefault(t => ContainsAny(t.Title, PositiveWords));
        var negative = textEncoders.FirstOrDefault(t => ContainsAny(t.Title, NegativeWords));

        var guessed = false;
        if (positive.Id is null && textEncoders.Count >= 1)
        {
            // 标题没写 -> 按节点 id 升序猜(常规工作流正向在前), 并在界面上提示核对
            var ordered = textEncoders.OrderBy(t => NumericId(t.Id)).ToList();
            positive = ordered[0];
            guessed = true;
        }

        if (negative.Id is null && textEncoders.Count > 1)
        {
            var others = textEncoders
                .Where(t => !string.Equals(t.Id, positive.Id, StringComparison.Ordinal))
                .OrderBy(t => NumericId(t.Id))
                .ToList();
            if (others.Count > 0) negative = others[0];
        }

        // ---- 种子: 优先采样器节点, 避免误取到某些辅助节点上的 seed ----
        var seedPath = seedCandidates
            .FirstOrDefault(c => c.ClassType.Contains("KSampler", StringComparison.OrdinalIgnoreCase)).Path
            ?? seedCandidates.FirstOrDefault().Path;

        // ---- 批次: 优先空 latent 节点 ----
        var batchPath = batchCandidates
            .FirstOrDefault(c => c.ClassType.Contains("Empty", StringComparison.OrdinalIgnoreCase)).Path
            ?? batchCandidates.FirstOrDefault().Path;

        return new WorkflowDetection
        {
            PositivePath = positive.Id is null ? null : $"{positive.Id}.inputs.text",
            NegativePath = negative.Id is null ? null : $"{negative.Id}.inputs.text",
            SeedPath = seedPath,
            BatchPath = batchPath,
            PositiveGuessed = guessed,
        };
    }

    internal static JsonObject ParseApiTemplate(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject root || root.Count == 0 || root.ContainsKey("nodes") ||
            root.Any(kv => kv.Value is not JsonObject node || node["class_type"] is not JsonValue || node["inputs"] is not JsonObject))
            throw new InvalidOperationException("请选择 ComfyUI 导出的 API 格式工作流，不是普通画布 JSON。");
        return root;
    }

    private static bool ContainsAny(string title, string[] words) =>
        words.Any(w => title.Contains(w, StringComparison.OrdinalIgnoreCase));

    private static long NumericId(string id) => long.TryParse(id, out var n) ? n : long.MaxValue;
}
