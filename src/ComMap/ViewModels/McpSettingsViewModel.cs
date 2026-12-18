using System.Windows.Input;
using ComMap.Services;

namespace ComMap.ViewModels;

/// <summary>MCP 服务的左侧配置面板：开关、地址、应用与状态。</summary>
public sealed class McpSettingsViewModel : ObservableObject
{
    private readonly SettingsService _settings;

    /// <summary>串行化服务的启停，避免多个 ApplyAsync 交错执行。</summary>
    private readonly SemaphoreSlim _applyGate = new(1, 1);

    /// <summary>排队中与进行中的启停操作数量，供测试等待其全部结束。</summary>
    private int _pendingApplies;

    private bool _enabled;
    private string _url;
    private string _statusText = string.Empty;

    public McpSettingsViewModel(SettingsService settings)
    {
        _settings = settings;
        _enabled = settings.McpEnabled;
        _url = settings.McpUrl;
        ApplyCommand = new AsyncRelayCommand(ApplyAsync);
        RefreshStatus();
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (!SetProperty(ref _enabled, value)) return;
            _settings.SetMcpEnabled(value);
            // 后台执行，异常由 ContinueWith 兜住，避免变成未观察到的任务异常。
            _ = ApplyAsync().ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    public string Url
    {
        get => _url;
        set => SetProperty(ref _url, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string EndpointText => $"{_url.TrimEnd('/')}/mcp";

    public ICommand ApplyCommand { get; }

    public void RefreshStatus()
    {
        var running = McpServerHost.IsRunning;
        var text = Enabled
            ? running ? "服务运行中" : "服务未运行 · 点击应用启动"
            : "已禁用";
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() =>
            {
                StatusText = text;
                OnPropertyChanged(nameof(EndpointText));
            }));
            return;
        }
        StatusText = text;
        OnPropertyChanged(nameof(EndpointText));
    }

    /// <summary>等待所有已排队与进行中的启停操作结束（供测试使用）。</summary>
    internal async Task WaitForIdleAsync()
    {
        while (Volatile.Read(ref _pendingApplies) > 0)
        {
            await Task.Delay(20).ConfigureAwait(false);
        }
    }

    private async Task ApplyAsync()
    {
        Interlocked.Increment(ref _pendingApplies);
        await _applyGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // 串行化之后重新读取最新状态：前一次排队中的请求不能用过期值覆盖用户最新的选择。
            var enabled = Enabled;
            var rawUrl = Url ?? string.Empty;
            var url = rawUrl.TrimEnd('/');
            var valid = Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
            if (!valid)
            {
                url = SettingsService.DefaultMcpUrl;
                _settings.SetMcpUrl(url);
                // 仅当输入框仍是那个非法地址时才回填默认值，避免覆盖用户刚输入的新地址。
                await RunOnUiAsync(() =>
                {
                    if (string.Equals(Url, rawUrl, StringComparison.Ordinal)) Url = url;
                }).ConfigureAwait(false);
            }
            else
            {
                _settings.SetMcpUrl(url);
            }

            // 服务启停全部异步执行，不在 UI 线程上同步等待。
            if (enabled)
                await McpServerHost.StartAsync(url).ConfigureAwait(false);
            else
                await McpServerHost.StopAsync().ConfigureAwait(false);

            RefreshStatus();
        }
        finally
        {
            _applyGate.Release();
            Interlocked.Decrement(ref _pendingApplies);
        }
    }

    /// <summary>把界面状态的修改切回界面线程执行。</summary>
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
}
