namespace Norn.Agent;

/// <summary>
/// Asks the user to allow an agent's destructive or bulk change (design: "Huginn", safety rules:
/// confirmation tier). The app shows a dialog that Norn words. All that comes from the agent is its
/// name and, for tasks it wants to add, their titles, which are only ever lines in the list of tasks:
/// a model can't word its way past the question.
/// </summary>
public interface IAgentConfirmer
{
    /// <summary>
    /// Shows the request and waits for the user. True if they allowed it, false if they didn't.
    /// </summary>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled (no answer in time, or the agent gave
    /// up): the request has been withdrawn from the screen.
    /// </exception>
    Task<bool> ConfirmAsync(AgentConfirmation request, CancellationToken cancellationToken);
}

/// <summary>What an agent wants to do, in Norn's words.</summary>
/// <param name="Client">The agent, as it named itself ("Claude Code").</param>
/// <param name="Title">"Delete 3 tasks?"</param>
/// <param name="Message">What will happen: "Claude Code wants to delete these tasks, here and on the server…"</param>
/// <param name="Tasks">One line per task: "“Buy milk” · Personal · with 2 subtasks". A subtask to be added is indented under its parent.</param>
/// <param name="Action">The button that allows it: "Delete 3 tasks".</param>
public sealed record AgentConfirmation(string Client, string Title, string Message, IReadOnlyList<string> Tasks, string Action);
