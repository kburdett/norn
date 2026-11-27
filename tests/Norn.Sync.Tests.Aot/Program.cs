// Runs the ADR 0003 fidelity checks as a Native AOT app. See Norn.Sync.Tests.Aot.csproj.
using Norn.Sync.Tests.Fidelity;

var inputs = FidelityChecks.LoadInputs(AppContext.BaseDirectory);
if (inputs.Count == 0)
{
    Console.Error.WriteLine("No inputs found next to the executable (corpus/, fixtures/).");
    return 2;
}

var checks = 0;
var failed = 0;

void Report(string input, string check, IReadOnlyList<string> failures)
{
    checks++;
    if (failures.Count == 0) return;
    failed++;
    Console.WriteLine($"FAIL {input} [{check}]");
    foreach (var failure in failures) Console.WriteLine($"    {failure}");
}

foreach (var input in inputs)
{
    Report(input.Name, "round-trip", FidelityChecks.CheckRoundTrip(input));
    foreach (var edit in TodoEdits.All) Report(input.Name, edit.Name, FidelityChecks.CheckEdit(input, edit));
}

Console.WriteLine($"{inputs.Count} inputs, {checks} checks, {failed} failed");
return failed == 0 ? 0 : 1;
