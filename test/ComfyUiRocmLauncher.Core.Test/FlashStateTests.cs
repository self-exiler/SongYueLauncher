using ComfyUiRocmLauncher.Core.Services;

namespace ComfyUiRocmLauncher.Core.Test;

/// <summary>
/// 短时提示归属回归：清除判断只依赖版本号，不依赖控件上显示的是中文还是英文。
/// 对应缺陷：UiLocalizer 把 Text 改成译文后，旧的「Text == 写入时的中文」判断永远不成立。
/// </summary>
public class FlashStateTests
{
    private sealed class FakeTextBlock
    {
        public string Text { get; set; } = string.Empty;
    }

    [Fact]
    public void 显示文本被本地化改写后仍判定为当前提示()
    {
        var target = new FakeTextBlock { Text = "已复制全部日志到剪贴板" };
        var version = FlashState.Begin(target);

        // 模拟 UiLocalizer 在显示层把中文替换成英文
        target.Text = "All logs copied to the clipboard";

        Assert.True(FlashState.IsCurrent(target, version));
    }

    [Fact]
    public void 新提示使旧版本失效()
    {
        var target = new FakeTextBlock();
        var first = FlashState.Begin(target);
        var second = FlashState.Begin(target);

        Assert.False(FlashState.IsCurrent(target, first));
        Assert.True(FlashState.IsCurrent(target, second));
    }

    [Fact]
    public void 不同目标互不影响()
    {
        var first = new FakeTextBlock();
        var second = new FakeTextBlock();
        var firstVersion = FlashState.Begin(first);
        var secondVersion = FlashState.Begin(second);

        FlashState.Begin(second);

        Assert.True(FlashState.IsCurrent(first, firstVersion));
        Assert.False(FlashState.IsCurrent(second, secondVersion));
    }

    [Fact]
    public void 清除后旧版本不再有效()
    {
        var target = new FakeTextBlock();
        var version = FlashState.Begin(target);
        FlashState.Clear(target);

        Assert.False(FlashState.IsCurrent(target, version));
    }

    [Fact]
    public void 并发登记得到的版本号唯一且最新版本可判定()
    {
        var target = new FakeTextBlock();
        var versions = new System.Collections.Concurrent.ConcurrentBag<long>();

        System.Threading.Tasks.Parallel.For(0, 1000, _ => versions.Add(FlashState.Begin(target)));

        Assert.Equal(1000, versions.Distinct().Count());
        Assert.True(FlashState.IsCurrent(target, versions.Max()));
    }
}
