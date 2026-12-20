namespace Norn.Diagnostics;

/// <summary>Makes request targets safe to log: no user names, e-mail addresses, item names or query strings.</summary>
public static class LogRedaction
{
    private const string User = "~user";
    private const string Item = "~item.ics";

    /// <summary>
    /// Host and path of <paramref name="uri"/>, with any path segment equal to <paramref name="userName"/>
    /// (case-insensitive, compared URL-decoded) or containing '@' replaced by <c>~user</c>, and a final
    /// <c>.ics</c> segment by <c>~item.ics</c>. Never the query string or fragment.
    /// </summary>
    public static string Target(Uri uri, string? userName)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri)
            return "?";

        string[] segments = uri.AbsolutePath.Split('/');
        int last = Array.FindLastIndex(segments, s => s.Length > 0);
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i].Length == 0)
                continue;
            string decoded = Uri.UnescapeDataString(segments[i]);
            if (i == last && decoded.EndsWith(".ics", StringComparison.OrdinalIgnoreCase))
                segments[i] = Item;
            else if (decoded.Contains('@', StringComparison.Ordinal)
                || (!string.IsNullOrEmpty(userName) && string.Equals(decoded, userName, StringComparison.OrdinalIgnoreCase)))
                segments[i] = User;
        }

        return uri.Host + string.Join('/', segments);
    }
}
