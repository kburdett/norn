using Norn.Data;

namespace Norn.Agent;

/// <summary>
/// How Huginn changes tasks: through the app's own writer (design: "Huginn calls the same app
/// services as the UI"). The app runs each write on its writer connection, one at a time with
/// the UI's and sync's writes, then shows the change and asks for a sync to send it.
/// </summary>
public interface IAgentWriter
{
    /// <summary>Runs <paramref name="write"/> on the writer connection and returns its result.</summary>
    /// <remarks>Exceptions from <paramref name="write"/> reach the caller unchanged.</remarks>
    Task<T> WriteAsync<T>(Func<PimStore, T> write);
}
