namespace Norn.Compat.Tests;

/// <summary>A server in <c>tests/compat/compose.yaml</c>, and what's particular about it.</summary>
/// <param name="Url">What a user would type as the server address.</param>
/// <param name="TokenAhead">
/// A sync token of the kind this server makes, but from further on than it has got: what Norn has
/// stored after the server is restored from a backup.
/// </param>
public sealed record CompatServer(string Name, Uri Url, string UserName, string TokenAhead)
{
    /// <summary>The same for every server (tests/compat).</summary>
    public const string Password = "norn-compat";

    /// <summary>It only takes Digest, not Basic.</summary>
    public bool UsesDigest { get; init; }

    /// <summary>The largest task the server takes, if it's one a task could reach.</summary>
    public int? MaxTaskBytes { get; init; }

    /// <summary>It closes the connection after each answer, without saying so.</summary>
    public bool ClosesConnections { get; init; }

    /// <summary>It adds the definition of a time zone that a task names but doesn't define.</summary>
    public bool AddsMissingTimeZones { get; init; }

    public static CompatServer Baikal { get; } = new("Baikal", new Uri("http://127.0.0.1:8181"), "norn", "http://sabre.io/ns/sync/99999")
    {
        UsesDigest = true,
    };

    public static CompatServer Nextcloud { get; } = new("Nextcloud", new Uri("http://127.0.0.1:8184"), "norn", "http://sabre.io/ns/sync/99999");

    public static CompatServer Radicale { get; } = new("Radicale", new Uri("http://127.0.0.1:8182"), "norn",
        "http://radicale.org/ns/sync/" + new string('0', 64))
    {
        ClosesConnections = true,
        AddsMissingTimeZones = true,
    };

    public static CompatServer Stalwart { get; } = new("Stalwart", new Uri("http://127.0.0.1:8183"), "norn@compat.test", "urn:stalwart:davsync:ffffff")
    {
        MaxTaskBytes = 512 * 1024,
    };

    public override string ToString() => Name;
}
