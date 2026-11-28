using MauiApp1.Services;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;

namespace MauiApp1;

public partial class MainPage : ContentPage
{
    private readonly CameraHub _hub;
    private readonly AppSettings _settings;
    private readonly LogService _log;
    private readonly Queue<string> _miniLog = new();

    private IDispatcherTimer? _timer;
    private DateTime _lastUiFrame = DateTime.MinValue;
    private DateTime _lastRefresh = DateTime.MinValue;
    private bool _autoStartTried;
    private bool _busy;
    private bool _updatingMic;
    private int _messageToken;

    public MainPage(CameraHub hub, AppSettings settings, LogService log)
    {
        InitializeComponent();

        _hub = hub;
        _settings = settings;
        _log = log;

        _hub.FrameCaptured += OnFrameCaptured;
        _hub.MessageReceived += OnHubMessage;
        _hub.StateChanged += (_, _) => MainThread.BeginInvokeOnMainThread(RefreshUi);
        _log.EntryAdded += OnLogEntryAdded;

        foreach (var entry in _log.Snapshot().TakeLast(3))
        {
            _miniLog.Enqueue(entry.Text);
        }

        UpdateMiniLog();

        _updatingMic = true;
        MicSwitch.IsToggled = _settings.Microphone;
        _updatingMic = false;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();

        _timer ??= Dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(400);
        _timer.Tick -= OnTimerTick;
        _timer.Tick += OnTimerTick;
        _timer.Start();

        RefreshUi();

        if (_settings.AutoStart && !_autoStartTried && !_hub.IsRunning)
        {
            _autoStartTried = true;
            Dispatcher.Dispatch(async () => await StartAsync());
        }
    }

    private void OnTimerTick(object? sender, EventArgs e) => RefreshUi();

    private void OnFrameCaptured(object? sender, CameraFrameEventArgs frame)
    {
        // 画面刷新限到 ~7 帧/秒：手机上省电、少一点位图分配，眼睛也看不出差别
        if ((DateTime.Now - _lastUiFrame).TotalMilliseconds < 150)
        {
            return;
        }

        _lastUiFrame = DateTime.Now;
        var jpeg = frame.Jpeg;

        MainThread.BeginInvokeOnMainThread(() =>
        {
            try
            {
                PreviewView.ShowFrame(jpeg);
                PreviewHint.IsVisible = false;
                OverlayChip.IsVisible = true;
                OverlayLabel.Text = $"{frame.Width}×{frame.Height}";
            }
            catch
            {
                // 换帧失败不影响推流
            }
        });
    }

    /// <summary>电脑推来一条提示：顶部弹横幅，过几秒自动消失。</summary>
    private void OnHubMessage(object? sender, MouthMessage message)
    {
        var token = ++_messageToken;

        MainThread.BeginInvokeOnMainThread(() =>
        {
            MessageLabel.Text = message.Text;
            MessageBanner.IsVisible = true;
            MessageBanner.Stroke = message.Speak ? Color.FromArgb("#22C55E") : Color.FromArgb("#38BDF8");

            RefreshUi();

            Dispatcher.DispatchDelayed(TimeSpan.FromSeconds(message.TtlSeconds), () =>
            {
                if (token == _messageToken)
                {
                    MessageBanner.IsVisible = false;
                }
            });
        });
    }

    private void OnLogEntryAdded(object? sender, LogEntry entry)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            _miniLog.Enqueue(entry.Text);
            while (_miniLog.Count > 3)
            {
                _miniLog.Dequeue();
            }

            UpdateMiniLog();
        });
    }

    private void UpdateMiniLog()
    {
        MiniLog.Text = _miniLog.Count == 0 ? "日志会显示在这里" : string.Join("\n", _miniLog);
    }

    private async void OnStartStopClicked(object? sender, EventArgs e)
    {
        if (_busy)
        {
            return;
        }

        if (_hub.IsRunning)
        {
            _busy = true;
            StartButton.IsEnabled = false;
            try
            {
                await _hub.StopAsync();
                _log.Info("SYS", "已手动停止");
            }
            finally
            {
                StartButton.IsEnabled = true;
                _busy = false;
                RefreshUi();
            }

            return;
        }

        await StartAsync();
    }

    private async Task StartAsync()
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        StartButton.IsEnabled = false;

        try
        {
#if ANDROID
            var permission = await Permissions.RequestAsync<Permissions.Camera>();
            if (permission != PermissionStatus.Granted)
            {
                _log.Warn("SYS", "没有相机权限，无法采集");
                await DisplayAlert("需要相机权限", "请允许使用摄像头，否则手机无法当眼睛用。\n\n设置 → 应用 → 大肥鱼也要看 → 权限 → 相机。", "知道了");
                return;
            }

            // 录音权限单独要：不给也能看画面，只是没有声音
            if (_settings.Microphone)
            {
                var micPermission = await Permissions.RequestAsync<Permissions.Microphone>();
                if (micPermission != PermissionStatus.Granted)
                {
                    _settings.Microphone = false;
                    _settings.Save();
                    _log.Warn("MIC", "没有录音权限，只推画面不推声音");
                }
            }
#endif

            var error = await _hub.StartAsync();
            if (error is not null)
            {
                _log.Error("SYS", error);
                await DisplayAlert("启动失败", error, "知道了");
            }
            else
            {
                _log.Ok("SYS", $"服务器已启动：控制 {_settings.ControlPort} / 视频 {_settings.VideoPort}");
            }
        }
        catch (Exception ex)
        {
            _log.Error("SYS", "启动异常：" + ex.Message);
            await DisplayAlert("启动异常", ex.Message, "知道了");
        }
        finally
        {
            StartButton.IsEnabled = true;
            _busy = false;
            RefreshUi();
        }
    }

    private async void OnMicToggled(object? sender, ToggledEventArgs e)
    {
        if (_updatingMic)
        {
            return;
        }

        try
        {
            var error = await _hub.SetMicrophoneAsync(e.Value);
            if (error is not null)
            {
                await DisplayAlert("麦克风打不开", error, "知道了");
            }
        }
        finally
        {
            RefreshUi();
        }
    }

    private async void OnSettingsClicked(object? sender, EventArgs e)
    {
        var page = new SettingsPage(_hub, _settings, _log);
        await Navigation.PushModalAsync(new NavigationPage(page));
    }

    private async void OnLogClicked(object? sender, EventArgs e)
    {
        await Navigation.PushModalAsync(new NavigationPage(new LogPage(_hub, _log)));
    }

    private async void OnHelpClicked(object? sender, EventArgs e)
    {
        await Navigation.PushModalAsync(new NavigationPage(new HelpPage()));
    }

    private void RefreshUi()
    {
        if (_lastRefresh != DateTime.MinValue && (DateTime.Now - _lastRefresh).TotalMilliseconds < 120)
        {
            return;
        }

        _lastRefresh = DateTime.Now;

        var addresses = NetUtil.LocalAddresses();
        var primary = addresses.FirstOrDefault();
        IpValue.Text = primary?.IP ?? "—";
        IpDetail.Text = primary is null ? "未联网" : $"{primary.Interface} · {primary.Kind}";

        PortValue.Text = _settings.ControlPort.ToString();
        PortDetail.Text = _hub.Server.IsRunning
            ? $"监听 · 视频 {_settings.VideoPort}" + (_hub.IsLocked ? " · 已加密 🔒" : string.Empty)
            : "未监听";

        var peer = _hub.Server.PeerAddress;
        var peerAge = _hub.Server.PeerAgeSeconds;
        if (peer is null)
        {
            PeerValue.Text = "等待";
            PeerDetail.Text = "等电脑来查询";
        }
        else
        {
            PeerValue.Text = peer.ToString();
            PeerDetail.Text = peerAge <= 3
                ? $"在线 · {_hub.Server.PeerVideoPort}"
                : peerAge <= CamProtocol.PeerIdleSeconds
                    ? $"{peerAge:0} 秒前查询"
                    : "已离线";
        }

        var running = _hub.IsRunning;
        var cameraOk = _hub.IsCameraRunning;
        var streaming = _hub.IsStreaming;

        if (!running)
        {
            StateLabel.Text = "已停止";
            StateBadge.BackgroundColor = Color.FromArgb("#1F2937");
            StateLabel.TextColor = Color.FromArgb("#9AA7B4");
            StartButton.Text = "启动";
            StartButton.BackgroundColor = Color.FromArgb("#22C55E");
            StartButton.TextColor = Color.FromArgb("#04210F");
            OverlayChip.IsVisible = false;
            if (_hub.LastJpeg is null)
            {
                PreviewHint.IsVisible = true;
                PreviewHint.Text = "点「启动」开始采集\n画面会实时显示在这里并推给电脑";
            }
        }
        else if (!cameraOk)
        {
            StateLabel.Text = "相机异常";
            StateBadge.BackgroundColor = Color.FromArgb("#3B1D1D");
            StateLabel.TextColor = Color.FromArgb("#FCA5A5");
            StartButton.Text = "停止";
            StartButton.BackgroundColor = Color.FromArgb("#EF4444");
            StartButton.TextColor = Color.FromArgb("#2A0606");
        }
        else
        {
            StateLabel.Text = streaming ? "推流中" : "待机";
            StateBadge.BackgroundColor = streaming ? Color.FromArgb("#14361F") : Color.FromArgb("#3A2E12");
            StateLabel.TextColor = streaming ? Color.FromArgb("#4ADE80") : Color.FromArgb("#FBBF24");
            StartButton.Text = "停止";
            StartButton.BackgroundColor = Color.FromArgb("#EF4444");
            StartButton.TextColor = Color.FromArgb("#2A0606");
        }

        var info = _hub.CameraInfo;
        SubTitleLabel.Text = running
            ? info is null
                ? $"UDP 服务器已启动 · 控制 {_settings.ControlPort} / 视频 {_settings.VideoPort}"
                : $"{info.OutputWidth}×{info.OutputHeight} · {_settings.Fps:0.#} 帧/秒 · 旋转 {info.Rotation}°"
            : "等待启动 · 电脑运行 eyes_view.py 即可看画面";

        var frames = _hub.FramesCaptured;
        var sent = _hub.Server.FramesSent;
        var kb = _hub.Server.BytesSent / 1024;
        StatsLabel.Text = running
            ? $"采集 {frames} 帧 · 已推 {sent} 帧 · {kb} KB · {_hub.MeasuredFps:0.0} 帧/秒 · 失败 {_hub.Server.SendErrors}"
            : "未启动";

        var audioRunning = _hub.IsAudioRunning;
        AudioLabel.Text = !running
            ? "声音 待启动"
            : !_settings.Microphone
                ? "声音 已关闭"
                : audioRunning
                    ? $"声音 16k · 已发 {_hub.Server.AudioFramesSent} 包"
                    : "声音 未采集";

        if (running)
        {
            AudioLabel.Text += _hub.MouthTexts > 0 || _hub.MouthSpeechSeconds > 0.05
                ? $" · 收到 {_hub.MouthTexts} 条提示 / {_hub.MouthSpeechSeconds:0.#} 秒语音"
                : string.Empty;
        }
        AudioLevelBar.Progress = Math.Clamp(_hub.AudioLevel, 0, 1);
        AudioLevelBar.ProgressColor = audioRunning ? Color.FromArgb("#22C55E") : Color.FromArgb("#394454");

        if (MicSwitch.IsToggled != _settings.Microphone)
        {
            _updatingMic = true;
            MicSwitch.IsToggled = _settings.Microphone;
            _updatingMic = false;
        }

        if (!running)
        {
            NetLine.Text = "网络：服务器未启动";
        }
        else if (peer is null)
        {
            NetLine.Text = $"网络：正在 UDP {_settings.ControlPort} 上等待电脑查询" +
                           (_settings.Announce ? "（已定时广播，电脑端 --ip auto 也能找到）" : string.Empty);
        }
        else if (peerAge <= CamProtocol.PeerIdleSeconds)
        {
            NetLine.Text = $"网络：{peer}:{_hub.Server.PeerVideoPort} 在线 · {peerAge:0.0} 秒前收到查询 · 连续推流 {sent} 帧";
        }
        else
        {
            NetLine.Text = $"网络：{peer} 已 {peerAge:0} 秒无查询，暂停推流（等电脑重新查询会自动恢复）";
        }

        if (running && _hub.AuthFailures > 0)
        {
            NetLine.Text += $"\n注意：已拒绝 {_hub.AuthFailures} 次未授权连接（密码不对）";
        }

        var lastError = _hub.LastError;
        if (!string.IsNullOrWhiteSpace(lastError) && running)
        {
            NetLine.Text += $"\n注意：{lastError}";
        }

        if (OverlayChip.IsVisible && info is not null)
        {
            OverlayLabel.Text = $"{info.OutputWidth}×{info.OutputHeight} · {_hub.MeasuredFps:0.0} fps";
        }
    }
}
