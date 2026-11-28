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
}
