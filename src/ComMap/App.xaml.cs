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

    /// <summary>是否以「升级助手」模式启动：助手不弹主窗口，只完成覆盖与重启。</summary>
    private bool _helperMode;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 升级助手模式必须放在最前面：助手是 ComMap.exe 的一个副本，
        // 若先创建主窗口或启动 MCP 服务，助手进程会闪出一个空窗口并抢占端口。
        if (UpdateHelper.IsHelperMode(e.Args))
        {
            _helperMode = true;
            if (!UpdateHelper.TryGetArgs(e.Args, out var staging, out var target,
                    out var mainPid, out var noLaunch, out var elevated))
            {
                UpdateLogger.Error("升级助手：参数无效", nameof(App));
                Shutdown(2);
                return;
            }

            // 同步执行：助手本身没有界面，不需要消息泵；
            // 同步执行可以保证「覆盖完成 → 拉起新版本 → 退出」严格按序发生。
            Shutdown(UpdateHelper.Run(staging, target, mainPid, noLaunch, elevated));
            return;
        }

        // 正常启动：主窗口由代码创建（不用 StartupUri），
        // 这样助手模式的分流才能彻底避免主窗口被创建。
        var window = new Views.MainWindow();
        MainWindow = window;
        window.Show();

        // 界面就绪后再延迟检查新版本：避免和启动期的端口/MCP 初始化抢资源。
        _ = MainViewModel?.StartAutoUpdateCheckAsync();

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
        // 助手进程没有主窗口、没有转发服务、也没有 MCP 服务，
        // 在这里做保存与停止都是无意义的操作，直接跳过。
        if (_helperMode)
        {
            base.OnExit(e);
            return;
        }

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
