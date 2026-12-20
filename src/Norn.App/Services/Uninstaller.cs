using System.Runtime.InteropServices;
using Microsoft.Windows.AppNotifications;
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

    /// <param name="deleteData">Delete passwords and files too.</param>
    /// <param name="inUse">Another Norn has this database open: its data is left alone.</param>
    public static void Run(bool deleteData, bool inUse)
    {
        try
        {
            AppNotificationManager.Default.UnregisterAll();
        }
        catch (COMException)
        {
            // Never registered, or already gone.
        }
        StartupRegistration.RemoveIfThisCopy();
        if (deleteData && !inUse) Delete();
    }

    private static void Delete()
    {
        string database = Path.GetFullPath(AppPaths.Database);
        if (File.Exists(database))
        {
            WindowsCredentialStore credentials = new();
            using (PimStore store = PimStore.Open(database))
            {
                foreach (StoredAccount account in store.GetAccounts())
                    credentials.Delete(account.CredentialReference ?? CalDavAccounts.CredentialReference(account.ServerUrl), account.UserName);
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }

        // Only Norn's own files, then the folder if that leaves it empty: NORN_DB can point anywhere.
        string folder = Path.GetDirectoryName(database) ?? ".";
        foreach (string? file in new[] { database, database + "-wal", database + "-shm", Path.Combine(folder, "settings.json"), Path.Combine(folder, "reminders.json") })
            TryDelete(() => File.Delete(file));
        TryDelete(() => Directory.Delete(Path.Combine(folder, "logs"), recursive: true));
        TryDelete(() =>
        {
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        });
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
