using Microsoft.Extensions.Logging;

namespace Norn.Diagnostics;

/// <summary>The messages this library logs, source-generated (AOT-safe, no cost when the level is off).</summary>
internal static partial class DiagnosticsLog
{
    [LoggerMessage(Level = LogLevel.Debug, Message = "{Method} {Target} -> {Status} in {Milliseconds} ms")]
    public static partial void Request(this ILogger logger, string method, string target, int status, long milliseconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Method} {Target} failed after {Milliseconds} ms: {Error}")]
    public static partial void RequestFailed(this ILogger logger, string method, string target, long milliseconds, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Method} {Target} timed out after {Milliseconds} ms")]
    public static partial void RequestTimedOut(this ILogger logger, string method, string target, long milliseconds);
}
