using System.Net;
using System.Net.Sockets;
using ComMap.Models;

namespace ComMap.Services;

public sealed class UdpEndpoint : ICommEndpoint
{
    private readonly EndpointConfig _config;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private CancellationTokenSource? _cts;
    private UdpClient? _client;
    private IPEndPoint? _remote;
    private Task? _receiveTask;

    public UdpEndpoint(EndpointConfig config) => _config = config;

    public string Name => $"{_config.LocalPort} → {_config.RemoteHost}:{_config.RemotePort}";
    public EndpointKind Kind => EndpointKind.Udp;
    public bool IsConnected => _client is not null;
    public string Status => IsConnected ? "已绑定" : "未绑定";

    public event EventHandler<byte[]>? DataReceived;
    public event EventHandler<string>? ErrorOccurred;
    public event EventHandler? StatusChanged;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(_config.RemoteHost).ConfigureAwait(false);
        var remoteAddress = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
            ?? throw new InvalidOperationException($"无法解析目标主机: {_config.RemoteHost}");
        _remote = new IPEndPoint(remoteAddress, _config.RemotePort);

        var local = new IPEndPoint(_config.ResolveLocalAddress(), _config.LocalPort);
        var client = new UdpClient(local);
        client.Client.ReceiveBufferSize = 65536;
        client.Client.SendBufferSize = 65536;
        _client = client;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _receiveTask = ReceiveLoopAsync(client, _cts.Token);
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        var client = _client;
        _client = null;
        client?.Close();

        if (_receiveTask is not null)
        {
            try
            {
                await _receiveTask.ConfigureAwait(false);
            }
            catch
            {
                // 取消期间的异常忽略
            }
        }

        _cts?.Dispose();
        _cts = null;
        _receiveTask = null;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (data.Length == 0) return;
        var client = _client;
        var remote = _remote;
        if (client is null || remote is null)
            throw new InvalidOperationException("UDP 端点未启动");

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var bytes = data.ToArray();
            await client.SendAsync(bytes, bytes.Length, remote).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(UdpClient client, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var result = await client.ReceiveAsync(token).ConfigureAwait(false);
                DataReceived?.Invoke(this, result.Buffer);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        catch (ObjectDisposedException)
        {
            // 正常停止
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                ErrorOccurred?.Invoke(this, $"UDP 接收失败: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _writeLock.Dispose();
    }
}
