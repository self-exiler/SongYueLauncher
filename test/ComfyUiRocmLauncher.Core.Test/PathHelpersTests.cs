using ComfyUiRocmLauncher.Core.Services;

namespace ComfyUiRocmLauncher.Core.Test;

/// <summary>
/// PathHelpers.DeleteDirectoryTree：git 产物里的只读文件必须能删净
/// （裸 Directory.Delete(recursive) 在 Windows 上遇到只读文件直接抛 UnauthorizedAccessException，
/// 卸载插件时会留下「备份已生成、原目录还在」的双份状态）。
/// </summary>
public class PathHelpersTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "crl-pathhelpers-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { PathHelpers.DeleteDirectoryTree(_root); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void 递归删除_含只读文件与嵌套目录()
    {
        var nested = Path.Combine(_root, ".git", "objects", "ab");
        Directory.CreateDirectory(nested);
        var ro = Path.Combine(nested, "deadbeef");
        File.WriteAllText(ro, "x");
        File.SetAttributes(ro, FileAttributes.ReadOnly);
        File.WriteAllText(Path.Combine(_root, "top.txt"), "y");

        PathHelpers.DeleteDirectoryTree(_root);

        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public void 尽力删除_目录不存在时静默()
    {
        PathHelpers.TryDeleteDirectory(Path.Combine(_root, "never-created"));
        Assert.False(Directory.Exists(Path.Combine(_root, "never-created")));
    }

    [Fact]
    public async Task 删除根junction_不触碰链接目标()
    {
        var target = Path.Combine(_root, "external");
        var link = Path.Combine(_root, "link");
        Directory.CreateDirectory(target);
        var sentinel = Path.Combine(target, "keep.txt");
        File.WriteAllText(sentinel, "keep");
        File.SetAttributes(sentinel, FileAttributes.ReadOnly);
        var code = await ProcessService.RunCommandAsync("cmd.exe",
            $"/c mklink /J \"{link}\" \"{target}\"", _root);
        Assert.Equal(0, code);

        PathHelpers.DeleteDirectoryTree(link);

        Assert.False(Directory.Exists(link));
        Assert.Equal("keep", File.ReadAllText(sentinel));
        Assert.True(File.GetAttributes(sentinel).HasFlag(FileAttributes.ReadOnly));
    }

    [Fact]
    public async Task CacheClear_RemovesDefaultCacheButKeepsJunctionAndProjectData()
    {
        var triton = Path.Combine(_root, "triton-cache");
        var tunable = Path.Combine(_root, "tunableop-cache");
        var models = Path.Combine(_root, "models");
        Directory.CreateDirectory(triton);
        Directory.CreateDirectory(models);
        File.WriteAllText(Path.Combine(_root, "main.py"), string.Empty);
        File.WriteAllText(Path.Combine(triton, "kernel.bin"), "compiled");
        var model = Path.Combine(models, "weights.bin");
        File.WriteAllText(model, "keep");
        var code = await ProcessService.RunCommandAsync("cmd.exe",
            $"/c mklink /J \"{tunable}\" \"{models}\"", _root);
        Assert.Equal(0, code);

        Assert.Equal((1, 1), CacheService.ClearProjectCaches(_root, default, null));

        Assert.False(Directory.Exists(triton));
        Assert.True(Directory.Exists(tunable));
        Assert.Equal("keep", File.ReadAllText(model));
    }

    [Fact]
    public void AppDataCleanup_KeepsSettingsBackupsAndRecentTempWrites()
    {
        var config = new ConfigService(_root);
        Directory.CreateDirectory(config.LogDirectory);
        var pluginBackup = Directory.CreateDirectory(Path.Combine(_root, "plugin_backup")).FullName;
        var log = Path.Combine(config.LogDirectory, "comfyui_2026-01-01.log");
        var taskLog = Path.Combine(config.LogDirectory, "envtask_2026-01-01.log");
        var stale = Path.Combine(_root, $"config.json.{Guid.NewGuid():N}.tmp");
        foreach (var path in new[] { log, taskLog, stale }) File.WriteAllText(path, "cleanup");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));

        var keep = new[]
        {
            Path.Combine(_root, "config.json"),
            Path.Combine(_root, "config.broken.2026.json"),
            Path.Combine(_root, $"config.json.{Guid.NewGuid():N}.tmp"),
            Path.Combine(_root, "config.json.notes.tmp"),
            Path.Combine(config.LogDirectory, "notes.log"),
            Path.Combine(pluginBackup, "keep.py"),
        };
        foreach (var path in keep) File.WriteAllText(path, "keep");

        Assert.Equal((3, 0), CacheService.ClearLauncherData(config, default, null));
        Assert.All(keep, path => Assert.Equal("keep", File.ReadAllText(path)));
        Assert.All(new[] { log, taskLog, stale }, path => Assert.False(File.Exists(path)));
    }
}
