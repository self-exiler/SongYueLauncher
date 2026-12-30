namespace ComfyUiRocmLauncher.Shared;

/// <summary>
/// 内存环形日志缓冲：固定容量、单一锁、追加序号与变更事件。
/// 启动器主日志（<c>LogService</c>）与 QQ 机器人日志（<c>BotLog</c>）共用这一份实现，
/// 区别只在元素类型、容量与各自的落盘/展示逻辑。
/// </summary>
/// <remarks>
/// 缓冲用 <see cref="Queue{T}"/> + 单一锁，不用 <c>ConcurrentQueue</c>：ComfyUI 每秒可产出上百行，
/// 每行读一次 <c>ConcurrentQueue.Count</c>（需遍历并锁住全部段）是纯浪费，而这里本来就有锁可用。
/// 事件一律在锁外触发：订阅方可能回读 <see cref="Snapshot"/>，持锁回调会自锁。
/// </remarks>
public sealed class LogBuffer<T>
{
    private readonly Queue<T> _items = new();
    private readonly object _gate = new();
    private long _nextPosition;

    public LogBuffer(int capacity)
    {
        // 允许 0：退化成「不留历史、只递增序号」，与 LogService 原来的容量校验保持一致。
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        Capacity = capacity;
    }

    public int Capacity { get; }

    public int Count
    {
        get { lock (_gate) return _items.Count; }
    }

    /// <summary>已写入的累计条数（清空也会 +1，使读者能察觉 Reset）。</summary>
    public long NextPosition
    {
        get { lock (_gate) return _nextPosition; }
    }

    /// <summary>追加通知在写入线程触发，订阅方需自行调度到 UI 线程。</summary>
    public event Action<T>? Appended;

    /// <summary>缓冲被清空：订阅方需重放快照，否则下次打开会渲染陈旧缓存。</summary>
    public event Action? Cleared;

    public void Add(T item)
    {
        lock (_gate)
        {
            _items.Enqueue(item);
            while (_items.Count > Capacity) _items.Dequeue();
            _nextPosition++;
        }
        Appended?.Invoke(item);
    }

    public IReadOnlyList<T> Snapshot()
    {
        lock (_gate) return _items.ToArray();
    }

    /// <summary>
    /// 按缓冲顺序读取最近 <paramref name="historyLimit"/> 条中的一批。首次读取传 0，之后传返回的 NextPosition。
    /// 若清空过缓冲或消费落后于可见历史，Reset 为 true，调用方应丢弃已渲染的内容。
    /// </summary>
    public (long NextPosition, T[] Items, bool Reset, bool HasMore) ReadTail(
        long position, int historyLimit, int batchSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(historyLimit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        lock (_gate)
        {
            var bufferStart = _nextPosition - _items.Count;
            var historyStart = _nextPosition - Math.Min(_items.Count, historyLimit);
            var reset = position < historyStart || position > _nextPosition;
            if (reset) position = historyStart;

            var count = (int)Math.Min(_nextPosition - position, batchSize);
            var lines = count == 0 ? [] : _items.Skip((int)(position - bufferStart)).Take(count).ToArray();
            var next = position + count;
            return (next, lines, reset, next < _nextPosition);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _items.Clear();
            // 留一个位置空档，即使清空后从未再写入，也能让读者察觉 Reset。
            _nextPosition++;
        }
        Cleared?.Invoke();
    }
}
