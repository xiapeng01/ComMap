using ComMap.Services;
using Xunit;

namespace ComMap.Tests;

/// <summary>
/// 单帧 Modbus 解析（识别 RTU / TCP 封装并解码常用功能码）的单元测试。
/// </summary>
public class ModbusFrameParserTests
{
    /// <summary>RTU：读 1 个保持寄存器（从站 1），CRC16 = 0x0A84。</summary>
    private static readonly byte[] RtuReadRequest = [0x01, 0x03, 0x00, 0x00, 0x00, 0x01, 0x84, 0x0A];

    /// <summary>TCP：读保持寄存器响应，寄存器值 0x002A。</summary>
    private static readonly byte[] TcpReadResponse = [0x00, 0x01, 0x00, 0x00, 0x00, 0x05, 0x01, 0x03, 0x02, 0x00, 0x2A];

    /// <summary>TCP：异常响应（功能码 0x83 + 异常码 0x02 非法数据地址）。</summary>
    private static readonly byte[] TcpException = [0x00, 0x01, 0x00, 0x00, 0x00, 0x03, 0x01, 0x83, 0x02];

    [Fact]
    public void 解析RTU请求_识别格式地址功能码与请求字段()
    {
        var info = ModbusFrameParser.Parse(RtuReadRequest);

        Assert.True(info.Recognized);
        Assert.Equal("RTU", info.Format);
        Assert.Equal(0x01, info.UnitId);
        Assert.Equal(0x03, info.FunctionCode);
        Assert.Equal("读保持寄存器", info.FunctionName);
        Assert.True(info.CrcValid);
        Assert.Equal(8, info.FrameLength);
        Assert.Equal("03 00 00 00 01", info.PduHex);

        Assert.Equal("请求", info.Fields["类型"]);
        Assert.Equal("0", info.Fields["起始地址"]);
        Assert.Equal("1", info.Fields["数量"]);
        Assert.Equal("寄存器个数", info.Fields["数量含义"]);
    }

    [Fact]
    public void 解析TCP响应_识别事务号与寄存器值()
    {
        var info = ModbusFrameParser.Parse(TcpReadResponse);

        Assert.True(info.Recognized);
        Assert.Equal("TCP", info.Format);
        Assert.Equal(0x01, info.TransactionId);
        Assert.Equal(0x01, info.UnitId);
        Assert.Equal(0x03, info.FunctionCode);
        Assert.Equal("读保持寄存器", info.FunctionName);
        Assert.Equal(11, info.FrameLength);

        Assert.Equal("响应", info.Fields["类型"]);
        Assert.Equal("2", info.Fields["字节数"]);
        Assert.Equal("0x002A", info.Fields["寄存器值"]);
    }

    [Fact]
    public void 解析异常响应_给出异常码与含义()
    {
        var info = ModbusFrameParser.Parse(TcpException);

        Assert.True(info.Recognized);
        Assert.Equal("TCP", info.Format);
        Assert.Equal(0x83, info.FunctionCode);
        Assert.Contains("异常响应", info.FunctionName);
        Assert.Equal("2", info.Fields["异常码"]);
        Assert.Equal("非法数据地址", info.Fields["异常含义"]);
    }

    [Fact]
    public void 解析非完整帧_返回未识别但保留可用信息()
    {
        var info = ModbusFrameParser.Parse("HELLO"u8.ToArray());

        Assert.False(info.Recognized);
        Assert.Equal("未知", info.Format);
        Assert.Equal(5, info.FrameLength);
        Assert.Equal(0x48, info.UnitId);          // 'H'
        Assert.Equal(0x45, info.FunctionCode);     // 'E'
        Assert.Equal("5", info.Fields["字节数"]);
        Assert.Contains("未按 RTU / TCP 完整成帧", info.Summary);
    }

    [Fact]
    public void 解析空数据_返回未识别且不抛异常()
    {
        var info = ModbusFrameParser.Parse([]);

        Assert.False(info.Recognized);
        Assert.Equal("未知", info.Format);
        Assert.Equal(0, info.FrameLength);
    }

    [Fact]
    public void 摘要_包含格式从站与关键字段()
    {
        var info = ModbusFrameParser.Parse(RtuReadRequest);

        Assert.Contains("RTU", info.Summary);
        Assert.Contains("从站 1", info.Summary);
        Assert.Contains("读保持寄存器", info.Summary);
        Assert.Contains("起始地址=0", info.Summary);
    }

    [Fact]
    public void 解析读离散输入请求_数量含义为位数量()
    {
        // 02 01 00 08 00 01 + CRC
        var frame = new byte[] { 0x01, 0x02, 0x00, 0x08, 0x00, 0x01, 0x00, 0x00 };
        var crc = ModbusFrameConverter.ComputeCrc16(frame.AsSpan(0, 6));
        frame[6] = (byte)(crc & 0xFF);
        frame[7] = (byte)(crc >> 8);

        var info = ModbusFrameParser.Parse(frame);

        Assert.True(info.Recognized);
        Assert.Equal("读离散输入", info.FunctionName);
        Assert.Equal("位数量", info.Fields["数量含义"]);
        Assert.Equal("8", info.Fields["起始地址"]);
    }
}
