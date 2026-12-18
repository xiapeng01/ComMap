using ComMap.Services;
using ComMap.ViewModels;
using Xunit;

namespace ComMap.Tests;

/// <summary>
/// MCP 服务启停的单元测试：生命周期正确、快速开关后不会留下后台服务。
/// </summary>
public class McpServerHostTests
{
    [Fact]
    public async Task 启动后停止_服务状态与端口都被释放()
    {
        var port = TestSupport.FreePort();
        var url = $"http://127.0.0.1:{port}";
        try
        {
            await McpServerHost.StartAsync(url);

            Assert.Null(McpServerHost.ErrorMessage);
            Assert.True(McpServerHost.IsRunning);
            Assert.True(await TestSupport.WaitUntilAsync(() => TestSupport.IsPortListening(port), TimeSpan.FromSeconds(5)));

            await McpServerHost.StopAsync();

            Assert.False(McpServerHost.IsRunning);
            Assert.True(await TestSupport.WaitUntilAsync(() => !TestSupport.IsPortListening(port), TimeSpan.FromSeconds(5)));
        }
        finally
        {
            await McpServerHost.StopAsync();
        }
    }

    [Fact]
    public async Task 快速开关后_服务应保持停止状态()
    {
        // 回归用例：修复前「开 → 关」会交错执行，
        // 关闭分支看不到尚未登记的服务实例，界面显示已禁用但服务仍在监听。
        var port = TestSupport.FreePort();
        using var temp = new TempSettings();
        var settings = temp.CreateService();
        settings.SetMcpEnabled(false);
        settings.SetMcpUrl($"http://127.0.0.1:{port}");
        var viewModel = new McpSettingsViewModel(settings);

        try
        {
            viewModel.Enabled = true;
            viewModel.Enabled = false;
            await viewModel.WaitForIdleAsync();

            // 启动确实发生过（否则下面的断言没有意义）
            Assert.Null(McpServerHost.ErrorMessage);
            // 最终状态必须是已停止
            Assert.False(viewModel.Enabled);
            Assert.False(McpServerHost.IsRunning);
            Assert.True(await TestSupport.WaitUntilAsync(() => !TestSupport.IsPortListening(port), TimeSpan.FromSeconds(5)));
        }
        finally
        {
            await McpServerHost.StopAsync();
        }
    }

    [Fact]
    public async Task 连续启停_每次都回到停止状态()
    {
        var port = TestSupport.FreePort();
        var url = $"http://127.0.0.1:{port}";
        try
        {
            for (var i = 0; i < 2; i++)
            {
                await McpServerHost.StartAsync(url);
                Assert.True(McpServerHost.IsRunning);

                await McpServerHost.StopAsync();
                Assert.False(McpServerHost.IsRunning);
            }
        }
        finally
        {
            await McpServerHost.StopAsync();
        }
    }

    [Fact]
    public async Task 非法地址_回退到默认地址且不会启动服务()
    {
        using var temp = new TempSettings();
        var settings = temp.CreateService();
        var viewModel = new McpSettingsViewModel(settings);

        viewModel.Url = "这不是合法地址";
        // 关闭开关会触发一次应用：地址非法时应回退默认值，且只执行停止。
        viewModel.Enabled = false;
        await viewModel.WaitForIdleAsync();

        Assert.Equal(SettingsService.DefaultMcpUrl, viewModel.Url);
        Assert.Equal(SettingsService.DefaultMcpUrl, settings.McpUrl);
        Assert.False(McpServerHost.IsRunning);
    }
}
