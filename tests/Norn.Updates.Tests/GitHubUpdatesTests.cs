using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Time.Testing;

namespace Norn.Updates.Tests;

public sealed class GitHubUpdatesTests : IDisposable
{
    private const string Page = "https://github.com/kburdett/norn/releases/tag/v1.10.0";
    private const string Download = "https://github.com/kburdett/norn/releases/download/v1.10.0/Norn-1.10.0-setup-x64.exe";
    private static readonly byte[] s_installer = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("installer ", 50_000)));
    private static readonly string s_hash = Convert.ToHexString(SHA256.HashData(s_installer));

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("norn-tests-");
    private readonly FakeTimeProvider _clock = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Delete(recursive: true);

    // ---- Checking ----

    [Fact]
    public async Task ANewerReleaseIsFoundWithItsInstaller()
    {
        List<HttpRequestMessage> requests = [];
        using GitHubUpdates updates = Updates("1.9.3.0", request =>
        {
            requests.Add(request);
            return Json(Release());
        });

        AvailableUpdate? update = await updates.CheckAsync(Token);

        Assert.Equal(new AvailableUpdate(new Version(1, 10, 0), new Uri(Page), new Uri(Download), s_installer.Length, s_hash), update);
        HttpRequestMessage request = Assert.Single(requests);
        Assert.Equal("https://api.github.com/repos/kburdett/norn/releases/latest", request.RequestUri?.AbsoluteUri);
        Assert.Equal("Norn/1.9.3", request.Headers.UserAgent.ToString()); // GitHub refuses requests without one
    }

    [Theory]
    [InlineData("1.10.0.0")] // the same version, as an assembly has it
    [InlineData("1.11.0.0")] // a build newer than any release
    public async Task NothingIsFoundWhenUpToDate(string current)
    {
        using GitHubUpdates updates = Updates(current, _ => Json(Release()));

        Assert.Null(await updates.CheckAsync(Token));
    }

    [Fact]
    public async Task NoReleasesMeansNoUpdate()
    {
        using GitHubUpdates updates = Updates("1.0.0", _ => new HttpResponseMessage(HttpStatusCode.NotFound));

        Assert.Null(await updates.CheckAsync(Token));
    }

    [Theory]
    [InlineData("Norn-1.10.0-setup-arm64.exe", Download, null)]
    [InlineData("Norn-1.10.0-setup-x64.exe", "https://example.com/Norn-1.10.0-setup-x64.exe", null)]
    [InlineData("Norn-1.10.0-setup-x64.exe", Download, "")]
    [InlineData("Norn-1.10.0-setup-x64.exe", Download, "sha256:1234")]
    [InlineData("Norn-1.10.0-setup-x64.exe", Download, "md5:0123456789abcdef0123456789abcdef")]
    public async Task AReleaseWithoutAnInstallerNornCanVerifyIsRefused(string name, string url, string? digest)
    {
        using GitHubUpdates updates = Updates("1.0.0", _ => Json(Release(name: name, url: url, digest: digest)));

        UpdateException error = await Assert.ThrowsAsync<UpdateException>(() => updates.CheckAsync(Token));

        Assert.Contains("1.10.0", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{\"tag_name\":\"nightly\"}")]
    public async Task AnAnswerThatMakesNoSenseIsExplained(string json)
    {
        using GitHubUpdates updates = Updates("1.0.0", _ => Json(json));

        await Assert.ThrowsAsync<UpdateException>(() => updates.CheckAsync(Token));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "limiting")]
    [InlineData(HttpStatusCode.TooManyRequests, "limiting")]
    [InlineData(HttpStatusCode.BadGateway, "502")]
    public async Task AnErrorFromGitHubIsExplained(HttpStatusCode status, string expected)
    {
        using GitHubUpdates updates = Updates("1.0.0", _ => new HttpResponseMessage(status));

        UpdateException error = await Assert.ThrowsAsync<UpdateException>(() => updates.CheckAsync(Token));

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BeingOfflineIsExplained()
    {
        using GitHubUpdates updates = Updates("1.0.0", _ => throw new HttpRequestException("no such host"));

        UpdateException error = await Assert.ThrowsAsync<UpdateException>(() => updates.CheckAsync(Token));

        Assert.Contains("connection", error.Message, StringComparison.Ordinal);
    }

    // ---- Downloading ----

    [Fact]
    public async Task TheInstallerIsDownloadedWithProgress()
    {
        using GitHubUpdates updates = Updates("1.0.0", _ => File(s_installer));
        Progress progress = new();

        string path = await updates.DownloadAsync(Update(), _folder.FullName, progress, Token);

        Assert.Equal(Path.Combine(_folder.FullName, "Norn-1.10.0-setup-x64.exe"), path);
        Assert.Equal(s_installer, await System.IO.File.ReadAllBytesAsync(path, Token));
        Assert.Equal(1, progress.Reports[^1]);
        Assert.Equal(progress.Reports.Order(), progress.Reports);
        Assert.Single(_folder.GetFiles());
    }

    public static TheoryData<string> Damage => ["changed", "short", "long"];

    [Theory]
    [MemberData(nameof(Damage))]
    public async Task ADownloadThatDoesNotMatchIsDeleted(string damage)
    {
        byte[] content = damage switch
        {
            "changed" => [.. s_installer[..^1], (byte)'!'],
            "short" => s_installer[..^1],
            _ => [.. s_installer, 0],
        };
        using GitHubUpdates updates = Updates("1.0.0", _ => File(content));

        await Assert.ThrowsAsync<UpdateException>(() => updates.DownloadAsync(Update(), _folder.FullName, cancellationToken: Token));

        Assert.Empty(_folder.GetFiles());
    }

    [Fact]
    public async Task ADroppedConnectionIsExplainedAndLeavesNothing()
    {
        using GitHubUpdates updates = Updates("1.0.0", _ => Stream(new BrokenStream(_ => throw new IOException("reset"))));

        UpdateException error = await Assert.ThrowsAsync<UpdateException>(
            () => updates.DownloadAsync(Update(), _folder.FullName, cancellationToken: Token));

        Assert.Contains("interrupted", error.Message, StringComparison.Ordinal);
        Assert.Empty(_folder.GetFiles());
    }

    [Fact]
    public async Task AStalledDownloadGivesUp()
    {
        TaskCompletionSource reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using GitHubUpdates updates = Updates("1.0.0", _ => Stream(new BrokenStream(async token =>
        {
            reading.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        })));

        Task<string> download = updates.DownloadAsync(Update(), _folder.FullName, cancellationToken: Token);
        await reading.Task.WaitAsync(Token);
        _clock.Advance(TimeSpan.FromSeconds(31));

        UpdateException error = await Assert.ThrowsAsync<UpdateException>(() => download);
        Assert.Contains("interrupted", error.Message, StringComparison.Ordinal);
        Assert.Empty(_folder.GetFiles());
    }

    [Fact]
    public async Task CancellingIsNotAnError()
    {
        using CancellationTokenSource cancel = new();
        using GitHubUpdates updates = Updates("1.0.0", _ => Stream(new BrokenStream(async token =>
        {
            await cancel.CancelAsync();
            await Task.Delay(Timeout.Infinite, token);
        })));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => updates.DownloadAsync(Update(), _folder.FullName, cancellationToken: cancel.Token));

        Assert.Empty(_folder.GetFiles());
    }

    [Fact]
    public async Task AFolderThatCannotBeWrittenIsExplained()
    {
        using GitHubUpdates updates = Updates("1.0.0", _ => File(s_installer));

        UpdateException error = await Assert.ThrowsAsync<UpdateException>(
            () => updates.DownloadAsync(Update(), Path.Combine(_folder.FullName, "missing"), cancellationToken: Token));

        Assert.Contains("saved", error.Message, StringComparison.Ordinal);
    }

    // ---- Helpers ----

    private GitHubUpdates Updates(string current, Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(Version.Parse(current), new FakeHandler(respond), _clock);

    private static AvailableUpdate Update() =>
        new(new Version(1, 10, 0), new Uri(Page), new Uri(Download), s_installer.Length, s_hash);

    /// <summary>GitHub's answer, cut down; the checksum file comes first, as it can in a real one.</summary>
    private static string Release(string name = "Norn-1.10.0-setup-x64.exe", string url = Download, string? digest = null) =>
        $$"""
        {
          "tag_name": "v1.10.0", "html_url": "{{Page}}", "draft": false, "prerelease": false,
          "assets": [
            { "name": "Norn-1.10.0-setup-x64.exe.sha256", "size": 90, "digest": null, "browser_download_url": "{{Download}}.sha256" },
            { "name": "{{name}}", "size": {{s_installer.Length}}, "digest": "{{digest ?? "sha256:" + s_hash}}", "browser_download_url": "{{url}}" }
          ]
        }
        """;

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage File(byte[] content) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };

    private static HttpResponseMessage Stream(Stream content) => new(HttpStatusCode.OK) { Content = new StreamContent(content) };

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class Progress : IProgress<double>
    {
        public List<double> Reports { get; } = [];

        public void Report(double value) => Reports.Add(value);
    }

    /// <summary>A download that never gets anywhere: each read does <paramref name="read"/>.</summary>
    private sealed class BrokenStream(Func<CancellationToken, Task> read) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await read(cancellationToken);
            return 0;
        }
    }
}
