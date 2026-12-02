using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using SuperStatus.ApiService.Configuration.Settings;

namespace SuperStatus.ApiService;

/// <summary>
/// The API's rate-limit partitioning, extracted from Program.cs so the composed
/// Web→API behaviour is testable (infrastructure-docs#529).
/// <para>
/// <b>Console / API traffic</b>: one token bucket per remote address (configured by
/// <c>RateLimiting</c>, checked in at 100/min). Note that every call the Web app makes
/// arrives from the Web app's own address, so that traffic shares one bucket.
/// </para>
/// <para>
/// <b>Heartbeat pings</b> (<c>/heartbeat/{token}</c>) are deliberately NOT in that
/// bucket. They're forwarded by the Web app too, so they would all land in the Web's
/// shared bucket. Edge-admitted pings from a few NAT egresses would then exhaust it,
/// making checks falsely "down" and starving the console. Per-client isolation is enforced
/// at the public edge instead (<c>SuperStatus.Web/HeartbeatRateLimit</c>), where the
/// client address is authentic. Downstream, the ping sink gets an independent
/// <b>concurrency</b> bound (<see cref="HeartbeatSinkPolicy"/>). That bounds DB work
/// without a time-window budget a few clients could use up.
/// </para>
/// <para>
/// The client identity is intentionally not forwarded across the hop. Trusting a
/// client-address header on the internal API would make it spoofable by anything on
/// the container network.
/// </para>
/// </summary>
public static class ApiRateLimiting
{
    public const string HeartbeatSinkPolicy = "heartbeat-sink";
    public const int HeartbeatSinkConcurrency = 32;
    public const int HeartbeatSinkQueue = 64;

    /// <summary>The anonymous ping sink only — not the authenticated
    /// <c>/statuscheck/{id}/heartbeat</c> token routes, which stay in the console bucket.</summary>
    public static bool IsHeartbeatPing(HttpContext context) =>
        context.Request.Path.StartsWithSegments("/heartbeat");

    public static RateLimitPartition<string> GlobalPartition(HttpContext context, RateLimitSettings settings)
    {
        if (IsHeartbeatPing(context))
            return RateLimitPartition.GetNoLimiter("heartbeat"); // bounded by HeartbeatSinkPolicy instead

        // limit by IP address
        string partitionKey = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetTokenBucketLimiter(partitionKey, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = settings.TokenLimit,
            TokensPerPeriod = settings.TokensPerPeriod,
            ReplenishmentPeriod = settings.ReplenishmentPeriod,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = 0      // reject immediately when empty
        });
    }

    public static void AddHeartbeatSinkPolicy(RateLimiterOptions options) =>
        options.AddConcurrencyLimiter(HeartbeatSinkPolicy, o =>
        {
            o.PermitLimit = HeartbeatSinkConcurrency;
            o.QueueLimit = HeartbeatSinkQueue;
            o.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
        });
}
