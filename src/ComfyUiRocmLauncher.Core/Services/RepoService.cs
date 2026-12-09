using AiDiagnostics.Runtime;
using ComfyUiRocmLauncher.Core.Models;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// 核心仓库安装与更新（SRS FR-8.4）：仓库地址由用户指定；clone 走 GitHub 镜像。
/// 更新按目录形态双策略：git 检出 → git pull --ff-only；非检出 → shallow clone + robocopy 覆盖。
/// </summary>
public static class RepoService
{
    public static string HashFilePath(string comfyUiDir) => Path.Combine(comfyUiDir, ".last_update_hash");

    public static bool IsInstalled(string comfyUiDir) =>
        !string.IsNullOrWhiteSpace(comfyUiDir) && File.Exists(Path.Combine(comfyUiDir, "main.py"));

    public static bool IsGitCheckout(string comfyUiDir) =>
        !string.IsNullOrWhiteSpace(comfyUiDir) && (Directory.Exists(Path.Combine(comfyUiDir, ".git"))
            || File.Exists(Path.Combine(comfyUiDir, ".git")));

    public static string ReadLocalHash(string comfyUiDir)
    {
        try
        {
            var f = HashFilePath(comfyUiDir);
            return File.Exists(f) ? File.ReadAllText(f).Trim() : string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return string.Empty; }
    }

    /// <summary>版本号短形态（前 10 位）供界面展示；无版本返回 "unknown"（FR-1.3）。</summary>
    public static string ShortHash(string? hash) =>
        string.IsNullOrEmpty(hash) ? "unknown" : hash.Length <= 10 ? hash : hash[..10];

    /// <summary>
    /// 读取 <c>comfyui_version.py</c> 里的 <c>__version__</c>（FR-1.3 兜底）：
    /// 手动解压的整合包既无 <c>.last_update_hash</c> 也可能无 <c>.git</c>，但版本文件总在仓库里。
    /// </summary>
    public static string? ReadComfyVersion(string comfyUiDir)
    {
        if (string.IsNullOrWhiteSpace(comfyUiDir)) return null;
        try
        {
            var file = Path.Combine(comfyUiDir, "comfyui_version.py");
            if (!File.Exists(file)) return null;
            foreach (var line in File.ReadLines(file))
            {
                var match = System.Text.RegularExpressions.Regex.Match(
                    line, """__version__\s*=\s*["']([^"']+)["']""");
                if (match.Success) return match.Groups[1].Value;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>
    /// 读取 git 检出的本地 HEAD 并回填版本文件（用户可能在外部 <c>git pull</c>，hash 文件会过期）；
    /// 返回短版本号，非 git 检出或查询失败返回 null。
    /// </summary>
    public static async Task<string?> DetectGitHeadAsync(AppConfig config, CancellationToken cancellationToken = default)
    {
        var directory = config.ComfyUiDir;
        if (!IsGitCheckout(directory)) return null;

        try
        {
            var git = ToolLocator.ResolveGit(config);
            var (code, stdout, _) = await ProcessRunner.RunCapturedAsync(
                git, "rev-parse HEAD", directory, 5_000, cancellationToken: cancellationToken, maxCaptureChars: 4096).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (code != 0) return null;

            var hash = stdout.Trim();
            if (!ToolchainService.IsGitHash(hash)) return null;

            try { File.WriteAllText(HashFilePath(directory), hash); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return ShortHash(hash);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // git 缺失或无法启动：版本显示降级为现有 hash 文件，不影响启动
            return null;
        }
    }

    /// <summary>
    /// git ls-remote 取远端 HEAD hash（走镜像）。
    /// **失败返回 null，不要返回空串**——空串会被界面当成「远端版本为空」，进而误判成「有更新」。
    /// </summary>
    public static async Task<string?> QueryRemoteHashAsync(TaskRunner runner, AppConfig config, Action<string>? onOutput = null)
    {
        var git = ToolLocator.ResolveGit(config);
        var repo = config.EnvUpdate.RepoUrl;
        if (string.IsNullOrWhiteSpace(repo)) return null;

        string? hash = null;
        var code = await runner.Run(git, $"ls-remote -- {CommandLine.Quote(MirrorPolicy.Github(repo, config.EnvUpdate.GithubMirror))} HEAD",
            PathHelpers.ExistingDirOrCurrent(config.ComfyUiDir), line => hash ??= PluginUpdateService.ParseRemoteHash(line, "HEAD"),
            ToolchainService.NonInteractiveGitEnvironment()).ConfigureAwait(false);
        if (code != 0)
        {
            onOutput?.Invoke($"      远端版本查询失败（退出码 {code}）——镜像不通 / 仓库私有 / 网络中断");
            return null;
        }

        onOutput?.Invoke($"      远端 {repo}");
        return string.IsNullOrEmpty(hash) ? null : hash;
    }

    /// <summary>未安装：shallow clone 到 ComfyUI 目录。</summary>
    public static async Task<bool> CloneAsync(TaskRunner runner, AppConfig config, Action<string>? onOutput = null)
    {
        var git = ToolLocator.ResolveGit(config);
        var repo = config.EnvUpdate.RepoUrl;
        if (string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(config.ComfyUiDir))
        {
            onOutput?.Invoke("[错误] 需先设置仓库地址与安装目录");
            return false;
        }

        var url = MirrorPolicy.Github(repo, config.EnvUpdate.GithubMirror);
        var target = Path.GetFullPath(config.ComfyUiDir);
        var parent = Path.GetDirectoryName(target);
        if (parent is null || File.Exists(target) || (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any()))
        {
            onOutput?.Invoke("[错误] 安装目录必须不存在或为空，不会覆盖已有文件");
            return false;
        }
        Directory.CreateDirectory(parent);
        var staging = Path.Combine(parent, $".comfyui-clone-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            onOutput?.Invoke("[1/2] git clone --depth 1 …");
            var code = await runner.Run(git, $"clone --depth 1 -- {CommandLine.Quote(url)} {CommandLine.Quote(staging)}",
                parent, onOutput, ToolchainService.NonInteractiveGitEnvironment()).ConfigureAwait(false);
            if (code != 0)
            {
                onOutput?.Invoke($"[错误] clone 失败（退出码 {code}）");
                return false;
            }
            if (!IsInstalled(staging))
            {
                onOutput?.Invoke("[错误] 仓库中没有 main.py，未安装到目标目录");
                return false;
            }
            var hash = await ReadHeadAsync(runner, config, staging).ConfigureAwait(false);
            runner.Token.ThrowIfCancellationRequested();
            if (Directory.Exists(target)) Directory.Delete(target); // 仅允许删除空目录。
            Directory.Move(staging, target);
            WriteHash(config, hash, onOutput);
            onOutput?.Invoke("√ 仓库安装完成");
            return true;
        }
        finally { PathHelpers.TryDeleteDirectory(staging); }
    }

    /// <summary>已安装：git 检出走 pull，否则 robocopy 覆盖。</summary>
    public static async Task<bool> UpdateAsync(TaskRunner runner, AppConfig config, bool forceOverwrite, Action<string>? onOutput = null)
    {
        var git = ToolLocator.ResolveGit(config);
        if (string.IsNullOrWhiteSpace(config.ComfyUiDir))
        {
            onOutput?.Invoke("[错误] 需先安装 ComfyUI 项目");
            return false;
        }

        if (!forceOverwrite && IsGitCheckout(config.ComfyUiDir))
        {
            onOutput?.Invoke("[策略] git 检出 → git pull --ff-only");
            var code = await runner.Run(git, "pull --ff-only", config.ComfyUiDir, onOutput,
                ToolchainService.NonInteractiveGitEnvironment()).ConfigureAwait(false);
            if (code == 0)
            {
                await WriteLocalHashAsync(runner, config, config.ComfyUiDir, onOutput).ConfigureAwait(false);
                return true;
            }
            onOutput?.Invoke($"      pull 失败（退出码 {code}），可尝试「强制覆盖更新」");
            return false;
        }

        return await RobocopyUpdateAsync(runner, config, onOutput).ConfigureAwait(false);
    }

    private static async Task<bool> RobocopyUpdateAsync(TaskRunner runner, AppConfig config, Action<string>? onOutput)
    {
        var git = ToolLocator.ResolveGit(config);
        var repo = config.EnvUpdate.RepoUrl;
        if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(config.ComfyUiDir))
        {
            onOutput?.Invoke("[错误] 需先设置仓库地址与有效的 ComfyUI 目录");
            return false;
        }
        // 仅清理本次创建的唯一目录，不预删用户可能已有的 _update_temp。
        var tempDir = Path.Combine(Path.GetTempPath(), $"comfyui-update-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            onOutput?.Invoke("[1/3] shallow clone 到临时目录 …");
            var url = MirrorPolicy.Github(repo, config.EnvUpdate.GithubMirror);
            var cloneCode = await runner.Run(git, $"clone --depth 1 -- {CommandLine.Quote(url)} {CommandLine.Quote(tempDir)}",
                config.ComfyUiDir, onOutput, ToolchainService.NonInteractiveGitEnvironment()).ConfigureAwait(false);
            if (cloneCode != 0)
            {
                onOutput?.Invoke($"[错误] clone 失败（退出码 {cloneCode}），中止覆盖");
                return false;
            }
            if (!IsInstalled(tempDir))
            {
                onOutput?.Invoke("[错误] 仓库中没有 main.py，中止覆盖");
                return false;
            }

            onOutput?.Invoke("[2/3] robocopy 覆盖 …");
            var code = await runner.Run("robocopy", RobocopyArgs(tempDir, config.ComfyUiDir), config.ComfyUiDir, onOutput)
                .ConfigureAwait(false);

            if (!IsRobocopySuccess(code))
            {
                onOutput?.Invoke($"      robocopy 失败（退出码 {code}），未写入版本号");
                return false;
            }
            var hash = await ReadHeadAsync(runner, config, tempDir).ConfigureAwait(false);
            onOutput?.Invoke($"      robocopy 成功（退出码 {code}）");
            WriteHash(config, hash, onOutput);
            onOutput?.Invoke("√ 项目覆盖更新完成（提示：可在「环境与更新」页执行「安装项目依赖」同步通用 whl 包）");
            return true;
        }
        finally { PathHelpers.TryDeleteDirectory(tempDir); }
    }

    /// <summary>robocopy 覆盖命令：/E + 排除目录/文件。</summary>
    public static string RobocopyArgs(string source, string target)
    {
        var excludeDirs = $"/XD .venv {VenvService.UpdatedEnvironmentsDirectory} python_env models output input user custom_nodes _update_temp .git";
        var excludeFiles = "/XF comfyui-user.bat .last_update_hash _pre_update_freeze.txt";
        return $"{CommandLine.Quote(source)} {CommandLine.Quote(target)} /E /XJ /SL /R:2 /W:1 {excludeDirs} {excludeFiles}";
    }

    /// <summary>robocopy 退出码 0–7 成功，≥8 失败。</summary>
    public static bool IsRobocopySuccess(int exitCode) => exitCode is >= 0 and < 8;

    /// <summary>读取指定 git 目录的 HEAD（即该目录里实际落盘的代码版本）。失败返回 null。</summary>
    private static async Task<string?> ReadHeadAsync(TaskRunner runner, AppConfig config, string gitDir)
    {
        var git = ToolLocator.ResolveGit(config);
        string? hash = null;
        var code = await runner.Run(git, "rev-parse HEAD", PathHelpers.ExistingDirOrCurrent(gitDir), line =>
        {
            var value = line.Trim();
            if (hash is null && ToolchainService.IsGitHash(value)) hash = value;
        })
            .ConfigureAwait(false);
        return code == 0 ? hash : null;
    }

    /// <summary>
    /// 用本地产物写版本号（F-04）：pull / clone / robocopy 成功后就地取 HEAD，
    /// 不再回头查远端——两步之间远端若有新提交，记录下来的就不是本地实际代码的版本。
    /// 顺带省掉一次经镜像的网络往返。
    /// </summary>
    private static async Task WriteLocalHashAsync(TaskRunner runner, AppConfig config, string gitDir, Action<string>? onOutput)
    {
        var hash = await ReadHeadAsync(runner, config, gitDir).ConfigureAwait(false);
        WriteHash(config, hash, onOutput);
    }

    /// <summary>写入版本文件；失败只警告，不阻断更新流程。</summary>
    private static void WriteHash(AppConfig config, string? hash, Action<string>? onOutput)
    {
        if (string.IsNullOrEmpty(hash))
        {
            onOutput?.Invoke("      警告：未能确定本地版本，未写入版本号");
            return;
        }
        try { File.WriteAllText(HashFilePath(config.ComfyUiDir), hash); }
        catch (IOException ex) { onOutput?.Invoke($"      警告：写入版本失败：{ex.Message}"); }
        catch (UnauthorizedAccessException ex) { onOutput?.Invoke($"      警告：写入版本失败：{ex.Message}"); }
    }

}
