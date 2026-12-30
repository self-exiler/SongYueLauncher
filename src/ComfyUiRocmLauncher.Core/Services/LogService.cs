using System.Globalization;
using AiDiagnostics.Runtime;
using ComfyUiRocmLauncher.Shared;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// 日志服务（SRS FR-5）：内存环形缓冲 5000 行 + 会话落盘 + 磁盘保护（30 份 / 200 MB）。
/// 环形缓冲与文件 Sink 分别复用 <see cref="LogBuffer{T}"/> 与 <see cref="LogFileSink"/>。
/// </summary>
public sealed class LogService
{
    public const int DefaultCapacity = 5000;

    private readonly LogBuffer<string> _buffer;
    private readonly object _fileLock = new();
    private Logger? _fileLogger;
    private string? _sessionFile;

    public LogService(string logDirectory, int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        LogDirectory = logDirectory;
        Capacity = capacity;
        _buffer = new LogBuffer<string>(capacity);
        _buffer.Appended += line => LineAppended?.Invoke(line);
        _buffer.Cleared += () => Cleared?.Invoke();
    }

    public string LogDirectory { get; }

    public int Capacity { get; }

    /// <summary>追加通知在写入线程触发，UI 侧需自行调度刷新。</summary>
    public event Action<string>? LineAppended;

    /// <summary>缓冲被清空：订阅方需重放快照，否则下次打开会渲染陈旧缓存。</summary>
    public event Action? Cleared;

    public IReadOnlyList<string> Snapshot() => _buffer.Snapshot();

    /// <summary>
    /// 按缓冲顺序读取最近 <paramref name="historyLimit"/> 行中的一批。首次读取传 0，之后传返回的 NextPosition。
    /// 若清空过缓冲或消费落后于可见历史，Reset 为 true，调用方应丢弃已渲染的内容。
    /// </summary>
    public (long NextPosition, string[] Lines, bool Reset, bool HasMore) ReadTail(
        long position, int historyLimit, int batchSize)
    {
        var (next, lines, reset, hasMore) = _buffer.ReadTail(position, historyLimit, batchSize);
        return (next, lines, reset, hasMore);
    }

    /// <summary>整段缓冲的去色纯文本（复制到剪贴板 / 落盘用）。</summary>
    public string SnapshotPlainText() =>
        string.Join(Environment.NewLine, _buffer.Snapshot().Select(AnsiStripper.Strip));

    public int Count => _buffer.Count;

    /// <summary>开启唯一会话文件；磁盘不可写时报告警告并退回内存缓冲，返回 null。</summary>
    public string? StartSession()
    {
        var file = Path.Combine(LogDirectory, $"comfyui_{DateTime.Now:yyyy-MM-dd_HH-mm-ss-fff}_{Guid.NewGuid():N}.log");
        string? closeError;
        string? warning = null;
        lock (_fileLock)
        {
            // 关闭旧 logger 与创建新 logger 必须在同一个锁内，避免并发开启时覆盖未释放的句柄。
            closeError = CloseLogger();
            try
            {
                Directory.CreateDirectory(LogDirectory);
                _fileLogger = LogFileSink.Create(file, RollingInterval.Infinite);
                _sessionFile = file;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _fileLogger?.Dispose();
                _fileLogger = null;
                _sessionFile = null;
                warning = $"[启动器] 警告：会话日志不可写，仅保留内存日志：{ex.Message}";
            }
        }
        if (closeError is not null) Append($"[启动器] 警告：会话日志收尾失败：{closeError}");
        if (warning is null) return file;
        Append(warning);
        return null;
    }

    public void Append(string line)
    {
        string? warning = null;
        lock (_fileLock)
        {
            try { _fileLogger?.Write(LogEventLevel.Information, "{Line}", line); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                CloseLogger();
                warning = $"[启动器] 警告：会话日志写入失败，仅保留内存日志：{ex.Message}";
            }
        }

        // 入缓冲（内部在锁外触发 LineAppended）；文件写失败的警告在事件之后递归补记，与旧顺序一致。
        _buffer.Add(line);
        if (warning is not null) Append(warning);
    }

    public void EndSession()
    {
        string? error;
        lock (_fileLock) error = CloseLogger();
        if (error is not null) Append($"[启动器] 警告：会话日志收尾失败：{error}");
    }

    private string? CloseLogger()
    {
        var logger = _fileLogger;
        _fileLogger = null;
        _sessionFile = null;
        try { logger?.Dispose(); return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ex.Message; }
    }

    public void Clear() => _buffer.Clear();

    /// <summary>磁盘保护（FR-5.4）：仅保留最近 retainCount 份；总大小超限时从最旧开始删除。</summary>
    public int ApplyRetention(int retainCount, int retainTotalMB)
    {
        try
        {
            lock (_fileLock)
            {
                if (!Directory.Exists(LogDirectory)) return 0;
                var files = new DirectoryInfo(LogDirectory).EnumerateFiles("comfyui_*.log")
                    .OrderBy(f => f.CreationTimeUtc).ThenBy(f => f.Name, StringComparer.Ordinal).ToList();
                var remaining = files.Count;
                var total = files.Sum(SafeLength);
                var limit = (long)Math.Max(0, retainTotalMB) * 1024 * 1024;
                var deleted = 0;
                foreach (var file in files)
                {
                    if (remaining <= Math.Max(0, retainCount) && total <= limit) break;
                    if (string.Equals(file.FullName, _sessionFile, StringComparison.OrdinalIgnoreCase)) continue;
                    var length = SafeLength(file);
                    if (!TryDelete(file)) continue;
                    remaining--;
                    total -= length;
                    deleted++;
                }
                return deleted;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Append($"[启动器] 警告：日志清理失败：{ex.Message}");
            return 0;
        }
    }

    private static long SafeLength(FileInfo f)
    {
        try { return f.Exists ? f.Length : 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static bool TryDelete(FileInfo f)
    {
        try { f.Delete(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
