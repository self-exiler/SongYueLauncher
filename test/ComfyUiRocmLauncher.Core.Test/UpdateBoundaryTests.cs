using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.Services;

namespace ComfyUiRocmLauncher.Core.Test;

public class UpdateBoundaryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "crl-update-" + Guid.NewGuid().ToString("N"));
    private readonly TaskRunner _runner = new();
    private static string SystemTool(string name) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), name);

    public UpdateBoundaryTests()
    {
        Directory.CreateDirectory(_root);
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
    public async Task FailedFreezeCannotOverwriteSnapshotOrStartUninstall()
    {
        var config = Config(uvSucceeds: false); // 只查找文件，pip 参数非法而非执行安装；不联网。
        var snapshot = WheelService.SnapshotPath(config);
        File.WriteAllText(snapshot, "torch==last-good-version");
        var output = new List<string>();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WheelService.TorchUpdateAsync(_runner, config, new ArchInfo("gfx1100", false, true, "rdna3"), output.Add));
        Assert.Equal("torch==last-good-version", File.ReadAllText(snapshot));
        Assert.DoesNotContain(output, line => line.Contains("卸载旧"));
    }

    [Fact]
    public async Task SnapshotWriteFailureAbortsBeforeUninstallAndPreservesPreviousFile()
    {
        var config = Config(); // 专用无副作用命令桩，确保真正走到快照写入，而非提前失败。
        var snapshot = WheelService.SnapshotPath(config);
        File.WriteAllText(snapshot, "torch==last-good-version");
        using var locked = new FileStream(snapshot, FileMode.Open, FileAccess.Read, FileShare.Read);
        var output = new List<string>();
        Assert.False(await WheelService.TorchUpdateAsync(_runner, config,
            new ArchInfo("gfx1100", false, true, "rdna3"), output.Add));
        Assert.Contains(output, line => line.Contains("快照写入失败"));
        Assert.Equal("torch==last-good-version", File.ReadAllText(snapshot));
        Assert.DoesNotContain(output, line => line.Contains("卸载旧"));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public async Task FailedUninstallAbortsInstallationAndRetainsSnapshot()
    {
        var config = Config();
        var output = new List<string>();
        var success = await WheelService.TorchUpdateAsync(_runner, config,
            new ArchInfo("gfx1100", false, true, "rdna3"), line =>
            {
                output.Add(line);
                if (line.StartsWith("[3/6]")) config.UvExe = SystemTool("where.exe");
            });
        Assert.False(success);
        Assert.True(File.Exists(WheelService.SnapshotPath(config)), string.Join(Environment.NewLine, output));
        Assert.Contains(output, line => line.Contains("卸载失败"));
        Assert.DoesNotContain(output, line => line.StartsWith("[4/6]"));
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
        await Assert.ThrowsAsync<InvalidOperationException>(() => PluginUpdateService.CheckAllAsync(_runner, config, []));
    }

    [Fact]
    public async Task CancelledPluginUpdateDetectionDoesNotReturnAFalseSuccessfulEmptyResult()
    {
        _runner.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PluginUpdateService.CheckAllAsync(_runner, Config(), []));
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

    public void Dispose()
    {
        _runner.Complete();
        PathHelpers.TryDeleteDirectory(_root);
    }
}
