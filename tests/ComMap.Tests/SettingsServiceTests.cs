using System.IO;
using ComMap.Models;
using ComMap.Services;
using Xunit;

namespace ComMap.Tests;

/// <summary>
/// 配置持久化的单元测试：默认值、落盘与回读、损坏配置的兜底。
/// 全部使用临时目录，不会碰用户真实配置。
/// </summary>
public class SettingsServiceTests
{
    [Fact]
    public void 新建配置_使用默认值()
    {
        using var temp = new TempSettings();

        var settings = temp.CreateService();

        Assert.True(settings.McpEnabled);
        Assert.Equal(SettingsService.DefaultMcpUrl, settings.McpUrl);
        Assert.Equal("#4F6BED", settings.Color1);
        Assert.Equal("#16A34A", settings.Color2);
        Assert.Equal(TextEncodingKind.Utf8, settings.TextEncoding);
        Assert.False(settings.ModbusConversion);
    }

    [Fact]
    public void 默认路径_位于应用数据目录下的settings_json()
    {
        var path = SettingsService.DefaultSettingsPath();

        Assert.EndsWith("settings.json", path);
        Assert.Contains("ComMap", path);
    }

    [Fact]
    public void 修改后落盘_重新加载能读回()
    {
        using var temp = new TempSettings();
        var settings = temp.CreateService();

        settings.SetMcpUrl("http://127.0.0.1:3999");
        settings.SetMcpEnabled(false);
        settings.SetColor1("#123456");
        settings.SetColor2("#654321");
        settings.SetTextEncoding(TextEncodingKind.Gbk);
        settings.SetModbusConversion(true);
        settings.Flush();

        var reloaded = temp.CreateService();
        Assert.Equal("http://127.0.0.1:3999", reloaded.McpUrl);
        Assert.False(reloaded.McpEnabled);
        Assert.Equal("#123456", reloaded.Color1);
        Assert.Equal("#654321", reloaded.Color2);
        Assert.Equal(TextEncodingKind.Gbk, reloaded.TextEncoding);
        Assert.True(reloaded.ModbusConversion);
    }

    [Fact]
    public void 端点参数可持久化()
    {
        using var temp = new TempSettings();
        var settings = temp.CreateService();

        settings.SetEndpoints(
            new EndpointData { Kind = EndpointKind.TcpClient, Host = "10.0.0.1", Port = "6000" },
            new EndpointData { Kind = EndpointKind.Serial, SerialPortName = "COM12", BaudRate = "4800" });
        settings.Flush();

        var reloaded = temp.CreateService();
        Assert.Equal(EndpointKind.TcpClient, reloaded.EndpointA.Kind);
        Assert.Equal("10.0.0.1", reloaded.EndpointA.Host);
        Assert.Equal("6000", reloaded.EndpointA.Port);
        Assert.Equal(EndpointKind.Serial, reloaded.EndpointB.Kind);
        Assert.Equal("COM12", reloaded.EndpointB.SerialPortName);
        Assert.Equal("4800", reloaded.EndpointB.BaudRate);
    }

    [Fact]
    public void 地址为空或空白_回退默认地址()
    {
        using var temp = new TempSettings();
        var settings = temp.CreateService();

        settings.SetMcpUrl("   ");

        Assert.Equal(SettingsService.DefaultMcpUrl, settings.McpUrl);
    }

    [Fact]
    public void 地址两端空白_被裁剪后保存()
    {
        using var temp = new TempSettings();
        var settings = temp.CreateService();

        settings.SetMcpUrl("  http://127.0.0.1:4001  ");

        Assert.Equal("http://127.0.0.1:4001", settings.McpUrl);
    }

    [Fact]
    public void 配置文件损坏_回退默认值且不抛异常()
    {
        using var temp = new TempSettings();
        File.WriteAllText(temp.FilePath, "{ 这不是合法 JSON");

        var settings = temp.CreateService();

        Assert.Equal(SettingsService.DefaultMcpUrl, settings.McpUrl);
        Assert.Equal("#4F6BED", settings.Color1);
    }

    [Fact]
    public void 非法颜色值_被忽略并保留默认色()
    {
        using var temp = new TempSettings();
        File.WriteAllText(temp.FilePath, "{\"Color1\":\"不是颜色\",\"Color2\":\"#00FF00\"}");

        var settings = temp.CreateService();

        Assert.Equal("#4F6BED", settings.Color1);
        Assert.Equal("#00FF00", settings.Color2);
    }

    [Fact]
    public void 未知编码名_回退UTF8()
    {
        using var temp = new TempSettings();
        File.WriteAllText(temp.FilePath, "{\"TextEncoding\":\"不存在的编码\"}");

        var settings = temp.CreateService();

        Assert.Equal(TextEncodingKind.Utf8, settings.TextEncoding);
    }

    [Fact]
    public async Task 等待落盘的接口_在文件写完之后才完成()
    {
        using var temp = new TempSettings();
        var settings = temp.CreateService();

        await settings.SetTextEncodingAsync(TextEncodingKind.Big5);

        Assert.Contains("Big5", File.ReadAllText(temp.FilePath));
    }

    [Fact]
    public void 连续修改_去抖后只落盘一次最终结果()
    {
        using var temp = new TempSettings();
        var settings = temp.CreateService();

        for (var i = 0; i < 20; i++) settings.SetMcpUrl($"http://127.0.0.1:{5000 + i}");
        settings.Flush();

        var reloaded = temp.CreateService();
        Assert.Equal("http://127.0.0.1:5019", reloaded.McpUrl);
    }
}
