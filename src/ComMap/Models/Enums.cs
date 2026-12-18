namespace ComMap.Models;

public enum EndpointKind
{
    Serial,
    TcpClient,
    TcpServer,
    Udp
}

public enum LogDirection
{
    System,
    AToB,
    BToA,
    Error,
    Info
}

public enum DisplayMode
{
    Text,
    Hex,
    Both
}

public sealed record EndpointOption(EndpointKind Kind, string Label);
