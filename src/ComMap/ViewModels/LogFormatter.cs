using System.Text;
using ComMap.Models;

namespace ComMap.ViewModels;

public static class LogFormatter
{
    private const int MaxHexBytes = 256;

    /// <summary>按指定编码解码为可读文本；非法字节以 � 代替，控制字符转义显示。</summary>
    public static string ToText(byte[] data, TextEncodingKind kind)
    {
        if (data.Length == 0) return string.Empty;

        string text;
        try
        {
            text = TextEncodings.Resolve(kind).GetString(data);
        }
        catch
        {
            return Placeholder(data);
        }

        return Sanitize(text);
    }

    /// <summary>默认按 UTF-8 解码。</summary>
    public static string ToText(byte[] data) => ToText(data, TextEncodingKind.Utf8);

    public static string ToHex(byte[] data)
    {
        var count = Math.Min(data.Length, MaxHexBytes);
        var text = string.Join(' ', data.AsSpan(0, count).ToArray().Select(b => b.ToString("X2")));
        return data.Length > count ? $"{text} … (+{data.Length - count} 字节)" : text;
    }

    public static string Format(byte[] data, DisplayMode mode, TextEncodingKind kind) => mode switch
    {
        DisplayMode.Text => ToText(data, kind),
        DisplayMode.Hex => ToHex(data),
        _ => $"{ToText(data, kind)}   [{ToHex(data)}]"
    };

    public static string Format(byte[] data, DisplayMode mode) => Format(data, mode, TextEncodingKind.Utf8);

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes / 1024.0 / 1024.0:F2} MB"
    };

    /// <summary>把换行与控制字符转成可见字符，避免破坏监控区排版。</summary>
    private static string Sanitize(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    builder.Append(char.IsControl(ch) ? '.' : ch);
                    break;
            }
        }

        return builder.ToString();
    }

    /// <summary>解码彻底失败时的兜底：只保留可打印 ASCII。</summary>
    private static string Placeholder(byte[] data)
    {
        var builder = new StringBuilder(data.Length);
        foreach (var b in data)
            builder.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
        return builder.ToString();
    }
}
