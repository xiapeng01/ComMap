using System.Runtime.InteropServices;
using ComMap.Models;

namespace ComMap.Services;

/// <summary>
/// Modbus RTU ⇄ Modbus TCP 帧格式识别与互转。
///
/// 处理流程：收到原始字节 → 切分出完整 Modbus 帧并识别格式
/// （RTU 依据 CRC16 校验，TCP 依据 MBAP 头）→ 判定对端期望的格式 → 需要时转换，否则原样透传。
///
/// 对端期望格式的判定顺序：
/// 1. 对端实际发过的帧格式（观测值，最贴近真实设备）；
/// 2. 对端端点类型隐含的格式（串口 → RTU，TCP → TCP）；
/// 3. 仍无法确定时按「与来源格式相反」处理。
/// </summary>
public sealed class ModbusFrameConverter
{
    private const int TcpHeaderLength = 7;
    private const int MaxRtuFrameLength = 260;   // 地址1 + 功能码1 + 数据252 + CRC2
    private const int MaxTcpPduLength = 253;
    private const int MaxResyncOffset = 32;

    private readonly object _sync = new();
    private readonly DirectionState _ab = new();
    private readonly DirectionState _ba = new();
    private readonly ModbusFrameFormat? _expectA;
    private readonly ModbusFrameFormat? _expectB;
    private ModbusFrameFormat? _observedA;
    private ModbusFrameFormat? _observedB;
    private int _transactionId;

    public ModbusFrameConverter(EndpointKind kindA, EndpointKind kindB)
    {
        _expectA = ExpectationOf(kindA);
        _expectB = ExpectationOf(kindB);
    }

    /// <summary>观测到的对象 1 帧格式（尚未收到其帧时为空）。</summary>
    public ModbusFrameFormat? ObservedFormatA
    {
        get { lock (_sync) return _observedA; }
    }

    /// <summary>观测到的对象 2 帧格式（尚未收到其帧时为空）。</summary>
    public ModbusFrameFormat? ObservedFormatB
    {
        get { lock (_sync) return _observedB; }
    }

    private static ModbusFrameFormat? ExpectationOf(EndpointKind kind) => kind switch
    {
        EndpointKind.Serial => ModbusFrameFormat.Rtu,
        EndpointKind.TcpClient or EndpointKind.TcpServer => ModbusFrameFormat.Tcp,
        _ => null
    };

    /// <summary>
    /// 处理某个方向上收到的一段原始数据，返回需要发出的数据块。
    /// 返回空集合表示数据尚未成帧，需继续等待后续字节。
    /// </summary>
    public IReadOnlyList<ModbusOutbound> Process(LogDirection direction, byte[] data)
    {
        if (direction == LogDirection.AToB) return ProcessCore(_ab, sourceIsA: true, data);
        if (direction == LogDirection.BToA) return ProcessCore(_ba, sourceIsA: false, data);
        return [new ModbusOutbound(data, null)];
    }

    /// <summary>某个方向上是否还有未成帧的缓存数据。</summary>
    public bool HasPending(LogDirection direction) => StateOf(direction).Buffer.Count > 0;

    /// <summary>
    /// 把某个方向上未成帧的缓存数据原样吐出，避免非 Modbus 数据长期滞留。
    /// </summary>
    public IReadOnlyList<ModbusOutbound> Flush(LogDirection direction)
    {
        var state = StateOf(direction);
        if (state.Buffer.Count == 0) return [];
        var raw = state.Buffer.ToArray();
        state.Buffer.Clear();
        return [new ModbusOutbound(raw, null)];
    }

    private DirectionState StateOf(LogDirection direction) => direction switch
    {
        LogDirection.AToB => _ab,
        LogDirection.BToA => _ba,
        _ => _ab
    };

    private List<ModbusOutbound> ProcessCore(DirectionState state, bool sourceIsA, byte[] data)
    {
        state.Buffer.AddRange(data);
        var output = new List<ModbusOutbound>();

        while (state.Buffer.Count > 0)
        {
            var status = FindFrame(state, out var offset, out var length, out var format);
            if (status == FrameStatus.NeedMoreData) break;

            if (status == FrameStatus.NotModbus)
            {
                // 非 Modbus 数据：整段原样透传，不做格式转换。
                output.Add(new ModbusOutbound(state.Buffer.ToArray(), null));
                state.Buffer.Clear();
                break;
            }

            if (offset > 0)
            {
                // 重新同步时跳过的字节不属于任何完整帧，原样透传。
                output.Add(new ModbusOutbound(state.Buffer.GetRange(0, offset).ToArray(), null));
                state.Buffer.RemoveRange(0, offset);
            }

            var raw = state.Buffer.GetRange(0, length).ToArray();
            state.Buffer.RemoveRange(0, length);
            state.Sticky = format;

            var unitId = format == ModbusFrameFormat.Rtu ? raw[0] : raw[6];
            var pdu = format == ModbusFrameFormat.Rtu ? raw[1..^2] : raw[7..];

            lock (_sync)
            {
                if (sourceIsA) _observedA = format;
                else _observedB = format;
            }

            var target = ResolveTargetFormat(sourceIsA, format);
            if (target is { } wanted && wanted != format)
            {
                output.Add(new ModbusOutbound(
                    Convert(format, wanted, raw, unitId, pdu),
                    $"{ModbusFrameFormats.DisplayName(format)}→{ModbusFrameFormats.DisplayName(wanted)}"));
            }
            else
            {
                output.Add(new ModbusOutbound(raw, null));
            }
        }

        return output;
    }

    /// <summary>判定对端期望的帧格式。</summary>
    private ModbusFrameFormat? ResolveTargetFormat(bool sourceIsA, ModbusFrameFormat sourceFormat)
    {
        lock (_sync)
        {
            var observed = sourceIsA ? _observedB : _observedA;
            if (observed is { } observedValue) return observedValue;

            var expected = sourceIsA ? _expectB : _expectA;
            if (expected is { } expectedValue) return expectedValue;
        }

        // 对端格式完全未知（如 UDP）时，按与来源格式相反处理。
        return sourceFormat == ModbusFrameFormat.Rtu ? ModbusFrameFormat.Tcp : ModbusFrameFormat.Rtu;
    }

    private byte[] Convert(
        ModbusFrameFormat source,
        ModbusFrameFormat target,
        byte[] raw,
        byte unitId,
        byte[] pdu)
    {
        if (source == ModbusFrameFormat.Rtu && target == ModbusFrameFormat.Tcp)
        {
            // RTU → TCP：补 MBAP 头（事务号 / 协议号 0 / 长度 / 单元标识）。
            var length = pdu.Length + 1;
            var frame = new byte[TcpHeaderLength + pdu.Length];
            var transactionId = NextTransactionIdStatic(ref _transactionId);
            frame[0] = (byte)(transactionId >> 8);
            frame[1] = (byte)transactionId;
            frame[2] = 0;
            frame[3] = 0;
            frame[4] = (byte)(length >> 8);
            frame[5] = (byte)length;
            frame[6] = unitId;
            pdu.CopyTo(frame.AsSpan(TcpHeaderLength));
            return frame;
        }

        if (source == ModbusFrameFormat.Tcp && target == ModbusFrameFormat.Rtu)
        {
            // TCP → RTU：剥 MBAP 头，前置从站地址并补 CRC16（低字节在前）。
            var frame = new byte[pdu.Length + 3];
            frame[0] = unitId;
            pdu.CopyTo(frame.AsSpan(1, pdu.Length));
            var crc = ComputeCrc16(frame.AsSpan(0, frame.Length - 2));
            frame[^2] = (byte)(crc & 0xFF);
            frame[^1] = (byte)(crc >> 8);
            return frame;
        }

        return raw;
    }

    private static ushort NextTransactionIdStatic(ref int counter)
    {
        var value = Interlocked.Increment(ref counter) & 0xFFFF;
        return (ushort)(value == 0 ? 1 : value);
    }

    /// <summary>CRC16/MODBUS：多项式 0xA001（0x8005 反转），初值 0xFFFF，低字节在前。</summary>
    public static ushort ComputeCrc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (ushort)((crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1);
            }
        }
        return crc;
    }

    private enum FrameStatus
    {
        Found,

        /// <summary>数据尚未收全，等待后续字节。</summary>
        NeedMoreData,

        /// <summary>头部是一帧已损坏的数据（长度齐备但 CRC 校验不通过）。</summary>
        Broken,

        /// <summary>明显不是 Modbus 数据。</summary>
        NotModbus
    }

    private sealed class DirectionState
    {
        public List<byte> Buffer { get; } = new(512);

        /// <summary>已识别的来源格式，用于加快后续解析。</summary>
        public ModbusFrameFormat? Sticky { get; set; }
    }

    /// <summary>
    /// 在缓冲区头部寻找完整帧；找不到时返回需要更多数据或判定为非 Modbus 数据。
    /// </summary>
    private FrameStatus FindFrame(DirectionState state, out int offset, out int length, out ModbusFrameFormat format)
    {
        offset = 0;
        length = 0;
        format = ModbusFrameFormat.Unknown;

        var buffer = CollectionsMarshal.AsSpan(state.Buffer);

        // 已识别为 TCP 时优先按 MBAP 解析，命中即可，省去另一套校验。
        if (state.Sticky == ModbusFrameFormat.Tcp)
        {
            if (TryReadTcp(buffer, 0, out var stickyLength))
            {
                length = stickyLength;
                format = ModbusFrameFormat.Tcp;
                return FrameStatus.Found;
            }

            if (LooksLikeTcp(buffer, 0)) return FrameStatus.NeedMoreData;
        }

        // RTU 的 CRC 校验比 MBAP 头判定更严格，优先采用。
        var scan = ScanRtu(buffer, 0, exhaustive: true);
        if (scan.Status == FrameStatus.Found)
        {
            length = scan.Length;
            format = ModbusFrameFormat.Rtu;
            return FrameStatus.Found;
        }

        if (TryReadTcp(buffer, 0, out var tcpLength))
        {
            length = tcpLength;
            format = ModbusFrameFormat.Tcp;
            return FrameStatus.Found;
        }

        if (scan.Status == FrameStatus.NeedMoreData || LooksLikeTcp(buffer, 0))
        {
            return FrameStatus.NeedMoreData;
        }

        // 头部确定不是完整帧时，向后寻找可用的帧边界以重新同步。
        var resync = FindResync(buffer);
        if (resync.Status == FrameStatus.Found)
        {
            offset = resync.Offset;
            length = resync.Length;
            format = resync.Format;
            return FrameStatus.Found;
        }

        return FrameStatus.NotModbus;
    }

    /// <summary>向后寻找帧边界，用于跳过被破坏的帧头。</summary>
    private static (FrameStatus Status, int Offset, int Length, ModbusFrameFormat Format) FindResync(ReadOnlySpan<byte> buffer)
    {
        var max = Math.Min(MaxResyncOffset, buffer.Length - 4);
        for (var offset = 1; offset <= max; offset++)
        {
            if (TryReadTcp(buffer, offset, out var tcpLength))
                return (FrameStatus.Found, offset, tcpLength, ModbusFrameFormat.Tcp);

            var scan = ScanRtu(buffer, offset, exhaustive: false);
            if (scan.Status == FrameStatus.Found)
                return (FrameStatus.Found, offset, scan.Length, ModbusFrameFormat.Rtu);
        }

        return (FrameStatus.NotModbus, 0, 0, ModbusFrameFormat.Unknown);
    }

    /// <summary>
    /// 扫描 RTU 帧：先按功能码推导候选长度校验 CRC，再按需穷举所有可能长度。
    /// </summary>
    private static (FrameStatus Status, int Length) ScanRtu(ReadOnlySpan<byte> buffer, int offset, bool exhaustive)
    {
        var count = buffer.Length - offset;
        if (count < 4) return (FrameStatus.NeedMoreData, 0);

        // 从站地址只能是 0–247。
        if (buffer[offset] > 247) return (FrameStatus.NotModbus, 0);

        var functionCode = buffer[offset + 1];
        var hasLongerCandidate = false;
        foreach (var candidate in RtuCandidateLengths(functionCode, buffer, offset))
        {
            if (candidate > count)
            {
                // 该候选长度尚未收全，仍有可能是完整帧。
                hasLongerCandidate = true;
                continue;
            }

            if (CrcMatches(buffer, offset, candidate)) return (FrameStatus.Found, candidate);
        }

        if (hasLongerCandidate) return (FrameStatus.NeedMoreData, 0);

        if (exhaustive)
        {
            var max = Math.Min(count, MaxRtuFrameLength);
            for (var candidate = 4; candidate <= max; candidate++)
            {
                if (CrcMatches(buffer, offset, candidate)) return (FrameStatus.Found, candidate);
            }
        }

        // 候选长度都已齐备却校验不通过，说明这一帧已损坏，可跳过后重新同步。
        return count >= MaxRtuFrameLength ? (FrameStatus.NotModbus, 0) : (FrameStatus.Broken, 0);
    }

    /// <summary>按功能码推导可能的 RTU 帧长度。</summary>
    private static List<int> RtuCandidateLengths(byte functionCode, ReadOnlySpan<byte> buffer, int offset)
    {
        var count = buffer.Length - offset;
        var result = new List<int>(3);

        // 异常响应：地址 + 功能码|0x80 + 异常码 + CRC(2) = 5。
        if ((functionCode & 0x80) != 0)
        {
            result.Add(5);
            return result;
        }

        switch (functionCode)
        {
            case 0x01:
            case 0x02:
            case 0x03:
            case 0x04:
                // 请求：地址 + 功能码 + 起始地址(2) + 数量(2) + CRC(2) = 8
                result.Add(8);
                // 响应：地址 + 功能码 + 字节数(1) + 数据(N) + CRC(2)
                if (count > 2)
                {
                    var byteCount = buffer[offset + 2];
                    if (byteCount <= 250) result.Add(3 + byteCount + 2);
                }
                break;

            case 0x0F:  // 写多个线圈
                result.Add(8);
                if (count > 6)
                {
                    var byteCount = buffer[offset + 6];
                    if (byteCount <= 250) result.Add(9 + byteCount);
                }
                break;

            case 0x10:  // 写多个寄存器
                result.Add(8);
                if (count > 6)
                {
                    var byteCount = buffer[offset + 6];
                    if (byteCount <= 250) result.Add(9 + byteCount);
                }
                break;

            case 0x14:  // 读 FIFO 队列计数
                result.Add(6);
                break;

            case 0x17:  // 读从站标识
            case 0x18:  // 读文件记录
            case 0x2B:  // 读设备标识
                if (count > 2)
                {
                    var byteCount = buffer[offset + 2];
                    if (byteCount <= 250) result.Add(3 + byteCount + 2);
                }
                break;

            default:
                result.Add(8);
                break;
        }

        return result;
    }

    private static bool CrcMatches(ReadOnlySpan<byte> buffer, int offset, int length)
    {
        var crc = ComputeCrc16(buffer.Slice(offset, length - 2));
        return buffer[offset + length - 2] == (byte)(crc & 0xFF)
            && buffer[offset + length - 1] == (byte)(crc >> 8);
    }

    /// <summary>读取一个完整的 MBAP 帧（TCP 格式）。</summary>
    private static bool TryReadTcp(ReadOnlySpan<byte> buffer, int offset, out int frameLength)
    {
        frameLength = 0;
        var count = buffer.Length - offset;
        if (count < TcpHeaderLength) return false;

        // 协议标识必须为 0。
        if (buffer[offset + 2] != 0 || buffer[offset + 3] != 0) return false;

        var length = (buffer[offset + 4] << 8) | buffer[offset + 5];
        if (length < 2 || length > MaxTcpPduLength) return false;

        var total = 6 + length;
        if (count < total) return false;

        frameLength = total;
        return true;
    }

    /// <summary>缓冲区头部是否像是一个尚未收全的 MBAP 帧。</summary>
    private static bool LooksLikeTcp(ReadOnlySpan<byte> buffer, int offset)
    {
        var count = buffer.Length - offset;
        if (count < TcpHeaderLength) return false;
        if (buffer[offset + 2] != 0 || buffer[offset + 3] != 0) return false;
        var length = (buffer[offset + 4] << 8) | buffer[offset + 5];
        return length >= 2 && length <= MaxTcpPduLength;
    }

    /// <summary>解析一个完整的 Modbus TCP（MBAP）帧，返回帧长、从站地址与 PDU 起始位置。</summary>
    public static bool TryParseTcpFrame(ReadOnlySpan<byte> data, out int length, out byte unitId, out int pduOffset)
    {
        length = 0;
        unitId = 0;
        pduOffset = 0;
        if (!TryReadTcp(data, 0, out length)) return false;
        unitId = data[6];
        pduOffset = TcpHeaderLength;
        return true;
    }

    /// <summary>解析一个完整的 Modbus RTU 帧（CRC 校验通过），返回帧长、从站地址与 PDU 起始位置。</summary>
    public static bool TryParseRtuFrame(ReadOnlySpan<byte> data, out int length, out byte unitId, out int pduOffset)
    {
        length = 0;
        unitId = 0;
        pduOffset = 0;
        var scan = ScanRtu(data, 0, exhaustive: true);
        if (scan.Status != FrameStatus.Found) return false;
        length = scan.Length;
        unitId = data[0];
        pduOffset = 1;
        return true;
    }
}
