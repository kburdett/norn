namespace Norn.Data;

/// <summary>
/// The store won't make a change, for a reason the user (or an agent) can act on: a read-only
/// list, a conflict waiting, a task that's gone. The message says which, and is meant to be shown.
/// </summary>
public sealed class StoreRefusalException : InvalidOperationException
{
    public StoreRefusalException()
    {
    }

    public StoreRefusalException(string message)
        : base(message)
    {
    }

    public StoreRefusalException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
