namespace Norn.App.Services;

/// <summary>The temporary folders that downloaded installers go in, each its own.</summary>
internal static class DownloadFolders
{
    private const string Prefix = "norn-update-";

    public static string Create() => Directory.CreateTempSubdirectory(Prefix).FullName;

    /// <summary>
    /// Deletes those left in <paramref name="parent"/> (the user's temporary folder). One that's
    /// still in use is left for the next start; the others go.
    /// </summary>
    public static void DeleteOld(string parent)
    {
        string[] folders;
        try
        {
            folders = Directory.GetDirectories(parent, Prefix + "*");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // the next start tries again
        }
        foreach (string folder in folders)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still in use.
            }
        }
    }
}
