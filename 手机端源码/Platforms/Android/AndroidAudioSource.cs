using System.Diagnostics;
using Android.Media;

using AndroidEncoding = Android.Media.Encoding;

namespace MauiApp1.Services;

/// <summary>
/// 安卓麦克风采集（AudioRecord）。
///
/// 直接读 PCM（16 kHz / 单声道 / 16 位），不压缩：WiFi 上 32 KB/s 完全够，
/// 电脑端拿到就能播，不用装 Opus 编解码。每 20 ms 切一包（640 字节），
/// 正好一个 UDP 包，延迟低、丢一包也只丢 20 毫秒。
/// </summary>
public sealed class AndroidAudioSource : IAudioSource
{
    private AudioRecord? _record;
    private Thread? _thread;
    private volatile bool _running;

    public event EventHandler<AudioFrameEventArgs>? FrameReady;

    public event EventHandler<string>? Error;

    public bool IsRunning => _running;

    public Task<string?> StartAsync()
    {
        if (_running)
        {
            return Task.FromResult<string?>(null);
        }

        try
        {
            var minBuffer = AudioRecord.GetMinBufferSize(
                CamProtocol.AudioSampleRate,
                ChannelIn.Mono,
                AndroidEncoding.Pcm16bit);

            var bufferSize = Math.Max(minBuffer * 2, CamProtocol.AudioFrameBytes * 8);

            var record = new AudioRecord(
                AudioSource.Mic,
                CamProtocol.AudioSampleRate,
                ChannelIn.Mono,
                AndroidEncoding.Pcm16bit,
                bufferSize);

            if (record.State != Android.Media.State.Initialized)
            {
                record.Release();
                record.Dispose();
                return Task.FromResult<string?>("麦克风初始化失败（可能没有录音权限）");
            }

            record.StartRecording();
            _record = record;
            _running = true;

            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "eyes-audio",
            };
            _thread.Start();

            return Task.FromResult<string?>(null);
        }
        catch (Exception ex)
        {
            return Task.FromResult<string?>("启动麦克风失败：" + ex.Message);
        }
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
                await Task.Run(() => thread.Join(800)).ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }

        var record = _record;
        _record = null;
        if (record is not null)
        {
            try
            {
                record.Stop();
            }
            catch
            {
                // ignore
            }

            try
            {
                record.Release();
            }
            catch
            {
                // ignore
            }

            record.Dispose();
        }
    }

    public void Dispose()
    {
        try
        {
            StopAsync().Wait(1500);
        }
        catch
        {
            // ignore
        }
    }

    private void Loop()
    {
        var record = _record;
        if (record is null)
        {
            return;
        }

        var frame = new byte[CamProtocol.AudioFrameBytes];
        var readBuffer = new byte[CamProtocol.AudioFrameBytes * 2];
        var filled = 0;

        while (_running)
        {
            int read;
            try
            {
                read = record.Read(readBuffer, 0, readBuffer.Length);
            }
            catch (Exception ex)
            {
                if (_running)
                {
                    Error?.Invoke(this, "读取麦克风失败：" + ex.Message);
                }

                break;
            }

            if (read <= 0)
            {
                Thread.Sleep(5);
                continue;
            }

            var offset = 0;
            while (offset < read)
            {
                var copy = Math.Min(CamProtocol.AudioFrameBytes - filled, read - offset);
                Buffer.BlockCopy(readBuffer, offset, frame, filled, copy);
                filled += copy;
                offset += copy;

                if (filled < CamProtocol.AudioFrameBytes)
                {
                    continue;
                }

                filled = 0;
                var pcm = (byte[])frame.Clone();
                try
                {
                    FrameReady?.Invoke(this, new AudioFrameEventArgs(pcm, ComputeLevel(pcm)));
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("音频回调异常：" + ex.Message);
                }
            }
        }
    }

    /// <summary>RMS → dBFS → 0~1，画音量条用（-60dB 以下算静音）。</summary>
    private static float ComputeLevel(byte[] pcm)
    {
        var count = pcm.Length / 2;
        if (count == 0)
        {
            return 0;
        }

        double sum = 0;
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            var sample = (short)(pcm[i] | (pcm[i + 1] << 8));
            sum += (double)sample * sample;
        }

        var rms = Math.Sqrt(sum / count);
        if (rms < 1)
        {
            return 0;
        }

        var dbfs = 20 * Math.Log10(rms / 32768.0);
        return (float)Math.Clamp((dbfs + 60.0) / 60.0, 0, 1);
    }
}
