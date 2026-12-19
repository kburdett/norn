using Microsoft.UI.Dispatching;
using Norn.Agent;
using Norn.Data;

namespace Norn.App.Services;

/// <summary>
/// Huginn's way to change tasks: through the accounts service's writer, in turn with the UI's
/// edits and sync, then shown on the UI thread (which also asks for a sync to send the change).
/// </summary>
internal sealed class AgentWriter(AccountsService accounts, DispatcherQueue ui, Action changed) : IAgentWriter
{
    public async Task<T> WriteAsync<T>(Func<PimStore, T> write)
    {
        var result = await accounts.AgentWriteAsync(write).ConfigureAwait(false);
        ui.Run(changed);
        return result;
    }
}
