using System.Text.RegularExpressions;
using ComfyUiRocmLauncher.Core.QqBot.Config;

namespace ComfyUiRocmLauncher.Core.QqBot.Pipeline;

public sealed record ParsedCommand
{
    public required bool IsHelp { get; init; }

    /// <summary>配了指令前缀但这条消息不符合 -> 完全不回复, 群里的闲聊不能触发报错。</summary>
    public bool Ignored { get; init; }

    public WorkflowDefinition? Workflow { get; init; }
    public string Prompt { get; init; } = "";
    public string? Error { get; init; }

    public static ParsedCommand Help() => new() { IsHelp = true };
    public static ParsedCommand Ignore() => new() { IsHelp = false, Ignored = true };
    public static ParsedCommand Fail(string error) => new() { IsHelp = false, Error = error };
}

/// <summary>
/// 指令解析: "@机器人 anima 一只猫" -> (anima, "一只猫")。
///
/// 刻意只支持「工作流名 + 提示词」这一种形态:
/// 群聊里没人愿意记 --seed 123 --size 3:2 这种东西, 参数越少越好用。
/// 尺寸/步数/负面提示全部由工作流模板自己决定。
/// </summary>
public static partial class CommandParser
{
    [GeneratedRegex(@"^\s*(<@!?\d+>|@\S+)\s*", RegexOptions.Compiled)]
    private static partial Regex MentionPrefix();

    public static ParsedCommand Parse(string rawContent, WorkflowRegistry registry, string prefix = "")
    {
        if (string.IsNullOrWhiteSpace(rawContent))
            return ParsedCommand.Help();

        // 有些客户端会把 @ 的 markup 一起塞进 content, 先剥掉
        var text = MentionPrefix().Replace(rawContent, "").Trim();

        if (text.Length == 0)
            return ParsedCommand.Help();

        // 指令前缀: 配了就只认带前缀的消息, 其余静默忽略
        if (!string.IsNullOrEmpty(prefix))
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return ParsedCommand.Ignore();
            text = text[prefix.Length..].Trim();
            if (text.Length == 0) return ParsedCommand.Help();
        }

        var space = text.IndexOfAny([' ', '\u3000', '\n', '\r', '\t']);
        var head = (space < 0 ? text : text[..space]).Trim();
        var rest = space < 0 ? "" : text[(space + 1)..].Trim();

        if (head.Equals("help", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("/help", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("帮助", StringComparison.OrdinalIgnoreCase))
            return ParsedCommand.Help();

        // 只发工作流名不带提示词 -> 明确提示, 而不是当成提示词
        if (registry.TryGet(head, out var workflow))
        {
            if (rest.Length == 0)
                return ParsedCommand.Fail($"「{head}」后面需要跟提示词。用法：@{head} <提示词>");

            return new ParsedCommand { IsHelp = false, Workflow = workflow, Prompt = rest };
        }

        var names = string.Join(" / ", registry.Enabled.Select(w => w.Command));
        return ParsedCommand.Fail(names.Length == 0
            ? $"不认识的指令「{head}」。当前没有已启用的工作流指令。"
            : $"不认识的指令「{head}」。可用：{names}，或发 help 查看说明。");
    }

    public static string BuildHelpText(WorkflowRegistry registry)
    {
        var enabled = registry.Enabled.ToList();
        var lines = new List<string> { "可用指令：" };
        foreach (var w in enabled.OrderBy(x => x.Command, StringComparer.OrdinalIgnoreCase))
            lines.Add($"  {w.Command} 提示词  ->  {w.DisplayName}（约 {w.EstimatedSeconds}s/张）");

        var exampleCommand = enabled.FirstOrDefault()?.Command ?? "<指令>";
        lines.Add("");
        lines.Add($"群里：@我 {exampleCommand} <提示词>");
        lines.Add($"私聊：直接发 {exampleCommand} <提示词>");
        lines.Add($"示例：{exampleCommand} 1girl, orange cat in astronaut suit, cyberpunk city");
        lines.Add("");
        lines.Add("提示：模型通常更吃 danbooru 英文标签；队列满或超出回复窗口时会直接告知。");
        return string.Join('\n', lines);
    }
}
