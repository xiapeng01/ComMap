using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using ComMap.Models;
using ComMap.Services;
using ComMap.ViewModels;
using Xunit;

namespace ComMap.Tests;

/// <summary>
/// MCP 工具集的单元测试：读取类工具返回合法 JSON，写入类工具遵守「运行中拒绝改变链路行为」的约定。
/// </summary>
[Collection("McpTools")]
public class ComMapMcpToolsTests : IDisposable
{
    private readonly TempSettings _temp = new();
    private readonly MainViewModel _viewModel;

    public ComMapMcpToolsTests()
    {
        App.Log.Clear();
        _viewModel = new MainViewModel(App.Forwarder, App.Log, new FakeWindowService(), _temp.CreateService());
        App.MainViewModel = _viewModel;
    }

    public void Dispose()
    {
        App.MainViewModel = null;
        _viewModel.Dispose();
        _temp.Dispose();
        GC.SuppressFinalize(this);
    }

    private static LogEntry Frame(byte value = 0x01) => new()
    {
        Direction = LogDirection.AToB,
        Source = "A → B",
        Data = [value]
    };

    [Fact]
    public void GetFrames_返回合法JSON数组()
    {
        App.Log.Add(Frame(0x11));

        var result = ComMapMcpTools.GetFrames();

        using var document = JsonDocument.Parse(result);
        Assert.Equal(JsonValueKind.Array, document.RootElement.ValueKind);
        Assert.Single(document.RootElement.EnumerateArray());
    }

    [Fact]
    public void GetFrames_按方向过滤()
    {
        App.Log.Add(Frame());
        App.Log.Add(new LogEntry { Direction = LogDirection.BToA, Source = "B → A", Data = [0x02] });

        var result = ComMapMcpTools.GetFrames(direction: "2→1");

        using var document = JsonDocument.Parse(result);
        var item = Assert.Single(document.RootElement.EnumerateArray());
        Assert.Equal("2→1", item.GetProperty("direction").GetString());
    }

    [Fact]
    public void GetStatus_包含版本与运行状态()
    {
        var result = ComMapMcpTools.GetStatus();

        using var document = JsonDocument.Parse(result);
        Assert.False(document.RootElement.GetProperty("running").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("version").GetString()));
    }

    [Fact]
    public void GetSettings_返回当前设置()
    {
        var result = ComMapMcpTools.GetSettings();

        using var document = JsonDocument.Parse(result);
        Assert.True(document.RootElement.GetProperty("mcpEnabled").GetBoolean());
        Assert.Equal(SettingsService.DefaultMcpUrl, document.RootElement.GetProperty("mcpUrl").GetString());
    }

    [Fact]
    public void GetMonitor_返回监视区状态()
    {
        var result = ComMapMcpTools.GetMonitor();

        using var document = JsonDocument.Parse(result);
        Assert.Equal("Both", document.RootElement.GetProperty("displayMode").GetString());
        Assert.False(document.RootElement.GetProperty("paused").GetBoolean());
    }

    [Fact]
    public void ParseFrame_按十六进制解析出帧信息()
    {
        var result = ComMapMcpTools.ParseFrame(hex: "01 03 00 00 00 01 84 0A");

        using var document = JsonDocument.Parse(result);
        Assert.True(document.RootElement.GetProperty("recognized").GetBoolean());
        Assert.Equal("RTU", document.RootElement.GetProperty("format").GetString());
        Assert.Equal(3, document.RootElement.GetProperty("functionCode").GetInt32());
    }

    [Fact]
    public void ParseFrame_序号不存在时给出失败提示()
    {
        var result = ComMapMcpTools.ParseFrame(sequence: 999999);

        Assert.StartsWith("失败", result);
    }

    [Fact]
    public void ParseFrame_十六进制非法时给出失败提示()
    {
        var result = ComMapMcpTools.ParseFrame(hex: "ZZ ZZ");

        Assert.StartsWith("失败", result);
    }

    [Fact]
    public void SubmitFrameSummary_写入摘要成功()
    {
        App.Log.Add(Frame());
        var sequence = App.Log.GetFrames(0, 1)[0].Sequence;

        var result = ComMapMcpTools.SubmitFrameSummary(sequence, "这是一条解析摘要");

        Assert.StartsWith("成功", result);
        Assert.Equal("这是一条解析摘要", App.Log.Summaries[sequence]);
    }

    [Fact]
    public void SubmitFrameSummary_非法参数被拒绝()
    {
        App.Log.Add(Frame());

        Assert.StartsWith("失败", ComMapMcpTools.SubmitFrameSummary(0, "摘要"));
        Assert.StartsWith("失败", ComMapMcpTools.SubmitFrameSummary(1, "   "));
        Assert.StartsWith("失败", ComMapMcpTools.SubmitFrameSummary(999999, "摘要"));
    }

    [Fact]
    public async Task ClearLogs_未显式确认时拒绝执行()
    {
        var result = await ComMapMcpTools.ClearLogs(confirm: false);

        Assert.StartsWith("失败", result);
        Assert.Contains("confirm=true", result);
    }

    [Fact]
    public void 转发未运行时_可以修改端点参数()
    {
        var result = ComMapMcpTools.SetEndpoints("{\"a\":{\"kind\":\"TcpClient\",\"host\":\"10.1.2.3\",\"port\":\"6001\"}}");

        Assert.StartsWith("成功", result);
        Assert.Equal(EndpointKind.TcpClient, _viewModel.EndpointA.Kind);
        Assert.Equal("10.1.2.3", _viewModel.EndpointA.Host);
        Assert.Equal("6001", _viewModel.EndpointA.Port);
    }

    [Fact]
    public void 转发未运行时_可以修改方向与格式转换()
    {
        Assert.StartsWith("成功", ComMapMcpTools.SetDirections(false, true));
        Assert.False(_viewModel.ForwardAToB);
        Assert.True(_viewModel.ForwardBToA);

        Assert.StartsWith("成功", ComMapMcpTools.SetModbusConversion(true));
        Assert.True(_viewModel.ModbusConversionEnabled);
    }

    [Fact]
    public async Task 转发运行中_改变链路行为的写操作被拒绝()
    {
        var portA = TestSupport.FreePort();
        var portB = TestSupport.FreePort();
        var peer = new TcpListener(IPAddress.Loopback, portB);
        peer.Start();
        var accepted = peer.AcceptTcpClientAsync();

        await App.Forwarder.StartAsync(
            new EndpointConfig { Kind = EndpointKind.TcpServer, LocalAddress = "127.0.0.1", LocalPort = portA },
            new EndpointConfig { Kind = EndpointKind.TcpClient, Host = "127.0.0.1", Port = portB },
            true, true);

        try
        {
            Assert.True(App.Forwarder.IsRunning);

            var endpoints = ComMapMcpTools.SetEndpoints("{\"a\":{\"kind\":\"Serial\",\"serialPortName\":\"COM9\"}}");
            Assert.StartsWith("失败", endpoints);
            Assert.Contains("转发正在运行", endpoints);

            var directions = ComMapMcpTools.SetDirections(false, false);
            Assert.StartsWith("失败", directions);
            Assert.Contains("转发正在运行", directions);

            var conversion = ComMapMcpTools.SetModbusConversion(true);
            Assert.StartsWith("失败", conversion);
            Assert.Contains("转发正在运行", conversion);

            var stop = await ComMapMcpTools.StopForwarding(confirm: false);
            Assert.StartsWith("失败", stop);
            Assert.Contains("confirm=true", stop);
            Assert.True(App.Forwarder.IsRunning);
        }
        finally
        {
            await App.Forwarder.StopAsync();
            peer.Stop();
            var acceptedClient = await accepted;
            acceptedClient.Dispose();
        }
    }
}
