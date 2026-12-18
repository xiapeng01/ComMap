using ComMap.Models;

namespace ComMap.Services;

/// <summary>
/// 固定容量的帧历史环形缓冲。序号单调递增，支持按游标二分定位分页读取，
/// 淘汰最旧帧为 O(1)，不会在高并发写入时产生大数组拷贝。
/// </summary>
public sealed class FrameHistory
{
    private readonly LogEntry[] _items;
    private int _start;
    private int _count;

    public FrameHistory(int capacity)
    {
        _items = new LogEntry[capacity];
    }

    public int Count => _count;

    public int Capacity => _items.Length;

    private LogEntry this[int index] => _items[(_start + index) % _items.Length];

    /// <summary>写入一帧；返回被淘汰的最旧帧（容量未满时返回 null）。</summary>
    public LogEntry? Add(LogEntry entry)
    {
        if (_count < _items.Length)
        {
            _items[(_start + _count) % _items.Length] = entry;
            _count++;
            return null;
        }
        var evicted = _items[_start];
        _items[_start] = entry;
        _start = (_start + 1) % _items.Length;
        return evicted;
    }

    /// <summary>读取序号大于 afterSequence 的前 count 帧（按序号升序）。</summary>
    public IReadOnlyList<LogEntry> GetRange(long afterSequence, int count)
    {
        var start = FindFirstAfter(afterSequence);
        var take = Math.Min(count, _count - start);
        if (take <= 0) return Array.Empty<LogEntry>();

        var result = new LogEntry[take];
        var index = (_start + start) % _items.Length;
        for (var i = 0; i < take; i++)
        {
            result[i] = _items[index];
            index = index + 1 == _items.Length ? 0 : index + 1;
        }
        return result;
    }

    public bool Contains(long sequence)
    {
        var start = FindFirstAfter(sequence - 1);
        return start < _count && this[start].Sequence == sequence;
    }

    public void Clear()
    {
        Array.Clear(_items, 0, _items.Length);
        _start = 0;
        _count = 0;
    }

    /// <summary>二分查找第一个序号大于 given 的下标。</summary>
    private int FindFirstAfter(long given)
    {
        var lo = 0;
        var hi = _count;
        while (lo < hi)
        {
            var mid = (lo + hi) >> 1;
            if (this[mid].Sequence <= given) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
}
