using System.Security.Cryptography;
using System.Text;

namespace Norn.Agent;

/// <summary>
/// Where Norn's MCP server listens: one named pipe per database, so a second copy of Norn on
/// another database (NORN_DB) has its own. Also compiled into norn-mcp, so it uses nothing
/// outside the base library.
/// </summary>
public static class HuginnPipe
{
    /// <summary>
    /// The database Norn opens: <c>NORN_DB</c> if set, else <c>%LOCALAPPDATA%\Norn\pim.db</c>.
    /// The same rule as Norn.App's <c>AppPaths.Database</c>; norn-mcp needs it without the app.
    /// </summary>
    public static string DefaultDatabase =>
        Environment.GetEnvironmentVariable("NORN_DB") is { Length: > 0 } path
            ? path
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Norn", "pim.db");

    /// <summary>The pipe's name (without <c>\\.\pipe\</c>) for the database at <paramref name="database"/>.</summary>
    public static string NameFor(string database)
    {
        ArgumentException.ThrowIfNullOrEmpty(database);
        byte[] key = Encoding.UTF8.GetBytes(Path.GetFullPath(database).ToUpperInvariant());
        return "Norn-Huginn-" + Convert.ToHexString(SHA256.HashData(key))[..32];
    }
}
