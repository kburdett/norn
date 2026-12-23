using System.Text.Json.Serialization;

namespace Norn.Updates;

/// <summary>The parts Norn reads of GitHub's "get the latest release" answer.</summary>
internal sealed record GitHubRelease(string? TagName, Uri? HtmlUrl, IReadOnlyList<GitHubAsset>? Assets);

/// <param name="Digest">"sha256:" and the hash in hex, which GitHub computes when the file is uploaded.</param>
internal sealed record GitHubAsset(string? Name, long Size, string? Digest, Uri? BrowserDownloadUrl);

/// <summary>Source-generated JSON (Native AOT can't deserialize by reflection).</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(GitHubRelease))]
internal sealed partial class GitHubJson : JsonSerializerContext;
