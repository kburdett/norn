namespace Norn.Sync.CalDav;

/// <summary>
/// A CalDAV login. The password is never included in <see cref="ToString"/>, so it can't leak
/// into logs or exception messages.
/// </summary>
public sealed class CalDavCredentials
{
    public CalDavCredentials(string userName, string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(userName);
        ArgumentNullException.ThrowIfNull(password);
        UserName = userName;
        Password = password;
    }

    public string UserName { get; }

    internal string Password { get; }

    public override string ToString() => $"{UserName} (password hidden)";
}
