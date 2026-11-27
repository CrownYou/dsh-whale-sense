using System.Collections.Concurrent;
using System.Diagnostics;
using Android.Media;

using AndroidEncoding = Android.Media.Encoding;

namespace MauiApp1.Services;

/// <summary>
/// 把电脑推来的 PCM 放出来（AudioTrack 流模式）。
///
/// 收到的包先排进有界队列，再由一个线程写进 AudioTrack —— 这样 UDP 接收线程
/// 永远不会被播放缓冲卡住（否则文字消息会被拖慢）。队列满了就丢最旧的，
/// 宁可断一下也不让延迟越积越大。
/// </summary>
public sealed class AndroidAudioOutput : IAudioOutput
{
    private const int MaxQueuedPackets = 75;      // ≈1.5 秒

    private BlockingCollection<byte[]> _queue = new(new ConcurrentQueue<byte[]>(), MaxQueuedPackets);
    private AudioTrack? _track;
    private Thread? _thread;
    private volatile bool _running;

    public bool IsRunning => _running;

    public Task<string?> StartAsync()
    {
        if (_running)
        {
            return Task.FromResult<string?>(null);
        }

        try
        {
            var minBuffer = AudioTrack.GetMinBufferSize(
                CamProtocol.AudioSampleRate,
                ChannelOut.Mono,
                AndroidEncoding.Pcm16bit);
            var bufferSize = Math.Max(minBuffer, CamProtocol.AudioFrameBytes * 8);

            var track = new AudioTrack(
                Android.Media.Stream.Music,
                CamProtocol.AudioSampleRate,
                ChannelConfiguration.Mono,
                AndroidEncoding.Pcm16bit,
                bufferSize,
                AudioTrackMode.Stream);

            if (track.State != AudioTrackState.Initialized)
            {
                track.Release();
                track.Dispose();
                return Task.FromResult<string?>("扬声器初始化失败（播放通道不可用）");
            }

            track.Play();
            _track = track;
            _queue = new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>(), MaxQueuedPackets);
            _running = true;

            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "eyes-speaker",
            };
            _thread.Start();

            return Task.FromResult<string?>(null);
        }
        catch (Exception ex)
        {
            return Task.FromResult<string?>("启动扬声器失败：" + ex.Message);
        }
    }

    public async Task StopAsync()
    {
        _running = false;
        try
        {
            _queue.CompleteAdding();
        }
        catch
        {
            // ignore
        }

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

        var track = _track;
        _track = null;
        if (track is not null)
        {
            try
            {
                track.Stop();
            }
            catch
            {
                // ignore
            }

            try
            {
                track.Release();
            }
            catch
            {
                // ignore
            }

            track.Dispose();
        }
    }

    public void Enqueue(byte[] pcm)
    {
        if (!_running || pcm.Length == 0)
        {
            return;
        }

        while (!_queue.TryAdd(pcm))
        {
            // 队列满了：丢掉最旧的一包，保持低延迟
            if (!_queue.TryTake(out _))
            {
                break;
            }
        }
    }

    public void Flush()
    {
        while (_queue.TryTake(out _))
        {
            // 丢掉旧声音
        }

        try
        {
            _track?.Flush();
        }
        catch
        {
            // ignore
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
        try
        {
            foreach (var chunk in _queue.GetConsumingEnumerable())
            {
                var track = _track;
                if (!_running || track is null)
                {
                    break;
                }

                try
                {
                    track.Write(chunk, 0, chunk.Length);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("写扬声器失败：" + ex.Message);
                    break;
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // 正常退出
        }
        catch (Exception ex)
        {
            Debug.WriteLine("扬声器线程异常：" + ex.Message);
        }
    }
}
