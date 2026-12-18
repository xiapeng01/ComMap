using System.Text;
using ComMap.Models;
using ComMap.ViewModels;
using Xunit;

namespace ComMap.Tests;

/// <summary>监控区文本与十六进制格式化的单元测试。</summary>
public class LogFormatterTests
{
    [Fact]
    public void ToHex_输出大写十六进制并以空格分隔()
    {
        Assert.Equal("01 AB FF", LogFormatter.ToHex([0x01, 0xAB, 0xFF]));
    }

    [Fact]
    public void ToHex_空数组返回空串()
    {
        Assert.Equal(string.Empty, LogFormatter.ToHex([]));
    }

    [Fact]
    public void ToHex_超过上限时截断并标注剩余字节数()
    {
        var data = new byte[300];

        var text = LogFormatter.ToHex(data);

        Assert.Contains("… (+44 字节)", text);
        // 截断后只保留 256 字节
        var hexPart = text[..text.IndexOf(" …", StringComparison.Ordinal)];
        Assert.Equal(256, hexPart.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public void ToText_按UTF8解码中文()
    {
        var data = Encoding.UTF8.GetBytes("你好，世界");

        Assert.Equal("你好，世界", LogFormatter.ToText(data, TextEncodingKind.Utf8));
    }

    [Fact]
    public void ToText_按GBK解码中文()
    {
        var gbk = Encoding.GetEncoding(936);
        var data = gbk.GetBytes("你好");

        Assert.Equal("你好", LogFormatter.ToText(data, TextEncodingKind.Gbk));
    }

    [Fact]
    public void ToText_换行与制表符转成可见转义符()
    {
        var data = Encoding.UTF8.GetBytes("a\nb\rc\td");

        Assert.Equal("a\\nb\\rc\\td", LogFormatter.ToText(data, TextEncodingKind.Utf8));
    }

    [Fact]
    public void ToText_控制字符显示为点号()
    {
        var data = new byte[] { 0x61, 0x00, 0x62 };

        Assert.Equal("a.b", LogFormatter.ToText(data, TextEncodingKind.Utf8));
    }

    [Fact]
    public void ToText_空数组返回空串()
    {
        Assert.Equal(string.Empty, LogFormatter.ToText([], TextEncodingKind.Utf8));
    }

    [Fact]
    public void ToText_默认使用UTF8()
    {
        var data = Encoding.UTF8.GetBytes("abc");

        Assert.Equal("abc", LogFormatter.ToText(data));
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(512, "512 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1024, "1.0 KB")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(1024 * 1024, "1.00 MB")]
    [InlineData(1024 * 1024 * 3, "3.00 MB")]
    public void FormatBytes_按量级输出可读文本(long bytes, string expected)
    {
        Assert.Equal(expected, LogFormatter.FormatBytes(bytes));
    }

    [Fact]
    public void Format_文本模式只输出文本()
    {
        var data = Encoding.UTF8.GetBytes("ab");

        Assert.Equal("ab", LogFormatter.Format(data, DisplayMode.Text, TextEncodingKind.Utf8));
    }

    [Fact]
    public void Format_十六进制模式只输出十六进制()
    {
        var data = new byte[] { 0x0A, 0x0B };

        Assert.Equal("0A 0B", LogFormatter.Format(data, DisplayMode.Hex, TextEncodingKind.Utf8));
    }

    [Fact]
    public void Format_同时模式输出文本与十六进制()
    {
        var data = new byte[] { 0x61, 0x62 };

        Assert.Equal("ab   [61 62]", LogFormatter.Format(data, DisplayMode.Both, TextEncodingKind.Utf8));
    }

    [Fact]
    public void Format_默认使用UTF8与同时模式()
    {
        var data = Encoding.UTF8.GetBytes("ab");

        Assert.Equal("ab   [61 62]", LogFormatter.Format(data, DisplayMode.Both));
    }
}
