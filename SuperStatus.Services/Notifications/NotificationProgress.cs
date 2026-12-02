using System.Collections.Concurrent;

namespace SuperStatus.Services.Notifications;

/// <summary>
/// #456: which targets of ONE logical alert a fan-out channel has already started and
/// delivered, so the engine's retry continues where the first attempt was cut off instead of
/// starting over. Lives as long as the delivery. Thread-safe: an attempt that outlives its
/// cancellation may still report into it.
/// </summary>
public sealed class NotificationProgress
{
    private readonly ConcurrentDictionary<long, bool> _delivered = new(); // present = started

    public bool IsStarted(long targetId) => _delivered.ContainsKey(targetId);
    public bool IsDelivered(long targetId) => _delivered.TryGetValue(targetId, out var delivered) && delivered;
    public int DeliveredCount => _delivered.Count(x => x.Value);

    public void Started(long targetId) => _delivered.TryAdd(targetId, false);
    public void Delivered(long targetId) => _delivered[targetId] = true;
}
