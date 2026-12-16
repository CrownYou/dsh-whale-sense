using System.Diagnostics;
using Android.Graphics;
using Android.Hardware;
using Android.OS;

using Camera = Android.Hardware.Camera;

namespace MauiApp1.Services;

/// <summary>
/// 安卓摄像头采集（Camera1 API）。
///
/// 没有用系统相机 App（那样只能拍一张），也没有往页面上嵌 SurfaceView：
/// 这里把预览渲染到一个离屏 SurfaceTexture，再从预览回调里拿 NV21 原始帧，
/// 压缩成 JPEG —— 这一份字节既是界面显示的画面，也是发给电脑的画面，
/// 所见即所传，不会出现“界面是一张、电脑收到另一张”。
///
/// 所有相机操作都跑在专用 HandlerThread 上（Camera1 的预览回调依赖 Looper），
/// 避免把界面线程卡住。
/// </summary>
public sealed class AndroidCameraSource : ICameraSource
{
    private const int Nv21 = 17;
    private const int Yv12 = 842094169;

    private HandlerThread? _thread;
    private Handler? _handler;
    private Camera? _camera;
    private SurfaceTexture? _surfaceTexture;
    private PreviewCallback? _previewCallback;

    private int _previewWidth = 320;
    private int _previewHeight = 240;
    private int _previewFormat = Nv21;
    private int _rotation;
    private int _quality = 70;
    private int _minIntervalMs = 333;
    private bool _mirror;
    private bool _torch;
    private bool _running;
    private long _lastCaptureTicks;
    private CameraInfoSnapshot? _info;

    public AndroidCameraSource()
    {
        _thread = new HandlerThread("eyes-camera");
        _thread.Start();

        // Looper 要等线程真正跑起来才有
        for (var i = 0; i < 50 && _thread.Looper is null; i++)
        {
            Thread.Sleep(10);
        }

        if (_thread.Looper is not null)
        {
            _handler = new Handler(_thread.Looper);
        }
    }

    public event EventHandler<CameraFrameEventArgs>? FrameReady;

    public event EventHandler<string>? Error;

    public bool IsRunning => _running;

    public CameraInfoSnapshot? Info => _info;

    public Task<string?> StartAsync(CameraConfig config)
    {
        return PostAsync(() => Open(config));
    }

    public Task StopAsync()
    {
        return PostAsync(() =>
        {
            CloseCamera();
            return null;
        });
    }

    public Task<string?> ApplyTorchAsync(bool on)
    {
        return PostAsync(() =>
        {
            ApplyTorch(on);
            return null;
        });
    }

    public void SetFps(double fps)
    {
        var ms = (int)Math.Round(1000.0 / Math.Clamp(fps, 0.1, 30));
        Interlocked.Exchange(ref _minIntervalMs, Math.Max(33, ms));
    }

    public void SetQuality(int quality)
    {
        Volatile.Write(ref _quality, Math.Clamp(quality, 20, 95));
    }

    public void Dispose()
    {
        try
        {
            PostAsync(() =>
            {
                CloseCamera();
                return null;
            }).Wait(1500);
        }
        catch
        {
            // ignore
        }

        try
        {
            _thread?.QuitSafely();
        }
        catch
        {
            // ignore
        }

        _thread?.Dispose();
        _thread = null;
        _handler = null;
    }

    private Task<string?> PostAsync(Func<string?> action)
    {
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = _handler;
        if (handler is null)
        {
            completion.TrySetResult("相机线程未就绪");
            return completion.Task;
        }

        var posted = handler.Post(new ActionRunnable(() =>
        {
            try
            {
                completion.TrySetResult(action());
            }
            catch (Exception ex)
            {
                completion.TrySetResult("相机操作异常：" + ex.Message);
            }
        }));

        if (!posted)
        {
            completion.TrySetResult("无法把任务投递到相机线程");
        }

        return completion.Task;
    }

    private string? Open(CameraConfig config)
    {
        CloseCamera();

        var wantFront = config.Facing == CameraFacing.Front;
        var cameraId = FindCameraId(wantFront);
        if (cameraId < 0)
        {
            return wantFront ? "这台手机没有可用的前置摄像头" : "这台手机没有可用的后置摄像头";
        }

        Camera? camera = null;
        try
        {
            camera = Camera.Open(cameraId);
            if (camera is null)
            {
                return "打开摄像头失败（Camera.Open 返回空）";
            }

            var parameters = camera.GetParameters();
            if (parameters is null)
            {
                SafeRelease(camera);
                return "读取摄像头参数失败";
            }

            var size = PickSize(parameters.SupportedPreviewSizes, config.Width, config.Height, config.UseMaxResolution);
            if (size is not null)
            {
                parameters.SetPreviewSize(size.Width, size.Height);
            }


            var focusModes = parameters.SupportedFocusModes;
            if (focusModes is not null)
            {
                if (focusModes.Contains("continuous-video"))
                {
                    parameters.FocusMode = "continuous-video";
                }
                else if (focusModes.Contains("auto"))
                {
                    parameters.FocusMode = "auto";
                }
            }

            camera.SetParameters(parameters);

            var actual = camera.GetParameters();
            if (actual is null)
            {
                SafeRelease(camera);
                return "读取摄像头参数失败";
            }

            var previewSize = actual.PreviewSize;
            _previewWidth = previewSize?.Width ?? config.Width;
            _previewHeight = previewSize?.Height ?? config.Height;
            _previewFormat = Convert.ToInt32(actual.PreviewFormat);
            if (_previewFormat != Nv21 && _previewFormat != Yv12)
            {
                // 既不是 NV21 也不是 YV12 的机型极少；按 NV21 处理
                _previewFormat = Nv21;
            }

            _quality = Math.Clamp(config.JpegQuality, 20, 95);
            SetFps(config.Fps);
            _torch = config.Torch;
            _mirror = config.MirrorFront && wantFront;

            var sensorOrientation = ReadSensorOrientation(cameraId);
            _rotation = config.RotationOverride ?? sensorOrientation;

            _surfaceTexture = new SurfaceTexture(10);
            _surfaceTexture.SetDefaultBufferSize(_previewWidth, _previewHeight);
            camera.SetPreviewTexture(_surfaceTexture);

            var bufferSize = _previewWidth * _previewHeight * 3 / 2;
            _previewCallback = new PreviewCallback(this);
            camera.SetPreviewCallbackWithBuffer(_previewCallback);
            for (var i = 0; i < 3; i++)
            {
                camera.AddCallbackBuffer(new byte[bufferSize]);
            }

            camera.StartPreview();

            _camera = camera;
            _running = true;
            _lastCaptureTicks = 0;

            ApplyTorch(_torch);

            var outputWidth = _rotation is 90 or 270 ? _previewHeight : _previewWidth;
            var outputHeight = _rotation is 90 or 270 ? _previewWidth : _previewHeight;
            _info = new CameraInfoSnapshot(
                cameraId,
                wantFront,
                sensorOrientation,
                _rotation,
                _previewWidth,
                _previewHeight,
                outputWidth,
                outputHeight,
                _torch);

            return null;
        }
        catch (Exception ex)
        {
            if (camera is not null)
            {
                SafeRelease(camera);
            }

            return "启动摄像头失败：" + ex.Message;
        }
    }

    private void CloseCamera()
    {
        _running = false;

        var camera = _camera;
        _camera = null;

        if (camera is not null)
        {
            try
            {
                camera.SetPreviewCallbackWithBuffer(null);
            }
            catch
            {
                // ignore
            }

            try
            {
                camera.StopPreview();
            }
            catch
            {
                // ignore
            }

            SafeRelease(camera);
        }

        if (_surfaceTexture is not null)
        {
            try
            {
                _surfaceTexture.Release();
            }
            catch
            {
                // ignore
            }

            _surfaceTexture.Dispose();
            _surfaceTexture = null;
        }

        _previewCallback?.Dispose();
        _previewCallback = null;
        _info = null;
    }

    private static void SafeRelease(Camera camera)
    {
        try
        {
            camera.Release();
        }
        catch
        {
            // ignore
        }

        camera.Dispose();
    }

    private void ApplyTorch(bool on)
    {
        var camera = _camera;
        if (camera is null)
        {
            return;
        }

        try
        {
            var parameters = camera.GetParameters();
            if (parameters is null)
            {
                return;
            }

            var flashModes = parameters.SupportedFlashModes;
            var supportsTorch = flashModes is not null && flashModes.Contains("torch");
            parameters.FlashMode = on && supportsTorch ? "torch" : "off";
            camera.SetParameters(parameters);
            _torch = on && supportsTorch;
            if (_info is not null)
            {
                _info = _info with { Torch = _torch };
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("切换补光灯失败：" + ex.Message);
        }
    }

    private void HandlePreviewFrame(byte[]? data, Camera? camera)
    {
        try
        {
            if (data is null || camera is null || !_running)
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            var elapsedMs = _lastCaptureTicks == 0
                ? double.MaxValue
                : (now - _lastCaptureTicks) * 1000.0 / Stopwatch.Frequency;

            if (elapsedMs < Volatile.Read(ref _minIntervalMs))
            {
                return;
            }

            _lastCaptureTicks = now;

            var jpeg = Encode(data);
            if (jpeg is null)
            {
                return;
            }

            var width = _rotation is 90 or 270 ? _previewHeight : _previewWidth;
            var height = _rotation is 90 or 270 ? _previewWidth : _previewHeight;
            FrameReady?.Invoke(this, new CameraFrameEventArgs(jpeg, width, height));
        }
        catch (Exception ex)
        {
            Error?.Invoke(this, "处理预览帧失败：" + ex.Message);
        }
        finally
        {
            // 回调缓冲区必须还回去，否则预览会停
            if (data is not null && camera is not null)
            {
                try
                {
                    camera.AddCallbackBuffer(data);
                }
                catch
                {
                    // ignore
                }
            }
        }
    }

    private byte[]? Encode(byte[] nv21)
    {
        var width = _previewWidth;
        var height = _previewHeight;
        var quality = Volatile.Read(ref _quality);

        try
        {
            using var jpegStream = new MemoryStream();
            using (var yuv = new YuvImage(nv21, (ImageFormatType)_previewFormat, width, height, null))
            {
                var rect = new Android.Graphics.Rect(0, 0, width, height);
                if (!yuv.CompressToJpeg(rect, quality, jpegStream))
                {
                    return null;
                }

                while (jpegStream.Length > CamProtocol.MaxFrameBytes && quality > 20)
                {
                    quality = Math.Max(20, quality * 4 / 5);
                    jpegStream.SetLength(0);
                    jpegStream.Position = 0;
                    if (!yuv.CompressToJpeg(rect, quality, jpegStream))
                    {
                        return null;
                    }
                }
            }

            var bytes = jpegStream.ToArray();
            if (_rotation != 0 || _mirror)
            {
                bytes = Transform(bytes, _rotation, _mirror, quality);
            }

            // 太小的帧由 UdpCameraServer 统一补长，这里只保证是合法 JPEG
            return CamProtocol.IsJpeg(bytes) ? bytes : null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("JPEG 编码失败：" + ex.Message);
            return null;
        }
    }

    private static byte[] Transform(byte[] jpeg, int rotation, bool mirror, int quality)
    {
        Bitmap? source = null;
        Bitmap? transformed = null;
        try
        {
            source = BitmapFactory.DecodeByteArray(jpeg, 0, jpeg.Length);
            if (source is null)
            {
                return jpeg;
            }

            using var matrix = new Matrix();
            if (rotation != 0)
            {
                matrix.PostRotate(rotation);
            }

            if (mirror)
            {
                matrix.PostScale(-1f, 1f);
            }

            transformed = Bitmap.CreateBitmap(source, 0, 0, source.Width, source.Height, matrix, true);
            if (transformed is null)
            {
                return jpeg;
            }

            using var stream = new MemoryStream();
            var fitQuality = quality;
            transformed.Compress(Bitmap.CompressFormat.Jpeg!, fitQuality, stream);
            while (stream.Length > CamProtocol.MaxFrameBytes && fitQuality > 20)
            {
                fitQuality = Math.Max(20, fitQuality * 4 / 5);
                stream.SetLength(0);
                stream.Position = 0;
                transformed.Compress(Bitmap.CompressFormat.Jpeg!, fitQuality, stream);
            }

            return stream.ToArray();
        }
        catch
        {
            return jpeg;
        }
        finally
        {
            transformed?.Dispose();
            source?.Dispose();
        }
    }

    private static int FindCameraId(bool front)
    {
        try
        {
            var count = Camera.NumberOfCameras;
            var fallback = -1;
            for (var i = 0; i < count; i++)
            {
                var info = new Camera.CameraInfo();
                Camera.GetCameraInfo(i, info);
                var facing = Convert.ToInt32(info.Facing);
                if (fallback < 0)
                {
                    fallback = i;
                }

                if (front && facing == 1)
                {
                    return i;
                }

                if (!front && facing == 0)
                {
                    return i;
                }
            }

            return fallback;
        }
        catch
        {
            return -1;
        }
    }

    private static int ReadSensorOrientation(int cameraId)
    {
        try
        {
            var info = new Camera.CameraInfo();
            Camera.GetCameraInfo(cameraId, info);
            return ((info.Orientation % 360) + 360) % 360;
        }
        catch
        {
            return 90;
        }
    }

    private static Camera.Size? PickSize(IList<Camera.Size>? sizes, int wantWidth, int wantHeight, bool useMax)
    {
        if (sizes is null || sizes.Count == 0)
        {
            return null;
        }

        if (useMax)
        {
            Camera.Size? largest = null;
            long largestArea = 0;
            foreach (var size in sizes)
            {
                if (size.Width <= 0 || size.Height <= 0)
                {
                    continue;
                }

                var area = (long)size.Width * size.Height;
                if (largest is null || area > largestArea)
                {
                    largest = size;
                    largestArea = area;
                }
            }

            return largest;
        }

        foreach (var size in sizes)
        {
            if (size.Width == wantWidth && size.Height == wantHeight)
            {
                return size;
            }
        }

        // 允许把宽高反过来匹配（预览尺寸总是横的）
        foreach (var size in sizes)
        {
            if (size.Width == wantHeight && size.Height == wantWidth)
            {
                return size;
            }
        }

        var targetArea = (double)wantWidth * wantHeight;
        var targetAspect = (double)Math.Max(wantWidth, wantHeight) / Math.Min(wantWidth, wantHeight);

        Camera.Size? best = null;
        var bestScore = double.MaxValue;
        foreach (var size in sizes)
        {
            if (size.Width <= 0 || size.Height <= 0)
            {
                continue;
            }

            var aspect = (double)Math.Max(size.Width, size.Height) / Math.Min(size.Width, size.Height);
            var aspectPenalty = Math.Abs(aspect - targetAspect) * 4.0;
            var areaPenalty = Math.Abs(Math.Log((double)size.Width * size.Height / targetArea));
            var score = areaPenalty + aspectPenalty;

            if (score < bestScore)
            {
                bestScore = score;
                best = size;
            }
        }

        return best ?? sizes[0];
    }

    private sealed class ActionRunnable : Java.Lang.Object, Java.Lang.IRunnable
    {
        private readonly Action _action;

        public ActionRunnable(Action action) => _action = action;

        public void Run() => _action();
    }

    private sealed class PreviewCallback : Java.Lang.Object, Camera.IPreviewCallback
    {
        private readonly AndroidCameraSource _owner;

        public PreviewCallback(AndroidCameraSource owner) => _owner = owner;

        public void OnPreviewFrame(byte[]? data, Camera? camera) => _owner.HandlePreviewFrame(data, camera);
    }
}
