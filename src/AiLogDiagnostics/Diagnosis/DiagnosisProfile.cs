using AiDiagnostics;
using AiDiagnostics.Agents;
using AiDiagnostics.Logs;

namespace AiLogDiagnostics;

/// <summary>
/// AI 日志诊断的领域画像：从独立 JSON 加载系统提示词、日志噪声特征与提问组装。
/// 通用 Agent 运行时在 <c>AiAgent.Core</c>，本模块只承载诊断业务知识。
/// </summary>
public static class DiagnosisProfile
{
    /// <summary>诊断人设标识（不发送给 API，仅供宿主识别）。</summary>
    public const string AgentId = "comfyui-error-analyst";

    /// <summary>只读 + 联网查证的诊断 agent：不写文件、不执行命令，但允许搜索与抓取官方文档/Issue。</summary>
    public static AiAgentProfile Agent { get; } = new()
    {
        Id = AgentId,
        Description = "Read-only ComfyUI on AMD ROCm error-log analyst.",
        SystemPrompt = DiagnosisPrompts.SystemPrompt,
    };

    /// <summary>日志扫描参数：在通用默认值上补 ComfyUI/uvicorn 的正常心跳特征。</summary>
    public static LogScanOptions ScanOptions { get; } = new()
    {
        NoiseHints =
        [
            "To see the GUI go to:", "Starting server", "listening at", "Connection interrupted",
        ],
    };

    /// <summary>组装 MAF <see cref="AgentSpec"/>：把独立 JSON 加载的系统提示词挂到底座上（技能列表为空）。</summary>
    public static AgentSpec CreateAgentSpec() => new()
    {
        Id = AgentId,
        Name = "ComfyUI 日志诊断",
        SystemPrompt = Agent.SystemPrompt,
        Policy = new AgentExecutionPolicy { Temperature = 0.1, EnableTools = true, MaxToolRounds = 2 },
    };

    /// <summary>组装最终发送给模型的提问文本：按类别分节（SRS v2.0 FR-5.7）。</summary>
    public static string BuildPrompt(DiagnosisScanResult extraction, string? comfyUiDir = null, string? pythonExe = null)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("你是 ComfyUI + AMD ROCm（Windows）环境的故障排查助手。");
        var context = BuildContext(comfyUiDir, pythonExe);
        if (context.Length > 0) sb.AppendLine(context);
        sb.AppendLine();
        sb.AppendLine("下面是启动器日志中抓取的错误材料（已按类别归并分组，×N 为同类出现次数，行号为日志缓冲区位置），请分析根因并给出可执行的解决步骤：");
        sb.AppendLine();

        AppendGroups(sb, "Python 解释器报错", extraction, DiagnosisGroupKind.PythonInterpreter, fullText: true);
        AppendGroups(sb, "error 级日志", extraction, DiagnosisGroupKind.Error, fullText: true);
        AppendWarningSummary(sb, extraction);

        sb.AppendLine("请按以下结构用中文回答：");
        sb.AppendLine("1. 一句话结论（最可能的根因）");
        sb.AppendLine("2. 关键证据（引用日志中的具体行）");
        sb.AppendLine("3. 解决步骤（按顺序、可直接执行，包含命令）");
        sb.AppendLine("4. 需要进一步确认的信息（如有）");
        return sb.ToString();
    }

    private static void AppendGroups(System.Text.StringBuilder sb, string heading, DiagnosisScanResult extraction, DiagnosisGroupKind kind, bool fullText)
    {
        var groups = extraction.Groups.Where(g => g.Kind == kind).ToArray();
        if (groups.Length == 0) return;

        sb.AppendLine($"## {heading}（{groups.Length} 组）");
        foreach (var g in groups)
        {
            var countTag = g.Count > 1 ? $"（×{g.Count}，第 {g.FirstLine + 1}~{g.LastLine + 1} 行）" : $"（第 {g.FirstLine + 1} 行）";
            sb.AppendLine($"### {g.Title}{countTag}");
            if (fullText)
            {
                sb.AppendLine("```log");
                sb.AppendLine(g.RepresentativeText);
                sb.AppendLine("```");
            }
            sb.AppendLine();
        }
    }

    private static void AppendWarningSummary(System.Text.StringBuilder sb, DiagnosisScanResult extraction)
    {
        var groups = extraction.Groups.Where(g => g.Kind == DiagnosisGroupKind.Warning).ToArray();
        if (groups.Length == 0) return;

        sb.AppendLine($"## warning 级日志摘要（{groups.Length} 组，背景信号，通常无需处理）");
        foreach (var g in groups)
        {
            sb.AppendLine($"- {g.Title}（×{g.Count}，第 {g.FirstLine + 1} 行）");
        }
        sb.AppendLine();
    }

    private static string BuildContext(string? comfyUiDir, string? pythonExe)
    {
        var lines = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(comfyUiDir)) lines.Add($"整合包目录：{comfyUiDir}");
        if (!string.IsNullOrWhiteSpace(pythonExe)) lines.Add($"Python 解释器：{pythonExe}");
        return string.Join(Environment.NewLine, lines);
    }
}
