namespace Norn.Data;

/// <summary>
/// Where account passwords live (design: "Credentials stay in Windows Credential Manager";
/// never in SQLite, which holds only <see cref="StoredAccount.CredentialReference"/>).
/// Each method throws <see cref="CredentialStoreException"/> when the store can't be used.
/// </summary>
public interface ICredentialStore
{
    /// <summary>Saves (or replaces) the password for <paramref name="userName"/> under <paramref name="reference"/>.</summary>
    void Save(string reference, string userName, string password);

    /// <summary>The saved password, or null if there is none.</summary>
    string? GetPassword(string reference, string userName);

    /// <summary>Removes the saved password, if any.</summary>
    void Delete(string reference, string userName);
}
