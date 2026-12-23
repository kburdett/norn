using System.Globalization;
using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

/// <summary>Links into each web map.</summary>
public class MapLinksTests
{
    [Theory]
    [InlineData(MapProvider.Google, "https://www.google.com/maps/search/?api=1&query=40.5,-73.25")]
    [InlineData(MapProvider.OpenStreetMap, "https://www.openstreetmap.org/?mlat=40.5&mlon=-73.25#map=17/40.5/-73.25")]
    [InlineData(MapProvider.Bing, "https://www.bing.com/maps?cp=40.5~-73.25&lvl=17&sp=point.40.5_-73.25")]
    [InlineData(MapProvider.Apple, "https://maps.apple.com/?ll=40.5,-73.25&q=40.5,-73.25")]
    public void APointOpensWithDecimalPointsInEveryCulture(MapProvider provider, string expected)
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE"); // writes 40,5
            Assert.Equal(expected, MapLinks.Point(new GeoPoint(40.5, -73.25), provider).OriginalString);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData(MapProvider.Google, "https://www.google.com/maps/search/?api=1&query=Caf%C3%A9%20%26%20Bar")]
    [InlineData(MapProvider.OpenStreetMap, "https://www.openstreetmap.org/search?query=Caf%C3%A9%20%26%20Bar")]
    [InlineData(MapProvider.Bing, "https://www.bing.com/maps?q=Caf%C3%A9%20%26%20Bar")]
    [InlineData(MapProvider.Apple, "https://maps.apple.com/?q=Caf%C3%A9%20%26%20Bar")]
    public void APlaceIsSearchedForEscaped(MapProvider provider, string expected) =>
        Assert.Equal(expected, MapLinks.Search(" Café & Bar ", provider).OriginalString);

    [Fact]
    public void EveryMapHasItsOwnName() =>
        Assert.Equal(["Google Maps", "OpenStreetMap", "Bing Maps", "Apple Maps"], Enum.GetValues<MapProvider>().Select(MapLinks.Name));
}
