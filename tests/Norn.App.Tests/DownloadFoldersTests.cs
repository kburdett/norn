using Norn.App.Services;

namespace Norn.App.Tests;

/// <summary>Cleaning up after earlier updates.</summary>
public sealed class DownloadFoldersTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("norn-downloads-").FullName;

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    private string Download(string name)
    {
        string folder = Directory.CreateDirectory(Path.Combine(_temp, name)).FullName;
        File.WriteAllText(Path.Combine(folder, "setup.exe"), "x");
        return folder;
    }

    [Fact]
    public void OneStillInUseDoesntKeepTheOthers()
    {
        string inUse = Download("norn-update-1");
        string[] old = [Download("norn-update-2"), Download("norn-update-3")];
        string other = Download("something-else");

        using (File.Open(Path.Combine(inUse, "setup.exe"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            DownloadFolders.DeleteOld(_temp);
            // Only Windows keeps a file that's open from being deleted.
            Assert.Equal(OperatingSystem.IsWindows(), Directory.Exists(inUse));
        }

        Assert.All(old, folder => Assert.False(Directory.Exists(folder)));
        Assert.True(Directory.Exists(other));
        DownloadFolders.DeleteOld(_temp);
        Assert.False(Directory.Exists(inUse));
    }

    [Fact]
    public void AMissingFolderIsNoTrouble() => DownloadFolders.DeleteOld(Path.Combine(_temp, "gone"));
}
