using System.Text;
using MauiApp1.Services;
using Microsoft.Maui.ApplicationModel;

namespace MauiApp1;

public partial class LogPage : ContentPage
{
    private const int MaxLines = 400;

    private readonly CameraHub _hub;
    private readonly LogService _log;
    private IDispatcherTimer? _peerTimer;
    private readonly StringBuilder _builder = new();
    private int _lineCount;
    private bool _dirty;

    public LogPage(CameraHub hub, LogService log)
    {
        InitializeComponent();
        _hub = hub;
        _log = log;

#if ANDROID
        LogLabel.FontFamily = "monospace";
#elif WINDOWS
        LogLabel.FontFamily = "Consolas";
#endif

        foreach (var entry in _log.Snapshot().TakeLast(MaxLines))
        {
            AppendLine(entry.Text);
        }

        Render();
        _hub.Chat.Changed += OnChatChanged;
        _log.EntryAdded += OnEntryAdded;

        UpdatePeerStatus();
        _peerTimer = Dispatcher.CreateTimer();
        _peerTimer.Interval = TimeSpan.FromSeconds(1);
        _peerTimer.Tick += (_, _) => UpdatePeerStatus();
        _peerTimer.Start();
    }

    protected override void OnDisappearing()
    {
        _peerTimer?.Stop();
        _peerTimer = null;
        _hub.Chat.Changed -= OnChatChanged;
        _log.EntryAdded -= OnEntryAdded;
        base.OnDisappearing();
    }

    /// <summary>顶部那行"电脑在不在线"，每秒刷新一次。</summary>
    private void UpdatePeerStatus()
    {
        try
        {
            var peer = _hub.Server.PeerAddress;
            var online = _hub.Server.IsPeerActive(15);

            if (online && peer is not null)
            {
                PeerStatusLabel.Text = $"● 电脑已连接 · {peer}";
                PeerStatusLabel.TextColor = Color.FromArgb("#22C55E");
            }
            else
            {
                PeerStatusLabel.Text = "○ 电脑未连接 · 在电脑上运行 dfy.exe view 就会连上";
                PeerStatusLabel.TextColor = Color.FromArgb("#7C8A9A");
            }
        }
        catch
        {
            // ignore
        }
    }

    private void OnChatChanged()
    {
        Dispatcher.Dispatch(RenderChat);
    }

    private void OnEntryAdded(object? sender, LogEntry entry)
    {
        Dispatcher.Dispatch(() =>
        {
            AppendLine(entry.Text);
            _dirty = true;
        });
    }

    private void AppendLine(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        _builder.AppendLine(text);
        _lineCount++;

        if (_lineCount > MaxLines)
        {
            var lines = _builder.ToString().Split('\n');
            _builder.Clear();
            foreach (var line in lines.Skip(lines.Length - MaxLines))
            {
                _builder.AppendLine(line.TrimEnd('\r'));
            }

            _lineCount = MaxLines;
        }
    }

    private void Render()
    {
        if (!_dirty)
        {
            return;
        }

        _dirty = false;
        var text = _builder.ToString();
        LogLabel.Text = string.IsNullOrWhiteSpace(text) ? "暂无日志" : text;

        Dispatcher.Dispatch(async () =>
        {
            try
            {
                await LogScroll.ScrollToAsync(LogLabel, ScrollToPosition.End, false);
            }
            catch
            {
                // ignore
            }
        });
    }

    // ------------------------------------------------------------ 对话

    private void RenderChat()
    {
        var messages = _hub.Chat.Snapshot();
        ChatStack.Children.Clear();

        if (messages.Count == 0)
        {
            ChatStack.Children.Add(new Label
            {
                Text = "还没有对话。\n在下面输入一句发给电脑；电脑通过「嘴巴」发来的文字和语音也会出现在这里。",
                FontSize = 12,
                TextColor = Color.FromArgb("#6B7A8C"),
                LineBreakMode = LineBreakMode.WordWrap,
                Margin = new Thickness(4, 8, 4, 8),
            });
            return;
        }

        foreach (var message in messages)
        {
            ChatStack.Children.Add(BuildBubble(message));
        }

        Dispatcher.Dispatch(async () =>
        {
            try
            {
                await ChatScroll.ScrollToAsync(ChatStack, ScrollToPosition.End, false);
            }
            catch
            {
                // ignore
            }
        });
    }

    private static View BuildBubble(ChatMessage message)
    {
        var mine = message.FromMe;

        var stateColor = !mine
            ? Color.FromArgb("#7C8A9A")
            : message.State switch
            {
                ChatState.Read => Color.FromArgb("#22C55E"),
                ChatState.Failed => Color.FromArgb("#EF4444"),
                ChatState.Sent => Color.FromArgb("#7C8A9A"),
                _ => Color.FromArgb("#FBBF24"),
            };

        var body = message.Kind == "voice" ? "🔊 " + message.Text : message.Text;
        if (!string.IsNullOrWhiteSpace(message.Quote))
        {
            body += $" · “{message.Quote}”";
        }

        var content = new VerticalStackLayout { Spacing = 3 };
        content.Children.Add(new Label
        {
            Text = body,
            FontSize = 14,
            TextColor = Color.FromArgb("#E6EDF3"),
            LineBreakMode = LineBreakMode.WordWrap,
        });
        content.Children.Add(new Label
        {
            Text = $"{message.TimeText} · {message.StateText}",
            FontSize = 10,
            TextColor = stateColor,
            HorizontalTextAlignment = mine ? TextAlignment.End : TextAlignment.Start,
        });

        var background = mine
            ? (message.State == ChatState.Read ? "#0E2418" : "#141A22")
            : "#16202C";
        var stroke = mine
            ? (message.State == ChatState.Read ? "#1E5B3A" : "#1E2937")
            : "#26384A";

        return new Border
        {
            BackgroundColor = Color.FromArgb(background),
            Stroke = new SolidColorBrush(Color.FromArgb(stroke)),
            StrokeThickness = 1,
            StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 12 },
            Padding = new Thickness(12, 8),
            HorizontalOptions = mine ? LayoutOptions.End : LayoutOptions.Start,
            MaximumWidthRequest = 320,
            Content = content,
        };
    }
    private void OnSendClicked(object? sender, EventArgs e)
    {
        var text = ChatEntry.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var error = _hub.SendChat(text);
        if (error is null)
        {
            ChatEntry.Text = string.Empty;
            RenderChat();
            return;
        }

        // 发送失败：消息留在列表里（红色「未送达」），下面提示一行就够，不弹窗
        RenderChat();
        ChatEntry.Text = string.Empty;
        ShowSendError(error);
    }

    /// <summary>发送失败时在输入框下面提示一行，3 秒后自动消失（不打断操作）。</summary>
    private void ShowSendError(string message)
    {
        SendErrorLabel.Text = message + "：消息已留在列表里（红色那条）";
        SendErrorLabel.IsVisible = true;

        Dispatcher.DispatchDelayed(TimeSpan.FromSeconds(3), () =>
        {
            SendErrorLabel.IsVisible = false;
            SendErrorLabel.Text = string.Empty;
        });
    }

    private void OnChatTabClicked(object? sender, EventArgs e)
    {
        ChatPanel.IsVisible = true;
        LogPanel.IsVisible = false;
        ChatTabButton.Style = (Style)Application.Current!.Resources["PrimaryButton"];
        LogTabButton.Style = (Style)Application.Current!.Resources["GhostButton"];
        HintLabel.Text = "在手机上说话/打字发给电脑；电脑收到后这里会显示「已读」。";
        RenderChat();
    }

    private void OnLogTabClicked(object? sender, EventArgs e)
    {
        ChatPanel.IsVisible = false;
        LogPanel.IsVisible = true;
        ChatTabButton.Style = (Style)Application.Current!.Resources["GhostButton"];
        LogTabButton.Style = (Style)Application.Current!.Resources["PrimaryButton"];
        HintLabel.Text = "网络通信日志：连接、密码、相机、音频、嘴巴、对话都会记在这里。";
        _dirty = true;
        Render();
    }

    private void OnClearClicked(object? sender, EventArgs e)
    {
        _log.Clear();
        _builder.Clear();
        _lineCount = 0;
        _dirty = true;
        Render();
    }

    private async void OnCloseClicked(object? sender, EventArgs e)
    {
        await Navigation.PopModalAsync();
    }
}
