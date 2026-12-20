using System.Text;
using FlintOS.Manager.Core.Models;

namespace FlintOS.Manager.Core.Services;

public interface IOperationLogService
{
    event EventHandler<OperationLogEntry>? EntryAdded;
    IReadOnlyList<OperationLogEntry> GetEntries();
    void Info(string source, string message);
    void Warn(string source, string message);
    void Error(string source, string message);
    void Clear();
    string ExportAsText();
}

public sealed class OperationLogService : IOperationLogService
{
    private const int MaxEntries = 2000;
    private readonly object _gate = new();
    private readonly Queue<OperationLogEntry> _entries = new();

    public event EventHandler<OperationLogEntry>? EntryAdded;

    public IReadOnlyList<OperationLogEntry> GetEntries()
    {
        lock (_gate)
        {
            return _entries.ToArray();
        }
    }

    public void Info(string source, string message) => Append(LogLevel.Info, source, message);
    public void Warn(string source, string message) => Append(LogLevel.Warning, source, message);
    public void Error(string source, string message) => Append(LogLevel.Error, source, message);

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    public string ExportAsText()
    {
        var sb = new StringBuilder();
        foreach (var e in GetEntries())
        {
            string tag = e.Level switch
            {
                LogLevel.Info => "INF",
                LogLevel.Warning => "WRN",
                _ => "ERR",
            };
            sb.Append('[').Append(e.Timestamp.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append("] ")
              .Append(tag).Append(" [").Append(e.Source).Append("] ")
              .AppendLine(e.Message);
        }
        return sb.ToString();
    }

    private void Append(LogLevel level, string source, string message)
    {
        var entry = new OperationLogEntry(DateTimeOffset.UtcNow, level, source, message);
        lock (_gate)
        {
            if (_entries.Count >= MaxEntries)
            {
                _entries.Dequeue();
            }
            _entries.Enqueue(entry);
        }
        EntryAdded?.Invoke(this, entry);
    }
}
