using System.Diagnostics;

namespace MauiApp1.Services;

/// <summary>
/// 平台相关的小事：WiFi 信号强度、休眠/组播锁。安卓上这几样直接影响
/// “锁屏后还能不能收包”和“广播能不能收到”。
/// </summary>
public static class PlatformSupport
{
    private static int _rssi = -55;

#if ANDROID
    private static Android.Net.Wifi.WifiManager.MulticastLock? _multicastLock;
    private static Android.Net.Wifi.WifiManager.WifiLock? _wifiLock;
    private static Android.OS.PowerManager.WakeLock? _wakeLock;
#endif

    public static int ReadWifiRssi()
    {
#if ANDROID
        try
        {
            var context = Android.App.Application.Context;
            if (context.GetSystemService(Android.Content.Context.WifiService) is Android.Net.Wifi.WifiManager wifi)
            {
                var info = wifi.ConnectionInfo;
                if (info is not null && info.Rssi < 0)
                {
                    _rssi = info.Rssi;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("读取 RSSI 失败：" + ex.Message);
        }
#endif
        return _rssi;
    }

    public static string ReadWifiSsid()
    {
#if ANDROID
        try
        {
            var context = Android.App.Application.Context;
            if (context.GetSystemService(Android.Content.Context.WifiService) is Android.Net.Wifi.WifiManager wifi)
            {
                var ssid = wifi.ConnectionInfo?.SSID;
                if (!string.IsNullOrWhiteSpace(ssid) && ssid != "<unknown ssid>")
                {
                    return ssid.Trim('"');
                }
            }
        }
        catch
        {
            // ignore
        }
#endif
        return string.Empty;
    }

    /// <summary>推流期间拿锁：CPU 不休眠、WiFi 不全速降频、组播/广播包不被过滤。</summary>
    public static void AcquireLocks()
    {
#if ANDROID
        try
        {
            var context = Android.App.Application.Context;

            if (context.GetSystemService(Android.Content.Context.WifiService) is Android.Net.Wifi.WifiManager wifi)
            {
                if (_multicastLock is null)
                {
                    _multicastLock = wifi.CreateMulticastLock("eyes-camera-server");
                    _multicastLock!.SetReferenceCounted(false);
                }

                if (!_multicastLock.IsHeld)
                {
                    _multicastLock.Acquire();
                }

                if (_wifiLock is null)
                {
                    _wifiLock = wifi.CreateWifiLock("eyes-camera-server");
                    _wifiLock!.SetReferenceCounted(false);
                }

                if (!_wifiLock.IsHeld)
                {
                    _wifiLock.Acquire();
                }
            }

            if (context.GetSystemService(Android.Content.Context.PowerService) is Android.OS.PowerManager power)
            {
                if (_wakeLock is null)
                {
                    _wakeLock = power.NewWakeLock(Android.OS.WakeLockFlags.Partial, "eyes-camera-server");
                    _wakeLock!.SetReferenceCounted(false);
                }

                if (!_wakeLock.IsHeld)
                {
                    _wakeLock.Acquire();
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("获取网络锁失败：" + ex.Message);
        }
#endif
    }

    public static void ReleaseLocks()
    {
#if ANDROID
        try
        {
            if (_multicastLock is not null && _multicastLock.IsHeld)
            {
                _multicastLock.Release();
            }

            if (_wifiLock is not null && _wifiLock.IsHeld)
            {
                _wifiLock.Release();
            }

            if (_wakeLock is not null && _wakeLock.IsHeld)
            {
                _wakeLock.Release();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("释放网络锁失败：" + ex.Message);
        }
#endif
    }
}
