namespace AiLogDiagnostics;

/// <summary>与宿主无关的日志分组类别（Core 侧 DTO 显式映射，避免枚举顺序耦合）。</summary>
public enum DiagnosisGroupKind
{
    PythonInterpreter,
    Error,
    Warning,
}

/// <summary>诊断模块对外的分组视图（不引用 Core 类型，保持依赖方向）。</summary>
public sealed record DiagnosisGroup(
    string Title,
    DiagnosisGroupKind Kind,
    int Count,
    int FirstLine,
    int LastLine,
    string RepresentativeText);

/// <summary>诊断模块对外的扫描结果。</summary>
public sealed record DiagnosisScanResult(
    IReadOnlyList<DiagnosisGroup> Groups,
    int TotalLines,
    bool Truncated)
{
    public int ErrorLineCount { get; init; }
    public int WarningLineCount { get; init; }
    public int DroppedBlockCount { get; init; }
}
