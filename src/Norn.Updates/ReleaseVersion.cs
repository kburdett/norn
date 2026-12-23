using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Norn.Updates;

/// <summary>Norn's version numbers: three parts, tagged <c>v1.2.3</c> (release.yml accepts nothing else).</summary>
public static class ReleaseVersion
{
    /// <summary>Reads "v1.2.3" or "1.2.3"; false for anything else (a pre-release, a stray tag).</summary>
    public static bool TryParse(string? tag, [NotNullWhen(true)] out Version? version)
    {
        version = null;
        if (tag is null) return false;
        string[] parts = (tag.StartsWith('v') ? tag[1..] : tag).Split('.');
        if (parts.Length != 3) return false;
        int[] numbers = new int[3];
        for (int i = 0; i < 3; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return false;
        }
        version = new Version(numbers[0], numbers[1], numbers[2]);
        return true;
    }

    /// <summary>
    /// An assembly's version (1.2.3.0) as a release's (1.2.3). <see cref="Version"/> counts a missing
    /// part as lower than 0, so comparing the two as they are would call 1.2.3.0 newer than 1.2.3.
    /// </summary>
    public static Version Normalize(Version version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return new Version(version.Major, version.Minor, Math.Max(version.Build, 0));
    }
}
