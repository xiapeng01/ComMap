using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using ComMap.Models;
using ComMap.ViewModels;
using ModelContextProtocol.Server;

namespace ComMap.Services;

/// <summary>
/// 暴露给第三方模型的 MCP 工具。
///
/// 读取类工具随时可用，可访问应用的全部内容：帧历史、系统/错误/提示日志、端点配置、
/// 应用设置、监视区显示状态、已写回的解析摘要、Modbus 单帧解析。
///
/// 写入类工具分两类：
/// · 影响链路行为的写操作（改端点参数、改转发方向、开关格式转换、停止转发）——
///   转发运行期间默认拒绝，避免半路改参数或打断正在进行的通信造成异常；
///   其中「停止转发」需显式 confirm=true 才允许执行。
/// · 只影响显示或缓存的写操作（写回解析摘要、改文本编码、清空日志与帧历史）——
///   随时可用，其中清空属破坏性操作，需显式 confirm=true。
/// </summary>
[McpServerToolType]
public sealed class ComMapMcpTools
{
    // ==================== 读取类：随时可用 ====================

    [McpServerTool, Description("分页读取 ComMap 监视到的全部收发帧（不受 UI 采样限制），供模型逐帧解析。按序号升序返回，用 afterSequence 游标遍历下一页。")]
    public static string GetFrames(
        [Description("本页返回的帧数量，范围 1-1000，默认 200")] int count = 200,
        [Description("只返回序号大于该值的帧；0 表示从头开始。把上一页最后一个 sequence 传进来即可翻页")] long afterSequence = 0,
        [Description("方向过滤：all（默认）/ 1→2 / 2→1")] string direction = "all",
        [Description("是否附带模型此前写回的解析摘要")] bool includeSummary = false)
    {
        count = Math.Clamp(count, 1, 1000);
        var frames = App.Log.GetFrames(afterSequence, count).Where(e => e.HasData);
        if (!string.IsNullOrWhiteSpace(direction) && !direction.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            frames = frames.Where(e => MatchesDirection(e.Direction, direction));
        }

        var result = frames.Select(e => new
        {
            sequence = e.Sequence,
            time = e.Timestamp.ToString("HH:mm:ss.fff"),
            direction = DirectionLabel(e.Direction),
            source = e.Source,
            text = SafeText(e.Data),
            hex = LogFormatter.ToHex(e.Data),
            bytes = e.Data.Length,
            note = e.Note,
            summary = includeSummary && App.Log.Summaries.TryGetValue(e.Sequence, out var s) ? s : null
        });
        return JsonSerializer.Serialize(result);
    }

    [McpServerTool, Description("读取系统 / 错误 / 提示类日志行（转发启停、参数变更、格式转换等非数据帧记录），按序号升序返回，用 afterSequence 翻页。")]
    public static string GetLogs(
        [Description("本页返回的条数，范围 1-1000，默认 200")] int count = 200,
        [Description("只返回序号大于该值的记录；0 表示从头开始")] long afterSequence = 0)
    {
        count = Math.Clamp(count, 1, 1000);
        var entries = App.Log.GetNotices(afterSequence, count).Select(e => new
        {
            sequence = e.Sequence,
            time = e.Timestamp.ToString("HH:mm:ss.fff"),
            kind = e.Direction.ToString(),
            source = e.Source,
            message = e.Message
        });
        return JsonSerializer.Serialize(entries);
    }

    [McpServerTool, Description("查询 ComMap 的转发运行状态与累计统计。")]
    public static string GetStatus()
    {
        var f = App.Forwarder;
        var main = App.MainViewModel;
        return JsonSerializer.Serialize(new
        {
            running = f.IsRunning,
            version = App.VersionText,
            uptimeSeconds = f.StartedAt is { } start ? (long)(DateTime.Now - start).TotalSeconds : 0,
            endpointA = new { name = f.EndpointAName, status = f.EndpointAStatus, connected = f.EndpointAConnected },
            endpointB = new { name = f.EndpointBName, status = f.EndpointBStatus, connected = f.EndpointBConnected },
            bytesAToB = f.BytesAToB,
            bytesBToA = f.BytesBToA,
            packetsAToB = f.PacketsAToB,
            packetsBToA = f.PacketsBToA,
            errors = f.ErrorCount,
            frameHistoryCount = App.Log.FrameCount,
            textEncoding = TextEncodings.Label(App.Settings.TextEncoding),
            forwardAToB = main?.ForwardAToB ?? f.ForwardAToB,
            forwardBToA = main?.ForwardBToA ?? f.ForwardBToA,
            modbusConversion = App.Settings.ModbusConversion,
            modbusFormatA = f.ModbusFormatA,
            modbusFormatB = f.ModbusFormatB,
            convertedFrames = f.ConvertedFrames,
            mcpUrl = App.Settings.McpUrl,
            monitorLines = main?.Monitor.CountText
        });
    }

    [McpServerTool, Description("读取对象 1 / 对象 2 的完整通讯参数与当前连接状态。config 字段可直接用于 set_endpoints。")]
    public static string GetEndpoints()
    {
        var main = App.MainViewModel;
        var f = App.Forwarder;
        return JsonSerializer.Serialize(new
        {
            endpointA = new
            {
                name = f.EndpointAName,
                status = f.EndpointAStatus,
                connected = f.EndpointAConnected,
                config = main is null ? null : Describe(main.EndpointA.ToData())
            },
            endpointB = new
            {
                name = f.EndpointBName,
                status = f.EndpointBStatus,
                connected = f.EndpointBConnected,
                config = main is null ? null : Describe(main.EndpointB.ToData())
            },
            editable = main?.IsEndpointEditable ?? false
        });
    }

    [McpServerTool, Description("读取应用设置：日志颜色、文本编码、MCP 地址、RTU⇄TCP 转换开关、上次保存的端点参数。MCP 地址需在界面修改（改动会重启服务并中断自身连接）。")]
    public static string GetSettings()
    {
        var s = App.Settings;
        return JsonSerializer.Serialize(new
        {
            color1 = s.Color1,
            color2 = s.Color2,
            textEncoding = s.TextEncoding.ToString(),
            textEncodingLabel = TextEncodings.Label(s.TextEncoding),
            mcpEnabled = s.McpEnabled,
            mcpUrl = s.McpUrl,
            modbusConversion = s.ModbusConversion,
            endpointSnapshot = new { a = Describe(s.EndpointA), b = Describe(s.EndpointB) }
        });
    }

    [McpServerTool, Description("读取通信监视器当前显示状态：显示模式、协议解析、编码、过滤条件、是否暂停与行数。")]
    public static string GetMonitor()
    {
        var m = App.MainViewModel?.Monitor;
        return JsonSerializer.Serialize(new
        {
            displayMode = m?.DisplayMode.ToString(),
            protocol = m?.Protocol.ToString(),
            encoding = m?.Encoding.ToString(),
            filterText = m?.FilterText ?? string.Empty,
            paused = m?.IsPaused ?? false,
            followLatest = m?.FollowLatest ?? true,
            lines = m?.CountText ?? "0 行",
            color1 = m?.Color1Hex,
            color2 = m?.Color2Hex
        });
    }

    [McpServerTool, Description("读取已写回监控区的解析摘要列表（帧序号 + 摘要），按写入顺序返回，用 afterSequence 翻页。")]
    public static string GetSummaries(
        [Description("本页返回的条数，范围 1-1000，默认 200")] int count = 200,
        [Description("只返回帧序号大于该值的摘要；0 表示从头开始")] long afterSequence = 0)
    {
        count = Math.Clamp(count, 1, 1000);
        var list = App.Log.GetSummaryList(afterSequence, count)
            .Select(s => new { sequence = s.Sequence, summary = s.Summary });
        return JsonSerializer.Serialize(list);
    }

    [McpServerTool, Description("解析一帧 Modbus 数据：自动识别 RTU / TCP 封装，校验 CRC16 并解码功能码、地址、数量与寄存器值。传 sequence（get_frames 的帧序号）或 hex（字节串）二选一。")]
    public static string ParseFrame(
        [Description("帧序号，来自 get_frames 的 sequence")] long sequence = 0,
        [Description("十六进制字节串，例如 01 03 00 64 00 01 C5 D5")] string hex = "")
    {
        byte[] data;
        if (sequence > 0)
        {
            var frame = App.Log.GetFrame(sequence);
            if (frame is null) return $"失败：找不到序号 {sequence} 对应的帧，可能已超出帧历史容量。";
            data = frame.Data;
        }
        else if (!string.IsNullOrWhiteSpace(hex))
        {
            if (!TryParseHex(hex, out data)) return "失败：hex 不是合法的十六进制字节串。";
        }
        else
        {
            return "失败：请提供 sequence 或 hex 其中之一。";
        }

        var info = ModbusFrameParser.Parse(data);
        return JsonSerializer.Serialize(new
        {
            format = info.Format,
            recognized = info.Recognized,
            unitId = info.UnitId,
            transactionId = info.TransactionId,
            frameLength = info.FrameLength,
            functionCode = info.FunctionCode,
            functionName = info.FunctionName,
            crcValid = info.CrcValid,
            pduHex = info.PduHex,
            fields = info.Fields,
            summary = info.Summary
        });
    }

    // ==================== 写入类：只影响显示 / 缓存 ====================

    [McpServerTool, Description("把模型对某一帧的解析结果写回 ComMap 监控区，显示在该帧后面。sequence 来自 get_frames 返回的序号。只影响显示，不影响链路，随时可用。")]
    public static string SubmitFrameSummary(
        [Description("帧序号，来自 get_frames 的 sequence")] long sequence,
        [Description("简短的解析结果与说明，建议不超过 200 字")] string summary)
    {
        if (sequence <= 0) return "失败：sequence 必须大于 0。";
        if (string.IsNullOrWhiteSpace(summary)) return "失败：summary 不能为空。";

        if (!App.Log.HasFrame(sequence))
            return $"失败：找不到序号 {sequence} 对应的帧，可能已超出帧历史容量（20 万帧）。";

        App.Log.SetSummary(sequence, summary.Trim());
        return $"成功：已把解析摘要写入帧 {sequence}。";
    }

    [McpServerTool, Description("切换监控区文本解码所用的字符编码（只影响显示，不影响链路，随时可用）。可选：Utf8 / Ascii / Latin1 / Gbk / Gb18030 / Big5 / Utf16Le / Utf16Be。")]
    public static async Task<string> SetTextEncoding(
        [Description("编码名称，如 Utf8、Gbk、Latin1")] string encoding)
    {
        if (!Enum.TryParse<TextEncodingKind>(encoding?.Trim(), ignoreCase: true, out var kind))
        {
            return $"失败：未知编码 {encoding}。可选值：{string.Join("、", TextEncodings.Options.Select(o => o.Kind))}。";
        }

        var main = App.MainViewModel;
        if (main is null) return "失败：主窗口尚未初始化。";
        await main.Monitor.RequestEncodingFromMcpAsync(kind).ConfigureAwait(false);
        return $"成功：监控区文本编码已切换为 {TextEncodings.Label(kind)}。";
    }

    [McpServerTool, Description("清空监控区日志与帧历史（破坏性操作，需显式 confirm=true）。会丢失全部帧与已写回的解析摘要，不影响链路本身。")]
    public static async Task<string> ClearLogs(
        [Description("确认清空；必须为 true 才会执行")] bool confirm = false)
    {
        if (!confirm) return "失败：清空日志与帧历史属破坏性操作，请显式传入 confirm=true。";
        var main = App.MainViewModel;
        if (main is null) return "失败：主窗口尚未初始化。";
        await main.Monitor.RequestClearLogsFromMcpAsync().ConfigureAwait(false);
        return "成功：已清空监控区日志、帧历史与解析摘要。";
    }

    // ==================== 写入类：影响链路行为（运行时受保护）====================

    [McpServerTool, Description("修改对象 1 / 对象 2 的通讯参数。参数为 JSON：{\"a\":{\"kind\":\"TcpClient\",\"host\":\"127.0.0.1\",\"port\":\"5020\"},\"b\":{\"serialPortName\":\"COM47\"}}，只写要改的字段，其余保持原值。转发运行期间禁止修改（界面同样已锁定），请先停止转发。")]
    public static string SetEndpoints(
        [Description("端点参数 JSON，含 a / b 两个对象，字段名见 get_endpoints 的 config")] string endpointJson)
    {
        var guard = RejectWhenRunning("修改端点通讯参数");
        if (guard is not null) return guard;

        var main = App.MainViewModel;
        if (main is null) return "失败：主窗口尚未初始化。";
        if (!main.IsEndpointEditable) return "失败：转发正在启动，不能修改端点通讯参数，请稍后再试。";
        if (string.IsNullOrWhiteSpace(endpointJson)) return "失败：endpointJson 不能为空。";

        try
        {
            using var document = JsonDocument.Parse(endpointJson);
            var root = document.RootElement;
            var currentA = main.EndpointA.ToData();
            var currentB = main.EndpointB.ToData();
            var changed = new List<string>();
            var hasEndpointSection = false;

            if (root.TryGetProperty("a", out var a) && a.ValueKind == JsonValueKind.Object)
            {
                hasEndpointSection = true;
                changed.AddRange(Merge(currentA, a, "对象 1"));
            }
            if (root.TryGetProperty("b", out var b) && b.ValueKind == JsonValueKind.Object)
            {
                hasEndpointSection = true;
                changed.AddRange(Merge(currentB, b, "对象 2"));
            }

            if (!hasEndpointSection) return "失败：JSON 中没有可识别的端点字段（应为 a / b）。";
            if (changed.Count == 0) return "成功：给出的端点参数与当前设置完全一致，未做修改。";

            OnUi(() =>
            {
                main.ApplyEndpointData(currentA, currentB);
                main.SaveEndpointSettings();
            });

            return $"成功：已更新 {string.Join("、", changed)}。";
        }
        catch (JsonException ex)
        {
            return $"失败：endpointJson 不是合法 JSON（{ex.Message}）。";
        }
        catch (Exception ex)
        {
            return $"失败：{ex.Message}";
        }
    }

    [McpServerTool, Description("设置转发方向：是否允许对象 1 → 对象 2、对象 2 → 对象 1。转发运行期间禁止修改（会打断正在进行的通信），请先停止转发。")]
    public static string SetDirections(
        [Description("是否允许对象 1 → 对象 2")] bool forwardAToB,
        [Description("是否允许对象 2 → 对象 1")] bool forwardBToA)
    {
        var guard = RejectWhenRunning("修改转发方向");
        if (guard is not null) return guard;

        var main = App.MainViewModel;
        if (main is null) return "失败：主窗口尚未初始化。";
        if (!main.IsEndpointEditable) return "失败：转发正在启动，不能修改转发方向，请稍后再试。";

        OnUi(() => main.SetForwardDirections(forwardAToB, forwardBToA));
        return $"成功：转发方向已设为 1→2={forwardAToB}，2→1={forwardBToA}。";
    }

    [McpServerTool, Description("开关 Modbus RTU ⇄ TCP 自动格式转换（收到 RTU 帧而对端为 TCP 时转成 TCP，反之亦然）。转发运行期间禁止修改（会改变链路行为），请先停止转发。")]
    public static string SetModbusConversion(
        [Description("true 开启自动格式转换，false 关闭")] bool enabled)
    {
        var guard = RejectWhenRunning("切换 RTU/TCP 格式转换");
        if (guard is not null) return guard;

        var main = App.MainViewModel;
        if (main is null) return "失败：主窗口尚未初始化。";
        if (!main.IsEndpointEditable) return "失败：转发正在启动，不能切换 RTU/TCP 格式转换，请稍后再试。";

        OnUi(() => main.ModbusConversionEnabled = enabled);
        return $"成功：RTU ⇄ TCP 自动转换已{(enabled ? "开启" : "关闭")}。";
    }

    [McpServerTool, Description("启动转发（仅在已停止时可用；已在运行则直接返回当前状态）。")]
    public static async Task<string> StartForwarding()
    {
        var main = App.MainViewModel;
        if (main is null) return "失败：主窗口尚未初始化。";
        if (App.Forwarder.IsRunning) return "当前转发已在运行，无需重复启动。";

        await main.StartForwardingFromMcpAsync().ConfigureAwait(false);

        return App.Forwarder.IsRunning
            ? $"成功：转发已启动（{App.Forwarder.EndpointAName} ⇄ {App.Forwarder.EndpointBName}）。"
            : $"失败：转发启动未成功{(string.IsNullOrEmpty(main.ErrorMessage) ? "" : "：" + main.ErrorMessage)}。";
    }

    [McpServerTool, Description("停止转发。会中断链路并关闭端口，属于可能造成异常的操作：转发运行中需显式 confirm=true 才能执行，请优先让用户在界面手动停止。")]
    public static async Task<string> StopForwarding(
        [Description("确认停止；转发运行中时必须为 true 才会执行")] bool confirm = false)
    {
        var main = App.MainViewModel;
        if (main is null) return "失败：主窗口尚未初始化。";
        if (!App.Forwarder.IsRunning) return "当前转发未在运行，无需停止。";
        if (!confirm)
            return "失败：停止转发会中断链路并关闭端口，请显式传入 confirm=true；更稳妥的做法是请用户在界面手动停止。";

        await main.StopForwardingFromMcpAsync().ConfigureAwait(false);

        return App.Forwarder.IsRunning
            ? "失败：转发仍在运行，未能停止。"
            : "成功：转发已停止。";
    }

    // ==================== 内部辅助 ====================

    /// <summary>转发运行中时拒绝改变链路行为的写操作。</summary>
    private static string? RejectWhenRunning(string action)
    {
        if (!App.Forwarder.IsRunning) return null;
        return $"失败：转发正在运行，不能{action}。运行中改变链路行为可能造成异常" +
               "（半路改参数、方向或格式转换会打断正在进行的通信），请先在界面停止转发后再试。";
    }

    private static void OnUi(Action action)
    {
        var dispatcher = App.UiDispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.Invoke(action);
    }

    /// <summary>把 JSON 中给出的字段合并进端点参数，返回变更说明。</summary>
    private static List<string> Merge(EndpointData target, JsonElement source, string label)
    {
        var changed = new List<string>();
        foreach (var property in source.EnumerateObject())
        {
            var info = typeof(EndpointData)
                .GetProperty(property.Name, BindingFlags.IgnoreCase | BindingFlags.Public | BindingFlags.Instance);
            if (info is null || !info.CanWrite) continue;

            if (info.PropertyType == typeof(EndpointKind))
            {
                if (!Enum.TryParse<EndpointKind>(ReadString(property.Value), ignoreCase: true, out var kind)) continue;
                if (target.Kind == kind) continue;
                target.Kind = kind;
                changed.Add($"{label}.{info.Name}={kind}");
                continue;
            }

            var text = ReadString(property.Value);
            if (string.IsNullOrWhiteSpace(text)) continue;
            if ((info.GetValue(target) as string) == text) continue;
            info.SetValue(target, text);
            changed.Add($"{label}.{info.Name}={text}");
        }

        return changed;
    }

    private static string ReadString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? string.Empty,
        JsonValueKind.Number => value.ToString(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => string.Empty
    };

    /// <summary>把端点参数转成便于模型阅读 / 回填的 JSON（枚举用名称）。</summary>
    private static object Describe(EndpointData data) => new
    {
        kind = data.Kind.ToString(),
        serialPortName = data.SerialPortName,
        baudRate = data.BaudRate,
        dataBits = data.DataBits,
        parity = data.Parity,
        stopBits = data.StopBits,
        host = data.Host,
        port = data.Port,
        localAddress = data.LocalAddress,
        localPort = data.LocalPort,
        remoteHost = data.RemoteHost,
        remotePort = data.RemotePort
    };

    private static bool TryParseHex(string hex, out byte[] data)
    {
        data = [];
        var tokens = hex.Split(new[] { ' ', ',', ';', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return false;

        var bytes = new byte[tokens.Length];
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i].Trim();
            if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) token = token[2..];
            if (!byte.TryParse(token, System.Globalization.NumberStyles.HexNumber, null, out bytes[i])) return false;
        }

        data = bytes;
        return true;
    }

    private static bool MatchesDirection(LogDirection direction, string filter)
    {
        var value = filter.Trim();
        if (value.Equals("1→2", StringComparison.OrdinalIgnoreCase)
            || value.Equals("a→b", StringComparison.OrdinalIgnoreCase)
            || value.Equals("atob", StringComparison.OrdinalIgnoreCase))
        {
            return direction == LogDirection.AToB;
        }

        if (value.Equals("2→1", StringComparison.OrdinalIgnoreCase)
            || value.Equals("b→a", StringComparison.OrdinalIgnoreCase)
            || value.Equals("btoa", StringComparison.OrdinalIgnoreCase))
        {
            return direction == LogDirection.BToA;
        }

        return true;
    }

    private static string DirectionLabel(LogDirection direction) => direction switch
    {
        LogDirection.AToB => "1→2",
        LogDirection.BToA => "2→1",
        _ => direction.ToString()
    };

    /// <summary>按监控区当前选择的编码解码文本，与界面显示保持一致。</summary>
    private static string SafeText(byte[] data)
    {
        var text = LogFormatter.ToText(data, App.Settings.TextEncoding);
        return text.Length <= 1000 ? text : $"{text[..1000]}…";
    }
}
