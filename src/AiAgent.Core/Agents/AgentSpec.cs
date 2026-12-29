using Microsoft.Extensions.AI;

namespace AiDiagnostics.Agents;

/// <summary>
/// 通用 Agent 挂载点：框架只定义槽位，不携带任何业务提示词。
/// 系统提示词、用户提示词渲染器、技能清单与工具集全部由上层模块注入。
/// </summary>
public sealed record AgentSpec
{
    /// <summary>人设/技能标识（不发送给 API，仅供宿主识别与日志）。</summary>
    public required string Id { get; init; }

    /// <summary>人设名称（供 MAF 元数据使用，不随消息发送）。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>人设说明。</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>系统提示词挂载点：由功能模块内嵌注入。</summary>
    public required string SystemPrompt { get; init; }

    /// <summary>用户提示词挂载点：固定文本（与 <see cref="UserPromptRenderer"/> 二选一）。</summary>
    public string? UserPrompt { get; init; }

    /// <summary>用户提示词渲染器挂载点：把结构化输入渲染为 user message。</summary>
    public Func<string>? UserPromptRenderer { get; init; }

    /// <summary>技能挂载点：默认空；由模块从内嵌或外部清单装配。</summary>
    public IReadOnlyList<AgentSkill> Skills { get; init; } = [];

    /// <summary>模块附加工具挂载点：最终会与框架内置工具一起受 <see cref="AgentToolPolicy"/> 约束。</summary>
    public IReadOnlyList<AIFunction> Tools { get; init; } = [];

    /// <summary>执行策略（温度、轮次、超时、工具开关等）。</summary>
    public AgentExecutionPolicy Policy { get; init; } = new();

    /// <summary>解析用户提示词：优先使用渲染器，否则使用固定文本。</summary>
    public string ResolveUserPrompt() => UserPromptRenderer?.Invoke() ?? UserPrompt ?? string.Empty;

    /// <summary>把技能片段追加到系统提示词尾部（由底座统一拼装，模块不直接改框架代码）。</summary>
    public string ResolveSystemPrompt()
    {
        if (Skills.Count == 0) return SystemPrompt;
        return SystemPrompt + "\n\n" + string.Join("\n\n", Skills
            .Where(s => !string.IsNullOrWhiteSpace(s.SystemPromptAddendum))
            .Select(s => $"## 技能：{s.Name}\n{s.SystemPromptAddendum}"));
    }
}

/// <summary>声明式技能描述：技能文本是数据，不执行任何代码。</summary>
public sealed record AgentSkill
{
    public required string Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string SystemPromptAddendum { get; init; } = string.Empty;
    public IReadOnlyList<string> RequiredCapabilities { get; init; } = [];
    public IReadOnlyList<string> Tools { get; init; } = [];
}

/// <summary>单次 Agent 运行策略；与全局 <see cref="AiApiOptions"/> 解耦，允许按请求覆盖。</summary>
public sealed record AgentExecutionPolicy
{
    /// <summary>采样温度；诊断取 0.1，创意生成可取更高值。</summary>
    public double Temperature { get; init; } = 0.1;

    /// <summary>是否允许携带工具。</summary>
    public bool EnableTools { get; init; } = true;

    /// <summary>启用工具时是否同时挂载框架内置的联网工具（webfetch/websearch）；模块自带的只读工具不受此开关影响。</summary>
    public bool IncludeBuiltInTools { get; init; } = true;

    /// <summary>工具循环最大轮次；用尽后禁用工具强制收尾。</summary>
    public int MaxToolRounds { get; init; } = 2;

    /// <summary>单次运行总超时（毫秒）；0 表示沿用 <see cref="AiApiOptions.AnswerTimeoutMs"/>。</summary>
    public int TimeoutMs { get; init; }

    /// <summary>是否要求 JSON 结构化输出。</summary>
    public bool JsonResponse { get; init; }
}

/// <summary>一次 MAF Agent 运行的结果。</summary>
public sealed record AgentRunResult(bool Success, string Text, string? Error = null);
