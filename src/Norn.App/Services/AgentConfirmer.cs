using Microsoft.UI.Dispatching;
using Norn.Agent;

namespace Norn.App.Services;

/// <summary>
/// Huginn's way to ask the user (design: "Huginn", safety rules): the main window's dialog, on
/// the UI thread. With no window (Norn closing), the answer is no.
/// </summary>
internal sealed class AgentConfirmer(DispatcherQueue ui, Func<MainWindow?> window) : IAgentConfirmer
{
    public async Task<bool> ConfirmAsync(AgentConfirmation request, CancellationToken cancellationToken)
    {
        TaskCompletionSource<bool> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration cancel = cancellationToken.Register(() => answer.TrySetCanceled(cancellationToken));
        bool queued = ui.Run(() =>
        {
            if (window() is not { } shown)
            {
                answer.TrySetResult(false);
                return;
            }
            _ = shown.ConfirmAgentAsync(request, cancellationToken).ContinueWith(asked =>
            {
                if (asked.IsCanceled) answer.TrySetCanceled(cancellationToken);
                else if (asked.Exception is { } e) answer.TrySetException(e.InnerExceptions);
                else answer.TrySetResult(asked.Result);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        });
        if (!queued) return false;
        return await answer.Task.ConfigureAwait(false);
    }
}
