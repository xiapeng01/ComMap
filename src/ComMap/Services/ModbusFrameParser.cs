using ComMap.Models;

namespace ComMap.Services;

/// <summary>单帧 Modbus 解析结果。</summary>
public sealed class ModbusFrameInfo
{
    /// <summary>封装格式：RTU / TCP / 未知。</summary>
    public string Format { get; set; } = "未知";

    /// <summary>是否识别为完整的 Modbus 帧。</summary>
    public bool Recognized { get; set; }

    /// <summary>从站地址（单元标识）。</summary>
    public int UnitId { get; set; }

    /// <summary>TCP 帧的事务号。</summary>
    public int TransactionId { get; set; }

    /// <summary>整帧长度（字节）。</summary>
    public int FrameLength { get; set; }

    /// <summary>功能码。</summary>
    public int FunctionCode { get; set; }

    /// <summary>功能码含义。</summary>
    public string FunctionName { get; set; } = "";

    /// <summary>RTU 帧的 CRC16 校验是否通过。</summary>
    public bool CrcValid { get; set; }

    /// <summary>PDU（不含 MBAP / 地址 / CRC）的十六进制内容。</summary>
    public string PduHex { get; set; } = "";

    /// <summary>解析出的字段明细。</summary>
    public Dictionary<string, string> Fields { get; set; } = new();

    /// <summary>一句话摘要。</summary>
    public string Summary { get; set; } = "";
}

/// <summary>
/// Modbus 单帧解析：识别 RTU / TCP 封装并解码常用功能码。
/// </summary>
public static class ModbusFrameParser
{
    /// <summary>解析一段字节；无法识别为完整帧时返回 Recognized=false 的结果。</summary>
    public static ModbusFrameInfo Parse(ReadOnlySpan<byte> data)
    {
        if (ModbusFrameConverter.TryParseTcpFrame(data, out var tcpLength, out var tcpUnit, out var tcpPduOffset))
        {
            var pdu = data.Slice(tcpPduOffset, tcpLength - tcpPduOffset);
            var tcpInfo = new ModbusFrameInfo
            {
                Format = "TCP",
                Recognized = true,
                UnitId = tcpUnit,
                TransactionId = (data[0] << 8) | data[1],
                FrameLength = tcpLength,
                PduHex = ToHex(pdu)
            };
            Decode(tcpInfo, pdu);
            tcpInfo.Summary = BuildSummary(tcpInfo);
            return tcpInfo;
        }

        if (ModbusFrameConverter.TryParseRtuFrame(data, out var rtuLength, out var rtuUnit, out var rtuPduOffset))
        {
            var pdu = data.Slice(rtuPduOffset, rtuLength - rtuPduOffset - 2);
            var rtuInfo = new ModbusFrameInfo
            {
                Format = "RTU",
                Recognized = true,
                UnitId = rtuUnit,
                FrameLength = rtuLength,
                CrcValid = true,
                PduHex = ToHex(pdu)
            };
            Decode(rtuInfo, pdu);
            rtuInfo.Summary = BuildSummary(rtuInfo);
            return rtuInfo;
        }

        // 未识别为完整帧：给出能判断的信息（地址 / 功能码 / CRC 是否正确）。
        var partial = new ModbusFrameInfo
        {
            Format = "未知",
            Recognized = false,
            FrameLength = data.Length,
            PduHex = ToHex(data)
        };

        if (data.Length >= 2)
        {
            partial.UnitId = data[0];
            partial.FunctionCode = data[1];
            partial.FunctionName = FunctionName(data[1]);
            partial.CrcValid = data.Length >= 4 && CrcOk(data);
            partial.Fields["字节数"] = data.Length.ToString();
        }

        partial.Summary = partial.CrcValid
            ? "未按 RTU / TCP 完整成帧，但 CRC16 校验通过"
            : "未按 RTU / TCP 完整成帧";
        return partial;
    }

    private static bool CrcOk(ReadOnlySpan<byte> data)
    {
        var crc = ModbusFrameConverter.ComputeCrc16(data[..^2]);
        return data[^2] == (byte)(crc & 0xFF) && data[^1] == (byte)(crc >> 8);
    }

    private static void Decode(ModbusFrameInfo info, ReadOnlySpan<byte> pdu)
    {
        if (pdu.Length == 0) return;

        var fc = pdu[0];
        info.FunctionCode = fc;

        // 异常响应：功能码最高位置 1，后跟异常码。
        if ((fc & 0x80) != 0)
        {
            info.FunctionName = $"异常响应（功能码 0x{fc & 0x7F:X2}）";
            if (pdu.Length >= 2)
            {
                info.Fields["异常码"] = pdu[1].ToString();
                info.Fields["异常含义"] = ExceptionText(pdu[1]);
            }
            return;
        }

        switch (fc)
        {
            case 0x01:
                info.FunctionName = "读线圈状态";
                DecodeRead(info, pdu, isRegister: false);
                break;
            case 0x02:
                info.FunctionName = "读离散输入";
                DecodeRead(info, pdu, isRegister: false);
                break;
            case 0x03:
                info.FunctionName = "读保持寄存器";
                DecodeRead(info, pdu, isRegister: true);
                break;
            case 0x04:
                info.FunctionName = "读输入寄存器";
                DecodeRead(info, pdu, isRegister: true);
                break;
            case 0x05:
                info.FunctionName = "写单个线圈";
                DecodeAddressValue(info, pdu, isRegister: false);
                break;
            case 0x06:
                info.FunctionName = "写单个寄存器";
                DecodeAddressValue(info, pdu, isRegister: true);
                break;
            case 0x08:
                info.FunctionName = "诊断";
                if (pdu.Length >= 6)
                {
                    info.Fields["子功能码"] = $"0x{((pdu[1] << 8) | pdu[2]):X4}";
                    info.Fields["诊断数据"] = ToHex(pdu.Slice(3, 4));
                }
                break;
            case 0x0F:
                info.FunctionName = "写多个线圈";
                DecodeMultiWrite(info, pdu, isRegister: false);
                break;
            case 0x10:
                info.FunctionName = "写多个寄存器";
                DecodeMultiWrite(info, pdu, isRegister: true);
                break;
            case 0x11:
                info.FunctionName = "获取通信事件计数";
                break;
            case 0x14:
                info.FunctionName = "读 FIFO 队列计数";
                if (pdu.Length >= 2) info.Fields["FIFO 计数"] = $"0x{((pdu[1] << 8) | pdu[2]):X4}";
                break;
            case 0x17:
                info.FunctionName = "读从站标识";
                if (pdu.Length >= 2) info.Fields["字节数"] = pdu[1].ToString();
                break;
            case 0x18:
                info.FunctionName = "读文件记录";
                if (pdu.Length >= 2) info.Fields["字节数"] = pdu[1].ToString();
                break;
            case 0x2B:
                info.FunctionName = "读设备标识";
                if (pdu.Length >= 4) info.Fields["MEI 类型"] = $"0x{pdu[1]:X2}";
                break;
            default:
                info.FunctionName = FunctionName(fc);
                break;
        }
    }

    private static void DecodeRead(ModbusFrameInfo info, ReadOnlySpan<byte> pdu, bool isRegister)
    {
        // 请求：功能码 + 起始地址(2) + 数量(2)
        if (pdu.Length == 5)
        {
            info.Fields["类型"] = "请求";
            info.Fields["起始地址"] = ((pdu[1] << 8) | pdu[2]).ToString();
            info.Fields["数量"] = ((pdu[3] << 8) | pdu[4]).ToString();
            info.Fields["数量含义"] = isRegister ? "寄存器个数" : "位数量";
            return;
        }

        // 响应：功能码 + 字节数(1) + 数据(N)
        if (pdu.Length >= 3)
        {
            var byteCount = pdu[1];
            if (byteCount > 0 && byteCount + 2 <= pdu.Length)
            {
                info.Fields["类型"] = "响应";
                info.Fields["字节数"] = byteCount.ToString();
                var values = DecodeValues(pdu.Slice(2, byteCount), isRegister);
                if (values is not null) info.Fields[isRegister ? "寄存器值" : "位值"] = values;
                return;
            }
        }

        info.Fields["类型"] = "未知";
    }

    private static void DecodeAddressValue(ModbusFrameInfo info, ReadOnlySpan<byte> pdu, bool isRegister)
    {
        if (pdu.Length < 5) return;
        info.Fields["起始地址"] = ((pdu[1] << 8) | pdu[2]).ToString();
        var value = ((pdu[3] << 8) | pdu[4]);
        info.Fields[isRegister ? "寄存器值" : "线圈值"] = isRegister ? $"0x{value:X4}" : (value != 0 ? "ON" : "OFF");
    }

    private static void DecodeMultiWrite(ModbusFrameInfo info, ReadOnlySpan<byte> pdu, bool isRegister)
    {
        if (pdu.Length < 5) return;
        info.Fields["起始地址"] = ((pdu[1] << 8) | pdu[2]).ToString();
        info.Fields["数量"] = ((pdu[3] << 8) | pdu[4]).ToString();
        info.Fields["数量含义"] = isRegister ? "寄存器个数" : "位数量";

        // 请求还带字节数与数据。
        if (pdu.Length >= 6)
        {
            var byteCount = pdu[5];
            if (byteCount > 0 && byteCount + 6 <= pdu.Length)
            {
                info.Fields["字节数"] = byteCount.ToString();
                var values = DecodeValues(pdu.Slice(6, byteCount), isRegister);
                if (values is not null) info.Fields[isRegister ? "写入值" : "写入位"] = values;
            }
        }
    }

    private static string? DecodeValues(ReadOnlySpan<byte> data, bool isRegister)
    {
        if (data.Length == 0) return null;
        if (isRegister)
        {
            if (data.Length % 2 != 0) return null;
            var parts = new List<string>();
            for (var i = 0; i + 1 < data.Length; i += 2)
            {
                parts.Add($"0x{((data[i] << 8) | data[i + 1]):X4}");
            }
            return string.Join(", ", parts);
        }

        var bits = new System.Text.StringBuilder(data.Length * 8);
        foreach (var value in data)
        {
            for (var bit = 7; bit >= 0; bit--)
            {
                bits.Append((value >> bit & 1) == 1 ? '1' : '0');
            }
        }
        return bits.ToString();
    }

    private static string BuildSummary(ModbusFrameInfo info)
    {
        var parts = new List<string>
        {
            info.Format,
            $"从站 {info.UnitId}"
        };
        if (!string.IsNullOrEmpty(info.FunctionName)) parts.Add(info.FunctionName);
        foreach (var (key, value) in info.Fields)
        {
            if (key is "类型" or "起始地址" or "数量" or "寄存器值" or "位值" or "异常含义" or "异常码")
                parts.Add($"{key}={value}");
        }
        return string.Join(" · ", parts);
    }

    private static string FunctionName(byte fc) => fc switch
    {
        0x01 => "读线圈状态",
        0x02 => "读离散输入",
        0x03 => "读保持寄存器",
        0x04 => "读输入寄存器",
        0x05 => "写单个线圈",
        0x06 => "写单个寄存器",
        0x07 => "读异常状态",
        0x08 => "诊断",
        0x0B => "获取通信事件计数",
        0x0C => "获取通信事件记录",
        0x0D => "诊断",
        0x0E => "诊断",
        0x0F => "写多个线圈",
        0x10 => "写多个寄存器",
        0x11 => "获取通信事件计数",
        0x12 => "获取通信事件记录",
        0x14 => "读 FIFO 队列计数",
        0x15 => "写 FIFO 队列",
        0x16 => "读 FIFO 队列",
        0x17 => "读从站标识",
        0x18 => "读文件记录",
        0x19 => "写文件记录",
        0x1A => "读文件记录",
        0x1B => "写文件记录",
        0x22 => "屏蔽写寄存器",
        0x23 => "读/写多个寄存器",
        0x24 => "读/写多个寄存器",
        0x2B => "读设备标识",
        _ => $"功能码 0x{fc:X2}"
    };

    private static string ExceptionText(byte code) => code switch
    {
        0x01 => "非法功能码",
        0x02 => "非法数据地址",
        0x03 => "非法数据值",
        0x04 => "从站设备故障",
        0x05 => "确认（处理中）",
        0x06 => "从站设备忙",
        0x08 => "存储奇偶校验错误",
        0x0A => "网关路径不可用",
        0x0B => "网关目标设备无响应",
        _ => "未知异常码"
    };

    private static string ToHex(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return string.Empty;
        var parts = new string[data.Length];
        for (var i = 0; i < data.Length; i++) parts[i] = data[i].ToString("X2");
        return string.Join(' ', parts);
    }
}
