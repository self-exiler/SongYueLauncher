using AiDiagnostics;
using AiDiagnostics.Agents;
using AiDiagnostics.Logs;
using Microsoft.Extensions.AI;

namespace AiLogDiagnostics;

/// <summary>
/// AI 日志诊断功能模块门面：扫描与归并、内嵌系统提示词、提问组装，以及运行 Agent。
/// 当前诊断窗口沿用经过回归验证的 <see cref="AiDiagnosticsClient"/> 链路；
/// <see cref="AskWithMafAsync"/> 提供基于 MAF <see cref="AgentRuntime"/> 的新运行入口，待实网 spike 后切换。
/// </summary>
public sealed class DiagnosisService : IDisposable
{
    private readonly AiDiagnosticsClient _legacyClient;
    private readonly AgentRuntime _mafRuntime;
    private readonly Func<AiApiOptions> _optionsFactory;

    public DiagnosisService(
        Func<AiApiOptions>? optionsFactory = null,
        Func<AiApiOptions, IChatClient>? chatClientFactory = null,
        HttpMessageHandler? transportHandler = null)
    {
        _optionsFactory = optionsFactory ?? (() => new AiApiOptions());
        _legacyClient = new AiDiagnosticsClient(_optionsFactory);
        _mafRuntime = new AgentRuntime(_optionsFactory, chatClientFactory, transportHandler);
    }

    public bool IsConfigured() => _optionsFactory().IsConfigured;

    public static async Task<(bool Ok, string Message)> TestConnectionAsync(
        string baseUrl, string apiKey, int timeoutMs = 30_000, CancellationToken cancellationToken = default)
    {
        try
        {
            var options = new AiApiOptions { BaseUrl = baseUrl, ApiKey = apiKey, ModelsTimeoutMs = timeoutMs };
            using var client = new AiDiagnosticsClient(() => options);
            var models = await client.ListModelsAsync(cancellationToken).ConfigureAwait(false);
            return (true, $"连接成功，共 {models.Count} 个可用模型。");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException
            or OperationCanceledException or System.Text.Json.JsonException)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>既有模型列举链路（零回归）；MAF 版本见 <see cref="ListModelsWithMafAsync"/>。</summary>
    public Task<IReadOnlyList<AiModel>> ListModelsAsync(CancellationToken cancellationToken = default) =>
        _legacyClient.ListModelsAsync(cancellationToken);

    /// <summary>MAF/OpenAI SDK 模型列举，供实网 spike 与新功能使用。</summary>
    public Task<IReadOnlyList<AiModel>> ListModelsWithMafAsync(CancellationToken cancellationToken = default) =>
        _mafRuntime.ListModelsAsync(cancellationToken);

    /// <summary>从日志环形缓冲抓取错误材料并按三类归并分组。</summary>
    public static DiagnosisScanResult Scan(IEnumerable<string> lines, int maxBytes = 12_000)
    {
        var options = DiagnosisProfile.ScanOptions;
        if (maxBytes != options.MaxBytes) options = options with { MaxBytes = maxBytes };
        var result = LogErrorScanner.Scan(lines, options);
        return new DiagnosisScanResult(
            result.Groups.Select(g => new DiagnosisGroup(
                g.Title, MapKind(g.Kind), g.Count, g.FirstLine, g.LastLine, g.Representative.Text)).ToList(),
            result.TotalLines,
            result.Truncated)
        {
            ErrorLineCount = result.ErrorLineCount,
            WarningLineCount = result.WarningLineCount,
            DroppedBlockCount = result.DroppedBlockCount,
        };
    }

    private static DiagnosisGroupKind MapKind(LogErrorKind kind) => kind switch
    {
        LogErrorKind.PythonInterpreter => DiagnosisGroupKind.PythonInterpreter,
        LogErrorKind.Error => DiagnosisGroupKind.Error,
        _ => DiagnosisGroupKind.Warning,
    };

    /// <summary>既有诊断链路：保持与 SRS v3.5 完全一致的行为与流式契约。</summary>
    public Task<AiAnswer> AskAsync(
        DiagnosisScanResult extraction,
        string modelId,
        string? comfyUiDir,
        string? pythonExe,
        Action<string>? onDelta = null,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default) =>
        _legacyClient.AskAsync(
            new AiRequest
            {
                Prompt = DiagnosisProfile.BuildPrompt(extraction, comfyUiDir, pythonExe),
                ModelId = modelId,
                Agent = DiagnosisProfile.Agent,
                UseTools = true,
            },
            onDelta,
            onStatus,
            cancellationToken);

    /// <summary>MAF 运行入口：以 <see cref="AgentSpec"/> 挂载内嵌系统提示词，供后续功能与实网验证使用。</summary>
    public Task<AgentRunResult> AskWithMafAsync(
        DiagnosisScanResult extraction,
        string modelId,
        string? comfyUiDir,
        string? pythonExe,
        Action<string>? onDelta = null,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default) =>
        _mafRuntime.RunAsync(
            DiagnosisProfile.CreateAgentSpec(),
            modelId,
            DiagnosisProfile.BuildPrompt(extraction, comfyUiDir, pythonExe),
            onDelta,
            onStatus,
            cancellationToken);

    public void Dispose()
    {
        _legacyClient.Dispose();
        _mafRuntime.Dispose();
    }
}
