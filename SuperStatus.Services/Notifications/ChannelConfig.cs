using System.Text.Json;
using SuperStatus.Data.Constants;

namespace SuperStatus.Services.Notifications;

/// <summary>
/// #343 Phase 5: shared helpers for the chat-channel providers (Slack / Discord /
/// Telegram) — read a string value out of the channel's stored <c>ConfigJson</c> (written
/// by the schema-driven form via <c>ProviderConfigWriter</c>, keyed by
/// <c>ConfigField.Key</c>), and build the human alert message from a
/// <see cref="NotificationContext"/>.
/// </summary>
internal static class ChannelConfig
{
    /// <summary>Read a string config value by key; tolerant of null/blank/malformed JSON
    /// (returns empty) so a bad row degrades to a calm Skipped rather than throwing.</summary>
    public static string Get(string? configJson, string key)
    {
        if (string.IsNullOrWhiteSpace(configJson)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(configJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(key, out var value)
                && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString() ?? string.Empty;
            }
        }
        catch (JsonException) { }
        return string.Empty;
    }

    /// <summary>The plain-text alert message the chat channels post — check title, the
    /// trigger, and the URL (recovery reads as a recovery). #460: a degraded check reads as
    /// a warning (<c>WARNING:</c> / <c>STILL DEGRADED:</c>), never as down.</summary>
    public static string Message(NotificationContext context)
    {
        var check = context.Check;
        bool recovered = context.Trigger == AlertTrigger.Recovery;
        bool degraded = context.Severity == AlertSeverity.Degraded;
        string head = recovered
            ? $"Recovered: {check.Title}"
            : $"{Alerts.AlertText.Verb(context.Trigger, context.Severity)}: {check.Title}";
        string tail = recovered
            ? string.Empty
            : degraded
                ? $"\n{Alerts.AlertText.DegradedExplanation}"
                : $"\nConsecutive failures: {check.ConsecutiveFailures}";
        // #454: a reminder says how long the check has been down (#460: or degraded).
        if (context.Trigger == AlertTrigger.Reminder
            && Alerts.AlertText.DownFor(check.DownSinceUtc, DateTime.UtcNow) is { } downFor)
            tail = degraded
                ? $"\nDegraded for {downFor}"
                : $"\nStill down for {downFor}{tail}";
        return $"{head}\n{check.StatusCheckUrl}{tail}";
    }
}
