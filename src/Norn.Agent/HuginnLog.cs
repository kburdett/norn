using Microsoft.Extensions.Logging;

namespace Norn.Agent;

/// <summary>
/// What Huginn logs: sessions and tool names, never arguments or results, which carry task
/// content (design: "Logging"). The activity feed is where agent actions are shown in full.
/// </summary>
internal static partial class HuginnLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Huginn listening for agents")]
    public static partial void Listening(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Huginn stopped")]
    public static partial void Stopped(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent session {Session} started")]
    public static partial void SessionStarted(this ILogger logger, int session);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent session {Session} ended ({Client})")]
    public static partial void SessionEnded(this ILogger logger, int session, string client);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent session {Session} failed")]
    public static partial void SessionFailed(this ILogger logger, int session, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Huginn couldn't accept a connection")]
    public static partial void AcceptFailed(this ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Agent called {Tool} in {Milliseconds} ms")]
    public static partial void ToolCalled(this ILogger logger, string tool, long milliseconds);

    // No reason: refusals quote what the agent asked for (a list's name, a UID).
    [LoggerMessage(Level = LogLevel.Information, Message = "Agent call to {Tool} refused")]
    public static partial void ToolRefused(this ILogger logger, string tool);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent call to {Tool} not allowed by the user")]
    public static partial void ToolDeclined(this ILogger logger, string tool);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent call to {Tool} failed")]
    public static partial void ToolFailed(this ILogger logger, string tool, Exception exception);
}
