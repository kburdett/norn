namespace Norn.Data;

/// <summary>
/// How an item here compares with the server's (<c>items.local_state</c>). SQL spells the values
/// out, so a query reads as it runs.
/// </summary>
public static class LocalStates
{
    /// <summary>The same as the server's, as far as Norn knows.</summary>
    public const string Clean = "clean";

    /// <summary>Created here; the server hasn't got it yet.</summary>
    public const string New = "new";

    /// <summary>Edited or moved here since the last sync.</summary>
    public const string Dirty = "dirty";

    /// <summary>Deleted here, and hidden; the server hasn't been told yet.</summary>
    public const string Deleted = "deleted";

    /// <summary>Changed on both sides in a way that needs a decision.</summary>
    public const string Conflict = "conflict";
}
