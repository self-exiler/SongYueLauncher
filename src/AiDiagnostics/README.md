# AiDiagnostics

> **一句话定位**：把「错误日志 / 任意文本」交给**自购的 OpenAI 兼容 API** 做只读诊断的通用 .NET 类库。
> `net10.0` · 零 UI 依赖 · 零第三方 NuGet 包 · 无本机 CLI / 本地网关 / 常驻服务。
> 对应需求规格：[SRS v3.5 FR-5.6~5.13](../../docs/SRS.md)。

---

## 1. 模块简介

### 1.1 它是什么，不是什么

| 维度 | 说明 |
| --- | --- |
| 定位 | 传输层 + 解析层 + 领域无关的日志预处理。对外只暴露 `AiDiagnosticsClient` 与几个 record |
| 外部接口 | 仅两个标准 HTTP 端点：`GET /v1/models`、`POST /v1/chat/completions`（SSE 流式，`Authorization: Bearer`） |
| 依赖 | 仅 BCL：`HttpClient`、`System.Text.Json`、`System.Text.RegularExpressions` 等。csproj 无任何 `PackageReference` |
| 依赖方向 | `GUI → Core → AiDiagnostics`。本库不引用 WinUI / WindowsAppSDK / Core / GUI |
| 业务域 | **不感知**。人设（system prompt）、提示词、日志材料全部由宿主注入 |
| 凭据 | **不落盘**。`AiApiOptions.ApiKey` 只在内存中；加密存储由宿主负责 |
| 不做什么 | 不安装/拉起任何进程，不读取本机文件，不执行 shell，不托管端口，不提供文件读取类工具 |

### 1.2 能力清单

| 能力 | 入口 | 说明 |
| --- | --- | --- |
| 模型列举 | `ListModelsAsync()` | 解析 `/v1/models` 的 `data[].id`；BaseUrl 自动归一化，401/404/5xx 折算中文错误 |
| 流式分析 | `AskAsync()` | `chat/completions` SSE：`delta.content` 增量回调，`[DONE]` 结束，`:` 心跳跳过；网关忽略 `stream` 时按完整 JSON 兜底 |
| 工具循环 | `AiDiagnostics.Tools` | function calling：`webfetch` + 可选 `websearch`；`tool_calls` 跨帧累积、轮次上限 2、上游 400 自动降级 |
| SSRF 防护 | `WebFetchTool.IsAllowedUrl()` | 拒绝非 http/https、回环、私有网段、链路本地、云元数据地址；日志是不可信文本 |
| 错误日志扫描 | `AiDiagnostics.Logs` | 三类化（解释器报错 / error / warning）→ ANSI 剥离 → 指纹归并 → 12 KB 优先级预算 |
| 公共设施 | `AiDiagnostics.Runtime` | `ProcessRunner` / `CommandLine` / `AnsiStripper`，**被 Core 大量复用**，与 AI 传输层无耦合 |

### 1.3 目录结构

```
src/AiDiagnostics/
├── AiDiagnosticsClient.cs        # 唯一对外的客户端（HTTP / SSE / 工具循环调度）
├── AiApiOptions.cs               # 连接与行为参数（含内存中的明文 Key）
├── AiRequest.cs / AiModel.cs     # 请求、模型条目、AiAnswer 结果
├── Agents/AiAgentProfile.cs      # 人设：只作为 system message 载体
├── Parsing/
│   ├── ModelListParser.cs        # /v1/models 响应解析（internal）
│   └── SseParser.cs              # SSE 帧解析 + SseRoundResult / ToolCallDraft（internal）
├── Tools/                        # function calling（全部 internal）
│   ├── ToolCatalog.cs            # 工具定义、JSON Schema、IToolExecutor
│   ├── CompositeToolExecutor.cs  # 按名分发 + 未知工具/异常兜底
│   ├── WebFetchTool.cs           # 抓页面转纯文本 + SSRF 白名单
│   └── WebSearchTool.cs          # SearXNG 兼容 JSON 搜索端点
├── Logs/                         # 错误日志三类扫描与指纹归并（public）
└── Runtime/                      # 进程执行 / argv 引用 / ANSI 剥离（public，供 Core 复用）
```

### 1.4 五条设计约束

1. **配置由工厂注入**：构造函数接 `Func<AiApiOptions>`，每次调用重新取值 —— 宿主在设置页保存后无需重建客户端即可生效。
2. **凭据不落盘**：库不接触磁盘、注册表与凭据保险库；本项目由 GUI 用 Windows DPAPI（CurrentUser）加密后写入 `config.json` 的 `aiApi.apiKeyCipher`。
3. **安全边界固定在库内**：工具只暴露 `webfetch` / `websearch`；不提供 `read` / `bash`；`UseTools` 只能整体关闭，不能放宽白名单。
4. **工具结果是素材不是正文**：工具返回 JSON 以 `role=tool` 追加进 `messages`，绝不直接写进回答区。
5. **公共设施不可随传输层删除**：`ProcessRunner`、`CommandLine`、`AnsiStripper`、`Logs/*` 是 Core 的既有依赖（见 `ProcessService` / `RepoService` / `WheelService` / `LogService`）。

---

## 2. 调用方法

### 2.1 引用

```xml
<!-- 宿主项目（本仓库为 Core.csproj） -->
<ProjectReference Include="..\AiDiagnostics\AiDiagnostics.csproj" />
```

库可独立打包（`IsPackable=true`，`PackageReadmeFile=README.md`）：`dotnet pack src/AiDiagnostics -c Release`。

### 2.2 最小示例：列模型 → 流式分析

```csharp
using AiDiagnostics;
using AiDiagnostics.Agents;

// 生产环境不要把 Key 硬编码；从加密配置 / 环境变量解密后注入
var options = new AiApiOptions
{
    BaseUrl = "https://api.example.com/v1",
    ApiKey  = Environment.GetEnvironmentVariable("AI_API_KEY") ?? "",
    EnableTools = true,
};

var client = new AiDiagnosticsClient(() => options);

// ① 模型下拉
var models = await client.ListModelsAsync();
var modelId = models.FirstOrDefault()?.QualifiedId ?? "gpt-4o-mini";

// ② 人设：只提供 system prompt，业务知识由宿主组装
var profile = new AiAgentProfile
{
    Id = "log-analyst",
    SystemPrompt = "你是只读故障排查助手。依据日志判断根因，用中文给出结论、证据与解决步骤。",
};

// ③ 流式分析：正文增量进 onDelta，工具/轮次状态进 onStatus（两者必须分开）
using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
var answer = await client.AskAsync(
    new AiRequest
    {
        Prompt  = "下面是错误日志，请分析根因：\n" + logText,
        ModelId = modelId,
        Agent   = profile,
        UseTools = true,
    },
    onDelta:  chunk  => Console.Write(chunk),
    onStatus: status => Console.Error.WriteLine($"[状态] {status}"),
    cancellationToken: cts.Token);

if (!answer.Success) Console.Error.WriteLine(answer.Text);
```

> `onDelta` 与 `onStatus` 必须分流：**状态文本写进正文区会覆盖已流出的内容**，界面表现为永远卡在「处理中」。

### 2.3 `AiApiOptions` 配置项

| 字段 | 默认值 | 作用 |
| --- | --- | --- |
| `BaseUrl` | `""` | API 根地址；末尾斜杠去掉、缺 `/v1` 自动补，不会拼出 `/v1/v1/models` |
| `ApiKey` | `""` | Bearer 明文，仅内存；与 `BaseUrl` 同时非空才算 `IsConfigured` |
| `EnableTools` | `true` | 全局是否允许 `tools`；与 `AiRequest.UseTools` 两者都为 true 才带工具 |
| `ModelsTimeoutMs` | `30_000` | `/v1/models` 超时 |
| `AnswerTimeoutMs` | `600_000` | 单次分析总超时（含全部工具轮次） |
| `Temperature` | `0.1` | 采样温度（低值保证故障排查可复现） |
| `MaxToolRounds` | `2` | 带 tools 的最大轮次；用尽后禁用 tools 再收尾一次 |
| `SearchEndpoint` | `""` | 可选 SearXNG 兼容 JSON 端点；**为空时不注册 `websearch`** |
| `SearchApiKey` | `""` | 搜索端点的可选 Bearer 明文 |
| `FetchTimeoutMs` | `20_000` | 单次 `webfetch` 超时 |

### 2.4 公开类型与方法签名

| 类型 / 成员 | 签名 | 备注 |
| --- | --- | --- |
| 构造函数 | `AiDiagnosticsClient(Func<AiApiOptions>? optionsFactory = null)` | 不传则为空配置，调用时返回「尚未配置」 |
| 模型列举 | `Task<IReadOnlyList<AiModel>> ListModelsAsync(CancellationToken ct = default)` | 失败抛 `InvalidOperationException` |
| 分析 | `Task<AiAnswer> AskAsync(AiRequest, Action<string>? onDelta, Action<string>? onStatus, CancellationToken ct)` | 业务失败返回 `AiAnswer(false, 原因)`；**用户取消抛 `OperationCanceledException`** |
| `AiModel` | `record AiModel(string ModelId, string DisplayName)` | `QualifiedId => ModelId`，即 `/v1/models` 的 `id` |
| `AiAnswer` | `record AiAnswer(bool Success, string Text)` | 失败时 `Text` 含原因与已收到的部分正文 |
| `AiRequest` | `required Prompt / ModelId / Agent` + `bool UseTools` | 三个 `required` 字段不可省 |
| `AiAgentProfile` | `required SystemPrompt` + `Id` / `Description` | 只有 `SystemPrompt` 会发给 API |

### 2.5 联网查证与工具循环

请求带 `tools` 时，一轮响应的 `delta.tool_calls` 会按 `index` 跨帧累积 `id` / `name` / `arguments`，随后：

1. 把带 `tool_calls` 的 assistant 消息追加进 `messages`；
2. `CompositeToolExecutor` 按名执行，结果以 `role=tool` 追加；
3. 再发一轮；轮次达 `MaxToolRounds` 后**禁用 tools 收尾一次**，强制模型给出正文；
4. 上游返回 400 / 404 / 422 且错误体含 `tool` / `function` 时，自动去掉 tools 重发本轮，整次分析不失败。

工具清单：

| 工具 | 参数 | 行为 |
| --- | --- | --- |
| `webfetch` | `{"url": "https://..."}` | GET 后剥离 script/style/标签与 HTML 实体；响应 64 KB、正文 8 KB 截断；超时 20 s |
| `websearch` | `{"query": "..."}` | `GET {SearchEndpoint}?q=...&format=json`，解析 `results[].title/url/content` 取前 5 条；**需配置 SearchEndpoint** |

`webfetch` 的字面白名单（不做 DNS 解析，避免工具自身额外出网）拒绝：非 http/https、`localhost` / `*.internal`、回环、私有网段（10/8、172.16/12、192.168/16、100.64/10）、链路本地与 `169.254.169.254` 云元数据地址。未知工具名和工具异常都折算成一条 JSON 错误回传给模型，不会中断整次分析；用户主动取消仍照常冒泡。

### 2.6 错误语义速查

| 情形 | 表现 |
| --- | --- |
| 未配置 BaseUrl / Key | `ListModelsAsync` 抛「尚未配置 AI API」；`AskAsync` 返回 `AiAnswer(false, ...)` |
| 401 / 403 | 「API Key 无效或无权限」+ 响应 `error.message` |
| 404 | 「端点路径错误（检查 BaseUrl 是否以 /v1 结尾）」 |
| 429 | 「请求过于频繁或额度不足」 |
| 5xx | 「API 服务端错误」 |
| `/v1/models` 非 JSON | 「返回了非 JSON 响应」+ 首行截断 300 字 |
| 流内 `error` / HTTP 错误 | 失败原因优先于半截正文，两者都保留 |
| 超时 | 「分析超时（限时 N 分钟）」+ 已流出的部分正文 |
| 取消 | 抛 `OperationCanceledException`，由宿主按「保留部分正文」处理 |
| 上游不支持 tools | 自动降级重发，不报错 |
| 空流 / 网关忽略 stream | 前者返回可读提示；后者按完整 JSON 的 `choices[0].message.content` 兜底 |

### 2.7 可选能力：错误日志三类扫描

与 AI 传输层完全独立，可单独使用（本项目由 `ComfyUiAiService.ExtractErrors` 调用）：

```csharp
using AiDiagnostics.Logs;

var result = LogErrorScanner.Scan(logLines, new LogScanOptions
{
    MaxBytes   = 12_000,
    NoiseHints = ["To see the GUI go to:", "Starting server"],
});

foreach (var g in result.Groups)
    Console.WriteLine($"{g.Kind} ×{g.Count}（第 {g.FirstLine + 1} 行）：{g.Title}");
// g.Representative.Text 为该组代表块的原始文本，供宿主组装 prompt
```

流程：ANSI 剥离 → 三类化（Python 解释器 Traceback / error / 显式 WARNING 前缀）→ 指纹归并（UUID、IP、十六进制地址、路径、数字归一化）→ 按「解释器 → error → warning」优先级装填字节预算。

### 2.8 宿主集成模式（本仓库实际用法）

```csharp
// src/ComfyUiRocmLauncher.GUI/Services/AppServices.cs
Ai = new ComfyUiAiService(() => AiApiOptionsFactory.From(Settings));
```

`AiApiOptionsFactory` 从 `AppConfig.AiApi` 读取 BaseUrl，并用 `DpapiProtector.Unprotect` 解密 `apiKeyCipher` 后填充 `AiApiOptions`。要点：

- **每次调用重新取配置** —— 设置页保存后无需重启，也无需重建客户端；
- 换 Windows 用户 / 换机器后 DPAPI 密文不可解 → `IsConfigured` 为 false，界面提示重新录入 Key；
- GUI 不直接引用本库类型（依赖方向约束），跨层 DTO 由 `Core.Ai` 门面转换；测试连接走 `ComfyUiAiService.TestConnectionAsync()`。

### 2.9 单元测试桩

csproj 通过 `InternalsVisibleTo("AiDiagnostics.Test")` 开放内部成员，测试可用替换 HTTP 传输层的构造：

```csharp
internal AiDiagnosticsClient(Func<AiApiOptions>? optionsFactory, HttpMessageHandler handler)
```

自定义 `HttpMessageHandler` 返回预设的 SSE / JSON / 错误响应即可覆盖：SSE 分片、`tool_calls` 跨帧累积、Bearer 头、400 降级、轮次熔断、非流式兜底、SSRF 拒绝。参考 `test/AiDiagnostics.Test/AiDiagnosticsClientTests.cs`（63 个用例，全程不出网）。

---

## 3. UML 类图

> 图中 `<<public>>` / `<<internal>>` 标注**程序集可见性**（record / static / sealed / interface / enum 等形态见源码与 §3.3）；异步方法的返回类型省略 `Task` 包装，完整签名见 §2.4。

### 3.1 核心 API 与工具循环

```mermaid
classDiagram
    direction TB

    class AiDiagnosticsClient {
        <<public>>
        +AiDiagnosticsClient(optionsFactory)
        +ListModelsAsync(ct) IReadOnlyList~AiModel~
        +AskAsync(request, onDelta, onStatus, ct) AiAnswer
        -BuildUrl(baseUrl, path) string
        -BuildRequestBody(options, modelId, messages, tools) string
        -PostChatAsync(options, body, onContent, result, ct) PostOutcome
        -FormatHttpError(code, body) string
    }

    class AiApiOptions {
        <<public>>
        +BaseUrl string
        +ApiKey string
        +EnableTools bool
        +ModelsTimeoutMs int
        +AnswerTimeoutMs int
        +Temperature double
        +MaxToolRounds int
        +SearchEndpoint string
        +SearchApiKey string
        +FetchTimeoutMs int
        +IsConfigured bool
    }
    class AiRequest {
        <<public>>
        +Prompt string
        +ModelId string
        +Agent AiAgentProfile
        +UseTools bool
    }
    class AiAgentProfile {
        <<public>>
        +Id string
        +Description string
        +SystemPrompt string
    }
    class AiModel {
        <<public>>
        +ModelId string
        +DisplayName string
        +QualifiedId string
    }
    class AiAnswer {
        <<public>>
        +Success bool
        +Text string
    }

    class ModelListParser {
        <<internal>>
        +Parse(json) IReadOnlyList~AiModel~
    }
    class SseParser {
        <<internal>>
        +ParseFrame(payload, result, onContent) void
    }
    class SseRoundResult {
        <<internal>>
        +Content StringBuilder
        +ToolCalls List~ToolCallDraft~
        +Error string
        +Done bool
    }
    class ToolCallDraft {
        <<internal>>
        +Id string
        +Name string
        +Arguments StringBuilder
    }

    class ToolCatalog {
        <<internal>>
        +Build(options) IReadOnlyList~ToolDefinition~
        +ToJsonArray(defs) JsonArray
    }
    class ToolDefinition {
        <<internal>>
        +Name string
        +Description string
        +ParametersJson string
    }
    class IToolExecutor {
        <<internal>>
        +Definitions IReadOnlyList~ToolDefinition~
        +ExecuteAsync(name, argumentsJson, ct) string
    }
    class CompositeToolExecutor {
        <<internal>>
        +ExecuteAsync(name, argumentsJson, ct) string
        +Dispose() void
    }
    class WebFetchTool {
        <<internal>>
        +ExecuteAsync(argumentsJson, ct) string
        +IsAllowedUrl(url, uri, reason) bool
    }
    class WebSearchTool {
        <<internal>>
        +ExecuteAsync(argumentsJson, ct) string
    }

    AiDiagnosticsClient ..> AiApiOptions : 每次调用读取配置工厂
    AiDiagnosticsClient ..> AiRequest : 消费
    AiRequest *-- AiAgentProfile : 组合
    AiDiagnosticsClient ..> AiModel : 返回
    AiDiagnosticsClient ..> AiAnswer : 返回
    AiDiagnosticsClient ..> ModelListParser : 解析模型清单
    AiDiagnosticsClient ..> SseParser : 解析 SSE 帧
    SseParser ..> SseRoundResult : 写入
    SseRoundResult *-- ToolCallDraft : 累积
    AiDiagnosticsClient ..> ToolCatalog : 构建 tools
    ToolCatalog ..> ToolDefinition : 生成
    AiDiagnosticsClient --> IToolExecutor : 执行工具调用
    IToolExecutor <|.. CompositeToolExecutor : 实现
    CompositeToolExecutor ..> ToolDefinition : 暴露 Definitions
    CompositeToolExecutor *-- WebFetchTool : 组合
    CompositeToolExecutor o-- WebSearchTool : 可选聚合
```

### 3.2 日志扫描与公共基础设施

```mermaid
classDiagram
    direction TB

    class LogErrorScanner {
        <<public>>
        +Scan(rawLines, options) LogScanResult
    }
    class LogScanOptions {
        <<public>>
        +ErrorMarkers IReadOnlyList~string~
        +WarnMarkers IReadOnlyList~string~
        +NoiseHints IReadOnlyList~string~
        +MaxBytes int
    }
    class LogScanResult {
        <<public>>
        +Blocks IReadOnlyList~LogBlock~
        +Groups IReadOnlyList~ErrorGroup~
        +TotalLines int
        +Truncated bool
        +ErrorLineCount int
        +WarningLineCount int
        +DroppedBlockCount int
    }
    class LogBlock {
        <<public>>
        +Text string
        +Kind LogErrorKind
        +StartLine int
        +LineCount int
    }
    class ErrorGroup {
        <<public>>
        +Title string
        +Kind LogErrorKind
        +Count int
        +FirstLine int
        +LastLine int
        +Representative LogBlock
    }
    class ErrorGrouper {
        <<public>>
        +Group(blocks) IReadOnlyList~ErrorGroup~
        -Priority(kind) int
        -Normalize(line) string
    }
    class LogErrorKind {
        <<public>>
        PythonInterpreter
        Error
        Warning
    }

    class AnsiStripper {
        <<public>>
        +Strip(line) string
        +TryMatchSgr(line, start, code, after) bool
    }
    class CommandLine {
        <<public>>
        +Quote(value) string
        +Join(tokens) string
    }
    class ProcessRunner {
        <<public>>
        +RunCapturedAsync(fileName, arguments, workingDirectory, timeoutMs, onOutputLine, ct, standardInput, environment) tuple
        +CreateStartInfo(fileName, arguments, workingDirectory) ProcessStartInfo
    }

    LogErrorScanner ..> LogScanOptions : 读取
    LogErrorScanner ..> LogScanResult : 返回
    LogErrorScanner ..> AnsiStripper : 先剥 ANSI
    LogErrorScanner ..> ErrorGrouper : 指纹归并
    ErrorGrouper ..> LogBlock : 归一化标题
    ErrorGrouper ..> ErrorGroup : 生成
    LogScanResult *-- LogBlock : Blocks
    LogScanResult *-- ErrorGroup : Groups
    ErrorGroup *-- LogBlock : Representative
    LogBlock --> LogErrorKind : 分类
    ErrorGroup --> LogErrorKind : 分类
    LogErrorScanner ..> LogErrorKind : 判定
```

### 3.3 关系解读

- **组合 / 聚合**：`AiRequest` 必须带 `AiAgentProfile`；`CompositeToolExecutor` 恒含 `WebFetchTool`，`WebSearchTool` 仅在配置 `SearchEndpoint` 时创建。
- **依赖**：`AiDiagnosticsClient` 只依赖解析器与工具接口，不依赖具体 HTTP 实现以外任何业务类型；`PostChatAsync` 通过注入的 `HttpMessageHandler` 出网（生产为 `HttpClientHandler`，测试为内存桩）。
- **两套彼此独立的子系统**：`Logs/*` 与 `Runtime/*` 是**公共基础设施**，不参与 AI 传输链路，被 Core 直接复用；上图 3.1 的全链路只覆盖 `AiDiagnosticsClient` 及其内部协作者。
- **公共设施彼此独立**：`AnsiStripper` / `CommandLine` / `ProcessRunner` 三者之间没有调用关系，只因同属 `AiDiagnostics.Runtime` 被画在同一张图里，且均被 Core 直接复用。
- **可见性**：对外仅 §2.4 表中的 6 个 public 类型 + `Logs` / `Runtime` 的 public 工具；`Parsing/*`、`Tools/*` 全部 `internal`，宿主无法也不应直接调用。
