using System.IO.Pipes;

namespace Norn.Mcp;

/// <summary>Carries an agent's messages to Norn, and Norn's back.</summary>
internal static class Relay
{
    /// <summary>How long replies already on their way get to arrive once the agent has closed its side.</summary>
    public static TimeSpan Patience { get; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Copies <paramref name="input"/> to the pipe and the pipe to <paramref name="output"/> until
    /// either side ends: for the agent's, a moment later (<see cref="Patience"/>).
    /// </summary>
    public static async Task RunAsync(Stream input, Stream output, PipeStream pipe, TimeProvider clock)
    {
        Task up = Task.Run(async () =>
        {
            await input.CopyToAsync(pipe).ConfigureAwait(false);
            if (OperatingSystem.IsWindows()) pipe.WaitForPipeDrain(); // norn-mcp is Windows only; its tests aren't
        });
        Task down = pipe.CopyToAsync(output);
        try
        {
            await Task.WhenAny(up, down).ConfigureAwait(false);
            if (up.IsCompleted) await down.WaitAsync(Patience, clock).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or IOException)
        {
            // Norn went away (quit, or agent access turned off), or the agent did.
        }
    }
}
