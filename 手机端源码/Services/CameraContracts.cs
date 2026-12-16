namespace MauiApp1.Services;

public enum CameraFacing
{
    Back = 0,
    Front = 1,
}

/// <summary>启动/重配摄像头用的参数。</summary>
public sealed class CameraConfig
{
    public CameraFacing Facing { get; set; } = CameraFacing.Back;

    public int Width { get; set; } = 320;

    public int Height { get; set; } = 240;

    public bool UseMaxResolution { get; set; }

    public int JpegQuality { get; set; } = 70;

    public double Fps { get; set; } = 3;

    /// <summary>"自动" / "0°" / "90°" / "180°" / "270°"。</summary>
    public string RotationMode { get; set; } = "自动";

    public bool MirrorFront { get; set; }

    public bool Torch { get; set; }

    public int? RotationOverride
    {
        get
        {
            return RotationMode switch
            {
                "0°" => 0,
                "90°" => 90,
                "180°" => 180,
                "270°" => 270,
                _ => null,
            };
        }
    }
}

public sealed class CameraFrameEventArgs : EventArgs
{
    public CameraFrameEventArgs(byte[] jpeg, int width, int height)
    {
        Jpeg = jpeg;
        Width = width;
        Height = height;
    }

    public byte[] Jpeg { get; }

    public int Width { get; }

    public int Height { get; }

    public DateTime Timestamp { get; } = DateTime.Now;
}

/// <summary>相机当前实际状态（分辨率是“转正后”的，也就是电脑看到的那一版）。</summary>
public sealed record CameraInfoSnapshot(
    int CameraId,
    bool Front,
    int SensorOrientation,
    int Rotation,
    int PreviewWidth,
    int PreviewHeight,
    int OutputWidth,
    int OutputHeight,
    bool Torch);

public interface ICameraSource : IDisposable
{
    event EventHandler<CameraFrameEventArgs>? FrameReady;

    event EventHandler<string>? Error;

    bool IsRunning { get; }

    CameraInfoSnapshot? Info { get; }

    /// <returns>null 表示成功，否则是给用户看的中文错误。</returns>
    Task<string?> StartAsync(CameraConfig config);

    Task StopAsync();

    Task<string?> ApplyTorchAsync(bool on);

    void SetFps(double fps);

    void SetQuality(int quality);
}
