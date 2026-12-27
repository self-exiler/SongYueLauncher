using AiDiagnostics.Agents;
using AiDiagnostics.Logs;
using AiLogDiagnostics;

namespace ComfyUiRocmLauncher.Core.Ai;

/// <summary>
/// Core 侧兼容门面：诊断人设、日志噪声词与提问组装已内嵌到 <c>AiLogDiagnostics</c>，
/// 这里只做 Core DTO 与诊断模块 DTO 的显式映射，保持既有公开契约不变。
/// </summary>
public static class ComfyUiDiagnosis
{
    public const string AgentId = DiagnosisProfile.AgentId;

    public static AiAgentProfile Agent => DiagnosisProfile.Agent;

    public static LogScanOptions ScanOptions => DiagnosisProfile.ScanOptions;

    public static string BuildPrompt(ErrorLogExtraction extraction, string? comfyUiDir = null, string? pythonExe = null) =>
        DiagnosisProfile.BuildPrompt(ToDiagnosis(extraction), comfyUiDir, pythonExe);

    internal static DiagnosisScanResult ToDiagnosis(ErrorLogExtraction extraction) =>
        new(extraction.Groups.Select(g => new DiagnosisGroup(
                g.Title, MapKind(g.Kind), g.Count, g.FirstLine, g.LastLine, g.RepresentativeText)).ToList(),
            extraction.TotalLines,
            extraction.Truncated)
        {
            ErrorLineCount = extraction.ErrorLineCount,
            WarningLineCount = extraction.WarningLineCount,
            DroppedBlockCount = extraction.DroppedBlockCount,
        };

    internal static ErrorLogExtraction FromDiagnosis(DiagnosisScanResult result) =>
        new(result.Groups.Select(g => new ErrorGroupView(
                g.Title, MapKind(g.Kind), g.Count, g.FirstLine, g.LastLine, g.RepresentativeText)).ToList(),
            result.TotalLines,
            result.Truncated)
        {
            ErrorLineCount = result.ErrorLineCount,
            WarningLineCount = result.WarningLineCount,
            DroppedBlockCount = result.DroppedBlockCount,
        };

    private static DiagnosisGroupKind MapKind(ErrorGroupKind kind) => kind switch
    {
        ErrorGroupKind.PythonInterpreter => DiagnosisGroupKind.PythonInterpreter,
        ErrorGroupKind.Error => DiagnosisGroupKind.Error,
        _ => DiagnosisGroupKind.Warning,
    };

    private static ErrorGroupKind MapKind(DiagnosisGroupKind kind) => kind switch
    {
        DiagnosisGroupKind.PythonInterpreter => ErrorGroupKind.PythonInterpreter,
        DiagnosisGroupKind.Error => ErrorGroupKind.Error,
        _ => ErrorGroupKind.Warning,
    };
}
