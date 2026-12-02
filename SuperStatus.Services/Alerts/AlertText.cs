using System.Globalization;

namespace SuperStatus.Services.Alerts;

/// <summary>#454: shared wording for alert messages across channels.</summary>
public static class AlertText
{
    /// <summary>Compact human duration of an outage so far ("45m", "2h 5m", "3d 4h"),
    /// or <c>null</c> when the check has no down-since stamp.</summary>
    public static string? DownFor(DateTime? downSinceUtc, DateTime nowUtc)
    {
        if (downSinceUtc is not { } since)
            return null;
        var d = nowUtc - since;
        if (d < TimeSpan.Zero)
            d = TimeSpan.Zero;
        if (d.TotalDays >= 1)
            return string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalDays}d {d.Hours}h");
        if (d.TotalHours >= 1)
            return string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalHours}h {d.Minutes}m");
        return string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, (int)Math.Round(d.TotalMinutes))}m");
    }
}
