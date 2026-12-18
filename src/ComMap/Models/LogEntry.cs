namespace ComMap.Models;

public sealed class LogEntry
{
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public LogDirection Direction { get; init; }
    public string Source { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public byte[] Data { get; init; } = [];
    public bool Truncated { get; init; }

    /// <summary>转换注记（如 RTU→TCP），为空表示未做格式转换。</summary>
    public string? Note { get; init; }

    /// <summary>日志自增序号，用作监控区行号。</summary>
    public long Sequence { get; set; }

    public int ByteCount => Data.Length;
    public bool HasData => Data.Length > 0;
}
