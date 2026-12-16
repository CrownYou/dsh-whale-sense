using MauiApp1.Services;
using Microsoft.Maui.ApplicationModel;

namespace MauiApp1;

public partial class SettingsPage : ContentPage
{
    private readonly CameraHub _hub;
    private readonly AppSettings _settings;
    private readonly LogService _log;
    private bool _applying;

    public SettingsPage(CameraHub hub, AppSettings settings, LogService log)
    {
        InitializeComponent();

        _hub = hub;
        _settings = settings;
        _log = log;

        var resolutions = new List<string> { CamProtocol.MaxResolutionChoice };
        resolutions.AddRange(CamProtocol.ResolutionChoices);
        ResolutionPicker.ItemsSource = resolutions;

        if (settings.UseMaxResolution)
        {
            ResolutionPicker.SelectedItem = CamProtocol.MaxResolutionChoice;
        }
        else
        {
            var currentResolution = CamProtocol.FormatResolution(settings.ResolutionWidth, settings.ResolutionHeight);
            ResolutionPicker.SelectedItem = CamProtocol.ResolutionChoices.Contains(currentResolution)
                ? currentResolution
                : CamProtocol.ResolutionChoices.FirstOrDefault(r =>
                    CamProtocol.TryParseResolution(r, out var w, out var h) && w == 320 && h == 240) ?? CamProtocol.ResolutionChoices[5];
        }

        CameraPicker.ItemsSource = new List<string> { "后置摄像头", "前置摄像头" };
        CameraPicker.SelectedIndex = settings.FrontCamera ? 1 : 0;

        RotationPicker.ItemsSource = AppSettings.RotationModes.ToList();
        RotationPicker.SelectedItem = AppSettings.RotationModes.Contains(settings.RotationMode)
            ? settings.RotationMode
            : AppSettings.RotationAuto;

        MirrorSwitch.IsToggled = settings.MirrorFront;
        TorchSwitch.IsToggled = settings.Torch;
        AnnounceSwitch.IsToggled = settings.Announce;
        AutoStartSwitch.IsToggled = settings.AutoStart;

        ControlPortEntry.Text = settings.ControlPort.ToString();
        VideoPortEntry.Text = settings.VideoPort.ToString();
        AudioPortEntry.Text = settings.AudioPort.ToString();
        MouthPortEntry.Text = settings.MouthPort.ToString();
        PasswordEntry.Text = settings.Password;
        ChimeSwitch.IsToggled = settings.Chimes;
        MicSwitch.IsToggled = settings.Microphone;

        FpsSlider.Value = Math.Clamp(settings.Fps, FpsSlider.Minimum, FpsSlider.Maximum);
        QualitySlider.Value = Math.Clamp(settings.JpegQuality, QualitySlider.Minimum, QualitySlider.Maximum);
        FpsCaption.Text = $"采集帧率：{FpsSlider.Value:0.#} 帧/秒";
        QualityCaption.Text = $"JPEG 质量：{QualitySlider.Value:0}";

        FpsSlider.ValueChanged += (_, e) => FpsCaption.Text = $"采集帧率：{e.NewValue:0.#} 帧/秒";
        QualitySlider.ValueChanged += (_, e) => QualityCaption.Text = $"JPEG 质量：{e.NewValue:0}";
    }

    private async void OnCancelClicked(object? sender, EventArgs e)
    {
        await Navigation.PopModalAsync();
    }

    private async void OnSaveClicked(object? sender, EventArgs e)
    {
        if (_applying)
        {
            return;
        }

        if (!int.TryParse(ControlPortEntry.Text, out var controlPort) || controlPort is < 1 or > 65535)
        {
            await DisplayAlert("端口不对", "控制端口要是 1 ~ 65535 的数字，默认 8080。", "知道了");
            return;
        }

        if (!int.TryParse(VideoPortEntry.Text, out var videoPort) || videoPort is < 1 or > 65535)
        {
            await DisplayAlert("端口不对", "视频端口要是 1 ~ 65535 的数字，默认 8081。", "知道了");
            return;
        }

        if (!int.TryParse(AudioPortEntry.Text, out var audioPort) || audioPort is < 1 or > 65535)
        {
            await DisplayAlert("端口不对", "音频端口要是 1 ~ 65535 的数字，默认 8082。", "知道了");
            return;
        }

        if (!int.TryParse(MouthPortEntry.Text, out var mouthPort) || mouthPort is < 1 or > 65535)
        {
            await DisplayAlert("端口不对", "嘴巴端口要是 1 ~ 65535 的数字，默认 8083。", "知道了");
            return;
        }

        if (controlPort == videoPort || controlPort == audioPort || controlPort == mouthPort ||
            videoPort == audioPort || videoPort == mouthPort || audioPort == mouthPort)
        {
            await DisplayAlert("端口冲突", "控制 / 视频 / 音频 / 嘴巴 四个端口不能重复。", "知道了");
            return;
        }

        var resolution = ResolutionPicker.SelectedItem as string;
        var useMax = resolution == CamProtocol.MaxResolutionChoice;
        var width = 0;
        var height = 0;
        if (!useMax && !CamProtocol.TryParseResolution(resolution, out width, out height))
        {
            await DisplayAlert("分辨率不对", "请从列表里选一个分辨率。", "知道了");
            return;
        }

        _applying = true;

        try
        {
            _settings.ControlPort = controlPort;
            _settings.VideoPort = videoPort;
            _settings.AudioPort = audioPort;
            _settings.MouthPort = mouthPort;
            _settings.Password = (PasswordEntry.Text ?? string.Empty).Trim();
            _settings.Chimes = ChimeSwitch.IsToggled;
            _settings.Microphone = MicSwitch.IsToggled;
            if (useMax)
            {
                _settings.UseMaxResolution = true;
            }
            else
            {
                _settings.UseMaxResolution = false;
                _settings.SetResolution(width, height);
            }

            _settings.Fps = Math.Round(FpsSlider.Value, 1);
            _settings.JpegQuality = (int)Math.Round(QualitySlider.Value);
            _settings.FrontCamera = CameraPicker.SelectedIndex == 1;
            _settings.MirrorFront = MirrorSwitch.IsToggled;
            _settings.Torch = TorchSwitch.IsToggled;
            _settings.RotationMode = RotationPicker.SelectedItem as string ?? AppSettings.RotationAuto;
            _settings.Announce = AnnounceSwitch.IsToggled;
            _settings.AutoStart = AutoStartSwitch.IsToggled;
            _settings.Save();

            _log.Info("SYS", $"设置已更新：{_settings.ResolutionLabel} · {_settings.Fps:0.#} 帧/秒 · 质量 {_settings.JpegQuality}");

            await _hub.ApplySettingsAsync();
            await Navigation.PopModalAsync();
        }
        catch (Exception ex)
        {
            _log.Error("SYS", "应用设置失败：" + ex.Message);
            await DisplayAlert("应用失败", ex.Message, "知道了");
        }
        finally
        {
            _applying = false;
        }
    }
}
