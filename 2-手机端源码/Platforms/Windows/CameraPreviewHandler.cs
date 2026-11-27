using Microsoft.Maui.Handlers;
using Microsoft.UI.Xaml.Media.Imaging;

using WImage = Microsoft.UI.Xaml.Controls.Image;

namespace MauiApp1.Services;

/// <summary>
/// CameraPreview 的桌面（WinUI）实现，只用于调试界面：
/// 后台把 JPEG 解成 BitmapImage，再整张换给 Image 控件。
/// </summary>
public sealed class CameraPreviewHandler : ViewHandler<CameraPreview, WImage>
{
    public static readonly IPropertyMapper<CameraPreview, CameraPreviewHandler> Mapper =
        new PropertyMapper<CameraPreview, CameraPreviewHandler>(ViewMapper);

    private volatile bool _busy;

    public CameraPreviewHandler()
        : base(Mapper)
    {
    }

    protected override WImage CreatePlatformView() => new WImage
    {
        Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
    };

    protected override void ConnectHandler(WImage platformView)
    {
        base.ConnectHandler(platformView);
        VirtualView.FrameArrived += OnFrameArrived;
    }

    protected override void DisconnectHandler(WImage platformView)
    {
        VirtualView.FrameArrived -= OnFrameArrived;
        base.DisconnectHandler(platformView);
    }

    private async void OnFrameArrived(byte[] jpeg)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        try
        {
            using var stream = new MemoryStream(jpeg);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream.AsRandomAccessStream());

            if (PlatformView is not null)
            {
                PlatformView.Source = bitmap;
            }
        }
        catch
        {
            // 坏帧忽略
        }
        finally
        {
            _busy = false;
        }
    }
}
