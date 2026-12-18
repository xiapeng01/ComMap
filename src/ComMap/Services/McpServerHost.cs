using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace ComMap.Services;

/// <summary>
/// 在本地回环地址上托管 MCP Server，使第三方模型可读取帧、查询状态并回写解析摘要。
/// 支持运行时按配置启动 / 停止 / 换端口重启。
/// </summary>
public static class McpServerHost
{
    private static WebApplication? _app;
    private static readonly object _sync = new();

    /// <summary>
    /// 启停串行化闸门。启动过程包含「构建 WebApplication」这一耗时步骤，
    /// 若与停止交错，停止分支可能看不到尚未登记的实例，导致服务在关闭后仍在运行。
    /// </summary>
    private static readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    public static bool IsRunning { get { lock (_sync) return _app is not null; } }

    public static string? CurrentUrl { get; private set; }
    public static string? ErrorMessage { get; private set; }

    /// <summary>
    /// 按配置重启服务。构建过程放到后台线程，避免在 UI 线程上组装 WebApplication 造成卡顿。
    /// 整个启停流程由 <see cref="_lifecycleGate"/> 串行化，调用方无需担心启停交错。
    /// </summary>
    public static async Task StartAsync(string url)
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            ErrorMessage = null;

            WebApplication? app = null;
            try
            {
                app = await Task.Run(() =>
                {
                    var builder = WebApplication.CreateBuilder();
                    builder.WebHost.UseUrls(url);
                    builder.Services.AddMcpServer()
                        .WithHttpTransport(options => options.Stateless = true)
                        .WithTools<ComMapMcpTools>();

                    var built = builder.Build();
                    built.MapMcp("/mcp");
                    return built;
                }).ConfigureAwait(false);

                // 先真正启动（端口开始监听）再登记实例：
                // 否则「刚启动就被停止」时服务可能尚未监听，停止后端口又被拉起。
                // 这里只用 StartAsync：StartAsync 返回后宿主会一直运行到 StopAsync，
                // 再调用 RunAsync 会二次启动宿主并把应用释放掉。
                await app.StartAsync().ConfigureAwait(false);

                lock (_sync) _app = app;
                CurrentUrl = url;
                App.Log.AddSystem($"MCP 服务已启动：{url}/mcp");
            }
            catch (Exception ex)
            {
                ErrorMessage = ex.Message;
                lock (_sync) _app = null;
                if (app is not null)
                {
                    try { await app.DisposeAsync().ConfigureAwait(false); } catch { /* 忽略清理异常 */ }
                }
                App.Log.AddSystem($"MCP 服务启动失败：{ex.Message}");
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public static async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>停止当前实例；调用方需自行保证启停互斥。</summary>
    private static async Task StopCoreAsync()
    {
        WebApplication? app;
        lock (_sync)
        {
            app = _app;
            _app = null;
        }
        if (app is null) return;
        try
        {
            // ConfigureAwait(false)：避免续体回到 UI 同步上下文，
            // 否则调用方在 UI 线程同步等待时会互相等待造成死锁。
            await app.StopAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
            App.Log.AddSystem("MCP 服务已停止");
        }
        catch
        {
            // 退出时忽略清理异常
        }
    }
}
