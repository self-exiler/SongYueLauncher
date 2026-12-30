namespace ComfyUiRocmLauncher.QqBot.Comfy;

/// <summary>
/// ComfyUI 专用 HttpClient 工厂：ComfyUI 必须绕开系统代理，否则开启 HTTP 代理时会拿到 502。
/// 机器人运行期、本地链路模拟与探活三处原本各写一份 handler 配置，统一收在这里。
/// </summary>
public static class ComfyHttp
{
    /// <summary>运行期 / 本地模拟用的长连接客户端：整体不超时（由调用方令牌控制），10 秒建连，连接最多复用 5 分钟。</summary>
    public static HttpClient CreateLongLived() => new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>探活用的短命客户端：默认 8 秒整体超时。</summary>
    public static HttpClient CreateProbe(TimeSpan? timeout = null) => new(new SocketsHttpHandler
    {
        UseProxy = false,
    })
    {
        Timeout = timeout ?? TimeSpan.FromSeconds(8),
    };
}
