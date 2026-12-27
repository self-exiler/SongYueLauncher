using System.Runtime.CompilerServices;
using AiDiagnostics;
using AiPromptComposer.Contracts;
using AiPromptComposer.Pipeline;
using AiPromptComposer.Skills;
using Microsoft.Extensions.AI;

namespace AiPromptComposer.Test;

public class PromptComposerPipelineTests
{
    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly Queue<Func<IReadOnlyList<ChatMessage>, ChatOptions?, string>> _script;
        public List<IReadOnlyList<ChatMessage>> Calls { get; } = [];
        public List<ChatOptions?> Options { get; } = [];

        public ScriptedChatClient(params Func<IReadOnlyList<ChatMessage>, ChatOptions?, string>[] responses)
            => _script = new Queue<Func<IReadOnlyList<ChatMessage>, ChatOptions?, string>>(responses);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            Calls.Add(list);
            Options.Add(options);
            if (_script.Count == 0) throw new InvalidOperationException("没有更多预设响应");
            return Task.FromResult(new ChatResponse([new ChatMessage(ChatRole.Assistant, _script.Dequeue()(list, options))]));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            foreach (var update in response.ToChatResponseUpdates()) yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static readonly AiApiOptions Configured = new()
    {
        BaseUrl = "https://api.example.com/v1",
        ApiKey = "test-key",
    };

    private static PromptSkill GenSkill => SkillCatalog.LoadBuiltIn().First(s => s.Kind == PromptSkillKind.Generation);
    private static PromptSkill ReadSkill => SkillCatalog.LoadBuiltIn().First(s => s.Kind == PromptSkillKind.Read);

    private const string ValidDraft = """
    {
      "groups": [
        {"id":"subject","labelZh":"主体","labelEn":"Subject","pairs":[
          {"id":"p-01","en":"a girl in a red coat","zh":"穿红色外套的女孩","source":"text"}]},
        {"id":"negative","labelZh":"负面词","labelEn":"Negative","pairs":[
          {"id":"p-02","en":"blurry","zh":"模糊","source":"inferred"}]}
      ],
      "annotation": "本轮依据用户输入生成；材质未确认。"
    }
    """;

    private static PromptComposerPipeline CreatePipeline(ScriptedChatClient client) =>
        new(() => Configured, _ => client);

    [Fact]
    public async Task ComposeAsync_TextMode_ParsesPairsAndGlobalAnnotation()
    {
        var client = new ScriptedChatClient((_, _) => ValidDraft);
        var pipeline = CreatePipeline(client);
        var result = await pipeline.ComposeAsync(new PromptComposeOptions
        {
            GenerationSkill = GenSkill,
            InputText = "红衣女孩，别太锐利",
            ModelId = "gpt-4o-mini",
        });

        Assert.True(result.Success);
        Assert.NotNull(result.Draft);
        Assert.Equal(2, result.Draft.Groups.Count);
        Assert.Equal("本轮依据用户输入生成；材质未确认。", result.Draft.Annotation);
        Assert.Equal("a girl in a red coat", result.Draft.RenderEnglishPrompt());
        Assert.DoesNotContain("blurry", result.Draft.RenderEnglishPrompt());
        Assert.Contains("blurry", result.Draft.RenderEnglishPrompt(includeNegative: true));
        Assert.Single(client.Calls);
        Assert.Equal(0.7f, client.Options[0]?.Temperature);
    }

    [Fact]
    public async Task ComposeAsync_ImageMode_RunsReadThenGenerationWithImageContent()
    {
        var client = new ScriptedChatClient(
            (_, _) => """
            {"elements":"红衣女孩站在霓虹街角，柔和侧光","groups":[],"annotation":"画面清晰"}
            """,
            (_, _) => ValidDraft);
        var pipeline = CreatePipeline(client);
        var result = await pipeline.ComposeAsync(new PromptComposeOptions
        {
            GenerationSkill = GenSkill,
            ReadSkill = ReadSkill,
            InputText = string.Empty,
            SupplementText = "偏胶片感",
            ImageDataUrl = "data:image/jpeg;base64,/9j/4AAQSkZJRg==",
            ModelId = "gpt-4o-mini",
        });

        Assert.True(result.Success);
        Assert.Equal(2, client.Calls.Count);
        Assert.Contains(client.Calls[0][0].Contents.OfType<DataContent>(),
            c => c.Uri.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal));
        Assert.Contains("红衣女孩站在霓虹街角", client.Calls[1][0].Text);
    }

    [Fact]
    public async Task ComposeAsync_MalformedJson_RetriesOnceThenSucceeds()
    {
        var client = new ScriptedChatClient((_, _) => "不是 JSON", (_, _) => ValidDraft);
        var pipeline = CreatePipeline(client);
        var result = await pipeline.ComposeAsync(new PromptComposeOptions
        {
            GenerationSkill = GenSkill,
            InputText = "红衣女孩",
            ModelId = "gpt-4o-mini",
        });

        Assert.True(result.Success);
        Assert.Equal(2, client.Calls.Count);
        Assert.Contains("不符合 JSON 契约", string.Join("\n", client.Calls[1].Select(m => m.Text)));
    }

    [Fact]
    public void PromptDraft_WithoutPairs_RemovesChineseAndEnglishTogether()
    {
        var draft = new PromptDraft("sdxl-photoreal", null,
            [new PromptGroup("subject", "主体", "Subject", [new PromptPair("p-01", "a girl", "女孩")])],
            "全局批注", "gpt-4o-mini");
        var after = draft.WithoutPairs(new[] { "p-01" });
        Assert.Empty(after.Groups[0].Pairs);
        Assert.Equal("全局批注", after.Annotation);
    }
}
