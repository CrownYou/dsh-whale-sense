using Microsoft.UI.Xaml;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace MauiApp1.WinUI
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : MauiWinUIApplication
    {
        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App()
        {
            this.InitializeComponent();

            // 桌面调试目标专用：把启动期异常写到临时文件，方便排查（安卓上不会走到这里）
            UnhandledException += (_, e) =>
            {
                WriteCrashLog(e.Exception);
                e.Handled = false;
            };

            AppDomain.CurrentDomain.UnhandledException += (_, e) => WriteCrashLog(e.ExceptionObject as Exception);
        }

        protected override MauiApp CreateMauiApp()
        {
            try
            {
                return MauiProgram.CreateMauiApp();
            }
            catch (Exception ex)
            {
                WriteCrashLog(ex);
                throw;
            }
        }

        private static void WriteCrashLog(Exception? exception)
        {
            try
            {
                var path = Path.Combine(Path.GetTempPath(), "eyes-app-error.log");
                File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss}] {exception}\n\n");
            }
            catch
            {
                // 写不了就算了
            }
        }
    }

}
