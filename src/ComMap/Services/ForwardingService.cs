using System.Threading.Channels;
using ComMap.Models;

namespace ComMap.Services;

public sealed class ForwardingService
{
    /// <summary>开启格式转换时，未成帧数据的空闲冲刷时间。</summary>
    private const int IdleFlushMs = 1000;

    private readonly LogService _log;
    private readonly EndpointFactory _factory;
    private ICommEndpoint? _endpointA;
    private ICommEndpoint? _endpointB;
    private CancellationTokenSource? _cts;
    private Channel<byte[]>? _channelAB;
    private Channel<byte[]>? _channelBA;
    private Task? _pumpAB;
    private Task? _pumpBA;
    private volatile bool _forwardAToB = true;
    private volatile bool _forwardBToA = true;
    private long _bytesAToB;
    private long _bytesBToA;
    private long _packetsAToB;
    private long _packetsBToA;
    private long _errorCount;
    private long _convertedFrames;
    private ModbusFrameConverter? _converter;
    private volatile bool _modbusConversion;

    public ForwardingService(LogService log, EndpointFactory factory)
    {
        _log = log;
        _factory = factory;
    }

    public bool IsRunning { get; private set; }
    public DateTime? StartedAt { get; private set; }
    public string EndpointAName => _endpointA?.Name ?? "—";
    public string EndpointBName => _endpointB?.Name ?? "—";
    public string EndpointAStatus => _endpointA?.Status ?? "未启动";
    public string EndpointBStatus => _endpointB?.Status ?? "未启动";
    public bool EndpointAConnected => _endpointA?.IsConnected == true;
    public bool EndpointBConnected => _endpointB?.IsConnected == true;

    public bool ForwardAToB => _forwardAToB;
    public bool ForwardBToA => _forwardBToA;

    /// <summary>是否启用 Modbus RTU ⇄ TCP 自动格式转换。</summary>
    public bool ModbusConversionEnabled => _modbusConversion;

    /// <summary>已转换的帧数。</summary>
    public long ConvertedFrames => Interlocked.Read(ref _convertedFrames);

    /// <summary>识别到的对象 1 帧格式。</summary>
    public string ModbusFormatA => ModbusFrameFormats.DisplayName(_converter?.ObservedFormatA);

    /// <summary>识别到的对象 2 帧格式。</summary>
    public string ModbusFormatB => ModbusFrameFormats.DisplayName(_converter?.ObservedFormatB);

    public long BytesAToB => Interlocked.Read(ref _bytesAToB);
    public long BytesBToA => Interlocked.Read(ref _bytesBToA);
    public long PacketsAToB => Interlocked.Read(ref _packetsAToB);
    public long PacketsBToA => Interlocked.Read(ref _packetsBToA);
    public long ErrorCount => Interlocked.Read(ref _errorCount);

    public event EventHandler? StateChanged;

    public void SetDirections(bool aToB, bool bToA)
    {
        _forwardAToB = aToB;
        _forwardBToA = bToA;
    }

    /// <summary>开启或关闭 RTU ⇄ TCP 自动转换，运行中也可切换。</summary>
    public void SetModbusConversion(bool enabled) => _modbusConversion = enabled;

    public async Task StartAsync(EndpointConfig configA, EndpointConfig configB, bool forwardAToB, bool forwardBToA)
    {
        if (IsRunning) throw new InvalidOperationException("转发服务已在运行");

        _forwardAToB = forwardAToB;
        _forwardBToA = forwardBToA;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _channelAB = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        _channelBA = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });

        var a = _factory.Create(configA);
        var b = _factory.Create(configB);
        _endpointA = a;
        _endpointB = b;

        a.DataReceived += OnADataReceived;
        b.DataReceived += OnBDataReceived;
        a.ErrorOccurred += OnAError;
        b.ErrorOccurred += OnBError;
        a.StatusChanged += OnAStatus;
        b.StatusChanged += OnBStatus;

        Interlocked.Exchange(ref _bytesAToB, 0);
        Interlocked.Exchange(ref _bytesBToA, 0);
        Interlocked.Exchange(ref _packetsAToB, 0);
        Interlocked.Exchange(ref _packetsBToA, 0);
        Interlocked.Exchange(ref _errorCount, 0);
        Interlocked.Exchange(ref _convertedFrames, 0);

        // 转换器按端点类型确定「对端期望格式」的兜底判断。
        _converter = new ModbusFrameConverter(configA.Kind, configB.Kind);

        try
        {
            _log.AddSystem($"正在启动端点 A：{a.Name}");
            await a.StartAsync(token).ConfigureAwait(false);
            _log.AddSystem($"正在启动端点 B：{b.Name}");
            await b.StartAsync(token).ConfigureAwait(false);
        }
        catch
        {
            await CleanupAsync().ConfigureAwait(false);
            throw;
        }

        _pumpAB = Task.Run(() => PumpAsync(
            _channelAB!.Reader, b, LogDirection.AToB, "A → B", _converter,
            count =>
            {
                Interlocked.Add(ref _bytesAToB, count);
                Interlocked.Increment(ref _packetsAToB);
            }, token));
        _pumpBA = Task.Run(() => PumpAsync(
            _channelBA!.Reader, a, LogDirection.BToA, "B → A", _converter,
            count =>
            {
                Interlocked.Add(ref _bytesBToA, count);
                Interlocked.Increment(ref _packetsBToA);
            }, token));

        IsRunning = true;
        StartedAt = DateTime.Now;
        StateChanged?.Invoke(this, EventArgs.Empty);
        _log.AddSystem($"转发已启动：{a.Name} ⇄ {b.Name}");
    }

    public async Task StopAsync()
    {
        if (!IsRunning && _endpointA is null && _endpointB is null) return;

        _cts?.Cancel();
        _channelAB?.Writer.TryComplete();
        _channelBA?.Writer.TryComplete();

        if (_pumpAB is not null)
        {
            try { await _pumpAB.ConfigureAwait(false); } catch { /* 忽略取消异常 */ }
        }
        if (_pumpBA is not null)
        {
            try { await _pumpBA.ConfigureAwait(false); } catch { /* 忽略取消异常 */ }
        }

        await CleanupAsync().ConfigureAwait(false);

        IsRunning = false;
        StartedAt = null;
        StateChanged?.Invoke(this, EventArgs.Empty);
        _log.AddSystem("转发已停止");
    }

    private async Task CleanupAsync()
    {
        if (_endpointA is not null)
        {
            _endpointA.DataReceived -= OnADataReceived;
            _endpointA.ErrorOccurred -= OnAError;
            _endpointA.StatusChanged -= OnAStatus;
        }
        if (_endpointB is not null)
        {
            _endpointB.DataReceived -= OnBDataReceived;
            _endpointB.ErrorOccurred -= OnBError;
            _endpointB.StatusChanged -= OnBStatus;
        }

        var endpoints = new[] { _endpointA, _endpointB }.Where(e => e is not null).Distinct().ToArray();
        foreach (var endpoint in endpoints)
        {
            try
            {
                await endpoint!.StopAsync().ConfigureAwait(false);
                await endpoint.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.AddError($"关闭端点失败: {ex.Message}");
            }
        }

        _cts?.Dispose();
        _cts = null;
        _endpointA = null;
        _endpointB = null;
        _pumpAB = null;
        _pumpBA = null;
        _channelAB = null;
        _channelBA = null;
        // 转换器一并重置，避免启动失败后仍显示上一次的帧格式。
        _converter = null;
    }

    private void OnADataReceived(object? sender, byte[] data)
    {
        if (_forwardAToB && _channelAB is not null)
            _channelAB.Writer.TryWrite(data);
        else
            _log.Add(new LogEntry
            {
                Direction = LogDirection.Info,
                Source = "A 接收",
                Message = $"收到 {data.Length} 字节（A → B 已关闭，未转发）"
            });
    }

    private void OnBDataReceived(object? sender, byte[] data)
    {
        if (_forwardBToA && _channelBA is not null)
            _channelBA.Writer.TryWrite(data);
        else
            _log.Add(new LogEntry
            {
                Direction = LogDirection.Info,
                Source = "B 接收",
                Message = $"收到 {data.Length} 字节（B → A 已关闭，未转发）"
            });
    }

    private void OnAError(object? sender, string message) => ReportError("A", message);
    private void OnBError(object? sender, string message) => ReportError("B", message);
    private void OnAStatus(object? sender, EventArgs e) => StateChanged?.Invoke(this, EventArgs.Empty);
    private void OnBStatus(object? sender, EventArgs e) => StateChanged?.Invoke(this, EventArgs.Empty);

    private void ReportError(string source, string message)
    {
        Interlocked.Increment(ref _errorCount);
        _log.AddError($"[{source}] {message}");
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task PumpAsync(
        ChannelReader<byte[]> reader,
        ICommEndpoint target,
        LogDirection direction,
        string label,
        ModbusFrameConverter converter,
        Action<int> onSent,
        CancellationToken token)
    {
        try
        {
            Task<byte[]>? pendingRead = null;
            while (!token.IsCancellationRequested)
            {
                pendingRead ??= reader.ReadAsync(token).AsTask();

                Task completed;
                if (_modbusConversion)
                {
                    // 开启转换时需要等待成帧，设置空闲超时把残留的半帧原样发出。
                    completed = await WaitForDataOrIdleAsync(pendingRead, token).ConfigureAwait(false);
                }
                else
                {
                    completed = pendingRead;
                }

                if (completed == pendingRead)
                {
                    var data = await pendingRead.ConfigureAwait(false);
                    pendingRead = null;
                    if (data.Length == 0) continue;

                    if (_modbusConversion)
                    {
                        // 开启转换时按 Modbus 帧切分，必要时做 RTU ⇄ TCP 互转。
                        foreach (var outbound in converter.Process(direction, data))
                        {
                            if (!await SendAsync(target, outbound, direction, label, onSent, token).ConfigureAwait(false)) return;
                        }
                    }
                    else
                    {
                        // 关闭转换时，先把转换器里残留的半帧原样发出，避免丢字节。
                        if (converter.HasPending(direction))
                        {
                            foreach (var outbound in converter.Flush(direction))
                            {
                                if (!await SendAsync(target, outbound, direction, label, onSent, token).ConfigureAwait(false)) return;
                            }
                        }

                        if (!await SendAsync(target, new ModbusOutbound(data, null), direction, label, onSent, token).ConfigureAwait(false))
                        {
                            return;
                        }
                    }
                }
                else if (converter.HasPending(direction))
                {
                    // 空闲超时：缓存中的半帧没有等到后续字节，原样透传。
                    foreach (var outbound in converter.Flush(direction))
                    {
                        if (!await SendAsync(target, outbound, direction, label, onSent, token).ConfigureAwait(false)) return;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
    }

    /// <summary>
    /// 等待下一批数据，最长等待空闲超时；返回先完成的那个任务。
    /// 空闲计时用独立的可取消令牌：数据先到时立即结束计时，
    /// 避免未完成的延时任务持续堆积，也避免停止时集中触发大量取消回调。
    /// </summary>
    private static async Task<Task> WaitForDataOrIdleAsync(Task<byte[]> pendingRead, CancellationToken token)
    {
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        idleCts.CancelAfter(IdleFlushMs);
        var idleTask = Task.Delay(Timeout.Infinite, idleCts.Token);
        try
        {
            return await Task.WhenAny(pendingRead, idleTask).ConfigureAwait(false);
        }
        finally
        {
            // 数据先到时立刻结束空闲计时，不让等待任务挂满一个超时周期。
            idleCts.Cancel();
        }
    }

    /// <summary>发送一个数据块，返回 false 表示应结束本方向的转发。</summary>
    private async Task<bool> SendAsync(
        ICommEndpoint target,
        ModbusOutbound outbound,
        LogDirection direction,
        string label,
        Action<int> onSent,
        CancellationToken token)
    {
        _log.Add(new LogEntry
        {
            Direction = direction,
            Source = label,
            Data = outbound.Data,
            Message = $"{label} {outbound.Data.Length} 字节",
            Note = outbound.Note
        });

        try
        {
            await target.SendAsync(outbound.Data, token).ConfigureAwait(false);
            onSent(outbound.Data.Length);
            if (!string.IsNullOrEmpty(outbound.Note)) Interlocked.Increment(ref _convertedFrames);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            ReportError(label, $"发送失败: {ex.Message}");
            return true;
        }
    }
}
