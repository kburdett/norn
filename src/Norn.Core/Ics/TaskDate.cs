namespace Norn.Core.Ics;

/// <summary>A start or due date as the user sets it: a day, and optionally a time of day.</summary>
public sealed record TaskDate(DateOnly Day, TimeOnly? Time = null);
