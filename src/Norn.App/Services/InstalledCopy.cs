using System.Diagnostics;
using System.Security;
using Microsoft.Win32;

namespace Norn.App.Services;

/// <summary>
/// The Norn that the installer put on this computer (design: "Updating"). Only that copy updates
/// itself: for another (a development build, an unzipped one), the installer would install a second
/// Norn and leave this one as it was.
/// </summary>
internal sealed class InstalledCopy : IUpdateInstaller
{
    // Inno Setup's entry for Norn: its AppId (installer/Norn.iss, never changes) and "_is1".
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{392F1061-661F-4601-A2EC-0849D3EBACD9}_is1";
    private const string DownloadPrefix = "norn-update-";

    public bool IsInstalledCopy { get; } = Check();

    private static bool Check()
    {
        try
        {
            using RegistryKey? entry = Registry.CurrentUser.OpenSubKey(UninstallKey);
            return entry?.GetValue("InstallLocation") is string { Length: > 0 } folder
                && string.Equals(Normalize(folder), Normalize(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            return false;
        }

        static string Normalize(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    }

    public string CreateDownloadFolder() => Directory.CreateTempSubdirectory(DownloadPrefix).FullName;

    public void DeleteOldDownloads()
    {
        try
        {
            foreach (string folder in Directory.EnumerateDirectories(Path.GetTempPath(), DownloadPrefix + "*"))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still in use; the next start tries again.
        }
    }

    public async Task<int> RunAsync(string installer, CancellationToken cancellationToken)
    {
        ProcessStartInfo start = new(installer)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetTempPath(), // not Norn's own folder, which is being replaced
        };
        // Shows only its progress; /REOPEN=1 opens Norn's window afterwards (installer/Norn.iss).
        foreach (string argument in new[] { "/SILENT", "/NORESTART", "/REOPEN=1" }) start.ArgumentList.Add(argument);
        using Process setup = Process.Start(start) ?? throw new IOException("The installer didn't start.");
        await setup.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return setup.ExitCode;
    }
}
