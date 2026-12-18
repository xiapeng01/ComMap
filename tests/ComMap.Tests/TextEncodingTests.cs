using System.Text;
using ComMap.Models;
using Xunit;

namespace ComMap.Tests;

/// <summary>监控区字符编码的解析与解码单元测试。</summary>
public class TextEncodingTests
{
    [Theory]
    [InlineData(null, TextEncodingKind.Utf8)]
    [InlineData("", TextEncodingKind.Utf8)]
    [InlineData("   ", TextEncodingKind.Utf8)]
    [InlineData("Utf8", TextEncodingKind.Utf8)]
    [InlineData("utf8", TextEncodingKind.Utf8)]
    [InlineData("Gbk", TextEncodingKind.Gbk)]
    [InlineData("GB18030", TextEncodingKind.Gb18030)]
    [InlineData("Big5", TextEncodingKind.Big5)]
    [InlineData("Latin1", TextEncodingKind.Latin1)]
    [InlineData("不存在的编码", TextEncodingKind.Utf8)]
    public void Parse_按名称解析编码_无法识别时回退UTF8(string? value, TextEncodingKind expected)
    {
        Assert.Equal(expected, TextEncodings.Parse(value));
    }

    [Fact]
    public void Label_返回中文显示名()
    {
        Assert.Equal("UTF-8", TextEncodings.Label(TextEncodingKind.Utf8));
        Assert.Equal("GBK / GB2312", TextEncodings.Label(TextEncodingKind.Gbk));
        Assert.Equal("UTF-16 LE", TextEncodings.Label(TextEncodingKind.Utf16Le));
    }

    [Fact]
    public void Label_未知枚举回退为枚举的数字表示()
    {
        Assert.Equal("999", TextEncodings.Label((TextEncodingKind)999));
    }

    [Fact]
    public void Options_第一项是默认的UTF8()
    {
        Assert.Equal(TextEncodingKind.Utf8, TextEncodings.Options[0].Kind);
        Assert.Equal(8, TextEncodings.Options.Count);
    }

    [Theory]
    [InlineData(TextEncodingKind.Utf8, 65001)]
    [InlineData(TextEncodingKind.Ascii, 20127)]
    [InlineData(TextEncodingKind.Latin1, 28591)]
    [InlineData(TextEncodingKind.Gbk, 936)]
    [InlineData(TextEncodingKind.Gb18030, 54936)]
    [InlineData(TextEncodingKind.Big5, 950)]
    public void Resolve_返回对应代码页的编码实例(TextEncodingKind kind, int expectedCodePage)
    {
        var encoding = TextEncodings.Resolve(kind);

        Assert.NotNull(encoding);
        Assert.Equal(expectedCodePage, encoding.CodePage);
    }

    [Fact]
    public void Resolve_多次调用返回同一实例()
    {
        Assert.Same(TextEncodings.Resolve(TextEncodingKind.Gbk), TextEncodings.Resolve(TextEncodingKind.Gbk));
    }

    [Fact]
    public void Resolve_GBK能解码简体中文()
    {
        var gbk = Encoding.GetEncoding(936);
        var bytes = gbk.GetBytes("温度 25℃");

        var text = TextEncodings.Resolve(TextEncodingKind.Gbk).GetString(bytes);

        Assert.Equal("温度 25℃", text);
    }

    [Fact]
    public void Resolve_GB18030兼容GBK内容()
    {
        var gbk = Encoding.GetEncoding(936);
        var bytes = gbk.GetBytes("温度 25℃");

        var text = TextEncodings.Resolve(TextEncodingKind.Gb18030).GetString(bytes);

        Assert.Equal("温度 25℃", text);
    }

    [Fact]
    public void Resolve_Big5能解码繁体中文()
    {
        var big5 = Encoding.GetEncoding(950);
        var bytes = big5.GetBytes("溫度");

        var text = TextEncodings.Resolve(TextEncodingKind.Big5).GetString(bytes);

        Assert.Equal("溫度", text);
    }

    [Fact]
    public void Resolve_ASCII遇到高位字节用替换符()
    {
        var text = TextEncodings.Resolve(TextEncodingKind.Ascii).GetString([0x41, 0xE4, 0x42]);

        Assert.Equal("A?B", text);
    }

    [Fact]
    public void Resolve_UTF16小端与大端解出同一段文本()
    {
        const string text = "ComMap";

        var le = TextEncodings.Resolve(TextEncodingKind.Utf16Le).GetBytes(text);
        var be = TextEncodings.Resolve(TextEncodingKind.Utf16Be).GetBytes(text);

        Assert.Equal(text, TextEncodings.Resolve(TextEncodingKind.Utf16Le).GetString(le));
        Assert.Equal(text, TextEncodings.Resolve(TextEncodingKind.Utf16Be).GetString(be));
        Assert.NotEqual(le, be);
    }
}
