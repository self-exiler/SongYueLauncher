using System.Text.Json;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.Services;

namespace ComfyUiRocmLauncher.Core.Test;

public class AppDataCleanerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "songyue-appdata-test-" + Guid.NewGuid().ToString("N"));

    public AppDataCleanerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void 清理全部目标只删除白名单数据且保留其他软件目录()
    {
        Write("config.json", "{}");
        Write("config.broken.20260101.json", "{}");
        Write("logs/comfyui_1.log", "log-line");
        Write("logs/qqbot_20260101.log", "bot-log");
        Write("qqbot/config/workflows.json", "{\"commands\":{}}");
        Write("qqbot/output/cat.png", "png-bytes");
        Write("plugin_backup/nodeA/node.json", "{}");

        // 同一根目录下并非本启动器创建的数据，绝不能被动。
        Write("our-free-model/catalog.json", "external");
        Write("tools/our-free-model/runtime.exe", "external");
        Write("qq-bot/config.json", "external");
        Write("unrelated.txt", "keep-me");

        var measured = AppDataCleaner.Measure(_root, AppDataCleanTargets.All);
        Assert.True(measured.FileCount >= 7);

        var result = AppDataCleaner.Clean(_root, AppDataCleanTargets.All);
        Assert.False(result.HasFailures);
        Assert.True(result.ConfigDeleted);
        Assert.True(result.BytesFreed > 0);

        Assert.False(File.Exists(Path.Combine(_root, "config.json")));
        Assert.False(Directory.Exists(Path.Combine(_root, "qqbot")));
        Assert.False(Directory.Exists(Path.Combine(_root, "plugin_backup")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "logs"), "*", SearchOption.TopDirectoryOnly));

        Assert.Equal("external", File.ReadAllText(Path.Combine(_root, "our-free-model", "catalog.json")));
        Assert.True(File.Exists(Path.Combine(_root, "tools", "our-free-model", "runtime.exe")));
        Assert.Equal("external", File.ReadAllText(Path.Combine(_root, "qq-bot", "config.json")));
        Assert.Equal("keep-me", File.ReadAllText(Path.Combine(_root, "unrelated.txt")));
    }

    [Fact]
    public void 只清理日志时保留配置与机器人数据()
    {
        Write("config.json", "{}");
        Write("logs/old.log", "hello");
        Write("qqbot/config/workflows.json", "{}");

        var usage = AppDataCleaner.Measure(_root, AppDataCleanTargets.Logs);
        Assert.Equal(5, usage.Bytes);

        var result = AppDataCleaner.Clean(_root, AppDataCleanTargets.Logs);
        Assert.False(result.ConfigDeleted);
        Assert.True(File.Exists(Path.Combine(_root, "config.json")));
        Assert.False(File.Exists(Path.Combine(_root, "logs", "old.log")));
        Assert.True(File.Exists(Path.Combine(_root, "qqbot", "config", "workflows.json")));
    }

    [Fact]
    public void 被占用的日志计入失败列表且不抛异常()
    {
        Write("config.json", "{}");
        var lockedPath = Path.Combine(_root, "logs", "busy.log");
        Write("logs/busy.log", "locked");
        using var handle = new FileStream(lockedPath, FileMode.Open, FileAccess.Write, FileShare.None);

        var result = AppDataCleaner.Clean(_root, AppDataCleanTargets.Config | AppDataCleanTargets.Logs);
        Assert.True(result.ConfigDeleted);
        Assert.True(result.HasFailures);
        Assert.Contains("logs/busy.log", result.FailedPaths);
        Assert.True(File.Exists(lockedPath));
    }

    [Fact]
    public void 拒绝磁盘根目录且大小格式化可读()
    {
        var driveRoot = Path.GetPathRoot(Path.GetFullPath(_root))!;
        Assert.Throws<ArgumentException>(() => AppDataCleaner.Clean(driveRoot, AppDataCleanTargets.All));
        Assert.Equal("0 B", AppDataCleaner.FormatBytes(0));
        Assert.Equal("1 KB", AppDataCleaner.FormatBytes(1024));
        Assert.Equal("1 MB", AppDataCleaner.FormatBytes(1024 * 1024));
    }

    [Fact]
    public void 抑制后续保存后ConfigService不再回写配置()
    {
        var service = new ConfigService(_root);
        service.SuppressFutureSaves();
        service.Save(new AppConfig { ComfyUiDir = "D:\\ShouldNotBeWritten" });
        Assert.False(File.Exists(Path.Combine(_root, "config.json")));
    }

    [Fact]
    public void 环境变量覆盖数据根目录便于隔离测试()
    {
        const string key = "SONGYUE_LAUNCHER_DATA_DIR";
        var old = Environment.GetEnvironmentVariable(key);
        var custom = Path.Combine(_root, "custom-data-root");
        try
        {
            Environment.SetEnvironmentVariable(key, custom);
            Assert.Equal(custom, ConfigService.ResolveDefaultRootDirectory());
            var service = new ConfigService();
            Assert.Equal(custom, service.RootDirectoryPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, old);
        }
    }

    [Fact]
    public void 主题配置反序列化归一化且持久化()
    {
        var legacy = JsonSerializer.Deserialize<AppConfig>("{\"Language\":\"zh-CN\"}")!;
        Assert.Equal("default", legacy.Theme);

        foreach (var (raw, expected) in new[] { ("dark", "dark"), ("LIGHT", "light"), ("unknown", "default"), ("", "default") })
        {
            var cfg = JsonSerializer.Deserialize<AppConfig>($"{{\"Theme\":\"{raw}\"}}")!;
            Assert.Equal(expected, cfg.Theme);
            var roundTrip = JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(cfg))!;
            Assert.Equal(expected, roundTrip.Theme);
        }
    }

    private void Write(string relativePath, string content)
    {
        var full = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }
}
