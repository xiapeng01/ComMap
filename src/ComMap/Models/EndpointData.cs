namespace ComMap.Models;

/// <summary>
/// 端点通讯参数的持久化快照。写入 settings.json 后，下次启动时恢复到端点面板。
/// </summary>
public sealed class EndpointData
{
    public EndpointKind Kind { get; set; } = EndpointKind.Serial;

    public string SerialPortName { get; set; } = "COM1";
    public string BaudRate { get; set; } = "115200";
    public string DataBits { get; set; } = "8";
    public string Parity { get; set; } = "None";
    public string StopBits { get; set; } = "One";

    public string Host { get; set; } = "127.0.0.1";
    public string Port { get; set; } = "5000";

    public string LocalAddress { get; set; } = "0.0.0.0";
    public string LocalPort { get; set; } = "5000";

    public string RemoteHost { get; set; } = "127.0.0.1";
    public string RemotePort { get; set; } = "5001";
}
