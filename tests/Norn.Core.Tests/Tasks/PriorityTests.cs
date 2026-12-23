using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

public class PriorityTests
{
    [Theory]
    [InlineData(null, Priority.None)]
    [InlineData(0, Priority.None)]
    [InlineData(1, Priority.High)]
    [InlineData(2, Priority.High)] // another app's PRIORITY:2 is still high
    [InlineData(4, Priority.High)]
    [InlineData(5, Priority.Medium)]
    [InlineData(6, Priority.Low)]
    [InlineData(9, Priority.Low)]
    public void RfcValuesFallIntoLevels(int? rfc, int level) => Assert.Equal(level, Priority.Level(rfc));

    [Theory]
    [InlineData(Priority.None, null)]
    [InlineData(Priority.Low, 9)]
    [InlineData(Priority.Medium, 5)]
    [InlineData(Priority.High, 1)]
    public void LevelsAreWrittenAsTasksOrgWritesThem(int level, int? rfc)
    {
        Assert.Equal(rfc, Priority.ToRfc(level));
        Assert.Equal(level, Priority.Level(rfc));
    }

    [Theory]
    [InlineData(Priority.None, "No priority")]
    [InlineData(Priority.Low, "Low priority")]
    [InlineData(Priority.Medium, "Medium priority")]
    [InlineData(Priority.High, "High priority")]
    public void LevelsInWords(int level, string text) => Assert.Equal(text, Priority.Describe(level));

    [Fact]
    public void OnlyFourLevels() => Assert.Throws<ArgumentOutOfRangeException>(() => Priority.ToRfc(5));
}
