using System.Text;

namespace ComMap.Models;

/// <summary>监控区把字节流按文本显示时使用的字符编码。</summary>
public enum TextEncodingKind
{
    /// <summary>UTF-8，默认。</summary>
    Utf8,

    /// <summary>ASCII（7 位），高位字节显示为 ?。</summary>
    Ascii,

    /// <summary>ISO-8859-1 / Latin-1，每个字节对应一个字符。</summary>
    Latin1,

    /// <summary>简体中文 GBK / GB2312（代码页 936）。</summary>
    Gbk,

    /// <summary>简体中文 GB18030（代码页 54936），兼容 GBK 并支持更多汉字。</summary>
    Gb18030,

    /// <summary>繁体中文 Big5（代码页 950）。</summary>
    Big5,

    /// <summary>UTF-16 小端（含 BOM 标记）。</summary>
    Utf16Le,

    /// <summary>UTF-16 大端（含 BOM 标记）。</summary>
    Utf16Be
}

/// <summary>编码下拉框选项。</summary>
public sealed record TextEncodingOption(TextEncodingKind Kind, string Label, string Description)
{
    /// <summary>下拉框与无障碍读取时使用简短的编码名称。</summary>
    public override string ToString() => Label;
}

/// <summary>
/// 编码解析与选项定义。所有解码都使用「替换回退」，非法字节显示为 �，
/// 避免一帧里混入非文本字节时整行变成不可读的点号。
/// </summary>
public static class TextEncodings
{
    private static readonly Dictionary<TextEncodingKind, Encoding> Cache = new();

    static TextEncodings() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>下拉框选项，第一项为默认 UTF-8。</summary>
    public static readonly IReadOnlyList<TextEncodingOption> Options =
    [
        new(TextEncodingKind.Utf8, "UTF-8", "通用编码，默认选项"),
        new(TextEncodingKind.Ascii, "ASCII", "7 位英文，兼容多数单片机协议"),
        new(TextEncodingKind.Latin1, "Latin-1", "ISO-8859-1，西欧单字节"),
        new(TextEncodingKind.Gbk, "GBK / GB2312", "简体中文，代码页 936"),
        new(TextEncodingKind.Gb18030, "GB18030", "简体中文扩展，代码页 54936"),
        new(TextEncodingKind.Big5, "Big5", "繁体中文，代码页 950"),
        new(TextEncodingKind.Utf16Le, "UTF-16 LE", "Unicode 小端"),
        new(TextEncodingKind.Utf16Be, "UTF-16 BE", "Unicode 大端")
    ];

    /// <summary>取得指定编码的解码实例（带替换回退，线程安全，实例已缓存）。</summary>
    public static Encoding Resolve(TextEncodingKind kind)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(kind, out var cached)) return cached;
            var encoding = Create(kind);
            Cache[kind] = encoding;
            return encoding;
        }
    }

    /// <summary>取得编码显示名称。</summary>
    public static string Label(TextEncodingKind kind) =>
        Options.FirstOrDefault(o => o.Kind == kind)?.Label ?? kind.ToString();

    /// <summary>把字符串解析为编码枚举，无法识别时回退到 UTF-8。</summary>
    public static TextEncodingKind Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return TextEncodingKind.Utf8;
        if (Enum.TryParse<TextEncodingKind>(value.Trim(), ignoreCase: true, out var kind)) return kind;
        return TextEncodingKind.Utf8;
    }

    private static Encoding Create(TextEncodingKind kind) => kind switch
    {
        TextEncodingKind.Utf8 => new UTF8Encoding(false, false),
        TextEncodingKind.Ascii => Encoding.ASCII,
        TextEncodingKind.Latin1 => Encoding.Latin1,
        TextEncodingKind.Gbk => CodePage(936),
        TextEncodingKind.Gb18030 => CodePage(54936),
        TextEncodingKind.Big5 => CodePage(950),
        TextEncodingKind.Utf16Le => Encoding.Unicode,
        TextEncodingKind.Utf16Be => Encoding.BigEndianUnicode,
        _ => new UTF8Encoding(false, false)
    };

    private static Encoding CodePage(int codePage) =>
        Encoding.GetEncoding(codePage, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);
}
