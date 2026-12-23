using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Norn.Updates;

/// <summary>
/// Norn's releases on GitHub (design: "Updating"): is there a newer one, and its installer. Requests
/// are anonymous and say nothing about the user; the User-Agent, which GitHub requires, is "Norn"
/// and its version.
/// </summary>
public sealed class GitHubUpdates : IDisposable
{
    private static readonly Uri s_latest = new("https://api.github.com/repos/kburdett/norn/releases/latest");
    private const string Downloads = "https://github.com/kburdett/norn/releases/download/";
    private const string Pages = "https://github.com/kburdett/norn/releases/";
    private const string DigestPrefix = "sha256:";

    /// <summary>How long to wait for an answer, or for the next piece of a download.</summary>
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly Version _current;
    private readonly TimeProvider _clock;

    /// <param name="current">The running version.</param>
    /// <param name="handler">Sends the requests; disposed with this.</param>
    public GitHubUpdates(Version current, HttpMessageHandler handler, TimeProvider clock)
    {
        _current = ReleaseVersion.Normalize(current);
        _clock = clock;
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = s_patience }; // up to the headers, for a download
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Norn", _current.ToString()));
    }

    /// <summary>The latest release if it's newer than this Norn, else null. Drafts and pre-releases don't count.</summary>
    /// <exception cref="UpdateException">GitHub couldn't be reached, or its answer couldn't be used.</exception>
    public async Task<AvailableUpdate?> CheckAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, s_latest);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return null; // nothing released
            EnsureSuccess(response);
            string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return Newer(JsonSerializer.Deserialize(json, GitHubJson.Default.GitHubRelease));
        }
        catch (JsonException ex)
        {
            throw new UpdateException("GitHub's answer couldn't be read.", ex);
        }
        catch (Exception ex) when (IsNetworkTrouble(ex, cancellationToken))
        {
            throw new UpdateException("GitHub couldn't be reached. Check your connection and try again.", ex);
        }
    }

    private AvailableUpdate? Newer(GitHubRelease? release)
    {
        if (!ReleaseVersion.TryParse(release?.TagName, out Version? version))
            throw new UpdateException("The latest release's version couldn't be read.");
        if (version <= _current) return null;

        string name = $"Norn-{version}-setup-x64.exe";
        GitHubAsset? asset = release!.Assets?.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.Ordinal));
        if (asset is not { Size: > 0, BrowserDownloadUrl: { } url }
            || !url.AbsoluteUri.StartsWith(Downloads, StringComparison.Ordinal)
            || Hash(asset.Digest) is not { } hash
            || release.HtmlUrl is not { } page
            || !page.AbsoluteUri.StartsWith(Pages, StringComparison.Ordinal))
        {
            throw new UpdateException($"Norn {version} is out, but its installer can't be downloaded from here.");
        }
        return new AvailableUpdate(version, page, url, asset.Size, hash);
    }

    private static string? Hash(string? digest) =>
        digest is not null && digest.StartsWith(DigestPrefix, StringComparison.Ordinal)
        && digest.Length == DigestPrefix.Length + 64 && digest.AsSpan(DigestPrefix.Length).IndexOfAnyExcept(s_hex) < 0
            ? digest[DigestPrefix.Length..]
            : null;

    private static readonly SearchValues<char> s_hex = SearchValues.Create("0123456789abcdefABCDEF");

    /// <summary>
    /// Downloads the installer into <paramref name="folder"/>. The file gets its name only once its
    /// size and SHA-256 match what GitHub lists, so a damaged or partial one can't be run.
    /// </summary>
    /// <param name="progress">Gets the fraction downloaded, 0 to 1.</param>
    /// <returns>The installer's path.</returns>
    /// <exception cref="UpdateException">The download failed, or isn't the file GitHub lists.</exception>
    public async Task<string> DownloadAsync(
        AvailableUpdate update, string folder, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        string path = Path.Combine(folder, $"Norn-{update.Version}-setup-x64.exe");
        string partial = path + ".partial";
        try
        {
            string hash = await FetchAsync(update, partial, progress, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(hash, update.Sha256, StringComparison.OrdinalIgnoreCase)) throw Damaged();
            File.Move(partial, path, overwrite: true);
            return path;
        }
        catch (Exception ex)
        {
            TryDelete(partial);
            if (IsNetworkTrouble(ex, cancellationToken))
                throw new UpdateException("The download was interrupted. Check your connection and try again.", ex);
            if (ex is IOException or UnauthorizedAccessException)
                throw new UpdateException($"The update couldn't be saved: {ex.Message}", ex);
            throw;
        }
    }

    private async Task<string> FetchAsync(AvailableUpdate update, string file, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _http
            .GetAsync(update.Installer, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using CancellationTokenSource stalled = new(Timeout.InfiniteTimeSpan, _clock);
        using CancellationTokenSource either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stalled.Token);
        Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable sourceDisposal = source.ConfigureAwait(false);
        FileStream target = new(file, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 0, useAsync: true);
        await using ConfiguredAsyncDisposable targetDisposal = target.ConfigureAwait(false);

        byte[] buffer = new byte[128 * 1024];
        long total = 0;
        int percent = -1;
        while (true)
        {
            stalled.CancelAfter(s_patience); // starts again with each piece
            int read = await ReadAsync(source, buffer, either.Token).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > update.Size) throw Damaged();
            hash.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            // At most a hundred reports, not one for every piece.
            if ((int)(total * 100 / update.Size) is int now && now != percent)
            {
                percent = now;
                progress?.Report((double)total / update.Size);
            }
        }
        if (total != update.Size) throw Damaged();
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>Reads a piece; the connection dropping is a network error, unlike the file's own IOExceptions.</summary>
    private static async Task<int> ReadAsync(Stream source, byte[] buffer, CancellationToken cancellationToken)
    {
        try
        {
            return await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new HttpRequestException(HttpRequestError.ResponseEnded, ex.Message, ex);
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        throw new UpdateException(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
            ? "GitHub is limiting requests from your network. Try again in an hour."
            : $"GitHub answered with an error ({(int)response.StatusCode}). Try again later.");
    }

    private static UpdateException Damaged() =>
        new("The download doesn't match the file GitHub lists, so it was deleted. Try again.");

    /// <summary>A failed or timed-out request, not one the caller cancelled.</summary>
    private static bool IsNetworkTrouble(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It keeps its .partial name, so it's never run.
        }
    }

    public void Dispose() => _http.Dispose();
}
