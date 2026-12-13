using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.Services;

namespace ComfyUiRocmLauncher.Core.Test;

/// <summary>
/// FR-10 方案 C 的纯逻辑：ls-remote 输出解析与「是否可更新」判定。
/// 真实网络检测与 pull/fetch 执行不进单测（需联网），列在真机验收清单。
/// </summary>
public class PluginUpdateServiceTests
{
    [Fact]
    public void 解析ls_remote_取指定ref的hash()
    {
        const string output = "7fd1a60b01f997db035e0ba4f1b74777e2f72f9c\trefs/heads/main\n" +
                              "abc1234567890abc1234567890abc1234567890\trefs/heads/dev\n";
        Assert.Equal("7fd1a60b01f997db035e0ba4f1b74777e2f72f9c",
            PluginUpdateService.ParseRemoteHash(output, "refs/heads/main"));
        Assert.Equal("abc1234567890abc1234567890abc1234567890",
            PluginUpdateService.ParseRemoteHash(output, "refs/heads/dev"));
        Assert.Null(PluginUpdateService.ParseRemoteHash(output, "refs/heads/master"));
    }

    [Fact]
    public void 解析ls_remote_容忍空行与crlf()
    {
        const string output = "\r\n7fd1a60b01f997db035e0ba4f1b74777e2f72f9c\trefs/heads/main\r\n";
        Assert.Equal("7fd1a60b01f997db035e0ba4f1b74777e2f72f9c",
            PluginUpdateService.ParseRemoteHash(output, "refs/heads/main"));
    }

    [Theory]
    [InlineData("not-a-hash")]
    [InlineData("abcdefg")]
    [InlineData("123456")]
    public void 解析ls_remote_不把诊断文本当作hash(string text) =>
        Assert.Null(PluginUpdateService.ParseRemoteHash(text + "\trefs/heads/main", "refs/heads/main"));

    [Theory]
    [InlineData("7fd1a60", "7fd1a60b01f997db035e0ba4f1b74777e2f72f9c", false)]  // 截短前缀相同 = 已最新
    [InlineData("7fd1a60", "9999999999f997db035e0ba4f1b74777e2f72f9c", true)]   // 不同 = 可更新
    [InlineData("7fd1a60", null, false)]                                       // 远端没取到，不谎报可更新
    [InlineData(null, "7fd1a60b01f997db035e0ba4f1b74777e2f72f9c", false)]      // 本地读不到，同上
    [InlineData("", "", false)]
    public void 可更新判定按前缀比对(string? local, string? remote, bool expected) =>
        Assert.Equal(expected, PluginUpdateService.NeedsUpdate(local, remote));

    [Theory]
    [InlineData("https://gh-proxy.com/https://github.com/a/b", "https://gh-proxy.com", "https://github.com/a/b")]
    [InlineData("https://gh-proxy.com/https://github.com/a/b", "https://gh-proxy.com/", "https://github.com/a/b")]
    [InlineData("https://github.com/a/b", "https://gh-proxy.com", "https://github.com/a/b")]  // 没套前缀就不动
    [InlineData("https://github.com/a/b", "", "https://github.com/a/b")]                       // 未配置镜像
    public void 检测与更新要剥掉镜像前缀_镜像不代理info_refs(string url, string mirror, string expected) =>
        Assert.Equal(expected, PluginUpdateService.StripMirror(url, mirror));

    [Fact]
    public async Task 目录消失只失败该插件_其余插件继续检测()
    {
        var root = Path.Combine(Path.GetTempPath(), "plugin-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var config = new AppConfig { GitExe = TestCommand.ExecutablePath };
            var runner = new TaskRunner(new AppStateMachine(), new LogService(root), config);
            var available = Path.Combine(root, "available");
            Directory.CreateDirectory(available);
            var missing = new PluginService.PluginInfo(
                "missing", Path.Combine(root, "missing"), true, false, true, "main",
                new string('a', 40), "https://example.invalid/missing.git", false, DateTimeOffset.UtcNow);
            var present = missing with
            {
                Name = "present",
                Path = available,
                RemoteUrl = "https://example.invalid/present.git",
            };

            var results = await new PluginUpdateService().CheckAllAsync(runner, config, [missing, present]);

            Assert.Equal(2, results.Count);
            Assert.Contains("目录已不存在", results[missing.Path].Error);
            Assert.Null(results[present.Path].Error);
            Assert.True(results[present.Path].HasUpdate);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
