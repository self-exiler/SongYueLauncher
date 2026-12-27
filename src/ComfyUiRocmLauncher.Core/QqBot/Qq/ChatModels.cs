namespace ComfyUiRocmLauncher.Core.QqBot.Qq;

/// <summary>消息发生在哪种会话里。群聊和单聊的接口路径、被动回复窗口都不一样。</summary>
public enum ChatKind
{
    /// <summary>QQ 群。窗口 5 分钟, 同 msg_id 最多回复 5 次。</summary>
    Group,

    /// <summary>单聊(私信)。窗口 60 分钟, 同 msg_id 最多回复 4 次。</summary>
    C2C,
}

/// <summary>一条进来的 @ / 私聊消息。</summary>
public sealed record ChatMessage(
    string MessageId,
    ChatKind Kind,
    string ConversationOpenId,
    string AuthorOpenId,
    string Content,
    DateTimeOffset ReceivedAt);
