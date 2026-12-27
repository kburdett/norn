using System.Text.RegularExpressions;

namespace Norn.Compat.Tests;

/// <summary>Needs no servers: docs/compatibility.md must name the versions that tests/compat runs.</summary>
public sealed class TestedVersionsTests
{
    [Theory]
    [InlineData("Ba\u00efkal", "baikal/Dockerfile", @"BAIKAL_VERSION=([\d.]+)")]
    [InlineData("Nextcloud", "nextcloud/Dockerfile", @"nextcloud:([\d.]+)-apache")]
    [InlineData("Radicale", "compose.yaml", @"kozea/radicale:([\d.]+)")]
    [InlineData("Stalwart", "stalwart/Dockerfile", @"stalwartlabs/stalwart:v([\d.]+)")]
    public async Task TheDocNamesTheTestedVersion(string server, string file, string pattern)
    {
        string version = Regex.Match(await ReadAsync(file), pattern, RegexOptions.None, TimeSpan.FromSeconds(1)).Groups[1].Value;

        Assert.NotEmpty(version);
        Assert.Contains($"| {server} | {version} |", await ReadAsync("compatibility.md"), StringComparison.Ordinal);
    }

    private static Task<string> ReadAsync(string file) =>
        File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "compat", file), TestContext.Current.CancellationToken);
}
