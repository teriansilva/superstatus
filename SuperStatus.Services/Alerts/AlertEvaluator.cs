using Microsoft.Extensions.Logging;
using SuperStatus.Data.Constants;
using SuperStatus.Data.Entities;
using SuperStatus.Data.Repositories;
using SuperStatus.Services.Notifications;

namespace SuperStatus.Services.Alerts;

/// <summary>
/// Issue #241/#253: evaluates a check's alert rules once per tick and records the
/// decision to <see cref="AlertDeliveryLog"/>. #291 Phase A: delivery targets are
/// resolved ONLY through the StatusCheck↔AlertProfile link table — each linked
/// profile decides (fires / throttles / dedups) independently against its own
/// link anchors. The alert RULES and the outage state stay per-check. A fired
/// decision is dispatched to each of the profile's enabled channels through the
/// <see cref="AlertDeliveryDispatcher"/> (#456; it resolves the channel's provider from
/// the registry, #343 Phase 1) — the provider delivers and each attempt's
/// <see cref="NotificationSendResult"/> is mapped to an audit row. #343 Phase 3: the enabled channels + their per-channel config come
/// from the profile's <see cref="AlertProfileChannel"/> collection (source of truth),
/// not the deprecated boolean columns; email resolves its recipients from the email
/// channel's config. Behavior is unchanged (the collection is backfilled 1:1 from the
/// columns). Mirrors the webhook gate→throttle→log shape
/// (<see cref="StatusCheckService"/>).
/// </summary>
public interface IAlertEvaluator
{
    Task EvaluateAsync(StatusCheck check, FailType failType, CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class AlertEvaluator(
    IStatusCheckLinkRepository linkRepository,
    IAlertDeliveryLogRepository alertDeliveryLogRepository,
    AlertDeliveryDispatcher dispatcher,
    ILogger<AlertEvaluator> logger) : IAlertEvaluator
{
    public async Task EvaluateAsync(StatusCheck check, FailType failType, CancellationToken cancellationToken = default)
    {
        // #460: up / degraded / down — degraded alerts read as a warning, never DOWN.
        var current = AlertSeverities.From(failType);
        bool isFailure = current != AlertSeverity.Up;

        // #291: no links → inert engine. Default-off stays default-off: a new
        // check has no links, so no rows and no behavior change.
        var links = await linkRepository.GetAlertProfileLinksAsync(check.Id, cancellationToken);
        if (links.Count == 0)
        {
            // Keep the legacy anchors honest while inert (Hermes, PR #294): a
            // healthy tick ends any legacy outage episode the same way the old
            // engine's recovery would have — otherwise a later first-time link
            // seeds the stale episode and replays its recovery.
            if (!isFailure && check.AlertedOutageDownSinceUtc is not null)
            {
                check.AlertedOutageDownSinceUtc = null;
                await linkRepository.SaveChangesAsync(cancellationToken);
            }
            return;
        }

        var now = DateTime.UtcNow;
        bool anchorsChanged = false;
        var pending = new List<(AlertProfile Profile, AlertDecision Decision, List<AlertProfileChannel> Channels)>();

        foreach (var link in links)
        {
            var profile = link.AlertProfile!;
            var channels = EnabledChannels(profile);

            // Channels gate DELIVERY/logging, not state hygiene. A channel-less
            // profile is inert on failures (no rows), but a healthy tick still
            // clears its stale episode marker — otherwise enabling a channel
            // later could replay an old recovery. (Same rule as pre-#291.)
            if (channels.Count == 0)
            {
                // #460: the handled severity is part of the episode — cleared with it, so a
                // disable → recover → re-enable can't carry a stale severity forward.
                if (!isFailure && (link.AlertedOutageDownSinceUtc is not null || link.AlertedSeverity is not null))
                {
                    link.AlertedOutageDownSinceUtc = null;
                    link.AlertedSeverity = null;
                    anchorsChanged = true;
                }
                continue;
            }

            // Per-link anchors → each linked profile throttles/dedups independently.
            var decision = AlertRules.Decide(check, current, now, link.AlertedOutageDownSinceUtc, link.AlertLastFiredUtc, link.AlertedSeverity);

            if (decision.WriteAlertedOutage)
            {
                link.AlertedOutageDownSinceUtc = decision.AlertedOutageDownSinceUtc;
                link.AlertedSeverity = decision.AlertedSeverity;
                anchorsChanged = true;
            }
            if (decision.WriteAlertLastFired)
            {
                link.AlertLastFiredUtc = decision.AlertLastFiredUtc;
                anchorsChanged = true;
            }

            if (decision.Action != AlertAction.None)
                pending.Add((profile, decision, channels));
        }

        // Persist the dedup/throttle bookkeeping BEFORE delivering (the link rows
        // are tracked) — same ordering as the pre-#291 per-check write.
        if (anchorsChanged)
            await linkRepository.SaveChangesAsync(cancellationToken);

        // #456: snapshot plain inputs and deliver to every profile's channels at once (the
        // dispatcher bounds, retries and isolates the attempts; none of them touches this
        // evaluator's DbContext). The anchors above are already saved, so when every attempt
        // fails the outage gets no further alert unless reminders are on.
        var snapshot = SnapshotForDelivery(check);
        var deliveries = pending
            .Where(p => p.Decision.Action != AlertAction.Suppress)
            .SelectMany(p => p.Channels.Select(c => ToDelivery(snapshot, p.Profile.Id, c, p.Decision.Trigger, p.Decision.Severity)))
            .ToList();
        var attempts = await dispatcher.DeliverAsync(deliveries, cancellationToken);

        // Audit sequentially on this scope's DbContext: one row per attempt.
        int next = 0;
        foreach (var (profile, decision, channels) in pending)
        {
            foreach (var channel in channels)
            {
                // Throttle-suppressed: one Skipped row per channel, no delivery.
                if (decision.Action == AlertAction.Suppress)
                {
                    await SaveLogAsync(NoDeliveryLog(check.Id, profile.Id, channel.ProviderType, decision.Trigger, decision.Severity, now, AlertOutcome.Skipped, "throttled"));
                    continue;
                }

                // The Sent/Skipped/Failed → audit mapping is byte-identical to the pre-#343
                // per-channel code (a guard skip stays Skipped; an attempted-but-errored
                // send stays Failed).
                foreach (var (attemptedUtc, result) in attempts[next++])
                {
                    var (outcome, reason, error) = result.Outcome switch
                    {
                        NotificationOutcome.Sent => (AlertOutcome.Fired, "sent", (string?)null),
                        NotificationOutcome.Skipped => (AlertOutcome.Skipped, result.Detail, (string?)null),
                        _ => (AlertOutcome.Failed, (string?)null, result.Detail),
                    };
                    await SaveLogAsync(new AlertDeliveryLog
                    {
                        StatusCheckId = check.Id,
                        AlertProfileId = profile.Id,
                        ChannelTypeId = channel.ProviderType,
                        Trigger = decision.Trigger,
                        Severity = decision.Severity,
                        AttemptedUtc = attemptedUtc,
                        Target = string.IsNullOrEmpty(result.Target) ? null : result.Target,
                        Outcome = outcome,
                        Reason = reason,
                        ErrorMessage = error,
                    });
                }
            }
        }

        // Host shutdown: the attempts that finished are logged, the rest is dropped.
        if (deliveries.Count > 0)
            cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>#291: email uses the profile's recipients (empty ⇒ site default); the other
    /// channels read their own ConfigJson (web push ignores both).</summary>
    private static AlertDelivery ToDelivery(StatusCheck check, long profileId, AlertProfileChannel channel, AlertTrigger trigger, AlertSeverity severity)
    {
        string? recipients = null;
        if (string.Equals(channel.ProviderType, NotificationChannelTypes.Email, StringComparison.OrdinalIgnoreCase))
        {
            var settings = EmailChannelSettings.FromJson(channel.ConfigJson);
            recipients = settings.UsesSiteDefault ? string.Empty : settings.Recipients;
        }
        return new AlertDelivery(check, profileId, channel.ProviderType, trigger, recipients, channel.ConfigJson) { Severity = severity };
    }

    /// <summary>#456: a detached copy with what the channels render, so a send (a late one
    /// may outlive this scope) never reads the tracked entity.</summary>
    private static StatusCheck SnapshotForDelivery(StatusCheck check) => new()
    {
        Id = check.Id,
        Title = check.Title,
        StatusCheckUrl = check.StatusCheckUrl,
        ConsecutiveFailures = check.ConsecutiveFailures,
        DownSinceUtc = check.DownSinceUtc,
    };

    private static AlertDeliveryLog NoDeliveryLog(long checkId, long profileId, string channelTypeId, AlertTrigger trigger, AlertSeverity severity, DateTime now, AlertOutcome outcome, string reason)
        => new()
        {
            StatusCheckId = checkId,
            AlertProfileId = profileId,
            ChannelTypeId = channelTypeId,
            Trigger = trigger,
            Severity = severity,
            AttemptedUtc = now,
            Target = null,
            Outcome = outcome,
            Reason = reason,
        };

    /// <summary>The profile's enabled delivery channels, ordered deterministically by
    /// type id. #343 Phase 3: the <see cref="AlertProfile.Channels"/> collection is the
    /// source of truth. A profile with no channel rows (e.g. one not yet reached by the
    /// backfill) falls back to the deprecated boolean columns — synthesized into transient
    /// channel rows — so delivery is byte-for-byte identical either way.</summary>
    private static List<AlertProfileChannel> EnabledChannels(AlertProfile profile)
    {
        IEnumerable<AlertProfileChannel> channels = profile.Channels.Count > 0
            ? profile.Channels
            : SynthesizeFromColumns(profile);
        return channels
            .Where(c => c.IsEnabled)
            .OrderBy(c => c.ProviderType, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Deprecated-column fallback: build transient channel rows from the legacy
    /// <c>EmailEnabled</c> / <c>WebPushEnabled</c> / <c>EmailRecipients</c> columns,
    /// matching exactly what the migration backfill + admin dual-write persist.</summary>
    private static IReadOnlyList<AlertProfileChannel> SynthesizeFromColumns(AlertProfile p) => new[]
    {
        new AlertProfileChannel
        {
            ProviderType = NotificationChannelTypes.Email,
            IsEnabled = p.EmailEnabled,
            ConfigJson = new EmailChannelSettings(p.EmailRecipients, p.UsesSiteDefaultRecipients).ToJson(),
        },
        new AlertProfileChannel
        {
            ProviderType = NotificationChannelTypes.WebPush,
            IsEnabled = p.WebPushEnabled,
            ConfigJson = null,
        },
    };

    private async Task SaveLogAsync(AlertDeliveryLog log)
    {
        try
        {
            await alertDeliveryLogRepository.AddAndSave(log);
        }
        catch (Exception ex)
        {
            // Best-effort audit, like the webhook log — never abort the tick because
            // the audit table is unhappy.
            logger.LogError(ex, "Failed to persist AlertDeliveryLog for check {CheckId}", log.StatusCheckId);
        }
    }
}
