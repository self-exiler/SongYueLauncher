using AiLogDiagnostics;

namespace ComfyUiRocmLauncher.Core.Ai;

/// <summary>
/// 可供选择的模型条目（SRS v2.0 FR-5.8，界面下拉用）。
/// </summary>
public sealed record AiModelOption(string Id, string DisplayName)
{
    public override string ToString() => DisplayName;
}

/// <summary>一次 AI 分析的结果（SRS v2.0 FR-5.9）。</summary>
public sealed record AiAnswerResult(bool Success, string Text);

/// <summary>
/// 错误分组视图的界面侧辅助：分组模型本身只有 <c>AiLogDiagnostics</c> 一份（<see cref="DiagnosisScanResult"/>），
/// 这里只补界面要用的 KPI 摘要文案，避免再复制一套 DTO 与枚举映射。
/// </summary>
public static class DiagnosisSummaryExtensions
{
    /// <summary>KPI 摘要行（对话框顶部的计数条）。</summary>
    public static string ToSummaryText(this DiagnosisScanResult extraction)
    {
        if (extraction.Groups.Count == 0) return $"从 {extraction.TotalLines} 行日志缓冲区中未识别到错误材料。";
        var interpreter = extraction.Groups.Count(g => g.Kind == DiagnosisGroupKind.PythonInterpreter);
        var errors = extraction.Groups.Count(g => g.Kind == DiagnosisGroupKind.Error);
        var warnings = extraction.Groups.Count(g => g.Kind == DiagnosisGroupKind.Warning);
        var truncated = extraction.Truncated ? "（已按优先级截断）" : string.Empty;
        return $"解释器报错 {interpreter} 组 · error {errors} 组 · warning {warnings} 组"
            + $"，共 {extraction.ErrorLineCount + extraction.WarningLineCount} 行{truncated}";
    }
}
