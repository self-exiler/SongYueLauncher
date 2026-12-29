namespace ComfyUiRocmLauncher.Core.Ai;

/// <summary>生图/读图 Skill 的分组定义视图（与 AiPromptComposer 的 PromptGroupSpec 一一对应）。</summary>
public sealed record PromptGroupSpecView(string Id, string LabelZh, string LabelEn);

/// <summary>提示词模块对界面暴露的 Skill 视图；随视图携带分组定义与技能提示词，确保编解码往返不丢字段。</summary>
public sealed record PromptSkillView(
    string Id,
    string Name,
    string Description,
    PromptSkillKindView Kind,
    bool Enabled,
    IReadOnlyList<string> RequiredCapabilities,
    IReadOnlyList<PromptGroupSpecView>? Groups = null,
    string SystemPromptAddendum = "",
    string? ResourceDirectory = null)
{
    public override string ToString() => Name;
}

public enum PromptSkillKindView
{
    Generation,
    Read,
}

public enum PromptPairSourceView
{
    Image,
    Text,
    Inferred,
}

/// <summary>中英文成对词条；Id 用于两区同步删除。</summary>
public sealed record PromptPairView(
    string Id,
    string En,
    string Zh,
    PromptPairSourceView Source = PromptPairSourceView.Inferred);

/// <summary>一组标签（中文区 / 英文区按组与 Id 对齐）。</summary>
public sealed record PromptGroupView(
    string Id,
    string LabelZh,
    string LabelEn,
    IReadOnlyList<PromptPairView> Pairs);

/// <summary>本轮提示词草稿；批注为全局唯一字段，不挂在任何标签或分组上。</summary>
public sealed record PromptDraftView(
    string GenerationSkillId,
    string? ReadSkillId,
    IReadOnlyList<PromptGroupView> Groups,
    string Annotation,
    string ModelId)
{
    public string RenderEnglishPrompt(bool includeNegative = false) => string.Join(", ",
        Groups.Where(g => includeNegative || !IsNegative(g.Id))
            .SelectMany(g => g.Pairs).Select(p => p.En).Where(s => !string.IsNullOrWhiteSpace(s)));

    public string RenderChinesePrompt(bool includeNegative = false) => string.Join("、",
        Groups.Where(g => includeNegative || !IsNegative(g.Id))
            .SelectMany(g => g.Pairs).Select(p => p.Zh).Where(s => !string.IsNullOrWhiteSpace(s)));

    /// <summary>移除指定词条（中英文同步删除），返回新草稿。</summary>
    public PromptDraftView WithoutPairs(IEnumerable<string> pairIds)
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

    private static bool IsNegative(string id) =>
        id.Equals("negative", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("negatives", StringComparison.OrdinalIgnoreCase);
}

/// <summary>一次提示词合成请求。</summary>
public sealed record PromptComposeRequest(
    PromptSkillView GenerationSkill,
    PromptSkillView? ReadSkill,
    string InputText,
    string ModelId,
    string? ImageDataUrl,
    string SupplementText,
    IReadOnlyList<string> ExcludedPairIds);

public sealed record PromptComposeResultView(bool Success, PromptDraftView? Draft = null, string? Error = null);

public sealed record SkillLoadResultView(IReadOnlyList<PromptSkillView> Skills, string? Warning = null);
