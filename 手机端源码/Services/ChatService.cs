namespace MauiApp1.Services;

/// <summary>一条对话消息的状态（用户发出 → 已送达 → 对方已读）。</summary>
public enum ChatState
{
    Sending = 0,
    Sent = 1,
    Read = 2,
    Failed = 3,
}

public sealed class ChatMessage
{
    public long Id { get; init; }

    /// <summary>true = 我（手机）发出去的；false = 电脑通过嘴巴发来的。</summary>
    public bool FromMe { get; init; } = true;

    /// <summary>text / tts（电脑朗读的文字横幅）/ voice（电脑推来的语音）。</summary>
    public string Kind { get; init; } = "text";

    public string Text { get; set; } = "";

    /// <summary>语音消息的原文（电脑随语音一起发过来），没有就是 null。</summary>
    public string? Quote { get; set; }

    public DateTime At { get; init; } = DateTime.Now;

    public ChatState State { get; set; } = ChatState.Sending;

    /// <summary>给界面直接用的状态文字。</summary>
    public string StateText => !FromMe
        ? (Kind == "voice" ? "收到的语音" : "收到")
        : StateTextOf(State);

    private static string StateTextOf(ChatState state) => state switch
    {
        ChatState.Sending => "发送中…",
        ChatState.Sent => "已送达",
        ChatState.Read => "已读",
        _ => "未送达（电脑没连）",
    };

    public string TimeText => At.ToString("HH:mm:ss");
}

/// <summary>
/// 对话记录：用户在手机上说的话，发给电脑，等电脑回执（ack）之后标记「已读」。
/// 线程安全，界面只读快照。
/// </summary>
public sealed class ChatService
{
    private readonly object _lock = new();
    private readonly List<ChatMessage> _messages = new();
    private readonly HashSet<long> _acked = new();
    private long _nextId = 1;

    /// <summary>消息或状态变化（界面刷新用）。</summary>
    public event Action? Changed;

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _messages.Count;
            }
        }
    }

    public int ReadCount
    {
        get
        {
            lock (_lock)
            {
                return _messages.Count(m => m.FromMe && m.State == ChatState.Read);
            }
        }
    }

    public int PendingCount
    {
        get
        {
            lock (_lock)
            {
                return _messages.Count(m => m.State is ChatState.Sending or ChatState.Sent);
            }
        }
    }

    public IReadOnlyList<ChatMessage> Snapshot()
    {
        lock (_lock)
        {
            return _messages.ToArray();
        }
    }

    public ChatMessage Add(string text)
    {
        ChatMessage message;
        lock (_lock)
        {
            message = new ChatMessage
            {
                Id = _nextId++,
                Text = text,
                At = DateTime.Now,
                State = ChatState.Sending,
            };
            _messages.Add(message);
        }

        Changed?.Invoke();
        return message;
    }

    /// <summary>电脑通过嘴巴发来的消息：直接进对话，状态就是「收到」。</summary>
    public ChatMessage AddIncoming(string text, string kind = "text", string? quote = null)
    {
        ChatMessage message;
        lock (_lock)
        {
            message = new ChatMessage
            {
                Id = _nextId++,
                Text = text,
                At = DateTime.Now,
                State = ChatState.Read,
                FromMe = false,
                Kind = kind,
                Quote = string.IsNullOrWhiteSpace(quote) ? null : quote,
            };
            _messages.Add(message);
        }

        Changed?.Invoke();
        return message;
    }

    /// <summary>更新一条收到的消息（语音时长在涨）。</summary>
    public void UpdateIncoming(ChatMessage message, string text)
    {
        lock (_lock)
        {
            if (!_messages.Contains(message))
            {
                return;
            }

            message.Text = text;
        }

        Changed?.Invoke();
    }

    /// <summary>电脑重新连上时，把「未送达」的消息重新排队（状态回到发送中）。</summary>
    public ChatMessage[] RequeueFailed()
    {
        List<ChatMessage> list;
        lock (_lock)
        {
            list = _messages
                .Where(m => m.FromMe && m.State == ChatState.Failed)
                .ToList();

            foreach (var message in list)
            {
                message.State = ChatState.Sending;
            }
        }

        if (list.Count > 0)
        {
            Changed?.Invoke();
        }

        return list.ToArray();
    }

    public void MarkSent(long id)
    {
        var changed = false;
        lock (_lock)
        {
            var message = _messages.FirstOrDefault(m => m.Id == id);
            if (message is not null && message.State == ChatState.Sending)
            {
                message.State = ChatState.Sent;
                changed = true;
            }
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    public void MarkFailed(long id)
    {
        var changed = false;
        lock (_lock)
        {
            var message = _messages.FirstOrDefault(m => m.Id == id);
            if (message is not null && message.State is ChatState.Sending or ChatState.Sent)
            {
                message.State = ChatState.Failed;
                changed = true;
            }
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>电脑回执：把这些 id 标成已读。返回实际变化的条数。</summary>
    public int MarkRead(IEnumerable<long> ids)
    {
        var changed = 0;
        lock (_lock)
        {
            foreach (var id in ids)
            {
                if (!_acked.Add(id))
                {
                    continue;
                }

                var message = _messages.FirstOrDefault(m => m.Id == id);
                if (message is not null && message.State != ChatState.Read)
                {
                    message.State = ChatState.Read;
                    changed++;
                }
            }
        }

        if (changed > 0)
        {
            Changed?.Invoke();
        }

        return changed;
    }

    /// <summary>还没被确认的 id（可以重发）。</summary>
    public long[] UnackedIds()
    {
        lock (_lock)
        {
            return _messages
                .Where(m => m.State is ChatState.Sent or ChatState.Sending && !_acked.Contains(m.Id))
                .Select(m => m.Id)
                .ToArray();
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _messages.Clear();
            _acked.Clear();
        }

        Changed?.Invoke();
    }
}
