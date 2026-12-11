using SuperStatus.Data.Constants;
using SuperStatus.Data.Entities;

namespace SuperStatus.Services.Alerts;

/// <summary>What the evaluator should do with a tick's outcome.</summary>
public enum AlertAction
{
    /// <summary>No rule matched — nothing to log or send.</summary>
    None,
    /// <summary>Fire the alert to the enabled channels (and log it).</summary>
    Fire,
    /// <summary>A rule matched but the throttle suppressed it (log a Skipped row).</summary>
    Suppress,
}

/// <summary>
/// Issue #241/#253: the pure outcome of evaluating one tick against a check's
/// alert rules, plus the dedup/throttle bookkeeping to persist. Pure so the whole
/// transition table is unit-tested without a DB.
/// </summary>
/// <remarks>#460: <see cref="Severity"/> is what the alert is sent with (warning vs down;
/// up for a recovery) — fixed here, so every channel and every retry of this decision
/// words it identically. <see cref="AlertedSeverity"/> is the episode's highest handled
/// severity, persisted alongside <see cref="AlertedOutageDownSinceUtc"/> whenever
/// <see cref="WriteAlertedOutage"/> is set (null when the episode is cleared).</remarks>
public sealed record AlertDecision(
    AlertAction Action,
    AlertTrigger Trigger,
    DateTime? AlertedOutageDownSinceUtc,
    bool WriteAlertedOutage,
    DateTime? AlertLastFiredUtc,
    bool WriteAlertLastFired)
{
    /// <summary>#460: the severity the alert is delivered with.</summary>
    public AlertSeverity Severity { get; init; } = AlertSeverity.Down;

    /// <summary>#460: the episode's highest handled severity (written with the episode marker).</summary>
    public AlertSeverity? AlertedSeverity { get; init; }

    public static readonly AlertDecision None =
        new(AlertAction.None, AlertTrigger.None, null, false, null, false);

    /// <summary>No alert, but clear a stale outage-episode marker (e.g. recovered
    /// from an outage that was only suppressed, never alerted). Keeps the cross-
    /// episode throttle anchor intact.</summary>
    public static AlertDecision ClearEpisode() =>
        new(AlertAction.None, AlertTrigger.None, AlertedOutageDownSinceUtc: null, WriteAlertedOutage: true, AlertLastFiredUtc: null, WriteAlertLastFired: false)
        { Severity = AlertSeverity.Up, AlertedSeverity = null };

    public static AlertDecision Fire(AlertTrigger trigger, DateTime? episode, DateTime firedAt) =>
        Fire(trigger, episode, firedAt, trigger == AlertTrigger.Recovery ? AlertSeverity.Up : AlertSeverity.Down,
            trigger == AlertTrigger.Recovery ? null : AlertSeverity.Down);

    /// <summary>#460: fire with an explicit delivery severity and the episode's handled severity.</summary>
    public static AlertDecision Fire(AlertTrigger trigger, DateTime? episode, DateTime firedAt, AlertSeverity severity, AlertSeverity? alertedSeverity) =>
        new(AlertAction.Fire, trigger, episode, WriteAlertedOutage: true, firedAt, WriteAlertLastFired: true)
        { Severity = severity, AlertedSeverity = alertedSeverity };

    /// <summary>A throttled outage is still <em>consumed</em> for dedup (the episode
    /// is marked handled) so it can't re-log every tick or fire late once the window
    /// expires — but it does NOT advance the last-fired anchor, so it never alerted.</summary>
    public static AlertDecision Suppress(AlertTrigger trigger, DateTime? episode) =>
        Suppress(trigger, episode, AlertSeverity.Down);

    /// <summary>#460: a throttle-consumed episode records the severity it handled, so a
    /// later escalation (degraded → down) still fires.</summary>
    public static AlertDecision Suppress(AlertTrigger trigger, DateTime? episode, AlertSeverity severity) =>
        new(AlertAction.Suppress, trigger, episode, WriteAlertedOutage: true, null, WriteAlertLastFired: false)
        { Severity = severity, AlertedSeverity = severity };
}

/// <summary>
/// Issue #241/#253: the alert decision rules. Evaluated once per tick AFTER the
/// scheduler has updated <see cref="StatusCheck.ConsecutiveFailures"/> /
/// <see cref="StatusCheck.DownSinceUtc"/>. Dedups per outage episode (via
/// <see cref="StatusCheck.AlertedOutageDownSinceUtc"/>) so one outage yields one
/// alert and one recovery — never one per tick — and applies the per-check throttle.
/// </summary>
/// <remarks>
/// #460: severity-aware. A sample is up / degraded / down (<see cref="AlertSeverities.From"/>).
/// An episode is any run of non-up samples; the failure threshold counts degraded and down
/// samples alike (episode-wide). The first alert carries the CURRENT severity (degraded ⇒
/// a warning). Within an alerted episode, the first down sample after a warning was handled
/// is an ESCALATION: it fires once, bypassing the throttle (an outage must never wait behind
/// a warning), and raises the handled severity to down so later flaps don't re-fire.
/// Reminders are worded by the current severity. A pre-#460 episode (marker set, handled
/// severity null) reads as handled-down and never escalates.
/// </remarks>
public static class AlertRules
{
    public static AlertDecision Decide(StatusCheck check, bool isFailure, DateTime nowUtc)
        // Legacy per-check anchors. #291 dispatch evaluates per linked profile
        // instead (anchors on the StatusCheckAlertProfile link row).
        => Decide(check, isFailure, nowUtc, check.AlertedOutageDownSinceUtc, check.AlertLastFiredUtc);

    /// <summary>
    /// #291: anchor-parameterised overload. The RULES (thresholds / recovery /
    /// throttle minutes) and the outage state (DownSinceUtc / ConsecutiveFailures)
    /// stay per-check; the dedup marker + throttle anchor are supplied by the
    /// caller — per (check, profile) link, so multiple linked profiles decide
    /// independently. Semantics are byte-identical to the per-check version.
    /// </summary>
    public static AlertDecision Decide(StatusCheck check, bool isFailure, DateTime nowUtc,
        DateTime? alertedOutageDownSinceUtc, DateTime? alertLastFiredUtc)
        => Decide(check, isFailure ? AlertSeverity.Down : AlertSeverity.Up, nowUtc,
            alertedOutageDownSinceUtc, alertLastFiredUtc, alertedSeverity: null);

    /// <summary>#460: the severity-aware decision. <paramref name="current"/> is this tick's
    /// sample; <paramref name="alertedSeverity"/> is the link's handled severity for the
    /// episode in <paramref name="alertedOutageDownSinceUtc"/>.</summary>
    public static AlertDecision Decide(StatusCheck check, AlertSeverity current, DateTime nowUtc,
        DateTime? alertedOutageDownSinceUtc, DateTime? alertLastFiredUtc, AlertSeverity? alertedSeverity)
    {
        if (current == AlertSeverity.Up)
        {
            // Recovery: fire once if we ACTUALLY ALERTED this outage (not merely
            // suppressed it), then clear the episode. A single terminal event,
            // exempt from throttle. "Actually alerted" = the last fire happened
            // within this episode (AlertLastFiredUtc >= the episode's down-since);
            // a throttled episode consumes the marker but never advances the anchor,
            // so it doesn't earn a recovery notice.
            bool firedThisOutage = check.AlertOnRecovery
                && alertedOutageDownSinceUtc is not null
                && alertLastFiredUtc is not null
                && alertLastFiredUtc >= alertedOutageDownSinceUtc;
            if (firedThisOutage)
                return AlertDecision.Fire(AlertTrigger.Recovery, episode: null, firedAt: nowUtc, AlertSeverity.Up, alertedSeverity: null);

            // Healthy with a lingering marker we won't recover-announce (a suppressed
            // or recovery-disabled episode): clear it so it can't replay later.
            // #460: a lingering handled severity is cleared the same way.
            if (alertedOutageDownSinceUtc is not null || alertedSeverity is not null)
                return AlertDecision.ClearEpisode();

            return AlertDecision.None;
        }

        // Failing. DownSinceUtc is stamped on the first failure; guard anyway.
        if (check.DownSinceUtc is null)
            return AlertDecision.None;

        // Already handled this outage episode (dedup key = the episode's DownSinceUtc).
        if (alertedOutageDownSinceUtc == check.DownSinceUtc)
        {
            // #460: pre-#460 episodes (no handled severity recorded) were all "down".
            var handled = alertedSeverity ?? AlertSeverity.Down;

            // #460: escalation — the first down sample after a warning was handled (fired
            // OR throttle-suppressed). Once per episode, exempt from the throttle.
            if (current == AlertSeverity.Down && handled == AlertSeverity.Degraded)
                return AlertDecision.Fire(AlertTrigger.Failure, episode: check.DownSinceUtc, firedAt: nowUtc, AlertSeverity.Down, AlertSeverity.Down);

            // #454: opt-in reminder while still down — but only for an episode that
            // ACTUALLY alerted (a throttle-suppressed episode consumed the marker
            // without firing, so its last-fired anchor predates DownSinceUtc). The
            // throttle stays the floor. Firing keeps the episode marker and advances
            // the anchor, so recovery still fires exactly once afterwards.
            if (check.AlertReminderMinutes <= 0
                || alertLastFiredUtc is null
                || alertLastFiredUtc < check.DownSinceUtc)
                return AlertDecision.None;

            var interval = Math.Max(check.AlertReminderMinutes, check.AlertThrottleMinutes);
            if ((nowUtc - alertLastFiredUtc.Value).TotalMinutes < interval)
                return AlertDecision.None;

            // #460: worded by the CURRENT severity; the handled severity is unchanged.
            return AlertDecision.Fire(AlertTrigger.Reminder, episode: check.DownSinceUtc, firedAt: nowUtc, current, handled);
        }

        bool thresholdMet = check.AlertOnFailureThreshold > 0
            && check.ConsecutiveFailures >= check.AlertOnFailureThreshold;
        bool outageMet = check.AlertOnOutageMinutes > 0
            && (nowUtc - check.DownSinceUtc.Value).TotalMinutes >= check.AlertOnOutageMinutes;

        if (!thresholdMet && !outageMet)
            return AlertDecision.None;

        var trigger = outageMet ? AlertTrigger.Outage : AlertTrigger.Failure;

        bool throttled = alertLastFiredUtc is not null
            && (nowUtc - alertLastFiredUtc.Value).TotalMinutes < check.AlertThrottleMinutes;
        if (throttled)
            // Consume the episode (so it can't re-log every tick or fire once the
            // window expires); the last-fired anchor is left untouched.
            return AlertDecision.Suppress(trigger, episode: check.DownSinceUtc, current);

        return AlertDecision.Fire(trigger, episode: check.DownSinceUtc, firedAt: nowUtc, current, current);
    }
}
