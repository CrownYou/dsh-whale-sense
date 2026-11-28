namespace MauiApp1.Services;

/// <summary>电脑推过来的一条提示消息。</summary>
public sealed record MouthMessage(int Id, string Text, bool Speak, double TtlSeconds);

/// <summary>手机听筒/外放：把电脑推来的 PCM 播出去。安卓用 AudioTrack。</summary>
public interface IAudioOutput : IDisposable
{
    bool IsRunning { get; }

    Task<string?> StartAsync();

    Task StopAsync();

    /// <summary>把一段 16 kHz 单声道 s16le 的 PCM 排进播放队列（不阻塞）。</summary>
    void Enqueue(byte[] pcm);

    /// <summary>清空还没播的队列（电脑发 {"stop":1} 时用）。</summary>
    void Flush();
}

/// <summary>把文字念出来（安卓 TextToSpeech）；没有语音引擎就只显示文字。</summary>
public interface ITextSpeaker : IDisposable
{
    bool IsAvailable { get; }

    void Speak(string text);

    void Stop();
}
