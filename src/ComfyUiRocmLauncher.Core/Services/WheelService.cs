using System.ComponentModel;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiDiagnostics.Runtime;
using ComfyUiRocmLauncher.Core.Models;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// 轮子与包管理（SRS FR-8.5–8.7）：torch nightly 更新（并行环境验收 + 离线切回）、
/// 专用轮子批量安装与更新、项目依赖同步、通用 PyPI 包增删。
/// AMD 源永远直连；PyPI 操作适用 PyPI 镜像。
/// </summary>
public static class WheelService
{
    public const string RocmNightlyIndexUrl = "https://nightly.repo.amd.com/rocm/whl-next/";

    public static string LegacyStagingIndexUrl(string arch) =>
        $"https://rocm.nightlies.amd.com/v2-staging/{arch}-dcgpu/";

    /// <summary>torch 系索引（FR-8.5）：gfx942 / gfx950 走 v2-staging，其余走 nightly。</summary>
    public static string TorchIndexUrl(string arch) =>
        arch is "gfx942" or "gfx950" ? LegacyStagingIndexUrl(arch) : RocmNightlyIndexUrl;

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ComfyUiRocmLauncher");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    /// <summary>按 arch 组装 torch 安装命令（FR-8.5，AMD 源直连）。gfx1250/gfx115x 无可用构建。</summary>
    public static string BuildTorchInstallArgs(string arch, string pythonArg) => arch switch
    {
        "gfx942" or "gfx950" =>
            $"pip install \"rocm[devel,libraries]\" torch torchvision torchaudio --pre --index-url {TorchIndexUrl(arch)} {pythonArg}",
        "gfx1250" or "gfx115x" =>
            throw new NotSupportedException($"arch {arch} 暂无可用 PyTorch 构建"),
        _ when Regex.IsMatch(arch, @"\Agfx[0-9a-f]+\z") =>
            $"pip install \"torch[device-{arch}]\" \"torchvision[device-{arch}]\" torchaudio \"rocm[devel]\" --pre --index-url {TorchIndexUrl(arch)} {pythonArg}",
        _ => throw new NotSupportedException($"不支持的 GPU 架构：{arch}"),
    };

    /// <summary>
    /// 从 release 资产中选 whl：assetMatch 命中优先。
    /// 指定了 assetMatch 却没有命中时**必须返回 null**——release 里常混有 Linux 轮
    /// （如 ROCm/aiter 只发 manylinux），退回任意轮会把必然装失败的 Linux 包丢给 uv。
    /// assetMatch 为 null 时才允许取第一个 whl（清单作者确认该仓库全资产可用）。
    /// </summary>
    public static string? SelectReleaseAsset(IEnumerable<(string Name, string Url)> assets, string? assetMatch)
    {
        var whls = assets.Where(a => a.Name.EndsWith(".whl", StringComparison.OrdinalIgnoreCase)).ToList();
        if (assetMatch is not null)
            return whls.FirstOrDefault(a => a.Name.Contains(assetMatch, StringComparison.OrdinalIgnoreCase)).Url;
        return whls.FirstOrDefault().Url;
    }

    /// <summary>解析 GitHub releases API 响应中的 assets[].name / browser_download_url。</summary>
    public static IReadOnlyList<(string Name, string Url)> ParseReleaseAssets(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("assets", out var assets) ||
            assets.ValueKind != JsonValueKind.Array)
            return Array.Empty<(string, string)>();

        var list = new List<(string, string)>();
        foreach (var a in assets.EnumerateArray())
        {
            if (a.ValueKind != JsonValueKind.Object) continue;
            var name = a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            var url = a.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            if (name is not null && url is not null) list.Add((name, url));
        }
        return list;
    }

    /// <summary>
    /// 查询仓库 release 的 whl 直链；API 直连，镜像前缀由调用方作用于资产 URL。
    /// tag 为空走 releases/latest，钉死 tag 时走 releases/tags/{tag}（上游 latest 未必可用，见清单注释）。
    /// </summary>
    public static async Task<string?> FetchLatestWheelUrlAsync(string ghRepo, string? assetMatch, CancellationToken ct, string? tag = null)
    {
        if (!WheelArchRule.IsGitHubRepository(ghRepo))
            throw new ArgumentException("GitHub 仓库须使用 owner/repo 格式。", nameof(ghRepo));
        var endpoint = string.IsNullOrEmpty(tag) ? "releases/latest" : $"releases/tags/{Uri.EscapeDataString(tag)}";
        using var resp = await Http
            .GetAsync($"https://api.github.com/repos/{ghRepo}/{endpoint}", ct)
            .ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return SelectReleaseAsset(ParseReleaseAssets(json), assetMatch);
    }

    // 专用轮子和通用依赖可能跨多条命令。固定解释器和镜像，避免在同一次操作中切换环境。
    private static AppConfig PackageTarget(AppConfig config) => new()
    {
        ComfyUiDir = config.ComfyUiDir,
        PythonExe = config.PythonExe,
        UvExe = ToolLocator.ResolveUv(config),
        EnvUpdate = new() { GithubMirror = config.EnvUpdate.GithubMirror, PypiMirror = config.EnvUpdate.PypiMirror },
    };

    private static string PythonArg(AppConfig config) => $"--python {CommandLine.Quote(config.PythonExe)}";
    private static string PypiIndex(AppConfig config) => MirrorPolicy.PypiIndexArg(config.EnvUpdate.PypiMirror);

    /// <summary>
    /// 用 uv 跑一条 pip 子命令：统一解析 uv 路径、以 ComfyUI 目录为工作目录、输出转给回调。
    /// 所有 pip 操作都必须经这里——散着写会让「工作目录该不该存在」「uv 从哪来」各自判断一遍。
    /// </summary>
    private static Task<int> RunUvAsync(TaskRunner runner, AppConfig config, string pipArgs, Action<string>? onOutput) =>
        runner.Run(
            ToolLocator.ResolveUv(config),
            pipArgs,
            PathHelpers.ExistingDirOrCurrent(config.ComfyUiDir),
            onOutput);

    /// <summary>同上，但收集输出行（freeze / list 这类要解析结果的操作）。</summary>
    private static async Task<IReadOnlyList<string>> RunUvCaptureAsync(TaskRunner runner, AppConfig config, string pipArgs)
    {
        var token = runner.Token;
        var (code, stdout, stderr) = await ProcessRunner.RunCapturedAsync(ToolLocator.ResolveUv(config), pipArgs,
            PathHelpers.ExistingDirOrCurrent(config.ComfyUiDir), Timeout.Infinite, cancellationToken: token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (code != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            throw new InvalidOperationException($"uv {pipArgs} 失败（退出码 {code}）：{detail[..Math.Min(detail.Length, 2048)]}");
        }
        // 只解析 stdout；stderr 的成功警告不是 freeze/list 的数据，并且捕获本身有容量上限。
        return stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>pip freeze → name/version 字典（name 规范化小写）。</summary>
    public static Dictionary<string, string> ParseFreeze(IEnumerable<string> lines)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var m = Regex.Match(line, @"^(?<name>[A-Za-z0-9._-]+)\s*==\s*(?<ver>[^;\s]+)");
            if (m.Success) map[m.Groups["name"].Value] = m.Groups["ver"].Value;
        }
        return map;
    }

    /// <summary>对比前后 freeze，输出 "pkg: old -> new"。</summary>
    public static IReadOnlyList<string> DiffPackages(
        IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
    {
        var result = new List<string>();
        foreach (var kv in after)
        {
            if (before.TryGetValue(kv.Key, out var old))
            {
                if (old != kv.Value) result.Add($"{kv.Key}: {old} -> {kv.Value}");
            }
            else result.Add($"{kv.Key}: 未安装 -> {kv.Value}");
        }
        foreach (var kv in before)
            if (!after.ContainsKey(kv.Key)) result.Add($"{kv.Key}: {kv.Value} -> 已移除");
        return result;
    }

    private static async Task<Dictionary<string, string>> InstalledVersionsAsync(TaskRunner runner, AppConfig config)
    {
        // list --format freeze 对 URL 和 editable 安装也输出 name==version，适合作为约束和差异报告。
        var lines = await RunUvCaptureAsync(runner, config, $"pip list --format freeze {PythonArg(config)}").ConfigureAwait(false);
        return ParseFreeze(lines);
    }

    /// <summary>在独立 venv 安装和验收；只在成功时切换解释器，旧环境不卸载、不移动。</summary>
    public static async Task<bool> TorchUpdateAsync(TaskRunner runner, AppConfig config, ArchInfo arch,
        Action<string>? onOutput = null, ConfigService? store = null)
    {
        if (!arch.Known || !arch.IsAvailable || arch.Arch is null)
        {
            onOutput?.Invoke("[错误] 未识别 GPU 架构或该架构暂无可用构建");
            return false;
        }

        var originalPython = config.PythonExe;
        var project = config.ComfyUiDir;
        if (!VenvService.IsVenvPython(originalPython) || !Directory.Exists(project))
        {
            onOutput?.Invoke("[错误] 项目目录或当前虚拟环境未就绪");
            return false;
        }

        var parent = Path.Combine(Path.GetFullPath(project), VenvService.UpdatedEnvironmentsDirectory);
        var candidateDir = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        var candidatePython = VenvService.PythonIn(candidateDir);
        var candidate = new AppConfig
        {
            ComfyUiDir = project,
            PythonExe = candidatePython,
            UvExe = ToolLocator.ResolveUv(config),
            CustomEnvVars = VenvService.RebaseRocmPaths(config, candidatePython),
            EnvUpdate = new() { PypiMirror = config.EnvUpdate.PypiMirror },
        };
        var installArgs = BuildTorchInstallArgs(arch.Arch, PythonArg(candidate));
        var originalEnv = AppConfig.NormalizeEnvVars(config.CustomEnvVars);
        var token = runner.Token;

        onOutput?.Invoke("[1/5] 读取当前包清单（不修改旧环境）…");
        var input = Path.Combine(candidateDir, "retained-requirements.txt");
        var pins = Path.Combine(candidateDir, "retained-constraints.txt");
        var activated = false;
        var ownsCandidate = false;

        // 后台只操作独立环境。回到调用方上下文后重新核对验收输入，再提交解释器。
        async Task<bool> PrepareAsync()
        {
            var before = await RunUvCaptureAsync(runner, candidate, $"pip freeze --python {CommandLine.Quote(originalPython)}")
                .ConfigureAwait(false);
            var retained = before.Where(line => !string.IsNullOrWhiteSpace(line) && !line.TrimStart().StartsWith('#') &&
                !RequirementsFilter.IsProtected(line)).ToArray();
            token.ThrowIfCancellationRequested();
            var directory = Directory.CreateDirectory(parent);
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException($"更新环境目录不能是链接：{parent}");
            ownsCandidate = true;
            onOutput?.Invoke("[2/5] 用当前 Python 创建独立环境 …");
            var code = await RunUvAsync(runner, candidate,
                $"venv --no-project --no-config --no-python-downloads --python {CommandLine.Quote(originalPython)} {CommandLine.Quote(candidateDir)}",
                onOutput).ConfigureAwait(false);
            if (code != 0) return UpdateFailed("创建独立环境", code, onOutput);
            if (!VenvService.IsVenvPython(candidatePython))
                throw new InvalidOperationException("uv 返回成功，但未找到新环境的解释器；当前环境未改动。");

            onOutput?.Invoke("[3/5] 恢复通用包的原版本与来源（不解析 ROCm 依赖）…");
            var constraints = string.Empty;
            if (retained.Length != 0)
            {
                File.WriteAllLines(input, retained);
                code = await RunUvAsync(runner, candidate,
                    $"pip install --no-deps --link-mode copy -r {CommandLine.Quote(input)} {PypiIndex(candidate)}{PythonArg(candidate)}",
                    onOutput).ConfigureAwait(false);
                if (code != 0) return UpdateFailed("恢复通用包", code, onOutput);
                var restored = await InstalledVersionsAsync(runner, candidate).ConfigureAwait(false);
                constraints = WriteConstraints(pins, restored.Where(kv => !RequirementsFilter.IsProtected(kv.Key)));
            }

            onOutput?.Invoke("[4/5] 联合解析并安装 ROCm SDK / PyTorch（AMD 源直连）…");
            code = await RunUvAsync(runner, candidate, $"{installArgs} --link-mode copy{constraints}", onOutput).ConfigureAwait(false);
            if (code != 0) return UpdateFailed("安装 ROCm / PyTorch", code, onOutput);

            onOutput?.Invoke("[5/5] 验证依赖、SDK 版本、hipcc 与目标 GPU 运算 …");
            code = await RunUvAsync(runner, candidate, $"pip check {PythonArg(candidate)}", onOutput).ConfigureAwait(false);
            if (code != 0) return UpdateFailed("uv pip check", code, onOutput);
            code = await RocmRuntimeService.VerifyAsync(runner, candidate, arch, onOutput).ConfigureAwait(false);
            if (code != 0) return UpdateFailed("SDK / GPU 验收", code, onOutput);

            return true;
        }

        try
        {
            if (!await PrepareAsync()) return false;
            token.ThrowIfCancellationRequested();
            if (!SamePath(project, config.ComfyUiDir) || !SamePath(originalPython, config.PythonExe))
            {
                onOutput?.Invoke("[错误] 当前项目或解释器已变更，未切换环境");
                return false;
            }
            if (originalEnv.Count != config.CustomEnvVars.Count ||
                originalEnv.Any(item => !config.CustomEnvVars.TryGetValue(item.Key, out var value) || value != item.Value))
            {
                onOutput?.Invoke("[错误] 验收期间环境变量已变更，未切换环境");
                return false;
            }
            VenvService.UseInterpreter(config, candidatePython, store, new(project, candidatePython, originalPython));
            activated = true;
            onOutput?.Invoke($"√ 已切换到通过验收的环境：{candidatePython}");
            onOutput?.Invoke($"  更新前环境保留，可离线切回：{originalPython}");
            return true;
        }
        finally
        {
            if (activated)
            {
                TryDeleteFile(input);
                TryDeleteFile(pins);
            }
            else if (ownsCandidate) PathHelpers.TryDeleteDirectory(candidateDir);
        }
    }

    private static bool UpdateFailed(string step, int code, Action<string>? onOutput)
    {
        onOutput?.Invoke($"[错误] {step}失败（退出码 {code}）；当前环境未改动");
        return false;
    }

    public static bool CanRollback(AppConfig config) =>
        config.EnvUpdate.RocmRollback is { } previous && SamePath(config.ComfyUiDir, previous.ComfyUiDir) &&
        SamePath(config.PythonExe, previous.UpdatedPythonExe) && VenvService.IsVenvPython(previous.PreviousPythonExe);

    public static bool TryRollback(AppConfig config, Action<string>? onOutput = null, ConfigService? store = null)
    {
        if (!CanRollback(config))
        {
            onOutput?.Invoke("[错误] 当前项目没有可切回的更新前环境");
            return false;
        }
        VenvService.UseInterpreter(config, config.EnvUpdate.RocmRollback!.PreviousPythonExe, store);
        onOutput?.Invoke($"√ 已切回更新前环境：{config.PythonExe}");
        return true;
    }

    private static bool SamePath(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string WriteConstraints(string path, IEnumerable<KeyValuePair<string, string>> versions)
    {
        var pins = versions.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => $"{kv.Key}=={kv.Value}").ToArray();
        if (pins.Length == 0) return string.Empty;
        File.WriteAllLines(path, pins);
        return $" --constraint {CommandLine.Quote(path)}";
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>按清单顺序执行选中的专用轮子，共用同一个环境任务槽。</summary>
    public static async Task<(int Succeeded, int Skipped, int Failed)> InstallSpecialWheelsAsync(
        TaskRunner runner, AppConfig config, string? arch, IReadOnlyList<WheelCatalogEntry> entries, bool update,
        Action<string>? onOutput = null)
    {
        var token = runner.Token;
        token.ThrowIfCancellationRequested();
        if (!VenvService.IsVenvPython(config.PythonExe))
            throw new InvalidOperationException("venv 未就绪，请先创建 .venv 并确认 Python 解释器路径。");

        // 用户可切换页面修改路径或镜像；同一批任务始终使用发起时的环境。
        var batchConfig = PackageTarget(config);
        var upgrade = update ? "--upgrade " : string.Empty;
        var commonArgs = PypiIndex(batchConfig) + PythonArg(batchConfig);
        var succeeded = 0;
        var skipped = 0;
        var failed = 0;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            var rule = entry.ResolveFor(arch);
            if (rule is null)
            {
                var architecture = arch ?? "未识别";
                onOutput?.Invoke($"[跳过] {entry.DisplayName}：当前架构（{architecture}）无可用构建。");
                skipped++;
                continue;
            }

            onOutput?.Invoke($"[轮子] {entry.DisplayName}");
            try
            {
                if (!rule.HasValidSource()) throw new InvalidOperationException("轮子安装来源无效。");

                var target = rule.Spec?.Trim();
                if (rule.GhRepo is { } repo)
                {
                    target = await FetchLatestWheelUrlAsync(repo, rule.AssetMatch, token, rule.Tag)
                        .ConfigureAwait(false);
                    if (target is null)
                    {
                        onOutput?.Invoke($"[跳过] {entry.DisplayName}：{repo} 的 Release 中没有匹配的 .whl。");
                        skipped++;
                        continue;
                    }
                    if (!Uri.TryCreate(target, UriKind.Absolute, out var asset) || asset.Scheme is not ("https" or "http"))
                        throw new InvalidOperationException("GitHub Release 返回了无效的下载地址。");
                    if (rule.UseGhMirror) target = MirrorPolicy.Github(target, batchConfig.EnvUpdate.GithubMirror);
                }

                var reinstall = entry.ForceReinstall ? "--force-reinstall --no-deps " : string.Empty;
                var args = $"pip install {upgrade}{reinstall}{commonArgs} -- {CommandLine.Quote(target!)}";
                var code = await RunUvAsync(runner, batchConfig, args, onOutput).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (code != 0) throw new InvalidOperationException($"uv 返回退出码 {code}，详见任务输出。");

                succeeded++;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                onOutput?.Invoke($"[跳过] {entry.DisplayName}：上游仓库 {rule.GhRepo} 无可用 Release。");
                skipped++;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException
                                      or IOException or InvalidOperationException or Win32Exception)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Optional)
                {
                    onOutput?.Invoke($"[跳过] {entry.DisplayName}：可选组件处理失败。{ex.Message}");
                    skipped++;
                }
                else
                {
                    onOutput?.Invoke($"[错误] {entry.DisplayName}：{ex.Message}");
                    failed++;
                }
            }
        }
        token.ThrowIfCancellationRequested();
        return (succeeded, skipped, failed);
    }

    /// <summary>整合包根目录的项目通用依赖清单（SRS FR-8.6）：按序安装，除主清单外缺失即跳过。</summary>
    private static readonly string[] RequirementFiles = ["requirements.txt", "manager_requirements.txt", "agent_requirements.txt"];

    /// <summary>同步通用依赖，同时用已装版本约束间接依赖，防止替换 ROCm 或 RDNA2 专用轮子。</summary>
    public static async Task<IReadOnlyList<string>> SyncRequirementsAsync(
        TaskRunner runner, AppConfig config, Action<string>? onOutput = null, string? arch = null)
    {
        if (!Directory.Exists(config.ComfyUiDir))
            throw new DirectoryNotFoundException("ComfyUI 目录不存在");
        config = PackageTarget(config);
        var files = RequirementFiles
            .Select(f => Path.Combine(config.ComfyUiDir, f))
            .ToArray();
        if (!File.Exists(files[0])) throw new FileNotFoundException("整合包目录未找到 requirements.txt", files[0]);

        var before = await InstalledVersionsAsync(runner, config).ConfigureAwait(false);
        if (!before.ContainsKey("torch") || !before.ContainsKey("rocm"))
            throw new InvalidOperationException("请先安装 ROCm / PyTorch，避免通用依赖拉取其他 PyTorch 构建。");

        // WMI 未识别时，也不覆盖已经存在的 comfy-kitchen（可能是离线安装的 RDNA2 fork）。
        var rdna2 = GpuArchService.IsRdna2(arch);
        var preserveKitchen = rdna2 || (arch is null && before.Keys.Any(RequirementsFilter.IsKitchen));
        var pins = Path.Combine(config.ComfyUiDir, $".rocm-constraints-{Guid.NewGuid():N}.txt");
        try
        {
            var constraint = WriteConstraints(pins, before.Where(kv => RequirementsFilter.IsProtected(kv.Key, preserveKitchen)));
            foreach (var req in files.Where(File.Exists))
            {
                var name = Path.GetFileName(req);
                // 同目录保留相对 -r / -c 引用，唯一文件不覆盖源清单。
                var filtered = RequirementsFilter.WriteFilteredFile(req, Path.GetDirectoryName(Path.GetFullPath(req))!, preserveKitchen);
                try
                {
                    onOutput?.Invoke($"安装项目通用依赖：{name}（保护 ROCm / PyTorch 基线）…");
                    var code = await RunUvAsync(runner, config,
                        $"pip install -r {CommandLine.Quote(filtered)} {PypiIndex(config)}{PythonArg(config)}{constraint}",
                        onOutput).ConfigureAwait(false);
                    if (code != 0) throw new InvalidOperationException($"{name} 安装失败（退出码 {code}）");
                }
                finally { TryDeleteFile(filtered); }
            }

            var check = await RunUvAsync(runner, config, $"pip check {PythonArg(config)}", onOutput).ConfigureAwait(false);
            if (check != 0) throw new InvalidOperationException($"同步后依赖验证失败（退出码 {check}），详见任务输出。");
        }
        finally { TryDeleteFile(pins); }

        var after = await InstalledVersionsAsync(runner, config).ConfigureAwait(false);
        if (rdna2 && !after.Keys.Any(RequirementsFilter.IsKitchen))
            onOutput?.Invoke("[提示] RDNA2 请在「作者专用轮子」安装 comfy-kitchen（RDNA2 HIP）。");
        return DiffPackages(before, after);
    }

    /// <summary>通用 PyPI：安装输入（包名 / ==版本 / whl URL）。</summary>
    public static Task<int> InstallGenericAsync(TaskRunner runner, AppConfig config, string spec, Action<string>? onOutput = null)
        => InstallPackageAsync(runner, config, spec, "", onOutput);

    /// <summary>更新单个包。空版本只放宽目标包的版本限制，保留其他包的解析偏好。</summary>
    public static Task<int> UpdateGenericAsync(TaskRunner runner, AppConfig config, string name, string? version,
        Action<string>? onOutput = null)
    {
        if (!Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9._-]*\z"))
            throw new ArgumentException("无效的包名", nameof(name));
        return string.IsNullOrWhiteSpace(version)
            ? InstallPackageAsync(runner, config, name, $"--upgrade-package {name} ", onOutput)
            : InstallPackageAsync(runner, config, $"{name}=={version.Trim()}", "", onOutput);
    }

    private static Task<int> InstallPackageAsync(TaskRunner runner, AppConfig config, string spec, string options, Action<string>? onOutput)
        => RunUvAsync(runner, config, $"pip install {options}{PypiIndex(config)}{PythonArg(config)} -- {CommandLine.Quote(spec)}", onOutput);

    public static Task<int> UninstallAsync(TaskRunner runner, AppConfig config, string package, Action<string>? onOutput = null)
        => RunUvAsync(runner, config, $"pip uninstall {PythonArg(config)} -- {CommandLine.Quote(package)}", onOutput);

    public static Task<IReadOnlyList<string>> ListInstalledAsync(TaskRunner runner, AppConfig config)
        => RunUvCaptureAsync(runner, config, $"pip list {PythonArg(config)}");
}
