using System.Text;
using System.Text.Json;

namespace ComMap.Services;

/// <summary>
/// MCP（Model Context Protocol）流解析器：按行或按完整 JSON 对象提取 JSON-RPC 消息，
/// 并生成便于阅读的摘要。支持跨数据帧的半包消息。
/// </summary>
public sealed class McpStreamParser
{
    private const int MaxBuffer = 64 * 1024;
    private readonly List<byte> _buffer = new(1024);

    public IReadOnlyList<string> Push(ReadOnlySpan<byte> data)
    {
        var messages = new List<string>();
        foreach (var value in data)
        {
            _buffer.Add(value);
        }
        if (_buffer.Count > MaxBuffer) _buffer.Clear();

        while (true)
        {
            var newline = _buffer.IndexOf((byte)'\n');
            if (newline < 0) break;
            var line = _buffer.Take(newline).ToArray();
            _buffer.RemoveRange(0, newline + 1);
            AddMessage(line, messages);
        }

        while (TryExtractBalancedObject(out var json, out var consumed))
        {
            AddMessage(json, messages);
            _buffer.RemoveRange(0, consumed);
        }

        return messages;
    }

    public void Reset() => _buffer.Clear();

    private void AddMessage(byte[] bytes, ICollection<string> messages)
    {
        var text = Encoding.UTF8.GetString(bytes).Trim().TrimStart('\uFEFF');
        if (text.Length == 0) return;
        var summary = TrySummarize(text);
        if (summary is not null) messages.Add(summary);
    }

    private bool TryExtractBalancedObject(out byte[] json, out int consumed)
    {
        json = [];
        consumed = 0;
        if (_buffer.Count == 0 || _buffer[0] != (byte)'{') return false;

        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = 0; i < _buffer.Count; i++)
        {
            var value = _buffer[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (value == (byte)'\\') escaped = true;
                else if (value == (byte)'"') inString = false;
                continue;
            }

            if (value == (byte)'"') inString = true;
            else if (value == (byte)'{') depth++;
            else if (value == (byte)'}')
            {
                depth--;
                if (depth == 0)
                {
                    json = _buffer.Take(i + 1).ToArray();
                    consumed = i + 1;
                    return true;
                }
            }
        }
        return false;
    }

    private static string? TrySummarize(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return $"MCP JSON ({root.ValueKind})";

            string? method = null;
            string? id = null;
            string? result = null;
            string? error = null;
            string? parameters = null;

            if (root.TryGetProperty("method", out var methodNode)) method = methodNode.GetString();
            if (root.TryGetProperty("id", out var idNode)) id = idNode.ToString();
            if (root.TryGetProperty("result", out var resultNode)) result = Compact(resultNode.ToString());
            if (root.TryGetProperty("error", out var errorNode)) error = Compact(errorNode.ToString());
            if (root.TryGetProperty("params", out var paramsNode)) parameters = Compact(paramsNode.ToString());

            if (method is not null)
                return $"MCP {method}{(id is null ? " · 通知" : $" · id={id}")}" +
                       (parameters is null ? string.Empty : $" · params={parameters}");
            if (error is not null) return $"MCP 错误 · id={id} · {error}";
            if (result is not null) return $"MCP 响应 · id={id} · result={result}";
            return "MCP JSON-RPC 消息";
        }
        catch
        {
            return null;
        }
    }

    private static string Compact(string value)
    {
        value = value.Replace("\r", " ").Replace("\n", " ");
        return value.Length <= 100 ? value : $"{value[..100]}…";
    }
}
