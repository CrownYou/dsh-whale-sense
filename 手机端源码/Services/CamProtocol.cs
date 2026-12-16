using System.Globalization;

namespace MauiApp1.Services;

/// <summary>
/// 电脑端 eyes/eyes_view.py 的线协议（与板子 main.py 完全一致），手机端严格照抄，
/// 这样电脑上的程序一行都不用改。
///
/// 方向 1（电脑 → 手机）：UDP 8080，JSON，例如 {"_ask_status":1}
/// 方向 2（手机 → 电脑）：UDP 8080，回状态 JSON，必须含 cam / frames 键
/// 方向 3（手机 → 电脑）：UDP 8081，JPEG 分片：
///         [0]=0xEC  [1]=帧号  [2]=片号  [3]=总片数  [4..]=最多 1200 字节数据
///
/// 电脑端靠“谁最后发查询，就往谁的 8081 推视频”来选目标，所以手机必须先收到查询
/// 才能拿到电脑 IP —— 这就是本 App“做服务器”的含义。
/// </summary>
public static class CamProtocol
{
    /// <summary>分片魔数，eye_view.py 里的 MAGIC。</summary>
    public const byte Magic = 0xEC;

    /// <summary>单个分片的数据长度上限。电脑端 recvfrom(2048)，1200 足够安全。</summary>
    public const int MaxChunkPayload = 1200;

    /// <summary>片号/总片数字段都是 1 字节。</summary>
    public const int MaxChunksPerFrame = 255;

    /// <summary>一帧能装下的最大字节数（总片数 × 单片数据）。</summary>
    public const int MaxFrameBytes = MaxChunksPerFrame * MaxChunkPayload;

    public const int ControlPortDefault = 8080;
    public const int VideoPortDefault = 8081;

    /// <summary>音频端口：手机把麦克风 PCM 推到电脑的这个 UDP 端口。</summary>
    public const int AudioPortDefault = 8082;

    /// <summary>音频包魔数，和视频的 0xEC 区分开。</summary>
    public const byte AudioMagic = 0xA5;

    /// <summary>音频格式：16 kHz / 单声道 / 16 位小端 PCM（不压缩，WiFi 上 32 KB/s）。</summary>
    public const int AudioSampleRate = 16000;

    public const int AudioChannels = 1;

    /// <summary>一包 20 ms，正好 320 个采样 / 640 字节。</summary>
    public const int AudioFrameMilliseconds = 20;

    public const int AudioFrameSamples = AudioSampleRate * AudioFrameMilliseconds / 1000;

    public const int AudioFrameBytes = AudioFrameSamples * 2 * AudioChannels;

    public const string AudioFormatText = "pcm_s16le 16kHz mono";

    /// <summary>“嘴巴”端口：电脑往手机推文字/声音，手机在这个端口上收。</summary>
    public const int MouthPortDefault = 8083;

    /// <summary>文字包魔数：0xB1 | UTF-8 JSON。</summary>
    public const byte MouthMagic = 0xB1;

    /// <summary>对话：手机 → 电脑，UTF-8 JSON {"id","text","ts"}；回执走查询里的 "ack" 数组。</summary>
    public const byte ChatMagic = 0xB2;

    /// <summary>语音原文：电脑 → 手机，UTF-8 JSON {"text"}，紧跟其后的是 0xA6 语音包。</summary>
    public const byte VoiceTextMagic = 0xA7;

    /// <summary>语音包魔数：0xA6 | 序号 | PCM（和上行的 0xA5 区分开）。</summary>
    public const byte SpeechMagic = 0xA6;

    /// <summary>一条文字消息的最大长度（UDP 单包，留够余量）。</summary>
    public const int MouthMaxTextBytes = 1200;

    /// <summary>电脑端 15 秒收不到查询就认为目标待机（见 AGENT.md），手机照做以省电。</summary>
    public const int PeerIdleSeconds = 15;

    /// <summary>电脑端校验帧长度必须 &gt; 512 字节，小于它的帧会被直接丢掉。</summary>
    public const int MinAcceptedFrameBytes = 513;

    /// <summary>设置里的“最高”选项：用摄像头能提供的最大预览尺寸。</summary>
    public const string MaxResolutionChoice = "最高（自动）";

    /// <summary>板子认的分辨率表（和 eyes_view.py 的 RESOLUTIONS 一致）。</summary>
    public static readonly string[] ResolutionChoices =
    {
        "96×96", "160×120", "176×144", "240×160", "240×240",
        "320×240", "352×288", "480×320", "640×480", "800×600",
    };

    /// <summary>解析 "320×240" / "320x240" / "320*240" 这类写法。</summary>
    public static bool TryParseResolution(string? text, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var parts = text.Split(new[] { '×', 'x', 'X', '*', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            return false;
        }

        if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var w) ||
            !int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var h))
        {
            return false;
        }

        if (w < 16 || h < 16 || w > 4096 || h > 4096)
        {
            return false;
        }

        width = w;
        height = h;
        return true;
    }

    public static string FormatResolution(int width, int height) => $"{width}×{height}";

    /// <summary>一帧要切成几个分片。</summary>
    public static int ChunkCount(int frameLength) =>
        frameLength <= 0 ? 0 : (frameLength + MaxChunkPayload - 1) / MaxChunkPayload;

    /// <summary>写 4 字节分片头：0xEC | 帧号 | 片号 | 总片数。</summary>
    public static void WriteChunkHeader(Span<byte> destination, byte frameId, int chunkIndex, int chunkCount)
    {
        destination[0] = Magic;
        destination[1] = frameId;
        destination[2] = (byte)chunkIndex;
        destination[3] = (byte)chunkCount;
    }

    public static bool IsJpeg(ReadOnlySpan<byte> data) =>
        data.Length > 4 &&
        data[0] == 0xFF && data[1] == 0xD8 &&
        data[^2] == 0xFF && data[^1] == 0xD9;

    /// <summary>
    /// 太小的 JPEG 电脑端会当成坏帧（要求 &gt; 512 字节）。这里在 SOI 后插一段
    /// JPEG COM 注释把长度补到 minLength，仍然是合法 JPEG，头尾标记不变。
    /// </summary>
    public static byte[] PadIfTooSmall(byte[] jpeg, int minLength = MinAcceptedFrameBytes + 64)
    {
        if (jpeg.Length >= minLength || jpeg.Length < 4)
        {
            return jpeg;
        }

        // 多加 4 字节容纳 FF FE + 2 字节长度字段
        var need = Math.Max(minLength - jpeg.Length, 6);
        var result = new byte[jpeg.Length + need];

        // SOI
        result[0] = jpeg[0];
        result[1] = jpeg[1];

        // COM 段：FF FE | len(2，含自身) | 填充
        result[2] = 0xFF;
        result[3] = 0xFE;
        var segmentLength = need - 2;
        result[4] = (byte)(segmentLength >> 8);
        result[5] = (byte)(segmentLength & 0xFF);

        Buffer.BlockCopy(jpeg, 2, result, 2 + need, jpeg.Length - 2);
        return result;
    }
}
