namespace LightSwitch.Core;

public static class ScheduleMath
{
    /// <summary>
    /// Whether <paramref name="nowMinutes"/> falls in the light window.
    /// Handles windows that cross midnight (light 20:00 -> dark 07:00).
    /// </summary>
    public static bool ShouldBeLight(int nowMinutes, int lightMinutes, int darkMinutes)
    {
        var light = NormalizeMinutes(lightMinutes);
        var dark = NormalizeMinutes(darkMinutes);
        var now = NormalizeMinutes(nowMinutes);

        return light < dark
            ? now >= light && now < dark
            : now >= light || now < dark;
    }

    public static int NormalizeMinutes(int minutes)
    {
        var normalized = minutes % 1440;
        return normalized < 0 ? normalized + 1440 : normalized;
    }

    public static string FormatMinutes(int minutes) =>
        TimeSpan.FromMinutes(NormalizeMinutes(minutes)).ToString(@"hh\:mm");

    /// <summary>The next light or dark boundary strictly after <paramref name="now"/>.</summary>
    public static DateTime NextBoundary(DateTime now, int lightMinutes, int darkMinutes)
    {
        var nextLight = NextOccurrence(now, lightMinutes);
        var nextDark = NextOccurrence(now, darkMinutes);
        return nextLight <= nextDark ? nextLight : nextDark;
    }

    private static DateTime NextOccurrence(DateTime now, int minutes)
    {
        var candidate = now.Date.AddMinutes(NormalizeMinutes(minutes));
        return candidate <= now ? candidate.AddDays(1) : candidate;
    }
}
