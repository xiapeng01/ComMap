namespace ComMap.Models;

public enum ProtocolKind
{
    None,
    Mcp
}

public sealed record ProtocolOption(ProtocolKind Kind, string Label);
