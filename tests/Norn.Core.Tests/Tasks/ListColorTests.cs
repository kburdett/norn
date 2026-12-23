using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

public class ListColorTests
{
    [Fact]
    public void ParsesRgbWithFullAlpha() => Assert.Equal(new Rgba(0x00, 0x82, 0xC9, 0xFF), ListColor.Parse("#0082C9"));

    [Fact]
    public void ParsesRgba() => Assert.Equal(new Rgba(0x4D, 0x70, 0x71, 0x80), ListColor.Parse("#4D707180"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("#12345")]
    [InlineData("#GGGGGG")]
    [InlineData("blue")]
    public void RejectsAnythingElse(string? value) => Assert.Null(ListColor.Parse(value));

    private static readonly Rgba s_dark = new(0x20, 0x20, 0x20, 0xFF);
    private static readonly Rgba s_light = new(0xF3, 0xF3, 0xF3, 0xFF);

    [Fact]
    public void AReadableColorIsLeftAlone()
    {
        Rgba yellow = new(0xFA, 0xCC, 0x15, 0xFF);
        Assert.Equal(yellow, ListColor.ReadableOn(yellow, s_dark));
    }

    [Fact]
    public void ADarkListColorIsLightenedOnADarkBackgroundUntilReadable()
    {
        Rgba teal = ListColor.Parse("#4D7071")!.Value; // the test server's list color
        Rgba shown = ListColor.ReadableOn(teal, s_dark);

        Assert.True(ListColor.Contrast(shown, s_dark) >= ListColor.ReadableContrast);
        Assert.True(shown.G > teal.G && shown.G >= shown.R); // lighter, still greenish
    }

    [Fact]
    public void ALightListColorIsDarkenedOnALightBackground()
    {
        Rgba pale = new(0xFA, 0xCC, 0x15, 0xFF);
        Rgba shown = ListColor.ReadableOn(pale, s_light);

        Assert.True(ListColor.Contrast(shown, s_light) >= ListColor.ReadableContrast);
        Assert.True(shown.R < pale.R);
    }

    [Theory]
    [InlineData("#1D4ED8", 255)]
    [InlineData("#7F1D1D", 255)]
    [InlineData("#FACC15", 0)]
    [InlineData("#808080", 0)] // the hardest to read on: still 4.5:1 with the better of the two
    public void TextOnAListColorIsBlackOrWhiteWhicheverIsReadable(string color, byte expected)
    {
        Rgba fill = ListColor.Parse(color)!.Value;
        Rgba text = ListColor.TextOn(fill);
        Assert.Equal(new Rgba(expected, expected, expected, 255), text);
        Assert.True(ListColor.Contrast(text, fill) >= ListColor.ReadableContrast);
    }

    [Fact]
    public void TransparencyIsDroppedForText() => Assert.Equal(255, ListColor.ReadableOn(new Rgba(255, 255, 255, 0x40), s_dark).A);
}
