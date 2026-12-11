using System.Globalization;
using SuperStatus.Data.Constants;

namespace SuperStatus.Services.Alerts;

/// <summary>#454: shared wording for alert messages across channels.</summary>
public static class AlertText
{
    /// <summary>#460: the headline verb for an alert. A degraded check is a WARNING (first
    /// alert) or STILL DEGRADED (reminder) — never DOWN. Down and recovery keep their
    /// pre-#460 words.</summary>
    public static string Verb(AlertTrigger trigger, AlertSeverity severity) => (trigger, severity) switch
    {
        (AlertTrigger.Recovery, _) => "RECOVERED",
        (AlertTrigger.Reminder, AlertSeverity.Degraded) => "STILL DEGRADED",
        (AlertTrigger.Reminder, _) => "STILL DOWN",
        (_, AlertSeverity.Degraded) => "WARNING",
        (AlertTrigger.Outage, _) => "OUTAGE",
        _ => "DOWN",
    };

    /// <summary>#460: the lower-case state word for sentences ("is still degraded").</summary>
    public static string StateWord(AlertSeverity severity) => severity switch
    {
        AlertSeverity.Up => "up",
        AlertSeverity.Degraded => "degraded",
        _ => "down",
    };

    /// <summary>#460: one-line explanation shown with a first warning.</summary>
    public const string DegradedExplanation = "Degraded: still up, but not fully healthy.";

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
