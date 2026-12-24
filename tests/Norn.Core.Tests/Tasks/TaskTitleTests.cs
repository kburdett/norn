using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

public sealed class TaskTitleTests
{
    [Theory]
    [InlineData("Buy milk", "Buy milk")]
    [InlineData(null, "(no title)")]
    [InlineData("", "(no title)")]
    [InlineData("  ", "(no title)")]
    public void ATaskWithoutATitleSaysSo(string? summary, string shown) => Assert.Equal(shown, TaskTitle.Of(summary));
}
