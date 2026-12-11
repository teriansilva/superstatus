using SuperStatus.Data.Constants;
using SuperStatus.Services.Services;

namespace SuperStatus.ApiService;

/// <summary>
/// #320 / #460: the anonymous heartbeat ping sink behind <c>GET|POST /heartbeat/{token}</c>,
/// as a plain handler so it is testable without the API host. The token IS the credential:
/// 204 when a check's token matched, a flat 404 for any unknown/rotated (or implausibly
/// long) token. #460: the optional <c>status</c> query (<c>ok</c> / <c>degraded</c>) is
/// validated BEFORE any write — anything else, including an empty or repeated value, is a
/// 400 that records nothing.
/// </summary>
public static class HeartbeatSinkEndpoint
{
    public static async Task<IResult> HandleAsync(string token, IQueryCollection query, IStatusCheckService statusCheckService, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128) return Results.NotFound();
        if (!HeartbeatPingStatus.TryParse(query[HeartbeatPingStatus.QueryKey].ToArray(), out bool degraded))
            return Results.BadRequest();
        bool recorded = await statusCheckService.RecordHeartbeatAsync(token, degraded, ct);
        return recorded ? Results.NoContent() : Results.NotFound();
    }
}
