using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Norn.Sync.CalDav;

/// <summary>
/// Signing in with HTTP Digest (RFC 7616), for servers that don't take Basic: Baikal, as installed.
/// Not .NET's own, which asks for a new challenge every time and so sends every request twice.
/// </summary>
internal sealed partial class DigestAuthentication
{
    private const string Scheme = "Digest";

    private readonly CalDavCredentials _credentials;
    private readonly string _realm;
    private readonly string _nonce;
    private readonly string? _opaque;
    private readonly string? _algorithm; // as the server wrote it
    private readonly bool _sha256;
    private readonly bool _hasQop;
    private int _count;

    private DigestAuthentication(CalDavCredentials credentials, string realm, string nonce, string? opaque, string? algorithm, bool sha256, bool hasQop) =>
        (_credentials, _realm, _nonce, _opaque, _algorithm, _sha256, _hasQop) = (credentials, realm, nonce, opaque, algorithm, sha256, hasQop);

    /// <summary>
    /// Answers a 401's challenges, or null if they aren't for Digest: the server takes Basic, which
    /// was refused, or something Norn doesn't know.
    /// </summary>
    public static DigestAuthentication? Answer(IEnumerable<AuthenticationHeaderValue> challenges, CalDavCredentials credentials)
    {
        List<AuthenticationHeaderValue> offered = [.. challenges];
        if (offered.Exists(c => string.Equals(c.Scheme, "Basic", StringComparison.OrdinalIgnoreCase))) return null;
        return offered
            .Where(c => string.Equals(c.Scheme, Scheme, StringComparison.OrdinalIgnoreCase))
            .Select(c => Parse(c.Parameter ?? "", credentials))
            .OfType<DigestAuthentication>()
            .OrderByDescending(d => d._sha256)
            .FirstOrDefault();
    }

    private static DigestAuthentication? Parse(string challenge, CalDavCredentials credentials)
    {
        Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Parameter().Matches(challenge))
            values[match.Groups["name"].Value] = match.Groups["quoted"] is { Success: true } quoted
                ? Escaped().Replace(quoted.Value, "${character}")
                : match.Groups["token"].Value;

        if (!values.TryGetValue("realm", out string? realm) || !values.TryGetValue("nonce", out string? nonce)) return null;
        string? algorithm = values.GetValueOrDefault("algorithm");
        bool sha256 = string.Equals(algorithm, "SHA-256", StringComparison.OrdinalIgnoreCase);
        if (algorithm is not null && !sha256 && !string.Equals(algorithm, "MD5", StringComparison.OrdinalIgnoreCase)) return null;
        string[]? qop = values.GetValueOrDefault("qop")?.Split(',', StringSplitOptions.TrimEntries);
        if (qop is not null && !qop.Contains("auth", StringComparer.OrdinalIgnoreCase)) return null;
        return new DigestAuthentication(credentials, realm, nonce, values.GetValueOrDefault("opaque"), algorithm, sha256, qop is not null);
    }

    /// <summary>The challenge has been answered once, so a refusal can't be because it expired.</summary>
    public bool IsFirstUse => _count <= 1;

    /// <summary>The Authorization header for one request. Each has its own count, so the challenge can be reused.</summary>
    public AuthenticationHeaderValue Authorize(HttpMethod method, Uri url)
    {
        string uri = url.PathAndQuery;
        string count = Interlocked.Increment(ref _count).ToString("x8", CultureInfo.InvariantCulture);
        string clientNonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

        string user = Hash($"{_credentials.UserName}:{_realm}:{_credentials.Password}");
        string request = Hash($"{method.Method}:{uri}");
        string response = Hash(_hasQop ? $"{user}:{_nonce}:{count}:{clientNonce}:auth:{request}" : $"{user}:{_nonce}:{request}");

        StringBuilder header = new();
        header.Append(CultureInfo.InvariantCulture,
            $"username={Quote(_credentials.UserName)}, realm={Quote(_realm)}, nonce={Quote(_nonce)}, "
            + $"uri={Quote(uri)}, response=\"{response}\"");
        if (_algorithm is not null) header.Append(CultureInfo.InvariantCulture, $", algorithm={_algorithm}");
        if (_opaque is not null) header.Append(CultureInfo.InvariantCulture, $", opaque={Quote(_opaque)}");
        if (_hasQop) header.Append(CultureInfo.InvariantCulture, $", qop=auth, nc={count}, cnonce=\"{clientNonce}\"");
        return new AuthenticationHeaderValue(Scheme, header.ToString());
    }

    [SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms",
        Justification = "The server chooses; MD5 is all Baikal offers. HTTPS is what protects the sign-in.")]
    private string Hash(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        return Convert.ToHexStringLower(_sha256 ? SHA256.HashData(bytes) : MD5.HashData(bytes));
    }

    private static string Quote(string value) =>
        $"\"{value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"";

    [GeneratedRegex("""(?<name>[\w-]+)\s*=\s*(?:"(?<quoted>(?:[^"\\]|\\.)*)"|(?<token>[^\s,"]+))""", RegexOptions.ExplicitCapture, RegexTimeoutMs)]
    private static partial Regex Parameter();

    [GeneratedRegex(@"\\(?<character>.)", RegexOptions.ExplicitCapture, RegexTimeoutMs)]
    private static partial Regex Escaped();

    private const int RegexTimeoutMs = 1000;
}
