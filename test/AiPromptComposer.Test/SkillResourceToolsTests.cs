using System.Runtime.CompilerServices;
using AiDiagnostics;
using AiPromptComposer.Contracts;
using AiPromptComposer.Pipeline;
using AiPromptComposer.Skills;
using Microsoft.Extensions.AI;

namespace AiPromptComposer.Test;

public class SkillResourceToolsTests
{
    private static string AsText(object? value) => value switch
    {
        string s => s,
        System.Text.Json.JsonElement e when e.ValueKind == System.Text.Json.JsonValueKind.String => e.GetString() ?? string.Empty,
        _ => value?.ToString() ?? string.Empty,
    };

    private static string CreateSkillDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "skill-res-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "assets"));
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), "---\nname: demo\n---\n正文");
        File.WriteAllText(Path.Combine(dir, "assets", "模板.txt"),
            string.Join("\n", Enumerable.Range(1, 20).Select(i => $"第{i}行 模板内容")) + "\n");
        File.WriteAllText(Path.Combine(dir, "notes.md"), "# 备注\n简短说明");
        File.WriteAllText(Path.Combine(dir, "compile_prompt.py"), "print('should not be readable')");
        File.WriteAllBytes(Path.Combine(dir, "logo.png"), [0x89, 0x50, 0x4E, 0x47]);
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        File.WriteAllText(Path.Combine(dir, ".git", "config"), "secret");
        return dir;
    }

    [Fact]
    public async Task Create_ManifestAndList_IncludeTextKnowledgeOnly()
    {
        var dir = CreateSkillDir();
        try
        {
            var set = SkillResourceTools.Create(dir);
            Assert.NotNull(set);
            Assert.Equal(2, set!.Functions.Count);
            Assert.Contains("assets/模板.txt", set.SystemPromptSection);
            Assert.Contains("notes.md", set.SystemPromptSection);
            Assert.DoesNotContain("compile_prompt.py", set.SystemPromptSection);
            Assert.DoesNotContain("logo.png", set.SystemPromptSection);
            Assert.DoesNotContain(".git", set.SystemPromptSection);

            var listTool = set.Functions.Single(f => f.Name == SkillResourceTools.ListToolName);
            var listed = AsText(await listTool.InvokeAsync(new AIFunctionArguments()));
            Assert.Contains("assets/模板.txt", listed);
            Assert.Contains("notes.md", listed);
            Assert.DoesNotContain("compile_prompt.py", listed);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ReadFile_ReturnsLineWindowAndContinuationOffset()
    {
        var dir = CreateSkillDir();
        try
        {
            var readTool = SkillResourceTools.Create(dir)!.Functions.Single(f => f.Name == SkillResourceTools.ReadToolName);
            var text = AsText(await readTool.InvokeAsync(new AIFunctionArguments
            {
                ["path"] = "assets/模板.txt",
                ["offset"] = 5,
                ["limit"] = 3,
            }));

            Assert.Contains("第5行 模板内容", text);
            Assert.Contains("第7行 模板内容", text);
            Assert.DoesNotContain("第8行 模板内容", text);
            Assert.Contains("offset=8", text);
            Assert.Contains("共 21 行", text);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ReadFile_RejectsTraversalScriptsBinaryAndMissing()
    {
        var dir = CreateSkillDir();
        try
        {
            var readTool = SkillResourceTools.Create(dir)!.Functions.Single(f => f.Name == SkillResourceTools.ReadToolName);
            async Task<string> Read(string path) => AsText(await readTool.InvokeAsync(
                new AIFunctionArguments { ["path"] = path }));

            Assert.Contains("不允许包含", await Read("../outside.txt"));
            Assert.Contains("不允许包含", await Read("assets/../../outside.txt"));
            Assert.Contains("相对路径", await Read("/etc/passwd"));
            Assert.Contains("脚本与二进制", await Read("compile_prompt.py"));
            Assert.Contains("不在可读范围", await Read("compile_prompt.py"));
            Assert.Contains("未找到", await Read("logo.png"));
            Assert.Contains("未找到", await Read("nope.txt"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class StubChatClient : IChatClient
    {
        public List<ChatOptions?> Options { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Options.Add(options);
            return Task.FromResult(new ChatResponse([new ChatMessage(ChatRole.Assistant,
                """{"groups":[{"id":"subject","labelZh":"主体","labelEn":"Subject","pairs":[{"id":"p-01","en":"a cat","zh":"一只猫","source":"text"}]}],"annotation":"ok"}""")]));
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

    [Fact]
    public async Task Pipeline_WithSkillResources_AttachesOnlyReadOnlySkillTools()
    {
        var dir = CreateSkillDir();
        try
        {
            var client = new StubChatClient();
            var pipeline = new PromptComposerPipeline(
                () => new AiApiOptions { BaseUrl = "https://api.example.com/v1", ApiKey = "k", EnableTools = false },
                _ => client);
            var skill = new PromptSkill
            {
                Id = "demo",
                Name = "演示技能",
                SystemPromptAddendum = "按技能规则创作。",
                ResourceDirectory = dir,
            };

            var result = await pipeline.ComposeAsync(new PromptComposeOptions
            {
                GenerationSkill = skill,
                InputText = "一只猫",
                ModelId = "m",
            });

            Assert.True(result.Success, result.Error);
            var options = Assert.Single(client.Options);
            Assert.NotNull(options!.Tools);
            var names = options.Tools!.Select(t => t.Name).OrderBy(n => n).ToArray();
            Assert.Equal([SkillResourceTools.ListToolName, SkillResourceTools.ReadToolName], names);
            Assert.Contains("assets/模板.txt", options.Instructions ?? string.Empty);
            Assert.Contains("先调用只读工具读取所需章节", options.Instructions);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}