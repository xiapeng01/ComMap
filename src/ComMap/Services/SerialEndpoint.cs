using System.IO.Ports;
using ComMap.Models;

namespace ComMap.Services;

public sealed class SerialEndpoint : ICommEndpoint
{
    private readonly EndpointConfig _config;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private SerialPort? _port;

    public SerialEndpoint(EndpointConfig config) => _config = config;

    public string Name => _config.SerialPortName;
    public EndpointKind Kind => EndpointKind.Serial;
    public bool IsConnected => _port?.IsOpen == true;
    public string Status => IsConnected ? "已打开" : "未打开";

    public event EventHandler<byte[]>? DataReceived;
    public event EventHandler<string>? ErrorOccurred;
    public event EventHandler? StatusChanged;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var port = new SerialPort(_config.SerialPortName, _config.BaudRate, _config.Parity,
            _config.DataBits, _config.StopBits)
        {
            Handshake = _config.Handshake,
            ReadBufferSize = 65536,
            WriteBufferSize = 65536,
            ReadTimeout = SerialPort.InfiniteTimeout,
            WriteTimeout = 3000
        };

        port.DataReceived += OnDataReceived;
        port.ErrorReceived += OnErrorReceived;

        try
        {
            await Task.Run(() => port.Open(), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            port.DataReceived -= OnDataReceived;
            port.ErrorReceived -= OnErrorReceived;
            port.Dispose();
            throw;
        }

        _port = port;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task StopAsync()
    {
        var port = _port;
        _port = null;
        if (port is null) return;

        port.DataReceived -= OnDataReceived;
        port.ErrorReceived -= OnErrorReceived;

        await Task.Run(() =>
        {
            try
            {
                if (port.IsOpen) port.Close();
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke(this, $"关闭串口失败: {ex.Message}");
            }
            port.Dispose();
        }, CancellationToken.None).ConfigureAwait(false);

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (data.Length == 0) return;
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var port = _port;
            if (port is null || !port.IsOpen)
                throw new InvalidOperationException("串口未打开");

            var bytes = data.ToArray();
            await Task.Run(() => port.Write(bytes, 0, bytes.Length), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void OnDataReceived(object sender, SerialDataReceivedEventArgs e)
    {
        var port = _port;
        if (port is null || !port.IsOpen) return;
        try
        {
            var buffer = new byte[8192];
            while (port.IsOpen && port.BytesToRead > 0)
            {
                var count = port.Read(buffer, 0, Math.Min(buffer.Length, port.BytesToRead));
                if (count <= 0) break;
                DataReceived?.Invoke(this, buffer.AsSpan(0, count).ToArray());
            }
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke(this, $"串口 {port.PortName} 读取失败: {ex.Message}");
        }
    }

    private void OnErrorReceived(object sender, SerialErrorReceivedEventArgs e) =>
        ErrorOccurred?.Invoke(this, $"串口错误: {e.EventType}");

    public ValueTask DisposeAsync()
    {
        StopAsync().GetAwaiter().GetResult();
        _writeLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
