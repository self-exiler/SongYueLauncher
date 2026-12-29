using AiLogDiagnostics;

namespace AiLogDiagnostics.Test;

public class DiagnosisPromptsTests
{
    [Fact]
    public void SystemPrompt_IsLoadedFromIndependentJsonFile()
    {
        Assert.True(File.Exists(DiagnosisPrompts.PromptFilePath));
        Assert.Equal("diagnosis-system-prompts.json", Path.GetFileName(DiagnosisPrompts.PromptFilePath));

        Assert.Contains("只读故障排查助手", DiagnosisPrompts.SystemPrompt);
        Assert.Contains("禁止浏览仓库目录树", DiagnosisPrompts.SystemPrompt);
        Assert.Equal(DiagnosisPrompts.SystemPrompt, DiagnosisProfile.Agent.SystemPrompt);
    }

    [Fact]
    public void LoadFromFile_ThrowsClearError_WhenRequiredFieldMissing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"diagnosis-prompts-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """{"other":["内容"]}""");
            var ex = Assert.Throws<InvalidOperationException>(() => DiagnosisPrompts.LoadFromFile(path));
            Assert.Contains("diagnosisSystemPrompt", ex.Message);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LoadFromFile_ThrowsClearError_WhenFileMissing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"missing-diagnosis-system-prompts-{Guid.NewGuid():N}.json");
        var ex = Assert.Throws<FileNotFoundException>(() => DiagnosisPrompts.LoadFromFile(path));
        Assert.Contains("diagnosis-system-prompts", ex.Message);
    }
}