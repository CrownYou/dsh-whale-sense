using Microsoft.Extensions.DependencyInjection;

namespace MauiApp1
{
    public partial class App : Application
    {
        private readonly IServiceProvider _services;

        public App(IServiceProvider services)
        {
            InitializeComponent();
            _services = services;
        }

        protected override Window CreateWindow(IActivationState? activationState)
        {
            // 注意：页面必须在这里（InitializeComponent 之后）才解析。
            // 如果把 MainPage 直接注入构造函数，它会在 App.InitializeComponent()
            // 之前被 DI 建出来，那时 Application.Resources 还是空的，
            // 页面里的 {StaticResource Card} 会直接抛 XamlParseException。
            var page = _services.GetRequiredService<MainPage>();

            var window = new Window(page)
            {
                Title = "大肥鱼也要看",
            };

#if WINDOWS
            // 桌面调试时开成手机比例，方便看布局
            window.Width = 400;
            window.Height = 820;
#endif

            return window;
        }
    }
}
