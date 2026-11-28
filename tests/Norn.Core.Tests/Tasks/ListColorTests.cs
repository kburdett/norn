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
}
