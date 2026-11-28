namespace MauiApp1.Services;

/// <summary>
/// 专门用来刷摄像头画面的控件。
///
/// 为什么不用 &lt;Image&gt;：MAUI 的 Image 每次换 Source 都会重建 Drawable，
/// Android 上会有一帧没有图（真机/模拟器上表现为每秒闪两下）。
/// 这里改成「先在后台把 JPEG 解成 Bitmap，再原子替换」，画面永不留空，
/// 而且不参与 MAUI 的图片加载管线，不触发重新布局。
/// </summary>
public sealed class CameraPreview : View
{
    /// <summary>由平台 Handler 订阅；传进来一帧完整 JPEG。</summary>
    public event Action<byte[]>? FrameArrived;

    public void ShowFrame(byte[] jpeg)
    {
        if (jpeg is null || jpeg.Length == 0)
        {
            return;
        }

        FrameArrived?.Invoke(jpeg);
    }
}
