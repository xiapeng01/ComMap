using ComMap.Models;
using ComMap.ViewModels;
using Xunit;

namespace ComMap.Tests;

/// <summary>端点通讯参数校验与持久化快照的单元测试。</summary>
public class EndpointViewModelTests
{
    private static EndpointViewModel Create() => new("A");

    [Fact]
    public void 串口参数合法时生成配置()
    {
        var vm = Create();
        vm.Kind = EndpointKind.Serial;
        vm.SerialPortName = "COM7";
        vm.BaudRate = "9600";
        vm.DataBits = "8";
        vm.Parity = "None";
        vm.StopBits = "One";

        var config = vm.BuildConfig();

        Assert.Equal(EndpointKind.Serial, config.Kind);
        Assert.Equal("COM7", config.SerialPortName);
        Assert.Equal(9600, config.BaudRate);
        Assert.Equal(8, config.DataBits);
    }

    [Fact]
    public void 串口号为空时抛异常()
    {
        var vm = Create();
        vm.Kind = EndpointKind.Serial;
        vm.SerialPortName = "   ";

        var ex = Assert.Throws<InvalidOperationException>(() => vm.BuildConfig());
        Assert.Contains("串口号", ex.Message);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    public void 波特率非法时抛异常(string baudRate)
    {
        var vm = Create();
        vm.Kind = EndpointKind.Serial;
        vm.BaudRate = baudRate;

        Assert.Throws<InvalidOperationException>(() => vm.BuildConfig());
    }

    [Theory]
    [InlineData("4")]
    [InlineData("9")]
    public void 数据位超出5到8时抛异常(string dataBits)
    {
        var vm = Create();
        vm.Kind = EndpointKind.Serial;
        vm.DataBits = dataBits;

        Assert.Throws<InvalidOperationException>(() => vm.BuildConfig());
    }

    [Fact]
    public void 校验位非法时抛异常()
    {
        var vm = Create();
        vm.Kind = EndpointKind.Serial;
        vm.Parity = "不存在的校验位";

        Assert.Throws<InvalidOperationException>(() => vm.BuildConfig());
    }

    [Fact]
    public void TCP客户端端口越界时抛异常()
    {
        var vm = Create();
        vm.Kind = EndpointKind.TcpClient;
        vm.Host = "127.0.0.1";
        vm.Port = "70000";

        var ex = Assert.Throws<InvalidOperationException>(() => vm.BuildConfig());
        Assert.Contains("端口", ex.Message);
    }

    [Fact]
    public void TCP客户端端口为0时抛异常()
    {
        var vm = Create();
        vm.Kind = EndpointKind.TcpClient;
        vm.Port = "0";

        Assert.Throws<InvalidOperationException>(() => vm.BuildConfig());
    }

    [Fact]
    public void TCP客户端主机为空时抛异常()
    {
        var vm = Create();
        vm.Kind = EndpointKind.TcpClient;
        vm.Host = " ";

        Assert.Throws<InvalidOperationException>(() => vm.BuildConfig());
    }

    [Fact]
    public void TCP服务端监听地址非法时抛异常()
    {
        var vm = Create();
        vm.Kind = EndpointKind.TcpServer;
        vm.LocalAddress = "不是IP";

        var ex = Assert.Throws<InvalidOperationException>(() => vm.BuildConfig());
        Assert.Contains("监听地址", ex.Message);
    }

    [Fact]
    public void UDP端点参数合法时生成配置()
    {
        var vm = Create();
        vm.Kind = EndpointKind.Udp;
        vm.LocalAddress = "0.0.0.0";
        vm.LocalPort = "15040";
        vm.RemoteHost = "192.168.7.31";
        vm.RemotePort = "5020";

        var config = vm.BuildConfig();

        Assert.Equal(EndpointKind.Udp, config.Kind);
        Assert.Equal(15040, config.LocalPort);
        Assert.Equal("192.168.7.31", config.RemoteHost);
        Assert.Equal(5020, config.RemotePort);
    }

    [Fact]
    public void ApplySettings_空值保留当前设置()
    {
        var vm = Create();
        vm.Kind = EndpointKind.TcpClient;
        vm.Host = "10.0.0.5";
        vm.Port = "6000";

        vm.ApplySettings(new EndpointData
        {
            Kind = EndpointKind.TcpClient,
            Host = "",
            Port = null!,
            SerialPortName = "   "
        });

        Assert.Equal("10.0.0.5", vm.Host);
        Assert.Equal("6000", vm.Port);
    }

    [Fact]
    public void ApplySettings_合法值覆盖当前设置()
    {
        var vm = Create();

        vm.ApplySettings(new EndpointData { Kind = EndpointKind.TcpServer, LocalPort = "15040" });

        Assert.Equal(EndpointKind.TcpServer, vm.Kind);
        Assert.Equal("15040", vm.LocalPort);
    }

    [Fact]
    public void ToData_与ApplySettings往返后参数一致()
    {
        var vm = Create();
        vm.Kind = EndpointKind.Udp;
        vm.LocalPort = "15040";
        vm.RemoteHost = "192.168.7.31";
        vm.RemotePort = "5020";

        var restored = Create();
        restored.ApplySettings(vm.ToData());

        Assert.Equal(vm.Kind, restored.Kind);
        Assert.Equal(vm.LocalPort, restored.LocalPort);
        Assert.Equal(vm.RemoteHost, restored.RemoteHost);
        Assert.Equal(vm.RemotePort, restored.RemotePort);
    }

    [Theory]
    [InlineData(EndpointKind.Serial, "COM9 · 115200 baud")]
    [InlineData(EndpointKind.TcpClient, "127.0.0.1:5000")]
    [InlineData(EndpointKind.TcpServer, "监听 127.0.0.1:5000")]
    [InlineData(EndpointKind.Udp, "5000 → 127.0.0.1:5001")]
    public void DisplayName_按端点类型输出可读描述(EndpointKind kind, string expected)
    {
        var vm = Create();
        vm.Kind = kind;
        vm.SerialPortName = "COM9";
        vm.BaudRate = "115200";
        vm.Host = "127.0.0.1";
        vm.Port = "5000";
        vm.LocalAddress = "127.0.0.1";
        vm.LocalPort = "5000";
        vm.RemoteHost = "127.0.0.1";
        vm.RemotePort = "5001";

        Assert.Equal(expected, vm.DisplayName);
    }

    [Fact]
    public void 修改参数会触发ConfigurationChanged事件()
    {
        var vm = Create();
        var raised = 0;
        vm.ConfigurationChanged += (_, _) => raised++;

        vm.Port = "6001";

        Assert.True(raised > 0);
    }
}
