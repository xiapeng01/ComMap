using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using ComMap.Services;
using ComMap.ViewModels;

namespace ComMap;

public partial class App : Application
{
    public static LogService Log { get; } = new();
    public static SettingsService Settings { get; } = new();
    public static EndpointFactory EndpointFactory { get; } = new();
    public static ForwardingService Forwarder { get; } = new(Log, EndpointFactory);
    public static WpfWindowService WindowService { get; } = new(Log, Settings);

    /// <summary>主窗口视图模型，供 MCP 工具读取界面状态并执行受控修改。</summary>
    public static MainViewModel? MainViewModel { get; internal set; }

    /// <summary>界面线程调度器：MCP 的写操作需切回该线程操作绑定属性。</summary>
    public static Dispatcher? UiDispatcher => Current?.Dispatcher;

    /// <summary>当前构建版本号，与构建时自动生成的 FileVersion 一致。</summary>
    public static string VersionText { get; } = ResolveVersionText();

    private static string ResolveVersionText()
    {
        var assembly = typeof(App).Assembly;
        var text = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(text)) text = assembly.GetName().Version?.ToString();
        if (string.IsNullOrWhiteSpace(text)) return "0.0.0.0";

        // 去掉 SourceLink 等附加的 "+commit" 后缀，只保留纯版本号。
        var cut = text.IndexOfAny(['+', '-']);
        return cut > 0 ? text[..cut] : text;
    }

    public static bool IsDarkTheme { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (Settings.McpEnabled) _ = McpServerHost.StartAsync(Settings.McpUrl);
    }

    public static void SetTheme(bool dark)
    {
        IsDarkTheme = dark;
        var dictionaries = Current.Resources.MergedDictionaries;
        for (var i = dictionaries.Count - 1; i >= 0; i--)
        {
            var source = dictionaries[i].Source?.OriginalString;
            if (source is not null && source.Contains("Theme.xaml", StringComparison.OrdinalIgnoreCase))
            {
                dictionaries.RemoveAt(i);
            }
        }

        dictionaries.Insert(0, new ResourceDictionary
        {
            Source = new Uri(dark ? "Resources/DarkTheme.xaml" : "Resources/LightTheme.xaml", UriKind.Relative)
        });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            // 退出前把端点参数落盘，保证下次启动能自动载入。
            foreach (Window window in Current.Windows)
            {
                if (window.DataContext is MainViewModel viewModel) viewModel.SaveEndpointSettings();
            }
        }
        catch
        {
            // 退出时忽略配置保存异常
        }

        // 强制把去抖中的设置立即写盘。
        Settings.Flush();

        // 释放界面资源：停掉监视区的刷新定时器并退订日志事件。
        try
        {
            MainViewModel?.Dispose();
        }
        catch
        {
            // 退出时忽略清理异常
        }

        // OnExit 必须是同步方法：WPF 在这里返回后就关闭调度器并结束进程，
        // 异步续体来不及执行，串口可能来不及 Close，导致 DTR/RTS 不复位。
        // 用 Task.Run 包一层，让整个停止流程在后台线程完成，界面线程只被动等待，避免死锁。
        try
        {
            Task.Run(() => Forwarder.StopAsync()).GetAwaiter().GetResult();
        }
        catch
        {
            // 退出时忽略清理异常
        }

        try
        {
            Task.Run(() => McpServerHost.StopAsync()).GetAwaiter().GetResult();
        }
        catch
        {
            // 退出时忽略清理异常
        }

        base.OnExit(e);
    }
}
