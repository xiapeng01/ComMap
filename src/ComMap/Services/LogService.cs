using System.Diagnostics;
using System.Windows.Threading;
using ComMap.Models;
using ComMap.ViewModels;

namespace ComMap.Services;

/// <summary>
/// UI 呈现服务：后台数据写入 LogBuffer，UI 侧仅以固定慢速节奏拉取快照。
/// </summary>
public sealed class LogService
{
    private const int UiIntervalMs = 300;
    private const int MaxDrainPerTick = 20;
    private const int MaxUiEntries = 500;
    private const int MaxLoggedPerSecond = 60;
    private const int MaxFrameHistory = 200000;
    private const int MaxNotices = 2000;

    private readonly LogBuffer _buffer = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> _summaries = new();
    private readonly object _framesLock = new();
    private readonly FrameHistory _frames = new(MaxFrameHistory);
    private readonly List<LogEntry> _notices = new();
    private readonly List<(long Sequence, string Summary)> _summaryList = new();
    private readonly object _noticesLock = new();
    private readonly DispatcherTimer _timer;
    private long _logWindowStart;
    private int _logWindowCount;
    private long _sequence;

    public LogService()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(UiIntervalMs)
        };
        _timer.Tick += (_, _) => FlushToUi();
        _timer.Start();
    }

    /// <summary>供 UI 绑定，最多保留 500 条；每次只增量插入/移除少量条目。</summary>
    public BulkObservableCollection<LogEntry> Entries { get; } = new();

    /// <summary>最近一次 UI 刷新写入的条目，供视图模型做增量同步。</summary>
    public IReadOnlyList<LogEntry> LastBatch { get; private set; } = Array.Empty<LogEntry>();

    /// <summary>是否暂停界面刷新。暂停期间采集到的数据会保留，恢复后补显示。</summary>
    public bool IsPaused { get; private set; }

    public event EventHandler? EntriesChanged;
    public event EventHandler? SummariesChanged;

    /// <summary>暂停界面刷新，期间采集到的数据暂时保留在缓冲区。</summary>
    public void Pause() => IsPaused = true;

    /// <summary>
    /// 恢复界面刷新：把暂停期间积压的条目一次性合并进界面集合，
    /// 使暂停期间的内容在恢复后补显示出来。
    /// </summary>
    public void Resume()
    {
        IsPaused = false;

        var pending = _buffer.DrainAll();
        if (pending.Count == 0) return;

        // Entries 按「新 → 旧」排列，pending 按「旧 → 新」排列，合并时把 pending 倒序放到最前。
        var merged = new List<LogEntry>(pending.Count + Entries.Count);
        for (var i = pending.Count - 1; i >= 0; i--) merged.Add(pending[i]);
        merged.AddRange(Entries);
        if (merged.Count > MaxUiEntries) merged.RemoveRange(MaxUiEntries, merged.Count - MaxUiEntries);

        Entries.ReplaceWith(merged);
    }

    /// <summary>第三方模型写回的帧解析摘要（按帧序号）。</summary>
    public IReadOnlyDictionary<long, string> Summaries => _summaries;

    /// <summary>全量帧历史（不受 UI 采样影响），按序号升序，最多保留 200000 帧。</summary>
    public int FrameCount { get { lock (_framesLock) return _frames.Count; } }

    /// <summary>按序号游标分页读取帧历史。afterSequence=0 表示从头开始。</summary>
    public IReadOnlyList<LogEntry> GetFrames(long afterSequence, int count)
    {
        lock (_framesLock) return _frames.GetRange(afterSequence, count);
    }

    public bool HasFrame(long sequence)
    {
        lock (_framesLock) return _frames.Contains(sequence);
    }

    public void SetSummary(long sequence, string summary)
    {
        if (sequence <= 0 || string.IsNullOrWhiteSpace(summary)) return;
        var text = summary.Length <= 500 ? summary : $"{summary[..500]}…";
        _summaries[sequence] = text;
        lock (_noticesLock)
        {
            _summaryList.Add((sequence, text));
            if (_summaryList.Count > MaxNotices) _summaryList.RemoveRange(0, _summaryList.Count - MaxNotices);
        }
        SummariesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>按序号取单帧；不存在返回 null。</summary>
    public LogEntry? GetFrame(long sequence)
    {
        lock (_framesLock) return _frames.GetRange(sequence - 1, 1).FirstOrDefault();
    }

    /// <summary>读取系统 / 错误 / 提示类日志行（不含数据帧）。</summary>
    public IReadOnlyList<LogEntry> GetNotices(long afterSequence, int count)
    {
        lock (_noticesLock)
        {
            return _notices.Where(e => e.Sequence > afterSequence).Take(count).ToList();
        }
    }

    /// <summary>读取已写回的解析摘要（按写入顺序）。</summary>
    public IReadOnlyList<(long Sequence, string Summary)> GetSummaryList(long afterSequence, int count)
    {
        lock (_noticesLock)
        {
            return _summaryList.Where(s => s.Sequence > afterSequence).Take(count).ToList();
        }
    }

    private void AddNotice(LogEntry entry)
    {
        lock (_noticesLock)
        {
            _notices.Add(entry);
            if (_notices.Count > MaxNotices) _notices.RemoveRange(0, _notices.Count - MaxNotices);
        }
    }

    public void Add(LogEntry entry)
    {
        if (entry.Direction is LogDirection.System or LogDirection.Error)
        {
            entry.Sequence = Interlocked.Increment(ref _sequence);
            AddNotice(entry);
            _buffer.Add(entry);
            return;
        }

        // 全量帧历史：不受 UI 采样影响，供 MCP 逐帧解析。
        // 序号分配与入队必须在同一临界区内，保证环形缓冲中序号严格单调（二分查找的前提）。
        lock (_framesLock)
        {
            entry.Sequence = Interlocked.Increment(ref _sequence);
            var evicted = _frames.Add(entry);
            if (evicted is not null) _summaries.TryRemove(evicted.Sequence, out _);
        }

        if (entry.Direction == LogDirection.Info) AddNotice(entry);

        // 高频收发时只采样少量日志用于呈现；转发统计不受影响。
        var now = Stopwatch.GetTimestamp();
        var start = Volatile.Read(ref _logWindowStart);
        if (now - start >= Stopwatch.Frequency &&
            Interlocked.CompareExchange(ref _logWindowStart, now, start) == start)
        {
            Interlocked.Exchange(ref _logWindowCount, 0);
        }

        if (Interlocked.Increment(ref _logWindowCount) <= MaxLoggedPerSecond)
            _buffer.Add(entry);
    }

    public void AddSystem(string message) =>
        Add(new LogEntry { Direction = LogDirection.System, Message = message });

    public void AddError(string message) =>
        Add(new LogEntry { Direction = LogDirection.Error, Message = message });

    public void Clear()
    {
        _buffer.Clear();
        lock (_framesLock) _frames.Clear();
        _summaries.Clear();
        lock (_noticesLock)
        {
            _notices.Clear();
            _summaryList.Clear();
        }
        LastBatch = Array.Empty<LogEntry>();
        Entries.Clear();
        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void FlushToUi()
    {
        if (_buffer.Count == 0) return;

        // 暂停期间不取走缓冲区里的数据，恢复时再补显示，避免丢日志。
        if (IsPaused) return;

        var batch = _buffer.Drain(MaxDrainPerTick);
        if (batch.Count == 0) return;

        LastBatch = batch;
        foreach (var entry in batch.AsEnumerable().Reverse())
        {
            Entries.Insert(0, entry);
        }
        while (Entries.Count > MaxUiEntries)
        {
            Entries.RemoveAt(Entries.Count - 1);
        }
        EntriesChanged?.Invoke(this, EventArgs.Empty);
    }
}
