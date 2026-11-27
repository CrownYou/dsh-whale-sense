using MauiApp1.Services;
using Microsoft.Extensions.Logging;

namespace MauiApp1
{
    public static class MauiProgram
    {
        public static MauiApp CreateMauiApp()
        {
            var builder = MauiApp.CreateBuilder();
            builder
                .UseMauiApp<App>()
                .ConfigureFonts(fonts =>
                {
                    fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                    fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
                })
                .ConfigureMauiHandlers(handlers =>
                {
                    // 用原生 ImageView 刷画面，避免 MAUI Image 换源时闪一帧黑
                    handlers.AddHandler<CameraPreview, CameraPreviewHandler>();
                });

            builder.Services.AddSingleton<AppSettings>();
            builder.Services.AddSingleton<LogService>();
            builder.Services.AddSingleton<CameraHub>();
            builder.Services.AddSingleton<MainPage>();
#if ANDROID
            builder.Services.AddSingleton<ICameraSource, AndroidCameraSource>();
            builder.Services.AddSingleton<IAudioSource, AndroidAudioSource>();
            builder.Services.AddSingleton<IAudioOutput, AndroidAudioOutput>();
            builder.Services.AddSingleton<ITextSpeaker, AndroidTextSpeaker>();
#else
            // 桌面调试：没有手机摄像头/麦克风，用内置测试图案和正弦音代替
            builder.Services.AddSingleton<ICameraSource, FakeCameraSource>();
            builder.Services.AddSingleton<IAudioSource, FakeAudioSource>();
            builder.Services.AddSingleton<IAudioOutput, DesktopAudioOutput>();
            builder.Services.AddSingleton<ITextSpeaker, DesktopTextSpeaker>();
#endif

#if DEBUG
            builder.Logging.AddDebug();
#endif

            return builder.Build();
        }
    }
}
