using System.Globalization;
using System.Text;
using Serilog;
using Serilog.Core;

namespace ComfyUiRocmLauncher.Shared;

/// <summary>
/// 纯文本逐行日志落盘：启动器会话日志（<c>comfyui_*.log</c>）与机器人日志（<c>qqbot_*.log</c>）共用的
/// Serilog 文件 Sink 配置。输出模板固定为「消息 + 换行」，UTF-8 无 BOM，不缓冲、不设单文件大小与份数上限
/// （清理交给各自的上层策略）。
/// </summary>
public static class LogFileSink
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <param name="path">按 Serilog 滚动规则解析的路径；文件名里的 <c>_</c> 后接 <c>yyyyMMdd</c> 占位由 RollingInterval 填充。</param>
    /// <param name="rollingInterval"><see cref="RollingInterval.Infinite"/> 单文件；<see cref="RollingInterval.Day"/> 按日落盘。</param>
    public static Logger Create(string path, RollingInterval rollingInterval) => new LoggerConfiguration()
        .MinimumLevel.Verbose()
        .WriteTo.File(
            path,
            outputTemplate: "{Message:lj}{NewLine}",
            formatProvider: CultureInfo.InvariantCulture,
            fileSizeLimitBytes: null,
            buffered: false,
            shared: false,
            rollingInterval: rollingInterval,
            rollOnFileSizeLimit: false,
            retainedFileCountLimit: null,
            encoding: Utf8NoBom)
        .CreateLogger();
}
