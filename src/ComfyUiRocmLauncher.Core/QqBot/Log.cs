namespace QqComfyBot;

public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3,
}

public sealed record LogEntry(DateTimeOffset Time, LogLevel Level, string Tag, string Message, string? Exception);

/// <summary>
/// 机器人日志与启动器的全局日志分开，避免对话诊断误带 QQ 数据。
/// </summary>
public static class Log
{
    private const int BufferSize = 500;
    private const long MaxDailyBytes = 4 * 1024 * 1024;

    private static readonly object Gate = new();
    private static readonly Queue<LogEntry> Buffer = new();
    private static readonly object FileGate = new();
    private static readonly System.Text.UTF8Encoding Utf8NoBom = new(false);

    private static string? _logDirectory;

    /// <summary>
    /// 日志落盘。面板启动时内存日志只能当场看, 事后(尤其是远程排查多群并发)根本没法回溯。
    /// 按天一个文件, UTF-8 无 BOM, 写失败一律吞掉 —— 日志不能拖垮机器人。
    /// </summary>
    public static void Configure(string root)
    {
        try
        {
            var dir = Path.Combine(root, "logs");
            Directory.CreateDirectory(dir);
            _logDirectory = dir;
        }
        catch
        {
            _logDirectory = null;
        }
    }

    public static LogLevel MinLevel { get; set; } = LogLevel.Info;

    public static IReadOnlyList<LogEntry> Recent()
    {
        lock (Gate) return Buffer.ToArray();
    }

    public static void Clear()
    {
        lock (Gate) Buffer.Clear();
    }

    public static void Debug(string tag, string message) => Write(LogLevel.Debug, tag, message, null);
    public static void Info(string tag, string message) => Write(LogLevel.Info, tag, message, null);
    public static void Warn(string tag, string message) => Write(LogLevel.Warn, tag, message, null);
    public static void Error(string tag, string message, Exception? ex = null) => Write(LogLevel.Error, tag, message, ex);

    private static void Write(LogLevel level, string tag, string message, Exception? ex)
    {
        if (level < MinLevel) return;

        // QQ 网络异常的 Message 可能包含带会话 ID 的请求路径；只展示非敏感错误码或类型。
        var detail = ex switch
        {
            Qq.QqApiException api => api.Message,
            null => null,
            _ when tag is "job" => Limit(ex.Message, 500),
            _ => ex.GetType().Name,
        };
        var entry = new LogEntry(DateTimeOffset.Now, level, tag, Limit(message, 1000), detail);

        lock (Gate)
        {
            Buffer.Enqueue(entry);
            while (Buffer.Count > BufferSize) Buffer.Dequeue();
        }

        if (_logDirectory is { } folder)
        {
            try
            {
                var path = Path.Combine(folder, $"bot-{entry.Time:yyyyMMdd}.log");
                var line = $"{entry.Time:HH:mm:ss.fff} {level} [{tag}] {entry.Message}" + (detail is null ? "" : $" | {detail}");
                lock (FileGate)
                {
                    var file = new FileInfo(path);
                    if (!file.Exists || file.Length < MaxDailyBytes)
                        File.AppendAllText(path, line + Environment.NewLine, Utf8NoBom);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string Limit(string value, int max) => (value.Length > max ? value[..max] + "…" : value)
        .Replace('\r', ' ').Replace('\n', ' ');
}
