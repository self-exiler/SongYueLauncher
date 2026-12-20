using System.ComponentModel;
using System.Security.Cryptography;
using AiDiagnostics.Runtime;
using ComfyUiRocmLauncher.Core.Models;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// 插件更新检测与执行（SRS FR-10 方案 C）。
/// 检测用 <c>git ls-remote</c>（只问一次远端 ref，不下载对象），并发受限、结果带 TTL 缓存；
/// 更新默认 <c>--ff-only</c>（插件目录被用户改过或分支分叉时直接失败并说明，绝不动手覆盖），
/// 显式选择「强制覆盖」才 fetch + reset --hard 丢弃本地改动。
/// </summary>
public sealed class PluginUpdateService
{
    /// <summary>检测结果（按插件路径缓存，避免每次进页面都打一遍网络）。</summary>
    public sealed record CheckResult(bool HasUpdate, string? RemoteHash, string? Error, DateTimeOffset CheckedAt);

    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);
    private readonly Dictionary<string, (PluginService.PluginInfo Plugin, CheckResult Result)> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>连接停滞时让 git 自己掐掉：低速率阈值 + 秒数（避免整页检测被一个死地址拖住）。</summary>
    private const string LowSpeedConfig = "-c http.lowSpeedLimit=1000 -c http.lowSpeedTime=15 ";

    /// <summary>解析 <c>git ls-remote</c> 输出里某个 ref 的 hash；没有命中行返回 null。</summary>
    public static string? ParseRemoteHash(string lsRemoteOutput, string refName)
    {
        foreach (var line in lsRemoteOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && string.Equals(parts[1], refName, StringComparison.Ordinal) && ToolchainService.IsGitHash(parts[0]))
                return parts[0];
        }
        return null;
    }

    /// <summary>
    /// 是否可更新：远端 hash 与本地 HEAD 完整 hash 不同即为可更新。
    /// 本地 hash 允许是截短形式（列表里就是截短显示的），按前缀比对。
    /// </summary>
    public static bool NeedsUpdate(string? localHash, string? remoteHash) =>
        !string.IsNullOrEmpty(localHash) && !string.IsNullOrEmpty(remoteHash)
        && !remoteHash.StartsWith(localHash, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 剥掉仓库地址上的镜像前缀。gh-proxy 一类镜像只代理对象下载，**不支持 git 协议里的
    /// info/refs**（真机实测：ls-remote 走镜像会一直卡到 lowSpeedTime 超时，直连毫秒级返回），
    /// 因此检测与更新一律回到真实地址；镜像只在克隆时发挥作用。
    /// </summary>
    public static string StripMirror(string url, string mirror)
    {
        if (string.IsNullOrWhiteSpace(mirror) || string.IsNullOrWhiteSpace(url)) return url;
        var prefix = mirror.TrimEnd('/') + "/";
        return url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? url[prefix.Length..] : url;
    }

    /// <summary>徽章、批量更新和重复检测共用同一份结论。路径复用、换分支或改远端都会使它失效。</summary>
    public bool HasUpdate(PluginService.PluginInfo plugin) => Cached(plugin)?.HasUpdate == true;

    private CheckResult? Cached(PluginService.PluginInfo plugin)
    {
        lock (_cache)
        {
            if (!_cache.TryGetValue(plugin.Path, out var saved)) return null;
            if (saved.Plugin.Branch == plugin.Branch && saved.Plugin.HeadHash == plugin.HeadHash &&
                saved.Plugin.RemoteUrl == plugin.RemoteUrl && DateTimeOffset.UtcNow - saved.Result.CheckedAt < CacheTtl)
                return saved.Result;
            _cache.Remove(plugin.Path);
            return null;
        }
    }

    public async Task<IReadOnlyDictionary<string, CheckResult>> CheckAllAsync(
        TaskRunner runner, AppConfig config, IReadOnlyCollection<PluginService.PluginInfo> plugins,
        Action<string, CheckResult>? onProgress = null)
    {
        var token = runner.Token;
        token.ThrowIfCancellationRequested();
        var git = ToolLocator.ResolveGit(config);
        var mirror = config.EnvUpdate.GithubMirror;
        var result = new Dictionary<string, CheckResult>(StringComparer.OrdinalIgnoreCase);
        var candidates = plugins.Where(p => p.IsDirectory && p.HasGit && !string.IsNullOrWhiteSpace(p.RemoteUrl)).ToList();
        var paths = candidates.Select(p => p.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        lock (_cache)
        {
            foreach (var stale in _cache.Keys.Where(key => !paths.Contains(key)).ToArray())
                _cache.Remove(stale);
        }

        await Parallel.ForEachAsync(candidates, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
            async (plugin, ct) =>
            {
                var check = Cached(plugin) ?? await CheckOneSafelyAsync(runner, git, plugin, mirror).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                lock (_cache)
                {
                    if (check.Error is null) _cache[plugin.Path] = (plugin, check);
                    result[plugin.Path] = check;
                }
                onProgress?.Invoke(plugin.Name, check);
            }).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// 单个插件的进程启动、路径或输出回调失败只降级为该插件的检测错误。
    /// 扫描后目录被移动/删除并不罕见，不能让一个插件中止整页并发检测。
    /// </summary>
    private static async Task<CheckResult> CheckOneSafelyAsync(
        TaskRunner runner, string git, PluginService.PluginInfo plugin, string mirror)
    {
        try
        {
            return await CheckOneAsync(runner, git, plugin, mirror).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw; // 用户取消整批检测，不能伪装成单插件失败。
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return new CheckResult(false, null, $"无法检测插件：{ex.Message}", DateTimeOffset.UtcNow);
        }
    }

    private static async Task<CheckResult> CheckOneAsync(
        TaskRunner runner, string git, PluginService.PluginInfo plugin, string mirror)
    {
        if (!Directory.Exists(plugin.Path))
            return new CheckResult(false, null, "插件目录已不存在，请刷新列表", DateTimeOffset.UtcNow);
        var branch = plugin.Branch;
        if (string.IsNullOrEmpty(branch))
            return new CheckResult(false, null, "无法读取本地分支", DateTimeOffset.UtcNow);
        if (branch == "(detached)")
            return new CheckResult(false, null, "游离 HEAD（detached），跳过检测", DateTimeOffset.UtcNow);

        var url = StripMirror(plugin.RemoteUrl ?? "", mirror);
        var refName = "refs/heads/" + branch;
        var args = LowSpeedConfig + $"ls-remote -- {CommandLine.Quote(url)} {CommandLine.Quote(refName)}";
        string? remote = null;
        string? firstLine = null;
        var code = await runner.Run(git, args, plugin.Path, line =>
        {
            remote ??= ParseRemoteHash(line, refName);
            if (firstLine is null && !string.IsNullOrWhiteSpace(line)) firstLine = line[..Math.Min(line.Length, 1024)].Trim();
        }, ToolchainService.NonInteractiveGitEnvironment())
            .ConfigureAwait(false);

        if (code != 0)
            return new CheckResult(false, null, firstLine ?? $"ls-remote 退出码 {code}", DateTimeOffset.UtcNow);

        if (remote is null)
            return new CheckResult(false, null, $"远端没有分支 {branch}", DateTimeOffset.UtcNow);

        return new CheckResult(NeedsUpdate(plugin.HeadHash, remote), remote, null, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// 更新单个插件。默认快进（<c>pull --ff-only</c>）；<paramref name="force"/> 时改为 fetch + <c>reset --hard</c>，
    /// 这会丢弃插件目录里的本地改动——调用方必须在弹窗里说清楚。
    /// 更新后若 requirements.txt 内容变了且 <paramref name="reinstallDeps"/> 为真，自动重装依赖。
    /// </summary>
    public async Task<PluginOperationResult> UpdateAsync(
        TaskRunner runner, AppConfig config, PluginService.PluginInfo plugin, bool force,
        bool reinstallDeps, Action<string>? onOutput = null)
    {
        var git = ToolLocator.FindGit(config);
        if (git is null || !plugin.IsDirectory || !plugin.HasGit)
        {
            onOutput?.Invoke($"[错误] 「{plugin.Name}」不是可更新的 git 插件");
            return PluginOperationResult.Failed;
        }

        var head = PluginService.ReadGitHead(plugin.Path);
        var branch = head?.Branch;
        if (head is null || string.IsNullOrEmpty(branch) || branch == "(detached)")
        {
            onOutput?.Invoke($"[跳过] 「{plugin.Name}」处于游离 HEAD，先切回分支再更新");
            return PluginOperationResult.Failed;
        }

        PluginOperationResult ChangedRepository()
        {
            lock (_cache) _cache.Remove(plugin.Path);
            onOutput?.Invoke($"[跳过] 「{plugin.Name}」仓库已变化，请重新检测更新");
            return PluginOperationResult.Failed;
        }

        if (head.Value != (plugin.Branch, plugin.HeadHash, plugin.RemoteUrl)) return ChangedRepository();
        var before = reinstallDeps ? RequirementsFingerprint(plugin.Path) : null;
        var from = Short(head.Value.HeadHash);
        var url = StripMirror(head.Value.RemoteUrl ?? "", config.EnvUpdate.GithubMirror);
        if (!await FetchAsync(runner, git, plugin, url, branch, onOutput).ConfigureAwait(false))
            return PluginOperationResult.Failed;

        // fetch 期间用户可能切换分支或移动插件。提交操作必须仍指向确认时的仓库。
        if (PluginService.ReadGitHead(plugin.Path) != head) return ChangedRepository();
        var applied = force
            ? await ResetHardAsync(runner, git, plugin, onOutput).ConfigureAwait(false)
            : await FastForwardAsync(runner, git, plugin, onOutput).ConfigureAwait(false);
        if (!applied) return PluginOperationResult.Failed;

        lock (_cache) _cache.Remove(plugin.Path);
        onOutput?.Invoke($"√ 「{plugin.Name}」已更新：{from} → {Short(PluginService.ReadGitHead(plugin.Path)?.HeadHash)}");

        if (reinstallDeps && RequirementsFingerprint(plugin.Path) != before)
        {
            onOutput?.Invoke($"[依赖] requirements.txt 已变化，重装依赖…");
            return await PluginInstallService.CompleteDependenciesAsync(runner, config, plugin.Path, onOutput).ConfigureAwait(false);
        }
        else if (reinstallDeps)
        {
            onOutput?.Invoke($"[依赖] requirements.txt 未变化，跳过重装");
        }
        return PluginOperationResult.Completed;
    }

    private static Dictionary<string, string> GitEnvironment(string path)
    {
        // 目录被移动时让 git 失败，不允许回退到启动器当前目录或父级仓库。
        var env = ToolchainService.NonInteractiveGitEnvironment();
        env["GIT_WORK_TREE"] = Path.GetFullPath(path);
        env["GIT_DIR"] = Path.Combine(env["GIT_WORK_TREE"], ".git");
        return env;
    }

    /// <summary>
    /// 显式带地址 fetch：不走 origin（origin 可能是克隆时留下的镜像地址，而镜像不支持 git 协议），
    /// 结果落在 refs/remotes/__launcher/fetch，由后续 merge / reset 决定要不要动工作区。
    /// </summary>
    private static async Task<bool> FetchAsync(
        TaskRunner runner, string git, PluginService.PluginInfo plugin, string url, string branch, Action<string>? onOutput)
    {
        if (string.IsNullOrEmpty(url))
        {
            onOutput?.Invoke($"[跳过] 「{plugin.Name}」没有远端地址（本地仓库），无法更新");
            return false;
        }

        // refspec 整体加引号：前导 + 必须和 refspec 同属一个参数，分开引会被 git 拆成两个词
        var refspec = "+refs/heads/" + branch + ":refs/remotes/__launcher/fetch";
        var args = LowSpeedConfig + $"fetch --prune -- {CommandLine.Quote(url)} {CommandLine.Quote(refspec)}";
        var code = await runner.Run(git, args, plugin.Path, onOutput, GitEnvironment(plugin.Path))
            .ConfigureAwait(false);
        if (code != 0) onOutput?.Invoke($"[错误] 「{plugin.Name}」fetch 失败（退出码 {code}）");
        return code == 0;
    }

    /// <summary>快进：本地有改动或分支已分叉时 git 拒绝，不动用户文件。</summary>
    private static Task<bool> FastForwardAsync(TaskRunner runner, string git, PluginService.PluginInfo plugin, Action<string>? onOutput) =>
        ApplyFetchedRefAsync(runner, git, plugin, "merge --ff-only refs/remotes/__launcher/fetch",
            $"快进失败（插件目录被本地改过，或分支已分叉）。确认要丢弃本地改动，用「强制覆盖」。", false, onOutput);

    /// <summary>强制覆盖会丢弃本地改动；调用前必须由用户确认。</summary>
    private static Task<bool> ResetHardAsync(TaskRunner runner, string git, PluginService.PluginInfo plugin, Action<string>? onOutput) =>
        ApplyFetchedRefAsync(runner, git, plugin, "reset --hard refs/remotes/__launcher/fetch",
            "强制覆盖失败", true, onOutput);

    private static async Task<bool> ApplyFetchedRefAsync(
        TaskRunner runner, string git, PluginService.PluginInfo plugin, string command, string failure,
        bool includeExitCode, Action<string>? onOutput)
    {
        var code = await runner.Run(git, command, plugin.Path, onOutput, GitEnvironment(plugin.Path)).ConfigureAwait(false);
        if (code != 0)
        {
            var exitCode = includeExitCode ? $"（退出码 {code}）" : string.Empty;
            onOutput?.Invoke($"[错误] 「{plugin.Name}」{failure}{exitCode}");
        }
        return code == 0;
    }

    /// <summary>requirements.txt 内容指纹；文件不存在返回 null（用于判断更新后要不要重装依赖）。</summary>
    private static string? RequirementsFingerprint(string pluginDir)
    {
        var file = Path.Combine(pluginDir, "requirements.txt");
        try
        {
            if (!File.Exists(file)) return null;
            using var stream = File.OpenRead(file);
            return Convert.ToHexString(SHA1.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? Short(string? hash) => hash is { Length: > 7 } h ? h[..7] : hash;

}
