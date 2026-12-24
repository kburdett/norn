using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Norn.Sync.CalDav;

namespace Norn.Sync.Tests.CalDav;

/// <summary>Signing in to a server that takes only Digest, as Baikal does unless told otherwise.</summary>
public sealed partial class DigestAuthenticationTests
{
    private const string Server = "https://cloud.example.com";
    private const string User = "m\u00fcller";
    private const string Password = "a:\"secret\"";
    private static readonly Uri s_list = new(Server + "/dav.php/calendars/m%C3%BCller/tasks/");

    /// <summary>Checks each sign-in as a server would, from the header alone.</summary>
    private sealed partial class DigestServer : HttpMessageHandler
    {
        public string Challenges { get; init; } = "Digest realm=\"BaikalDAV\",qop=\"auth\",nonce=\"{0}\",opaque=\"0paque\"";

        /// <summary>Requests a nonce is good for.</summary>
        public int UsesPerNonce { get; init; } = int.MaxValue;

        /// <summary>The scheme and answer of each request: "Basic 401", "Digest 207".</summary>
        public List<string> Requests { get; } = [];

        private int _nonce = 1;
        private int _lastCount;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            bool accepted = request.Headers.Authorization is { Scheme: "Digest" } header && Accepts(request, header.Parameter!);
            HttpResponseMessage response = new(accepted ? HttpStatusCode.MultiStatus : HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("<d:multistatus xmlns:d=\"DAV:\"/>", Encoding.UTF8, "application/xml"),
            };
            if (!accepted)
            {
                (_nonce, _lastCount) = (_nonce + 1, 0);
                foreach (string challenge in Challenges.Split('|'))
                    response.Headers.WwwAuthenticate.Add(AuthenticationHeaderValue.Parse(challenge.Replace("{0}", $"n{_nonce}", StringComparison.Ordinal)));
            }
            Requests.Add($"{request.Headers.Authorization?.Scheme} {(int)response.StatusCode}");
            return Task.FromResult(response);
        }

        [SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms", Justification = "What the servers use.")]
        private bool Accepts(HttpRequestMessage request, string header)
        {
            Dictionary<string, string> sent = Field().Matches(header).ToDictionary(
                m => m.Groups["name"].Value,
                m => m.Groups["value"].Value.Trim('"').Replace("\\\"", "\"", StringComparison.Ordinal),
                StringComparer.Ordinal);
            string Hash(string text) => Convert.ToHexStringLower(sent.GetValueOrDefault("algorithm") == "SHA-256"
                ? SHA256.HashData(Encoding.UTF8.GetBytes(text))
                : MD5.HashData(Encoding.UTF8.GetBytes(text)));

            Assert.Equal((User, "BaikalDAV", "0paque"), (sent["username"], sent["realm"], sent["opaque"]));
            Assert.Equal(request.RequestUri!.PathAndQuery, sent["uri"]);
            int count = Convert.ToInt32(sent["nc"], 16);
            if (sent["nonce"] != $"n{_nonce}" || count > UsesPerNonce) return false;
            Assert.Equal(++_lastCount, count); // a repeated count is a replay
            string login = Hash($"{User}:BaikalDAV:{Password}");
            string target = Hash($"{request.Method}:{sent["uri"]}");
            return sent["response"] == Hash($"{login}:{sent["nonce"]}:{sent["nc"]}:{sent["cnonce"]}:auth:{target}");
        }

        [GeneratedRegex("""(?<name>\w+)=(?<value>"(\\.|[^"\\])*"|[^,\s]+)""", RegexOptions.ExplicitCapture, 1000)]
        private static partial Regex Field();
    }

    private static CalDavClient Client(DigestServer server, string password = Password) =>
        new(new Uri(Server), new CalDavCredentials(User, password), server);

    private static Task<CalDavCollectionState> Ask(CalDavClient client) =>
        CalDavCalendarSync.GetStateAsync(client, s_list, TestContext.Current.CancellationToken);

    [Fact]
    public async Task SignsInOnceAndThenSendsEachRequestOnce()
    {
        DigestServer server = new();
        using CalDavClient client = Client(server);

        for (int i = 0; i < 3; i++) await Ask(client);

        Assert.Equal(["Basic 401", "Digest 207", "Digest 207", "Digest 207"], server.Requests);
    }

    [Fact]
    public async Task AnswersANewChallengeWhenTheOldOneExpires()
    {
        DigestServer server = new() { UsesPerNonce = 2 };
        using CalDavClient client = Client(server);

        for (int i = 0; i < 3; i++) await Ask(client);

        Assert.Equal(["Basic 401", "Digest 207", "Digest 207", "Digest 401", "Digest 207"], server.Requests);
    }

    [Fact]
    public async Task AWrongPasswordIsReportedAfterOneTry()
    {
        DigestServer server = new();
        using CalDavClient client = Client(server, "wrong");

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(() => Ask(client));

        Assert.True(ex.NeedsSignIn);
        Assert.Equal(["Basic 401", "Digest 401"], server.Requests);
    }

    [Fact]
    public async Task PrefersSha256()
    {
        DigestServer server = new()
        {
            Challenges = "Digest realm=\"BaikalDAV\",qop=\"auth\",nonce=\"{0}\",opaque=\"0paque\",algorithm=MD5"
                + "|Digest realm=\"BaikalDAV\",qop=\"auth, auth-int\",nonce=\"{0}\",opaque=\"0paque\",algorithm=SHA-256",
        };
        using CalDavClient client = Client(server);

        await Ask(client);

        Assert.Equal(["Basic 401", "Digest 207"], server.Requests);
    }

    [Theory]
    [InlineData("Basic realm=\"x\"|Digest realm=\"BaikalDAV\",qop=\"auth\",nonce=\"{0}\"")] // Basic was tried: the password is wrong
    [InlineData("Digest realm=\"x\",qop=\"auth-int\",nonce=\"{0}\"")]
    [InlineData("Digest realm=\"x\",nonce=\"{0}\",algorithm=SHA-512-256")]
    [InlineData("Digest realm=\"x\"")]
    [InlineData("Bearer")]
    public async Task DoesNotRetryWhatItCannotAnswer(string challenges)
    {
        DigestServer server = new() { Challenges = challenges };
        using CalDavClient client = Client(server);

        CalDavException ex = await Assert.ThrowsAsync<CalDavException>(() => Ask(client));

        Assert.True(ex.NeedsSignIn);
        Assert.Equal(["Basic 401"], server.Requests);
    }

    [Fact]
    public async Task NeverAnswersAnotherServersChallenge()
    {
        const string elsewhere = "https://elsewhere.example.org/dav/";
        FakeDavServer server = new FakeDavServer()
            .Redirect("PROPFIND", s_list.AbsoluteUri, elsewhere)
            .On("PROPFIND", elsewhere, _ =>
            {
                HttpResponseMessage response = new(HttpStatusCode.Unauthorized);
                response.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Digest", "realm=\"x\",qop=\"auth\",nonce=\"n\""));
                return response;
            });
        using CalDavClient client = new(new Uri(Server), new CalDavCredentials(User, Password), server);

        await Assert.ThrowsAsync<CalDavException>(() => Ask(client));

        Assert.Equal([true, false], server.Requests.Select(r => r.HadCredentials));
    }
}
