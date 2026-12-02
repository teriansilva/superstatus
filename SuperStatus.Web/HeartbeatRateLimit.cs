using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace SuperStatus.Web;

/// <summary>
/// #320 / infrastructure-docs#529: per-client rate limit for the PUBLIC anonymous
/// <c>/heartbeat/{token}</c> ping URL.
/// <para>
/// The API's global limiter partitions by remote IP, but every Web→API call arrives
/// from the Web app itself, so at the API all public pingers would share ONE bucket
/// with the rest of the console's API traffic. A flood of junk tokens could then
/// starve legitimate pings (false "down" alerts) and the UI alike. This limiter sits
/// at the public edge instead, keyed on the real client address
/// (<c>ASPNETCORE_FORWARDEDHEADERS_ENABLED</c> resolves it behind the proxy), and
/// rejects with 429 before anything is forwarded.
/// </para>
/// <para>
/// Budget: an agent pings once per interval (typically ≥ 60 s), so 30/min per address
/// leaves room for ~30 hosts behind one NAT egress while capping a single abuser.
/// </para>
/// </summary>
public static class HeartbeatRateLimit
{
    public const string PolicyName = "heartbeat-ping";
    public const int PermitsPerWindow = 30;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    /// <summary>One fixed window per client address; no queueing (reject immediately).</summary>
    public static RateLimitPartition<string> Partition(HttpContext context) =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = PermitsPerWindow,
                Window = Window,
                QueueLimit = 0,
            });

    public static IServiceCollection AddHeartbeatRateLimit(this IServiceCollection services) =>
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(PolicyName, Partition);
        });
}
