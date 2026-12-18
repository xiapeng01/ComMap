namespace ComMap.Models;

public interface ICommEndpoint : IAsyncDisposable
{
    string Name { get; }
    EndpointKind Kind { get; }
    bool IsConnected { get; }
    string Status { get; }

    event EventHandler<byte[]>? DataReceived;
    event EventHandler<string>? ErrorOccurred;
    event EventHandler? StatusChanged;

    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync();
    Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken);
}
