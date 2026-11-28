using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace MauiApp1.Services;

/// <summary>
/// “嘴巴”的入口：在 UDP 8083 上收电脑推来的提示。
///
/// 两种包（都在这个端口上）：
///   0xB1 | UTF-8 JSON   —— 文字，{"id":1,"text":"该喝水了","speak":1,"ttl":8}
///                          电脑会把同一条连发 3 次，靠 id 去重
///   0xA6 | 序号 | PCM   —— 声音，16 kHz / 单声道 / s16le
///
/// 收到文字 → 界面横幅 + 可选语音朗读；收到 PCM → 交给 IAudioOutput 放出来。
/// </summary>
public sealed class MouthServer : IDisposable
{
    private readonly object _sync = new();
    private readonly HashSet<int> _seenIds = new();
    private readonly Queue<int> _seenOrder = new();

    private Socket? _socket;
    private Thread? _thread;
    private volatile bool _running;
    private int _port = CamProtocol.MouthPortDefault;

    private long _texts;
    private long _speechBytes;
    private long _packets;
    private long _badPackets;
    private string _lastText = string.Empty;
    private DateTime _lastTextAt = DateTime.MinValue;
    private string _lastFrom = string.Empty;
    private long _rejected;

    public event Action<MouthMessage>? MessageReceived;

    public event Action<byte[]>? SpeechReceived;

    /// <summary>语音原文（0xA7）：电脑在推语音之前先发一句"这段语音说的是什么"。</summary>
    public event Action<string>? VoiceTextReceived;

    public event Action? StopRequested;

    public event Action<LogLevel, string, string>? Log;

    public bool IsRunning => _running;

    /// <summary>由上层注入：只有「通过密码校验的那台电脑」的嘴巴包才收。</summary>
    public Func<IPAddress, bool>? IsSenderAuthorized { get; set; }

    /// <summary>密码的 SHA-256；文字包必须带同样的 token（null = 不校验）。</summary>
    public string? RequiredToken { get; set; }

    public long Rejected => Interlocked.Read(ref _rejected);

    public int Port
    {
        get { lock (_sync) { return _port; } }
    }

    public long TextCount => Interlocked.Read(ref _texts);

    public long SpeechBytes => Interlocked.Read(ref _speechBytes);

    /// <summary>收到的语音总时长（按 16k/16bit 折算）。</summary>
    public double SpeechSeconds => Interlocked.Read(ref _speechBytes) / (double)(CamProtocol.AudioSampleRate * 2);

    public string LastText => _lastText;

    public DateTime LastTextAt => _lastTextAt;

    public string LastFrom => _lastFrom;

    public string? LastError { get; private set; }

    public string? Start(int port)
    {
        Stop();

        Socket socket;
        try
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            try
            {
                socket.ReceiveBufferSize = 1 << 20;
            }
            catch
            {
                // ignore
            }

            socket.Bind(new IPEndPoint(IPAddress.Any, port));
        }
        catch (Exception ex)
        {
            LastError = $"UDP {port} 绑定失败：{ex.Message}";
            Log?.Invoke(LogLevel.Error, "MOUTH", LastError);
            return LastError;
        }

        lock (_sync)
        {
            _port = port;
            _socket = socket;
            _running = true;
            _seenIds.Clear();
            _seenOrder.Clear();
        }

        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "eyes-mouth",
        };
        _thread.Start();

        LastError = null;
        Log?.Invoke(LogLevel.Ok, "MOUTH", $"嘴巴已就绪：UDP 0.0.0.0:{port}（收电脑推来的文字/语音）");
        return null;
    }

    public void Stop()
    {
        _running = false;

        try
        {
            _socket?.Close();
        }
        catch
        {
            // ignore
        }

        var thread = _thread;
        _thread = null;
        _socket = null;
        try
        {
            thread?.Join(500);
        }
        catch
        {
            // ignore
        }
    }

    public void Dispose() => Stop();

    private void Loop()
    {
        var buffer = new byte[4096];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        var socket = _socket;

        while (_running && socket is not null)
        {
            int length;
            try
            {
                length = socket.ReceiveFrom(buffer, ref remote);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (!_running)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!_running)
                {
                    break;
                }

                LastError = ex.Message;
                Thread.Sleep(20);
                continue;
            }

            if (length < 2)
            {
                continue;
            }

            Interlocked.Increment(ref _packets);

            try
            {
                Handle(buffer, length, (IPEndPoint)remote);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _badPackets);
                Log?.Invoke(LogLevel.Warn, "MOUTH", "解析嘴巴数据包失败：" + ex.Message);
            }
        }
    }

    private void Handle(byte[] buffer, int length, IPEndPoint from)
    {
        var check = IsSenderAuthorized;
        if (check is not null && !check(from.Address))
        {
            var rejected = Interlocked.Increment(ref _rejected);
            if (rejected % 20 == 1)
            {
                Log?.Invoke(LogLevel.Warn, "MOUTH", $"忽略未授权来源 {from.Address} 的嘴巴数据包");
            }

            return;
        }

        var magic = buffer[0];
        _lastFrom = from.Address.ToString();

        if (magic == CamProtocol.SpeechMagic)
        {
            if (length <= 2)
            {
                return;
            }

            var pcm = new byte[length - 2];
            Buffer.BlockCopy(buffer, 2, pcm, 0, pcm.Length);
            Interlocked.Add(ref _speechBytes, pcm.Length);
            SpeechReceived?.Invoke(pcm);
            return;
        }

        if (magic == CamProtocol.VoiceTextMagic)
        {
            if (length > 1)
            {
                try
                {
                    using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(buffer, 1, length - 1));
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object &&
                        root.TryGetProperty("text", out var textElement) &&
                        textElement.ValueKind == JsonValueKind.String)
                    {
                        var text = textElement.GetString();
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            VoiceTextReceived?.Invoke(text!.Trim());
                        }
                    }
                }
                catch
                {
                    // 原文丢了不影响语音播放
                }
            }

            return;
        }

        if (magic != CamProtocol.MouthMagic)
        {
            Interlocked.Increment(ref _badPackets);
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(buffer.AsSpan(1, length - 1).ToArray());
        }
        catch
        {
            Interlocked.Increment(ref _badPackets);
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (root.TryGetProperty("stop", out var stop) &&
                stop.ValueKind == JsonValueKind.Number && stop.GetInt32() != 0)
            {
                Log?.Invoke(LogLevel.Info, "MOUTH", "电脑要求停止播放/朗读");
                StopRequested?.Invoke();
                return;
            }

            // 文字包再校验一次 token：光靠 IP 挡不住同网段伪造
            var token = root.TryGetProperty("token", out var tokenElement) &&
                        tokenElement.ValueKind == JsonValueKind.String
                ? tokenElement.GetString()
                : null;

            if (!LinkAuth.Matches(RequiredToken, token))
            {
                var rejected = Interlocked.Increment(ref _rejected);
                if (rejected % 20 == 1)
                {
                    Log?.Invoke(LogLevel.Warn, "MOUTH", $"忽略 token 不对的嘴巴文字（{from.Address}）");
                }

                return;
            }

            var id = root.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.Number
                ? idElement.GetInt32()
                : 0;
            var text = root.TryGetProperty("text", out var textElement) && textElement.ValueKind == JsonValueKind.String
                ? textElement.GetString() ?? string.Empty
                : string.Empty;
            var speak = !root.TryGetProperty("speak", out var speakElement) ||
                        speakElement.ValueKind != JsonValueKind.Number ||
                        speakElement.GetInt32() != 0;
            var ttl = root.TryGetProperty("ttl", out var ttlElement) && ttlElement.ValueKind == JsonValueKind.Number
                ? ttlElement.GetDouble()
                : 8.0;

            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            if (text.Length > CamProtocol.MouthMaxTextBytes)
            {
                text = text.Substring(0, CamProtocol.MouthMaxTextBytes);
            }

            // 同一条消息电脑会连发几次，这里按 id 去重
            if (id != 0 && IsDuplicate(id))
            {
                return;
            }

            Interlocked.Increment(ref _texts);
            _lastText = text;
            _lastTextAt = DateTime.Now;

            Log?.Invoke(LogLevel.Info, "MOUTH", $"收到提示（{from.Address}）：{text}");

            MessageReceived?.Invoke(new MouthMessage(id, text, speak, Math.Clamp(ttl, 2, 120)));
        }
    }

    private bool IsDuplicate(int id)
    {
        lock (_sync)
        {
            if (_seenIds.Contains(id))
            {
                return true;
            }

            _seenIds.Add(id);
            _seenOrder.Enqueue(id);
            while (_seenOrder.Count > 64)
            {
                _seenIds.Remove(_seenOrder.Dequeue());
            }

            return false;
        }
    }
}
