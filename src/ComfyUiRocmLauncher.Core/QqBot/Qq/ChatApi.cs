using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ComfyUiRocmLauncher.Core.QqBot.Config;

namespace ComfyUiRocmLauncher.Core.QqBot.Qq;

/// <summary>
/// 会话侧的 REST 调用: 发文本、上传富媒体、发富媒体。群聊与单聊共用这套逻辑,
/// 差别只有路径前缀: 群是 /v2/groups/{openid}, 单聊是 /v2/users/{openid}。
///
/// 关键约束(官方文档 api-v2):
///   * 被动回复必须带 msg_id; 群聊 5 分钟 / 5 次, 单聊 60 分钟 / 4 次
///   * 同一个 msg_id + msg_seq 重复发送会失败, 所以 seq 必须单调递增
///   * 富媒体不能直接发字节, 必须先上传拿 file_info, 再以 msg_type=7 发送
/// </summary>
public sealed class ChatApi
{
    /// <summary>二进制直传上限 5MB, 超过要走分片上传。</summary>
    private const long MaxDirectUploadBytes = 5 * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly TokenProvider _tokens;
    private readonly BotSettings _settings;

    public ChatApi(HttpClient http, TokenProvider tokens, BotSettings settings)
    {
        _http = http;
        _tokens = tokens;
        _settings = settings;
    }

    private string ApiBase => _settings.ResolveQqApiBase();

    private static string Scope(ChatKind kind) => kind == ChatKind.Group ? "groups" : "users";

    public async Task SendTextAsync(ChatKind kind, string openId, string msgId, int msgSeq, string content, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["content"] = content,
            ["msg_type"] = 0,
            ["msg_id"] = msgId,
            ["msg_seq"] = msgSeq,
        };

        await PostAsync($"{ApiBase}/v2/{Scope(kind)}/{openId}/messages", body, ct).ConfigureAwait(false);
    }

    public async Task SendImageAsync(ChatKind kind, string openId, string msgId, int msgSeq, string fileInfo, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["msg_type"] = 7,
            ["media"] = new JsonObject { ["file_info"] = fileInfo },
            ["msg_id"] = msgId,
            ["msg_seq"] = msgSeq,
        };

        await PostAsync($"{ApiBase}/v2/{Scope(kind)}/{openId}/messages", body, ct).ConfigureAwait(false);
    }

    /// <summary>上传图片, 返回 file_info。file_info 有时效性, 拿到就尽快发。</summary>
    public async Task<string> UploadImageAsync(ChatKind kind, string openId, string filePath, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);

        if (bytes.LongLength > MaxDirectUploadBytes)
        {
            // TODO: 超过 5MB 需要走 upload_prepare -> 分片 PUT -> upload_part_finish -> 合并。
            // 当前 anima 出图约 1.4MB, 先直传; 真触发时把情况喊出来, 不要静默降级。
            throw new InvalidOperationException(
                $"图片 {Path.GetFileName(filePath)} 大小 {bytes.LongLength / 1024.0 / 1024.0:0.00}MB 超过二进制直传上限 5MB, 需要分片上传(未实现)");
        }

        var body = new JsonObject
        {
            ["file_type"] = 1, // 1=图片
            ["url"] = "",
            ["file_data"] = Convert.ToBase64String(bytes),
            ["srv_send_msg"] = false,
        };

        var response = await PostAsync($"{ApiBase}/v2/{Scope(kind)}/{openId}/files", body, ct).ConfigureAwait(false);

        var fileInfo = response["file_info"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(fileInfo))
            throw new InvalidOperationException($"上传富媒体未返回 file_info: {response.ToJsonString()}");

        BotLog.Info("qq", $"图片已上传({kind}) {Path.GetFileName(filePath)} ({bytes.Length / 1024}KB)");
        return fileInfo;
    }

    private async Task<JsonNode> PostAsync(string url, JsonObject body, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct).ConfigureAwait(false);

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("QQBot", token);
        // 群聊接口需要带上 appid, 否则部分环境返回鉴权错误
        request.Headers.TryAddWithoutValidation("X-Union-Appid", _settings.Qq.AppId);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var api = QqApiException.FromResponse("POST", url, (int)response.StatusCode, text);
            // 凭据被平台判无效时, 光重试这条消息没用: 先把坏 token 作废,
            // ReplyChannel 的短退避重试以及后续所有请求才会拿到新 token。
            if (api.IsAccessTokenInvalid) _tokens.Invalidate(token);
            throw api;
        }

        return string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text)!;
    }

}
