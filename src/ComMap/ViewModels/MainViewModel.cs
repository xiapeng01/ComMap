using System.Windows;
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
    private readonly UpdateSettings _updateSettings;
    private UpdateInfo? _pendingUpdate;
    private bool _isCheckingUpdate;
    private string _updateStatusText = string.Empty;

    public MainViewModel(ForwardingService forwarder, LogService log, IWindowService windows, SettingsService settings)
    {
        _forwarder = forwarder;
        _log = log;
        _windows = windows;
        _settings = settings;
        _updateSettings = UpdateSettings.Load();
        EndpointA = new EndpointViewModel("A");
        EndpointB = new EndpointViewModel("B");
        // 与独立监视器窗口共用同一份监视状态，两个视图的显示设置与暂停开关保持同步。
        Monitor = new MonitorViewModel(log, windows, settings, windows.MonitorState);
        Mcp = new McpSettingsViewModel(settings);
        Update = new UpdateSettingsViewModel(_updateSettings);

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
        CheckUpdateCommand = new AsyncRelayCommand(() => CheckForUpdatesAsync(interactive: true));
        ShowUpdateCommand = new RelayCommand(OpenPendingUpdateWindow);

        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _timer.Tick += (_, _) => RefreshStatus();
        _timer.Start();

        RefreshStatus();
    }

    /// <summary>
    /// 启动后延迟检查一次新版本。
    /// 由 App 在主窗口显示后调用，不放在构造函数里：单元测试会直接 new 本类，
    /// 构造函数里发起网络请求会让测试变得不稳定。
    /// </summary>
    public async Task StartAutoUpdateCheckAsync()
    {
        // 用户关闭了自动检查：完全不发起请求，手动点击仍可检查。
        if (!_updateSettings.AutoCheck) return;
        await Task.Delay(TimeSpan.FromSeconds(8));
        await CheckForUpdatesAsync(interactive: false);
    }

    public EndpointViewModel EndpointA { get; }
    public EndpointViewModel EndpointB { get; }
    public MonitorViewModel Monitor { get; }
    public McpSettingsViewModel Mcp { get; }

    /// <summary>自动更新设置面板的数据源。</summary>
    public UpdateSettingsViewModel Update { get; }

    public ICommand StartStopCommand { get; }
    public ICommand OpenMonitorCommand { get; }
    public ICommand ToggleThemeCommand { get; }

    /// <summary>手动检查新版本。</summary>
    public ICommand CheckUpdateCommand { get; }

    /// <summary>打开已发现的更新提示窗口。</summary>
    public ICommand ShowUpdateCommand { get; }

    /// <summary>是否有已发现但尚未处理的新版本。</summary>
    public bool HasPendingUpdate => _pendingUpdate is not null;

    /// <summary>状态栏上的更新提示文本，为空表示不显示。</summary>
    public string UpdateStatusText
    {
        get => _updateStatusText;
        private set
        {
            if (SetProperty(ref _updateStatusText, value)) OnPropertyChanged(nameof(HasUpdateStatus));
        }
    }

    /// <summary>更新提示文本是否非空。</summary>
    public bool HasUpdateStatus => !string.IsNullOrEmpty(_updateStatusText);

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

    // ===== 自动升级 =====

    /// <summary>
    /// 检查是否有新版本。
    /// interactive 为 true 表示用户手动触发：无论结果如何都在状态栏给出提示。
    /// 自动检查（interactive=false）只在有更新或出错时提示，避免打扰。
    /// </summary>
    public async Task CheckForUpdatesAsync(bool interactive)
    {
        // 上一次检查还没结束就跳过：GitHub 未认证 API 配额有限，重复触发没有意义。
        if (_isCheckingUpdate) return;

        // 自动检查按 24 小时间隔节流，避免每次启动都访问外网；
        // 用户手动点击时不受节流限制，随时可以查。
        if (!interactive && DateTime.Now - _updateSettings.LastCheckTime < UpdateSettings.CheckInterval)
        {
            return;
        }

        _isCheckingUpdate = true;
        try
        {
            var (state, info) = await UpdateService.CheckAsync(
                _updateSettings.PreferSelfContained, CancellationToken.None);

            // 记录本次检查时间：自动检查按 24 小时间隔节流，避免每次启动都访问外网。
            _updateSettings.LastCheckTime = DateTime.Now;
            _updateSettings.Save();

            switch (state)
            {
                case UpdateCheckState.UpdateAvailable when info is not null:
                    // 用户明确跳过该版本时不再打扰。
                    if (_updateSettings.SkippedVersion == info.Version.ToString())
                    {
                        UpdateStatusText = interactive ? "已是最新版本" : string.Empty;
                        break;
                    }
                    _pendingUpdate = info;
                    OnPropertyChanged(nameof(HasPendingUpdate));
                    UpdateStatusText = $"发现新版本 v{info.Version}，点击升级";
                    if (interactive || _updateSettings.AutoPrompt) ShowUpdateWindow(info);
                    break;

                case UpdateCheckState.UpToDate:
                    _pendingUpdate = null;
                    OnPropertyChanged(nameof(HasPendingUpdate));
                    UpdateStatusText = interactive ? "已是最新版本" : string.Empty;
                    break;

                case UpdateCheckState.Offline:
                    UpdateStatusText = interactive ? "无法连接 GitHub，暂时无法检查更新" : string.Empty;
                    break;

                default:
                    UpdateStatusText = interactive ? "检查更新失败，请稍后再试" : string.Empty;
                    break;
            }
        }
        catch (Exception ex)
        {
            UpdateLogger.Exception("检查新版本失败", ex, nameof(CheckForUpdatesAsync));
            UpdateStatusText = interactive ? "检查更新失败，请稍后再试" : string.Empty;
        }
        finally
        {
            _isCheckingUpdate = false;
        }
    }

    /// <summary>打开更新提示窗口（需要在界面线程调用）。</summary>
    private void ShowUpdateWindow(UpdateInfo info)
    {
        var dispatcher = App.UiDispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => ShowUpdateWindow(info)));
            return;
        }

        var window = new Views.UpdateWindow(info, PrepareForUpgradeAndExitAsync, SkipVersion);
        window.Owner = Application.Current?.MainWindow;
        window.ShowDialog();
    }

    /// <summary>记录用户跳过的版本：之后不再自动提示，但仍可手动检查。</summary>
    private void SkipVersion(string version)
    {
        _updateSettings.SkippedVersion = version;
        _updateSettings.Save();
        _pendingUpdate = null;
        OnPropertyChanged(nameof(HasPendingUpdate));
        UpdateStatusText = string.Empty;
    }

    /// <summary>打开已发现的更新（状态栏提示被点击时调用）。</summary>
    private void OpenPendingUpdateWindow()
    {
        var info = _pendingUpdate;
        if (info is null) return;
        ShowUpdateWindow(info);
    }

    /// <summary>
    /// 升级前的收尾：停掉转发、保存设置、关闭主窗口。
    /// 升级助手会等待本进程退出后再覆盖程序目录，因此这里必须真正让进程退出。
    /// </summary>
    public async Task PrepareForUpgradeAndExitAsync()
    {
        try
        {
            if (_forwarder.IsRunning)
            {
                await Task.Run(() => _forwarder.StopAsync());
            }
        }
        catch (Exception ex)
        {
            // 停止失败也要继续退出：否则文件被占用，升级永远覆盖不了
            _log.AddError($"升级前停止转发失败：{ex.Message}");
        }

        IsRunning = _forwarder.IsRunning;
        SaveEndpointSettings();
        _settings.Flush();

        // 关闭主窗口即触发 App.OnExit（停止 MCP、写盘），随后进程退出。
        Application.Current?.Shutdown();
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
