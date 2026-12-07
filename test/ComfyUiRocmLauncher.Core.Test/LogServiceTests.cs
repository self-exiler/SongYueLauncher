using ComfyUiRocmLauncher.Core.Services;

namespace ComfyUiRocmLauncher.Core.Test;

public class LogServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "crl-log-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void ReadTailPagesThroughRecentHistoryAndResetsAfterFallingBehind()
    {
        var log = new LogService(_root, capacity: 4);
        for (var i = 1; i <= 5; i++) log.Append(i.ToString());

        var first = log.ReadTail(0, historyLimit: 3, batchSize: 2);
        Assert.True(first.Reset);
        Assert.True(first.HasMore);
        Assert.Equal(["3", "4"], first.Lines);

        log.Append("6");
        var second = log.ReadTail(first.NextPosition, historyLimit: 3, batchSize: 2);
        Assert.False(second.Reset);
        Assert.False(second.HasMore);
        Assert.Equal(["5", "6"], second.Lines);

        for (var i = 7; i <= 12; i++) log.Append(i.ToString());
        var latest = log.ReadTail(second.NextPosition, historyLimit: 3, batchSize: 3);
        Assert.True(latest.Reset);
        Assert.False(latest.HasMore);
        Assert.Equal(["10", "11", "12"], latest.Lines);
        Assert.Equal(["9", "10", "11", "12"], log.Snapshot());
    }

    [Fact]
    public void ReadTailDistinguishesClearFromNoNewOutput()
    {
        var log = new LogService(_root);
        log.Append("before");
        var initial = log.ReadTail(0, 3, 2);

        var unchanged = log.ReadTail(initial.NextPosition, 3, 2);
        Assert.Empty(unchanged.Lines);
        Assert.False(unchanged.Reset);

        log.Clear();
        var cleared = log.ReadTail(initial.NextPosition, 3, 2);
        Assert.Empty(cleared.Lines);
        Assert.True(cleared.Reset);
        Assert.False(cleared.HasMore);

        log.Append("after");
        var resumed = log.ReadTail(initial.NextPosition, 3, 2);
        Assert.True(resumed.Reset);
        Assert.Equal(["after"], resumed.Lines);
        Assert.False(log.ReadTail(cleared.NextPosition, 3, 2).Reset);
    }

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
