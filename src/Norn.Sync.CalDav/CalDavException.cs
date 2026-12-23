using System.Net;

namespace Norn.Sync.CalDav;

/// <summary>A CalDAV operation failed. The message is written for the user to read.</summary>
public class CalDavException : Exception
{
    public CalDavException()
    {
    }

    public CalDavException(string message)
        : base(message)
    {
    }

    public CalDavException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public CalDavException(string message, HttpStatusCode statusCode)
        : base(message)
    {
        StatusCode = statusCode;
    }

    /// <summary>The HTTP status that caused the failure, if there was one.</summary>
    public HttpStatusCode? StatusCode { get; }

    /// <summary>No password is saved for the account, so nothing was sent.</summary>
    public bool MissingPassword { get; init; }

    /// <summary>Trying again won't help: the user has to enter or correct the sign-in.</summary>
    public bool NeedsSignIn => MissingPassword || StatusCode == HttpStatusCode.Unauthorized;
}
