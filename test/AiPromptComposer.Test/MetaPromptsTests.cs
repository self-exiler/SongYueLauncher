using AiPromptComposer.Prompts;

namespace AiPromptComposer.Test;

public class MetaPromptsTests
{
    [Fact]
    public void SystemPrompts_AreLoadedFromIndependentJsonFile()
    {
        Assert.True(File.Exists(MetaPrompts.PromptFilePath));
        Assert.Equal("prompt-composer-system-prompts.json", Path.GetFileName(MetaPrompts.PromptFilePath));

        var contract = MetaPrompts.JsonContract;
        var generation = MetaPrompts.GenerationSystemPrompt;
        var read = MetaPrompts.ReadSystemPrompt;

        Assert.Contains("输出必须是纯 JSON 对象", contract);
        Assert.Contains("自然语言", contract);
        Assert.Contains("提示词结构化合成器", generation);
        Assert.Contains("自然语言", generation);
        Assert.DoesNotContain("避免长句和解释性文字", generation);
        Assert.Contains("图像反推助手", read);
        Assert.EndsWith(contract, generation);
        Assert.EndsWith(contract, read);
    }

    [Fact]
    public void LoadFromFile_ThrowsClearError_WhenRequiredFieldMissing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"system-prompts-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """{"jsonContract":["契约"],"generationSystemPrompt":["生图"]}""");
            var ex = Assert.Throws<InvalidOperationException>(() => MetaPrompts.LoadFromFile(path));
            Assert.Contains("readSystemPrompt", ex.Message);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LoadFromFile_ThrowsClearError_WhenFileMissing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"missing-prompt-composer-system-prompts-{Guid.NewGuid():N}.json");
        var ex = Assert.Throws<FileNotFoundException>(() => MetaPrompts.LoadFromFile(path));
        Assert.Contains("prompt-composer-system-prompts", ex.Message);
    }
}
