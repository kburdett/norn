using System.Globalization;
using System.Text.RegularExpressions;

namespace Norn.Core.Tasks;

/// <summary>A task's location as coordinates (iCalendar GEO, what Tasks.org syncs).</summary>
public sealed record GeoPoint(double Latitude, double Longitude)
{
    /// <summary>"38.897684, -77.036574": six decimals is about 10 cm, more than any phone knows.</summary>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Latitude:0.######}, {Longitude:0.######}");

    public static bool IsValid(double latitude, double longitude) =>
        latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180 && !double.IsNaN(latitude) && !double.IsNaN(longitude);
}

/// <summary>Why pasted text couldn't be read as a location.</summary>
public enum GeoInputProblem
{
    None,
    Empty,

    /// <summary>A short link (maps.app.goo.gl, goo.gl/maps): reading it means asking Google, which Norn doesn't do.</summary>
    ShortLink,

    NotRecognized,
}

/// <summary>
/// Reads coordinates out of pasted text, offline (design: "Location"): plain coordinates
/// ("38.8977, -77.0365"), with hemispheres ("38.8977° N, 77.0365° W") or in degrees, minutes and
/// seconds as Google Maps shows them (38°53'51.7"N 77°02'11.6"W); <c>geo:</c> links; and links from
/// Google Maps, Apple Maps, OpenStreetMap and Bing Maps.
/// </summary>
public static partial class GeoInput
{
    public static bool TryParse(string? text, out GeoPoint? point, out GeoInputProblem problem)
    {
        try
        {
            return TryParseCore(text, out point, out problem);
        }
        catch (RegexMatchTimeoutException)
        {
            // Pasted text so odd that a pattern ran out of time: it isn't coordinates we can read.
            point = null;
            problem = GeoInputProblem.NotRecognized;
            return false;
        }
    }

    private static bool TryParseCore(string? text, out GeoPoint? point, out GeoInputProblem problem)
    {
        point = null;
        problem = GeoInputProblem.None;
        string input = text?.Trim() ?? "";
        if (input.Length == 0)
        {
            problem = GeoInputProblem.Empty;
            return false;
        }
        if (ShortLink().IsMatch(input))
        {
            problem = GeoInputProblem.ShortLink;
            return false;
        }

        // In links, the pin beats the view: Google's !3d…!4d is the place itself, @lat,lon the map's centre.
        foreach (Regex pattern in new[] { GooglePin(), QueryPair(), GeoUri(), OsmMarker(), OsmView(), AtPair(), Decimal() })
        {
            Match match = pattern.Match(input);
            if (match.Success && Make(match.Groups["lat"].Value, match.Groups["lon"].Value) is { } found)
            {
                point = found;
                return true;
            }
        }

        if (DegreesMinutesSeconds(input) is { } dms)
        {
            point = dms;
            return true;
        }
        problem = GeoInputProblem.NotRecognized;
        return false;
    }

    private static GeoPoint? Make(string lat, string lon) =>
        double.TryParse(lat, NumberStyles.Float, CultureInfo.InvariantCulture, out double la)
        && double.TryParse(lon, NumberStyles.Float, CultureInfo.InvariantCulture, out double lo)
        && GeoPoint.IsValid(la, lo)
            ? new GeoPoint(la, lo)
            : null;

    /// <summary>Degrees (with optional minutes and seconds) and N/S, E/W, in either order of the letter.</summary>
    private static GeoPoint? DegreesMinutesSeconds(string input)
    {
        MatchCollection parts = Dms().Matches(input);
        if (parts.Count != 2) return null;
        double? lat = null, lon = null;
        foreach (Match part in parts)
        {
            double value = double.Parse(part.Groups["d"].Value, CultureInfo.InvariantCulture)
                + (part.Groups["m"].Success ? double.Parse(part.Groups["m"].Value, CultureInfo.InvariantCulture) / 60 : 0)
                + (part.Groups["s"].Success ? double.Parse(part.Groups["s"].Value, CultureInfo.InvariantCulture) / 3600 : 0);
            string hemisphere = (part.Groups["h1"].Success ? part.Groups["h1"].Value : part.Groups["h2"].Value).ToUpperInvariant();
            switch (hemisphere)
            {
                case "N": lat = value; break;
                case "S": lat = -value; break;
                case "E": lon = value; break;
                case "W": lon = -value; break;
            }
        }
        return lat is { } la && lon is { } lo && GeoPoint.IsValid(la, lo) ? new GeoPoint(la, lo) : null;
    }

    private const string Number = @"-?\d{1,3}(?:\.\d+)?";

    [GeneratedRegex(@"^(?:https?://)?(?:maps\.app\.goo\.gl|goo\.gl/maps)/", RegexOptions.IgnoreCase, RegexTimeoutMs)]
    private static partial Regex ShortLink();

    [GeneratedRegex(@"!3d(?<lat>" + Number + @")!4d(?<lon>" + Number + ")", RegexOptions.None, RegexTimeoutMs)]
    private static partial Regex GooglePin();

    /// <summary>?q=, ?query=, ?ll=, ?sll=, ?destination=, ?cp= (Bing uses ~ between them).</summary>
    [GeneratedRegex(@"[?&](?:q|query|ll|sll|destination|daddr|cp)=(?<lat>" + Number + @")(?:,|%2C|~)\s*(?<lon>" + Number + ")",
        RegexOptions.IgnoreCase, RegexTimeoutMs)]
    private static partial Regex QueryPair();

    [GeneratedRegex(@"^geo:(?<lat>" + Number + "),(?<lon>" + Number + ")", RegexOptions.IgnoreCase, RegexTimeoutMs)]
    private static partial Regex GeoUri();

    [GeneratedRegex(@"[?&]mlat=(?<lat>" + Number + @")&mlon=(?<lon>" + Number + ")", RegexOptions.IgnoreCase, RegexTimeoutMs)]
    private static partial Regex OsmMarker();

    [GeneratedRegex(@"#map=\d+(?:\.\d+)?/(?<lat>" + Number + ")/(?<lon>" + Number + ")", RegexOptions.None, RegexTimeoutMs)]
    private static partial Regex OsmView();

    [GeneratedRegex(@"@(?<lat>" + Number + "),(?<lon>" + Number + ")", RegexOptions.None, RegexTimeoutMs)]
    private static partial Regex AtPair();

    /// <summary>Two decimal numbers, separated by a comma, semicolon or spaces (GEO's own form is "lat;lon").</summary>
    [GeneratedRegex(@"^\(?\s*(?<lat>" + Number + @")\s*[,;\s]\s*(?<lon>" + Number + @")\s*\)?$", RegexOptions.None, RegexTimeoutMs)]
    private static partial Regex Decimal();

    private const string DmsValue = """(?<d>\d{1,3}(?:\.\d+)?)\s*°\s*(?:(?<m>\d{1,2}(?:\.\d+)?)\s*['′]\s*)?(?:(?<s>\d{1,2}(?:\.\d+)?)\s*(?:"|″|''))?""";

    /// <summary>The hemisphere letter goes before ("N 38° 53.8'") or after ("38°53'51.7\"N"), not both: else "…' W 77°" gives W to the wrong one.</summary>
    [GeneratedRegex(@"(?:(?<h1>[NSEW])\s*" + DmsValue + "|" + DmsValue + @"\s*(?<h2>[NSEW])?)", RegexOptions.IgnoreCase, RegexTimeoutMs)]
    private static partial Regex Dms();

    /// <summary>Caps a match on pasted or synced text, so a pathological input fails fast instead of hanging.</summary>
    private const int RegexTimeoutMs = 1000;
}
