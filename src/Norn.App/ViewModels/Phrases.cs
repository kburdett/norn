using System.Globalization;

namespace Norn.App.ViewModels;

/// <summary>Wording used in more than one place.</summary>
internal static class Phrases
{
    /// <summary>"1 task", "3 tasks".</summary>
    public static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    /// <summary>"2 changes not synced"; empty when everything is on the server.</summary>
    public static string NotSynced(int changes) => changes == 0 ? "" : $"{Count(changes, "change")} not synced";

    /// <summary>A name's first letter, as a capital, or its first emoji; empty for an empty name.</summary>
    public static string Initial(string name) => StringInfo.GetNextTextElement(name.TrimStart()).ToUpper(CultureInfo.CurrentCulture);

    /// <summary>"2:15 PM", in local time.</summary>
    public static string Time(DateTimeOffset when) => when.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
}
