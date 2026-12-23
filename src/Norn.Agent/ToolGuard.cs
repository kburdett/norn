using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using Norn.Data;

namespace Norn.Agent;

/// <summary>
/// Wraps every tool call. The agent sees a refusal's message, because it's written to be acted on;
/// anything else is logged and answered without details, which could include task content.
/// </summary>
internal static class ToolGuard
{
    /// <summary>What the agent is told when a read fails.</summary>
    public const string ReadFailed = "Norn couldn't read your tasks just now. The details are in Norn's log.";

    /// <summary>What the agent is told when a change fails.</summary>
    public const string WriteFailed = "Norn couldn't save that change. The details are in Norn's log.";

    /// <summary>
    /// Runs <paramref name="call"/> and logs how it went. Refusals are <see cref="McpException"/>
    /// (Huginn's own), <see cref="StoreRefusalException"/>, and <see cref="ObjectDisposedException"/>:
    /// the app's writer has closed because Norn is quitting.
    /// </summary>
    /// <param name="failure">What to tell the agent if the call fails, rather than being refused.</param>
    public static async Task<T> RunAsync<T>(ILogger logger, string tool, string failure, Func<Task<T>> call)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (McpException)
        {
            logger.ToolRefused(tool);
            throw;
        }
        catch (Exception e) when (e is StoreRefusalException or ObjectDisposedException)
        {
            logger.ToolRefused(tool);
            throw new McpException(e.Message, e);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.ToolFailed(tool, e);
            throw new McpException(failure, e);
        }
        finally
        {
            long milliseconds = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            logger.ToolCalled(tool, milliseconds);
        }
    }

    /// <summary>As <see cref="RunAsync"/>, for a call that doesn't wait: its task is complete when it returns, so this never blocks on one.</summary>
    public static T Run<T>(ILogger logger, string tool, string failure, Func<T> call) =>
        RunAsync(logger, tool, failure, () => Task.FromResult(call())).GetAwaiter().GetResult();
}
