using System.Diagnostics;
using System.Net;

namespace MauiApp1.Services;

/// <summary>
/// 把“摄像头 + UDP 服务器 + 设置”串起来的调度中心。
///
/// 数据流：摄像头出 JPEG → 这里计数 → 给界面一份显示 → 如果电脑在线且没超时，
/// 立刻交给 UdpCameraServer 分片推出去。电脑端 eyes_view.py 收到的就是这一帧。
/// </summary>
public sealed class CameraHub : IDisposable
{
    private readonly ICameraSource _camera;
    private readonly IAudioSource _audio;
    private readonly IAudioOutput _speaker;
    private readonly ITextSpeaker _tts;
    private readonly MouthServer _mouth = new();
    private readonly AppSettings _settings;
    private readonly LogService _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();

    private long _framesCaptured;
    private long _fpsWindowCount;
    private long _fpsWindowStartTicks = Environment.TickCount64;
    private double _measuredFps;
    private byte[]? _lastJpeg;
    private int _lastWidth;
    private int _lastHeight;
    private DateTime _lastFrameAt = DateTime.MinValue;
    private DateTime _startedAt = DateTime.Now;
    private bool _running;
    private string? _lastError;
    private Thread? _watchThread;
    private volatile bool _watching;
    private bool _peerWasActive;
    private float _audioLevel;
    private long _audioFrames;
    private long _audioErrorCount;

    // 相机看门狗：App 被切后台/锁屏后可能“相机停了但音频还在跑”，表现为有声音没画面
    private long _watchdogFrames = -1;
    private DateTime _watchdogSince = DateTime.Now;
    private DateTime _lastCamRestartAt = DateTime.MinValue;
    private int _camRestarts;

    // 回声抑制：手机放电脑发来的语音/朗读时，暂时别把麦克风声音推回去，
    // 否则电脑那边会把"自己的声音"转写成用户在说话。
    private long _micMuteUntilTicks;

    // 电脑推来的语音：把一串分片合成对话里的一条「语音 · N 秒」
    private ChatMessage? _voiceMessage;
    private string? _pendingVoiceQuote;
    private long _voiceBytes;
    private DateTime _voiceLastAt = DateTime.MinValue;
    private double _voiceShownSeconds;
    private long _micMuteHits;

    public CameraHub(
        ICameraSource camera,
        IAudioSource audio,
        IAudioOutput speaker,
        ITextSpeaker tts,
        AppSettings settings,
        LogService log)
    {
        _camera = camera;
        _audio = audio;
        _speaker = speaker;
        _tts = tts;
        _settings = settings;
        _log = log;

        Server = new UdpCameraServer
        {
            AnnounceEnabled = settings.Announce,
            StatusFactory = BuildStatus,
        };

        Server.Log += (level, tag, message) => _log.Add(level, tag, message);
        Server.CommandReceived += OnCommandReceived;
        Server.ChatAckReceived += ids =>
        {
            var changed = Chat.MarkRead(ids);
            if (changed > 0)
            {
                _log.Ok("CHAT", $"电脑已读 {changed} 条消息");
                RaiseStateChanged();
            }
        };
        Server.PeerDiscovered += OnPeerConnected;

        // 嘴巴只认「通过密码校验的那台电脑」
        _mouth.IsSenderAuthorized = address => Server.IsAuthorized(address);

        _camera.FrameReady += OnFrameReady;
        _camera.Error += (_, message) =>
        {
            _lastError = message;
            _log.Error("CAM", message);
            RaiseStateChanged();
        };

        _audio.FrameReady += OnAudioFrame;
        _audio.Error += (_, message) =>
        {
            Interlocked.Increment(ref _audioErrorCount);
            _log.Error("MIC", message);
            RaiseStateChanged();
        };

        // 嘴巴：电脑推来的文字/语音
        _mouth.Log += (level, tag, message) => _log.Add(level, tag, message);
        _mouth.MessageReceived += OnMouthMessage;
        _mouth.SpeechReceived += OnSpeechChunk;
        _mouth.VoiceTextReceived += text =>
        {
            _pendingVoiceQuote = text;
            _log.Info("CHAT", "语音原文：" + text);
        };
        _mouth.StopRequested += OnMouthStopRequested;
    }

    /// <summary>相机连续多少秒没有新帧就认为卡住了（1 fps 也够宽松）。</summary>
    private static readonly int CameraStallSeconds = EnvInt("EYES_CAM_STALL_SECONDS", 6);

    /// <summary>两次自动重启之间的冷却，避免反复重启。</summary>
    private static readonly int CameraRestartCooldownSeconds = EnvInt("EYES_CAM_RESTART_COOLDOWN", 25);

    private static int EnvInt(string name, int fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return int.TryParse(raw, out var value) && value >= 0 ? value : fallback;
    }

    public event EventHandler? StateChanged;

    public event EventHandler<CameraFrameEventArgs>? FrameCaptured;

    public UdpCameraServer Server { get; }

    public AppSettings Settings => _settings;

    public bool IsRunning => _running;

    public bool IsCameraRunning => _camera.IsRunning;

    public CameraInfoSnapshot? CameraInfo => _camera.Info;

    public byte[]? LastJpeg => _lastJpeg;

    public int LastWidth => _lastWidth;

    public int LastHeight => _lastHeight;

    public DateTime LastFrameAt => _lastFrameAt;

    public double MeasuredFps => _measuredFps;

    public long FramesCaptured => Interlocked.Read(ref _framesCaptured);

    public string? LastError => _lastError ?? Server.LastError;

    /// <summary>麦克风是否真的在采集（还要看设置里的开关）。</summary>
    public bool IsAudioRunning => _audio.IsRunning && _settings.Microphone;

    /// <summary>0~1 的实时音量，界面每 400ms 读一次。</summary>
    public float AudioLevel => _settings.Microphone ? Volatile.Read(ref _audioLevel) : 0;

    public long AudioFrames => Interlocked.Read(ref _audioFrames);

    /// <summary>收到电脑推来的文字条数 / 语音总时长 / 最后一条文字。</summary>
    public long MouthTexts => _mouth.TextCount;

    public double MouthSpeechSeconds => _mouth.SpeechSeconds;

    public string LastMouthText => _mouth.LastText;

    public bool IsSpeakerRunning => _speaker.IsRunning;

    public MouthServer Mouth => _mouth;

    /// <summary>手机 → 电脑的对话（带已读回执）。</summary>
    public ChatService Chat { get; } = new();

    /// <summary>是否设了连接密码。</summary>
    public bool IsLocked => !string.IsNullOrEmpty(_settings.Password);

    public long AuthFailures => Server.AuthFailures;

    /// <summary>电脑推来一条提示（界面用它弹横幅）。</summary>
    public event EventHandler<MouthMessage>? MessageReceived;

    /// <summary>电脑在这一刻还在查询、并且画面正在发。</summary>
    public bool IsStreaming =>
        _running && _camera.IsRunning && Server.IsRunning && Server.IsPeerActive(CamProtocol.PeerIdleSeconds);

    public async Task<string?> StartAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Server.IsRunning)
            {
                Server.PasswordHash = LinkAuth.Hash(_settings.Password);
                _mouth.RequiredToken = Server.PasswordHash;
                var serverError = Server.Start(_settings.ControlPort, _settings.VideoPort);
                if (!Server.IsRunning)
                {
                    _lastError = serverError;
                    return serverError;
                }

                PlatformSupport.AcquireLocks();
            }

            Server.AudioPort = _settings.AudioPort;

            var mouthError = _mouth.Start(_settings.MouthPort);
            if (mouthError is not null)
            {
                _log.Warn("MOUTH", mouthError);
            }

            var speakerError = await _speaker.StartAsync().ConfigureAwait(false);
            if (speakerError is not null)
            {
                _log.Warn("MOUTH", speakerError);
            }

            StartPeerWatcher();

            var cameraError = await EnsureCameraAsync().ConfigureAwait(false);
            _running = true;
            _startedAt = DateTime.Now;

            if (cameraError is null)
            {
                // 麦克风失败不影响看画面，错误只记录
                await EnsureAudioAsync().ConfigureAwait(false);
            }

            return cameraError;
        }
        finally
        {
            _gate.Release();
            RaiseStateChanged();
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _running = false;
            StopPeerWatcher();
            _tts.Stop();
            await _speaker.StopAsync().ConfigureAwait(false);
            _mouth.Stop();
            await _audio.StopAsync().ConfigureAwait(false);
            await _camera.StopAsync().ConfigureAwait(false);
            Server.Stop();
            PlatformSupport.ReleaseLocks();
            _log.Info("SYS", "服务器已停止");
        }
        finally
        {
            _gate.Release();
            RaiseStateChanged();
        }
    }

    /// <summary>设置页点“应用”之后调用：端口变了重开服务器，其余重启摄像头。</summary>
    public async Task ApplySettingsAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var portsChanged = Server.IsRunning &&
                               (Server.ControlPort != _settings.ControlPort ||
                                Server.VideoPort != _settings.VideoPort ||
                                Server.AudioPort != _settings.AudioPort);

            if (portsChanged)
            {
                _log.Info("NET", $"端口变更 → 控制 {_settings.ControlPort} / 视频 {_settings.VideoPort} / 音频 {_settings.AudioPort}");
                Server.Stop();
                Server.Start(_settings.ControlPort, _settings.VideoPort);
            }
            else
            {
                Server.VideoPort = _settings.VideoPort;
            }

            Server.AudioPort = _settings.AudioPort;
            Server.AnnounceEnabled = _settings.Announce;

            var newHash = LinkAuth.Hash(_settings.Password);
            if (!string.Equals(newHash, Server.PasswordHash, StringComparison.Ordinal))
            {
                // 密码变了：把已经连上的电脑踢掉，重新认证
                Server.ResetAuthorization();
                _peerWasActive = false;
                _log.Info("LOCK", newHash is null ? "已取消连接密码" : "连接密码已更新，需要重新认证");
            }

            Server.PasswordHash = newHash;
            _mouth.RequiredToken = newHash;

            if (_mouth.IsRunning && _mouth.Port != _settings.MouthPort)
            {
                _log.Info("MOUTH", $"嘴巴端口变更 → {_settings.MouthPort}");
                _mouth.Stop();
                _mouth.Start(_settings.MouthPort);
            }

            await _audio.StopAsync().ConfigureAwait(false);
            await _camera.StopAsync().ConfigureAwait(false);
            _lastError = null;

            // 没在运行的时候改设置，只记下来，不要把摄像头/麦克风单独点亮
            if (_running)
            {
                var error = await EnsureCameraAsync().ConfigureAwait(false);
                if (error is null)
                {
                    await EnsureAudioAsync().ConfigureAwait(false);
                }
                else
                {
                    _lastError = error;
                }
            }

            _settings.Save();
        }
        finally
        {
            _gate.Release();
            RaiseStateChanged();
        }
    }

    public async Task<string?> RestartCameraAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _camera.StopAsync().ConfigureAwait(false);
            var error = await EnsureCameraAsync().ConfigureAwait(false);
            if (error is not null)
            {
                _lastError = error;
            }

            return error;
        }
        finally
        {
            _gate.Release();
            RaiseStateChanged();
        }
    }

    public Task<string?> SetTorchAsync(bool on)
    {
        _settings.Torch = on;
        _settings.Save();
        return _camera.ApplyTorchAsync(on);
    }

    /// <summary>
    /// 把手动输入的一句话发给电脑；成功时消息状态是「已送达」，等电脑回执后变「已读」。
    /// 返回 null 表示成功，否则是给界面看的中文原因。
    /// </summary>
    public string? SendChat(string text)
    {
        text = (text ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return "内容为空";
        }

        if (text.Length > 500)
        {
            text = text[..500];
        }

        var message = Chat.Add(text);

        if (!Server.IsPeerActive(CamProtocol.PeerIdleSeconds))
        {
            Chat.MarkFailed(message.Id);
            _log.Warn("CHAT", "电脑没连，消息没发出去");
            return "电脑没连";
        }

        if (!Server.SendChat(message.Id, text))
        {
            Chat.MarkFailed(message.Id);
            return "发送失败";
        }

        Chat.MarkSent(message.Id);
        _log.Info("CHAT", "已发送：" + text);
        RaiseStateChanged();
        return null;
    }

    /// <summary>开关麦克风（界面开关、电脑发 {"mic":0/1} 都走这里）。</summary>
    public async Task<string?> SetMicrophoneAsync(bool on)
    {
        _settings.Microphone = on;
        _settings.Save();

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!on)
            {
                await _audio.StopAsync().ConfigureAwait(false);
                Volatile.Write(ref _audioLevel, 0);
                _log.Info("MIC", "麦克风已关闭");
                return null;
            }

            if (!_running)
            {
                return null;
            }

            var error = await EnsureAudioAsync().ConfigureAwait(false);
            if (error is not null)
            {
                _lastError = error;
                _settings.Microphone = false;
                _settings.Save();
            }

            return error;
        }
        finally
        {
            _gate.Release();
            RaiseStateChanged();
        }
    }

    public void Dispose()
    {
        try
        {
            _camera.FrameReady -= OnFrameReady;
            _camera.Dispose();
        }
        catch
        {
            // ignore
        }

        try
        {
            _audio.FrameReady -= OnAudioFrame;
            _audio.Dispose();
        }
        catch
        {
            // ignore
        }

        try
        {
            _mouth.Dispose();
            _speaker.Dispose();
            _tts.Dispose();
        }
        catch
        {
            // ignore
        }

        Server.Dispose();
        _gate.Dispose();
    }

    private async Task<string?> EnsureCameraAsync()
    {
        if (_camera.IsRunning)
        {
            _camera.SetFps(_settings.Fps);
            _camera.SetQuality(_settings.JpegQuality);
            if (_settings.Torch)
            {
                await _camera.ApplyTorchAsync(true).ConfigureAwait(false);
            }

            return null;
        }

        var config = _settings.ToCameraConfig();
        var error = await _camera.StartAsync(config).ConfigureAwait(false);
        if (error is not null)
        {
            _lastError = error;
            _log.Error("CAM", "摄像头启动失败：" + error);
            return error;
        }

        var info = _camera.Info;
        if (info is not null)
        {
            _log.Ok(
                "CAM",
                $"摄像头已启动 · 输出 {info.OutputWidth}×{info.OutputHeight} · 旋转 {info.Rotation}° · {_settings.Fps:0.#} 帧/秒");
        }

        return null;
    }

    private async Task<string?> EnsureAudioAsync()
    {
        if (!_settings.Microphone)
        {
            if (_audio.IsRunning)
            {
                await _audio.StopAsync().ConfigureAwait(false);
            }

            return null;
        }

        if (_audio.IsRunning)
        {
            return null;
        }

        var error = await _audio.StartAsync().ConfigureAwait(false);
        if (error is not null)
        {
            _log.Warn("MIC", "麦克风没起来：" + error);
            return error;
        }

        _log.Ok("MIC", $"麦克风已启动 · {CamProtocol.AudioFormatText} · 每包 {CamProtocol.AudioFrameMilliseconds}ms");
        return null;
    }

    private void OnFrameReady(object? sender, CameraFrameEventArgs frame)
    {
        Interlocked.Increment(ref _framesCaptured);

        lock (_stateLock)
        {
            _lastJpeg = frame.Jpeg;
            _lastWidth = frame.Width;
            _lastHeight = frame.Height;
            _lastFrameAt = frame.Timestamp;
        }

        MeasureFps();

        FrameCaptured?.Invoke(this, frame);

        if (!_running || !Server.IsRunning)
        {
            return;
        }

        // 电脑 15 秒没来查询就当它走了，省电（和板子的行为一致）
        if (!Server.IsPeerActive(CamProtocol.PeerIdleSeconds))
        {
            return;
        }

        Server.SendFrame(frame.Jpeg);
    }

    private void OnAudioFrame(object? sender, AudioFrameEventArgs frame)
    {
        Interlocked.Increment(ref _audioFrames);

        if (Environment.TickCount64 < Interlocked.Read(ref _micMuteUntilTicks))
        {
            // 手机正在出声（朗读/播放电脑发来的语音），这段先不推，避免回声被打成文字
            Interlocked.Increment(ref _micMuteHits);
            Volatile.Write(ref _audioLevel, 0);
            return;
        }

        Volatile.Write(ref _audioLevel, frame.Level);

        if (!_settings.Microphone || !_running || !Server.IsRunning)
        {
            return;
        }

        if (!Server.IsPeerActive(CamProtocol.PeerIdleSeconds))
        {
            return;
        }

        Server.SendAudio(frame.Pcm);
    }

    private void OnPeerConnected(IPAddress address)
    {
        _log.Ok("PC", $"电脑已连接 {address} → 视频 {Server.VideoPort}，音频 {Server.AudioPort}");
        _peerWasActive = true;

        // 电脑不在线时发的消息：它一回来就补发，别让用户看到一堆「未送达」
        var retry = Chat.RequeueFailed();
        if (retry.Length > 0)
        {
            var sent = 0;
            foreach (var message in retry)
            {
                if (Server.SendChat(message.Id, message.Text))
                {
                    Chat.MarkSent(message.Id);
                    sent++;
                }
            }

            _log.Info("CHAT", $"电脑回来了，补发 {sent} 条未送达消息");
        }

        if (_settings.Chimes)
        {
            try
            {
                // “叮铃铃”
                _log.Info("SND", "叮铃铃（电脑连上了）");
                _speaker.Enqueue(ChimeFactory.Ring());
            }
            catch (Exception ex)
            {
                Debug.WriteLine("播放连接提示音失败：" + ex.Message);
            }
        }
    }

    private void StartPeerWatcher()
    {
        if (_watching)
        {
            return;
        }

        _watching = true;
        _watchThread = new Thread(WatcherLoop)
        {
            IsBackground = true,
            Name = "eyes-peer-watch",
        };
        _watchThread.Start();
    }

    private void StopPeerWatcher()
    {
        _watching = false;
        var thread = _watchThread;
        _watchThread = null;
        try
        {
            thread?.Join(500);
        }
        catch
        {
            // ignore
        }
    }

    /// <summary>
    /// 盯着电脑还在不在：超过 5 秒没有查询就算断开，播一声“嘟嘟嘟”。
    /// （推流本身用的是 15 秒超时，断开提示音给短一点，反馈更快。）
    /// </summary>
    private void WatcherLoop()
    {
        while (_watching)
        {
            try
            {
                var active = Server.IsRunning && Server.IsPeerActive(5);
                if (_peerWasActive && !active)
                {
                    _log.Info("PC", "电脑断开了");
                    if (_settings.Chimes)
                    {
                        _log.Info("SND", "嘟嘟嘟（电脑断开了）");
                        _speaker.Enqueue(ChimeFactory.Bye());
                    }
                }

                _peerWasActive = active;

                CheckCameraWatchdog();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("断线监视异常：" + ex.Message);
            }

            Thread.Sleep(500);
        }
    }

    /// <summary>
    /// 相机看门狗：连续 6 秒没有新帧就自动重启一次相机（冷却 25 秒）。
    /// 典型场景：App 切到后台/锁屏后相机被系统释放，音频线程却还在跑——用户会以为“画面坏了”。
    /// </summary>
    private void CheckCameraWatchdog()
    {
        if (!_running || !Server.IsRunning || !_camera.IsRunning)
        {
            _watchdogFrames = -1;
            return;
        }

        var frames = Interlocked.Read(ref _framesCaptured);

        if (_watchdogFrames < 0 || frames != _watchdogFrames)
        {
            _watchdogFrames = frames;
            _watchdogSince = DateTime.Now;
            return;
        }

        var silent = DateTime.Now - _watchdogSince;
        if (silent.TotalSeconds < CameraStallSeconds)
        {
            return;
        }

        if ((DateTime.Now - _lastCamRestartAt).TotalSeconds < CameraRestartCooldownSeconds)
        {
            return;
        }

        _lastCamRestartAt = DateTime.Now;
        var attempt = Interlocked.Increment(ref _camRestarts);
        _log.Warn("CAM", $"相机 {silent.TotalSeconds:0} 秒没有画面，自动重启（第 {attempt} 次）");
        _watchdogSince = DateTime.Now;
        _ = RestartCameraAsync();
    }

    private void OnMouthMessage(MouthMessage message)
    {
        if (message.Speak)
        {
            // 估算朗读时长（中文约 4~5 字/秒），期间闭麦 + 尾巴 0.5 秒
            var estimateMs = Math.Clamp(message.Text.Length * 230L + 500L, 1200L, 20000L);
            Interlocked.Exchange(ref _micMuteUntilTicks, Environment.TickCount64 + estimateMs);

            try
            {
                _tts.Speak(message.Text);
            }
            catch
            {
                // 朗读失败不影响横幅显示
            }
        }

        Chat.AddIncoming(message.Text, message.Speak ? "tts" : "text");
        _log.Info("CHAT", "收到电脑的消息：" + message.Text);

        MessageReceived?.Invoke(this, message);
        RaiseStateChanged();
    }

    private void OnSpeechChunk(byte[] pcm)
    {
        if (pcm.Length == 0)
        {
            return;
        }

        if (!_speaker.IsRunning)
        {
            // 启动失败过就再试一次（比如刚插上耳机）
            _ = _speaker.StartAsync();
        }

        // 16k/单声道/16bit = 32000 字节/秒；边收边播，所以闭麦时长≈这段音频 + 0.4 秒尾巴
        var playMs = pcm.Length * 1000L / 32000 + 400L;
        Interlocked.Exchange(ref _micMuteUntilTicks, Environment.TickCount64 + playMs);

        // 对话里也留一条「语音 · N 秒」（分片累计，断流 1.2 秒就算新的一条）
        var now = DateTime.Now;
        if (_voiceMessage is null || (now - _voiceLastAt).TotalSeconds > 1.2)
        {
            _voiceMessage = Chat.AddIncoming("语音 · 0.0 秒", "voice", _pendingVoiceQuote);
            _pendingVoiceQuote = null;
            _voiceBytes = 0;
            _voiceShownSeconds = 0;
        }

        _voiceBytes += pcm.Length;
        _voiceLastAt = now;

        var seconds = _voiceBytes / 32000.0;
        if (seconds - _voiceShownSeconds >= 0.4)
        {
            _voiceShownSeconds = seconds;
            Chat.UpdateIncoming(_voiceMessage, $"语音 · {seconds:0.0} 秒");
        }

        _speaker.Enqueue(pcm);
    }

    private void OnMouthStopRequested()
    {
        _tts.Stop();
        _speaker.Flush();
    }

    private void MeasureFps()
    {
        Interlocked.Increment(ref _fpsWindowCount);
        var now = Environment.TickCount64;
        var window = Interlocked.Read(ref _fpsWindowStartTicks);
        var elapsed = (now - window) / 1000.0;
        if (elapsed < 1.0)
        {
            return;
        }

        var count = Interlocked.Exchange(ref _fpsWindowCount, 0);
        Interlocked.Exchange(ref _fpsWindowStartTicks, now);
        _measuredFps = count / elapsed;
    }

    private void OnCommandReceived(ControlCommand command)
    {
        var needRestart = false;

        if (command.ResolutionText is not null &&
            CamProtocol.TryParseResolution(command.ResolutionText, out var width, out var height))
        {
            var wasMax = _settings.UseMaxResolution;
            _settings.UseMaxResolution = false;
            if (width != _settings.ResolutionWidth || height != _settings.ResolutionHeight || wasMax)
            {
                _settings.SetResolution(width, height);
                needRestart = true;
                _log.Info("CAM", $"电脑要求切换分辨率 → {_settings.ResolutionLabel}" + (wasMax ? $"（原为 {CamProtocol.MaxResolutionChoice}）" : string.Empty));
            }
        }

        if (command.SleepSeconds is double sleep && sleep > 0)
        {
            var fps = Math.Clamp(1.0 / sleep, 0.1, 30);
            _settings.Fps = Math.Round(fps, 2);
            _camera.SetFps(_settings.Fps);
        }

        if (command.Light is int light)
        {
            var on = light > 0;
            _settings.Torch = on;
            _ = _camera.ApplyTorchAsync(on);
        }

        if (command.Mic is int mic)
        {
            _ = SetMicrophoneAsync(mic > 0);
        }

        _settings.Save();

        if (needRestart)
        {
            _ = RestartCameraAsync();
        }

        RaiseStateChanged();
    }

    private Dictionary<string, object?> BuildStatus()
    {
        var info = _camera.Info;
        var uptime = (DateTime.Now - _startedAt).TotalSeconds;

        return new Dictionary<string, object?>
        {
            ["ip"] = NetUtil.PrimaryIPv4() ?? "0.0.0.0",
            ["cam"] = _camera.IsRunning,
            ["sd"] = true,
            ["frames"] = Server.FramesSent,
            ["cam_restarts"] = Volatile.Read(ref _camRestarts),
            ["rssi"] = PlatformSupport.ReadWifiRssi(),
            ["watch"] = 1,
            ["saved"] = 0,
            ["fps"] = Math.Round(_settings.Fps, 2),
            ["sleep_time"] = Math.Round(1.0 / Math.Max(_settings.Fps, 0.1), 4),
            ["res"] = info is null
                ? _settings.ResolutionText
                : CamProtocol.FormatResolution(info.OutputWidth, info.OutputHeight),
            ["light"] = _settings.Torch ? 80 : 0,
            ["sfail"] = Server.SendErrors,
            ["drop"] = Server.DroppedFrames,
            ["quality"] = _settings.JpegQuality,
            ["mic"] = IsAudioRunning,
            ["audio_port"] = _settings.AudioPort,
            ["audio_rate"] = CamProtocol.AudioSampleRate,
            ["audio_ch"] = CamProtocol.AudioChannels,
            ["audio_ms"] = CamProtocol.AudioFrameMilliseconds,
            ["audio_level"] = (int)Math.Round(AudioLevel * 100),
            ["audio_pkts"] = Server.AudioFramesSent,
            ["mouth_port"] = _settings.MouthPort,
            ["mouth_texts"] = _mouth.TextCount,
            ["mouth_audio_ms"] = (int)Math.Round(_mouth.SpeechSeconds * 1000),
            ["mouth_last"] = _mouth.LastText,
            ["mouth_playing"] = _speaker.IsRunning,
            ["mic_muted"] = Environment.TickCount64 < Interlocked.Read(ref _micMuteUntilTicks),
            ["chat_total"] = Chat.Count,
            ["chat_read"] = Chat.ReadCount,
            ["chat_pending"] = Chat.PendingCount,
            ["chat_in"] = Chat.Snapshot().Count(m => !m.FromMe),
            ["locked"] = IsLocked,
            ["auth_fail"] = Server.AuthFailures,
            ["uptime"] = (int)uptime,
            ["app"] = "camera-server-android",
        };
    }

    private void RaiseStateChanged()
    {
        try
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("StateChanged 处理异常：" + ex.Message);
        }
    }
}
