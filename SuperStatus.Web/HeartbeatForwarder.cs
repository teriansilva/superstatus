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
    public async Task<System.Net.HttpStatusCode> ForwardAsync(string token, CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsync($"/heartbeat/{Uri.EscapeDataString(token)}", content: null, cancellationToken);
        return response.StatusCode;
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
