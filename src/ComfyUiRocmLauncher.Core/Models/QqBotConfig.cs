using System.Text.Json.Serialization;
using ComfyUiRocmLauncher.Core.QqBot;
using ComfyUiRocmLauncher.Core.QqBot.Config;

namespace ComfyUiRocmLauncher.Core.Models;

/// <summary>
/// config.json 的 qqBot 节点。AppSecret 只保存 DPAPI（CurrentUser）密文，明文不落盘。
/// </summary>
public sealed class QqBotConfig : IJsonOnDeserialized
{
    public string AppId { get; set; } = string.Empty;
    public string AppSecretCipher { get; set; } = string.Empty;
    public string Environment { get; set; } = "sandbox";
    public string CommandPrefix { get; set; } = string.Empty;

    /// <summary>默认跟随启动器的 ComfyUI 地址（含 --listen/--port/TLS 推导），关闭后用 ComfyBaseUrl。</summary>
    public bool FollowLauncherAddress { get; set; } = true;
    public string ComfyBaseUrl { get; set; } = "http://127.0.0.1:8188";
    public int MaxWaiting { get; set; } = 2;
    public int MaxImagesPerJob { get; set; } = 1;
    public bool AutoStartWithComfyUi { get; set; }
    public string LogLevel { get; set; } = "info";

    void IJsonOnDeserialized.OnDeserialized()
    {
        AppId ??= string.Empty;
        AppSecretCipher ??= string.Empty;
        Environment = BotSettings.IsProdEnvironment(Environment) ? "prod" : "sandbox";
        CommandPrefix ??= string.Empty;
        ComfyBaseUrl = string.IsNullOrWhiteSpace(ComfyBaseUrl) ? "http://127.0.0.1:8188" : ComfyBaseUrl.Trim();
        MaxWaiting = Math.Clamp(MaxWaiting, 0, 50);
        MaxImagesPerJob = Math.Clamp(MaxImagesPerJob, 1, 3);
        LogLevel = NormalizeLogLevel(LogLevel);
    }

    public static string NormalizeLogLevel(string? level) => level?.Trim().ToLowerInvariant() switch
    {
        "debug" => "debug",
        "warn" or "warning" => "warn",
        "error" => "error",
        _ => "info",
    };

    public BotLogLevel ParseBotLogLevel() => NormalizeLogLevel(LogLevel) switch
    {
        "debug" => BotLogLevel.Debug,
        "warn" => BotLogLevel.Warn,
        "error" => BotLogLevel.Error,
        _ => BotLogLevel.Info,
    };

    /// <summary>装配运行时 BotSettings；appSecret 由调用方解密后传入。</summary>
    public BotSettings ToBotSettings(string? appSecret, string launcherComfyBaseUrl)
    {
        var settings = new BotSettings
        {
            Environment = Environment,
            Qq = new QqSettings
            {
                AppId = (AppId ?? string.Empty).Trim(),
                AppSecret = appSecret ?? string.Empty,
            },
            Comfy = new ComfySettings
            {
                BaseUrl = FollowLauncherAddress ? launcherComfyBaseUrl : ComfyBaseUrl,
                OutputDir = "output",
            },
            Pipeline = new PipelineSettings
            {
                CommandPrefix = (CommandPrefix ?? string.Empty).Trim(),
                MaxWaiting = MaxWaiting,
                MaxImagesPerJob = MaxImagesPerJob,
            },
        };
        settings.Normalize();
        return settings;
    }
}
