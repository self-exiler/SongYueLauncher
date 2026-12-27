namespace ComfyUiRocmLauncher.Core.QqBot;

public enum BotLogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3,
}

public sealed record BotLogEntry(DateTimeOffset Time, BotLogLevel Level, string Tag, string Message, string? Exception)
{
    public string DisplayText => $"{Time:HH:mm:ss.fff} [{Tag}] {Message}";
}

/// <summary>
/// QQ 机器人运行日志：内存环形缓冲 + 按天落盘（qqbot_yyyyMMdd.log）+ 实时事件。
/// 不依赖控制台句柄，供 WinUI 页面直接订阅；事件订阅者抛异常不会反噬机器人工作线程。
/// </summary>
public static class BotLog
{
    private const int BufferSize = 500;

    private static readonly object Gate = new();
    private static readonly Queue<BotLogEntry> Buffer = new();
    private static readonly object FileGate = new();
    private static readonly System.Text.UTF8Encoding Utf8NoBom = new(false);
    private static string? _logDirectory;

    /// <summary>直接指定日志目录（启动器传入自身 logs 目录，与 comfyui_*.log 并列）。</summary>
    public static void ConfigureDirectory(string logDirectory)
    {
        try
        {
            Directory.CreateDirectory(logDirectory);
            lock (FileGate) _logDirectory = logDirectory;
        }
        catch
        {
            lock (FileGate) _logDirectory = null;
        }
    }

    /// <summary>兼容原入口：传入工作根目录，日志写到其 logs 子目录。</summary>
    public static void Configure(string root) => ConfigureDirectory(Path.Combine(root, "logs"));

    public static string? LogDirectory
    {
        get { lock (FileGate) return _logDirectory; }
    }

    public static string? LogFile =>
        LogDirectory is { Length: > 0 } dir ? Path.Combine(dir, $"qqbot_{DateTime.Now:yyyyMMdd}.log") : null;

    public static BotLogLevel MinLevel { get; set; } = BotLogLevel.Info;

    /// <summary>回调在写日志的线程触发，UI 侧需自行切回 DispatcherQueue。</summary>
    public static event Action<BotLogEntry>? Emitted;

    public static IReadOnlyList<BotLogEntry> Recent()
    {
        lock (Gate) return Buffer.ToArray();
    }

    public static void Clear()
    {
        lock (Gate) Buffer.Clear();
    }

    public static void Debug(string tag, string message) => Write(BotLogLevel.Debug, tag, message, null);
    public static void Info(string tag, string message) => Write(BotLogLevel.Info, tag, message, null);
    public static void Warn(string tag, string message) => Write(BotLogLevel.Warn, tag, message, null);
    public static void Error(string tag, string message, Exception? ex = null) => Write(BotLogLevel.Error, tag, message, ex);

    private static void Write(BotLogLevel level, string tag, string message, Exception? ex)
    {
        if (level < MinLevel) return;

        var entry = new BotLogEntry(DateTimeOffset.Now, level, tag, message, ex?.ToString());
        lock (Gate)
        {
            Buffer.Enqueue(entry);
            while (Buffer.Count > BufferSize) Buffer.Dequeue();
        }

        string? dir;
        lock (FileGate) dir = _logDirectory;
        if (dir is not null)
        {
            try
            {
                var label = level switch
                {
                    BotLogLevel.Debug => "DBG",
                    BotLogLevel.Info => "INF",
                    BotLogLevel.Warn => "WRN",
                    _ => "ERR",
                };
                var path = Path.Combine(dir, $"qqbot_{DateTime.Now:yyyyMMdd}.log");
                var line = $"{entry.Time:yyyy-MM-dd HH:mm:ss.fff} {label} [{tag}] {message}" +
                           (ex is null ? "" : $" | {ex}");
                lock (FileGate) File.AppendAllText(path, line + Environment.NewLine, Utf8NoBom);
            }
            catch { /* 磁盘满或文件被占用不能影响服务 */ }
        }

        if (Emitted is not { } handlers) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action<BotLogEntry>)handler)(entry); }
            catch { /* 单个 UI 订阅者异常不影响日志写入与其他订阅者 */ }
        }
    }
}
