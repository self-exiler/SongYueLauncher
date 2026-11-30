using AiDiagnostics.Runtime;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// 镜像三分法实施（SRS FR-8.2 硬规则）：GitHub 镜像仅作用于 git clone 与 GitHub release 轮子；
/// PyPI 镜像仅作用于通用 PyPI 包与项目依赖；AMD 官方源永远直连（本服务不产生任何 AMD 变换）。
/// </summary>
public static class MirrorPolicy
{
    /// <summary>GitHub 资源（仓库 clone / release 资产）经镜像前缀改写；mirror 为空则原样（直连）。</summary>
    public static string Github(string url, string mirror)
    {
        if (string.IsNullOrWhiteSpace(mirror) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0
            || !string.Equals(uri.IdnHost.TrimEnd('.'), "github.com", StringComparison.OrdinalIgnoreCase)) return url;
        var prefix = mirror.Trim().TrimEnd('/') + "/";
        return prefix + url;
    }

    /// <summary>PyPI 安装的 index 参数；mirror 为空返回空串（用官方源）。</summary>
    public static string PypiIndexArg(string mirror) =>
        string.IsNullOrWhiteSpace(mirror) ? string.Empty : $"--index-url {CommandLine.Quote(mirror.Trim())} ";

    /// <summary>
    /// ComfyUI / ComfyUI-Manager 的 GITHUB_ENDPOINT 取值：镜像前缀拼上 github.com 基址
    /// （Manager 按 url.replace("https://github.com", GITHUB_ENDPOINT) 生效）。mirror 为空返回空串。
    /// </summary>
    public static string GithubEndpoint(string mirror) =>
        string.IsNullOrWhiteSpace(mirror) ? string.Empty : Github("https://github.com", mirror);
}
