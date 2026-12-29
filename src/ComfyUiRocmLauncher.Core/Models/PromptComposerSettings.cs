namespace ComfyUiRocmLauncher.Core.Models;

/// <summary>提示词模块配置：外部 skill 清单目录等。</summary>
public sealed class PromptComposerSettings
{
    /// <summary>外部 skill 根目录（含 generate / image_reverse 两个子文件夹）；为空时无可用技能。</summary>
    public string SkillDirectory { get; set; } = string.Empty;
}
