using System.Net;
using System.Net.Sockets;
using ComMap.Models;

namespace ComMap.Services;

public sealed class TcpEndpoint : ICommEndpoint
{
    private readonly EndpointConfig _config;
    private readonly SemaphoreSlim _clientsLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly List<TcpClient> _clients = [];
    private readonly List<Task> _workers = [];
    private CancellationTokenSource? _cts;
    private TcpClient? _client;
    private TcpListener? _listener;

    public TcpEndpoint(EndpointConfig config) => _config = config;

    public string Name => _config.Kind == EndpointKind.TcpClient
        ? $"{_config.Host}:{_config.Port}"
        : $"*:{_config.LocalPort}";

    public EndpointKind Kind => _config.Kind;

    public bool IsConnected => _config.Kind == EndpointKind.TcpClient
        ? _client?.Connected == true
        : _listener is not null;

    public string Status
    {
        get
        {
            if (_config.Kind == EndpointKind.TcpClient)
                return IsConnected ? "已连接" : "未连接";
            return _listener is null ? "未监听" : $"监听中 ({_clients.Count})";
        }
    }

    public event EventHandler<byte[]>? DataReceived;
    public event EventHandler<string>? ErrorOccurred;
    public event EventHandler? StatusChanged;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cts.Token;

        if (_config.Kind == EndpointKind.TcpClient)
        {
            var client = new TcpClient();
            await client.ConnectAsync(_config.Host, _config.Port, token).ConfigureAwait(false);
            _client = client;
            await AddClientAsync(client).ConfigureAwait(false);
            _workers.Add(ReadLoopAsync(client, token));
        }
        else
        {
            var address = _config.ResolveLocalAddress();
            var listener = new TcpListener(address, _config.LocalPort);
            listener.Start();
            _listener = listener;
            _workers.Add(AcceptLoopAsync(listener, token));
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();

        var listener = _listener;
        _listener = null;
        listener?.Stop();

        TcpClient[] clients;
        await _clientsLock.WaitAsync().ConfigureAwait(false);
        try
        {
            clients = _clients.ToArray();
            _clients.Clear();
        }
        finally
        {
            _clientsLock.Release();
        }

        foreach (var client in clients)
        {
            try
            {
                client.Close();
                client.Dispose();
            }
            catch
            {
                // 忽略关闭异常
            }
        }

        _client = null;
        var workers = _workers.ToArray();
        if (workers.Length > 0)
        {
            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch
            {
                // 取消期间的异常已记录在运行循环中
            }
        }
        _workers.Clear();
        _cts?.Dispose();
        _cts = null;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (data.Length == 0) return;
        var bytes = data.ToArray();

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            TcpClient[] targets;
            await _clientsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                targets = _clients.ToArray();
            }
            finally
            {
                _clientsLock.Release();
            }

            if (targets.Length == 0) return;

            foreach (var target in targets)
            {
                try
                {
                    var stream = target.GetStream();
                    await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    ErrorOccurred?.Invoke(this, $"TCP 发送失败 ({Name}): {ex.Message}");
                }
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                client.NoDelay = true;
                await AddClientAsync(client).ConfigureAwait(false);
                _workers.Add(ReadLoopAsync(client, token));
                StatusChanged?.Invoke(this, EventArgs.Empty);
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
            ErrorOccurred?.Invoke(this, $"TCP 监听失败: {ex.Message}");
        }
    }

    private async Task ReadLoopAsync(TcpClient client, CancellationToken token)
    {
        try
        {
            var stream = client.GetStream();
            var buffer = new byte[65536];
            while (!token.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read == 0) break;
                DataReceived?.Invoke(this, buffer.AsSpan(0, read).ToArray());
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                ErrorOccurred?.Invoke(this, $"TCP 连接断开 ({Name}): {ex.Message}");
        }
        finally
        {
            await RemoveClientAsync(client).ConfigureAwait(false);
            try
            {
                client.Close();
                client.Dispose();
            }
            catch
            {
                // 忽略
            }
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task AddClientAsync(TcpClient client)
    {
        await _clientsLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _clients.Add(client);
        }
        finally
        {
            _clientsLock.Release();
        }
    }

    private async Task RemoveClientAsync(TcpClient client)
    {
        await _clientsLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _clients.Remove(client);
        }
        finally
        {
            _clientsLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _clientsLock.Dispose();
        _writeLock.Dispose();
    }
}
