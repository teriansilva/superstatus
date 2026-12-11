using System.Collections.Concurrent;
using SuperStatus.Data.Entities;
using SuperStatus.Services.Notifications;

namespace SuperStatus.Services.Alerts;

/// <summary>
/// #456: the web-push fan-out bounds. Injected so tests can use short ones; production always
/// registers <see cref="Default"/>.
/// <para>
/// Guarantee: 3 waves of 16 devices fit into one 15 s attempt even when every device hangs
/// into its 5 s timeout, i.e. 48 devices per attempt and <b>96 per delivery</b> (attempt plus
/// retry) get their first send started. The third wave starts at 10 s, which leaves 5 s of
/// slack. Longer lists are covered by <see cref="WebPushRotation"/> over the next deliveries.
/// </para>
/// </summary>
/// <param name="SendTimeout">Per-device connect+send budget.</param>
/// <param name="MaxConcurrentSends">Devices one attempt sends to at once.</param>
public sealed record WebPushFanOutOptions(TimeSpan SendTimeout, int MaxConcurrentSends)
{
    public static readonly WebPushFanOutOptions Default = new(TimeSpan.FromSeconds(5), MaxConcurrentSends: 16);
}

/// <summary>
/// #456: the order devices are sent to: least recently started first, so a list too long for
/// one delivery doesn't start with the same devices again in the next one. Process-wide and in memory (a restart falls back to subscription order).
/// </summary>
public sealed class WebPushRotation
{
    private readonly ConcurrentDictionary<long, long> _lastStart = new();
    private long _sequence;

    /// <summary>The devices that don't have this alert yet, in sending order.</summary>
    public List<PushSubscription> Order(IReadOnlyCollection<PushSubscription> subscriptions, NotificationProgress progress)
    {
        var ids = subscriptions.Select(s => s.Id).ToHashSet();
        foreach (var gone in _lastStart.Keys.Where(id => !ids.Contains(id)))
            _lastStart.TryRemove(gone, out _);

        return subscriptions
            .Where(s => !progress.IsDelivered(s.Id))
            .OrderBy(s => _lastStart.GetValueOrDefault(s.Id))
            .ThenBy(s => s.Id)
            .ToList();
    }

    /// <summary>Recorded when a send STARTS, so a hanging or cancelled one counts too.</summary>
    public void Started(long subscriptionId) => _lastStart[subscriptionId] = Interlocked.Increment(ref _sequence);
}
