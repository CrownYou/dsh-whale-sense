using System.Diagnostics;
using Android.OS;
using Android.Speech.Tts;

using Tts = Android.Speech.Tts.TextToSpeech;

namespace MauiApp1.Services;

/// <summary>
/// 把电脑推来的文字念出来（系统自带 TTS 引擎）。
///
/// 两个坑：
///  * TextToSpeech 内部要建 Handler，必须在有 Looper 的主线程创建，否则真机上直接抛异常；
///  * 引擎初始化是异步的，刚启动那几百毫秒收到的文字要先存着，初始化完再念。
/// 手机没装中文语音包时只显示文字、不出声，不报错。
/// </summary>
public sealed class AndroidTextSpeaker : ITextSpeaker
{
    private readonly Handler _mainHandler;

    private Tts? _tts;
    private volatile bool _ready;
    private volatile bool _disposed;
    private string? _pending;

    public AndroidTextSpeaker()
    {
        _mainHandler = new Handler(Looper.MainLooper!);
    }

    public bool IsAvailable => _tts is not null && !_disposed;

    public void Speak(string text)
    {
        if (_disposed || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        EnsureInitialized();

        if (!_ready)
        {
            _pending = text;
            return;
        }

        _mainHandler.Post(() => SpeakNow(text));
    }

    public void Stop()
    {
        _pending = null;
        if (_disposed)
        {
            return;
        }

        _mainHandler.Post(() =>
        {
            try
            {
                _tts?.Stop();
            }
            catch
            {
                // ignore
            }
        });
    }

    public void Dispose()
    {
        _disposed = true;
        _ready = false;

        try
        {
            _mainHandler.Post(() =>
            {
                try
                {
                    _tts?.Stop();
                    _tts?.Shutdown();
                }
                catch
                {
                    // ignore
                }

                _tts?.Dispose();
                _tts = null;
            });
        }
        catch
        {
            // ignore
        }
    }

    private void EnsureInitialized()
    {
        if (_tts is not null || _disposed)
        {
            return;
        }

        _mainHandler.Post(() =>
        {
            if (_tts is not null || _disposed)
            {
                return;
            }

            try
            {
                _tts = new Tts(Android.App.Application.Context, new InitListener(this));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("初始化 TTS 失败：" + ex.Message);
                _tts = null;
            }
        });
    }

    private void OnInitialized(bool ok)
    {
        if (_disposed)
        {
            return;
        }

        _ready = ok;
        if (!ok)
        {
            System.Diagnostics.Debug.WriteLine("TTS 引擎初始化失败");
            return;
        }

        try
        {
            // 返回值：0/1/2 = 可用，负数 = 缺数据/不支持（只显示文字，不报错）
            var language = _tts!.SetLanguage(Java.Util.Locale.SimplifiedChinese);
            if (Convert.ToInt32(language) < 0)
            {
                System.Diagnostics.Debug.WriteLine("设备没有中文语音包，只显示文字");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("设置 TTS 语言失败：" + ex.Message);
        }

        var pending = _pending;
        _pending = null;
        if (!string.IsNullOrEmpty(pending))
        {
            SpeakNow(pending);
        }
    }

    private void SpeakNow(string text)
    {
        try
        {
            _tts?.Speak(text, QueueMode.Flush, null, "eyes-mouth");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("朗读失败：" + ex.Message);
        }
    }

    private sealed class InitListener : Java.Lang.Object, Tts.IOnInitListener
    {
        private readonly AndroidTextSpeaker _owner;

        public InitListener(AndroidTextSpeaker owner) => _owner = owner;

        public void OnInit(OperationResult status) => _owner.OnInitialized(Convert.ToInt32(status) == 0);
    }
}
