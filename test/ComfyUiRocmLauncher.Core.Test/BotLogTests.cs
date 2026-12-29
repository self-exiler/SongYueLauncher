using ComfyUiRocmLauncher.Core.QqBot;
using System.Text;

namespace ComfyUiRocmLauncher.Core.Test;

[Collection("QqBot static state")]
public sealed class BotLogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "songyue-botlog-test-" + Guid.NewGuid().ToString("N"));
    private readonly BotLogLevel _oldLevel = BotLog.MinLevel;

    public void Dispose()
    {
        BotLog.MinLevel = _oldLevel;
        BotLog.ConfigureDirectory(string.Empty);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void 文件日志由Serilog按日落盘到当日文件()
    {
        BotLog.ConfigureDirectory(_root);
        BotLog.ConfigureDirectory(_root);

        BotLog.Info("serilog-test", "hello-from-serif");

        var path = BotLog.LogFile;
        Assert.NotNull(path);
        Assert.Equal($"qqbot_{DateTime.Now:yyyyMMdd}.log", Path.GetFileName(path));
        Assert.True(File.Exists(path));
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var bytes = memory.ToArray();
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.Contains("hello-from-serif", Encoding.UTF8.GetString(bytes));
    }
}