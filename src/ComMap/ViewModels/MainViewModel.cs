using System.Windows.Input;
using System.Windows.Threading;
using ComMap.Models;
using ComMap.Services;

namespace ComMap.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly ForwardingService _forwarder;
    private readonly LogService _log;
    private readonly IWindowService _windows;
    private readonly SettingsService _settings;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _saveTimer;
    private readonly SemaphoreSlim _toggleGate = new(1, 1);
    private bool _isRunning;
    private bool _isStarting;
    private bool _forwardAToB = true;
    private bool _forwardBToA = true;
    private bool _modbusConversion;
    private string _modbusFormatText = string.Empty;
    private string _errorMessage = string.Empty;
    private string _uptimeText = "未运行";
    private string _bytesAToBText = "0 B";
    private string _bytesBToAText = "0 B";
    private string _packetsText = "0 帧";
    private string _errorCountText = "0";
    private bool _isDarkTheme;

    public MainViewModel(ForwardingService forwarder, LogService log, IWindowService windows, SettingsService settings)
    {
        _forwarder = forwarder;
        _log = log;
        _windows = windows;
        _settings = settings;
        EndpointA = new EndpointViewModel("A");
        EndpointB = new EndpointViewModel("B");
        // 与独立监视器窗口共用同一份监视状态，两个视图的显示设置与暂停开关保持同步。
        Monitor = new MonitorViewModel(log, windows, settings, windows.MonitorState);
        Mcp = new McpSettingsViewModel(settings);

        // 参数改动后延迟落盘，避免逐字符输入时频繁写文件。
        _saveTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(400)
        };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            SaveEndpointSettings();
        };

        // 启动时载入上次保存的通讯参数（只恢复参数，不自动开始转发）。
        EndpointA.ApplySettings(_settings.EndpointA);
        EndpointB.ApplySettings(_settings.EndpointB);
        EndpointA.ConfigurationChanged += (_, _) => ScheduleEndpointSave();
        EndpointB.ConfigurationChanged += (_, _) => ScheduleEndpointSave();

        // 恢复格式转换开关，并同步给转发服务。
        _modbusConversion = _settings.ModbusConversion;
        _forwarder.SetModbusConversion(_modbusConversion);

        StartStopCommand = new AsyncRelayCommand(ToggleRunning);
        OpenMonitorCommand = new RelayCommand(() => _windows.ShowMonitor());
        ToggleThemeCommand = new RelayCommand(() => IsDarkTheme = !IsDarkTheme);

        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _timer.Tick += (_, _) => RefreshStatus();
        _timer.Start();

        RefreshStatus();
    }

    public EndpointViewModel EndpointA { get; }
    public EndpointViewModel EndpointB { get; }
    public MonitorViewModel Monitor { get; }
    public McpSettingsViewModel Mcp { get; }

    public ICommand StartStopCommand { get; }
    public ICommand OpenMonitorCommand { get; }
    public ICommand ToggleThemeCommand { get; }

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (SetProperty(ref _isRunning, value))
            {
                OnPropertyChanged(nameof(StartButtonText));
                OnPropertyChanged(nameof(RunningText));
                OnPropertyChanged(nameof(IsEndpointEditable));
            }
        }
    }

    /// <summary>转发运行期间端点通讯参数不可修改。</summary>
    public bool IsEndpointEditable => !IsRunning && !_isStarting;

    public bool ForwardAToB
    {
        get => _forwardAToB;
        set
        {
            if (SetProperty(ref _forwardAToB, value)) UpdateDirections();
        }
    }

    public bool ForwardBToA
    {
        get => _forwardBToA;
        set
        {
            if (SetProperty(ref _forwardBToA, value)) UpdateDirections();
        }
    }

    /// <summary>Modbus RTU ⇄ TCP 自动格式转换开关，运行中也可切换。</summary>
    public bool ModbusConversionEnabled
    {
        get => _modbusConversion;
        set
        {
            if (!SetProperty(ref _modbusConversion, value)) return;
            _settings.SetModbusConversion(value);
            _forwarder.SetModbusConversion(value);
            OnPropertyChanged(nameof(ModbusFormatText));
        }
    }

    /// <summary>识别到的帧格式与转换计数。</summary>
    public string ModbusFormatText
    {
        get => _modbusFormatText;
        private set => SetProperty(ref _modbusFormatText, value);
    }

    public bool IsDarkTheme
    {
        get => _isDarkTheme;
        set
        {
            if (SetProperty(ref _isDarkTheme, value)) App.SetTheme(value);
        }
    }

    public string StartButtonText => IsRunning ? "■  停止转发" : "▶  启动转发";
    public string RunningText => IsRunning ? "运行中" : "已停止";

    /// <summary>窗口标题，带当前构建版本号。</summary>
    public string WindowTitle => $"ComMap · 通信转发器 v{App.VersionText}";

    /// <summary>状态栏右侧信息，带当前构建版本号。</summary>
    public string FooterText => $"Mica Apps · ComMap v{App.VersionText} · .NET 10";

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value)) OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    public string UptimeText
    {
        get => _uptimeText;
        private set => SetProperty(ref _uptimeText, value);
    }

    public string BytesAToBText
    {
        get => _bytesAToBText;
        private set => SetProperty(ref _bytesAToBText, value);
    }

    public string BytesBToAText
    {
        get => _bytesBToAText;
        private set => SetProperty(ref _bytesBToAText, value);
    }

    public string PacketsText
    {
        get => _packetsText;
        private set => SetProperty(ref _packetsText, value);
    }

    public string ErrorCountText
    {
        get => _errorCountText;
        private set => SetProperty(ref _errorCountText, value);
    }

    private async Task ToggleRunning()
    {
        await _toggleGate.WaitAsync();
        try
        {
            ErrorMessage = string.Empty;
            if (IsRunning)
            {
                try
                {
                    // 端口关闭与 pump 等待放到后台线程，避免阻塞界面。
                    await Task.Run(() => _forwarder.StopAsync());
                }
                catch (Exception ex)
                {
                    ErrorMessage = $"停止失败：{ex.Message}";
                    _log.AddError(ErrorMessage);
                }
                IsRunning = _forwarder.IsRunning;
                return;
            }

            // 启动过程中同样锁定参数，避免端口打开期间被改写。
            _isStarting = true;
            OnPropertyChanged(nameof(IsEndpointEditable));
            try
            {
                var configA = EndpointA.BuildConfig();
                var configB = EndpointB.BuildConfig();
                if (configA.Kind == configB.Kind && configA.Kind == EndpointKind.Serial &&
                    configA.SerialPortName == configB.SerialPortName)
                    throw new InvalidOperationException("端点 A 与端点 B 不能占用同一个串口");

                await _forwarder.StartAsync(configA, configB, _forwardAToB, _forwardBToA);
                IsRunning = _forwarder.IsRunning;
                if (IsRunning) SaveEndpointSettings();
            }
            catch (Exception ex)
            {
                ErrorMessage = $"启动失败：{ex.Message}";
                _log.AddError(ErrorMessage);
                IsRunning = _forwarder.IsRunning;
            }
            finally
            {
                _isStarting = false;
                OnPropertyChanged(nameof(IsEndpointEditable));
            }
        }
        finally
        {
            _toggleGate.Release();
        }
    }

    private void UpdateDirections() => _forwarder.SetDirections(_forwardAToB, _forwardBToA);

    private void ScheduleEndpointSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>把当前端点参数写入配置文件，下次启动时自动载入。</summary>
    public void SaveEndpointSettings()
    {
        try
        {
            _settings.SetEndpoints(EndpointA.ToData(), EndpointB.ToData());
        }
        catch
        {
            // 写盘失败不影响主功能
        }
    }

    // ===== 以下为 MCP 受控入口：写操作须在界面线程执行，且运行时禁止改变链路行为 =====

    /// <summary>启动转发（供 MCP 调用；已在运行时不做任何事）。</summary>
    public Task StartForwardingAsync() => StartForwardingFromMcpAsync();

    /// <summary>停止转发（供 MCP 调用；未运行时不做任何事）。</summary>
    public Task StopForwardingAsync() => StopForwardingFromMcpAsync();

    /// <summary>
    /// MCP 启动入口：UI 线程只做轻量状态切换，端口打开与转发启动放到后台线程。
    /// </summary>
    public async Task StartForwardingFromMcpAsync()
    {
        await _toggleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_forwarder.IsRunning) return;
            await BeginMcpToggleAsync().ConfigureAwait(false);

            var error = string.Empty;
            try
            {
                var (configA, configB) = await ReadEndpointConfigsAsync().ConfigureAwait(false);
                if (configA.Kind == configB.Kind && configA.Kind == EndpointKind.Serial &&
                    configA.SerialPortName == configB.SerialPortName)
                    throw new InvalidOperationException("端点 A 与端点 B 不能占用同一个串口");

                var forwardAToB = _forwardAToB;
                var forwardBToA = _forwardBToA;
                await Task.Run(() => _forwarder.StartAsync(configA, configB, forwardAToB, forwardBToA))
                          .ConfigureAwait(false);
                if (_forwarder.IsRunning) SaveEndpointSettings();
            }
            catch (Exception ex)
            {
                error = $"启动失败：{ex.Message}";
                _log.AddError(error);
            }

            await CompleteMcpToggleAsync(_forwarder.IsRunning, error).ConfigureAwait(false);
        }
        finally
        {
            _toggleGate.Release();
        }
    }

    /// <summary>MCP 停止入口：端口关闭与 pump 等待放到后台，UI 只更新最终状态。</summary>
    public async Task StopForwardingFromMcpAsync()
    {
        await _toggleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_forwarder.IsRunning) return;
            await BeginMcpToggleAsync().ConfigureAwait(false);

            string error = string.Empty;
            try
            {
                await Task.Run(() => _forwarder.StopAsync()).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error = $"停止失败：{ex.Message}";
                _log.AddError(error);
            }

            await CompleteMcpToggleAsync(_forwarder.IsRunning, error).ConfigureAwait(false);
        }
        finally
        {
            _toggleGate.Release();
        }
    }

    private Task BeginMcpToggleAsync() => RunOnUiAsync(() =>
    {
        ErrorMessage = string.Empty;
        _isStarting = true;
        OnPropertyChanged(nameof(IsEndpointEditable));
    });

    private Task CompleteMcpToggleAsync(bool running, string error) => RunOnUiAsync(() =>
    {
        if (!string.IsNullOrEmpty(error)) ErrorMessage = error;
        IsRunning = running;
        _isStarting = false;
        OnPropertyChanged(nameof(IsEndpointEditable));
        RefreshStatus();
    });

    private Task<(EndpointConfig A, EndpointConfig B)> ReadEndpointConfigsAsync()
    {
        var dispatcher = App.UiDispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            return Task.FromResult((EndpointA.BuildConfig(), EndpointB.BuildConfig()));

        var completion = new TaskCompletionSource<(EndpointConfig A, EndpointConfig B)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _ = dispatcher.BeginInvoke(new Action(() =>
        {
            try { completion.TrySetResult((EndpointA.BuildConfig(), EndpointB.BuildConfig())); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }));
        return completion.Task;
    }

    private static Task RunOnUiAsync(Action action)
    {
        var dispatcher = App.UiDispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                action();
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }));
        return completion.Task;
    }

    /// <summary>按快照更新两个端点的通讯参数（供 MCP 调用）。</summary>
    public void ApplyEndpointData(EndpointData endpointA, EndpointData endpointB)
    {
        EndpointA.ApplySettings(endpointA);
        EndpointB.ApplySettings(endpointB);
    }

    /// <summary>设置转发方向（供 MCP 调用）。</summary>
    public void SetForwardDirections(bool aToB, bool bToA)
    {
        ForwardAToB = aToB;
        ForwardBToA = bToA;
    }

    private void RefreshStatus()
    {
        IsRunning = _forwarder.IsRunning;
        Mcp.RefreshStatus();

        SetEndpointStatus(EndpointA, _forwarder.EndpointAStatus, _forwarder.EndpointAConnected, _forwarder.IsRunning);
        SetEndpointStatus(EndpointB, _forwarder.EndpointBStatus, _forwarder.EndpointBConnected, _forwarder.IsRunning);

        BytesAToBText = LogFormatter.FormatBytes(_forwarder.BytesAToB);
        BytesBToAText = LogFormatter.FormatBytes(_forwarder.BytesBToA);
        PacketsText = $"{_forwarder.PacketsAToB + _forwarder.PacketsBToA} 帧";
        ErrorCountText = _forwarder.ErrorCount.ToString();

        ModbusFormatText = _modbusConversion
            ? $"对象 1：{_forwarder.ModbusFormatA} · 对象 2：{_forwarder.ModbusFormatB} · 已转换 {_forwarder.ConvertedFrames} 帧"
            : string.Empty;

        UptimeText = _forwarder.StartedAt is { } start
            ? $"已运行 {DateTime.Now - start:hh\\:mm\\:ss}"
            : "未运行";
    }

    private static void SetEndpointStatus(EndpointViewModel endpoint, string status, bool connected, bool running)
    {
        endpoint.StatusText = !running ? "待机" : status;
        endpoint.StatusLevel = !running ? 0 : connected ? 1 : 2;
    }

    /// <summary>退出时停掉界面定时器并释放监视区资源。</summary>
    public void Dispose()
    {
        _timer.Stop();
        _saveTimer.Stop();
        Monitor.Dispose();
    }
}
