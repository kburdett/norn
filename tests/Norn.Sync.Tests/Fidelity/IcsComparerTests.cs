namespace Norn.Sync.Tests.Fidelity;

/// <summary>
/// The comparer is the safety net for ADR 0003, so it gets its own tests: it must ignore what
/// RFC 5545 treats as equivalent, and catch everything else.
/// </summary>
public class IcsComparerTests
{
    private static string Todo(params string[] properties) =>
        string.Join("\r\n", ["BEGIN:VCALENDAR", "VERSION:2.0", "BEGIN:VTODO", "UID:t@norn.invalid", .. properties, "END:VTODO", "END:VCALENDAR", ""]);

    private static List<string> Diff(string a, string b) =>
        IcsComparer.Compare(a, b).Select(d => d.ToString()).ToList();

    [Fact]
    public void IdenticalTextHasNoDifferences()
    {
        string text = Todo("SUMMARY:Same", "X-FOO;A=1:bar");
        Assert.Empty(Diff(text, text));
    }

    [Fact]
    public void IgnoresPropertyOrderFoldingAndNameCase()
    {
        string a = Todo("SUMMARY:A long summary that gets folded", "PRIORITY:1");
        string b = Todo("priority:1", "summary:A long summary\r\n  that gets folded");
        Assert.Empty(Diff(a, b));
    }

    [Fact]
    public void IgnoresParameterOrderCaseAndUnneededQuotes()
    {
        Assert.Empty(Diff(Todo("X-FOO;A=1;B=2:v"), Todo("X-FOO;b=\"2\";a=1:v")));
    }

    [Fact]
    public void QuotedCommaIsOneValueNotTwo()
    {
        Assert.Equal(2, Diff(Todo("X-FOO;OTHER=1,2:v"), Todo("X-FOO;OTHER=\"1,2\":v")).Count);
    }

    [Fact]
    public void IgnoresDefaultValueParameter()
    {
        Assert.Empty(Diff(Todo("DUE;VALUE=DATE-TIME:20261210T170000"), Todo("DUE:20261210T170000")));
    }

    [Fact]
    public void ExplicitNonDefaultValueParameterMatters()
    {
        Assert.NotEmpty(Diff(Todo("DUE;VALUE=DATE:20261210"), Todo("DUE:20261210")));
    }

    [Fact]
    public void IgnoresRecurPartOrderButNotValues()
    {
        Assert.Empty(Diff(Todo("RRULE:FREQ=WEEKLY;BYDAY=MO,WE;COUNT=3"), Todo("RRULE:COUNT=3;BYDAY=WE,MO;FREQ=WEEKLY")));
        Assert.NotEmpty(Diff(Todo("RRULE:FREQ=WEEKLY;COUNT=3"), Todo("RRULE:FREQ=WEEKLY;COUNT=2")));
    }

    [Fact]
    public void IgnoresGeoPrecisionButNotValues()
    {
        Assert.Empty(Diff(Todo("GEO:40.7128;-74.0060"), Todo("GEO:40.712800;-74.006")));
        Assert.NotEmpty(Diff(Todo("GEO:40.7128;-74.0060"), Todo("GEO:40.7129;-74.0060")));
    }

    [Fact]
    public void DetectsChangedValue()
    {
        Assert.Equal(
            ["/VCALENDAR[#1]/VTODO[t@norn.invalid]  - SUMMARY:Old", "/VCALENDAR[#1]/VTODO[t@norn.invalid]  + SUMMARY:New"],
            Diff(Todo("SUMMARY:Old"), Todo("SUMMARY:New")));
    }

    [Fact]
    public void DetectsChangedEscaping()
    {
        Assert.NotEmpty(Diff(Todo("SUMMARY:a\\, b"), Todo("SUMMARY:a, b")));
    }

    [Fact]
    public void DetectsDroppedParameterAndProperty()
    {
        Assert.NotEmpty(Diff(Todo("LOCATION;X-CUSTOM=keep:Kitchen"), Todo("LOCATION:Kitchen")));
        Assert.NotEmpty(Diff(Todo("SUMMARY:s", "X-FOO:bar"), Todo("SUMMARY:s")));
    }

    [Fact]
    public void DetectsDuplicatePropertyBecomingSingle()
    {
        Assert.NotEmpty(Diff(Todo("COMMENT:a", "COMMENT:a"), Todo("COMMENT:a")));
    }

    [Fact]
    public void DetectsMissingComponent()
    {
        string a = Todo("SUMMARY:s", "BEGIN:VALARM", "ACTION:DISPLAY", "TRIGGER:-PT5M", "END:VALARM");
        List<string> diffs = Diff(a, Todo("SUMMARY:s"));
        Assert.Equal(2, diffs.Count);
        Assert.All(diffs, d => Assert.Contains("/VALARM[#1]  - ", d, StringComparison.Ordinal));
    }

    [Fact]
    public void MatchesTasksByUidNotPosition()
    {
        const string A = "BEGIN:VTODO\r\nUID:a\r\nSUMMARY:A\r\nEND:VTODO\r\n";
        const string B = "BEGIN:VTODO\r\nUID:b\r\nSUMMARY:B\r\nEND:VTODO\r\n";
        Assert.Empty(Diff($"BEGIN:VCALENDAR\r\n{A}{B}END:VCALENDAR\r\n", $"BEGIN:VCALENDAR\r\n{B}{A}END:VCALENDAR\r\n"));
    }

    [Fact]
    public void RejectsMalformedLine()
    {
        Assert.Throws<FormatException>(() => IcsComparer.Compare(Todo("NO-COLON-HERE"), Todo()));
    }
}
