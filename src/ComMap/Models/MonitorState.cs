namespace ComMap.Models;

/// <summary>监视区共享状态的变化项。</summary>
[Flags]
public enum MonitorStateChange
{
    None = 0,
    DisplayMode = 1,
    Encoding = 2,
    Protocol = 4,
    Filter = 8,
    Colors = 16,
    Paused = 32
}

/// <summary>监视区共享状态发生变化时携带的内容。</summary>
public sealed class MonitorStateChangedEventArgs : EventArgs
{
    public MonitorStateChangedEventArgs(MonitorStateChange change) => Change = change;

    public MonitorStateChange Change { get; }
}

/// <summary>
/// 监视区的共享显示状态。
///
/// 主窗口内嵌的监视区与独立的监视器窗口是两个视图，共用同一份状态，
/// 保证显示模式、文本编码、协议解析、过滤条件、日志颜色与暂停开关始终一致，
/// 不会出现「一个窗口改了、另一个窗口没反应」的情况。
/// </summary>
public sealed class MonitorState
{
    private DisplayMode _displayMode = DisplayMode.Both;
    private TextEncodingKind _encoding = TextEncodingKind.Utf8;
    private ProtocolKind _protocol = ProtocolKind.None;
    private string _filterText = string.Empty;
    private string _color1 = "#4F6BED";
    private string _color2 = "#16A34A";
    private bool _isPaused;

    /// <summary>任一显示项变化时触发，视图据此刷新绑定并重建文档。</summary>
    public event EventHandler<MonitorStateChangedEventArgs>? Changed;

    public DisplayMode DisplayMode
    {
        get => _displayMode;
        set => Set(ref _displayMode, value, MonitorStateChange.DisplayMode);
    }

    public TextEncodingKind Encoding
    {
        get => _encoding;
        set => Set(ref _encoding, value, MonitorStateChange.Encoding);
    }

    public ProtocolKind Protocol
    {
        get => _protocol;
        set => Set(ref _protocol, value, MonitorStateChange.Protocol);
    }

    public string FilterText
    {
        get => _filterText;
        set => Set(ref _filterText, value ?? string.Empty, MonitorStateChange.Filter);
    }

    /// <summary>对象 1 → 2 的日志颜色。</summary>
    public string Color1
    {
        get => _color1;
        set => Set(ref _color1, value, MonitorStateChange.Colors);
    }

    /// <summary>对象 2 → 1 的日志颜色。</summary>
    public string Color2
    {
        get => _color2;
        set => Set(ref _color2, value, MonitorStateChange.Colors);
    }

    /// <summary>是否暂停界面刷新。</summary>
    public bool IsPaused
    {
        get => _isPaused;
        set => Set(ref _isPaused, value, MonitorStateChange.Paused);
    }

    private void Set<T>(ref T field, T value, MonitorStateChange change)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Changed?.Invoke(this, new MonitorStateChangedEventArgs(change));
    }
}
