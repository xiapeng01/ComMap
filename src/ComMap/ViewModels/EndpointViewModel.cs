using System.Collections.ObjectModel;
using System.IO.Ports;
using System.Net;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using ComMap.Models;

namespace ComMap.ViewModels;

public sealed class EndpointViewModel : ObservableObject
{
    private EndpointKind _kind = EndpointKind.Serial;
    private string _serialPortName = "COM1";
    private string _baudRate = "115200";
    private string _dataBits = "8";
    private string _parity = "None";
    private string _stopBits = "One";
    private string _host = "127.0.0.1";
    private string _port = "5000";
    private string _localAddress = "0.0.0.0";
    private string _localPort = "5000";
    private string _remoteHost = "127.0.0.1";
    private string _remotePort = "5001";
    private string _statusText = "待机";
    private int _statusLevel;

    public EndpointViewModel(string role)
    {
        Role = role;
        RefreshPortsCommand = new RelayCommand(RefreshPorts);
        RefreshPorts();
    }

    public string Role { get; }

    /// <summary>通讯参数发生变化时触发，用于把参数持久化到配置文件。</summary>
    public event EventHandler? ConfigurationChanged;

    public ICommand RefreshPortsCommand { get; }

    public IReadOnlyList<EndpointOption> KindOptions { get; } =
    [
        new(EndpointKind.Serial, "串口 (COM)"),
        new(EndpointKind.TcpClient, "TCP 客户端"),
        new(EndpointKind.TcpServer, "TCP 服务端"),
        new(EndpointKind.Udp, "UDP")
    ];

    public IReadOnlyList<string> BaudRates { get; } =
        ["1200", "2400", "4800", "9600", "19200", "38400", "57600", "115200", "230400", "460800", "921600"];

    public IReadOnlyList<string> DataBitsOptions { get; } = ["5", "6", "7", "8"];
    public IReadOnlyList<string> ParityOptions { get; } = ["None", "Odd", "Even", "Mark", "Space"];
    public IReadOnlyList<string> StopBitsOptions { get; } = ["One", "OnePointFive", "Two"];
    public IReadOnlyList<string> LocalAddresses { get; } = ["0.0.0.0", "127.0.0.1"];

    public ObservableCollection<string> SerialPorts { get; } = [];

    public EndpointKind Kind
    {
        get => _kind;
        set
        {
            if (SetProperty(ref _kind, value)) OnPropertyChanged(nameof(DisplayName));
        }
    }

    public string SerialPortName
    {
        get => _serialPortName;
        set
        {
            if (SetProperty(ref _serialPortName, value)) OnPropertyChanged(nameof(DisplayName));
        }
    }

    public string BaudRate
    {
        get => _baudRate;
        set => SetProperty(ref _baudRate, value);
    }

    public string DataBits
    {
        get => _dataBits;
        set => SetProperty(ref _dataBits, value);
    }

    public string Parity
    {
        get => _parity;
        set => SetProperty(ref _parity, value);
    }

    public string StopBits
    {
        get => _stopBits;
        set => SetProperty(ref _stopBits, value);
    }

    public string Host
    {
        get => _host;
        set
        {
            if (SetProperty(ref _host, value)) OnPropertyChanged(nameof(DisplayName));
        }
    }

    public string Port
    {
        get => _port;
        set
        {
            if (SetProperty(ref _port, value)) OnPropertyChanged(nameof(DisplayName));
        }
    }

    public string LocalAddress
    {
        get => _localAddress;
        set
        {
            if (SetProperty(ref _localAddress, value)) OnPropertyChanged(nameof(DisplayName));
        }
    }

    public string LocalPort
    {
        get => _localPort;
        set
        {
            if (SetProperty(ref _localPort, value)) OnPropertyChanged(nameof(DisplayName));
        }
    }

    public string RemoteHost
    {
        get => _remoteHost;
        set
        {
            if (SetProperty(ref _remoteHost, value)) OnPropertyChanged(nameof(DisplayName));
        }
    }

    public string RemotePort
    {
        get => _remotePort;
        set
        {
            if (SetProperty(ref _remotePort, value)) OnPropertyChanged(nameof(DisplayName));
        }
    }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public int StatusLevel
    {
        get => _statusLevel;
        set => SetProperty(ref _statusLevel, value);
    }

    public string DisplayName => Kind switch
    {
        EndpointKind.Serial => $"{SerialPortName} · {BaudRate} baud",
        EndpointKind.TcpClient => $"{Host}:{Port}",
        EndpointKind.TcpServer => $"监听 {LocalAddress}:{LocalPort}",
        EndpointKind.Udp => $"{LocalPort} → {RemoteHost}:{RemotePort}",
        _ => string.Empty
    };

    protected override void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        base.OnPropertyChanged(propertyName);
        // 显示用的派生属性与状态不参与持久化。
        if (propertyName is nameof(DisplayName) or nameof(StatusText) or nameof(StatusLevel)) return;
        ConfigurationChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>把已保存的通讯参数恢复到面板；空值或非法值保持当前设置。</summary>
    public void ApplySettings(EndpointData data)
    {
        if (data is null) return;

        Kind = Enum.IsDefined(data.Kind) ? data.Kind : Kind;
        SerialPortName = Pick(data.SerialPortName, SerialPortName);
        BaudRate = Pick(data.BaudRate, BaudRate);
        DataBits = Pick(data.DataBits, DataBits);
        Parity = Pick(data.Parity, Parity);
        StopBits = Pick(data.StopBits, StopBits);
        Host = Pick(data.Host, Host);
        Port = Pick(data.Port, Port);
        LocalAddress = Pick(data.LocalAddress, LocalAddress);
        LocalPort = Pick(data.LocalPort, LocalPort);
        RemoteHost = Pick(data.RemoteHost, RemoteHost);
        RemotePort = Pick(data.RemotePort, RemotePort);
    }

    /// <summary>导出当前通讯参数，供持久化使用。</summary>
    public EndpointData ToData() => new()
    {
        Kind = Kind,
        SerialPortName = SerialPortName,
        BaudRate = BaudRate,
        DataBits = DataBits,
        Parity = Parity,
        StopBits = StopBits,
        Host = Host,
        Port = Port,
        LocalAddress = LocalAddress,
        LocalPort = LocalPort,
        RemoteHost = RemoteHost,
        RemotePort = RemotePort
    };

    private static string Pick(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    public void RefreshPorts()
    {
        SerialPorts.Clear();
        try
        {
            foreach (var name in SerialPort.GetPortNames().OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
                SerialPorts.Add(name);
        }
        catch
        {
            // 某些环境不允许枚举串口，保留手动输入能力
        }

        if (SerialPorts.Count > 0 && !SerialPorts.Contains(SerialPortName))
            SerialPortName = SerialPorts[0];
    }

    public EndpointConfig BuildConfig()
    {
        switch (Kind)
        {
            case EndpointKind.Serial:
                if (string.IsNullOrWhiteSpace(SerialPortName)) throw new InvalidOperationException("请填写串口号");
                ValidateBaudRate(BaudRate);
                ValidateDataBits(DataBits);
                return new EndpointConfig
                {
                    Kind = EndpointKind.Serial,
                    SerialPortName = SerialPortName.Trim(),
                    BaudRate = Parse(BaudRate, "波特率"),
                    DataBits = Parse(DataBits, "数据位"),
                    Parity = ParseEnum<Parity>(Parity, "校验位"),
                    StopBits = ParseEnum<StopBits>(StopBits, "停止位"),
                    Handshake = Handshake.None
                };

            case EndpointKind.TcpClient:
                ValidateHost(Host);
                ValidatePort(Port, "目标端口");
                return new EndpointConfig
                {
                    Kind = EndpointKind.TcpClient,
                    Host = Host.Trim(),
                    Port = Parse(Port, "目标端口")
                };

            case EndpointKind.TcpServer:
                if (!IPAddress.TryParse(LocalAddress.Trim(), out _)) throw new InvalidOperationException("监听地址不是有效的 IP");
                ValidatePort(LocalPort, "监听端口");
                return new EndpointConfig
                {
                    Kind = EndpointKind.TcpServer,
                    LocalAddress = LocalAddress.Trim(),
                    LocalPort = Parse(LocalPort, "监听端口")
                };

            case EndpointKind.Udp:
                ValidateHost(RemoteHost);
                ValidatePort(LocalPort, "本地端口");
                ValidatePort(RemotePort, "目标端口");
                return new EndpointConfig
                {
                    Kind = EndpointKind.Udp,
                    LocalAddress = LocalAddress.Trim(),
                    LocalPort = Parse(LocalPort, "本地端口"),
                    RemoteHost = RemoteHost.Trim(),
                    RemotePort = Parse(RemotePort, "目标端口")
                };

            default:
                throw new InvalidOperationException("不支持的端点类型");
        }
    }

    private static void ValidateHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new InvalidOperationException("请填写主机地址");
    }

    private static void ValidatePort(string value, string label)
    {
        var number = Parse(value, label);
        if (number is < 1 or > 65535) throw new InvalidOperationException($"{label} 必须在 1–65535 之间");
    }

    private static void ValidateBaudRate(string value)
    {
        var number = Parse(value, "波特率");
        if (number <= 0) throw new InvalidOperationException("波特率必须为正整数");
        if (number > 10_000_000) throw new InvalidOperationException("波特率不能超过 10000000");
    }

    private static void ValidateDataBits(string value)
    {
        var number = Parse(value, "数据位");
        if (number is < 5 or > 8) throw new InvalidOperationException("数据位必须在 5–8 之间");
    }

    private static TEnum ParseEnum<TEnum>(string value, string label) where TEnum : struct, Enum =>
        Enum.TryParse<TEnum>(value?.Trim(), ignoreCase: true, out var result)
            ? result
            : throw new InvalidOperationException($"{label} 无效");

    private static int Parse(string value, string label) =>
        int.TryParse(value?.Trim(), out var number) ? number : throw new InvalidOperationException($"{label} 不是有效数字");
}
