using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SuperStatus.Data.Constants;
using SuperStatus.Data.Entities;
using SuperStatus.Services.Notifications;

namespace SuperStatus.Services.Alerts;

/// <summary>
/// #456: the delivery bounds. Injected (like the scheduler's options) so tests can use
/// short ones; production always registers <see cref="Default"/> — there is no setting.
/// </summary>
/// <param name="AttemptTimeout">Cancels one attempt through its own linked token.</param>
/// <param name="CancelGrace">How long a cancelled attempt may take to unwind before it
/// counts as late (cancellation-ignoring).</param>
/// <param name="MaxConcurrentPerCheck">Attempts one check runs at once.</param>
/// <param name="MaxRunning">Attempts the process runs at once, late ones from earlier
/// ticks INCLUDED — the hard bound on survivors.</param>
/// <param name="MaxLatePerChannel">Late attempts one profile's channel may have pending
/// before new sends to it are refused, so one dead channel can't use up
/// <paramref name="MaxRunning"/> and block the healthy ones.</param>
public sealed record AlertDeliveryOptions(
    TimeSpan AttemptTimeout,
    TimeSpan CancelGrace,
    int MaxConcurrentPerCheck,
    int MaxRunning,
    int MaxLatePerChannel)
{
    // 64 = the default 8 concurrent checks × 8 attempts each: never reached in a healthy
    // process with the default concurrency.
    public static readonly AlertDeliveryOptions Default = new(
        TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(2), MaxConcurrentPerCheck: 8, MaxRunning: 64, MaxLatePerChannel: 8);
}

/// <summary>#456: one alert to one profile's channel, as plain values. <see cref="Check"/>
/// is a detached copy, so an attempt never touches the evaluator's tracked entities.</summary>
public sealed record AlertDelivery(
    StatusCheck Check, long AlertProfileId, string ChannelTypeId, AlertTrigger Trigger, string? Recipients, string? ConfigJson)
{
    /// <summary>#460: the decision's severity, fixed for the delivery and its retry. Defaults
    /// to the pre-#460 meaning (up for a recovery, down otherwise).</summary>
    public AlertSeverity Severity { get; init; } = Trigger == AlertTrigger.Recovery ? AlertSeverity.Up : AlertSeverity.Down;

    /// <summary>Stable across the retry, so a channel with an idempotency key can let the
    /// receiver drop the duplicate.</summary>
    public string DeliveryId { get; } = Guid.NewGuid().ToString("N");

    /// <summary>Shared by this delivery's attempts, so a fan-out channel's retry continues
    /// with the targets it hasn't reached. Plain values — no scope or DbContext.</summary>
    public NotificationProgress Progress { get; } = new();
}

/// <summary>#456: what one attempt did — becomes one audit row.</summary>
public sealed record AlertDeliveryAttempt(DateTime AttemptedUtc, NotificationSendResult Result);

/// <summary>
/// #456: sends a check's alerts to all its channels at once. Singleton, because the bound
/// on late attempts must hold across checks and ticks. Each attempt runs in its OWN DI
/// scope (channels read settings and subscriptions, and prune subscriptions, while sending)
/// which lives exactly as long as the attempt, and is cancelled after
/// <see cref="AlertDeliveryOptions.AttemptTimeout"/>. A <c>Failed</c> attempt, or
/// one that reached only some of its targets, is retried once; <c>Skipped</c> never is, nor is an attempt that ignores its cancellation.
/// </summary>
public sealed class AlertDeliveryDispatcher(
    IServiceScopeFactory scopeFactory,
    AlertDeliveryOptions options,
    ILogger<AlertDeliveryDispatcher> logger)
{
    private const int MaxAttempts = 2;

    private readonly SemaphoreSlim _running = new(options.MaxRunning);
    private readonly ConcurrentDictionary<Task, (long CheckId, long ProfileId, string Channel)> _late = new();

    /// <summary>Attempts that outlived their cancellation and are still pending.</summary>
    public int LateCount => _late.Count;

    /// <summary>
    /// Delivers everything and returns each delivery's attempts, in order (one entry per
    /// delivery, same index). Never throws for a channel failure. On host shutdown it returns
    /// at once with the attempts that had finished; the caller re-raises the cancellation.
    /// </summary>
    public async Task<IReadOnlyList<IReadOnlyList<AlertDeliveryAttempt>>> DeliverAsync(
        IReadOnlyList<AlertDelivery> deliveries, CancellationToken hostToken)
    {
        // Held per attempt, not per delivery: retries queue behind other channels' first attempts.
        var gate = new SemaphoreSlim(options.MaxConcurrentPerCheck);
        return await Task.WhenAll(deliveries.Select(d => DeliverAsync(d, gate, hostToken)));
    }

    private async Task<IReadOnlyList<AlertDeliveryAttempt>> DeliverAsync(AlertDelivery delivery, SemaphoreSlim gate, CancellationToken hostToken)
    {
        var attempts = new List<AlertDeliveryAttempt>(MaxAttempts);
        try
        {
            bool retry = true;
            while (retry && attempts.Count < MaxAttempts)
            {
                await gate.WaitAsync(hostToken);
                try
                {
                    var attemptedUtc = DateTime.UtcNow;
                    (var result, retry) = await AttemptAsync(delivery, hostToken);
                    attempts.Add(new AlertDeliveryAttempt(attemptedUtc, result));
                }
                finally
                {
                    gate.Release();
                }
            }
        }
        catch (OperationCanceledException) when (hostToken.IsCancellationRequested)
        {
            // Shutdown is not a timeout: no Failed row, no retry.
        }
        return attempts;
    }

    private async Task<(NotificationSendResult Result, bool Retry)> AttemptAsync(AlertDelivery delivery, CancellationToken hostToken)
    {
        var key = (delivery.Check.Id, delivery.AlertProfileId, delivery.ChannelTypeId);
        var late = _late.Values;
        if (late.Contains(key) || late.Count(k => k.ProfileId == key.AlertProfileId && k.Channel == key.ChannelTypeId) >= options.MaxLatePerChannel)
        {
            logger.LogWarning("Notification channel '{TypeId}' still has earlier sends running; not starting another.", delivery.ChannelTypeId);
            return (NotificationSendResult.Failed(string.Empty, "earlier send still running"), Retry: false);
        }

        var started = Stopwatch.GetTimestamp();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        cts.CancelAfter(options.AttemptTimeout);
        try
        {
            await _running.WaitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            cts.Dispose();
            hostToken.ThrowIfCancellationRequested();
            logger.LogWarning("No free delivery slot for notification channel '{TypeId}'.", delivery.ChannelTypeId);
            return (NotificationSendResult.Failed(string.Empty, "no free delivery slot"), Retry: true);
        }

        // Task.Run: a channel that blocks before its first await must not block its siblings.
        var run = Task.Run(() => RunAsync(delivery, cts), CancellationToken.None);
        var left = options.AttemptTimeout + options.CancelGrace - Stopwatch.GetElapsedTime(started);
        try
        {
            var result = await run.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, hostToken);
            if (result.Outcome != NotificationOutcome.Failed)
                return (result, Retry: result.Incomplete);
            hostToken.ThrowIfCancellationRequested(); // cancelled by the shutdown, not by the timeout
            return (result, Retry: true);
        }
        catch (TimeoutException)
        {
            // It ignored the cancellation. Retrying would overlap it, so leave it to end on
            // its own: RunAsync keeps its scope and slot until then.
            _late[run] = key;
            _ = run.ContinueWith(t => _late.TryRemove(t, out _), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            logger.LogWarning("Notification channel '{TypeId}' did not stop when its send timed out.", delivery.ChannelTypeId);
            return (NotificationSendResult.Failed(string.Empty, "send timed out and did not stop"), Retry: false);
        }
    }

    /// <summary>One attempt, start to end. Owns its scope, its token source and its running
    /// slot, and contains every exception — also when nobody waits for it any more.</summary>
    private async Task<NotificationSendResult> RunAsync(AlertDelivery delivery, CancellationTokenSource cts)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var provider = scope.ServiceProvider.GetRequiredService<INotificationProviderRegistry>().Find(delivery.ChannelTypeId);
            if (provider is null)
            {
                // Unknown/missing channel provider — surface calmly, never crash the tick.
                logger.LogWarning("No notification provider registered for channel '{TypeId}'.", delivery.ChannelTypeId);
                return NotificationSendResult.Skipped("channel provider not registered");
            }

            var context = new NotificationContext(
                delivery.Check, delivery.Trigger, delivery.Recipients, delivery.ConfigJson, delivery.DeliveryId, delivery.Progress, delivery.Severity);
            return await provider.SendAsync(context, cts.Token);
        }
        catch (Exception ex)
        {
            // A misbehaving channel must never abort the tick. Record the type only
            // (avoid leaking any target/creds); the send becomes a Failed audit row.
            bool timedOut = cts.IsCancellationRequested && ex is OperationCanceledException;
            logger.LogWarning("Notification channel '{TypeId}' {Failure} ({ExceptionType}).",
                delivery.ChannelTypeId, timedOut ? "timed out" : "threw", ex.GetType().Name);
            return NotificationSendResult.Failed(string.Empty, timedOut ? "send timed out" : "channel error");
        }
        finally
        {
            _running.Release();
            cts.Dispose();
        }
    }
}
