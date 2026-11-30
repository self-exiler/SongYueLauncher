using System.Runtime.CompilerServices;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// 短时提示的「归属令牌」：用版本号判断提示是否仍是最新一次写入，不再回读控件显示文本。
///
/// 显示层本地化会把控件上的中文替换成英文，若清除逻辑仍比较「当前 Text == 写入时的中文」，
/// 英文模式下提示将永远清不掉。这里把归属状态与显示内容彻底分开：
/// 每次开始新的短时提示都递增版本，只有仍是最新版本的提示才允许把自己清空。
/// 状态用弱表挂在目标对象上，目标被回收时状态随之回收。
/// </summary>
public static class FlashState
{
    private static readonly ConditionalWeakTable<object, State> States = new();

    private sealed class State
    {
        public long Version;
    }

    /// <summary>为 <paramref name="target"/> 登记一次新的短时提示，返回它的版本号。</summary>
    public static long Begin(object target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var state = States.GetOrCreateValue(target);
        lock (state)
        {
            return ++state.Version;
        }
    }

    /// <summary>指定版本是否仍是该目标的最新提示。目标已清除或版本已被新的提示取代时返回 false。</summary>
    public static bool IsCurrent(object target, long version)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!States.TryGetValue(target, out var state)) return false;
        lock (state)
        {
            return state.Version == version;
        }
    }

    /// <summary>提示已结束，释放归属状态。</summary>
    public static void Clear(object target) => States.Remove(target);
}
