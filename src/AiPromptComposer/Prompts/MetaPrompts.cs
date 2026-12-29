using System.Text.Json;

namespace AiPromptComposer.Prompts;

/// <summary>
/// 提示词模块元系统提示词，从独立配置文件 prompt-composer-system-prompts.json 加载（不硬编码在代码里）。
/// 输出契约是中英文成对标签与全局批注的数据基础。
/// </summary>
public static class MetaPrompts
{
    /// <summary>独立提示词配置文件名（随输出目录发布，位于程序同目录）。</summary>
    public const string FileName = "prompt-composer-system-prompts.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly Lazy<PromptSet> Loaded = new(() => LoadFromFile(ResolvePromptFilePath()));

    /// <summary>当前生效的提示词配置文件完整路径。</summary>
    public static string PromptFilePath => ResolvePromptFilePath();

    /// <summary>输出 JSON 契约说明（生图与读图阶段共用）。</summary>
    public static string JsonContract => Loaded.Value.JsonContract;

    /// <summary>生图阶段元系统提示词；技能片段由 AgentSpec 追加。</summary>
    public static string GenerationSystemPrompt => Loaded.Value.GenerationSystemPrompt;

    /// <summary>读图阶段元系统提示词；技能片段由 AgentSpec 追加。</summary>
    public static string ReadSystemPrompt => Loaded.Value.ReadSystemPrompt;

    private static string ResolvePromptFilePath() => Path.Combine(AppContext.BaseDirectory, FileName);

    internal static PromptSet LoadFromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("系统提示词配置文件路径不能为空。", nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException($"找不到系统提示词配置文件：{path}", path);

        PromptFile? file;
        try
        {
            var json = File.ReadAllText(path);
            file = JsonSerializer.Deserialize<PromptFile>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"系统提示词配置文件 JSON 解析失败：{path}：{ex.Message}", ex);
        }

        if (file is null)
            throw new InvalidOperationException($"系统提示词配置文件内容为空：{path}");

        var contract = JoinLines(file.JsonContract, "jsonContract", path);
        var generationBody = JoinLines(file.GenerationSystemPrompt, "generationSystemPrompt", path);
        var readBody = JoinLines(file.ReadSystemPrompt, "readSystemPrompt", path);
        return new PromptSet(
            contract,
            generationBody + "\n\n" + contract,
            readBody + "\n\n" + contract);
    }

    private static string JoinLines(string[]? lines, string field, string path)
    {
        if (lines is null || lines.Length == 0 || lines.All(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException($"系统提示词配置文件缺少非空字段「{field}」：{path}");
        return string.Join("\n", lines);
    }

    private sealed class PromptFile
    {
        public string[]? JsonContract { get; init; }
        public string[]? GenerationSystemPrompt { get; init; }
        public string[]? ReadSystemPrompt { get; init; }
    }
}

internal sealed record PromptSet(string JsonContract, string GenerationSystemPrompt, string ReadSystemPrompt);
