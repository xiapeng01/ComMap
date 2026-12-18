using ComMap.Models;
using ComMap.Services;
using Xunit;

namespace ComMap.Tests;

/// <summary>
/// Modbus RTU ⇄ TCP 帧识别与互转的单元测试。
/// </summary>
public class ModbusFrameConverterTests
{
    /// <summary>官方示例：读 1 个保持寄存器（从站 1），CRC16 = 0x0A84，低字节在前。</summary>
    private static readonly byte[] RtuReadOneRegister = [0x01, 0x03, 0x00, 0x00, 0x00, 0x01, 0x84, 0x0A];

    /// <summary>官方示例：读起始地址 0x0064 起的 1 个寄存器，CRC16 = 0xD5C5。</summary>
    private static readonly byte[] RtuReadRegisterAt100 = [0x01, 0x03, 0x00, 0x64, 0x00, 0x01, 0xC5, 0xD5];

    /// <summary>一个合法的 Modbus TCP 帧（MBAP 头 + 读保持寄存器请求）。</summary>
    private static readonly byte[] TcpReadOneRegister =
        [0x00, 0x01, 0x00, 0x00, 0x00, 0x06, 0x01, 0x03, 0x00, 0x00, 0x00, 0x01];

    [Fact]
    public void ComputeCrc16_官方示例一_返回标准值()
    {
        var crc = ModbusFrameConverter.ComputeCrc16([0x01, 0x03, 0x00, 0x00, 0x00, 0x01]);

        Assert.Equal(0x0A84, crc);
        // 帧里 CRC 是低字节在前
        Assert.Equal(0x84, (byte)(crc & 0xFF));
        Assert.Equal(0x0A, (byte)(crc >> 8));
    }

    [Fact]
    public void ComputeCrc16_官方示例二_返回标准值()
    {
        var crc = ModbusFrameConverter.ComputeCrc16([0x01, 0x03, 0x00, 0x64, 0x00, 0x01]);

        Assert.Equal(0xD5C5, crc);
    }

    [Fact]
    public void ComputeCrc16_空数据_返回初始值()
    {
        Assert.Equal(0xFFFF, ModbusFrameConverter.ComputeCrc16([]));
    }

    [Fact]
    public void 串口到TCP_补上MBAP头并保留PDU()
    {
        var converter = new ModbusFrameConverter(EndpointKind.Serial, EndpointKind.TcpClient);

        var block = Assert.Single(converter.Process(LogDirection.AToB, RtuReadOneRegister));

        Assert.NotNull(block.Note);
        Assert.Contains("RTU", block.Note);
        Assert.Contains("TCP", block.Note);

        var tcp = block.Data;
        Assert.Equal(12, tcp.Length);                      // 7 字节 MBAP + 5 字节 PDU
        Assert.Equal(0, tcp[2]);                           // 协议标识高字节
        Assert.Equal(0, tcp[3]);                           // 协议标识低字节
        Assert.Equal(6, (tcp[4] << 8) | tcp[5]);           // 长度 = 单元标识 + PDU
        Assert.Equal(0x01, tcp[6]);                        // 单元标识沿用 RTU 的从站地址
        Assert.Equal(new byte[] { 0x03, 0x00, 0x00, 0x00, 0x01 }, tcp[7..]);
    }

    [Fact]
    public void TCP到串口_剥掉MBAP头并补CRC()
    {
        var converter = new ModbusFrameConverter(EndpointKind.TcpClient, EndpointKind.Serial);

        var block = Assert.Single(converter.Process(LogDirection.AToB, TcpReadOneRegister));

        Assert.NotNull(block.Note);
        var rtu = block.Data;
        Assert.Equal(8, rtu.Length);                       // 地址 + PDU + CRC
        Assert.Equal(0x01, rtu[0]);                        // 从站地址
        Assert.Equal(0x03, rtu[1]);                        // 功能码
        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x01 }, rtu[2..6]);

        var crc = ModbusFrameConverter.ComputeCrc16(rtu.AsSpan(0, 6));
        Assert.Equal((byte)(crc & 0xFF), rtu[6]);
        Assert.Equal((byte)(crc >> 8), rtu[7]);
    }

    [Fact]
    public void RTU转TCP再转回RTU_得到完全相同的帧()
    {
        var toTcp = new ModbusFrameConverter(EndpointKind.Serial, EndpointKind.TcpClient);
        var tcp = Assert.Single(toTcp.Process(LogDirection.AToB, RtuReadOneRegister)).Data;

        var toRtu = new ModbusFrameConverter(EndpointKind.TcpClient, EndpointKind.Serial);
        var rtu = Assert.Single(toRtu.Process(LogDirection.AToB, tcp)).Data;

        Assert.Equal(RtuReadOneRegister, rtu);
    }

    [Fact]
    public void 两侧格式相同_原样透传且不带转换注记()
    {
        var converter = new ModbusFrameConverter(EndpointKind.Serial, EndpointKind.Serial);

        var block = Assert.Single(converter.Process(LogDirection.AToB, RtuReadOneRegister));

        Assert.Null(block.Note);
        Assert.Equal(RtuReadOneRegister, block.Data);
    }

    [Fact]
    public void 半帧_等待后续字节不输出()
    {
        var converter = new ModbusFrameConverter(EndpointKind.Serial, EndpointKind.TcpClient);

        var output = converter.Process(LogDirection.AToB, [0x01, 0x03, 0x00]);

        Assert.Empty(output);
        Assert.True(converter.HasPending(LogDirection.AToB));
    }

    [Fact]
    public void 半帧补齐后_成帧并完成转换()
    {
        var converter = new ModbusFrameConverter(EndpointKind.Serial, EndpointKind.TcpClient);

        Assert.Empty(converter.Process(LogDirection.AToB, [0x01, 0x03, 0x00, 0x00]));
        var output = converter.Process(LogDirection.AToB, [0x00, 0x01, 0x84, 0x0A]);

        var block = Assert.Single(output);
        Assert.Equal(12, block.Data.Length);
        Assert.False(converter.HasPending(LogDirection.AToB));
    }

    [Fact]
    public void 地址越界的数据_判定为非Modbus并原样透传()
    {
        var converter = new ModbusFrameConverter(EndpointKind.Serial, EndpointKind.TcpClient);
        var payload = new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x41 };

        var block = Assert.Single(converter.Process(LogDirection.AToB, payload));

        Assert.Null(block.Note);
        Assert.Equal(payload, block.Data);
        Assert.False(converter.HasPending(LogDirection.AToB));
    }

    [Fact]
    public void 短文本_暂存等待更多数据由Flush吐出()
    {
        var converter = new ModbusFrameConverter(EndpointKind.Serial, EndpointKind.TcpClient);

        Assert.Empty(converter.Process(LogDirection.AToB, "HELLO"u8.ToArray()));
        Assert.True(converter.HasPending(LogDirection.AToB));

        var block = Assert.Single(converter.Flush(LogDirection.AToB));
        Assert.Equal("HELLO"u8.ToArray(), block.Data);
        Assert.False(converter.HasPending(LogDirection.AToB));
    }

    [Fact]
    public void 两个方向的缓存互相独立()
    {
        var converter = new ModbusFrameConverter(EndpointKind.Serial, EndpointKind.TcpClient);

        converter.Process(LogDirection.AToB, [0x01, 0x03, 0x00]);

        Assert.True(converter.HasPending(LogDirection.AToB));
        Assert.False(converter.HasPending(LogDirection.BToA));
    }

    [Fact]
    public void 观测格式_记录来源方向的帧格式()
    {
        var converter = new ModbusFrameConverter(EndpointKind.Serial, EndpointKind.TcpClient);
        Assert.Null(converter.ObservedFormatA);
        Assert.Null(converter.ObservedFormatB);

        converter.Process(LogDirection.AToB, RtuReadOneRegister);

        Assert.Equal(ModbusFrameFormat.Rtu, converter.ObservedFormatA);
        Assert.Null(converter.ObservedFormatB);
    }

    [Fact]
    public void RTU转TCP_事务号逐次递增()
    {
        var converter = new ModbusFrameConverter(EndpointKind.Serial, EndpointKind.TcpClient);

        var first = Assert.Single(converter.Process(LogDirection.AToB, RtuReadOneRegister)).Data;
        var second = Assert.Single(converter.Process(LogDirection.AToB, RtuReadOneRegister)).Data;

        var tid1 = (first[0] << 8) | first[1];
        var tid2 = (second[0] << 8) | second[1];
        Assert.NotEqual(tid1, tid2);
        Assert.True(tid2 > tid1, $"事务号应递增：{tid1} -> {tid2}");
    }

    [Fact]
    public void TryParseRtuFrame_CRC通过时返回帧长地址与PDU位置()
    {
        Assert.True(ModbusFrameConverter.TryParseRtuFrame(
            RtuReadOneRegister, out var length, out var unitId, out var pduOffset));

        Assert.Equal(8, length);
        Assert.Equal(0x01, unitId);
        Assert.Equal(1, pduOffset);
    }

    [Fact]
    public void TryParseRtuFrame_CRC错误时不识别()
    {
        var broken = new byte[] { 0x01, 0x03, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00 };

        Assert.False(ModbusFrameConverter.TryParseRtuFrame(broken, out _, out _, out _));
    }

    [Fact]
    public void TryParseTcpFrame_返回帧长地址与PDU位置()
    {
        Assert.True(ModbusFrameConverter.TryParseTcpFrame(
            TcpReadOneRegister, out var length, out var unitId, out var pduOffset));

        Assert.Equal(12, length);
        Assert.Equal(0x01, unitId);
        Assert.Equal(7, pduOffset);
    }

    [Fact]
    public void TryParseTcpFrame_协议标识非零时不识别()
    {
        var badProtocol = new byte[] { 0x00, 0x01, 0x00, 0x01, 0x00, 0x06, 0x01, 0x03, 0x00, 0x00, 0x00, 0x01 };

        Assert.False(ModbusFrameConverter.TryParseTcpFrame(badProtocol, out _, out _, out _));
    }

    [Fact]
    public void TryParseTcpFrame_数据没收全时不识别()
    {
        Assert.False(ModbusFrameConverter.TryParseTcpFrame(
            TcpReadOneRegister.AsSpan(0, 8).ToArray(), out _, out _, out _));
    }

    [Fact]
    public void 处理未定义方向_原样透传()
    {
        var converter = new ModbusFrameConverter(EndpointKind.Serial, EndpointKind.TcpClient);
        var payload = new byte[] { 0x01, 0x02, 0x03 };

        var block = Assert.Single(converter.Process(LogDirection.System, payload));

        Assert.Equal(payload, block.Data);
    }
}
