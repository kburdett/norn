using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Norn.Diagnostics;

/// <summary>
/// Logs each CalDAV request at Debug (verbose only): method, host and path, status and time, and
/// failures (network errors, timeouts) at Warning. Never headers (so never the password), query
/// strings or bodies; the path is redacted (<see cref="LogRedaction.Target"/>), so neither the
/// user name, e-mail addresses nor item names appear.
/// </summary>
public sealed partial class HttpLoggingHandler(ILogger logger, string? userName = null) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (logger.IsEnabled(LogLevel.Debug))
                logger.Request(request.Method.Method, Target(request), (int)response.StatusCode, Elapsed(started));
            return response;
        }
        catch (HttpRequestException ex)
        {
            // Not ex.Message: it can carry the host, port or URL. The type and HttpRequestError say enough.
            logger.RequestFailed(request.Method.Method, Target(request), Elapsed(started), Describe(ex, ex.HttpRequestError.ToString()));
            throw;
        }
        catch (IOException ex)
        {
            logger.RequestFailed(request.Method.Method, Target(request), Elapsed(started), Describe(ex, detail: null));
            throw;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested || ex.InnerException is TimeoutException)
        {
            // Cancelled, but not by the caller: a timeout. The caller cancelling isn't a failure.
            logger.RequestTimedOut(request.Method.Method, Target(request), Elapsed(started));
            throw;
        }
    }

    private string Target(HttpRequestMessage request) =>
        request.RequestUri is { } uri ? LogRedaction.Target(uri, userName) : "?";

    private static long Elapsed(long started) => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    /// <summary>Type names only (and the error kind): exception messages can contain the URL.</summary>
    private static string Describe(Exception ex, string? detail)
    {
        string text = detail is null ? ex.GetType().Name : $"{ex.GetType().Name} ({detail})";
        return ex.InnerException is { } inner ? $"{text} <- {inner.GetType().Name}" : text;
    }
}
