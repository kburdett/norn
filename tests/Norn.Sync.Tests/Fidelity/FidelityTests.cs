namespace Norn.Sync.Tests.Fidelity;

/// <summary>
/// Ical.Net (see the design's section on it) must keep the meaning of every property Norn doesn't mean to change.
/// These tests also run as Native AOT (Norn.Tests.Aot), which is how Norn ships.
/// </summary>
public class FidelityTests
{
    private static readonly IReadOnlyList<FidelityInput> s_inputs = FidelityChecks.LoadInputs(AppContext.BaseDirectory);

    public static TheoryData<string> InputNames()
    {
        TheoryData<string> data = new();
        foreach (FidelityInput input in s_inputs) data.Add(input.Name);
        return data;
    }

    public static TheoryData<string, string> InputsAndEdits()
    {
        TheoryData<string, string> data = new();
        foreach (FidelityInput input in s_inputs)
        {
            foreach (TodoEdit edit in TodoEdits.All) data.Add(input.Name, edit.Name);
        }
        return data;
    }

    [Fact]
    public void InputsIncludeCorpusAndFixtures()
    {
        Assert.Contains(s_inputs, i => i.Name.StartsWith("corpus/", StringComparison.Ordinal));
        Assert.Contains(s_inputs, i => i.Name.StartsWith("fixtures/", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(InputNames))]
    public void RoundTripKeepsMeaning(string input)
    {
        AssertNoFailures(FidelityChecks.CheckRoundTrip(Find(input)));
    }

    [Theory]
    [MemberData(nameof(InputsAndEdits))]
    public void EditChangesOnlyItsOwnProperties(string input, string edit)
    {
        AssertNoFailures(FidelityChecks.CheckEdit(Find(input), TodoEdits.Get(edit)));
    }

    private static FidelityInput Find(string name) => s_inputs.Single(i => i.Name == name);

    private static void AssertNoFailures(IReadOnlyList<string> failures) =>
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
}
