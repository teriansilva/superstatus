using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SuperStatus.Data.Constants;
using SuperStatus.Data.Entities;
using SuperStatus.Data.Repositories;
using SuperStatus.Services.Notifications;

namespace SuperStatus.Services.Alerts;

/// <summary>What happened to a web-push fan-out.</summary>
public enum WebPushSendStatus
{
    /// <summary>Delivered to at least one device.</summary>
    Sent,
    /// <summary>Intentionally not attempted (no VAPID keys / no subscribed devices),
    /// or every subscription was expired and pruned — NOT a delivery failure.</summary>
    Skipped,
    /// <summary>Attempted but every live device errored.</summary>
    Failed,
}

/// <summary>Outcome of a web-push fan-out. <see cref="Skipped"/> (nothing to send /
/// nobody to send to) is distinct from <see cref="Failed"/> (an attempted delivery
/// that errored), mirroring <see cref="EmailSendResult"/>, so the audit log doesn't
/// show an unconfigured channel as a delivery outage.</summary>
public sealed record WebPushSendResult(WebPushSendStatus Status, string Target, string? Detail)
{
    public bool Ok => Status == WebPushSendStatus.Sent;

    /// <summary>#456: sent, but cut off before every device was reached.</summary>
    public bool Incomplete { get; init; }

    public static WebPushSendResult Sent(string target) => new(WebPushSendStatus.Sent, target, null);
    public static WebPushSendResult Skipped(string reason) => new(WebPushSendStatus.Skipped, string.Empty, reason);
    public static WebPushSendResult Failed(string target, string? error) => new(WebPushSendStatus.Failed, target, error);
}

/// <summary>
/// Issue #241 Phase C: fans an alert out to every registered browser Web Push
/// subscription, signed with the operator's VAPID keys. Reads the RAW
/// <see cref="SiteSettings"/> row for the (secret) private key — never the masked
/// view-model. Error-tolerant — returns a result rather than throwing, so a flaky
/// push service produces a Failed audit row, not a crashed tick. Endpoints the push
/// service reports as gone (404/410) are pruned in place so they're never retried.
/// </summary>
public interface IWebPushNotifier
{
    /// <summary>True when VAPID keys exist (a public + private pair).</summary>
    bool IsConfigured(SiteSettings settings);

    /// <summary>Send an alert push for a check + trigger to all subscribed devices.
    /// Returns Skipped (no Target) when web push isn't configured or there are no devices.
    /// #456: <paramref name="progress"/> carries one alert's progress across its attempts —
    /// devices it names as delivered are not sent to again, and count towards the result.</summary>
    Task<WebPushSendResult> SendAlertAsync(StatusCheck check, AlertTrigger trigger, NotificationProgress? progress = null, CancellationToken cancellationToken = default, AlertSeverity? severity = null);
}

/// <inheritdoc />
public sealed class WebPushNotifier(
    ISiteSettingsRepository settingsRepository,
    IPushSubscriptionRepository subscriptionRepository,
    IHttpClientFactory httpClientFactory,
    WebPushRotation rotation,
    WebPushFanOutOptions options,
    ILogger<WebPushNotifier> logger) : IWebPushNotifier
{
    /// <summary>Named <see cref="IHttpClientFactory"/> client the push sender uses — so
    /// its handler is pooled/configurable and (in tests) stubbable.</summary>
    public const string HttpClientName = "webpush";

    public bool IsConfigured(SiteSettings settings)
        => !string.IsNullOrWhiteSpace(settings.VapidPublicKey) && !string.IsNullOrWhiteSpace(settings.VapidPrivateKey);

    public async Task<WebPushSendResult> SendAlertAsync(StatusCheck check, AlertTrigger trigger, NotificationProgress? progress = null, CancellationToken cancellationToken = default, AlertSeverity? severity = null)
    {
        var settings = await settingsRepository.GetSingletonAsync(cancellationToken);
        if (settings is null || !IsConfigured(settings))
            return WebPushSendResult.Skipped("web push not configured");

        var subs = await subscriptionRepository.GetAllAsync(cancellationToken);
        if (subs.Count == 0)
            return WebPushSendResult.Skipped("no subscribed devices");

        var vapid = new WebPush.VapidDetails(VapidSubject(settings), settings.VapidPublicKey, settings.VapidPrivateKey);
        var payload = BuildPayload(check, trigger, severity ?? (trigger == AlertTrigger.Recovery ? AlertSeverity.Up : AlertSeverity.Down));

        using var client = new WebPush.WebPushClient(httpClientFactory.CreateClient(HttpClientName));
        // #456: devices are sent to concurrently and in a fair order, so hanging ones can't keep
        // the healthy ones from being reached (see WebPushFanOutOptions / WebPushRotation). No
        // send touches the DbContext; pruning runs after them, one by one.
        progress ??= new NotificationProgress();
        var gone = new ConcurrentBag<PushSubscription>();
        string? lastError = null;
        Task SendToAsync(IEnumerable<PushSubscription> devices) => Parallel.ForEachAsync(
            devices,
            // No token here: the loop starts the devices in order, and the body stops starting
            // them once cancelled.
            new ParallelOptions { MaxDegreeOfParallelism = options.MaxConcurrentSends },
            async (sub, _) =>
            {
                if (cancellationToken.IsCancellationRequested)
                    return; // not reached
                rotation.Started(sub.Id);
                progress.Started(sub.Id);
                var (sent, isGone, error) = await SendOneAsync(client, sub, payload, vapid, cancellationToken);
                if (sent) progress.Delivered(sub.Id);
                if (isGone) gone.Add(sub);
                if (error is not null) lastError = error;
            });

        // First the devices no attempt has started yet. Only when they are all done, and still
        // nobody has the alert, the ones an earlier attempt failed on get their second send.
        var ordered = rotation.Order(subs, progress);
        var again = ordered.Where(s => progress.IsStarted(s.Id)).ToList();
        await SendToAsync(ordered.Except(again));
        if (progress.DeliveredCount == 0)
            await SendToAsync(again);

        // Counts the devices an earlier attempt of this alert reached: one is enough for Sent.
        int sent = progress.DeliveredCount;
        int notReached = subs.Count(s => !progress.IsStarted(s.Id));
        // Cancelled (attempt timeout / shutdown) with nothing delivered: propagates, the engine
        // retries. With a partial delivery the result says so (Incomplete), so the retry
        // continues with the devices that weren't reached.
        if (sent == 0)
            cancellationToken.ThrowIfCancellationRequested();

        int pruned = 0;
        foreach (var sub in gone)
        {
            if (cancellationToken.IsCancellationRequested)
                break; // left for the next send
            try
            {
                // The push service says this endpoint is gone — drop it so we never retry it.
                await subscriptionRepository.DeleteByEndpointAsync(sub.Endpoint, cancellationToken);
                pruned++;
            }
            catch (Exception ex) when (sent > 0 || !cancellationToken.IsCancellationRequested)
            {
                // Left for the next alert: a failed prune must not turn a delivered alert into
                // a Failed one.
                lastError ??= "expired subscription could not be pruned";
                logger.LogWarning("Pruning an expired web push subscription failed ({ExceptionType}).", ex.GetType().Name);
            }
        }

        var target = $"{sent} device(s)" + (pruned > 0 ? $", {pruned} pruned" : string.Empty)
            + (notReached > 0 ? $", {notReached} not reached" : string.Empty);
        if (sent > 0)
            return WebPushSendResult.Sent(target) with { Incomplete = notReached > 0 };
        if (lastError is null)
            // Nothing delivered but nothing errored either — every device had expired.
            return WebPushSendResult.Skipped($"all {pruned} subscription(s) expired (pruned)");
        return WebPushSendResult.Failed(target, lastError);
    }

    private async Task<(bool Sent, bool Gone, string? Error)> SendOneAsync(
        WebPush.WebPushClient client, PushSubscription sub, string payload, WebPush.VapidDetails vapid,
        CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(options.SendTimeout);

            var pushSub = new WebPush.PushSubscription(sub.Endpoint, sub.P256dh, sub.Auth);
            await client.SendNotificationAsync(pushSub, payload, vapid, cts.Token);
            return (true, false, null);
        }
        catch (WebPush.WebPushException ex) when (
            ex.StatusCode == HttpStatusCode.NotFound || ex.StatusCode == HttpStatusCode.Gone)
        {
            return (false, true, null);
        }
        catch (Exception ex)
        {
            // One bad endpoint must not abort the fan-out. Record the type only
            // (avoid leaking endpoint/keys), keep a sanitized message for the audit row.
            logger.LogWarning("Web push send failed for one endpoint ({ExceptionType}).", ex.GetType().Name);
            return (false, false, Sanitize(ex.Message));
        }
    }

    /// <summary>VAPID "subject" — a contact the push service can reach about abuse.
    /// Reuses the SMTP from-address when set; otherwise a benign local placeholder.</summary>
    private static string VapidSubject(SiteSettings s)
        => string.IsNullOrWhiteSpace(s.SmtpFromAddress) ? "mailto:alerts@superstatus.local" : $"mailto:{s.SmtpFromAddress}";

    // #460: worded by severity — a degraded check is a WARNING / STILL DEGRADED, never DOWN.
    public static string BuildPayload(StatusCheck check, AlertTrigger trigger, AlertSeverity severity)
    {
        var (title, body) = trigger == AlertTrigger.Recovery
            ? ($"Recovered: {check.Title}", $"{check.Title} is back up.")
            : ($"{AlertText.Verb(trigger, severity)}: {check.Title}", trigger == AlertTrigger.Reminder
                ? $"{check.Title} is still {AlertText.StateWord(severity)}{(AlertText.DownFor(check.DownSinceUtc, DateTime.UtcNow) is { } d ? $" (for {d})" : string.Empty)}."
                : severity == AlertSeverity.Degraded
                    ? $"{check.Title} is degraded (still up, but not fully healthy)."
                    : $"{check.Title} is failing.");
        // Stable shape consumed by the Phase C2 service worker. `tag` collapses repeat
        // notifications for the same check; `url` is where the notification click lands.
        return JsonSerializer.Serialize(new { title, body, url = "/admin", tag = $"check-{check.Id}" });
    }

    private static string Sanitize(string? message)
    {
        var m = (message ?? "send failed").Trim();
        return m.Length > AlertDeliveryLog.MaxErrorMessageLength ? m[..AlertDeliveryLog.MaxErrorMessageLength] : m;
    }
}
