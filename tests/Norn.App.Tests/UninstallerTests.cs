using Norn.App.Services;
using Norn.Data;
using Norn.Sync.CalDav;

namespace Norn.App.Tests;

/// <summary>What uninstalling takes away, and above all what it leaves.</summary>
public sealed class UninstallerTests : IDisposable
{
    private static readonly Uri s_server = new("https://cloud.example.com/");
    private static readonly string[] s_ours = ["pim.db", "settings.json", "reminders.json", Path.Combine("logs", "norn.log")];

    private readonly string _folder = Directory.CreateTempSubdirectory("norn-app-tests-").FullName;
    private readonly TestCredentials _credentials = new();
    private bool _unregistered;

    public UninstallerTests()
    {
        using (PimStore store = PimStore.Open(Database))
        {
            store.UpsertAccount(s_server, "norn", null, null);
            StoredAccount named = store.UpsertAccount(new Uri("https://dav.example.org/"), "kim", null, null);
            store.SetCredentialReference(named.Id, "kept-here");
        }
        _credentials.Save(CalDavAccounts.CredentialReference(s_server), "norn", "test");
        _credentials.Save("kept-here", "kim", "test");
        _credentials.Save("another-program", "kim", "test");
        foreach (string file in s_ours.Skip(1))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(In(file))!);
            File.WriteAllText(In(file), "{}");
        }
    }

    private string Database => In("pim.db");

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private string In(string file) => Path.Combine(_folder, file);

    private void Run(bool deleteData, bool inUse = false) =>
        Uninstaller.Run([() => _unregistered = true], deleteData, inUse, Database, () => _credentials);

    [Fact]
    public void KeepsTheDataUnlessAskedToDeleteIt()
    {
        Run(deleteData: false);
        Assert.True(_unregistered);
        Assert.All(s_ours, file => Assert.True(File.Exists(In(file)), file));
        Assert.Equal(3, _credentials.Saved.Count);
    }

    [Fact]
    public void LeavesTheDataOfANornThatsRunning()
    {
        Run(deleteData: true, inUse: true);
        Assert.True(_unregistered);
        Assert.All(s_ours, file => Assert.True(File.Exists(In(file)), file));
        Assert.Equal(3, _credentials.Saved.Count);
    }

    [Fact]
    public void DeletesItsFilesItsFolderAndItsPasswords()
    {
        Run(deleteData: true);
        Assert.False(Directory.Exists(_folder));
        Assert.Equal([("another-program", "kim")], _credentials.Saved.Keys);
    }

    [Fact]
    public void LeavesOtherFilesInTheFolder()
    {
        File.WriteAllText(In("notes.txt"), "mine");
        Run(deleteData: true);
        Assert.Equal([In("notes.txt")], Directory.GetFileSystemEntries(_folder));
    }

    [Fact]
    public void ADamagedDatabaseGoesTooWithTheRest()
    {
        File.WriteAllText(Database, new string('x', 5000));
        Run(deleteData: true);
        Assert.False(Directory.Exists(_folder));
    }

    [Fact]
    public void PasswordsThatCantBeDeletedDontKeepTheFiles()
    {
        _credentials.Fails = true;
        Run(deleteData: true);
        Assert.False(Directory.Exists(_folder));
        Assert.Equal(3, _credentials.Saved.Count);
    }

    /// <summary>A copy that was never opened has no notifications to unregister, and Windows throws.</summary>
    [Fact]
    public void WhatCantBeUnregisteredDoesntStopTheRest()
    {
        Uninstaller.Run([() => throw new FileNotFoundException(), () => _unregistered = true],
            deleteData: true, inUse: false, Database, () => _credentials);
        Assert.True(_unregistered);
        Assert.False(Directory.Exists(_folder));
        Assert.Equal([("another-program", "kim")], _credentials.Saved.Keys);
    }

    [Fact]
    public void WithNoDatabaseThePasswordsArentOpened()
    {
        File.Delete(Database);
        Uninstaller.Run([], deleteData: true, inUse: false, Database, () => throw new InvalidOperationException("opened"));
        Assert.False(Directory.Exists(_folder));
    }
}
