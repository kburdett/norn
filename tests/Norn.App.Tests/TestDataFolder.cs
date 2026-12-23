using System.Runtime.CompilerServices;

namespace Norn.App.Tests;

/// <summary>
/// Keeps the tests out of the real Norn's folder: whatever they don't give a place of its own (the
/// crash log) goes beside this database, not in %LOCALAPPDATA%\Norn.
/// </summary>
internal static class TestDataFolder
{
    [ModuleInitializer]
    internal static void Use() => Environment.SetEnvironmentVariable("NORN_DB", Path.Combine(Path.GetTempPath(), "norn-tests", "app", "pim.db"));
}
