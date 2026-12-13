using AiDiagnostics.Runtime;
using System.Text.RegularExpressions;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// 日志服务（SRS FR-5）：内存环形缓冲 5000 行 + 会话落盘 + 磁盘保护（30 份 / 200 MB）。
/// </summary>
/// <remarks>
/// 缓冲用 <see cref="Queue{T}"/> + 单一锁，不用 <c>ConcurrentQueue</c>：ComfyUI 每秒可产出上百行，
/// 每行读一次 <c>ConcurrentQueue.Count</c>（需遍历并锁住全部段）是纯浪费，而这里本来就有锁可用。
/// </remarks>
public sealed class LogService
{
    public const int DefaultCapacity = 5000;

    private readonly Queue<string> _buffer = new();
    private readonly object _bufferLock = new();
    private readonly object _fileLock = new();
    private long _nextPosition;
    private StreamWriter? _writer;
    private string? _sessionFile;

    public LogService(string logDirectory, int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        LogDirectory = logDirectory;
        Capacity = capacity;
    }

    public string LogDirectory { get; }

    public int Capacity { get; }

    /// <summary>追加通知在写入线程触发，UI 侧需自行调度刷新。</summary>
    public event Action<string>? LineAppended;

    /// <summary>缓冲被清空：订阅方需重放快照，否则下次打开会渲染陈旧缓存。</summary>
    public event Action? Cleared;

    public IReadOnlyList<string> Snapshot()
    {
        lock (_bufferLock) { return _buffer.ToArray(); }
    }

    /// <summary>
    /// 按缓冲顺序读取最近 <paramref name="historyLimit"/> 行中的一批。首次读取传 0，之后传返回的 NextPosition。
    /// 若清空过缓冲或消费落后于可见历史，Reset 为 true，调用方应丢弃已渲染的内容。
    /// </summary>
    public (long NextPosition, string[] Lines, bool Reset, bool HasMore) ReadTail(
        long position, int historyLimit, int batchSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(historyLimit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        lock (_bufferLock)
        {
            var bufferStart = _nextPosition - _buffer.Count;
            var historyStart = _nextPosition - Math.Min(_buffer.Count, historyLimit);
            var reset = position < historyStart || position > _nextPosition;
            if (reset) position = historyStart;

            var count = (int)Math.Min(_nextPosition - position, batchSize);
            var lines = count == 0 ? [] : _buffer.Skip((int)(position - bufferStart)).Take(count).ToArray();
            var next = position + count;
            return (next, lines, reset, next < _nextPosition);
        }
    }

    /// <summary>整段缓冲的去色纯文本（复制到剪贴板 / 落盘用）。</summary>
    public string SnapshotPlainText()
    {
        string[] lines;
        lock (_bufferLock) { lines = _buffer.ToArray(); }
        return string.Join(Environment.NewLine, lines.Select(AnsiStripper.Strip));
    }

    public int Count
    {
        get { lock (_bufferLock) { return _buffer.Count; } }
    }

    /// <summary>开启唯一会话文件；磁盘不可写时报告警告并退回内存缓冲，返回 null。</summary>
    public string? StartSession() => StartSession("comfyui");

    internal void StartEnvironmentSession() => StartSession("envtask");

    private string? StartSession(string prefix)
    {
        var file = Path.Combine(LogDirectory, $"{prefix}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss-fff}_{Guid.NewGuid():N}.log");
        string? closeError;
        string? warning = null;
        lock (_fileLock)
        {
            // 关闭旧 writer 与打开新 writer 必须在同一个锁内，避免并发开启时覆盖未释放的句柄。
            closeError = CloseWriter();
            try
            {
                Directory.CreateDirectory(LogDirectory);
                _writer = new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
                _sessionFile = file;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warning = $"[启动器] 警告：会话日志不可写，仅保留内存日志：{ex.Message}";
            }
        }
        if (closeError is not null) Append($"[启动器] 警告：会话日志收尾失败：{closeError}");
        if (warning is null) return file;
        Append(warning);
        return null;
    }

    // Git / uv 诊断可能回显带身份信息或签名查询参数的下载 URL。
    // 进入内存、磁盘、界面与诊断文本之前统一处理，不改实际传给命令的地址。
    private const RegexOptions UrlOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex UrlUserInfo = new(@"(https?://)[^\s/?#]+@", UrlOptions);
    private static readonly Regex UrlParameters = new(@"(https?://[^\s?#]+)[?#]\S+", UrlOptions);

    public void Append(string line)
    {
        if (line.Contains("://", StringComparison.Ordinal))
        {
            line = UrlUserInfo.Replace(line, "$1***@");
            line = UrlParameters.Replace(line, "$1?***");
        }
        lock (_bufferLock)
        {
            _buffer.Enqueue(line);
            while (_buffer.Count > Capacity) _buffer.Dequeue();
            _nextPosition++;
        }

        string? warning = null;
        lock (_fileLock)
        {
            try { _writer?.WriteLine(line); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                CloseWriter();
                warning = $"[启动器] 警告：会话日志写入失败，仅保留内存日志：{ex.Message}";
            }
        }

        // 事件在锁外触发：订阅方可能回读 Snapshot()，持锁回调会自锁
        LineAppended?.Invoke(line);
        if (warning is not null) Append(warning);
    }

    public void EndSession()
    {
        string? error;
        lock (_fileLock) error = CloseWriter();
        if (error is not null) Append($"[启动器] 警告：会话日志收尾失败：{error}");
    }

    private string? CloseWriter()
    {
        var writer = _writer;
        _writer = null;
        _sessionFile = null;
        try { writer?.Dispose(); return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ex.Message; }
    }

    public void Clear()
    {
        lock (_bufferLock)
        {
            _buffer.Clear();
            // 留一个位置空档，即使清空后从未再写入，也能让读者察觉 Reset。
            _nextPosition++;
        }
        // 与 LineAppended 同理：事件在锁外触发
        Cleared?.Invoke();
    }

    /// <summary>磁盘保护（FR-5.4）：仅保留最近 retainCount 份；总大小超限时从最旧开始删除。</summary>
    public int ApplyRetention(int retainCount, int retainTotalMB)
    {
        try
        {
            lock (_fileLock)
            {
                if (!Directory.Exists(LogDirectory)) return 0;
                var files = new DirectoryInfo(LogDirectory).EnumerateFiles("*.log")
                    .Where(f => f.Name.StartsWith("comfyui_", StringComparison.OrdinalIgnoreCase)
                        || f.Name.StartsWith("envtask_", StringComparison.OrdinalIgnoreCase))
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
