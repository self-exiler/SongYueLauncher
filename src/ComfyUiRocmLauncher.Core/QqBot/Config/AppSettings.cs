using System.Text.Json;
using System.Text.Json.Serialization;
using ComfyUiRocmLauncher.Core.QqBot.Qq;

namespace ComfyUiRocmLauncher.Core.QqBot.Config;

/// <summary>机器人运行时配置（由启动器 AppConfig.QqBot 在内存中装配，密钥仅以明文短暂存在内存）。</summary>
public sealed class BotSettings
{
    public string Environment { get; set; } = "sandbox";
    public QqSettings Qq { get; set; } = new();
    public ComfySettings Comfy { get; set; } = new();
    public PipelineSettings Pipeline { get; set; } = new();

    /// <summary>环境名 -> 开放平台 API 根地址。</summary>
    public string ResolveQqApiBase() => !string.IsNullOrWhiteSpace(Qq.ApiBase)
        ? Qq.ApiBase.TrimEnd('/')
        : IsProdEnvironment(Environment)
            ? "https://api.sgroup.qq.com"
            : "https://sandbox.api.sgroup.qq.com";

    public static bool IsProdEnvironment(string? environment) =>
        string.Equals(environment, "prod", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(environment, "production", StringComparison.OrdinalIgnoreCase);

    public void Normalize()
    {
        Environment = IsProdEnvironment(Environment) ? "prod" : "sandbox";
        Qq ??= new();
        Comfy ??= new();
        Pipeline ??= new();

        Qq.AppId ??= string.Empty;
        Qq.AppSecret ??= string.Empty;
        Qq.ApiBase ??= string.Empty;
        if (Qq.Intents <= 0) Qq.Intents = 1L << 25;

        Comfy.BaseUrl = NormalizeBaseUrl(Comfy.BaseUrl);
        Comfy.ClientId = string.IsNullOrWhiteSpace(Comfy.ClientId) ? "songyue-qq-bot" : Comfy.ClientId;
        Comfy.OutputDir = string.IsNullOrWhiteSpace(Comfy.OutputDir) ? "output" : Comfy.OutputDir;
        Comfy.PollIntervalMs = Math.Clamp(Comfy.PollIntervalMs, 200, 60_000);

        Pipeline.MaxWaiting = Math.Clamp(Pipeline.MaxWaiting, 0, 50);
        Pipeline.PassiveWindowSeconds = Math.Max(30, Pipeline.PassiveWindowSeconds);
        Pipeline.DirectWindowSeconds = Math.Max(30, Pipeline.DirectWindowSeconds);
        Pipeline.SafetyMarginSeconds = Math.Clamp(Pipeline.SafetyMarginSeconds, 0, 300);
        Pipeline.WorkflowSwitchSeconds = Math.Clamp(Pipeline.WorkflowSwitchSeconds, 0, 300);
        // 群聊同一 msg_id 被动回复上限 5 次：回执 1 + 图片 N + 可能的审核提示 1 <= 5。
        Pipeline.MaxImagesPerJob = Math.Clamp(Pipeline.MaxImagesPerJob, 1, 3);
        Pipeline.CommandPrefix ??= string.Empty;
    }

    public static string NormalizeBaseUrl(string? value)
    {
        var text = (value ?? string.Empty).Trim().TrimEnd('/');
        if (text.Length == 0) throw new InvalidOperationException("ComfyUI 地址不能为空");
        if (!text.Contains("://", StringComparison.Ordinal)) text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException($"无效的 ComfyUI 地址：{value}");
        return text;
    }
}

public sealed class QqSettings
{
    public string AppId { get; set; } = "";
    public string AppSecret { get; set; } = "";
    public long Intents { get; set; } = 1L << 25;
    public string ApiBase { get; set; } = "";
}

public sealed class ComfySettings
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:8188";
    public string ClientId { get; set; } = "songyue-qq-bot";
    public int PollIntervalMs { get; set; } = 1000;
    public string OutputDir { get; set; } = "output";
}

public sealed class PipelineSettings
{
    /// <summary>正在执行 1 个之外的排队上限。总活跃数 = 1 + MaxWaiting。</summary>
    public int MaxWaiting { get; set; } = 2;
    public int PassiveWindowSeconds { get; set; } = 300;
    public int DirectWindowSeconds { get; set; } = 3600;
    public int SafetyMarginSeconds { get; set; } = 60;
    public int WorkflowSwitchSeconds { get; set; } = 25;
    public int MaxImagesPerJob { get; set; } = 1;
    public string CommandPrefix { get; set; } = "";
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(BotSettings))]
[JsonSerializable(typeof(DispatchFrame))]
internal partial class BotJsonContext : JsonSerializerContext
{
}
