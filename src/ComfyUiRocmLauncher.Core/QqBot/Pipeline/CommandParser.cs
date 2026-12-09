using System.Text.RegularExpressions;
using QqComfyBot.Config;

namespace QqComfyBot.Pipeline;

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
    [GeneratedRegex(@"^\s*(<@!?[a-zA-Z0-9_-]+>|@\S+)\s*", RegexOptions.Compiled)]
    private static partial Regex MentionPrefix();

    public static ParsedCommand Parse(string rawContent, WorkflowRegistry registry, string prefix = "")
    {
        if (string.IsNullOrWhiteSpace(rawContent))
            return prefix.Length == 0 ? ParsedCommand.Help() : ParsedCommand.Ignore();

        // 有些客户端会把 @ 的 markup 一起塞进 content, 先剥掉
        var text = MentionPrefix().Replace(rawContent, "").Trim();

        if (text.Length == 0)
            return prefix.Length == 0 ? ParsedCommand.Help() : ParsedCommand.Ignore();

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
                return ParsedCommand.Fail($"请在指令后输入提示词。用法：{prefix}{head} <提示词>");

            return new ParsedCommand { IsHelp = false, Workflow = workflow, Prompt = rest };
        }

        return ParsedCommand.Fail($"没有这条指令，请发 {prefix}help 查看已启用指令。");
    }

    public static string BuildHelpText(WorkflowRegistry registry, string prefix = "")
    {
        var lines = new List<string> { "可用指令：" };
        foreach (var w in registry.Enabled.Take(20))
            lines.Add($"  {prefix}{w.Command} 提示词 → {w.DisplayName}（约 {w.EstimatedSeconds}s/张）");

        lines.Add("");
        lines.Add("群聊请先 @机器人，私聊直接发指令。每次返回一张图。");
        return string.Join('\n', lines);
    }
}
