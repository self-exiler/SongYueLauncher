namespace AiPromptComposer.Contracts;

/// <summary>技能职责：生图（输出词表）或读图（视觉反推）。</summary>
public enum PromptSkillKind
{
    Generation,
    Read,
}

/// <summary>词条来源，供界面标注「推断」项。</summary>
public enum PromptPairSource
{
    Image,
    Text,
    Inferred,
}

/// <summary>技能清单里的分组定义（生图 skill 决定最终输出分组结构）。</summary>
public sealed record PromptGroupSpec(string Id, string LabelZh, string LabelEn);

/// <summary>声明式技能描述：只含文本与分组定义，不执行任何代码。</summary>
public sealed record PromptSkill
{
    public required string Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public PromptSkillKind Kind { get; init; } = PromptSkillKind.Generation;
    public string SystemPromptAddendum { get; init; } = string.Empty;
    public IReadOnlyList<PromptGroupSpec> Groups { get; init; } = [];
    public IReadOnlyList<string> RequiredCapabilities { get; init; } = [];
    public bool Enabled { get; init; } = true;
    public string Version { get; init; } = "1.0";
    /// <summary>SKILL.md 所在技能文件夹的绝对路径；用于只读渐进披露该文件夹内的知识文件。JSON 单技能为 null。</summary>
    public string? ResourceDirectory { get; init; }
}

/// <summary>
/// 一条中英文成对词条：两个字段属于同一条记录并带稳定 Id，界面按 Id 同步删除。
/// </summary>
public sealed record PromptPair(string Id, string En, string Zh, PromptPairSource Source = PromptPairSource.Inferred);

/// <summary>一个分组及其成对词条。</summary>
public sealed record PromptGroup(string Id, string LabelZh, string LabelEn, IReadOnlyList<PromptPair> Pairs);

/// <summary>一轮提示词生成的完整草稿；批注为本轮输出全局唯一字段。</summary>
public sealed record PromptDraft(
    string GenerationSkillId,
    string? ReadSkillId,
    IReadOnlyList<PromptGroup> Groups,
    string Annotation,
    string ModelId)
{
    /// <summary>按组顺序拼接已保留的英文正向词（不含批注）。</summary>
    public string RenderEnglishPrompt(bool includeNegative = false) => string.Join(", ",
        Groups
            .Where(g => includeNegative || !IsNegativeGroup(g.Id))
            .SelectMany(g => g.Pairs)
            .Select(p => p.En)
            .Where(s => !string.IsNullOrWhiteSpace(s)));

    /// <summary>按组顺序拼接已保留的中文正向词。</summary>
    public string RenderChinesePrompt(bool includeNegative = false) => string.Join("、",
        Groups
            .Where(g => includeNegative || !IsNegativeGroup(g.Id))
            .SelectMany(g => g.Pairs)
            .Select(p => p.Zh)
            .Where(s => !string.IsNullOrWhiteSpace(s)));

    /// <summary>返回移除指定词条后的新草稿（中英文同步删除）。</summary>
    public PromptDraft WithoutPairs(IEnumerable<string> pairIds)
    {
        var excluded = new HashSet<string>(pairIds, StringComparer.Ordinal);
        if (excluded.Count == 0) return this;
        return this with
        {
            Groups = Groups.Select(g => g with
            {
                Pairs = g.Pairs.Where(p => !excluded.Contains(p.Id)).ToList(),
            }).ToList(),
        };
    }

    private static bool IsNegativeGroup(string id) =>
        id.Equals("negative", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("negatives", StringComparison.OrdinalIgnoreCase);
}

/// <summary>一次提示词生成请求。</summary>
public sealed record PromptComposeOptions
{
    public required PromptSkill GenerationSkill { get; init; }
    public PromptSkill? ReadSkill { get; init; }
    public string InputText { get; init; } = string.Empty;
    public string ModelId { get; init; } = string.Empty;
    /// <summary>图像反推模式下的 data URL（data:image/jpeg;base64,...）；文字模式为空。</summary>
    public string? ImageDataUrl { get; init; }
    public string SupplementText { get; init; } = string.Empty;
    /// <summary>重新生成时排除用户已手动删除的词条 Id。</summary>
    public IReadOnlyList<string> ExcludedPairIds { get; init; } = [];
    public bool IsImageMode => !string.IsNullOrWhiteSpace(ImageDataUrl);
}

/// <summary>技能加载结果：只含外部目录技能；外部目录不可用或个别技能非法时附带可读原因。</summary>
public sealed record SkillCatalogResult(
    IReadOnlyList<PromptSkill> Skills,
    string? Warning = null);

/// <summary>一次生成结果。</summary>
public sealed record PromptComposeResult(bool Success, PromptDraft? Draft = null, string? Error = null);
