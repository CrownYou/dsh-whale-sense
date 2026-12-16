using Microsoft.Maui.Storage;

namespace MauiApp1.Services;

/// <summary>用户的偏好设置，存在 Preferences 里，重启 App 还在。</summary>
public sealed class AppSettings
{
    public const string RotationAuto = "自动";

    public static readonly string[] RotationModes = { RotationAuto, "0°", "90°", "180°", "270°" };

    public AppSettings()
    {
        Load();
    }

    public int ControlPort { get; set; } = CamProtocol.ControlPortDefault;

    public int VideoPort { get; set; } = CamProtocol.VideoPortDefault;

    /// <summary>音频要推给电脑的端口。</summary>
    public int AudioPort { get; set; } = CamProtocol.AudioPortDefault;

    /// <summary>“嘴巴”端口：手机在这个端口上收电脑推来的文字/语音。</summary>
    public int MouthPort { get; set; } = CamProtocol.MouthPortDefault;

    /// <summary>是否采集麦克风并把声音推给电脑。</summary>
    public bool Microphone { get; set; } = true;

    /// <summary>连接密码：留空 = 不设防；设了就只服务带正确 token 的电脑。</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>电脑连上/断开时，手机是否响提示音。</summary>
    public bool Chimes { get; set; } = true;

    public int ResolutionWidth { get; set; } = 320;

    public int ResolutionHeight { get; set; } = 240;

    public bool UseMaxResolution { get; set; }

    public double Fps { get; set; } = 3;

    public bool FrontCamera { get; set; }

    /// <summary>画面是否左右镜像（前置摄像头自拍时用）。</summary>
    public bool MirrorFront { get; set; }

    public string RotationMode { get; set; } = RotationAuto;

    public int JpegQuality { get; set; } = 70;

    public bool Torch { get; set; }

    /// <summary>没有电脑查询时，每隔几秒主动广播一次自己的状态，方便电脑端 --ip auto 发现。</summary>
    public bool Announce { get; set; } = true;

    /// <summary>打开 App 就自动开服开始推流。</summary>
    public bool AutoStart { get; set; } = true;

    public string ResolutionText => CamProtocol.FormatResolution(ResolutionWidth, ResolutionHeight);

    public string ResolutionLabel => UseMaxResolution ? CamProtocol.MaxResolutionChoice : ResolutionText;

    public void SetResolution(int width, int height)
    {
        ResolutionWidth = width;
        ResolutionHeight = height;
    }

    public CameraConfig ToCameraConfig() => new()
    {
        Facing = FrontCamera ? CameraFacing.Front : CameraFacing.Back,
        Width = ResolutionWidth,
        Height = ResolutionHeight,
        UseMaxResolution = UseMaxResolution,
        JpegQuality = JpegQuality,
        Fps = Fps,
        RotationMode = RotationMode,
        MirrorFront = MirrorFront,
        Torch = Torch,
    };

    public void Load()
    {
        try
        {
            ControlPort = Preferences.Default.Get("eyes.controlPort", ControlPort);
            VideoPort = Preferences.Default.Get("eyes.videoPort", VideoPort);
            AudioPort = Preferences.Default.Get("eyes.audioPort", AudioPort);
            MouthPort = Preferences.Default.Get("eyes.mouthPort", MouthPort);
            Microphone = Preferences.Default.Get("eyes.microphone", Microphone);
            Password = Preferences.Default.Get("eyes.password", Password);
            Chimes = Preferences.Default.Get("eyes.chimes", Chimes);
            ResolutionWidth = Preferences.Default.Get("eyes.resW", ResolutionWidth);
            ResolutionHeight = Preferences.Default.Get("eyes.resH", ResolutionHeight);
            UseMaxResolution = Preferences.Default.Get("eyes.maxRes", UseMaxResolution);
            Fps = Preferences.Default.Get("eyes.fps", Fps);
            FrontCamera = Preferences.Default.Get("eyes.front", FrontCamera);
            MirrorFront = Preferences.Default.Get("eyes.mirror", MirrorFront);
            RotationMode = Preferences.Default.Get("eyes.rotation", RotationMode);
            JpegQuality = Preferences.Default.Get("eyes.quality", JpegQuality);
            Torch = Preferences.Default.Get("eyes.torch", Torch);
            Announce = Preferences.Default.Get("eyes.announce", Announce);
            AutoStart = Preferences.Default.Get("eyes.autoStart", AutoStart);
        }
        catch
        {
            // 配置坏了就用默认值，不影响启动
        }

        // 自测 / 同机多实例用：环境变量可以覆盖端口，避免和模拟器端口转发撞车
        ControlPort = ReadEnvPort("EYES_CONTROL_PORT", ControlPort);
        VideoPort = ReadEnvPort("EYES_VIDEO_PORT", VideoPort);
        AudioPort = ReadEnvPort("EYES_AUDIO_PORT", AudioPort);
        MouthPort = ReadEnvPort("EYES_MOUTH_PORT", MouthPort);

        try
        {
            var envPassword = Environment.GetEnvironmentVariable("EYES_PASSWORD");
            if (envPassword is not null)
            {
                Password = envPassword;
            }
        }
        catch
        {
            // ignore
        }

        if (ControlPort is <= 0 or > 65535)
        {
            ControlPort = CamProtocol.ControlPortDefault;
        }

        if (VideoPort is <= 0 or > 65535)
        {
            VideoPort = CamProtocol.VideoPortDefault;
        }

        if (AudioPort is <= 0 or > 65535 || AudioPort == VideoPort || AudioPort == ControlPort)
        {
            AudioPort = CamProtocol.AudioPortDefault;
        }

        if (MouthPort is <= 0 or > 65535 ||
            MouthPort == ControlPort ||
            MouthPort == VideoPort ||
            MouthPort == AudioPort)
        {
            MouthPort = CamProtocol.MouthPortDefault;
        }

        if (Fps is < 0.1 or > 30)
        {
            Fps = 3;
        }

        JpegQuality = Math.Clamp(JpegQuality, 30, 95);

        if (!CamProtocol.TryParseResolution(ResolutionText, out var w, out var h))
        {
            SetResolution(320, 240);
        }
        else
        {
            SetResolution(w, h);
        }

        if (!RotationModes.Contains(RotationMode))
        {
            RotationMode = RotationAuto;
        }
    }

    private static int ReadEnvPort(string name, int fallback)
    {
        try
        {
            var text = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(text) &&
                int.TryParse(text, out var port) &&
                port is > 0 and < 65536)
            {
                return port;
            }
        }
        catch
        {
            // ignore
        }

        return fallback;
    }

    public void Save()
    {
        try
        {
            Preferences.Default.Set("eyes.controlPort", ControlPort);
            Preferences.Default.Set("eyes.videoPort", VideoPort);
            Preferences.Default.Set("eyes.audioPort", AudioPort);
            Preferences.Default.Set("eyes.mouthPort", MouthPort);
            Preferences.Default.Set("eyes.microphone", Microphone);
            Preferences.Default.Set("eyes.password", Password);
            Preferences.Default.Set("eyes.chimes", Chimes);
            Preferences.Default.Set("eyes.resW", ResolutionWidth);
            Preferences.Default.Set("eyes.resH", ResolutionHeight);
            Preferences.Default.Set("eyes.maxRes", UseMaxResolution);
            Preferences.Default.Set("eyes.fps", Fps);
            Preferences.Default.Set("eyes.front", FrontCamera);
            Preferences.Default.Set("eyes.mirror", MirrorFront);
            Preferences.Default.Set("eyes.rotation", RotationMode);
            Preferences.Default.Set("eyes.quality", JpegQuality);
            Preferences.Default.Set("eyes.torch", Torch);
            Preferences.Default.Set("eyes.announce", Announce);
            Preferences.Default.Set("eyes.autoStart", AutoStart);
        }
        catch
        {
            // ignore
        }
    }
}
