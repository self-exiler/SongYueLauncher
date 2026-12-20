using AiDiagnostics.Runtime;
using ComfyUiRocmLauncher.Core.Models;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>代码落盘后依赖仍可能失败。此时保留插件并提示用户，避免将半完成计入成功数。</summary>
public enum PluginOperationResult { Failed, DependenciesFailed, Completed }

/// <summary>
/// 插件安装（SRS FR-10 方案 B）：git clone 到 custom_nodes/&lt;仓库名&gt; + 自动装依赖。
/// 纯解析函数（地址净化 / 镜像 / 目录名）与执行分离，前者可单测、后者走 TaskRunner 单任务槽。
/// </summary>
public static class PluginInstallService
{
    /// <summary>可作为插件仓库的地址：http(s) 或 ssh 形式的 git URL。</summary>
    public static bool IsClonableUrl(string url)
    {
        var u = url.Trim();
        if (u.Length == 0 || u.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) return false;
        if (Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" or "ssh")
            return uri.Host.Length > 0;
        return System.Text.RegularExpressions.Regex.IsMatch(u, @"^[A-Za-z0-9._-]+@[A-Za-z0-9._-]+:.+$");
    }

    /// <summary>
    /// 从仓库地址取本地目录名：末段去 `.git`，非法字符与点号结尾一律清洗。
    /// ssh 形式（git@host:author/repo.git）与 https 形式同样处理。
    /// </summary>
    public static string RepoName(string url)
    {
        var u = url.Trim().TrimEnd('/', '\\');
        if (Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" or "ssh")
            u = uri.AbsolutePath.TrimEnd('/');
        else if (u.Contains('@') && u.IndexOf(':') is var colon && colon >= 0)
            u = u[(colon + 1)..];
        var slash = Math.Max(u.LastIndexOf('/'), u.LastIndexOf('\\'));
        var name = slash >= 0 ? u[(slash + 1)..] : u;
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) name = name[..^4];

        // 分隔符已由取末段排除，这里只处理其余非法字符与保留名；净化后为空则回退 plugin
        foreach (var bad in Path.GetInvalidFileNameChars()) name = name.Replace(bad, '_');
        name = name.TrimEnd('.', ' ');
        if (string.IsNullOrEmpty(name) || name is "." or "..") return "plugin";
        var stem = name.Split('.')[0];
        if (System.Text.RegularExpressions.Regex.IsMatch(stem, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)) name = "_" + name;
        return name;
    }

    /// <summary>GitHub 镜像只作用于 github.com 地址（三分法：其他站点直连，不套前缀）。</summary>
    public static string ApplyMirror(string url, string mirror) =>
        MirrorPolicy.Github(url, mirror);

    /// <summary>
    /// 安装一个插件：校验 → clone（浅克隆 → 完整克隆，始终验证 TLS）→ 结构提示 → 装依赖。
    /// 只在克隆完成后移入目标位置；失败或取消仅清理本次的临时目录，不动已有插件。
    /// </summary>
    public static async Task<PluginOperationResult> InstallAsync(
        TaskRunner runner, AppConfig config, string url, bool installDeps, Action<string>? onOutput = null)
    {
        url = url.Trim();
        if (!IsClonableUrl(url))
        {
            onOutput?.Invoke("[错误] 地址无效：请粘贴 https:// 开头的仓库地址（或 git@host:author/repo.git）");
            return PluginOperationResult.Failed;
        }

        var comfyDir = config.ComfyUiDir;
        if (string.IsNullOrWhiteSpace(comfyDir) || !Directory.Exists(comfyDir))
        {
            onOutput?.Invoke("[错误] ComfyUI 目录不存在，请先在主页「路径设置」中填写");
            return PluginOperationResult.Failed;
        }

        var git = ToolLocator.FindGit(config);
        if (git is null)
        {
            onOutput?.Invoke("[错误] 未找到 git，请先在「环境与更新」页安装（winget install Git.Git）");
            return PluginOperationResult.Failed;
        }

        var target = Path.Combine(PluginService.CustomNodesDir(config), RepoName(url));
        if (Directory.Exists(target) || File.Exists(target) || Directory.Exists(target + ".disabled") || File.Exists(target + ".disabled"))
        {
            onOutput?.Invoke($"[错误] 插件目录已存在：{target}\n       如需重装，请先在插件列表里卸载（或禁用后由「卸载备份」清理）");
            return PluginOperationResult.Failed;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var cloneUrl = ApplyMirror(url, config.EnvUpdate.GithubMirror);
        if (cloneUrl != url)
            onOutput?.Invoke($"[i] 走 GitHub 镜像：{cloneUrl}");

        var staging = target + $".install-{Guid.NewGuid():N}.disabled";
        Directory.CreateDirectory(staging);
        try
        {
            if (!await CloneWithFallbackAsync(runner, git, cloneUrl, staging, onOutput).ConfigureAwait(false)) return PluginOperationResult.Failed;
            if (cloneUrl != url)
            {
                onOutput?.Invoke($"[i] 还原 origin 为真实地址：{url}");
                var code = await runner.Run(git, $"remote set-url origin {CommandLine.Quote(url)}", staging, onOutput).ConfigureAwait(false);
                if (code != 0) onOutput?.Invoke($"[警告] origin 还原失败（退出码 {code}）");
            }
            runner.Token.ThrowIfCancellationRequested();
            if (Directory.Exists(target + ".disabled") || File.Exists(target + ".disabled"))
                throw new IOException("安装期间出现同名禁用插件，未覆盖它。");
            Directory.Move(staging, target); // 已有同名文件/目录时由系统拒绝，不覆盖。
        }
        finally { PathHelpers.TryDeleteDirectory(staging); }

        if (!LooksLikePlugin(target))
            onOutput?.Invoke("[警告] 目录里没有 __init__.py / 顶层 .py / src，可能不是 ComfyUI 插件；已保留，若启动报错请在列表里禁用或卸载");

        if (!installDeps)
        {
            onOutput?.Invoke("√ 安装完成（已跳过依赖安装）");
            return PluginOperationResult.Completed;
        }

        var result = await CompleteDependenciesAsync(runner, config, target, onOutput).ConfigureAwait(false);
        if (result == PluginOperationResult.Completed) onOutput?.Invoke("√ 安装完成，重启 ComfyUI 后生效");
        return result;
    }

    internal static async Task<PluginOperationResult> CompleteDependenciesAsync(
        TaskRunner runner, AppConfig config, string directory, Action<string>? onOutput)
    {
        PluginOperationResult Failed()
        {
            onOutput?.Invoke("[警告] 代码已就位，但依赖安装失败，节点可能无法加载。");
            return PluginOperationResult.DependenciesFailed;
        }

        try
        {
            var requirements = Path.Combine(directory, "requirements.txt");
            var installScript = Path.Combine(directory, "install.py");
            if (File.Exists(requirements))
            {
                var uv = ToolLocator.FindUv(config);
                if (uv is null)
                {
                    onOutput?.Invoke("[错误] 未找到 uv，无法安装依赖（依赖清单：requirements.txt）");
                    return Failed();
                }
                if (!File.Exists(config.PythonExe))
                {
                    onOutput?.Invoke("[错误] Python 解释器不存在，请先创建环境或检查手动路径");
                    return Failed();
                }

                onOutput?.Invoke($"[依赖] uv pip install -r requirements.txt …（{Path.GetFileName(directory)}）");
                var args = $"pip install -r {CommandLine.Quote(requirements)} " +
                    $"--python {CommandLine.Quote(config.PythonExe)} " +
                    MirrorPolicy.PypiIndexArg(config.EnvUpdate.PypiMirror);
                var code = await runner.Run(uv, args, PathHelpers.ExistingDirOrCurrent(config.ComfyUiDir), onOutput)
                    .ConfigureAwait(false);
                if (code != 0)
                {
                    onOutput?.Invoke($"[错误] 依赖安装失败（退出码 {code}）");
                    return Failed();
                }
                return PluginOperationResult.Completed;
            }

            if (File.Exists(installScript))
            {
                if (!File.Exists(config.PythonExe))
                {
                    onOutput?.Invoke("[错误] 插件自带 install.py，但 Python 解释器不可用");
                    return Failed();
                }
                onOutput?.Invoke($"[依赖] python install.py …（{Path.GetFileName(directory)}）");
                var code = await runner.Run(config.PythonExe, CommandLine.Quote(installScript), directory, onOutput)
                    .ConfigureAwait(false);
                if (code != 0)
                {
                    onOutput?.Invoke($"[错误] install.py 执行失败（退出码 {code}）");
                    return Failed();
                }
                return PluginOperationResult.Completed;
            }

            onOutput?.Invoke("[依赖] 无 requirements.txt / install.py，跳过");
            return PluginOperationResult.Completed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or InvalidOperationException)
        {
            onOutput?.Invoke("[错误] " + ex.Message);
            return Failed();
        }
    }

    /// <summary>
    /// 浅克隆失败后尝试完整克隆；不会以关闭 SSL 校验的方式降级安全性。
    /// LFS 一律跳过拉取（GIT_LFS_SKIP_SMUDGE=1）：插件仓库里的示例模型动辄数 GB，加载并不需要它们。
    /// </summary>
    private static async Task<bool> CloneWithFallbackAsync(
        TaskRunner runner, string git, string url, string target, Action<string>? onOutput)
    {
        var env = ToolchainService.NonInteractiveGitEnvironment();
        env["GIT_LFS_SKIP_SMUDGE"] = "1";
        var quotedUrl = CommandLine.Quote(url);
        var quotedTarget = CommandLine.Quote(target);
        var attempts = new (string Label, string Args)[]
        {
            ("浅克隆 --depth 1", $"clone --depth 1 -- {quotedUrl} {quotedTarget}"),
            ("完整克隆", $"clone -- {quotedUrl} {quotedTarget}"),
        };

        var workDir = Path.GetDirectoryName(target)!;
        for (var i = 0; i < attempts.Length; i++)
        {
            var (label, args) = attempts[i];
            onOutput?.Invoke($"[{i + 1}/{attempts.Length}] git clone {label} …");
            runner.Token.ThrowIfCancellationRequested();
            if (Directory.Exists(target)) PathHelpers.DeleteDirectoryTree(target);
            try
            {
                var code = await runner.Run(git, args, workDir, onOutput, env).ConfigureAwait(false);
                if (code == 0 && Directory.Exists(target)) return true;
                onOutput?.Invoke($"      退出码 {code}");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
            {
                onOutput?.Invoke($"      无法执行：{ex.Message}");
            }

            if (i < attempts.Length - 1) onOutput?.Invoke("      失败，换下一种方式重试…");
        }

        onOutput?.Invoke("[错误] 两种克隆方式都失败：请检查地址、网络、证书或 GitHub 镜像设置；不会自动跳过 SSL 校验");
        return false;
    }

    private static bool LooksLikePlugin(string dir)
    {
        try
        {
            if (File.Exists(Path.Combine(dir, "__init__.py"))) return true;
            if (Directory.Exists(Path.Combine(dir, "src"))) return true;
            return Directory.EnumerateFiles(dir, "*.py").Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

}
