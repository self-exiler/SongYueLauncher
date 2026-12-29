using AiDiagnostics;
using AiPromptComposer;
using AiPromptComposer.Contracts;
using Microsoft.Extensions.AI;

namespace ComfyUiRocmLauncher.Core.Ai;

/// <summary>
/// 提示词编写的 Core 门面：界面层只依赖本类与 Core DTO，不接触 AiPromptComposer / MAF 类型。
/// </summary>
public sealed class PromptComposerFacade : IDisposable
{
    private readonly PromptComposerService _service;

    public PromptComposerFacade(
        Func<AiApiOptions>? optionsFactory = null,
        Func<string?>? skillDirectoryProvider = null,
        Func<AiApiOptions, IChatClient>? chatClientFactory = null,
        HttpMessageHandler? transportHandler = null)
    {
        _service = new PromptComposerService(optionsFactory, skillDirectoryProvider, chatClientFactory, transportHandler);
    }

    public bool IsConfigured() => _service.IsConfigured();

    public SkillLoadResultView ReloadSkills()
    {
        var result = _service.ReloadSkills();
        return new SkillLoadResultView(result.Skills.Select(MapSkill).ToList(), result.Warning);
    }

    public IReadOnlyList<PromptSkillView> GenerationSkills => _service.GenerationSkills.Select(MapSkill).ToList();
    public IReadOnlyList<PromptSkillView> ReadSkills => _service.ReadSkills.Select(MapSkill).ToList();
    public string? CatalogWarning => _service.CatalogWarning;

    public async Task<PromptComposeResultView> ComposeAsync(
        PromptComposeRequest request,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default)
    {
        var options = new PromptComposeOptions
        {
            GenerationSkill = ResolveSkill(request.GenerationSkill),
            ReadSkill = request.ReadSkill is null ? null : ResolveSkill(request.ReadSkill),
            InputText = request.InputText,
            ModelId = request.ModelId,
            ImageDataUrl = request.ImageDataUrl,
            SupplementText = request.SupplementText,
            ExcludedPairIds = request.ExcludedPairIds,
        };
        var result = await _service.ComposeAsync(options, onStatus, cancellationToken).ConfigureAwait(false);
        return result.Success && result.Draft is not null
            ? new PromptComposeResultView(true, MapDraft(result.Draft))
            : new PromptComposeResultView(false, Error: result.Error);
    }

    public void Dispose() => _service.Dispose();

    private static PromptSkillView MapSkill(PromptSkill s) => new(
        s.Id, s.Name, s.Description,
        s.Kind == PromptSkillKind.Read ? PromptSkillKindView.Read : PromptSkillKindView.Generation,
        s.Enabled, s.RequiredCapabilities,
        s.Groups.Select(g => new PromptGroupSpecView(g.Id, g.LabelZh, g.LabelEn)).ToList(),
        s.SystemPromptAddendum,
        s.ResourceDirectory);

    /// <summary>优先从最新技能目录解析完整技能（含分组定义与技能提示词），找不到时回退 DTO 自带字段。</summary>
    private PromptSkill ResolveSkill(PromptSkillView view)
    {
        var expected = view.Kind == PromptSkillKindView.Read ? PromptSkillKind.Read : PromptSkillKind.Generation;
        return _service.Skills.FirstOrDefault(s =>
                s.Id.Equals(view.Id, StringComparison.OrdinalIgnoreCase) && s.Kind == expected)
            ?? ToDomain(view);
    }

    private static PromptSkill ToDomain(PromptSkillView s) => new()
    {
        Id = s.Id,
        Name = s.Name,
        Description = s.Description,
        Kind = s.Kind == PromptSkillKindView.Read ? PromptSkillKind.Read : PromptSkillKind.Generation,
        Enabled = s.Enabled,
        RequiredCapabilities = s.RequiredCapabilities,
        Groups = s.Groups?.Select(g => new PromptGroupSpec(g.Id, g.LabelZh, g.LabelEn)).ToList() ?? [],
        SystemPromptAddendum = s.SystemPromptAddendum,
        ResourceDirectory = s.ResourceDirectory,
    };

    private static PromptDraftView MapDraft(PromptDraft d) => new(
        d.GenerationSkillId,
        d.ReadSkillId,
        d.Groups.Select(g => new PromptGroupView(
            g.Id, g.LabelZh, g.LabelEn,
            g.Pairs.Select(p => new PromptPairView(p.Id, p.En, p.Zh, MapSource(p.Source))).ToList())).ToList(),
        d.Annotation,
        d.ModelId);

    private static PromptPairSourceView MapSource(PromptPairSource s) => s switch
    {
        PromptPairSource.Image => PromptPairSourceView.Image,
        PromptPairSource.Text => PromptPairSourceView.Text,
        _ => PromptPairSourceView.Inferred,
    };
}
