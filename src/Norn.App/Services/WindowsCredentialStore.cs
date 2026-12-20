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

    public void Save(string reference, string userName, string password)
    {
        Delete(reference, userName); // Add() keeps the first entry; replace it.
        _vault.Add(new PasswordCredential(reference, userName, password));
    }

    public string? GetPassword(string reference, string userName)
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
    }

    public void Delete(string reference, string userName)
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
}
