using Android.Graphics;
using Android.Widget;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Handlers;

namespace MauiApp1.Services;

/// <summary>
/// CameraPreview 的安卓实现：一个黑底的 ImageView，收到 JPEG 就在后台解码，
/// 解好之后再在主线程 SetImageBitmap —— 中间不需要「先清空再填」，所以不会闪。
///
/// 解码来不及时会丢掉当前帧（_busy 标记），避免积压越拖越久。
/// </summary>
public sealed class CameraPreviewHandler : ViewHandler<CameraPreview, ImageView>
{
    public static readonly IPropertyMapper<CameraPreview, CameraPreviewHandler> Mapper =
        new PropertyMapper<CameraPreview, CameraPreviewHandler>(ViewMapper);

    private volatile bool _busy;

    public CameraPreviewHandler()
        : base(Mapper)
    {
    }

    protected override ImageView CreatePlatformView()
    {
        var view = new ImageView(Context)
        {
            // 底色黑：万一某一帧解码失败，也只是一块黑，不会白闪
            LayoutParameters = new Android.Views.ViewGroup.LayoutParams(
                Android.Views.ViewGroup.LayoutParams.MatchParent,
                Android.Views.ViewGroup.LayoutParams.MatchParent),
        };

        view.SetScaleType(ImageView.ScaleType.FitCenter);
        view.SetBackgroundColor(Android.Graphics.Color.Black);
        return view;
    }

    protected override void ConnectHandler(ImageView platformView)
    {
        base.ConnectHandler(platformView);
        VirtualView.FrameArrived += OnFrameArrived;
    }

    protected override void DisconnectHandler(ImageView platformView)
    {
        VirtualView.FrameArrived -= OnFrameArrived;
        try
        {
            platformView.SetImageBitmap(null);
        }
        catch
        {
            // ignore
        }

        base.DisconnectHandler(platformView);
    }

    private void OnFrameArrived(byte[] jpeg)
    {
        if (_busy)
        {
            // 上一帧还在解码，直接跳过这一帧（丢帧总比延迟堆积好）
            return;
        }

        _busy = true;

        Task.Run(() =>
        {
            Bitmap? bitmap = null;
            try
            {
                bitmap = BitmapFactory.DecodeByteArray(jpeg, 0, jpeg.Length);
            }
            catch
            {
                // 坏帧就当没收到
            }

            MainThread.BeginInvokeOnMainThread(() =>
            {
                try
                {
                    if (bitmap is not null && PlatformView is not null)
                    {
                        PlatformView.SetImageBitmap(bitmap);
                    }
                }
                catch
                {
                    // ignore
                }
                finally
                {
                    _busy = false;
                }
            });
        });
    }
}
