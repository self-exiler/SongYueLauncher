using System.Text.Json.Serialization;

namespace ComfyUiRocmLauncher.Core.Models;

/// <summary>
/// config.json 根结构（SRS 5.1）。
/// </summary>
public sealed class AppConfig : IJsonOnDeserialized
{
    public string ComfyUiDir { get; set; } = string.Empty;
    public string PythonExe { get; set; } = string.Empty;
    public string? UvExe { get; set; }
    public string? GitExe { get; set; }
    public StructuredArgs Args { get; set; } = new();
    public string ExtraArgs { get; set; } = string.Empty;
    public Dictionary<string, string> CustomEnvVars { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<GpuTemplate> CustomTemplates { get; set; } = new();
    public EnvUpdateSettings EnvUpdate { get; set; } = new();
    /// <summary>AI 智能分析的自购 API 配置（SRS v3.5 FR-5.6/5.13）；旧配置缺该节点时按默认值处理。</summary>
    public AiApiSettings AiApi { get; set; } = new();
    public QqBotPreferences QqBot { get; set; } = new();
    public int LogRetainCount { get; set; } = 30;
    public int LogRetainTotalMB { get; set; } = 200;

    // ---------- 界面状态（下次启动恢复，FR-9） ----------

    /// <summary>窗口左上角 X（AppWindow 像素坐标）。</summary>
    public int WindowX { get; set; }

    /// <summary>窗口左上角 Y。</summary>
    public int WindowY { get; set; }

    /// <summary>还原态窗口宽；为 0 表示尚未记录（首次运行用系统默认尺寸）。</summary>
    public int WindowWidth { get; set; }

    /// <summary>还原态窗口高；为 0 表示尚未记录。</summary>
    public int WindowHeight { get; set; }

    /// <summary>上次退出时是否最大化。</summary>
    public bool WindowMaximized { get; set; }

    /// <summary>任务输出抽屉宽度占宿主（NavigationView 区域）宽度的比例（FR-5.1）；用户拖拽后更新。</summary>
    public double TaskDrawerWidthRatio
    {
        get => _taskDrawerWidthRatio;
        set => _taskDrawerWidthRatio = double.IsFinite(value) && value > 0 ? value : 0.36;
    }
    private double _taskDrawerWidthRatio = 0.36;

    /// <summary>
    /// 界面语言（SRS v3.6 FR-12.1）："auto"（默认，按 OS 显示语言二值判定）、"zh-CN"、"en-US"。
    /// 可从设置页修改，下次启动生效；旧配置缺该节点时取默认 auto。
    /// </summary>
    public string Language { get; set; } = "auto";

    private string _theme = "system";

    /// <summary>设置页外观偏好：system（默认）、light、dark。</summary>
    public string Theme
    {
        get => _theme;
        set => _theme = value?.Trim().ToLowerInvariant() switch
        {
            "light" => "light",
            "dark" => "dark",
            _ => "system",
        };
    }

    /// <summary>同步提交使用的浅副本。调用方仅替换顶层属性，不能修改共享的子对象。</summary>
    internal AppConfig CopyForCommit() => (AppConfig)MemberwiseClone();

    void IJsonOnDeserialized.OnDeserialized()
    {
        ComfyUiDir ??= string.Empty;
        PythonExe ??= string.Empty;
        ExtraArgs ??= string.Empty;
        Language ??= "auto";
        Args ??= new();
        EnvUpdate ??= new();
        AiApi ??= new();
        QqBot ??= new();
        CustomEnvVars = NormalizeEnvVars(CustomEnvVars);
        CustomTemplates ??= new();
        CustomTemplates.RemoveAll(template => template is null);
        LogRetainCount = Math.Max(0, LogRetainCount);
        LogRetainTotalMB = Math.Max(0, LogRetainTotalMB);
    }

    // JSON 会重建 Dictionary 并丢失比较器；环境变量按 Windows 规则忽略大小写。
    internal static Dictionary<string, string> NormalizeEnvVars(Dictionary<string, string>? values)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (values is not null)
            foreach (var (key, value) in values)
                if (!string.IsNullOrEmpty(key) && value is not null) result[key] = value;
        return result;
    }
}

/// <summary>
/// 环境与更新页配置（SRS FR-8 / 5.1 envUpdate）。镜像空串 = 直连（GitHub）/ 官方源（PyPI）。
/// </summary>
public sealed class EnvUpdateSettings : IJsonOnDeserialized
{
    /// <summary>整合包仓库地址（用户指定，无内置默认）。</summary>
    public string RepoUrl { get; set; } = string.Empty;

    /// <summary>GitHub 加速镜像前缀（仅作用于 git clone 与 GitHub release 轮子）；空 = 直连。</summary>
    public string GithubMirror { get; set; } = string.Empty;

    /// <summary>PyPI 镜像 URL（仅作用于通用包与项目依赖）；空 = 官方源。</summary>
    public string PypiMirror { get; set; } = string.Empty;

    /// <summary>编辑后的专用轮子清单。null 沿用默认清单，空列表表示用户已清空。</summary>
    public List<WheelCatalogEntry>? SpecialWheels { get; set; }

    /// <summary>上一套环境仍在原处。仅当项目和当前解释器都匹配时，才可切回。</summary>
    public RocmEnvironmentRollback? RocmRollback { get; set; }

    internal EnvUpdateSettings WithRollback(RocmEnvironmentRollback? rollback)
    {
        var copy = (EnvUpdateSettings)MemberwiseClone();
        copy.RocmRollback = rollback;
        return copy;
    }

    void IJsonOnDeserialized.OnDeserialized()
    {
        RepoUrl ??= string.Empty;
        GithubMirror ??= string.Empty;
        PypiMirror ??= string.Empty;
        SpecialWheels?.RemoveAll(wheel => wheel is null);
    }
}

public sealed record RocmEnvironmentRollback(string ComfyUiDir, string UpdatedPythonExe, string PreviousPythonExe);

public sealed class QqBotPreferences : IJsonOnDeserialized
{
    public string AppId { get; set; } = string.Empty;
    public string AppSecretCipher { get; set; } = string.Empty;
    public bool Production { get; set; }
    // 留空时跟随启动器当前的 ComfyUI 地址。
    public string ComfyBaseUrl { get; set; } = string.Empty;
    public string CommandPrefix { get; set; } = "/";
    public int MaxWaiting { get; set; } = 2;

    public QqBotPreferences WithoutSecret()
    {
        var copy = (QqBotPreferences)MemberwiseClone();
        copy.AppSecretCipher = string.Empty;
        return copy;
    }

    void IJsonOnDeserialized.OnDeserialized()
    {
        AppId ??= string.Empty;
        AppSecretCipher ??= string.Empty;
        ComfyBaseUrl ??= string.Empty;
        CommandPrefix ??= "/";
        MaxWaiting = Math.Clamp(MaxWaiting, 0, 20);
    }
}

/// <summary>
/// AI 智能分析的 API 配置（SRS v3.5 FR-5.6/5.13）。
/// 两个 *Cipher 字段是 Windows DPAPI（CurrentUser）加密后的 Base64 密文，明文永不落盘；
/// 换 Windows 用户或换机器后无法解密，界面按「未配置」处理并提示重新录入。
/// </summary>
public sealed class AiApiSettings : IJsonOnDeserialized
{
    /// <summary>OpenAI 兼容 API 根地址，如 <c>https://api.example.com/v1</c>。</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>API Key 的 DPAPI 密文（Base64）。</summary>
    public string ApiKeyCipher { get; set; } = string.Empty;

    /// <summary>上次选中的模型 id（下拉默认项）。</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>可选：SearXNG 兼容 JSON 搜索端点；空 = 不提供 websearch 工具。</summary>
    public string SearchEndpoint { get; set; } = string.Empty;

    /// <summary>可选：搜索端点 API Key 的 DPAPI 密文（Base64）。</summary>
    public string SearchApiKeyCipher { get; set; } = string.Empty;

    /// <summary>是否允许联网查证工具循环。</summary>
    public bool EnableTools { get; set; } = true;

    /// <summary>模型列举超时（毫秒）。</summary>
    public int ModelsTimeoutMs { get; set; } = 30_000;

    /// <summary>单次分析超时（毫秒）。</summary>
    public int AnswerTimeoutMs { get; set; } = 10 * 60_000;

    /// <summary>BaseUrl 与 Key 密文都齐备才算已配置。</summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(ApiKeyCipher);

    /// <summary>测试连接和保存共用同一凭据规则。只允许在相同协议、主机和端口下沿用密钥。</summary>
    public string SavedKeyFor(string address) => KeyForOrigin(BaseUrl, address, ApiKeyCipher);

    public string SavedSearchKeyFor(string address) =>
        string.IsNullOrWhiteSpace(address) ? "" : KeyForOrigin(SearchEndpoint, address, SearchApiKeyCipher);

    private static string KeyForOrigin(string original, string proposed, string cipher)
    {
        if (string.IsNullOrEmpty(cipher)) return "";
        if (Uri.TryCreate(original, UriKind.Absolute, out var previous) &&
            Uri.TryCreate(proposed, UriKind.Absolute, out var next) &&
            next.Scheme is "https" or "http" && next.UserInfo.Length == 0 &&
            previous.Scheme == next.Scheme && previous.Port == next.Port &&
            string.Equals(previous.IdnHost, next.IdnHost, StringComparison.OrdinalIgnoreCase))
            return cipher;
        throw new InvalidOperationException("服务地址已更换，请重新输入对应的密钥。");
    }

    void IJsonOnDeserialized.OnDeserialized()
    {
        BaseUrl ??= string.Empty;
        ApiKeyCipher ??= string.Empty;
        Model ??= string.Empty;
        SearchEndpoint ??= string.Empty;
        SearchApiKeyCipher ??= string.Empty;
        if (ModelsTimeoutMs <= 0) ModelsTimeoutMs = 30_000;
        if (AnswerTimeoutMs <= 0) AnswerTimeoutMs = 10 * 60_000;
    }
}
