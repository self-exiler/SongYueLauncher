namespace ComfyUiRocmLauncher.Core.Localization;

/// <summary>
/// 单个窗口的显示层翻译会话状态机（SRS v3.6 §12.3）。
///
/// WinUI 的 Window、Timer 与事件订阅留在 GUI 适配层；这里只保留可在 xUnit 中验证的行为：
/// 首次立即刷新、布局变化后的防抖、脏标记兜底、重入保护，以及释放后不再触发任何刷新。
/// 调度器通过 <see cref="IScheduler"/> 注入，因此每个窗口的定时器与状态天然互相独立。
/// </summary>
public sealed class TranslationSession
{
    /// <summary>定时器的最小抽象，生产环境由 DispatcherQueueTimer 实现，测试用可记录调用的假调度器。</summary>
    public interface IScheduler
    {
        bool IsRunning { get; }
        void Start();
        void Stop();
    }

    private readonly Action _refresh;
    private readonly IScheduler _debounce;
    private readonly IScheduler _poll;
    private bool _dirty;
    private bool _refreshing;
    private bool _disposed;

    public bool IsDisposed => _disposed;

    /// <summary>自上次兜底轮询后是否发生过布局变化。</summary>
    public bool IsDirty => _dirty;

    public TranslationSession(Action refresh, IScheduler debounce, IScheduler poll)
    {
        _refresh = refresh ?? throw new ArgumentNullException(nameof(refresh));
        _debounce = debounce ?? throw new ArgumentNullException(nameof(debounce));
        _poll = poll ?? throw new ArgumentNullException(nameof(poll));

        // 首次立即执行：窗口构造完成时 XAML 树已建好
        Refresh();
        _poll.Start();
    }

    /// <summary>立即刷新一次；释放后或正在刷新时为空操作。</summary>
    public void Refresh()
    {
        if (_disposed || _refreshing) return;
        _refreshing = true;
        try
        {
            _refresh();
        }
        finally
        {
            _refreshing = false;
        }
    }

    public void OnLayoutUpdated()
    {
        if (_disposed) return;
        _dirty = true;
        if (!_debounce.IsRunning) _debounce.Start();
    }

    public void OnDebounceTick()
    {
        if (_disposed) return;
        _debounce.Stop();
        Refresh();
    }

    public void OnPollTick()
    {
        if (_disposed || !_dirty) return;
        _dirty = false;
        Refresh();
    }

    /// <summary>停止两个定时器；之后所有回调都为空操作。可重复调用。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _debounce.Stop();
        _poll.Stop();
    }
}
