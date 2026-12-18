using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ComMap.Models;

namespace ComMap.Services;

/// <summary>
/// 用户设置持久化。配置保存到 %AppData%/ComMap/settings.json。
/// </summary>
public sealed class SettingsService
{
    public const string DefaultMcpUrl = "http://127.0.0.1:3001";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
    private const int SaveDebounceMs = 120;
    private readonly string _path;
    private readonly SettingsData _data = new();
    private readonly object _dataLock = new();
    private readonly object _saveLock = new();
    private readonly object _fileLock = new();
    private readonly List<TaskCompletionSource> _saveWaiters = new();
    private Timer? _saveTimer;
    private TextEncodingKind _textEncoding = TextEncodingKind.Utf8;

    public SettingsService() : this(DefaultSettingsPath()) { }

    /// <summary>指定配置文件路径；供测试使用，避免污染用户的真实配置。</summary>
    internal SettingsService(string path)
    {
        _path = path;
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        Load();
    }

    /// <summary>默认配置文件路径：%AppData%/ComMap/settings.json。</summary>
    public static string DefaultSettingsPath()
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ComMap");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "settings.json");
    }

    public string Color1
    {
        get => _data.Color1;
        private set => _data.Color1 = value;
    }

    public string Color2
    {
        get => _data.Color2;
        private set => _data.Color2 = value;
    }

    public bool McpEnabled
    {
        get => _data.McpEnabled;
        private set => _data.McpEnabled = value;
    }

    public string McpUrl
    {
        get => _data.McpUrl;
        private set => _data.McpUrl = value;
    }

    /// <summary>监控区文本解码使用的编码，默认 UTF-8。</summary>
    public TextEncodingKind TextEncoding
    {
        get => _textEncoding;
        private set
        {
            _textEncoding = value;
            _data.TextEncoding = value.ToString();
        }
    }

    /// <summary>对象 1 的通讯参数快照，启动时恢复到端点面板。</summary>
    public EndpointData EndpointA => _data.EndpointA;

    /// <summary>对象 2 的通讯参数快照，启动时恢复到端点面板。</summary>
    public EndpointData EndpointB => _data.EndpointB;

    /// <summary>是否启用 Modbus RTU ⇄ TCP 自动格式转换。</summary>
    public bool ModbusConversion
    {
        get => _data.ModbusConversion;
        private set => _data.ModbusConversion = value;
    }

    public void SetColor1(string hex) { lock (_dataLock) Color1 = hex; QueueSave(); }

    public void SetColor2(string hex) { lock (_dataLock) Color2 = hex; QueueSave(); }

    public void SetMcpEnabled(bool enabled) { lock (_dataLock) McpEnabled = enabled; QueueSave(); }

    /// <summary>保存格式转换开关。</summary>
    public void SetModbusConversion(bool enabled) { lock (_dataLock) ModbusConversion = enabled; QueueSave(); }

    public void SetTextEncoding(TextEncodingKind kind)
    {
        lock (_dataLock) TextEncoding = kind;
        QueueSave();
    }

    /// <summary>供 MCP 路径等待设置真正落盘，写文件发生在后台线程。</summary>
    public Task SetTextEncodingAsync(TextEncodingKind kind)
    {
        lock (_dataLock) TextEncoding = kind;
        return QueueSaveAsync();
    }

    public void SetMcpUrl(string url)
    {
        lock (_dataLock) McpUrl = string.IsNullOrWhiteSpace(url) ? SettingsData.DefaultMcpUrl : url.Trim();
        QueueSave();
    }

    /// <summary>保存两个端点的通讯参数，下次启动时自动载入。</summary>
    public void SetEndpoints(EndpointData endpointA, EndpointData endpointB)
    {
        lock (_dataLock)
        {
            _data.EndpointA = endpointA ?? new EndpointData();
            _data.EndpointB = endpointB ?? new EndpointData();
        }
        // 与其它设置项保持一致：去抖后由后台线程写盘，避免界面线程同步 IO。
        // 退出时由 Flush() 强制落盘，不会丢数据。
        QueueSave();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var json = JsonSerializer.Deserialize<SettingsData>(File.ReadAllText(_path), JsonOptions);
            if (json is null) return;
            if (IsHexColor(json.Color1)) _data.Color1 = json.Color1;
            if (IsHexColor(json.Color2)) _data.Color2 = json.Color2;
            _data.McpEnabled = json.McpEnabled;
            _data.McpUrl = string.IsNullOrWhiteSpace(json.McpUrl) ? SettingsData.DefaultMcpUrl : json.McpUrl;
            _data.ModbusConversion = json.ModbusConversion;
            _textEncoding = TextEncodings.Parse(json.TextEncoding);
            _data.TextEncoding = _textEncoding.ToString();
            if (json.EndpointA is not null) _data.EndpointA = json.EndpointA;
            if (json.EndpointB is not null) _data.EndpointB = json.EndpointB;
        }
        catch
        {
            // 配置文件损坏时使用默认值
        }
    }

    private Task QueueSaveAsync()
    {
        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_saveLock)
        {
            _saveWaiters.Add(waiter);
            _saveTimer?.Dispose();
            _saveTimer = new Timer(_ => FlushPendingSave(), null, SaveDebounceMs, Timeout.Infinite);
        }
        return waiter.Task;
    }

    private void QueueSave() => _ = QueueSaveAsync();

    private void FlushPendingSave()
    {
        List<TaskCompletionSource> waiters;
        lock (_saveLock)
        {
            waiters = new List<TaskCompletionSource>(_saveWaiters);
            _saveWaiters.Clear();
            _saveTimer?.Dispose();
            _saveTimer = null;
        }

        Save();
        foreach (var waiter in waiters) waiter.TrySetResult();
    }

    /// <summary>退出前把去抖中的设置立即落盘。</summary>
    public void Flush() => FlushPendingSave();

    private void Save()
    {
        string json;
        lock (_dataLock) json = JsonSerializer.Serialize(_data, JsonOptions);

        try
        {
            lock (_fileLock)
            {
                var temp = _path + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, _path, true);
            }
        }
        catch
        {
            // 无法写入配置时不影响主功能
        }
    }

    private static bool IsHexColor(string? value) =>
        value is not null && value.Length == 7 && value[0] == '#' &&
        value.AsSpan(1).ToArray().All(Uri.IsHexDigit);

    public sealed class SettingsData
    {
        public const string DefaultMcpUrl = "http://127.0.0.1:3001";

        public string Color1 { get; set; } = "#4F6BED";
        public string Color2 { get; set; } = "#16A34A";
        public bool McpEnabled { get; set; } = true;
        public string McpUrl { get; set; } = DefaultMcpUrl;
        public string TextEncoding { get; set; } = nameof(TextEncodingKind.Utf8);
        public bool ModbusConversion { get; set; }
        public EndpointData EndpointA { get; set; } = new();
        public EndpointData EndpointB { get; set; } = new();
    }
}
