#if !ANDROID
using System.Diagnostics;

namespace MauiApp1.Services;

/// <summary>桌面调试用：不真的出声，只把播放请求记下来（手机端用 AndroidAudioOutput）。</summary>
public sealed class DesktopAudioOutput : IAudioOutput
{
    private long _bytes;

    public bool IsRunning { get; private set; }

    public long Bytes => Interlocked.Read(ref _bytes);

    public Task<string?> StartAsync()
    {
        IsRunning = true;
        Debug.WriteLine("[mouth] 桌面调试：扬声器已就绪（不出声，只计数）");
        return Task.FromResult<string?>(null);
    }

    public Task StopAsync()
    {
        IsRunning = false;
        return Task.CompletedTask;
    }

    public void Enqueue(byte[] pcm) => Interlocked.Add(ref _bytes, pcm.Length);

    public void Flush()
    {
        // 桌面没有真的播放，清空计数意义不大
    }

    public void Dispose() => IsRunning = false;
}

/// <summary>桌面调试用：朗读只写调试日志（手机端用系统 TTS）。</summary>
public sealed class DesktopTextSpeaker : ITextSpeaker
{
    public bool IsAvailable => true;

    public void Speak(string text) => Debug.WriteLine("[mouth] 朗读：" + text);

    public void Stop()
    {
        // 桌面没有真的朗读，不用停
    }

    public void Dispose()
    {
    }
}
#endif
