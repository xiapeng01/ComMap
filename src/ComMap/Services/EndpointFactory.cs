using ComMap.Models;

namespace ComMap.Services;

public sealed class EndpointFactory
{
    public ICommEndpoint Create(EndpointConfig config) => config.Kind switch
    {
        EndpointKind.Serial => new SerialEndpoint(config),
        EndpointKind.TcpClient or EndpointKind.TcpServer => new TcpEndpoint(config),
        EndpointKind.Udp => new UdpEndpoint(config),
        _ => throw new ArgumentOutOfRangeException(nameof(config), config.Kind, "不支持的端点类型")
    };
}
