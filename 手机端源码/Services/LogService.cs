using System.Diagnostics;
using System.Text;

namespace MauiApp1.Services;

public enum LogLevel
{
    Info,
    Ok,
    Warn,
    Error,
}

public sealed class LogEntry
{
    public LogEntry(DateTime time, LogLevel level, string tag, string message)
    {
        Time = time;
        Level = level;
        Tag = tag;
        Message = message;
    }

    public DateTime Time { get; }

    public LogLevel Level { get; }

    public string Tag { get; }

    public string Message { get; }

    /// <summary>给“可复制文本”用的一行日志。</summary>
    public string Text => $"{Time:HH:mm:ss.fff} {Tag,-3} {Message}";

    public string LevelMark => Level switch
    {
        LogLevel.Ok => "✓",
        LogLevel.Warn => "!",
        LogLevel.Error => "✗",
        _ => "·",
    };
}

/// <summary>
/// 网络通信情况的记录本：谁在什么时候发了什么、回了什么、有没有出错。
/// 后台线程随手 Add，界面自己挑线程来取。
/// </summary>
public sealed class LogService
{
    private const int MaxEntries = 500;
    private readonly object _sync = new();
    private readonly List<LogEntry> _entries = new();

    public event EventHandler<LogEntry>? EntryAdded;

    public void Add(LogLevel level, string tag, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, tag, message);
        lock (_sync)
        {
            _entries.Add(entry);
            if (_entries.Count > MaxEntries)
            {
                _entries.RemoveRange(0, _entries.Count - MaxEntries);
            }
        }

        Debug.WriteLine(entry.Text);
        try
        {
            EntryAdded?.Invoke(this, entry);
        }
        catch
        {
            // 日志不能因为界面异常而中断
        }
    }

    public void Info(string tag, string message) => Add(LogLevel.Info, tag, message);

    public void Ok(string tag, string message) => Add(LogLevel.Ok, tag, message);

    public void Warn(string tag, string message) => Add(LogLevel.Warn, tag, message);

    public void Error(string tag, string message) => Add(LogLevel.Error, tag, message);

    public IReadOnlyList<LogEntry> Snapshot()
    {
        lock (_sync)
        {
            return _entries.ToArray();
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
        }
    }

    public string AsText(int maxLines = 300)
    {
        var snapshot = Snapshot();
        var start = Math.Max(0, snapshot.Count - maxLines);
        var builder = new StringBuilder();
        for (var i = start; i < snapshot.Count; i++)
        {
            builder.AppendLine(snapshot[i].Text);
        }

        return builder.ToString();
    }
}
