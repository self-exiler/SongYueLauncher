using System.Runtime.CompilerServices;
using AiDiagnostics;
using ComfyUiRocmLauncher.Core.Ai;
using Microsoft.Extensions.AI;

namespace ComfyUiRocmLauncher.Core.Test;

/// <summary>
/// 提示词编写 Core 门面回归：界面传入的 PromptSkillView 必须携带分组定义与技能提示词，
/// 否则合成管线拿不到 allowed groups，任何模型输出都会判为「groups 中没有可用的中英文成对词条」。
/// </summary>
public class PromptComposerFacadeTests
{
    private sealed class StubChatClient : IChatClient
    {
        private readonly string _reply;
        public List<string> Instructions { get; } = [];
        public List<string> UserTexts { get; } = [];

        public StubChatClient(string reply) => _reply = reply;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Capture(messages, options);
            return Task.FromResult(new ChatResponse([new ChatMessage(ChatRole.Assistant, _reply)]));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Capture(messages, options);
            foreach (var update in new ChatResponse([new ChatMessage(ChatRole.Assistant, _reply)]).ToChatResponseUpdates())
                yield return update;
        }

        private void Capture(IEnumerable<ChatMessage> messages, ChatOptions? options)
        {
            Instructions.Add(options?.Instructions ?? string.Empty);
            UserTexts.Add(string.Join("\n", messages.Select(m => m.Text)));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private const string DraftReply = """
    {
      "groups": [
        {"id":"subject","labelZh":"主体","labelEn":"Subject","pairs":[
          {"id":"p-01","en":"a girl in a red coat","zh":"穿红色外套的女孩","source":"text"}]},
        {"id":"negative","labelZh":"负面词","labelEn":"Negative","pairs":[
          {"id":"p-02","en":"blurry","zh":"模糊","source":"inferred"}]}
      ],
      "annotation": "完成"
    }
    """;

    [Fact]
    public async Task ComposeAsync_ViewRoundTrip_KeepsGroupsAndAddendum()
    {
        var dir = Path.Combine(Path.GetTempPath(), "prompt-facade-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "generate"));
        Directory.CreateDirectory(Path.Combine(dir, "image_reverse"));
        try
        {
            File.WriteAllText(Path.Combine(dir, "generate", "my-sdxl.json"), """
            {
              "id": "my-sdxl", "name": "自定义写实",
              "groups": [
                {"id":"subject","labelZh":"主体","labelEn":"Subject"},
                {"id":"negative","labelZh":"负面词","labelEn":"Negative"}
              ],
              "systemPromptAddendum": "自定义技能提示词主体"
            }
            """);
            Directory.CreateDirectory(Path.Combine(dir, "image_reverse", "look"));
            File.WriteAllText(Path.Combine(dir, "image_reverse", "look", "SKILL.md"), "---\nname: look\n---\n识图规则。");
            var client = new StubChatClient(DraftReply);
            var facade = new PromptComposerFacade(
                () => new AiApiOptions { BaseUrl = "https://api.example.com/v1", ApiKey = "test-key" },
                () => dir,
                _ => client);

            var loaded = facade.ReloadSkills();
            var gen = Assert.Single(loaded.Skills, s => s.Id == "my-sdxl");
            Assert.NotNull(gen.Groups);
            Assert.Equal(2, gen.Groups!.Count);

            var result = await facade.ComposeAsync(new PromptComposeRequest(
                gen, null, "红衣女孩", "demo-model", null, string.Empty, Array.Empty<string>()));

            Assert.True(result.Success, result.Error);
            Assert.NotNull(result.Draft);
            Assert.Equal("subject", result.Draft!.Groups[0].Id);
            Assert.Contains("自定义技能提示词主体", client.Instructions[0]);
            Assert.Contains("subject（主体 / Subject）", client.UserTexts[0]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}