using Norn.Core.Ics;
using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

public sealed class RescheduleTests
{
    private static TaskDate Dec(int day, int? hour = null) => new(new DateOnly(2026, 12, day), hour is { } h ? new TimeOnly(h, 0) : null);

    [Fact]
    public void KeepsTheDueTime() =>
        Assert.Equal((null, Dec(24, 17)), Reschedule.To(null, Dec(22, 17), Dec(24).Day, repeats: false));

    [Fact]
    public void ATaskWithNoDatesGetsADueDay() =>
        Assert.Equal((null, Dec(24)), Reschedule.To(null, null, Dec(24).Day, repeats: false));

    [Fact]
    public void AOneOffKeepsItsStartWhenItStillComesFirst() =>
        Assert.Equal((Dec(20), Dec(28)), Reschedule.To(Dec(20), Dec(22), Dec(28).Day, repeats: false));

    [Fact]
    public void AStartThatWouldComeAfterTheDueDateMovesAlong() =>
        Assert.Equal((Dec(21), Dec(22)), Reschedule.To(Dec(27), Dec(28), Dec(22).Day, repeats: false));

    [Fact]
    public void AStartWithNoDueDateMovesToTheNewDay() =>
        Assert.Equal((Dec(22), Dec(22)), Reschedule.To(Dec(27), null, Dec(22).Day, repeats: false));

    [Fact]
    public void ARepeatingTaskKeepsTheGap() =>
        Assert.Equal((Dec(26), Dec(28)), Reschedule.To(Dec(20), Dec(22), Dec(28).Day, repeats: true));

    [Fact]
    public void DatesAlreadyOutOfOrderEndTogether() =>
        Assert.Equal((Dec(22, 9), Dec(22, 9)), Reschedule.To(Dec(27), Dec(25, 9), Dec(22).Day, repeats: false));

    [Theory]
    [InlineData(20, 21)] // Sunday
    [InlineData(21, 28)] // a Monday goes to the next one
    [InlineData(22, 28)]
    [InlineData(26, 28)]
    public void NextWeekIsMondayAsInQuickAdd(int today, int monday)
    {
        Assert.Equal(Dec(monday).Day, Reschedule.NextWeek(Dec(today).Day));
        Assert.Equal(Dec(monday), QuickAdd.Parse("x next week", Dec(today).Day, []).Due);
    }
}
