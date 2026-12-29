using System.Text.Json;

namespace AiLogDiagnostics;

/// <summary>
/// AI 日志诊断系统提示词，从独立配置文件 diagnosis-system-prompts.json 加载（不硬编码在代码里）。
/// </summary>
public static class DiagnosisPrompts
{
    /// <summary>独立提示词配置文件名（随输出目录发布，位于程序同目录）。</summary>
    public const string FileName = "diagnosis-system-prompts.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly Lazy<string> Loaded = new(() => LoadFromFile(ResolvePromptFilePath()));

    /// <summary>当前生效的提示词配置文件完整路径。</summary>
    public static string PromptFilePath => ResolvePromptFilePath();

    /// <summary>日志诊断 agent 的系统提示词。</summary>
    public static string SystemPrompt => Loaded.Value;

    private static string ResolvePromptFilePath() => Path.Combine(AppContext.BaseDirectory, FileName);

    internal static string LoadFromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("诊断系统提示词配置文件路径不能为空。", nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException($"找不到诊断系统提示词配置文件：{path}", path);

        PromptFile? file;
        try
        {
            var json = File.ReadAllText(path);
            file = JsonSerializer.Deserialize<PromptFile>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"诊断系统提示词配置文件 JSON 解析失败：{path}：{ex.Message}", ex);
        }

        if (file is null)
            throw new InvalidOperationException($"诊断系统提示词配置文件内容为空：{path}");

        var lines = file.DiagnosisSystemPrompt;
        if (lines is null || lines.Length == 0 || lines.All(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException($"诊断系统提示词配置文件缺少非空字段「diagnosisSystemPrompt」：{path}");
        return string.Join("\n", lines);
    }

    private sealed class PromptFile
    {
        public string[]? DiagnosisSystemPrompt { get; init; }
    }
}