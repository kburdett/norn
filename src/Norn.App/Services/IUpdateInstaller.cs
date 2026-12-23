namespace Norn.App.Services;

/// <summary>Installing an update, which is Windows' side of updating (<c>InstalledCopy</c>).</summary>
public interface IUpdateInstaller
{
    /// <summary>Whether this process runs from the folder the installer used. Only such a copy can update itself.</summary>
    bool IsInstalledCopy { get; }

    /// <summary>
    /// A new, empty folder for a downloaded installer: nothing else is beside it when it runs, so it
    /// can't load a stray DLL.
    /// </summary>
    string CreateDownloadFolder();

    /// <summary>Deletes installers left by earlier updates (one can't delete itself while it runs).</summary>
    void DeleteOldDownloads();

    /// <summary>
    /// Runs a downloaded installer, which quits this Norn once it's ready to replace it, and opens the
    /// new one. So this normally never returns; cancelling only stops waiting.
    /// </summary>
    /// <returns>The installer's exit code, if it ended with Norn still running.</returns>
    /// <exception cref="System.ComponentModel.Win32Exception">Windows wouldn't start it.</exception>
    Task<int> RunAsync(string installer, CancellationToken cancellationToken);
}
