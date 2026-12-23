using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using Norn.Agent;

[assembly: SupportedOSPlatform("windows")]

namespace Norn.Mcp;

/// <summary>
/// Connects an agent's stdio to the running Norn's MCP server, starting Norn in the background
/// first if it isn't running. Messages for the user go to stderr, which MCP clients log; stdout
/// carries only what Norn sends.
/// </summary>
internal static class Program
{
    private static async Task<int> Main()
    {
        try
        {
            return await RunAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The last line of defence: the agent's log gets a line saying why, not a bare crash.
        catch (Exception e)
#pragma warning restore CA1031
        {
            // With the type, because this build leaves the system's own messages out.
            return Fail($"Something went wrong, so it has to stop ({e.GetType().Name}: {e.Message}).");
        }
    }

    private static async Task<int> RunAsync()
    {
        string pipeName = HuginnPipe.NameFor(HuginnPipe.DefaultDatabase);
        NamedPipeClientStream? pipe = await TryConnectAsync(pipeName, TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        if (pipe is null)
        {
            string norn = Path.Combine(AppContext.BaseDirectory, "Norn.exe");
            if (IsNornRunning())
            {
                // Running, but not listening: agent access is switched off (it's off by default).
                pipe = await TryConnectAsync(pipeName, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                if (pipe is null) return Fail("Norn is running, but AI agent access is off. Turn it on in Norn's Settings, under AI agents.");
            }
            else if (!File.Exists(norn))
            {
                return Fail($"Norn isn't running, and norn-mcp can't find Norn.exe beside it ({AppContext.BaseDirectory}).");
            }
            else
            {
                // Through the shell, so Norn doesn't inherit norn-mcp's stdio: the agent holds the
                // other ends, and would never see them close while Norn runs on.
                using (Process.Start(new ProcessStartInfo(norn, "--background") { UseShellExecute = true }))
                {
                }
                // Norn starts in about a second; the rest is room for a slow, busy sign-in.
                pipe = await TryConnectAsync(pipeName, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                if (pipe is null) return Fail("Norn started, but AI agent access is off. Turn it on in Norn's Settings, under AI agents.");
            }
        }

        await using (pipe.ConfigureAwait(false))
        {
            await RelayAsync(pipe).ConfigureAwait(false);
        }
        return 0;
    }

    /// <summary>
    /// Copies stdin to the pipe and the pipe to stdout until either side ends. When the agent
    /// closes stdin, replies already on their way still get a moment to arrive.
    /// </summary>
    private static async Task RelayAsync(NamedPipeClientStream pipe)
    {
        Stream stdin = Console.OpenStandardInput();
        Stream stdout = Console.OpenStandardOutput();
        await using (stdin.ConfigureAwait(false))
        await using (stdout.ConfigureAwait(false))
        {
            Task up = Task.Run(async () =>
            {
                await stdin.CopyToAsync(pipe).ConfigureAwait(false);
                pipe.WaitForPipeDrain();
            });
            Task down = pipe.CopyToAsync(stdout);
            try
            {
                await Task.WhenAny(up, down).ConfigureAwait(false);
                if (up.IsCompleted) await down.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (Exception e) when (e is TimeoutException or IOException)
            {
                // Norn went away (quit, or agent access turned off), or the agent did.
            }
        }
    }

    private static async Task<NamedPipeClientStream?> TryConnectAsync(string pipeName, TimeSpan timeout)
    {
        NamedPipeClientStream pipe = new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync((int)timeout.TotalMilliseconds).ConfigureAwait(false);
            return pipe;
        }
        catch (Exception e) when (e is TimeoutException or IOException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    /// <summary>
    /// Whether any Norn is running, by name alone. Its path wouldn't settle it: one Norn runs per
    /// database wherever it's installed, so a copy from another folder may be the one to reach.
    /// </summary>
    private static bool IsNornRunning()
    {
        Process[] processes = Process.GetProcessesByName("Norn");
        foreach (Process process in processes) process.Dispose();
        return processes.Length > 0;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine("norn-mcp: " + message);
        return 1;
    }
}
