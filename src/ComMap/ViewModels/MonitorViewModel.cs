using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Threading.Tasks;
using ComMap.Models;
using ComMap.Services;

namespace ComMap.ViewModels;

/// <summary>
/// 通信监视区的视图模型。
///
/// 同一个实例服务一个界面区域：主窗口内嵌区与独立监视器窗口各自持有一个实例，
/// 但共用同一份 <see cref="MonitorState"/>，因此两处的显示设置与暂停状态始终同步。
///
/// 实例实现了 <see cref="IDisposable"/>：独立窗口关闭时必须释放，
/// 否则 200ms 刷新定时器与日志事件订阅会随开关次数不断累积。
/// </summary>
public sealed class MonitorViewModel : ObservableObject, IDisposable
{
    private const int MaxLines = 200;

    private readonly LogService _log;
    private readonly IWindowService _windows;
    private readonly SettingsService _settings;
    private readonly MonitorState _state;
    private readonly FlowDocument _document = new();
    private readonly Dictionary<string, SolidColorBrush> _brushes = new();
    private readonly McpStreamParser _parser1 = new();
    private readonly McpStreamParser _parser2 = new();
    private readonly DispatcherTimer _displayRefreshTimer;
    private readonly object _requestLock = new();
    private readonly List<TaskCompletionSource> _displayWaiters = new();
    private string _countText = "0 行";
    private int _displayDirty;
    private int _clearRequested;
    private int _pendingEncoding = -1;
    private bool _disposed;

    public MonitorViewModel(LogService log, IWindowService windows, SettingsService settings, MonitorState state)
    {
        _log = log;
        _windows = windows;
        _settings = settings;
        _state = state;
        _document.PagePadding = new Thickness(0);
        _document.TextAlignment = TextAlignment.Left;

        // 具名订阅：窗口关闭时需要按同一委托退订，lambda 无法退订。
        _log.EntriesChanged += HandleEntriesChanged;
        _log.SummariesChanged += HandleSummariesChanged;
        _state.Changed += HandleStateChanged;

        // MCP 的摘要写回、编码切换与清空请求统一在这里合并，避免每次调用都重建文档阻塞 UI。
        // 没有 Application 实例时（例如单元测试）退回当前线程的调度器。
        var dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _displayRefreshTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _displayRefreshTimer.Tick += HandleDisplayRefreshTick;
        _displayRefreshTimer.Start();

        RebuildDocument();

        ClearCommand = new RelayCommand(ClearLogs);
        TogglePauseCommand = new RelayCommand(() => IsPaused = !IsPaused);
        ExportCommand = new RelayCommand(Export);
    }

    /// <summary>富文本文档由代码设置到 RichTextBox，按方向使用不同颜色。</summary>
    public FlowDocument Document => _document;

    public IReadOnlyList<ColorOption> ColorOptions { get; } =
    [
        new("蓝色", "#4F6BED"),
        new("绿色", "#16A34A"),
        new("紫色", "#8B5CF6"),
        new("橙色", "#F59E0B"),
        new("红色", "#EF4444"),
        new("青色", "#06B6D4"),
        new("粉色", "#EC4899"),
        new("灰色", "#6B7280")
    ];

    public IReadOnlyList<DisplayMode> DisplayModes { get; } = Enum.GetValues<DisplayMode>();

    /// <summary>编码下拉框选项，第一项为默认 UTF-8。</summary>
    public IReadOnlyList<TextEncodingOption> EncodingOptions { get; } = TextEncodings.Options;

    /// <summary>当前文本解码编码，切换后立即重建监控区内容。</summary>
    public TextEncodingKind Encoding
    {
        get => _state.Encoding;
        set
        {
            if (_state.Encoding == value) return;
            _settings.SetTextEncoding(value);
            _state.Encoding = value;
        }
    }

    /// <summary>MCP 专用：只登记待切换编码，由 UI timer 合并后应用并等待落盘。</summary>
    public Task RequestEncodingFromMcpAsync(TextEncodingKind kind)
    {
        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_requestLock)
        {
            _displayWaiters.Add(waiter);
            Volatile.Write(ref _pendingEncoding, (int)kind);
            Volatile.Write(ref _displayDirty, 1);
        }
        return waiter.Task;
    }

    /// <summary>MCP 专用：登记清空请求，由 UI timer 合并后执行。</summary>
    public Task RequestClearLogsFromMcpAsync()
    {
        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_requestLock)
        {
            _displayWaiters.Add(waiter);
            Volatile.Write(ref _clearRequested, 1);
            Volatile.Write(ref _displayDirty, 1);
        }
        return waiter.Task;
    }

    public IReadOnlyList<ProtocolOption> ProtocolOptions { get; } =
    [
        new(ProtocolKind.None, "无协议（原始）"),
        new(ProtocolKind.Mcp, "MCP / JSON-RPC")
    ];

    public ProtocolKind Protocol
    {
        get => _state.Protocol;
        set => _state.Protocol = value;
    }

    public ICommand ClearCommand { get; }
    public ICommand TogglePauseCommand { get; }
    public ICommand ExportCommand { get; }

    public string Color1Hex
    {
        get => _state.Color1;
        set
        {
            if (_state.Color1 == value) return;
            _settings.SetColor1(value);
            _state.Color1 = value;
        }
    }

    public string Color2Hex
    {
        get => _state.Color2;
        set
        {
            if (_state.Color2 == value) return;
            _settings.SetColor2(value);
            _state.Color2 = value;
        }
    }

    public bool IsPaused
    {
        get => _state.IsPaused;
        set
        {
            if (_state.IsPaused == value) return;
            if (value)
            {
                // 暂停：期间采集到的数据留在缓冲区，不丢弃。
                _log.Pause();
            }
            else
            {
                // 恢复：先把积压的数据合并进集合，再重建文档把它们补显示出来。
                _log.Resume();
            }
            // 状态变化由共享状态统一广播，两个监视窗口同步刷新。
            _state.IsPaused = value;
        }
    }

    public bool FollowLatest { get; set; } = true;

    public DisplayMode DisplayMode
    {
        get => _state.DisplayMode;
        set => _state.DisplayMode = value;
    }

    public string FilterText
    {
        get => _state.FilterText;
        set => _state.FilterText = value;
    }

    public string CountText
    {
        get => _countText;
        private set => SetProperty(ref _countText, value);
    }

    /// <summary>释放定时器并退订事件，避免窗口反复开关造成资源泄漏。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _log.EntriesChanged -= HandleEntriesChanged;
        _log.SummariesChanged -= HandleSummariesChanged;
        _state.Changed -= HandleStateChanged;
        _displayRefreshTimer.Tick -= HandleDisplayRefreshTick;
        _displayRefreshTimer.Stop();
    }

    private void HandleEntriesChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        if (_log.IsPaused)
        {
            UpdateCount();
            return;
        }

        if (!string.IsNullOrWhiteSpace(FilterText))
        {
            RebuildDocument();
            return;
        }

        foreach (var entry in _log.LastBatch)
        {
            AppendEntry(entry);
        }
        Trim();
        UpdateCount();
        OnPropertyChanged(nameof(Document));
    }

    /// <summary>摘要写回：合并到下一次刷新统一重建文档，避免逐条重绘。</summary>
    private void HandleSummariesChanged(object? sender, EventArgs e) => RequestDocumentRebuild();

    /// <summary>共享状态变化：刷新对应绑定并重建文档。</summary>
    private void HandleStateChanged(object? sender, MonitorStateChangedEventArgs e)
    {
        if (_disposed) return;
        var change = e.Change;

        if (change.HasFlag(MonitorStateChange.DisplayMode)) OnPropertyChanged(nameof(DisplayMode));
        if (change.HasFlag(MonitorStateChange.Encoding)) OnPropertyChanged(nameof(Encoding));
        if (change.HasFlag(MonitorStateChange.Protocol)) OnPropertyChanged(nameof(Protocol));
        if (change.HasFlag(MonitorStateChange.Filter)) OnPropertyChanged(nameof(FilterText));
        if (change.HasFlag(MonitorStateChange.Colors))
        {
            OnPropertyChanged(nameof(Color1Hex));
            OnPropertyChanged(nameof(Color2Hex));
        }
        if (change.HasFlag(MonitorStateChange.Paused))
        {
            OnPropertyChanged(nameof(IsPaused));
            UpdateCount();
            // 恢复时把暂停期间积压的数据补显示出来。
            if (!_state.IsPaused) RebuildDocument();
            return;
        }

        RebuildDocument();
    }

    /// <summary>请求重建监控文档。由摘要写回触发时合并处理，不阻塞调用线程。</summary>
    private void RequestDocumentRebuild()
    {
        Interlocked.Exchange(ref _displayDirty, 1);
    }

    private void HandleDisplayRefreshTick(object? sender, EventArgs e) => FlushDisplayRequests();

    private void FlushDisplayRequests()
    {
        if (_disposed) return;

        List<TaskCompletionSource> waiters;
        bool clear;
        bool dirty;
        TextEncodingKind? encoding;

        lock (_requestLock)
        {
            waiters = new List<TaskCompletionSource>(_displayWaiters);
            _displayWaiters.Clear();
            clear = Interlocked.Exchange(ref _clearRequested, 0) == 1;
            dirty = Interlocked.Exchange(ref _displayDirty, 0) == 1;
            var pending = Interlocked.Exchange(ref _pendingEncoding, -1);
            encoding = pending >= 0 ? (TextEncodingKind)pending : null;
        }

        if (!clear && !dirty && encoding is null && waiters.Count == 0) return;

        if (clear)
        {
            _parser1.Reset();
            _parser2.Reset();
            _log.Clear();
            _document.Blocks.Clear();
        }

        Task? saveTask = null;
        if (encoding is { } kind && _state.Encoding != kind)
        {
            // 写入共享状态会触发重建文档，这里只负责等待落盘。
            _state.Encoding = kind;
            saveTask = _settings.SetTextEncodingAsync(kind);
        }

        if (dirty || clear)
        {
            if (_log.IsPaused) UpdateCount();
            else RebuildDocument();
        }

        if (saveTask is null)
        {
            CompleteWaiters(waiters);
            return;
        }

        _ = saveTask.ContinueWith(
            _ => CompleteWaiters(waiters),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void CompleteWaiters(List<TaskCompletionSource> waiters)
    {
        foreach (var waiter in waiters) waiter.TrySetResult();
    }

    private void RebuildDocument()
    {
        // 重建时会重新追加历史日志，必须从头喂给有状态的解析器，避免重复摘要。
        _parser1.Reset();
        _parser2.Reset();
        _document.Blocks.Clear();
        var filter = FilterText?.Trim();
        foreach (var entry in _log.Entries.Take(MaxLines).Reverse())
        {
            if (!string.IsNullOrEmpty(filter) && !Matches(entry, filter)) continue;
            AppendEntry(entry);
        }
        UpdateCount();
        OnPropertyChanged(nameof(Document));
    }

    private void ClearLogs()
    {
        _parser1.Reset();
        _parser2.Reset();
        _log.Clear();
    }

    private void AppendEntry(LogEntry entry)
    {
        var (tag, hex) = entry.Direction switch
        {
            LogDirection.AToB => ("1→2", Color1Hex),
            LogDirection.BToA => ("2→1", Color2Hex),
            LogDirection.Error => ("错误", "#EF4444"),
            LogDirection.Info => ("提示", "#F59E0B"),
            _ => ("系统", "#8894A8")
        };

        var paragraph = new Paragraph { Margin = new Thickness(0, 1, 0, 1) };
        paragraph.Inlines.Add(new Run($"{entry.Sequence,6}  ")
        {
            Foreground = GetBrush("#6B7B91"),
            FontWeight = FontWeights.SemiBold
        });
        paragraph.Inlines.Add(new Run($"{entry.Timestamp:HH:mm:ss.fff}  ") { Foreground = GetBrush("#8894A8") });
        paragraph.Inlines.Add(new Run($"{tag,-4}  ") { Foreground = GetBrush(hex), FontWeight = FontWeights.SemiBold });
        paragraph.Inlines.Add(new Run($"{entry.Source,-10}  ") { Foreground = GetBrush("#8894A8") });

        var content = entry.HasData ? LogFormatter.Format(entry.Data, DisplayMode, Encoding) : entry.Message;
        paragraph.Inlines.Add(new Run(content) { Foreground = GetBrush(hex) });

        if (_state.Protocol == ProtocolKind.Mcp && entry.HasData)
        {
            var parser = entry.Direction == LogDirection.BToA ? _parser2 : _parser1;
            var messages = parser.Push(entry.Data);
            if (messages.Count > 0)
            {
                paragraph.Inlines.Add(new Run("  ⟦MCP⟧ " + string.Join(" | ", messages))
                {
                    Foreground = GetBrush("#06B6D4"),
                    FontWeight = FontWeights.SemiBold
                });
            }
        }

        if (!string.IsNullOrEmpty(entry.Note))
        {
            paragraph.Inlines.Add(new Run("  ⟦" + entry.Note + "⟧")
            {
                Foreground = GetBrush("#F59E0B"),
                FontWeight = FontWeights.SemiBold
            });
        }

        if (_log.Summaries.TryGetValue(entry.Sequence, out var summary))
        {
            paragraph.Inlines.Add(new Run("  ⟦AI⟧ " + summary)
            {
                Foreground = GetBrush("#EC4899"),
                FontWeight = FontWeights.SemiBold
            });
        }

        _document.Blocks.Add(paragraph);
    }

    private void Trim()
    {
        while (_document.Blocks.Count > MaxLines && _document.Blocks.FirstBlock is { } first)
        {
            _document.Blocks.Remove(first);
        }
    }

    private SolidColorBrush GetBrush(string hex)
    {
        if (_brushes.TryGetValue(hex, out var brush)) return brush;
        var color = (Color)ColorConverter.ConvertFromString(hex);
        brush = new SolidColorBrush(color);
        brush.Freeze();
        _brushes[hex] = brush;
        return brush;
    }

    private bool Matches(LogEntry entry, string filter)
    {
        if (entry.Source.Contains(filter, StringComparison.OrdinalIgnoreCase)) return true;
        if (entry.Message.Contains(filter, StringComparison.OrdinalIgnoreCase)) return true;
        if (entry.HasData)
        {
            if (LogFormatter.ToText(entry.Data, Encoding).Contains(filter, StringComparison.OrdinalIgnoreCase)) return true;
            if (LogFormatter.ToHex(entry.Data).Contains(filter, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private void UpdateCount() =>
        CountText = $"{_document.Blocks.Count} 行" + (_state.IsPaused ? " · 已暂停" : string.Empty);

    private void Export()
    {
        var builder = new StringBuilder();
        foreach (var entry in _log.Entries)
        {
            var content = entry.HasData ? LogFormatter.Format(entry.Data, DisplayMode, Encoding) : entry.Message;
            builder.Append(entry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                   .Append("  ").Append(entry.Direction)
                   .Append("  ").Append(entry.Source)
                   .Append("  ").AppendLine(content);
        }
        _windows.SaveLogFile($"ComMap-log-{DateTime.Now:yyyyMMdd-HHmmss}.txt", builder.ToString());
    }
}
