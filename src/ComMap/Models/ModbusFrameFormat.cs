namespace ComMap.Models;

/// <summary>Modbus 帧的封装格式。</summary>
public enum ModbusFrameFormat
{
    /// <summary>尚未识别。</summary>
    Unknown = 0,

    /// <summary>RTU（串口）格式：地址 + 功能码 + 数据 + CRC16。</summary>
    Rtu = 1,

    /// <summary>TCP（MBAP）格式：事务号 + 协议号 + 长度 + 单元标识 + PDU。</summary>
    Tcp = 2
}

/// <summary>转换管线输出的待发送数据块，Note 为转换注记（未转换时为空）。</summary>
public sealed record ModbusOutbound(byte[] Data, string? Note);

public static class ModbusFrameFormats
{
    public static string DisplayName(ModbusFrameFormat? format) => format switch
    {
        ModbusFrameFormat.Rtu => "RTU",
        ModbusFrameFormat.Tcp => "TCP",
        _ => "未识别"
    };
}
