using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

/// <summary>Reading coordinates out of pasted text, offline (design: "Location").</summary>
public class GeoInputTests
{
    private static GeoPoint Read(string text)
    {
        Assert.True(GeoInput.TryParse(text, out GeoPoint? point, out GeoInputProblem problem), $"Couldn't read: {text} ({problem})");
        return point!;
    }

    private static void AssertNear(double latitude, double longitude, GeoPoint point)
    {
        Assert.Equal(latitude, point.Latitude, 4);
        Assert.Equal(longitude, point.Longitude, 4);
    }

    [Theory]
    [InlineData("38.8977, -77.0365")]
    [InlineData("38.8977,-77.0365")]
    [InlineData("  38.8977 -77.0365 ")]
    [InlineData("(38.8977, -77.0365)")]
    [InlineData("38.8977;-77.0365")]
    [InlineData("geo:38.8977,-77.0365")]
    [InlineData("geo:38.8977,-77.0365?z=17")]
    [InlineData("https://www.google.com/maps/@38.8977,-77.0365,17z")]
    [InlineData("https://www.google.com/maps/search/?api=1&query=38.8977,-77.0365")]
    [InlineData("https://www.google.com/maps?q=38.8977%2C-77.0365")]
    [InlineData("https://maps.apple.com/?ll=38.8977,-77.0365&q=Dropped%20Pin")]
    [InlineData("https://www.openstreetmap.org/#map=17/38.8977/-77.0365")]
    [InlineData("https://www.openstreetmap.org/?mlat=38.8977&mlon=-77.0365#map=17/38.9/-77.1")]
    [InlineData("https://www.bing.com/maps?cp=38.8977~-77.0365&lvl=17")]
    [InlineData("38.8977° N, 77.0365° W")]
    [InlineData("38°53'51.7\"N 77°02'11.4\"W")]
    [InlineData("N 38° 53.862' W 77° 2.19'")]
    public void ReadsTheCommonForms(string text) => AssertNear(38.8977, -77.0365, Read(text));

    [Fact]
    public void AGooglePlaceLinkUsesThePinNotTheMapCentre()
    {
        string link = "https://www.google.com/maps/place/The+White+House/@38.8970,-77.0400,17z/data=!3m1!4b1!4m6!3m5!1s0x0:0x0!8m2!3d38.8976763!4d-77.0365298";
        AssertNear(38.8976763, -77.0365298, Read(link));
    }

    [Fact]
    public void SouthernAndEasternHemispheresAreSignedCorrectly()
    {
        AssertNear(-33.8568, 151.2153, Read("33°51'24.5\"S 151°12'55.1\"E"));
        AssertNear(-33.8568, 151.2153, Read("-33.8568, 151.2153"));
    }

    [Theory]
    [InlineData("https://maps.app.goo.gl/AbCdEf123", GeoInputProblem.ShortLink)]
    [InlineData("goo.gl/maps/AbCdEf123", GeoInputProblem.ShortLink)]
    [InlineData("", GeoInputProblem.Empty)]
    [InlineData("   ", GeoInputProblem.Empty)]
    [InlineData("1600 Pennsylvania Ave", GeoInputProblem.NotRecognized)]
    [InlineData("95.0, 10.0", GeoInputProblem.NotRecognized)]
    [InlineData("45.0, 190.0", GeoInputProblem.NotRecognized)]
    [InlineData("38°53'51.7\"N", GeoInputProblem.NotRecognized)]
    public void SaysWhyItCantReadSomething(string text, GeoInputProblem expected)
    {
        Assert.False(GeoInput.TryParse(text, out GeoPoint? point, out GeoInputProblem problem));
        Assert.Null(point);
        Assert.Equal(expected, problem);
    }

    [Fact]
    public void ShowsWithSixDecimals() => Assert.Equal("38.897676, -77.03653", new GeoPoint(38.89767634, -77.0365298).ToString());

    [Theory]
    [InlineData(MapProvider.Google, "https://www.google.com/maps/search/?api=1&query=38.897676,-77.03653")]
    [InlineData(MapProvider.OpenStreetMap, "https://www.openstreetmap.org/?mlat=38.897676&mlon=-77.03653#map=17/38.897676/-77.03653")]
    [InlineData(MapProvider.Bing, "https://www.bing.com/maps?cp=38.897676~-77.03653&lvl=17&sp=point.38.897676_-77.03653")]
    [InlineData(MapProvider.Apple, "https://maps.apple.com/?ll=38.897676,-77.03653&q=38.897676,-77.03653")]
    public void LinksAPointInEachProvider(MapProvider provider, string expected) =>
        Assert.Equal(expected, MapLinks.Point(new GeoPoint(38.89767634, -77.0365298), provider).OriginalString);

    [Theory]
    [InlineData(MapProvider.Google, "https://www.google.com/maps/search/?api=1&query=1600%20Pennsylvania%20Ave%20NW")]
    [InlineData(MapProvider.OpenStreetMap, "https://www.openstreetmap.org/search?query=1600%20Pennsylvania%20Ave%20NW")]
    [InlineData(MapProvider.Bing, "https://www.bing.com/maps?q=1600%20Pennsylvania%20Ave%20NW")]
    [InlineData(MapProvider.Apple, "https://maps.apple.com/?q=1600%20Pennsylvania%20Ave%20NW")]
    public void SearchesInEachProvider(MapProvider provider, string expected) =>
        Assert.Equal(expected, MapLinks.Search(" 1600 Pennsylvania Ave NW ", provider).OriginalString);
}
