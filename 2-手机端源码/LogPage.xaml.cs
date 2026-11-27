using System.Text;
using MauiApp1.Services;
using Microsoft.Maui.ApplicationModel;

namespace MauiApp1;

public partial class LogPage : ContentPage
{
    private const int MaxLines = 400;

    private readonly LogService _log;
    private readonly StringBuilder _builder = new();
    private int _lineCount;
    private bool _dirty;

    public LogPage(LogService log)
    {
        InitializeComponent();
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

        _log.EntryAdded += OnEntryAdded;
    }

    protected override void OnDisappearing()
    {
        _log.EntryAdded -= OnEntryAdded;
        base.OnDisappearing();
    }

    private void OnEntryAdded(object? sender, LogEntry entry)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            AppendLine(entry.Text);
            Render();
            _dirty = true;
        });
    }

    private void AppendLine(string text)
    {
        _builder.AppendLine(text);
        _lineCount++;

        if (_lineCount <= MaxLines)
        {
            return;
        }

        // 超长了就砍掉最旧的一段，别让 Label 无限长
        var all = _builder.ToString();
        var lines = all.Split('\n');
        _builder.Clear();
        var keep = lines.Skip(lines.Length - MaxLines).Take(MaxLines);
        foreach (var line in keep)
        {
            _builder.AppendLine(line);
        }

        _lineCount = MaxLines;
    }

    private void Render()
    {
        LogLabel.Text = _builder.Length == 0 ? "暂无日志" : _builder.ToString().TrimEnd();

        if (!_dirty)
        {
            return;
        }

        _dirty = false;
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

    private void OnClearClicked(object? sender, EventArgs e)
    {
        _log.Clear();
        _builder.Clear();
        _lineCount = 0;
        LogLabel.Text = "暂无日志";
    }

    private async void OnCloseClicked(object? sender, EventArgs e)
    {
        await Navigation.PopModalAsync();
    }
}
