using AiDiagnostics.Runtime;
using ComfyUiRocmLauncher.Core.Models;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>工具链项状态。<c>Installed</c> 由 <c>Path</c> 派生，避免构造时传两份互相矛盾的事实。</summary>
public sealed record ToolStatus(string Name, string? Path, string? Version)
{
    public bool Installed => Path is not null;
}

/// <summary>
/// 工具链检测与安装（SRS FR-8.2）：git / uv / winget 发现（含已知路径），版本查询，
/// winget 安装（需 UAC 提权子进程），uv 用户级安装引导。检测为一次性命令，安装经 TaskRunner。
/// </summary>
public static class ToolchainService
{
    /// <summary>GUI 启动的 Git 命令不能等待终端或凭据管理器交互。</summary>
    internal static Dictionary<string, string> NonInteractiveGitEnvironment() => new()
    {
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["GCM_INTERACTIVE"] = "never",
    };

    internal static bool IsGitHash(string value) =>
        value.Length is >= 7 and <= 64 && value.All(char.IsAsciiHexDigit);

    public static async Task<IReadOnlyList<ToolStatus>> DetectAsync(CancellationToken cancellationToken = default, AppConfig? config = null)
    {
        var git = ToolLocator.FindGit(config);
        var uv = ToolLocator.FindUv(config);
        var winget = ToolLocator.FindWinget();

        return new List<ToolStatus>
        {
            new("git", git, await QueryVersionAsync(git, "--version", cancellationToken)),
            new("uv", uv, await QueryVersionAsync(uv, "--version", cancellationToken)),
            new("winget", winget, await QueryVersionAsync(winget, "--version", cancellationToken)),
        };
    }

    /// <summary>安装前选出支持的 GPU；展示名称、架构和模板都来自同一块卡。</summary>
    public static (string Name, ArchInfo Arch) DetectGpu() =>
        GpuArchService.Instance.Select(GpuInfoService.GetAmdAdapters());

    private static async Task<string?> QueryVersionAsync(string? exe, string args, CancellationToken ct)
    {
        if (exe is null) return null;
        try
        {
            var lines = new List<string>();
            var (code, _, _) = await ProcessRunner.RunCapturedAsync(exe, args, Environment.CurrentDirectory, 5_000,
                line => { if (lines.Count == 0) lines.Add(line); }, ct, maxCaptureChars: 0).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return code == 0 ? lines.FirstOrDefault()?.Trim() : "已安装（版本读取失败）";
        }
        catch (OperationCanceledException)
        {
            throw; // 取消不是「版本读取失败」，吞掉会让取消的任务以正常文案收尾
        }
        catch
        {
            return "已安装（版本读取失败）";
        }
    }

    /// <summary>winget 安装参数（--source winget 避免命中 Store 版本）。</summary>
    public static string WingetInstallArgs(string packageId) =>
        $"install --id {packageId} --source winget -e --accept-source-agreements --accept-package-agreements";

    public const string GitWingetId = "Git.Git";
    public const string UvWingetId = "astral-sh.uv";
}
