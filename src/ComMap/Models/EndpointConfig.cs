using System.IO.Ports;
using System.Net;

namespace ComMap.Models;

public sealed class EndpointConfig
{
    public EndpointKind Kind { get; set; }

    public string SerialPortName { get; set; } = "COM1";
    public int BaudRate { get; set; } = 9600;
    public int DataBits { get; set; } = 8;
    public Parity Parity { get; set; } = Parity.None;
    public StopBits StopBits { get; set; } = StopBits.One;
    public Handshake Handshake { get; set; } = Handshake.None;

    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 5000;

    public string LocalAddress { get; set; } = "0.0.0.0";
    public int LocalPort { get; set; } = 5000;

    public string RemoteHost { get; set; } = "127.0.0.1";
    public int RemotePort { get; set; } = 5001;

    public string DisplayName => Kind switch
    {
        EndpointKind.Serial => $"串口 {SerialPortName}",
        EndpointKind.TcpClient => $"TCP 连接 {Host}:{Port}",
        EndpointKind.TcpServer => $"TCP 监听 {LocalAddress}:{LocalPort}",
        EndpointKind.Udp => $"UDP {LocalPort} → {RemoteHost}:{RemotePort}",
        _ => Kind.ToString()
    };

    public IPAddress ResolveLocalAddress() =>
        string.IsNullOrWhiteSpace(LocalAddress) || LocalAddress == "0.0.0.0"
            ? IPAddress.Any
            : IPAddress.Parse(LocalAddress);
}
