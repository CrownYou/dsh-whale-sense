namespace MauiApp1.Services;

public sealed class AudioFrameEventArgs : EventArgs
{
    public AudioFrameEventArgs(byte[] pcm, float level)
    {
        Pcm = pcm;
        Level = level;
    }

    /// <summary>16 kHz / 单声道 / s16le，长度 AudioFrameBytes。</summary>
    public byte[] Pcm { get; }

    /// <summary>0~1 的响度，拿去画音量条。</summary>
    public float Level { get; }

    public DateTime Timestamp { get; } = DateTime.Now;
}

/// <summary>麦克风采集。手机上用 AudioRecord，桌面上用内置正弦音（调试用）。</summary>
public interface IAudioSource : IDisposable
{
    event EventHandler<AudioFrameEventArgs>? FrameReady;

    event EventHandler<string>? Error;

    bool IsRunning { get; }

    /// <returns>null 表示成功，否则是给用户看的中文错误。</returns>
    Task<string?> StartAsync();

    Task StopAsync();
}
