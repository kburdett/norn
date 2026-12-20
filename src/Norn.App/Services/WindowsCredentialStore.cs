using System.Runtime.InteropServices;
using Norn.Data;
using Windows.Security.Credentials;

namespace Norn.App.Services;

/// <summary>
/// Account passwords in Windows Credential Manager (Control Panel > Credential Manager > Web
/// Credentials), per user. Works without package identity (ADR 0005).
/// </summary>
internal sealed class WindowsCredentialStore : ICredentialStore
{
    private const int ElementNotFound = unchecked((int)0x80070490);

    private readonly PasswordVault _vault = new();

    public void Save(string reference, string userName, string password) => Use("save", () =>
    {
        Remove(reference, userName); // Add() keeps the first entry; replace it.
        _vault.Add(new PasswordCredential(reference, userName, password));
    });

    public string? GetPassword(string reference, string userName) => Use("read", () =>
    {
        try
        {
            PasswordCredential credential = _vault.Retrieve(reference, userName);
            credential.RetrievePassword();
            return credential.Password;
        }
        catch (COMException ex) when (ex.HResult == ElementNotFound)
        {
            return null;
        }
    });

    public void Delete(string reference, string userName) => Use("remove", () => Remove(reference, userName));

    private void Remove(string reference, string userName)
    {
        try
        {
            _vault.Remove(_vault.Retrieve(reference, userName));
        }
        catch (COMException ex) when (ex.HResult == ElementNotFound)
        {
            // Nothing saved; nothing to remove.
        }
    }

    private static void Use(string action, Action operation) => Use(action, () =>
    {
        operation();
        return true;
    });

    /// <summary>Any other vault failure (locked, unavailable, refused) becomes a message the user can read.</summary>
    private static T Use<T>(string action, Func<T> operation)
    {
        try
        {
            return operation();
        }
        catch (COMException ex)
        {
            throw new CredentialStoreException(
                $"Windows Credential Manager couldn't {action} the saved password (0x{ex.HResult:X8}). Try again, or sign out of Windows and back in.", ex);
        }
    }
}
