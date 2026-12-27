namespace ComfyUiRocmLauncher.Core.Models;

/// <summary>提示词模块配置：外部 skill 清单目录等。</summary>
public sealed class PromptComposerSettings
{
    /// <summary>外部 skill 清单目录；为空时仅使用内置保底清单。</summary>
    public string SkillDirectory { get; set; } = string.Empty;
}
