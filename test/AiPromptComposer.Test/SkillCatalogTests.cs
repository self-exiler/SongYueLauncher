using AiPromptComposer.Contracts;
using AiPromptComposer.Skills;

namespace AiPromptComposer.Test;

public class SkillCatalogTests
{
    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "prompt-skills-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "generate"));
        Directory.CreateDirectory(Path.Combine(root, "image_reverse"));
        return root;
    }

    private static void WriteSkill(string root, string lane, string folder, string content)
    {
        var dir = Path.Combine(root, lane, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), content);
    }

    [Fact]
    public void Load_UsesLaneDirectoryAsSkillKind_NotFrontMatterKind()
    {
        var root = CreateRoot();
        try
        {
            WriteSkill(root, "generate", "my-prompt-skill", """
            ---
            name: my-prompt-skill
            description: 自定义提示词技能
            version: 2.0.0
            kind: read
            ---
            # 标题
            这是生图技能正文规则。
            """);
            WriteSkill(root, "image_reverse", "look-skill", """
            ---
            name: look-skill
            description: 识图技能
            kind: generation
            ---
            只描述画面。
            """);

            var result = SkillCatalog.Load(root);

            Assert.Null(result.Warning);
            Assert.Equal(2, result.Skills.Count);
            var gen = Assert.Single(result.Skills, s => s.Id == "my-prompt-skill");
            Assert.Equal(PromptSkillKind.Generation, gen.Kind);
            Assert.Equal("自定义提示词技能", gen.Description);
            Assert.Equal("2.0.0", gen.Version);
            Assert.Contains("这是生图技能正文规则。", gen.SystemPromptAddendum);
            Assert.Contains("en/zh 成对词条", gen.SystemPromptAddendum);
            Assert.Contains("自然语言句子", gen.SystemPromptAddendum);
            Assert.Empty(gen.Groups);
            Assert.Empty(gen.RequiredCapabilities);

            var read = Assert.Single(result.Skills, s => s.Id == "look-skill");
            Assert.Equal(PromptSkillKind.Read, read.Kind);
            Assert.Contains("vision", read.RequiredCapabilities);
            Assert.Contains("只描述画面。", read.SystemPromptAddendum);
            Assert.Contains("识图", read.SystemPromptAddendum);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Load_NoBuiltInFallback_EmptyLanesReturnWarningAndEmptyList()
    {
        var root = CreateRoot();
        try
        {
            var result = SkillCatalog.Load(root);
            Assert.NotNull(result.Warning);
            Assert.Contains("generate", result.Warning);
            Assert.Contains("image_reverse", result.Warning);
            Assert.Empty(result.Skills);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Load_MissingLanes_ReturnsWarningAndNoSkills()
    {
        var root = Path.Combine(Path.GetTempPath(), "prompt-skills-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var result = SkillCatalog.Load(root);
            Assert.NotNull(result.Warning);
            Assert.Contains("缺少 generate 子文件夹", result.Warning);
            Assert.Contains("缺少 image_reverse 子文件夹", result.Warning);
            Assert.Empty(result.Skills);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Load_BlankOrMissingDirectory_ReturnsEmptyWithWarning()
    {
        var blank = SkillCatalog.Load("  ");
        Assert.NotNull(blank.Warning);
        Assert.Empty(blank.Skills);

        var missing = SkillCatalog.Load(Path.Combine(Path.GetTempPath(), "not-exist-" + Guid.NewGuid().ToString("N")));
        Assert.NotNull(missing.Warning);
        Assert.Contains("技能目录不存在", missing.Warning);
        Assert.Empty(missing.Skills);
    }

    [Fact]
    public void Load_InvalidSkillSkipped_ValidSkillsStillLoaded()
    {
        var root = CreateRoot();
        try
        {
            WriteSkill(root, "generate", "bad-skill", "---\nname: bad-skill\n---\n");
            WriteSkill(root, "generate", "good-skill", "---\nname: good-skill\n---\n合法正文。");
            WriteSkill(root, "image_reverse", "good-read", "---\nname: good-read\n---\n识图正文。");

            var result = SkillCatalog.Load(root);

            Assert.NotNull(result.Warning);
            Assert.Contains("bad-skill", result.Warning);
            Assert.Contains("正文为空", result.Warning);
            Assert.Equal(2, result.Skills.Count);
            Assert.Contains(result.Skills, s => s.Id == "good-skill" && s.Kind == PromptSkillKind.Generation);
            Assert.Contains(result.Skills, s => s.Id == "good-read" && s.Kind == PromptSkillKind.Read);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Load_JsonSkillInLane_UsesLaneKindAndGroups()
    {
        var root = CreateRoot();
        try
        {
            File.WriteAllText(Path.Combine(root, "generate", "custom.json"), """
            {
              "id": "my-anime", "name": "我的画风",
              "groups": [{"id":"style","labelZh":"风格","labelEn":"Style"}],
              "systemPromptAddendum": "自定义提示词"
            }
            """);
            WriteSkill(root, "image_reverse", "look", "---\nname: look\n---\n识图。");

            var result = SkillCatalog.Load(root);

            Assert.Null(result.Warning);
            var skill = Assert.Single(result.Skills, s => s.Id == "my-anime");
            Assert.Equal(PromptSkillKind.Generation, skill.Kind);
            Assert.Single(skill.Groups);
            Assert.Equal("style", skill.Groups[0].Id);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("{\"id\":\"bad\",\"tools\":[\"exec\"]}", "不允许声明工具")]
    [InlineData("{\"id\":\"../escape\"}", "id 非法")]
    public void Load_InvalidJsonSkill_SkippedWithWarning(string content, string expectedReason)
    {
        var root = CreateRoot();
        try
        {
            WriteSkill(root, "image_reverse", "look", "---\nname: look\n---\n识图。");
            File.WriteAllText(Path.Combine(root, "generate", "bad.json"), content);

            var result = SkillCatalog.Load(root);

            Assert.NotNull(result.Warning);
            Assert.Contains(expectedReason, result.Warning);
            Assert.Single(result.Skills);
            Assert.Equal("look", result.Skills[0].Id);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}