namespace Norn.Updates.Tests;

public class ReleaseVersionTests
{
    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("0.10.0", "0.10.0")]
    public void ReadsReleaseTags(string tag, string expected)
    {
        Assert.True(ReleaseVersion.TryParse(tag, out Version? version));
        Assert.Equal(Version.Parse(expected), version);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v1.2")]
    [InlineData("v1.2.3.4")]
    [InlineData("v1.2.3-beta")]
    [InlineData("v1.2.-3")]
    [InlineData("v1.2. 3")]
    [InlineData("v1.2.99999999999")]
    [InlineData("vv1.2.3")]
    public void RefusesAnythingElse(string? tag) => Assert.False(ReleaseVersion.TryParse(tag, out _));

    [Fact]
    public void AnAssemblyVersionEqualsItsRelease() =>
        Assert.Equal(new Version(1, 2, 3), ReleaseVersion.Normalize(new Version(1, 2, 3, 0)));
}
