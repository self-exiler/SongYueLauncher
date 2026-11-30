using ComfyUiRocmLauncher.Core.Services;

namespace ComfyUiRocmLauncher.Core.Test;

public class LogServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "crl-log-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void RapidSessionsNeverOverwriteEarlierLogs()
    {
        var log = new LogService(_root);
        var files = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            files.Add(log.StartSession()!);
            log.Append($"session {i}");
            log.EndSession();
        }
        Assert.Equal(5, files.Distinct().Count());
        for (var i = 0; i < files.Count; i++) Assert.Contains($"session {i}", File.ReadAllText(files[i]));
    }

    [Fact]
    public void ConcurrentSessionStartsCloseEveryPreviousWriter()
    {
        var log = new LogService(_root);
        try { Parallel.For(0, 100, _ => log.StartSession()); }
        finally { log.EndSession(); }

        var files = Directory.GetFiles(_root, "comfyui_*.log");
        Assert.Equal(100, files.Length);
        foreach (var file in files)
        {
            using var exclusive = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
    }

    [Fact]
    public void NegativeCapacityIsRejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogService(_root, -1));

    [Fact]
    public void NegativeRetentionLimitsAreClampedWithoutThrowing()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "comfyui_old.log"), "old");
        Assert.Equal(1, new LogService(_root).ApplyRetention(-1, -1));
    }

    [Fact]
    public void RetentionCountsOnlySuccessfullyDeletedFiles()
    {
        Directory.CreateDirectory(_root);
        var lockedFile = Path.Combine(_root, "comfyui_locked.log");
        File.WriteAllText(lockedFile, "keep");
        File.WriteAllText(Path.Combine(_root, "comfyui_other.log"), "delete");
        using var locked = new FileStream(lockedFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.Equal(1, new LogService(_root).ApplyRetention(0, 0));
        Assert.True(File.Exists(lockedFile));
    }

    [Fact]
    public void RetentionDoesNotDeleteTheActiveSession()
    {
        var log = new LogService(_root);
        var active = log.StartSession();
        try
        {
            File.WriteAllText(Path.Combine(_root, "comfyui_old.log"), "old");
            Assert.Equal(1, log.ApplyRetention(0, 0));
            log.Append("still writing");
        }
        finally { log.EndSession(); }
        Assert.Contains("still writing", File.ReadAllText(active!));
    }

    [Fact]
    public void UnwritableLogDirectoryFallsBackToMemoryAndReportsWarning()
    {
        Directory.CreateDirectory(_root);
        var blocked = Path.Combine(_root, "blocked");
        File.WriteAllText(blocked, "not a directory");
        var log = new LogService(blocked);
        Assert.Null(log.StartSession());
        log.Append("output survives");
        log.EndSession();
        Assert.Contains(log.Snapshot(), line => line.Contains("警告"));
        Assert.Contains("output survives", log.Snapshot());
    }

    public void Dispose() => PathHelpers.TryDeleteDirectory(_root);
}
