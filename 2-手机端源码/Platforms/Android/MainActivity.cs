using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Views;

namespace MauiApp1
{
    /// <summary>
    /// 竖屏锁定：画面方向好算，旋转角只跟摄像头安装方向有关，不会因为玩家转手机而变。
    /// 开着屏常亮，边充边看的时候不会黑屏断流。
    /// </summary>
    [Activity(
        Theme = "@style/Maui.SplashTheme",
        MainLauncher = true,
        LaunchMode = LaunchMode.SingleTop,
        ScreenOrientation = ScreenOrientation.Portrait,
        ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
    public class MainActivity : MauiAppCompatActivity
    {
        protected override void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            Window?.AddFlags(WindowManagerFlags.KeepScreenOn);

            // 深色背景配深色状态栏，状态栏图标保持浅色
            try
            {
                Window?.SetStatusBarColor(Android.Graphics.Color.ParseColor("#0B0F14"));
            }
            catch
            {
                // 个别定制系统不支持，忽略
            }
        }
    }
}
