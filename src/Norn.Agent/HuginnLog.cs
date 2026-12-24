using System.Text;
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

    /// <summary>
    /// A session that ended on an error, logged like <see cref="ToolFailed(ILogger, string, Exception)"/>:
    /// a message from inside a session can quote what the agent sent.
    /// </summary>
    public static void SessionFailed(this ILogger logger, int session, Exception exception)
    {
        if (!logger.IsEnabled(LogLevel.Warning)) return;
        SessionFailed(logger, session, TypeChain(exception), exception.HResult, StackFrames(exception));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent session {Session} failed: {ExceptionType} (0x{HResult:X8})\n{StackTrace}")]
    private static partial void SessionFailed(ILogger logger, int session, string exceptionType, int hResult, string stackTrace);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Huginn couldn't accept a connection")]
    public static partial void AcceptFailed(this ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Huginn can't listen for agents, and stopped trying")]
    public static partial void ListenFailed(this ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Huginn is stopping with agent sessions still running: {Count}")]
    public static partial void SessionsOutlivedStop(this ILogger logger, int count);

    /// <summary>An error while ending sessions or closing the store, without its message, like <see cref="SessionFailed(ILogger, int, Exception)"/>.</summary>
    public static void StopFailed(this ILogger logger, Exception exception)
    {
        if (!logger.IsEnabled(LogLevel.Warning)) return;
        StopFailed(logger, TypeChain(exception), exception.HResult, StackFrames(exception));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Huginn had an error while stopping: {ExceptionType} (0x{HResult:X8})\n{StackTrace}")]
    private static partial void StopFailed(ILogger logger, string exceptionType, int hResult, string stackTrace);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Agent called {Tool} in {Milliseconds} ms")]
    public static partial void ToolCalled(this ILogger logger, string tool, long milliseconds);

    // No reason: refusals quote what the agent asked for (a list's name, a UID).
    [LoggerMessage(Level = LogLevel.Information, Message = "Agent call to {Tool} refused")]
    public static partial void ToolRefused(this ILogger logger, string tool);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent call to {Tool} not allowed by the user")]
    public static partial void ToolDeclined(this ILogger logger, string tool);

    /// <summary>
    /// Logs a failed call by what diagnoses it, without what could quote task content: the
    /// exception's type (and its inner exceptions' types), HResult and stack frames, but never a
    /// message (an ICS parser's or a refusal's message can quote a task's text).
    /// </summary>
    public static void ToolFailed(this ILogger logger, string tool, Exception exception)
    {
        if (!logger.IsEnabled(LogLevel.Warning)) return;
        ToolFailed(logger, tool, TypeChain(exception), exception.HResult, StackFrames(exception));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent call to {Tool} failed: {ExceptionType} (0x{HResult:X8})\n{StackTrace}")]
    private static partial void ToolFailed(ILogger logger, string tool, string exceptionType, int hResult, string stackTrace);

    /// <summary>"System.InvalidOperationException -> System.FormatException": the exception, then each inner one.</summary>
    internal static string TypeChain(Exception exception)
    {
        List<string> types = [];
        for (Exception? e = exception; e is not null; e = e.InnerException) types.Add(e.GetType().FullName ?? e.GetType().Name);
        return string.Join(" -> ", types);
    }

    /// <summary>The stack frames of the exception and each inner one (innermost first, as .NET prints them); no messages.</summary>
    internal static string StackFrames(Exception exception)
    {
        List<Exception> chain = [];
        for (Exception? e = exception; e is not null; e = e.InnerException) chain.Add(e);
        StringBuilder frames = new();
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            Exception e = chain[i];
            if (frames.Length > 0) frames.AppendLine().Append("--- end of inner ").Append(chain[i + 1].GetType().Name).AppendLine(" stack trace ---");
            frames.Append(e.StackTrace ?? "   (no stack trace)");
        }
        return frames.ToString();
    }
}
