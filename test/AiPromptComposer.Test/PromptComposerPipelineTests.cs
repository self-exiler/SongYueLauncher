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

    private static PromptSkill GenSkill => new()
    {
        Id = "test-gen",
        Name = "测试生图",
        Groups =
        [
            new PromptGroupSpec("subject", "主体", "Subject"),
            new PromptGroupSpec("negative", "负面词", "Negative"),
        ],
        SystemPromptAddendum = "测试技能提示词",
    };

    private static PromptSkill ReadSkill => new()
    {
        Id = "test-read",
        Name = "测试读图",
        Kind = PromptSkillKind.Read,
        RequiredCapabilities = ["vision"],
        SystemPromptAddendum = "测试读图提示词",
    };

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
    public async Task ComposeAsync_SkillWithoutDeclaredGroups_AcceptsModelDefinedGroups()
    {
        var client = new ScriptedChatClient((_, _) => """
        {
          "groups": [
            {"id":"Character","labelZh":"角色","labelEn":"Character","pairs":[
              {"id":"p-01","en":"1girl","zh":"一个女孩","source":"text"}]},
            {"id":"负面词","labelZh":"负面词","labelEn":"Negative","pairs":[
              {"id":"p-02","en":"lowres","zh":"低分辨率","source":"inferred"}]}
          ],
          "annotation": "按技能自定义分组。"
        }
        """);
        var pipeline = CreatePipeline(client);
        var skill = new PromptSkill
        {
            Id = "sd-prompt",
            Name = "sd-prompt",
            SystemPromptAddendum = "技能正文",
            Groups = [],
        };
        var result = await pipeline.ComposeAsync(new PromptComposeOptions
        {
            GenerationSkill = skill,
            InputText = "一个女孩",
            ModelId = "gpt-4o-mini",
        });

        Assert.True(result.Success, result.Error);
        Assert.Equal(2, result.Draft!.Groups.Count);
        Assert.Equal("character", result.Draft.Groups[0].Id);
        Assert.Equal("角色", result.Draft.Groups[0].LabelZh);
        Assert.Equal("negative", result.Draft.Groups[1].Id);
        Assert.Equal("negative", result.Draft.Groups[1].Id.ToLowerInvariant());
        Assert.Contains("未预定义分组", client.Calls[0][0].Text);
        Assert.Contains("技能正文", client.Options[0]?.Instructions ?? string.Empty);
    }

    [Fact]
    public async Task ComposeAsync_AllowsLongNaturalLanguageSentenceEntryAfterTags()
    {
        var sentence = "one playfully lifting the other's skirt with a mischievous smirk while the other looks shy and embarrassed, "
            + "their long hair flowing across the shrine steps as cherry petals drift between them, with soft morning mist behind the torii gate "
            + "and a distant crowd watching from the stone path below";
        var client = new ScriptedChatClient((_, _) => $$"""
        {
          "groups": [
            {"id":"tags","labelZh":"标签","labelEn":"Tags","pairs":[
              {"id":"p-01","en":"2girls","zh":"两个女孩","source":"text"},
              {"id":"p-02","en":"shrine","zh":"神社","source":"text"}]},
            {"id":"natural_language","labelZh":"自然语言补充","labelEn":"Natural Language","pairs":[
              {"id":"p-03","en":"{{sentence}}","zh":"其中一人带着顽皮笑意掀起另一人的裙摆，另一人害羞窘迫；长发垂过神社石阶，樱花瓣在两人之间飘落，鸟居后是清晨薄雾，远处石径上有人群旁观","source":"inferred"}]}
          ],
          "annotation": "复杂互动使用末尾自然语言句表达。"
        }
        """);
        var pipeline = CreatePipeline(client);
        var skill = new PromptSkill
        {
            Id = "anima-prompt-mixed",
            Name = "anima-prompt-mixed",
            SystemPromptAddendum = "tag + 自然语言混合",
            Groups = [],
        };
        var result = await pipeline.ComposeAsync(new PromptComposeOptions
        {
            GenerationSkill = skill,
            InputText = "两个女孩在神社，一人掀另一人的裙摆",
            ModelId = "gpt-4o-mini",
        });

        Assert.True(result.Success, result.Error);
        Assert.Equal(2, result.Draft!.Groups.Count);
        var nl = Assert.Single(result.Draft.Groups[1].Pairs);
        Assert.Equal(sentence, nl.En);
        Assert.Contains("掀起另一人的裙摆", nl.Zh);
        var rendered = result.Draft.RenderEnglishPrompt();
        Assert.EndsWith(sentence, rendered);
        Assert.Contains("自然语言", client.Calls[0][0].Text);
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
