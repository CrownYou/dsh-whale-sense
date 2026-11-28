#if !ANDROID
using System.Diagnostics;

namespace MauiApp1.Services;

/// <summary>
/// 桌面调试用的假麦克风：生成 440 Hz 正弦音（每秒两次“嘟”），
/// 让没有手机的机器也能把音频链路（采集 → 打包 → UDP → 电脑端播放）跑通。
/// 真麦克风在 Platforms/Android/AndroidAudioSource.cs。
/// </summary>
public sealed class FakeAudioSource : IAudioSource
{
    private const double Frequency = 440.0;

    private Thread? _thread;
    private volatile bool _running;
    private long _frameIndex;

    public event EventHandler<AudioFrameEventArgs>? FrameReady;

    public event EventHandler<string>? Error;

    public bool IsRunning => _running;

    public Task<string?> StartAsync()
    {
        if (_running)
        {
            return Task.FromResult<string?>(null);
        }

        _running = true;
        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "eyes-fake-audio",
        };
        _thread.Start();
        return Task.FromResult<string?>(null);
    }

    public async Task StopAsync()
    {
        _running = false;

        var thread = _thread;
        _thread = null;
        if (thread is not null)
        {
            try
            {
                await Task.Run(() => thread.Join(500)).ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }
    }

    public void Dispose()
    {
        try
        {
            StopAsync().Wait(1000);
        }
        catch
        {
            // ignore
        }
    }

    private void Loop()
    {
        try
        {
            LoopCore();
        }
        catch (Exception ex)
        {
            Debug.WriteLine("假麦克风异常：" + ex.Message);
            Error?.Invoke(this, "假麦克风异常：" + ex.Message);
        }
    }

    private void LoopCore()
    {
        var samplesPerFrame = CamProtocol.AudioFrameSamples;
        var frameBytes = CamProtocol.AudioFrameBytes;
        var pcm = new byte[frameBytes];
        var stopwatch = Stopwatch.StartNew();
        var framesSent = 0L;

        while (_running)
        {
            var phase = Interlocked.Increment(ref _frameIndex);

            // 每秒两次“嘟”，剩下是轻微底噪，方便在电脑上听出“在响”
            var inBeep = phase % 50 < 12;
            var amplitude = inBeep ? 0.35 : 0.02;

            for (var i = 0; i < samplesPerFrame; i++)
            {
                var t = (framesSent * samplesPerFrame + i) / (double)CamProtocol.AudioSampleRate;
                var value = Math.Sin(2 * Math.PI * Frequency * t) * amplitude;
                var sample = (short)(value * short.MaxValue);
                pcm[i * 2] = (byte)(sample & 0xFF);
                pcm[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
            }

            framesSent++;

            var level = (float)Math.Clamp((20 * Math.Log10(Math.Max(amplitude, 1e-6)) + 60) / 60, 0, 1);
            try
            {
                FrameReady?.Invoke(this, new AudioFrameEventArgs((byte[])pcm.Clone(), level));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("假音频回调异常：" + ex.Message);
            }

            // 按真实时间推进，避免越跑越快
            var target = framesSent * CamProtocol.AudioFrameMilliseconds;
            var elapsed = (long)stopwatch.ElapsedMilliseconds;
            var wait = (int)(target - elapsed);
            if (wait > 0)
            {
                Thread.Sleep(wait);
            }
        }
    }
}
#endif
