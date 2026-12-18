using System.Collections.Concurrent;
using ComMap.Models;

namespace ComMap.Services;

/// <summary>
/// 后台日志数据缓冲区。只负责高并发写入与丢弃最旧数据，完全不依赖 UI 线程。
/// </summary>
public sealed class LogBuffer
{
    private const int Capacity = 5000;
    private readonly ConcurrentQueue<LogEntry> _entries = new();
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void Add(LogEntry entry)
    {
        _entries.Enqueue(entry);
        if (Interlocked.Increment(ref _count) > Capacity && _entries.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _count);
        }
    }

    public List<LogEntry> Drain(int max)
    {
        var batch = new List<LogEntry>(max);
        while (batch.Count < max && _entries.TryDequeue(out var entry))
        {
            batch.Add(entry);
            Interlocked.Decrement(ref _count);
        }
        return batch;
    }

    /// <summary>一次性取走缓冲区内的全部条目（暂停恢复时用来补显示积压数据）。</summary>
    public List<LogEntry> DrainAll()
    {
        var batch = new List<LogEntry>();
        while (_entries.TryDequeue(out var entry))
        {
            batch.Add(entry);
            Interlocked.Decrement(ref _count);
        }
        return batch;
    }

    public void Clear()
    {
        while (_entries.TryDequeue(out _))
        {
        }
        Interlocked.Exchange(ref _count, 0);
    }
}
