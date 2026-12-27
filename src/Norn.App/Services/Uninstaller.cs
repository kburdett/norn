using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Norn.Data;
using Norn.Sync.CalDav;

namespace Norn.App.Services;

/// <summary>
/// What the installer runs before removing Norn (design: "Installing"): <c>Norn.exe --uninstall</c>
/// takes back what Norn registered for itself, which no installer knows about: its notification
/// registration and its start-at-sign-in entry. With <c>--delete-data</c>, it also deletes the
/// saved passwords of its accounts and its files (the database, settings, reminder state, logs).
/// Nothing on the server is touched.
/// </summary>
internal static class Uninstaller
{
    public const string Uninstall = "--uninstall";
    public const string DeleteData = "--delete-data";

    /// <param name="unregister">Each takes back something registered with Windows. One that fails doesn't stop the others, or the data going.</param>
    /// <param name="deleteData">Delete passwords and files too.</param>
    /// <param name="inUse">Another Norn has this database open: its data is left alone.</param>
    public static void Run(Action[] unregister, bool deleteData, bool inUse, string database, Func<ICredentialStore> credentials)
    {
        ArgumentNullException.ThrowIfNull(unregister);
        foreach (Action step in unregister) TryUnregister(step);
        if (deleteData && !inUse) Delete(Path.GetFullPath(database), credentials);
    }

    private static void TryUnregister(Action step)
    {
        try
        {
            step();
        }
#pragma warning disable CA1031, RCS1075 // Windows fails in many ways here, and there's nothing more to do from an uninstaller.
        catch (Exception)
#pragma warning restore CA1031, RCS1075
        {
            // Left behind, or never there: a Norn that was never opened has no notifications to unregister.
        }
    }

    private static void Delete(string database, Func<ICredentialStore> openCredentials)
    {
        if (File.Exists(database)) DeletePasswords(database, openCredentials);

        // Only Norn's own files, then the folder if that leaves it empty: NORN_DB can point anywhere.
        string folder = Path.GetDirectoryName(database)!;
        string[] files =
        [
            database, database + "-wal", database + "-shm",
            Path.Combine(folder, AppPaths.SettingsName), Path.Combine(folder, AppPaths.RemindersName),
        ];
        foreach (string file in files)
            TryDelete(() => File.Delete(file));
        TryDelete(() => Directory.Delete(Path.Combine(folder, AppPaths.LogsName), recursive: true));
        TryDelete(() =>
        {
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        });
    }

    /// <summary>Deletes what passwords it can: neither a damaged database nor Credential Manager stops the files going.</summary>
    private static void DeletePasswords(string database, Func<ICredentialStore> openCredentials)
    {
        ICredentialStore? credentials = null;
        foreach (StoredAccount account in ReadAccounts(database))
        {
            try
            {
                credentials ??= openCredentials();
                credentials.Delete(account.CredentialReference ?? CalDavAccounts.CredentialReference(account.ServerUrl), account.UserName);
            }
            catch (Exception e) when (e is CredentialStoreException or COMException)
            {
                // Left behind; the others can still go.
            }
        }
    }

    private static IReadOnlyList<StoredAccount> ReadAccounts(string database)
    {
        try
        {
            using PimStore store = PimStore.Open(database);
            return store.GetAccounts();
        }
#pragma warning disable CA1031 // Whatever is wrong with it, it's about to be deleted.
        catch (Exception)
#pragma warning restore CA1031
        {
            return []; // so there's no telling which passwords are Norn's
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    private static void TryDelete(Action delete)
    {
        try
        {
            delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left behind; nothing more to do from an uninstaller.
        }
    }
}
