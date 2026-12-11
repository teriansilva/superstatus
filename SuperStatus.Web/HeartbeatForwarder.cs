namespace SuperStatus.Web;

/// <summary>
/// #320 / infrastructure-docs#529: forwards a public <c>/heartbeat/{token}</c> ping to the
/// internal API's ping sink.
/// <para>
/// The token IS the check's credential and travels in the request URI, so this uses a
/// DEDICATED named HttpClient with every HttpClient logger removed. The default
/// <c>System.Net.Http.HttpClient.*</c> loggers write the request URI at Information level
/// (and the checked-in Web logging config allows Information for that category), which
/// would put a replayable credential into application logs. The console's shared
/// <c>apiservice</c> client keeps its logging; only the token-bearing path is silenced.
/// </para>
/// </summary>
public sealed class HeartbeatForwarder(HttpClient httpClient)
{
    public const string ClientName = "apiservice-heartbeat";

    /// <summary>POSTs the ping to the API; returns the API's status code (204 / 404 / …).</summary>
    /// <remarks>#460: <paramref name="degraded"/> is the already-validated ping status; it is
    /// forwarded as the canonical <c>?status=degraded</c> (a healthy ping carries no query).</remarks>
    public async Task<System.Net.HttpStatusCode> ForwardAsync(string token, bool degraded = false, CancellationToken cancellationToken = default)
    {
        var path = $"/heartbeat/{Uri.EscapeDataString(token)}";
        if (degraded)
            path += $"?{SuperStatus.Data.Constants.HeartbeatPingStatus.QueryKey}={SuperStatus.Data.Constants.HeartbeatPingStatus.Degraded}";
        using var response = await httpClient.PostAsync(path, content: null, cancellationToken);
        return response.StatusCode;
    }
}

/// <summary>
/// #320 / #460: the public <c>/heartbeat/{token}</c> edge, as a plain handler (testable
/// without the Web host). Applies the same strict <c>status</c> allow-list as the API sink
/// FIRST, so a malformed ping never reaches the API (400, nothing recorded), then forwards.
/// </summary>
public static class HeartbeatPingEndpoint
{
    public static async Task<IResult> HandleAsync(string token, IQueryCollection query, HeartbeatForwarder forwarder, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128) return Results.NotFound();
        if (!SuperStatus.Data.Constants.HeartbeatPingStatus.TryParse(query[SuperStatus.Data.Constants.HeartbeatPingStatus.QueryKey].ToArray(), out bool degraded))
            return Results.BadRequest();
        var status = await forwarder.ForwardAsync(token, degraded, ct);
        return status switch
        {
            System.Net.HttpStatusCode.NoContent => Results.NoContent(),
            System.Net.HttpStatusCode.NotFound => Results.NotFound(),
            System.Net.HttpStatusCode.BadRequest => Results.BadRequest(),
            _ => Results.StatusCode(StatusCodes.Status502BadGateway),
        };
    }
}

public static class HeartbeatForwarderRegistration
{
    /// <summary>Registers the log-free forwarding client + <see cref="HeartbeatForwarder"/>.
    /// Returns the client builder so callers (tests) can swap the primary handler.</summary>
    public static IHttpClientBuilder AddHeartbeatForwarder(this IServiceCollection services, Uri apiBaseAddress)
    {
        var builder = services
            .AddHttpClient(HeartbeatForwarder.ClientName, c => c.BaseAddress = apiBaseAddress)
            // Removes the default request/response loggers (which log the URI) and any others.
            .RemoveAllLoggers();
        services.AddTransient(sp => new HeartbeatForwarder(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(HeartbeatForwarder.ClientName)));
        return builder;
    }
}
