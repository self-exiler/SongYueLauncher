using AiDiagnostics;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.GUI.Helpers;

namespace ComfyUiRocmLauncher.GUI.Services;

/// <summary>
/// 把落盘配置（含 DPAPI 密文）翻译成诊断库的 <see cref="AiApiOptions"/>。
/// 每次调用都重新读取 Settings，因此「API 设置」保存后无需重启即可生效。
/// </summary>
internal static class AiApiOptionsFactory
{
    public static bool IsConfigured(AppConfig config)
    {
        var settings = config.AiApi;
        return !string.IsNullOrWhiteSpace(settings.BaseUrl)
            && !string.IsNullOrWhiteSpace(DpapiProtector.Unprotect(settings.ApiKeyCipher));
    }

    public static AiApiOptions From(AppConfig config)
    {
        var s = config.AiApi;
        return new AiApiOptions
        {
            BaseUrl = s.BaseUrl,
            ApiKey = DpapiProtector.Unprotect(s.ApiKeyCipher),
            EnableTools = s.EnableTools,
            ModelsTimeoutMs = s.ModelsTimeoutMs > 0 ? s.ModelsTimeoutMs : 30_000,
            AnswerTimeoutMs = s.AnswerTimeoutMs > 0 ? s.AnswerTimeoutMs : 10 * 60_000,
            SearchEndpoint = s.SearchEndpoint,
            SearchApiKey = DpapiProtector.Unprotect(s.SearchApiKeyCipher),
        };
    }
}
