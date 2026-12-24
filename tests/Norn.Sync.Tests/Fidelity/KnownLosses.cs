namespace Norn.Sync.Tests.Fidelity;

/// <summary>
/// Changes in meaning that Ical.Net is known to make, and that Norn accepts (design: "Ical.Net"). Each one is
/// listed exactly. A new difference fails the fidelity tests, and so does a listed difference
/// that no longer happens (remove it from here, e.g. after an Ical.Net fix).
/// </summary>
public static class KnownLosses
{
    private static readonly Dictionary<string, HashSet<string>> s_byInput = new(StringComparer.Ordinal)
    {
        // A multi-valued parameter on an X- property (OTHER=1,2: two values) is written back as
        // one quoted value (OTHER="1,2"). Not seen in real task data.
        ["fixtures/synthetic-edge-cases.ics"] = new(StringComparer.Ordinal)
        {
            @"/VCALENDAR[#1]/VTODO[synthetic-1@norn.invalid]  - X-TEST-PARAMS;OTHER=1,2;X-PARAM=""a:b"":value\, with comma",
            @"/VCALENDAR[#1]/VTODO[synthetic-1@norn.invalid]  + X-TEST-PARAMS;OTHER=""1,2"";X-PARAM=""a:b"":value\, with comma",

            // An X- property's VALUE=URI is ignored and its value escaped as TEXT, so the comma in
            // Apple Reminders' location URI (geo:lat,lon) gains a literal backslash. Affects only
            // tasks created in Apple Reminders. Accepted 2026-11-27; still present in 6.0.0-pre.2.
            @"/VCALENDAR[#1]/VTODO[synthetic-1@norn.invalid]/VALARM[#3]  - X-APPLE-STRUCTURED-LOCATION;VALUE=URI;"
                + @"X-ADDRESS=1600 Pennsylvania Ave NW\\nWashington DC 20500\\nUnited States;"
                + @"X-APPLE-RADIUS=141.1748408176572;X-APPLE-REFERENCEFRAME=1;X-TITLE=The White House:geo:38.897684,-77.036574",
            @"/VCALENDAR[#1]/VTODO[synthetic-1@norn.invalid]/VALARM[#3]  + X-APPLE-STRUCTURED-LOCATION;VALUE=URI;"
                + @"X-ADDRESS=1600 Pennsylvania Ave NW\\nWashington DC 20500\\nUnited States;"
                + @"X-APPLE-RADIUS=141.1748408176572;X-APPLE-REFERENCEFRAME=1;X-TITLE=The White House:geo:38.897684\,-77.036574",
        },
    };

    public static IReadOnlySet<string> For(string inputName) =>
        s_byInput.TryGetValue(inputName, out HashSet<string>? losses) ? losses : new HashSet<string>();
}
