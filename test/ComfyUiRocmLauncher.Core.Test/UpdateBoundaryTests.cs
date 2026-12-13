using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.Services;

namespace ComfyUiRocmLauncher.Core.Test;

public class UpdateBoundaryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "crl-update-" + Guid.NewGuid().ToString("N"));
    private readonly TaskRunner _runner;
    private static string SystemTool(string name) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), name);

    public UpdateBoundaryTests()
    {
        Directory.CreateDirectory(_root);
        _runner = new TaskRunner(new AppStateMachine(), new LogService(_root), Config());
        Assert.True(_runner.TryStart());
    }

    private AppConfig Config(bool uvSucceeds = true) => new()
    {
        ComfyUiDir = _root,
        PythonExe = SystemTool("cmd.exe"),
        UvExe = uvSucceeds ? TestCommand.ExecutablePath : SystemTool("where.exe"),
        GitExe = SystemTool("where.exe"),
        EnvUpdate = new EnvUpdateSettings { RepoUrl = "https://example.invalid/repo.git" },
    };

    [Fact]
    public void ExplicitToolPathsOverrideAutomaticDiscovery()
    {
        var config = Config();
        Assert.Equal(config.UvExe, ToolLocator.ResolveUv(config));
        Assert.Equal(config.GitExe, ToolLocator.ResolveGit(config));
    }

    [Fact]
    public void InvalidExplicitToolPathsNeverFallBackToPathDiscovery()
    {
        var config = Config();
        config.UvExe = Path.Combine(_root, "missing-uv.exe");
        config.GitExe = Path.Combine(_root, "missing-git.exe");
        Assert.Null(ToolLocator.FindUv(config));
        Assert.Null(ToolLocator.FindGit(config));
        Assert.Throws<InvalidOperationException>(() => ToolLocator.ResolveUv(config));
        Assert.Throws<InvalidOperationException>(() => ToolLocator.ResolveGit(config));
    }

    [Fact]
    public async Task ToolchainDetectionUsesConfiguredPathsAndDoesNotTreatFailureOutputAsVersion()
    {
        var config = Config(uvSucceeds: false);
        var tools = await ToolchainService.DetectAsync(config: config);
        foreach (var name in new[] { "git", "uv" })
        {
            var tool = Assert.Single(tools, t => t.Name == name);
            Assert.Equal(SystemTool("where.exe"), tool.Path);
            Assert.Equal("已安装（版本读取失败）", tool.Version);
        }
    }

    [Fact]
    public async Task FailedFreezeNeverCreatesCandidateOrUsesLegacySnapshotForRollback()
    {
        var config = Config(uvSucceeds: false); // 只查找文件，pip 参数非法而非执行安装；不联网。
        var python = config.PythonExe = TestCommand.MakeVenv(Path.Combine(_root, ".venv"));
        var snapshot = Path.Combine(_root, "_pre_update_freeze.txt");
        File.WriteAllText(snapshot, "torch==some-version");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WheelService.TorchUpdateAsync(_runner, config, Gfx1031));
        Assert.Equal(python, config.PythonExe);
        Assert.Equal("torch==some-version", File.ReadAllText(snapshot));
        Assert.False(WheelService.CanRollback(config));
        Assert.False(Directory.Exists(Path.Combine(_root, VenvService.UpdatedEnvironmentsDirectory)));
    }

    private static readonly ArchInfo Gfx1031 = new("gfx1031", false, true, "rdna12");

    [Theory]
    [InlineData("fail-install", "安装 ROCm / PyTorch")]
    [InlineData("fail-check", "uv pip check")]
    [InlineData("fail-runtime", "SDK / GPU 验收")]
    public async Task FailedStagingKeepsActiveEnvironmentAndPreviousRollback(string failure, string failedStep)
    {
        var config = Config();
        var python = config.PythonExe = TestCommand.MakeVenv(Path.Combine(_root, ".venv"));
        var previous = config.EnvUpdate.RocmRollback = new(_root, python, TestCommand.MakeVenv(Path.Combine(_root, "previous")));
        File.WriteAllText(Path.Combine(_root, failure), string.Empty);
        var output = new List<string>();
        Assert.False(await WheelService.TorchUpdateAsync(_runner, config, Gfx1031, output.Add));
        Assert.Equal(python, config.PythonExe);
        Assert.Equal("test fixture", File.ReadAllText(Path.Combine(_root, ".venv", "pyvenv.cfg")));
        Assert.Same(previous, config.EnvUpdate.RocmRollback);
        Assert.Contains(output, line => line.Contains(failedStep + "失败"));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_root, VenvService.UpdatedEnvironmentsDirectory)));
    }

    [Fact]
    public async Task SuccessfulStagingInstallsOnlyIntoCandidateAndCanSwitchBackWithoutUv()
    {
        var config = Config();
        var original = Path.Combine(_root, ".venv");
        var python = config.PythonExe = TestCommand.MakeVenv(original);
        var db = Path.Combine("Lib", "site-packages", "_rocm_sdk_devel", "bin");
        config.CustomEnvVars["MIOPEN_SYSTEM_DB_PATH"] = Path.Combine(original, db);
        config.CustomEnvVars["ROCBLAS_TENSILE_DB_PATH"] = @"D:\shared-rocblas";
        var output = new List<string>();
        Assert.True(await WheelService.TorchUpdateAsync(_runner, config, Gfx1031, output.Add), string.Join('\n', output));
        Assert.NotEqual(python, config.PythonExe);
        Assert.True(VenvService.IsVenvPython(config.PythonExe));
        Assert.Equal(Path.Combine(LaunchEnvBuilder.VenvDirFrom(config.PythonExe), db), config.CustomEnvVars["MIOPEN_SYSTEM_DB_PATH"]);
        Assert.Equal(@"D:\shared-rocblas", config.CustomEnvVars["ROCBLAS_TENSILE_DB_PATH"]);
        var installs = output.Where(line => line.StartsWith("test-install:")).ToArray();
        Assert.Equal(2, installs.Length);
        Assert.All(installs, line => Assert.Contains(config.PythonExe, ReadResult(line)));
        var torchArgs = ReadResult(installs[1]);
        Assert.Contains("torch[device-gfx1031]", torchArgs);
        Assert.Contains("rocm[devel]", torchArgs);
        Assert.DoesNotContain("rocm-sdk-devel", torchArgs);
        Assert.Equal(["numpy==2.0", "comfy-kitchen @ https://example.invalid/fork.whl"],
            ReadResult(Assert.Single(output, line => line.StartsWith("test-requirements:"))));
        Assert.Contains("test-probe:gfx1031 multiarch", output);

        config.UvExe = Path.Combine(_root, "offline-uv.exe");
        Assert.True(WheelService.TryRollback(config));
        Assert.Equal(python, config.PythonExe);
        Assert.True(File.Exists(python));
        Assert.Equal(Path.Combine(original, db), config.CustomEnvVars["MIOPEN_SYSTEM_DB_PATH"]);
        Assert.False(WheelService.CanRollback(config));
    }

    [Fact]
    public async Task ChangedEnvironmentDuringVerificationPreservesUserEdits()
    {
        var config = Config();
        var original = config.PythonExe = TestCommand.MakeVenv(Path.Combine(_root, ".venv"));
        config.CustomEnvVars["USER_EDIT"] = "old";
        var updated = await WheelService.TorchUpdateAsync(_runner, config, Gfx1031, line =>
        {
            if (line.StartsWith("[5/5]")) config.CustomEnvVars["USER_EDIT"] = "new";
        });
        Assert.False(updated);
        Assert.Equal(original, config.PythonExe);
        Assert.Equal("new", config.CustomEnvVars["USER_EDIT"]);
        Assert.Null(config.EnvUpdate.RocmRollback);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_root, VenvService.UpdatedEnvironmentsDirectory)));
    }

    [Fact]
    public void FailedEnvironmentCommitDoesNotChangeInterpreterPathsOrRollback()
    {
        var config = Config();
        var original = config.PythonExe = VenvService.VenvPython(_root);
        var existing = config.EnvUpdate.RocmRollback = new(_root, original, "previous");
        var previousDb = config.CustomEnvVars["ROCBLAS_TENSILE_LIBPATH"] = Path.Combine(_root, ".venv", "libs");
        var store = new ConfigService(_root);
        Directory.CreateDirectory(Path.Combine(_root, "config.json"));
        var selected = Path.Combine(_root, "new", "Scripts", "python.exe");
        Assert.True(Record.Exception(() => VenvService.UseInterpreter(config, selected, store))
            is IOException or UnauthorizedAccessException);
        Assert.Same(existing, config.EnvUpdate.RocmRollback);
        Assert.Equal(original, config.PythonExe);
        Assert.Equal(previousDb, config.CustomEnvVars["ROCBLAS_TENSILE_LIBPATH"]);
        Directory.Delete(Path.Combine(_root, "config.json"));
        VenvService.UseInterpreter(config, selected, store);
        var restored = store.Load();
        Assert.Equal(selected, restored.PythonExe);
        Assert.Equal(Path.Combine(_root, "new", "libs"), restored.CustomEnvVars["ROCBLAS_TENSILE_LIBPATH"]);
        Assert.Null(restored.EnvUpdate.RocmRollback);
    }

    [Theory]
    [InlineData(false, "", "numpy", false)]
    [InlineData(true, "", "numpy", true)]
    [InlineData(true, " 1.2.3 ", "numpy==1.2.3", false)]
    public async Task GenericPackageOperationsPreserveIntentAndIndex(bool update, string version, string spec, bool upgrade)
    {
        var config = Config();
        config.EnvUpdate.PypiMirror = "https://pypi.example/simple";
        var lines = new List<string>();
        var code = update
            ? await WheelService.UpdateGenericAsync(_runner, config, "numpy", version, lines.Add)
            : await WheelService.InstallGenericAsync(_runner, config, "numpy", lines.Add);
        Assert.Equal(0, code);
        var args = ReadResult(Assert.Single(lines, line => line.StartsWith("test-wheel:")));
        Assert.Equal(upgrade, args.Contains("--upgrade-package"));
        if (upgrade) Assert.Equal("numpy", args[Array.IndexOf(args, "--upgrade-package") + 1]);
        Assert.Equal("--", args[^2]);
        Assert.Equal(spec, args[^1]);
        Assert.Contains(config.PythonExe, args);
        Assert.Contains(config.EnvUpdate.PypiMirror, args);
    }

    [Fact]
    public async Task PluginCacheUsesFullRevisionAndIsInvalidatedEvenWhenDependenciesFail()
    {
        var config = Config();
        config.GitExe = TestCommand.ExecutablePath;
        config.PythonExe = Path.Combine(_root, "missing-python.exe");
        var root = PluginService.CustomNodesDir(config);
        var folder = Path.Combine(root, "fixture");
        var git = Path.Combine(folder, ".git");
        Directory.CreateDirectory(Path.Combine(git, "refs", "heads"));
        File.WriteAllText(Path.Combine(folder, "plugin-fixture"), "");
        File.WriteAllText(Path.Combine(git, "config"), "[remote \"origin\"]\nurl = https://example.invalid/repo.git\n");
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(git, "refs", "heads", "main"), new string('a', 40));
        var plugin = Assert.Single(PluginService.Scan(root));
        var updates = new PluginUpdateService();
        await updates.CheckAllAsync(_runner, config, [plugin]);
        Assert.True(updates.HasUpdate(plugin));
        Assert.False(updates.HasUpdate(plugin with { HeadHash = "aaaaaaa" + new string('b', 33) }));
        await updates.CheckAllAsync(_runner, config, [plugin]);
        Assert.False(updates.HasUpdate(plugin with { Branch = "dev" }));
        await updates.CheckAllAsync(_runner, config, [plugin]);
        Assert.False(updates.HasUpdate(plugin with { RemoteUrl = "https://different.example/repo" }));
        await updates.CheckAllAsync(_runner, config, [plugin]);

        var result = await updates.UpdateAsync(_runner, config, plugin, force: false, reinstallDeps: true);
        Assert.Equal(PluginOperationResult.DependenciesFailed, result);
        Assert.False(updates.HasUpdate(plugin));
        Assert.Equal(TestCommand.GitHash, Assert.Single(PluginService.Scan(root)).HeadHash);
    }

    private static string[] ReadResult(string line) =>
        System.Text.Json.JsonSerializer.Deserialize<string[]>(line[(line.IndexOf(':') + 1)..])!;

    [Fact]
    public async Task CancelledStagingDoesNotSwitchOrDeleteActiveEnvironment()
    {
        var config = Config();
        var python = config.PythonExe = TestCommand.MakeVenv(Path.Combine(_root, ".venv"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WheelService.TorchUpdateAsync(_runner, config, Gfx1031,
            line => { if (line.StartsWith("[4/5]")) _runner.Cancel(); }));
        Assert.Equal(python, config.PythonExe);
        Assert.True(File.Exists(python));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_root, VenvService.UpdatedEnvironmentsDirectory)));
    }

    [Fact]
    public async Task FailedPackageListReportsFailureInsteadOfReturningErrorLinesAsPackages() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => WheelService.ListInstalledAsync(_runner, Config(uvSucceeds: false)));

    [Fact]
    public async Task SuccessfulPackageListDoesNotReturnStderrWarningsAsPackages()
    {
        var lines = await WheelService.ListInstalledAsync(_runner, Config());
        Assert.Equal(["Package  Version", "-------  -------", "torch    1.0"], lines);
    }

    [Fact]
    public async Task PackageListCaptureHasAnOutputLimit()
    {
        var config = Config();
        config.PythonExe = "test-large-output"; // 命令桩的输出场景选择器，不启动此路径。
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => WheelService.ListInstalledAsync(_runner, config));
        Assert.Contains("输出超过捕获限制", error.Message);
        Assert.True(error.Message.Length < 4096);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DedicatedWheelBatch_ContinuesAfterFailureAndHonorsSourcesAndUpdateFlag(bool update)
    {
        var config = Config();
        config.PythonExe = TestCommand.MakeVenv(Path.Combine(_root, ".venv"));
        config.EnvUpdate.PypiMirror = "https://example.invalid/simple";
        var wheelPath = Path.Combine(_root, "local wheels", "test-1.0-py3-none-any.whl");
        var entries = new WheelCatalogEntry[]
        {
            new() { DisplayName = "Broken", Spec = "test-wheel-fails" },
            new() { DisplayName = "Other arch", ArchRules = [new() { Arch = "gfx1100", Spec = "test-unused" }] },
            new() { DisplayName = "Pinned", Spec = "pinned==2.0" },
            new()
            {
                DisplayName = "Local", ForceReinstall = true,
                ArchRules = [new() { Arch = "gfx1201", Spec = wheelPath }, new() { Spec = "test-unused" }],
            },
        };
        var output = new List<string>();

        var result = await WheelService.InstallSpecialWheelsAsync(_runner, config, "gfx1201", entries, update, output.Add);

        Assert.Equal((2, 1, 1), result);
        var invocations = output.Where(line => line.StartsWith("test-wheel:")).Select(line =>
            System.Text.Json.JsonSerializer.Deserialize<string[]>(line["test-wheel:".Length..])!).ToArray();
        Assert.Equal(["test-wheel-fails", "pinned==2.0", wheelPath], invocations.Select(args => args[^1]));
        Assert.All(invocations, args =>
        {
            Assert.Equal(update, args.Contains("--upgrade"));
            Assert.Contains(config.PythonExe, args);
            Assert.Contains(config.EnvUpdate.PypiMirror, args);
            Assert.Equal("--", args[^2]);
        });
        Assert.Contains("--force-reinstall", invocations[^1]);
        Assert.Contains("--no-deps", invocations[^1]);
    }

    [Fact]
    public async Task RepositoryQueryUsesNonInteractiveGitAndDoesNotMistakeWarningsForHash()
    {
        var config = Config();
        config.GitExe = TestCommand.ExecutablePath;
        var hash = await RepoService.QueryRemoteHashAsync(_runner, config);
        Assert.Equal(TestCommand.GitHash, hash);
    }

    [Fact]
    public async Task LocalHeadDetectionParsesOnlyStdout()
    {
        var config = Config();
        config.GitExe = TestCommand.ExecutablePath;
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        Assert.Equal(RepoService.ShortHash(TestCommand.GitHash), await RepoService.DetectGitHeadAsync(config));
        Assert.Equal(TestCommand.GitHash, RepoService.ReadLocalHash(_root));
    }

    [Fact]
    public async Task PluginUpdateDetectionRejectsAnInvalidConfiguredGitPath()
    {
        var config = Config();
        config.GitExe = Path.Combine(_root, "missing-git.exe");
        await Assert.ThrowsAsync<InvalidOperationException>(() => new PluginUpdateService().CheckAllAsync(_runner, config, []));
    }

    [Fact]
    public async Task CancelledPluginUpdateDetectionDoesNotReturnAFalseSuccessfulEmptyResult()
    {
        _runner.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new PluginUpdateService().CheckAllAsync(_runner, Config(), []));
    }

    [Fact]
    public async Task OverwriteUpdateNeverDeletesExistingFixedTempDirectory()
    {
        var fixedTemp = Path.Combine(_root, "_update_temp");
        Directory.CreateDirectory(fixedTemp);
        var marker = Path.Combine(fixedTemp, "user-data.txt");
        File.WriteAllText(marker, "keep");
        Assert.False(await RepoService.UpdateAsync(_runner, Config(uvSucceeds: false), true));
        Assert.Equal("keep", File.ReadAllText(marker));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepositoryCancellationRemovesOnlyItsOwnStagingDirectory(bool update)
    {
        var config = Config();
        config.ComfyUiDir = update ? _root : Path.Combine(_root, "ComfyUI");
        var marker = Path.Combine(_root, "user-data.txt");
        File.WriteAllText(marker, "keep");
        var previous = Directory.GetDirectories(Path.GetTempPath(), "comfyui-update-*").ToHashSet();
        Action<string> cancel = line => { if (line.StartsWith("[1/")) _runner.Cancel(); };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => update
            ? RepoService.UpdateAsync(_runner, config, true, cancel)
            : RepoService.CloneAsync(_runner, config, cancel));

        Assert.Equal("keep", File.ReadAllText(marker));
        Assert.Empty(Directory.GetDirectories(_root, ".comfyui-clone-*"));
        Assert.DoesNotContain(Directory.GetDirectories(Path.GetTempPath(), "comfyui-update-*"), d => !previous.Contains(d));
        if (!update) Assert.False(Directory.Exists(config.ComfyUiDir));
    }

    [Fact]
    public async Task PluginCancellationRemovesStagingAndPreservesOtherPlugins()
    {
        var config = Config();
        var nodes = PluginService.CustomNodesDir(config);
        Directory.CreateDirectory(nodes);
        var marker = Path.Combine(nodes, "existing.py");
        File.WriteAllText(marker, "keep");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PluginInstallService.InstallAsync(
            _runner, config, "https://example.invalid/new-plugin.git", false, line =>
            {
                if (line.StartsWith("[1/")) _runner.Cancel();
            }));

        Assert.Equal("keep", File.ReadAllText(marker));
        Assert.Empty(Directory.GetDirectories(nodes));
    }

    [Fact]
    public async Task VenvInterpreterIsSavedBeforeBuildToolInstallationCanBeCancelled()
    {
        var config = Config();
        var python = VenvService.VenvPython(_root);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => VenvService.CreateAsync(_runner, config, line =>
        {
            if (line.StartsWith("[1/2]"))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(python)!);
                File.WriteAllText(python, "fake interpreter");
            }
            if (line.StartsWith("[2/2]")) _runner.Cancel();
        }));
        Assert.Equal(python, config.PythonExe);
    }

    [Fact]
    public void FilteredRequirementFilesCannotOverwriteAnotherRunOrExistingUserFile()
    {
        var source = Path.Combine(_root, "requirements.txt");
        var existing = Path.Combine(_root, "requirements_filtered.txt");
        File.WriteAllText(source, "numpy\ntorch==1.0\n");
        File.WriteAllText(existing, "keep");
        var first = RequirementsFilter.WriteFilteredFile(source, _root);
        var second = RequirementsFilter.WriteFilteredFile(source, _root);
        Assert.NotEqual(first, second);
        Assert.Equal("keep", File.ReadAllText(existing));
        Assert.Equal(["numpy"], File.ReadAllLines(first));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DependencyTemporaryFileIsCleanedOnFailureOrCancellation(bool cancel)
    {
        var config = Config();
        File.WriteAllText(Path.Combine(_root, "requirements.txt"), "numpy\n");
        string? filtered = null;
        await Assert.ThrowsAnyAsync<Exception>(() => WheelService.SyncRequirementsAsync(_runner, config, line =>
        {
            if (!line.StartsWith("安装项目通用依赖")) return;
            // 过滤件此时已落盘；测试在执行安装前终止，不会运行真正的包管理器。
            filtered = Assert.Single(Directory.GetFiles(_root, "requirements_filtered_*.txt"));
            if (cancel) _runner.Cancel();
            else throw new InvalidOperationException("test failure");
        }));
        Assert.NotNull(filtered);
        Assert.False(File.Exists(filtered));
    }

    [Fact]
    public async Task DependencyFilteringPreservesRelativeIncludeAndConstraintLocations()
    {
        var config = Config();
        Directory.CreateDirectory(Path.Combine(_root, "nested"));
        File.WriteAllText(Path.Combine(_root, "requirements.txt"), "torch==1.0\n-r nested/deps.txt\n-c constraints.txt\n");
        File.WriteAllText(Path.Combine(_root, "nested", "deps.txt"), "numpy\n");
        File.WriteAllText(Path.Combine(_root, "constraints.txt"), "numpy<3\n");
        string? filtered = null;

        await Assert.ThrowsAsync<InvalidOperationException>(() => WheelService.SyncRequirementsAsync(_runner, config, line =>
        {
            if (!line.StartsWith("安装项目通用依赖")) return;
            filtered = Assert.Single(Directory.GetFiles(_root, "requirements_filtered_*.txt"));
            Assert.Equal(["-r nested/deps.txt", "-c constraints.txt"], File.ReadAllLines(filtered));
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(filtered)!, "nested", "deps.txt")));
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(filtered)!, "constraints.txt")));
            throw new InvalidOperationException("stop before package installation");
        }));
        Assert.NotNull(filtered);
        Assert.False(File.Exists(filtered));
    }

    [Fact]
    public async Task SyncKeepsOneInterpreterAndMirrorWhenTheLiveSettingsChange()
    {
        var config = Config();
        var python = config.PythonExe;
        var mirror = config.EnvUpdate.PypiMirror = "https://original.example/simple";
        File.WriteAllText(Path.Combine(_root, "requirements.txt"), "numpy");
        var output = new List<string>();
        await WheelService.SyncRequirementsAsync(_runner, config, line =>
        {
            output.Add(line);
            if (!line.StartsWith("安装项目通用依赖")) return;
            config.PythonExe = "other-python";
            config.UvExe = Path.Combine(_root, "missing-uv");
            config.EnvUpdate.PypiMirror = "https://changed.example/simple";
        });
        var args = ReadResult(Assert.Single(output, line => line.StartsWith("test-install:")));
        Assert.Contains(python, args);
        Assert.Contains(mirror, args);
        Assert.DoesNotContain(config.PythonExe, args);
        Assert.DoesNotContain(config.EnvUpdate.PypiMirror, args);
    }

    [Fact]
    public async Task Rdna2DependencySyncFiltersOfficialKitchenAndConstrainsIndirectRocmDependencies()
    {
        var config = Config();
        File.WriteAllText(Path.Combine(_root, "requirements.txt"),
            "rocm[devel]\ncomfy-kitchen==0.2.42\n-r nested.txt\nnumpy\n");
        File.WriteAllText(Path.Combine(_root, "nested.txt"), "rocm-sdk-devel>=10\n");
        var output = new List<string>();
        await WheelService.SyncRequirementsAsync(_runner, config, output.Add, "gfx1031");
        Assert.Equal(["-r nested.txt", "numpy"], ReadResult(Assert.Single(output, line => line.StartsWith("test-requirements:"))));
        var pins = ReadResult(Assert.Single(output, line => line.StartsWith("test-constraints:")));
        Assert.Contains("comfy-kitchen==0.2.43", pins);
        Assert.Contains("rocm-sdk-devel==10.4.0a20261205", pins);
        Assert.Contains("torch==1.0", pins);
        Assert.DoesNotContain("numpy==2.0", pins);
        Assert.Empty(Directory.GetFiles(_root, ".rocm-constraints-*.txt"));
    }

    public void Dispose()
    {
        _runner.Complete();
        PathHelpers.TryDeleteDirectory(_root);
    }
}
