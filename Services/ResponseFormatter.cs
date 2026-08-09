using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RimworldDataServer.Services;

/// <summary>
/// Provides standardized JSON response formatting for all MCP server endpoints.
/// </summary>
public static class ResponseFormatter
{
    private static readonly JsonSerializerOptions DefaultOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string Success<T>(T data, double durationMs)
    {
        return JsonSerializer.Serialize(new { status = "ok", data, durationMs }, DefaultOptions);
    }

    public static string Success()
    {
        return JsonSerializer.Serialize(new { status = "ok" }, DefaultOptions);
    }

    public static string Error(string code, string message, object? details = null, IEnumerable<ToolErrorHint>? hints = null, double durationMs = 0)
    {
        var response = new
        {
            status = "error",
            message = message,
            details = details,
            error = new
            {
                code = code,
                message = message,
                details = details,
                hints = hints
            },
            durationMs = durationMs
        };

        return JsonSerializer.Serialize(response, DefaultOptions);
    }

    /// <summary>Execute an operation and return a formatted response, mapping exceptions to structured errors.</summary>
    public static string TryExecute<T>(Func<T> operation)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            return Success(operation(), stopwatch.Elapsed.TotalMilliseconds);
        }
        catch (ToolErrorException ex)
        {
            return Error(ex.Code, ex.Message, ex.DetailsPayload, ex.Hints, stopwatch.Elapsed.TotalMilliseconds);
        }
        catch (ArgumentException ex)
        {
            return Error("invalid_argument", "Invalid argument", ex.Message, durationMs: stopwatch.Elapsed.TotalMilliseconds);
        }
        catch (InvalidOperationException ex)
        {
            return Error("invalid_operation", "Invalid operation", ex.Message, durationMs: stopwatch.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            return Error("internal_error", "Internal error", ex.Message, durationMs: stopwatch.Elapsed.TotalMilliseconds);
        }
    }
}
