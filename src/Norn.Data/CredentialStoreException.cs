namespace Norn.Data;

/// <summary>
/// The credential store couldn't be used (for example, Windows Credential Manager refused or is
/// unavailable). The message is written for the user to read.
/// </summary>
public sealed class CredentialStoreException : Exception
{
    public CredentialStoreException()
    {
    }

    public CredentialStoreException(string message)
        : base(message)
    {
    }

    public CredentialStoreException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
