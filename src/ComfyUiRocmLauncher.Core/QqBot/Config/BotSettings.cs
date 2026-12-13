using System.Text.Json.Serialization;
using QqComfyBot.Qq;

namespace QqComfyBot.Config;

public sealed class BotSettings
{
    public bool Production { get; init; }
    public QqSettings Qq { get; init; } = new();
    public ComfySettings Comfy { get; init; } = new();
    public PipelineSettings Pipeline { get; init; } = new();

    public string ResolveQqApiBase() => Production ? "https://api.sgroup.qq.com" : "https://sandbox.api.sgroup.qq.com";
}

public sealed class QqSettings
{
    public string AppId { get; init; } = "";
    public string AppSecret { get; init; } = "";

    /// <summary>QQ 群聊 @ 和单聊消息事件。</summary>
    public long Intents { get; init; } = 1L << 25;
}

public sealed class ComfySettings
{
    public string BaseUrl { get; init; } = "http://127.0.0.1:8188";
    public string ClientId { get; init; } = "songyue-qq-bot";
    public int PollIntervalMs { get; init; } = 1000;
}

public sealed class PipelineSettings
{
    public int MaxWaiting { get; init; } = 2;
    public int PassiveWindowSeconds { get; init; } = 300;
    public int DirectWindowSeconds { get; init; } = 3600;
    public int SafetyMarginSeconds { get; init; } = 60;
    public int WorkflowSwitchSeconds { get; init; } = 25;
    public int MaxImagesPerJob { get; init; } = 1;
    public string CommandPrefix { get; init; } = "/";

    internal int WindowFor(ChatKind kind) => kind == ChatKind.Group ? PassiveWindowSeconds : DirectWindowSeconds;
}

[JsonSerializable(typeof(global::QqComfyBot.Qq.DispatchFrame))]
internal partial class BotJsonContext : JsonSerializerContext;
