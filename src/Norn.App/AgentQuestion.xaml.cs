using Microsoft.UI.Xaml.Controls;
using Norn.Agent;

namespace Norn.App;

/// <summary>What the dialog says when an agent wants to delete tasks.</summary>
public sealed partial class AgentQuestion : UserControl
{
    public AgentQuestion(AgentConfirmation request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Message = request.Message;
        Tasks = request.Tasks.Select(t => new AgentQuestionTask(t.Title, t.Detail)).ToList();
        InitializeComponent();
    }

    public string Message { get; }

    public List<AgentQuestionTask> Tasks { get; }
}

/// <summary>A row of the dialog. The app's own type, since XAML can't list those of a library that doesn't know WinRT.</summary>
public sealed partial class AgentQuestionTask(string title, string detail)
{
    public string Title { get; } = title;

    public string Detail { get; } = detail;
}
