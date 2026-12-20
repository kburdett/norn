using System.Globalization;

namespace Norn.Core.Tasks;

/// <summary>Which web map opens locations and street addresses (a setting; Google by default).</summary>
public enum MapProvider
{
    Google,
    OpenStreetMap,
    Bing,
    Apple,
}

/// <summary>Links into each provider's web map: a point (coordinates) or a search (an address or place name).</summary>
public static class MapLinks
{
    public static string Name(MapProvider provider) => provider switch
    {
        MapProvider.OpenStreetMap => "OpenStreetMap",
        MapProvider.Bing => "Bing Maps",
        MapProvider.Apple => "Apple Maps",
        _ => "Google Maps",
    };

    /// <summary>The map at <paramref name="point"/>, with a pin on it.</summary>
    public static Uri Point(GeoPoint point, MapProvider provider)
    {
        ArgumentNullException.ThrowIfNull(point);
        string lat = point.Latitude.ToString("0.######", CultureInfo.InvariantCulture);
        string lon = point.Longitude.ToString("0.######", CultureInfo.InvariantCulture);
        return new Uri(provider switch
        {
            MapProvider.OpenStreetMap => $"https://www.openstreetmap.org/?mlat={lat}&mlon={lon}#map=17/{lat}/{lon}",
            MapProvider.Bing => $"https://www.bing.com/maps?cp={lat}~{lon}&lvl=17&sp=point.{lat}_{lon}",
            MapProvider.Apple => $"https://maps.apple.com/?ll={lat},{lon}&q={lat},{lon}",
            _ => $"https://www.google.com/maps/search/?api=1&query={lat},{lon}",
        });
    }

    /// <summary>A search for <paramref name="place"/> (a street address or a place name).</summary>
    public static Uri Search(string place, MapProvider provider)
    {
        ArgumentNullException.ThrowIfNull(place);
        string query = Uri.EscapeDataString(place.Trim());
        return new Uri(provider switch
        {
            MapProvider.OpenStreetMap => "https://www.openstreetmap.org/search?query=" + query,
            MapProvider.Bing => "https://www.bing.com/maps?q=" + query,
            MapProvider.Apple => "https://maps.apple.com/?q=" + query,
            _ => "https://www.google.com/maps/search/?api=1&query=" + query,
        });
    }
}
