namespace MauiApp1.Services;

/// <summary>
/// 手机自己发提示音用的小合成器：不依赖音频文件，直接算 PCM。
///
///   Ring()  电脑连上来了 —— “叮~铃~铃~”（两个音高的铃，重复三次）
///   Bye()   电脑断开了   —— “嘟·嘟·嘟”（三声短促的提示音）
///
/// 输出格式和手机其它音频一致：16 kHz / 单声道 / 16 位小端，直接丢给 IAudioOutput。
/// </summary>
public static class ChimeFactory
{
    private const int Rate = CamProtocol.AudioSampleRate;

    public static byte[] Ring() => Build(samples =>
    {
        // 叮（高一点）→ 铃（更高）→ 铃，带衰减，像门铃
        AppendBell(samples, 1318.5, 0.42, 0.55, 7.0);
        AppendSilence(samples, 0.04);
        AppendBell(samples, 1760.0, 0.42, 0.50, 7.0);
        AppendSilence(samples, 0.10);
        AppendBell(samples, 1318.5, 0.30, 0.45, 9.0);
        AppendSilence(samples, 0.06);
        AppendBell(samples, 1760.0, 0.30, 0.40, 9.0);
    });

    public static byte[] Bye() => Build(samples =>
    {
        for (var i = 0; i < 3; i++)
        {
            AppendBeep(samples, 700.0, 0.13, 0.45);
            if (i < 2)
            {
                AppendSilence(samples, 0.10);
            }
        }
    });

    private static byte[] Build(Action<List<short>> fill)
    {
        var samples = new List<short>(Rate * 2);
        fill(samples);

        var bytes = new byte[samples.Count * 2];
        for (var i = 0; i < samples.Count; i++)
        {
            bytes[i * 2] = (byte)(samples[i] & 0xFF);
            bytes[i * 2 + 1] = (byte)((samples[i] >> 8) & 0xFF);
        }

        return bytes;
    }

    private static void AppendBell(List<short> samples, double freq, double seconds, double amp, double decay)
    {
        // 铃音：基频 + 一个高八度泛音，听起来更像金属
        var count = (int)(Rate * seconds);
        for (var i = 0; i < count; i++)
        {
            var t = (double)i / Rate;
            var envelope = Math.Exp(-decay * t) * Fade(i, count);
            var value = Math.Sin(2 * Math.PI * freq * t) * 0.75 +
                        Math.Sin(2 * Math.PI * freq * 2.0 * t) * 0.25;
            samples.Add((short)(value * amp * envelope * short.MaxValue));
        }
    }

    private static void AppendBeep(List<short> samples, double freq, double seconds, double amp)
    {
        var count = (int)(Rate * seconds);
        for (var i = 0; i < count; i++)
        {
            var t = (double)i / Rate;
            var envelope = Math.Exp(-2.0 * t) * Fade(i, count);
            samples.Add((short)(Math.Sin(2 * Math.PI * freq * t) * amp * envelope * short.MaxValue));
        }
    }

    private static void AppendSilence(List<short> samples, double seconds)
    {
        var count = (int)(Rate * seconds);
        for (var i = 0; i < count; i++)
        {
            samples.Add(0);
        }
    }

    /// <summary>5ms 淡入淡出，避免“咔哒”爆音。</summary>
    private static double Fade(int index, int total)
    {
        var edge = Math.Max(1, (int)(Rate * 0.005));
        var fadeIn = Math.Min(1.0, (double)index / edge);
        var fadeOut = Math.Min(1.0, (double)(total - index) / edge);
        return Math.Min(fadeIn, fadeOut);
    }
}
