using AiDiagnostics;
using AiPromptComposer.Contracts;
using AiPromptComposer.Pipeline;
using AiPromptComposer.Skills;
using Microsoft.Extensions.AI;

namespace AiPromptComposer;

/// <summary>
/// AI 提示词编写功能模块门面：技能清单加载、文字/图像反推合成与结果导出。
/// 不感知 UI，宿主通过 Core 门面调用。
/// </summary>
public sealed class PromptComposerService : IDisposable
{
    private readonly Func<AiApiOptions> _optionsFactory;
    private readonly Func<string?> _skillDirectoryProvider;
    private readonly PromptComposerPipeline _pipeline;
    private SkillCatalogResult _catalog;

    public PromptComposerService(
        Func<AiApiOptions>? optionsFactory = null,
        Func<string?>? skillDirectoryProvider = null,
        Func<AiApiOptions, IChatClient>? chatClientFactory = null,
        HttpMessageHandler? transportHandler = null)
    {
        _optionsFactory = optionsFactory ?? (() => new AiApiOptions());
        _skillDirectoryProvider = skillDirectoryProvider ?? (() => null);
        _pipeline = new PromptComposerPipeline(_optionsFactory, chatClientFactory, transportHandler);
        _catalog = SkillCatalog.Load(_skillDirectoryProvider());
    }

    public bool IsConfigured() => _optionsFactory().IsConfigured;

    public IReadOnlyList<PromptSkill> Skills => _catalog.Skills;

    public string? CatalogWarning => _catalog.Warning;

    public IReadOnlyList<PromptSkill> GenerationSkills => Skills
        .Where(s => s.Kind == PromptSkillKind.Generation && s.Enabled).ToList();

    public IReadOnlyList<PromptSkill> ReadSkills => Skills
        .Where(s => s.Kind == PromptSkillKind.Read && s.Enabled).ToList();

    public SkillCatalogResult ReloadSkills()
    {
        _catalog = SkillCatalog.Load(_skillDirectoryProvider());
        return _catalog;
    }

    public Task<PromptComposeResult> ComposeAsync(
        PromptComposeOptions options,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default) =>
        _pipeline.ComposeAsync(options, onStatus, cancellationToken);

    public void Dispose()
    {
    }
}
