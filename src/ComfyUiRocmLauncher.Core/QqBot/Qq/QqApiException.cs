using System.Text.Json;
using System.Text.Json.Nodes;

namespace QqComfyBot.Qq;

/// <summary>
/// 只保留状态与业务错误码；请求 URL 可能含会话 ID，响应原文可能有私人数据。
/// </summary>
public sealed class QqApiException : InvalidOperationException
{
    // 富媒体相关错误码, 见 api-v2 发送群聊/单聊消息的错误码表
    /// <summary>消息内容违规 —— 图片过不了平台审核, 重发同一张不会变好。</summary>
    public const int MediaAuditRejected = 40034006;

    /// <summary>富媒体信息转存失败, 官方建议重试。</summary>
    public const int MediaTransferFailed = 40034004;

    /// <summary>回复消息 msg_id 已过期。</summary>
    public const int MsgIdExpired = 40034005;

    /// <summary>被动回复时间或次数超限。</summary>
    public const int ReplyWindowExceeded = 40034128;

    /// <summary>消息被去重(msg_id + msg_seq 撞车)。</summary>
    public const int MessageDeduped = 40054005;

    /// <summary>AccessToken 无效或过期(/gateway、消息接口都会返回)。</summary>
    public const int AccessTokenInvalid = 11244;

    private QqApiException(int httpStatus, int code)
        : base($"QQ API 失败：HTTP {httpStatus}, code={code}")
    {
        HttpStatus = httpStatus;
        Code = code;
    }

    public int HttpStatus { get; }
    public int Code { get; }

    /// <summary>图片被内容审核拦下。这类失败没有重试价值。</summary>
    public bool IsMediaAuditRejected => Code == MediaAuditRejected;

    /// <summary>
    /// 鉴权失败。40011027 是 err_code 的形态, 11244 是 code 的形态。
    /// 这类错误必须让 TokenProvider 作废缓存后重新换取 token, 光重试请求没有意义。
    /// </summary>
    public bool IsAccessTokenInvalid =>
        HttpStatus == 401 || Code is AccessTokenInvalid or 40011027;

    /// <summary>
    /// 统一解析开放平台的错误响应。解析不出结构时只保留 HTTP 状态，
    /// 保证调用方永远能按 HttpStatus 分流, 不会被"解析失败"盖掉真正的错误。
    /// </summary>
    public static QqApiException FromResponse(int status, string body)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                if (JsonNode.Parse(body) is JsonObject obj)
                {
                    var primary = ReadInt(obj["code"]);
                    var code = primary is > 0 ? primary.Value : ReadInt(obj["err_code"]) ?? 0;
                    return new QqApiException(status, code);
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // 只保留 HTTP 状态。
            }
        }

        return new QqApiException(status, 0);
    }

    private static int? ReadInt(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        return v.TryGetValue<string>(out var s) && int.TryParse(s, out var parsed) ? parsed : null;
    }
}
