using AiPromptComposer.Contracts;
using AiPromptComposer.Skills;

namespace AiPromptComposer.Test;

public class SkillCatalogTests
{
    [Fact]
    public void LoadBuiltIn_HasGenerationAndReadSkills()
    {
        var skills = SkillCatalog.LoadBuiltIn();
        Assert.Contains(skills, s => s.Kind == PromptSkillKind.Generation && s.Groups.Count > 0);
        Assert.Contains(skills, s => s.Kind == PromptSkillKind.Read &&
            s.RequiredCapabilities.Contains("vision", StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void Load_ExternalManifest_OverridesBuiltInAndAddsCustom()
    {
        var dir = Path.Combine(Path.GetTempPath(), "prompt-skills-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "manifest.json"), """
            {
              "schemaVersion": 1,
              "skills": [
                {
                  "id": "sdxl-photoreal", "name": "自定义写实", "kind": "generation",
                  "groups": [{"id":"subject","labelZh":"主体","labelEn":"Subject"}],
                  "systemPromptAddendum": "自定义提示词"
                },
                {
                  "id": "my-anime", "name": "我的画风", "kind": "generation",
                  "groups": [{"id":"style","labelZh":"风格","labelEn":"Style"}]
                }
              ]
            }
            """);
            var result = SkillCatalog.Load(dir);
            Assert.Null(result.Warning);
            Assert.Single(result.Skills, s => s.Id == "sdxl-photoreal" && s.Name == "自定义写实");
            Assert.Single(result.Skills, s => s.Id == "my-anime");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("{\"id\":\"bad\",\"kind\":\"bash\"}", "kind 非法")]
    [InlineData("{\"id\":\"bad\",\"kind\":\"generation\",\"tools\":[\"exec\"]}", "不允许声明工具")]
    [InlineData("{\"id\":\"../escape\",\"kind\":\"generation\"}", "id 非法")]
    public void Load_InvalidExternalSkill_FallsBackToBuiltInWithWarning(string content, string expectedReason)
    {
        var dir = Path.Combine(Path.GetTempPath(), "prompt-skills-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "bad.json"), content);
            var result = SkillCatalog.Load(dir);
            Assert.NotNull(result.Warning);
            Assert.Contains(expectedReason, result.Warning);
            Assert.Equal(SkillCatalog.LoadBuiltIn().Count, result.Skills.Count);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
