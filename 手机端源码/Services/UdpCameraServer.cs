using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace MauiApp1.Services;

/// <summary>电脑发来的控制指令（eyee_view.py / eye_and_ear.py 的 --set-res 等）。</summary>
public sealed record ControlCommand(string? ResolutionText, double? SleepSeconds, int? Light, int? Mic);

/// <summary>
/// 手机端 UDP 服务器 —— 一块“会拍照的板子”。
///
/// * 绑 0.0.0.0:8080 收电脑的 {"_ask_status":1}，把“最后一个来问我的电脑”记成目标；
/// * 回一条状态 JSON（含 cam / frames / rssi …），电脑端 eyes_view.py 认这几个键；
/// * 之后把摄像头的 JPEG 按 0xEC 分片推到“目标电脑:8081”，电脑那边直接就能看图。
///
/// 心跳由电脑发起（每秒一次），所以这里只需要被动收包 + 主动推流，不需要保活线程；
/// 唯一的主动包是可选的“开机广播”，让没配 IP 的电脑也能一眼发现这台手机。
/// </summary>
public sealed class UdpCameraServer : IDisposable
{
    private readonly object _sync = new();
    private readonly object _sendSync = new();
    private readonly object _audioSendSync = new();
    private readonly byte[] _packet = new byte[4 + CamProtocol.MaxChunkPayload];
    private readonly byte[] _audioPacket = new byte[2 + 4096];

    private Socket? _control;
    private Socket? _video;
    private Socket? _audio;
    private Thread? _rxThread;
    private Thread? _helloThread;
    private volatile bool _running;

    private byte _frameId;
    private byte _audioSeq;
    private IPAddress? _peerAddress;

    // 电脑最近一次查询是从哪个「源端口」发来的：对话要回到这个 socket，而不是视频/音频端口
    private IPEndPoint? _lastQueryFrom;
    private IPAddress? _authorizedPeer;
    private int _peerVideoPort = CamProtocol.VideoPortDefault;
    private int _peerAudioPort = CamProtocol.AudioPortDefault;
    private long _peerSeenTicks;
    private int _controlPort = CamProtocol.ControlPortDefault;
    private int _videoPort = CamProtocol.VideoPortDefault;
    private int _audioPort = CamProtocol.AudioPortDefault;
    private bool _announceEnabled = true;

    private long _queries;
    private long _framesSent;
    private long _chunksSent;
    private long _bytesSent;
    private long _sendErrors;
    private long _dropped;
    private long _audioFramesSent;
    private long _audioBytesSent;
    private long _audioSendErrors;
    private long _audioDropped;
    private long _authFailures;
    private string? _lastError;

    public event Action<LogLevel, string, string>? Log;

    public event Action<ControlCommand>? CommandReceived;

    public event Action<IPAddress>? PeerDiscovered;

    /// <summary>电脑在查询里带了 "ack":[id,...]：它已经收到这些对话。</summary>
    public event Action<long[]>? ChatAckReceived;

    /// <summary>由上层提供状态字段（摄像头是否在跑、分辨率、电量之类）。</summary>
    public Func<Dictionary<string, object?>>? StatusFactory { get; set; }

    public int ControlPort
    {
        get { lock (_sync) { return _controlPort; } }
    }

    public int VideoPort
    {
        get { lock (_sync) { return _videoPort; } }
        set { lock (_sync) { _videoPort = value; } }
    }

    /// <summary>音频要推到的电脑端口。</summary>
    public int AudioPort
    {
        get { lock (_sync) { return _audioPort; } }
        set { lock (_sync) { _audioPort = value; } }
    }

    public bool AnnounceEnabled
    {
        get => _announceEnabled;
        set => _announceEnabled = value;
    }

    public bool IsRunning => _running;

    public string? LastError => _lastError;

    /// <summary>最后一个来查询的电脑地址（视频就往这里推）。</summary>
    public IPAddress? PeerAddress
    {
        get { lock (_sync) { return _peerAddress; } }
    }

    public int PeerVideoPort
    {
        get { lock (_sync) { return _peerVideoPort; } }
    }

    public int PeerAudioPort
    {
        get { lock (_sync) { return _peerAudioPort; } }
    }

    public double PeerAgeSeconds
    {
        get
        {
            var ticks = Interlocked.Read(ref _peerSeenTicks);
            return ticks == 0 ? double.MaxValue : (Environment.TickCount64 - ticks) / 1000.0;
        }
    }

    public bool IsPeerActive(int seconds) => PeerAgeSeconds <= seconds;

    public long Queries => Interlocked.Read(ref _queries);

    public long FramesSent => Interlocked.Read(ref _framesSent);

    public long ChunksSent => Interlocked.Read(ref _chunksSent);

    public long BytesSent => Interlocked.Read(ref _bytesSent);

    public long SendErrors => Interlocked.Read(ref _sendErrors);

    public long DroppedFrames => Interlocked.Read(ref _dropped);

    public long AudioFramesSent => Interlocked.Read(ref _audioFramesSent);

    public long AudioBytesSent => Interlocked.Read(ref _audioBytesSent);

    public long AudioSendErrors => Interlocked.Read(ref _audioSendErrors);

    public long AudioDropped => Interlocked.Read(ref _audioDropped);

    public long AuthFailures => Interlocked.Read(ref _authFailures);

    /// <summary>密码的 SHA-256（null/空 = 不校验）。</summary>
    public string? PasswordHash { get; set; }

    /// <summary>改密码/断开时，清掉当前授权，让旧电脑立刻失效。</summary>
    public void ResetAuthorization()
    {
        lock (_sync)
        {
            _authorizedPeer = null;
            _peerAddress = null;
            _peerSeenTicks = 0;
        }
    }

    /// <summary>这个 IP 是否是「通过密码校验的那个电脑」。</summary>
    public bool IsAuthorized(IPAddress address)
    {
        if (string.IsNullOrEmpty(PasswordHash))
        {
            return true;
        }

        lock (_sync)
        {
            return _authorizedPeer is not null && _authorizedPeer.Equals(address);
        }
    }

    /// <summary>开服。返回 null 表示成功，否则是中文错误。</summary>
    public string? Start(int controlPort, int videoPort)
    {
        Stop();

        lock (_sync)
        {
            _controlPort = controlPort;
            _videoPort = videoPort;
            _peerAddress = null;
            _peerSeenTicks = 0;
            _frameId = 0;
            _audioSeq = 0;
        }

        Socket ctrl;
        try
        {
            ctrl = CreateSocket();
            ctrl.Bind(new IPEndPoint(IPAddress.Any, controlPort));
        }
        catch (Exception ex)
        {
            _lastError = $"UDP {controlPort} 绑定失败：{ex.Message}";
            Log?.Invoke(LogLevel.Error, "NET", _lastError);
            return _lastError;
        }

        Socket? video = null;
        try
        {
            video = CreateSocket();
        }
        catch (Exception ex)
        {
            _lastError = "视频发送端口创建失败：" + ex.Message;
            try
            {
                ctrl.Close();
            }
            catch
            {
                // ignore
            }

            Log?.Invoke(LogLevel.Error, "NET", _lastError);
            return _lastError;
        }

        Socket? audio = null;
        try
        {
            audio = CreateSocket();
        }
        catch (Exception ex)
        {
            // 音频发不出去不影响看画面
            Log?.Invoke(LogLevel.Warn, "NET", "音频发送端口创建失败：" + ex.Message);
        }

        _control = ctrl;
        _video = video;
        _audio = audio;
        _lastError = null;
        _running = true;

        _rxThread = new Thread(ReceiveLoop)
        {
            IsBackground = true,
            Name = "eyes-udp-ctrl",
        };
        _rxThread.Start();

        _helloThread = new Thread(HelloLoop)
        {
            IsBackground = true,
            Name = "eyes-udp-hello",
        };
        _helloThread.Start();

        Log?.Invoke(LogLevel.Ok, "NET", $"控制端口 0.0.0.0:{controlPort} 已监听");
        return null;
    }

    public void Stop()
    {
        _running = false;

        try
        {
            _control?.Close();
        }
        catch
        {
            // ignore
        }

        try
        {
            _video?.Close();
        }
        catch
        {
            // ignore
        }

        try
        {
            _audio?.Close();
        }
        catch
        {
            // ignore
        }

        _control = null;
        _video = null;
        _audio = null;

        lock (_sync)
        {
            _authorizedPeer = null;
        }

        var rx = _rxThread;
        var hello = _helloThread;
        _rxThread = null;
        _helloThread = null;

        try
        {
            rx?.Join(500);
        }
        catch
        {
            // ignore
        }

        try
        {
            hello?.Join(500);
        }
        catch
        {
            // ignore
        }
    }

    /// <summary>把一帧完整 JPEG 分片推给电脑。</summary>
    public bool SendFrame(byte[] jpeg)
    {
        if (jpeg is null || jpeg.Length <= 0)
        {
            return false;
        }

        // 电脑端会把 <=512 字节的帧当坏帧丢掉，这里兜底补长（正常帧原样返回）
        jpeg = CamProtocol.PadIfTooSmall(jpeg);

        IPEndPoint? peer;
        Socket? socket;
        lock (_sync)
        {
            peer = _peerAddress is null ? null : new IPEndPoint(_peerAddress, _peerVideoPort);
            socket = _video;
        }

        if (peer is null || socket is null || !_running)
        {
            Interlocked.Increment(ref _dropped);
            return false;
        }

        var chunkCount = CamProtocol.ChunkCount(jpeg.Length);
        if (chunkCount is <= 0 or > CamProtocol.MaxChunksPerFrame)
        {
            Interlocked.Increment(ref _dropped);
            _lastError = $"画面太大（{jpeg.Length} 字节，需要 {chunkCount} 片，上限 {CamProtocol.MaxChunksPerFrame} 片），请降低分辨率";
            Log?.Invoke(LogLevel.Warn, "NET", _lastError);
            return false;
        }

        lock (_sendSync)
        {
            var frameId = _frameId++;
            for (var index = 0; index < chunkCount; index++)
            {
                var offset = index * CamProtocol.MaxChunkPayload;
                var length = Math.Min(CamProtocol.MaxChunkPayload, jpeg.Length - offset);
                CamProtocol.WriteChunkHeader(_packet, frameId, index, chunkCount);
                Buffer.BlockCopy(jpeg, offset, _packet, 4, length);

                try
                {
                    socket.SendTo(_packet, 0, length + 4, SocketFlags.None, peer);
                }
                catch (Exception ex)
                {
                    var errors = Interlocked.Increment(ref _sendErrors);
                    _lastError = ex.Message;
                    if (errors <= 3)
                    {
                        Log?.Invoke(LogLevel.Warn, "NET", $"发送视频包失败：{ex.Message}");
                    }

                    return false;
                }

                Interlocked.Increment(ref _chunksSent);
            }

            Interlocked.Increment(ref _framesSent);
            Interlocked.Add(ref _bytesSent, jpeg.Length);
        }

        return true;
    }

    /// <summary>
    /// 把用户在手机上输入的一句话发给电脑：0xB2 | UTF-8 JSON {"id","text","ts"}。
    /// 目标用电脑最近一次查询的「源端口」，也就是它等待回包的那个 socket。
    /// </summary>
    public bool SendChat(long id, string text)
    {
        IPEndPoint? target;
        Socket? socket;
        lock (_sync)
        {
            target = _lastQueryFrom;
            socket = _control;
        }

        if (target is null || socket is null || !_running || string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var json = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["id"] = id,
            ["text"] = text,
            ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });

        var packet = new byte[json.Length + 1];
        packet[0] = CamProtocol.ChatMagic;
        Buffer.BlockCopy(json, 0, packet, 1, json.Length);

        try
        {
            socket.SendTo(packet, 0, packet.Length, SocketFlags.None, target);
            return true;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            Log?.Invoke(LogLevel.Warn, "CHAT", "发送对话失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 把一包 PCM 音频推给电脑：0xA5 | 序号 | 16 kHz 单声道 s16le。
    /// 包与包之间独立，丢一包只是少 20 毫秒的声音，不影响后面的。
    /// </summary>
    public bool SendAudio(byte[] pcm)
    {
        if (pcm is null || pcm.Length <= 0 || pcm.Length > 4096)
        {
            Interlocked.Increment(ref _audioDropped);
            return false;
        }

        IPEndPoint? peer;
        Socket? socket;
        lock (_sync)
        {
            peer = _peerAddress is null ? null : new IPEndPoint(_peerAddress, _peerAudioPort);
            socket = _audio;
        }

        if (peer is null || socket is null || !_running)
        {
            Interlocked.Increment(ref _audioDropped);
            return false;
        }

        lock (_audioSendSync)
        {
            _audioPacket[0] = CamProtocol.AudioMagic;
            _audioPacket[1] = _audioSeq++;
            Buffer.BlockCopy(pcm, 0, _audioPacket, 2, pcm.Length);

            try
            {
                socket.SendTo(_audioPacket, 0, pcm.Length + 2, SocketFlags.None, peer);
            }
            catch (Exception ex)
            {
                var errors = Interlocked.Increment(ref _audioSendErrors);
                _lastError = ex.Message;
                if (errors <= 3)
                {
                    Log?.Invoke(LogLevel.Warn, "NET", $"发送音频包失败：{ex.Message}");
                }

                return false;
            }

            Interlocked.Increment(ref _audioFramesSent);
            Interlocked.Add(ref _audioBytesSent, pcm.Length);
        }

        return true;
    }

    public void Dispose() => Stop();

    private static Socket CreateSocket()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        }
        catch
        {
            // ignore
        }

        try
        {
            socket.EnableBroadcast = true;
        }
        catch
        {
            // ignore
        }

        try
        {
            socket.ReceiveBufferSize = 1 << 20;
        }
        catch
        {
            // ignore
        }

        return socket;
    }

    private void ReceiveLoop()
    {
        var buffer = new byte[4096];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        var socket = _control;
        if (socket is null)
        {
            return;
        }

        while (_running)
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

                _lastError = ex.Message;
                Thread.Sleep(30);
                continue;
            }

            if (length <= 0)
            {
                continue;
            }

            try
            {
                HandleDatagram(buffer, length, (IPEndPoint)remote);
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                Log?.Invoke(LogLevel.Warn, "NET", "处理数据包失败：" + ex.Message);
            }
        }
    }

    private void HandleDatagram(byte[] buffer, int length, IPEndPoint from)
    {
        var span = buffer.AsSpan(0, length);
        if (span[0] == CamProtocol.Magic)
        {
            // 视频包不会打到控制口，忽略
            return;
        }

        // 自己发出去的广播会从本机网卡绕回来，不能当成电脑
        if (NetUtil.IsLocal(from.Address))
        {
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(span.ToArray());
        }
        catch
        {
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (root.TryGetProperty("_hello", out var hello) &&
                hello.ValueKind == JsonValueKind.Number && hello.GetInt32() != 0)
            {
                return;
            }

            var isQuery = root.TryGetProperty("_ask_status", out var ask) && ask.ValueKind == JsonValueKind.Number;
            var hasCommand = root.TryGetProperty("resolution", out _) ||
                             root.TryGetProperty("sleep_time", out _) ||
                             root.TryGetProperty("light", out _) ||
                             root.TryGetProperty("mic", out _);

            if (!isQuery && !hasCommand)
            {
                return;
            }

            // 连接密码：只认带正确 token 的电脑
            var token = root.TryGetProperty("token", out var tokenElement) &&
                        tokenElement.ValueKind == JsonValueKind.String
                ? tokenElement.GetString()
                : null;

            if (!LinkAuth.Matches(PasswordHash, token))
            {
                Interlocked.Increment(ref _authFailures);
                Log?.Invoke(LogLevel.Warn, "LOCK", $"密码不对，拒绝 {from.Address} 的查询");
                try
                {
                    var denied = JsonSerializer.SerializeToUtf8Bytes(
                        new Dictionary<string, object?> { ["error"] = "bad_password", ["locked"] = 1 });
                    _control?.SendTo(denied, from);
                }
                catch
                {
                    // ignore
                }

                return;
            }

            // 电脑回执：{"ack":[1,2,3]} —— 它已经收到这些对话
            if (root.TryGetProperty("ack", out var ackElement) && ackElement.ValueKind == JsonValueKind.Array)
            {
                var acked = new List<long>();
                foreach (var item in ackElement.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var id))
                    {
                        acked.Add(id);
                    }
                }

                if (acked.Count > 0)
                {
                    try
                    {
                        ChatAckReceived?.Invoke(acked.ToArray());
                    }
                    catch
                    {
                        // ignore
                    }
                }
            }

            var videoPort = VideoPort;
            var audioPort = AudioPort;

            // 允许客户端在查询里指定它自己的端口（eyes_view.py --port / eye_and_ear.py 自定义端口）
            if (root.TryGetProperty("video_port", out var vp) && vp.ValueKind == JsonValueKind.Number)
            {
                var requested = vp.GetInt32();
                if (requested is > 0 and < 65536)
                {
                    videoPort = requested;
                }
            }

            if (root.TryGetProperty("audio_port", out var ap) && ap.ValueKind == JsonValueKind.Number)
            {
                var requested = ap.GetInt32();
                if (requested is > 0 and < 65536)
                {
                    audioPort = requested;
                }
            }

            var newPeer = false;
            lock (_sync)
            {
                newPeer = _peerAddress is null ||
                          !_peerAddress.Equals(from.Address) ||
                          _peerVideoPort != videoPort ||
                          _peerAudioPort != audioPort;
                _peerAddress = from.Address;
                _peerVideoPort = videoPort;
                _peerAudioPort = audioPort;
                _peerSeenTicks = Environment.TickCount64;
                _authorizedPeer = from.Address;
                _lastQueryFrom = from;
            }

            Interlocked.Increment(ref _queries);

            if (newPeer)
            {
                Log?.Invoke(
                    LogLevel.Ok,
                    "PC",
                    $"电脑已连接 {from.Address}:{from.Port} → 视频发往 {from.Address}:{videoPort}，音频发往 {from.Address}:{audioPort}");
                try
                {
                    PeerDiscovered?.Invoke(from.Address);
                }
                catch
                {
                    // ignore
                }
            }
            else if (Interlocked.Read(ref _queries) % 20 == 1)
            {
                Log?.Invoke(LogLevel.Info, "PC", $"收到查询 #{Interlocked.Read(ref _queries)}（{from.Address}）");
            }

            // 控制指令
            string? resolutionText = null;
            double? sleepSeconds = null;
            int? light = null;
            int? mic = null;

            if (root.TryGetProperty("resolution", out var res) && res.ValueKind == JsonValueKind.String)
            {
                resolutionText = res.GetString();
            }

            if (root.TryGetProperty("sleep_time", out var sleep) && sleep.ValueKind == JsonValueKind.Number)
            {
                sleepSeconds = sleep.GetDouble();
            }

            if (root.TryGetProperty("light", out var lightElement) && lightElement.ValueKind == JsonValueKind.Number)
            {
                light = lightElement.GetInt32();
            }

            if (root.TryGetProperty("mic", out var micElement) && micElement.ValueKind == JsonValueKind.Number)
            {
                mic = micElement.GetInt32();
            }

            if (resolutionText is not null || sleepSeconds is not null || light is not null || mic is not null)
            {
                Log?.Invoke(
                    LogLevel.Info,
                    "PC",
                    $"控制指令：分辨率={resolutionText ?? "-"} 帧间隔={sleepSeconds?.ToString("0.###") ?? "-"}s 补光={light?.ToString() ?? "-"} 麦克风={mic?.ToString() ?? "-"}");

                try
                {
                    CommandReceived?.Invoke(new ControlCommand(resolutionText, sleepSeconds, light, mic));
                }
                catch (Exception ex)
                {
                    Log?.Invoke(LogLevel.Warn, "PC", "应用控制指令失败：" + ex.Message);
                }
            }

            var json = JsonSerializer.SerializeToUtf8Bytes(BuildStatus(false));

            // 回执发给“谁问的”，不硬编码端口 —— 电脑端绑的是 8080，源端口就是 8080
            try
            {
                _control?.SendTo(json, from);
            }
            catch (Exception ex)
            {
                _lastError = "回执发送失败：" + ex.Message;
                Log?.Invoke(LogLevel.Warn, "NET", _lastError);
            }
        }
    }

    private void HelloLoop()
    {
        while (_running)
        {
            for (var i = 0; i < 20 && _running; i++)
            {
                Thread.Sleep(200);
            }

            if (!_running || !_announceEnabled)
            {
                continue;
            }

            if (IsPeerActive(5))
            {
                continue;
            }

            try
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(BuildStatus(true));
                foreach (var target in NetUtil.BroadcastTargets(ControlPort))
                {
                    try
                    {
                        _control?.SendTo(json, target);
                    }
                    catch
                    {
                        // 某个网卡发不出去就算了
                    }
                }
            }
            catch
            {
                // ignore
            }
        }
    }

    private Dictionary<string, object?> BuildStatus(bool hello)
    {
        Dictionary<string, object?> status;
        try
        {
            status = StatusFactory?.Invoke() ?? new Dictionary<string, object?>();
        }
        catch
        {
            status = new Dictionary<string, object?>();
        }

        status["ip"] = status.TryGetValue("ip", out var ip) && ip is not null ? ip : NetUtil.PrimaryIPv4() ?? "0.0.0.0";
        status["cam"] = status.TryGetValue("cam", out var cam) && cam is not null ? cam : false;
        status["frames"] = FramesSent;
        status["control_port"] = ControlPort;
        status["video_port"] = VideoPort;
        status["audio_port"] = AudioPort;
        status["audio_format"] = CamProtocol.AudioFormatText;
        status["audio_frames"] = AudioFramesSent;
        status["server"] = "camera-server-android";
        status["peer"] = PeerAddress?.ToString() ?? string.Empty;

        if (hello)
        {
            status["_hello"] = 1;
        }

        return status;
    }
}
