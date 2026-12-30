using System.Text.Json;
using System.Text.Json.Nodes;
using ComfyUiRocmLauncher.Shared;

namespace ComfyUiRocmLauncher.QqBot.Config;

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
    public string Command { get; set; } = "";
    public string DisplayName { get; set; } = "";

    /// <summary>相对项目根的路径, 用于回写配置。</summary>
    public string TemplateRelative { get; set; } = "";

    /// <summary>绝对路径, 用于读文件。</summary>
    public string TemplatePath { get; set; } = "";

    public int EstimatedSeconds { get; set; } = 90;
    public int TimeoutSeconds { get; set; } = 420;

    /// <summary>禁用后不再响应指令, 但仍保留在配置里。</summary>
    public bool Enabled { get; set; } = true;

    public IReadOnlyList<WorkflowPatch> Patches { get; set; } = [];

    /// <summary>模板原文, 每次任务克隆一份再打补丁, 避免并发共享可变状态。</summary>
    public string TemplateJson { get; set; } = "";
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
    private static readonly JsonSerializerOptions RegistryJsonOptions = new()
    {
        // 配置文件用 camelCase（estimatedSeconds/template 等），POCO 用 PascalCase
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly Dictionary<string, WorkflowDefinition> _commands;

    /// <summary>config/workflows.json 的强类型反序列化目标；未识别字段自然忽略。</summary>
    private sealed class WorkflowRegistryDocument
    {
        public WorkflowDefaults? Defaults { get; set; }
        public Dictionary<string, JsonElement>? Commands { get; set; }
    }

    private sealed class WorkflowDefaults
    {
        public int? EstimatedSeconds { get; set; }
        public int? TimeoutSeconds { get; set; }
    }

    private sealed class WorkflowEntry
    {
        public string? Template { get; set; }
        public string? DisplayName { get; set; }
        public int? EstimatedSeconds { get; set; }
        public int? TimeoutSeconds { get; set; }
        public bool? Enabled { get; set; }
        public List<JsonElement>? Patches { get; set; }
    }

    private sealed class WorkflowPatchEntry
    {
        public string? Path { get; set; }
        public string? From { get; set; }
        public JsonNode? Value { get; set; }
    }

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

    public static WorkflowRegistry Empty => new(new Dictionary<string, WorkflowDefinition>(StringComparer.OrdinalIgnoreCase));

    /// <summary>从内存定义创建注册表并做完整自检（供模拟测试与单测使用）。</summary>
    public static WorkflowRegistry Create(IEnumerable<WorkflowDefinition> definitions)
    {
        var commands = new Dictionary<string, WorkflowDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var def in definitions)
        {
            if (string.IsNullOrWhiteSpace(def.Command) || def.Command.Any(char.IsWhiteSpace))
                throw new InvalidOperationException("指令名不能为空或包含空格");
            if (IsReservedCommand(def.Command))
                throw new InvalidOperationException($"指令名「{def.Command}」与内置帮助指令冲突");
            Validate(def);
            if (!commands.TryAdd(def.Command, def))
                throw new InvalidOperationException($"指令名「{def.Command}」重复了");
        }
        return new WorkflowRegistry(commands);
    }

    public static WorkflowRegistry Load(string root, bool allowMissing = false)
    {
        var path = Path.Combine(root, "config", "workflows.json");
        if (!File.Exists(path))
        {
            if (allowMissing) return Empty;
            throw new FileNotFoundException($"找不到工作流注册表: {path}");
        }

        using var parsed = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });
        if (parsed.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"{path} 根节点不是 JSON 对象");

        var doc = parsed.RootElement.Deserialize<WorkflowRegistryDocument>(RegistryJsonOptions)
            ?? throw new InvalidOperationException($"{path} 根节点不是 JSON 对象");

        var defaultEstimate = doc.Defaults?.EstimatedSeconds ?? 90;
        var defaultTimeout = doc.Defaults?.TimeoutSeconds ?? 420;

        var commands = new Dictionary<string, WorkflowDefinition>(StringComparer.OrdinalIgnoreCase);
        var entries = doc.Commands
            ?? throw new InvalidOperationException($"{path} 缺少 commands 节点");

        foreach (var (name, node) in entries)
        {
            // 非对象条目（注释字符串、null 等）直接跳过
            if (node.ValueKind != JsonValueKind.Object) continue;
            var cfg = node.Deserialize<WorkflowEntry>(RegistryJsonOptions);
            if (cfg is null) continue;

            var templateRel = cfg.Template
                ?? throw new InvalidOperationException($"指令 '{name}' 缺少 template");
            var templatePath = ResolveTemplatePath(root, templateRel);

            if (!File.Exists(templatePath))
                throw new FileNotFoundException($"指令 '{name}' 的模板不存在: {templatePath}");

            var patches = new List<WorkflowPatch>();
            if (cfg.Patches is not null)
            {
                foreach (var p in cfg.Patches)
                {
                    if (p.ValueKind != JsonValueKind.Object) continue;
                    var po = p.Deserialize<WorkflowPatchEntry>(RegistryJsonOptions);
                    var patchPath = po?.Path
                        ?? throw new InvalidOperationException($"指令 '{name}' 有 patch 缺少 path");
                    patches.Add(new WorkflowPatch
                    {
                        Path = patchPath,
                        From = po!.From,
                        Value = po.Value?.DeepClone(),
                    });
                }
            }

            var definition = new WorkflowDefinition
            {
                Command = name,
                DisplayName = cfg.DisplayName ?? name,
                TemplateRelative = templateRel,
                TemplatePath = templatePath,
                EstimatedSeconds = cfg.EstimatedSeconds ?? defaultEstimate,
                TimeoutSeconds = cfg.TimeoutSeconds ?? defaultTimeout,
                Enabled = cfg.Enabled ?? true,
                Patches = patches,
                TemplateJson = File.ReadAllText(templatePath),
            };

            Validate(definition);
            if (!commands.TryAdd(name, definition))
                throw new InvalidOperationException($"指令名「{name}」重复了");
        }

        return new WorkflowRegistry(commands);
    }

    /// <summary>把条目原子写回 config/workflows.json；目录不存在时自动创建，保留原有 defaults。</summary>
    public static void Save(string root, IEnumerable<WorkflowDefinition> definitions)
    {
        var list = definitions.ToList();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var commands = new JsonObject();
        var fullRoot = Path.GetFullPath(root) + Path.DirectorySeparatorChar;

        foreach (var def in list.OrderBy(d => d.Command, StringComparer.OrdinalIgnoreCase))
        {
            var command = def.Command.Trim();
            if (command.Length == 0 || command.Any(char.IsWhiteSpace))
                throw new InvalidOperationException("指令名不能为空或包含空格");
            if (!seen.Add(command))
                throw new InvalidOperationException($"指令名「{command}」重复了");
            if (IsReservedCommand(command))
                throw new InvalidOperationException($"指令名「{command}」与内置帮助指令冲突");

            var templatePath = ResolveTemplatePath(root, def.TemplateRelative);
            var templateJson = File.Exists(templatePath)
                ? File.ReadAllText(templatePath)
                : def.TemplateJson;
            var normalized = new WorkflowDefinition
            {
                Command = command,
                DisplayName = def.DisplayName,
                TemplateRelative = def.TemplateRelative,
                TemplatePath = templatePath,
                EstimatedSeconds = def.EstimatedSeconds,
                TimeoutSeconds = def.TimeoutSeconds,
                Enabled = def.Enabled,
                Patches = def.Patches,
                TemplateJson = templateJson,
            };
            Validate(normalized);

            var patches = new JsonArray();
            foreach (var patch in def.Patches)
            {
                var item = new JsonObject { ["path"] = patch.Path };
                if (!string.IsNullOrEmpty(patch.From)) item["from"] = patch.From;
                if (patch.Value is not null) item["value"] = patch.Value.DeepClone();
                patches.Add(item);
            }

            commands[command] = new JsonObject
            {
                ["displayName"] = string.IsNullOrWhiteSpace(def.DisplayName) ? command : def.DisplayName,
                ["template"] = def.TemplateRelative.Replace('\\', '/'),
                ["estimatedSeconds"] = Math.Max(1, def.EstimatedSeconds),
                ["timeoutSeconds"] = Math.Max(1, def.TimeoutSeconds),
                ["enabled"] = def.Enabled,
                ["patches"] = patches,
            };
        }

        var path = Path.Combine(root, "config", "workflows.json");
        JsonObject? defaults = null;
        if (File.Exists(path))
        {
            try { defaults = (JsonNode.Parse(File.ReadAllText(path)) as JsonObject)?["defaults"]?.DeepClone() as JsonObject; }
            catch (JsonException) { /* 旧文件损坏时重置 defaults */ }
        }
        defaults ??= new JsonObject { ["estimatedSeconds"] = 90, ["timeoutSeconds"] = 420 };

        var doc = new JsonObject
        {
            ["//"] = "指令 -> 工作流模板 + 提示词注入点。由松月启动器生成, 也可手改。",
            ["//patch"] = "path 用 a.b.c 语法定位到 API 格式 JSON 的字段; from 取值 prompt/negative/seed/width/height/filenamePrefix, 其余用 value 写死。",
            ["defaults"] = defaults,
            ["commands"] = commands,
        };

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        AtomicFile.WriteAllText(path, json);
    }

    public static bool IsReservedCommand(string command) =>
        command.Trim().Equals("help", StringComparison.OrdinalIgnoreCase) ||
        command.Trim().Equals("/help", StringComparison.OrdinalIgnoreCase) ||
        command.Trim().Equals("帮助", StringComparison.OrdinalIgnoreCase);

    private static string ResolveTemplatePath(string root, string templateRelative)
    {
        if (string.IsNullOrWhiteSpace(templateRelative))
            throw new InvalidOperationException("工作流模板路径不能为空");
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(fullRoot,
            templateRelative.Replace('/', Path.DirectorySeparatorChar)));
        if (!candidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"工作流模板路径超出允许目录：{templateRelative}");
        return candidate;
    }

    /// <summary>启动与保存自检：必须是 API 格式模板，且 patch 路径与来源有效。</summary>
    public static void Validate(WorkflowDefinition definition)
    {
        var root = JsonNode.Parse(definition.TemplateJson)?.AsObject()
            ?? throw new InvalidOperationException($"模板不是合法 JSON: {definition.TemplatePath}");
        if (root.ContainsKey("nodes"))
            throw new InvalidOperationException($"这是 ComfyUI 的 UI 格式模板，请改用「导出(API)」JSON：{Path.GetFileName(definition.TemplatePath)}");

        foreach (var patch in definition.Patches)
        {
            if (!TryResolve(root, patch.Path, out _))
                throw new InvalidOperationException(
                    $"指令 '{definition.Command}' 的 patch 路径 '{patch.Path}' 在模板 {Path.GetFileName(definition.TemplatePath)} 中不存在");

            var known = new[] { "prompt", "negative", "seed", "width", "height", "filenamePrefix" };
            if (!string.IsNullOrEmpty(patch.From) && !known.Contains(patch.From, StringComparer.OrdinalIgnoreCase))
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
        var root = JsonNode.Parse(templateJson)?.AsObject()
            ?? throw new InvalidOperationException("模板不是合法 JSON 对象");

        var textEncoders = new List<(string Id, string Title)>();
        var seedCandidates = new List<(string ClassType, string Path)>();
        var batchCandidates = new List<(string ClassType, string Path)>();

        foreach (var (id, node) in root)
        {
            if (node is not JsonObject obj) continue;
            var classType = obj["class_type"]?.GetValue<string>() ?? "";
            var title = obj["_meta"]?["title"]?.GetValue<string>() ?? "";
            var inputs = obj["inputs"] as JsonObject;

            if (classType.Contains("CLIPTextEncode", StringComparison.OrdinalIgnoreCase) ||
                classType.Contains("TextEncode", StringComparison.OrdinalIgnoreCase) ||
                (inputs?["text"] is JsonValue textValue && textValue.TryGetValue<string>(out _)))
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

    private static bool ContainsAny(string title, string[] words) =>
        words.Any(w => title.Contains(w, StringComparison.OrdinalIgnoreCase));

    private static long NumericId(string id) => long.TryParse(id, out var n) ? n : long.MaxValue;
}
