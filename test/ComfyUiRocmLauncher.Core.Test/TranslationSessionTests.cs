using ComfyUiRocmLauncher.Core.Localization;

namespace ComfyUiRocmLauncher.Core.Test;

/// <summary>
/// 显示层翻译会话生命周期回归：每个窗口独立持有定时器与状态，
/// 关闭窗口后两个定时器都停止，之后任何回调都不再触发刷新。
/// </summary>
public class TranslationSessionTests
{
    private sealed class FakeScheduler : TranslationSession.IScheduler
    {
        public bool IsRunning { get; private set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }

        public void Start()
        {
            IsRunning = true;
            StartCount++;
        }

        public void Stop()
        {
            IsRunning = false;
            StopCount++;
        }
    }

    private sealed class Harness
    {
        public FakeScheduler Debounce { get; } = new();
        public FakeScheduler Poll { get; } = new();
        public int RefreshCount { get; private set; }
        public TranslationSession Session { get; }

        public Harness(Action? onRefresh = null)
        {
            Session = new TranslationSession(
                () => { RefreshCount++; onRefresh?.Invoke(); }, Debounce, Poll);
        }
    }

    [Fact]
    public void 构造时立即刷新并只启动兜底定时器()
    {
        var harness = new Harness();

        Assert.Equal(1, harness.RefreshCount);
        Assert.Equal(1, harness.Poll.StartCount);
        Assert.Equal(0, harness.Debounce.StartCount);
        Assert.False(harness.Session.IsDirty);
    }

    [Fact]
    public void 连续布局变化只启动一次防抖且触发后清除运行态()
    {
        var harness = new Harness();

        harness.Session.OnLayoutUpdated();
        harness.Session.OnLayoutUpdated();
        Assert.Equal(1, harness.Debounce.StartCount);
        Assert.True(harness.Session.IsDirty);

        harness.Session.OnDebounceTick();
        Assert.Equal(2, harness.RefreshCount);
        Assert.False(harness.Debounce.IsRunning);

        harness.Session.OnLayoutUpdated();
        Assert.Equal(2, harness.Debounce.StartCount);
    }

    [Fact]
    public void 兜底轮询只在有脏标记时刷新()
    {
        var harness = new Harness();

        harness.Session.OnPollTick();
        Assert.Equal(1, harness.RefreshCount);

        harness.Session.OnLayoutUpdated();
        harness.Session.OnPollTick();
        Assert.Equal(2, harness.RefreshCount);
        Assert.False(harness.Session.IsDirty);

        harness.Session.OnPollTick();
        Assert.Equal(2, harness.RefreshCount);
    }

    [Fact]
    public void 刷新过程重入不会重复执行()
    {
        var reenter = false;
        TranslationSession? session = null;
        var harness = new Harness(() => { if (reenter) session!.OnDebounceTick(); });
        session = harness.Session;
        reenter = true;

        session.Refresh();

        Assert.Equal(2, harness.RefreshCount); // 构造 1 次 + 本次 1 次，重入的那次被拦截
        Assert.Equal(1, harness.Debounce.StopCount);
    }

    [Fact]
    public void 刷新抛异常后重入标记会复位()
    {
        var shouldThrow = false;
        var count = 0;
        var session = new TranslationSession(
            () => { count++; if (shouldThrow) throw new InvalidOperationException("boom"); },
            new FakeScheduler(), new FakeScheduler());

        shouldThrow = true;
        Assert.Throws<InvalidOperationException>(session.Refresh);
        Assert.Equal(2, count); // 构造 1 次 + 失败的 1 次

        shouldThrow = false;
        session.Refresh();
        Assert.Equal(3, count); // 异常后仍可再次刷新，说明重入标记已复位
    }

    [Fact]
    public void 释放会停止两个定时器且之后所有回调为空操作()
    {
        var harness = new Harness();
        harness.Session.OnLayoutUpdated();

        harness.Session.Dispose();
        harness.Session.Dispose();

        Assert.True(harness.Session.IsDisposed);
        Assert.Equal(1, harness.Debounce.StopCount);
        Assert.Equal(1, harness.Poll.StopCount);

        harness.Session.OnLayoutUpdated();
        harness.Session.OnDebounceTick();
        harness.Session.OnPollTick();
        harness.Session.Refresh();
        Assert.Equal(1, harness.RefreshCount);
        Assert.Equal(1, harness.Debounce.StartCount);
    }

    [Fact]
    public void 两个窗口的会话互不影响()
    {
        var first = new Harness();
        var second = new Harness();

        first.Session.OnLayoutUpdated();
        first.Session.Dispose();

        Assert.Equal(1, first.Debounce.StartCount);
        Assert.Equal(0, second.Debounce.StartCount);
        Assert.False(second.Session.IsDisposed);
        Assert.False(second.Session.IsDirty);

        second.Session.OnPollTick();
        Assert.Equal(1, second.RefreshCount);
        Assert.Equal(0, second.Poll.StopCount);
    }
}
