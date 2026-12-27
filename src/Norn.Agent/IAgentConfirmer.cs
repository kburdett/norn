namespace Norn.Agent;

/// <summary>
/// Asks the user to allow an agent to delete tasks (design: "Huginn", safety rules: confirmation
/// tier). The app shows a dialog that Norn words, from its own data. All that comes from the agent is
/// its name: a model can't word its way past the question.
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
/// <param name="Tasks">The tasks named.</param>
/// <param name="Action">The button that allows it: "Delete 3 tasks".</param>
public sealed record AgentConfirmation(string Client, string Title, string Message, IReadOnlyList<AgentConfirmationTask> Tasks, string Action);

/// <summary>A task in the question.</summary>
/// <param name="Title">As the user wrote it, with any Markdown.</param>
/// <param name="Detail">"Personal · with 2 subtasks"</param>
public sealed record AgentConfirmationTask(string Title, string Detail);
