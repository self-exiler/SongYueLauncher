using System.Text;
using System.Text.Json;
using AiDiagnostics;
using AiDiagnostics.Agents;
using AiPromptComposer.Contracts;
using AiPromptComposer.Prompts;
using AiPromptComposer.Skills;
using Microsoft.Extensions.AI;

namespace AiPromptComposer.Pipeline;

/// <summary>
/// 提示词合成流水线：文字模式单阶段，图像反推模式「读图 → 生图」两阶段。
/// 每阶段经 MAF <see cref="AgentRuntime"/> 执行，输出严格 JSON 契约并做确定性校验与清洗。
/// </summary>
public sealed class PromptComposerPipeline
{
    private const int MaxTotalPairs = 60;
    private const int MaxPairsPerGroup = 20;
    private const int MaxPairChars = 2_000;
    private const int MaxAnnotationChars = 2_000;
    private const int MaxRetryFeedChars = 1_500;
    private const int MaxDynamicGroups = 16;
    private const int MaxGroupIdChars = 32;

    private readonly AgentRuntime _runtime;

    public PromptComposerPipeline(
        Func<AiApiOptions>? optionsFactory = null,
        Func<AiApiOptions, IChatClient>? chatClientFactory = null,
        HttpMessageHandler? transportHandler = null)
    {
        _runtime = new AgentRuntime(optionsFactory, chatClientFactory, transportHandler);
    }

    public async Task<PromptComposeResult> ComposeAsync(
        PromptComposeOptions options,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.ModelId))
            return new PromptComposeResult(false, Error: "请先选择一个 AI 模型。");

        var excluded = new HashSet<string>(options.ExcludedPairIds, StringComparer.Ordinal);
        string? visualSummary = null;
        string? readOutput = null;

        if (options.IsImageMode)
        {
            if (options.ReadSkill is null)
                return new PromptComposeResult(false, Error: "图像反推模式请先选择一个读图 Skill。");
            if (options.ReadSkill.Kind != PromptSkillKind.Read)
                return new PromptComposeResult(false, Error: "所选读图 Skill 的类型不是「读图」。");

            onStatus?.Invoke("正在反推图片视觉要素…");
            var readSpec = BuildSpec(MetaPrompts.ReadSystemPrompt, options.ReadSkill);
            var readMessages = BuildReadMessages(options);
            var readResult = await RunWithRetryAsync(readSpec, options.ModelId, readMessages,
                json => ParseReadElements(json, out visualSummary, out _), onStatus, cancellationToken)
                .ConfigureAwait(false);
            if (!readResult.Success)
                return new PromptComposeResult(false, Error: readResult.Error);
            readOutput = readResult.Text;
        }

        if (options.GenerationSkill.Kind != PromptSkillKind.Generation)
            return new PromptComposeResult(false, Error: "所选生图 Skill 的类型不是「生图」。");

        onStatus?.Invoke("正在按技能结构合成中英文提示词…");
        var generationSpec = BuildSpec(MetaPrompts.GenerationSystemPrompt, options.GenerationSkill);
        var generationMessages = BuildGenerationMessages(options, visualSummary ?? readOutput, excluded);
        PromptDraft? composedDraft = null;
        var generationResult = await RunWithRetryAsync(generationSpec, options.ModelId, generationMessages,
            json =>
            {
                var error = ParseDraft(json, options.GenerationSkill, options.ModelId, excluded, out var parsed);
                if (error is null) composedDraft = parsed;
                return error;
            },
            onStatus, cancellationToken).ConfigureAwait(false);
        return generationResult.Success
            ? new PromptComposeResult(true, composedDraft)
            : new PromptComposeResult(false, Error: generationResult.Error);
    }

    /// <summary>结构化 JSON 输出：解析失败时把错误反馈给模型重试一次，仍失败则给出可读提示。</summary>
    private async Task<StructuredResult> RunWithRetryAsync(
        AgentSpec spec,
        string modelId,
        List<ChatMessage> messages,
        Func<string, string?> validator,
        Action<string>? onStatus,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await _runtime.RunAsync(spec, modelId, messages,
                onStatus: onStatus, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!result.Success)
                return StructuredResult.Fail(result.Error ?? "API 请求失败。");

            var error = validator(result.Text);
            if (error is null) return StructuredResult.Ok(result.Text);
            if (attempt == 1) return StructuredResult.Fail($"模型输出不符合结构化契约：{error}");

            onStatus?.Invoke("结构化结果校验未通过，正在重试一次…");
            var feedback = result.Text.Length > MaxRetryFeedChars ? result.Text[..MaxRetryFeedChars] : result.Text;
            messages.Add(new ChatMessage(ChatRole.User,
                $"上一次输出不符合 JSON 契约（{error}）。请严格按要求的纯 JSON 结构重新输出，不要包含解释或代码块。\n上次输出：\n{feedback}"));
        }
        return StructuredResult.Fail("模型未能返回有效的结构化结果。");
    }

    private static AgentSpec BuildSpec(string metaPrompt, PromptSkill skill)
    {
        // 渐进披露：技能目录里的知识文件只通过只读工具按需读取；不挂框架内置联网工具。
        var resources = SkillResourceTools.Create(skill.ResourceDirectory);
        var addendum = skill.SystemPromptAddendum;
        if (resources is not null)
        {
            addendum = string.IsNullOrWhiteSpace(addendum)
                ? resources.SystemPromptSection
                : addendum + "\n\n" + resources.SystemPromptSection;
        }

        return new AgentSpec
        {
            Id = $"prompt-composer-{skill.Kind.ToString().ToLowerInvariant()}-{skill.Id}",
            Name = skill.Name,
            SystemPrompt = metaPrompt,
            Skills =
            [
                new AgentSkill
                {
                    Id = skill.Id,
                    Name = skill.Name,
                    Description = skill.Description,
                    SystemPromptAddendum = addendum,
                },
            ],
            Tools = resources?.Functions ?? [],
            Policy = new AgentExecutionPolicy
            {
                Temperature = 0.7,
                EnableTools = resources is not null,
                IncludeBuiltInTools = false,
                MaxToolRounds = 8,
                // 部分兼容网关在 response_format=json_object 与工具同时存在时不会返回原生 tool_calls，
                // 有工具时关闭 JSON 模式，仍靠提示词要求纯 JSON + 解析器容错。
                JsonResponse = resources is null,
            },
        };
    }

    private static List<ChatMessage> BuildReadMessages(PromptComposeOptions options)
    {
        var sb = new StringBuilder();
        sb.AppendLine("请分析下面这张图片，按 JSON 契约输出视觉要素。");
        if (!string.IsNullOrWhiteSpace(options.SupplementText))
        {
            sb.AppendLine("用户补充文字（仅作约束与意图，不是画面事实）：");
            sb.AppendLine(options.SupplementText);
        }
        sb.AppendLine("输出 groups 与 elements 及全局 annotation。");
        return
        [
            new ChatMessage(ChatRole.User,
            [
                new TextContent(sb.ToString()),
                new DataContent(options.ImageDataUrl!, "image/jpeg"),
            ]),
        ];
    }

    private static List<ChatMessage> BuildGenerationMessages(
        PromptComposeOptions options, string? visualSummary, IReadOnlySet<string> excluded)
    {
        var sb = new StringBuilder();
        sb.AppendLine("请按所选生图 Skill 的分组定义与输出形态，把以下碎片化输入合成为中英文成对内容（按技能要求输出 tag/短语，或自然语言句子/整段描述）。");
        if (options.GenerationSkill.Groups.Count > 0)
        {
            sb.AppendLine("分组定义（groups[].id 必须使用下列 id）：");
            foreach (var g in options.GenerationSkill.Groups)
                sb.AppendLine($"- {g.Id}（{g.LabelZh} / {g.LabelEn}）");
        }
        else
        {
            sb.AppendLine("该技能未预定义分组：请按内容自行划分 2~6 个分组，每组提供 id（小写英文，如 subject、character、style、quality、negative、natural_language）、labelZh、labelEn；负面词固定放在 id 为 negative 的分组；自然语言句/段单独成组，并按技能要求排放在合适位置（如 Anima 的 NL 补充放最后）。");
        }
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(visualSummary))
        {
            sb.AppendLine("读图阶段视觉要素（来源为 image 或 inferred）：");
            sb.AppendLine(visualSummary);
            sb.AppendLine();
        }
        if (!string.IsNullOrWhiteSpace(options.SupplementText))
        {
            sb.AppendLine("用户补充文字（约束与意图）：");
            sb.AppendLine(options.SupplementText);
            sb.AppendLine();
        }
        if (!string.IsNullOrWhiteSpace(options.InputText))
        {
            sb.AppendLine("用户碎片化输入（口语化、不成体系，请自行归并）：");
            sb.AppendLine(options.InputText);
            sb.AppendLine();
        }
        if (excluded.Count > 0)
        {
            sb.AppendLine("用户已删除的词条 Id（不要再生成语义等价或高度重复的关键词）：");
            sb.AppendLine(string.Join(", ", excluded));
            sb.AppendLine();
        }
        sb.AppendLine("只输出纯 JSON。");
        return [new ChatMessage(ChatRole.User, sb.ToString())];
    }

    internal static string? ParseReadElements(string json, out string? visualSummary, out string? rawElements)
    {
        visualSummary = null;
        rawElements = null;
        if (!TryParseRoot(json, out var root, out var error)) return error;

        rawElements = ReadString(root, "elements");
        if (root.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var g in groups.EnumerateArray())
            {
                if (g.ValueKind != JsonValueKind.Object) continue;
                var gid = ReadString(g, "id") ?? "visual";
                var pairs = g.TryGetProperty("pairs", out var p) && p.ValueKind == JsonValueKind.Array ? p : default;
                foreach (var pair in pairs.EnumerateArray())
                {
                    if (pair.ValueKind != JsonValueKind.Object) continue;
                    var en = ReadString(pair, "en");
                    var zh = ReadString(pair, "zh");
                    if (string.IsNullOrWhiteSpace(en) || string.IsNullOrWhiteSpace(zh)) continue;
                    var source = ReadString(pair, "source") ?? "inferred";
                    sb.AppendLine($"- [{gid}/{source}] {zh} ({en})");
                }
            }
            if (sb.Length > 0) visualSummary = sb.ToString().Trim();
        }
        visualSummary ??= rawElements;
        return string.IsNullOrWhiteSpace(visualSummary) ? "缺少 elements 或 groups 视觉要素" : null;
    }

    internal static string? ParseDraft(
        string json, PromptSkill skill, string modelId, IReadOnlySet<string> excluded, out PromptDraft? draft)
    {
        draft = null;
        if (!TryParseRoot(json, out var root, out var error)) return error;
        if (!root.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
            return "缺少 groups 数组";

        var allowed = skill.Groups.ToDictionary(g => g.Id, StringComparer.OrdinalIgnoreCase);
        var allowDynamicGroups = allowed.Count == 0;
        var groupsById = new Dictionary<string, (PromptGroupSpec Spec, List<PromptPair> Pairs)>(StringComparer.OrdinalIgnoreCase);
        var groupOrder = new List<string>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var total = 0;
        var autoId = 0;

        foreach (var g in groups.EnumerateArray())
        {
            if (g.ValueKind != JsonValueKind.Object) continue;
            var rawGid = ReadString(g, "id")?.Trim() ?? string.Empty;
            PromptGroupSpec spec;
            if (allowDynamicGroups)
            {
                var gid = NormalizeDynamicGroupId(rawGid);
                if (!groupsById.ContainsKey(gid) && groupOrder.Count >= MaxDynamicGroups) continue;
                var zh = CleanGroupLabel(ReadString(g, "labelZh"), gid);
                var en = CleanGroupLabel(ReadString(g, "labelEn"), gid);
                spec = new PromptGroupSpec(gid, zh, en);
            }
            else
            {
                if (!allowed.TryGetValue(rawGid, out spec!)) continue; // 忽略技能未定义的分组
            }

            if (!groupsById.TryGetValue(spec.Id, out var bucket))
            {
                bucket = (spec, new List<PromptPair>());
                groupsById[spec.Id] = bucket;
                groupOrder.Add(spec.Id);
            }
            var pairs = bucket.Pairs;
            if (g.TryGetProperty("pairs", out var pairArray) && pairArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in pairArray.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var id = ReadString(item, "id")?.Trim();
                    if (string.IsNullOrEmpty(id) || ids.Contains(id))
                    {
                        do { id = $"p-{++autoId:00}"; } while (ids.Contains(id) || excluded.Contains(id));
                    }
                    var en = Truncate(ReadString(item, "en") ?? string.Empty, MaxPairChars);
                    var zh = Truncate(ReadString(item, "zh") ?? string.Empty, MaxPairChars);
                    if (string.IsNullOrWhiteSpace(en) || string.IsNullOrWhiteSpace(zh)) continue;
                    if (excluded.Contains(id) || !ids.Add(id)) continue;
                    if (pairs.Count >= MaxPairsPerGroup || total >= MaxTotalPairs) break;
                    pairs.Add(new PromptPair(id, en, zh, ParseSource(ReadString(item, "source"))));
                    total++;
                }
            }
        }

        var resultGroups = new List<PromptGroup>();
        foreach (var gid in groupOrder)
        {
            var (spec, pairs) = groupsById[gid];
            if (pairs.Count > 0) resultGroups.Add(new PromptGroup(spec.Id, spec.LabelZh, spec.LabelEn, pairs));
        }
        if (resultGroups.Count == 0) return "groups 中没有可用的中英文成对内容";

        var annotation = Truncate(ReadString(root, "annotation") ?? string.Empty, MaxAnnotationChars);
        draft = new PromptDraft(skill.Id, null, resultGroups, annotation, modelId);
        return null;
    }

    private static bool TryParseRoot(string json, out JsonElement root, out string? error)
    {
        root = default;
        error = null;
        var text = json.Trim();
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            error = "未找到 JSON 对象";
            return false;
        }
        if (start > 0 || end < text.Length - 1) text = text[start..(end + 1)];
        try
        {
            using var doc = JsonDocument.Parse(text);
            root = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static PromptPairSource ParseSource(string? value) => value?.ToLowerInvariant() switch
    {
        "image" => PromptPairSource.Image,
        "text" => PromptPairSource.Text,
        _ => PromptPairSource.Inferred,
    };

    /// <summary>技能未预定义分组时，把模型自拟的分组 id 归一化为稳定的小写标识。</summary>
    private static string NormalizeDynamicGroupId(string raw)
    {
        var value = raw.Trim().ToLowerInvariant();
        if (value.Contains("neg") || value.Contains("负面") || value.Contains("负向")) return "negative";
        var sb = new StringBuilder();
        foreach (var c in value)
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_') sb.Append(c);
        }
        var id = sb.ToString();
        if (id.Length == 0) id = "prompt";
        if (id.Length > MaxGroupIdChars) id = id[..MaxGroupIdChars];
        return id;
    }

    private static string CleanGroupLabel(string? label, string fallback)
    {
        var text = label?.Trim();
        if (string.IsNullOrEmpty(text)) return fallback;
        return text.Length > 32 ? text[..32] : text;
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private sealed record StructuredResult(bool Success, string Text, string? Error)
    {
        public static StructuredResult Ok(string text) => new(true, text, null);
        public static StructuredResult Fail(string error) => new(false, string.Empty, error);
    }
}
