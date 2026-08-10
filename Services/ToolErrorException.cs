namespace RimworldDataServer.Services;

public sealed class ToolErrorException : Exception
{
    public ToolErrorException(
        string code,
        string message,
        object? details = null,
        IEnumerable<ToolErrorHint>? hints = null)
        : base(message)
    {
        Code = code;
        DetailsPayload = details;
        Hints = hints?.ToArray() ?? Array.Empty<ToolErrorHint>();
    }

    public string Code { get; }
    public object? DetailsPayload { get; }
    public IReadOnlyList<ToolErrorHint> Hints { get; }
}

/// <summary>
/// 补救建议。Arguments 为「建议重试时携带的参数」；无建议参数（如仅提示改用其它工具）时可省略，避免冗余输出。
/// </summary>
public sealed record ToolErrorHint(
    string Tool,
    object? Arguments = null,
    string? Reason = null);
