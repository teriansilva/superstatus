using System.Collections.Concurrent;
using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SuperStatus.ApiService;
using SuperStatus.ApiService.Configuration.Settings;
using SuperStatus.Services;
using SuperStatus.Services.Providers;
using SuperStatus.Services.Providers.Heartbeat;
using SuperStatus.Web;

namespace SuperStatus.Tests;

/// <summary>
/// #320 re-enabled (infrastructure-docs#529): the heartbeat provider is registered in the
/// API's composition root (which also maps the registry-gated ping endpoints), and the
/// public Web face rate-limits the anonymous ping URL per client address, keeps the token
/// out of application logs, and the forwarded pings can't exhaust the API's console bucket.
/// </summary>
[TestClass]
public class HeartbeatEnablementTests
{
    private static IServiceProvider ApiServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddApplicationServices(new ConfigurationBuilder().Build());
        return services.BuildServiceProvider();
    }

    // ---- registration (regression: it was parked 2026-07-07) ------------------------

    [TestMethod]
    public void ApiCompositionRoot_RegistersTheHeartbeatProvider()
    {
        var registry = ApiServices().GetRequiredService<ICheckProviderRegistry>();
        var provider = registry.Find(HeartbeatCheckProvider.TypeId);
        Assert.IsNotNull(provider, "the heartbeat provider must be registered — the ping endpoints are gated on it.");
        Assert.IsInstanceOfType<HeartbeatCheckProvider>(provider);
    }

    [TestMethod]
    public void ApiCompositionRoot_StillRegistersHttpAndAi()
    {
        var registry = ApiServices().GetRequiredService<ICheckProviderRegistry>();
        Assert.IsNotNull(registry.Find("http"));
        Assert.IsNotNull(registry.Find("ai"));
    }

    // ---- per-client rate limit on the public ping URL ----------------------------------

    private static HttpContext Client(string ip)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        return ctx;
    }

    [TestMethod]
    public void RateLimit_WithinBudget_EveryPingIsAdmitted()
    {
        using var limiter = PartitionedRateLimiter.Create<HttpContext, string>(HeartbeatRateLimit.Partition);
        var client = Client("203.0.113.10");
        for (int i = 0; i < HeartbeatRateLimit.PermitsPerWindow; i++)
        {
            using var lease = limiter.AttemptAcquire(client);
            Assert.IsTrue(lease.IsAcquired, $"ping {i + 1} of {HeartbeatRateLimit.PermitsPerWindow} must be admitted.");
        }
    }

    [TestMethod]
    public void RateLimit_PastBudget_SameClientIsRejected()
    {
        using var limiter = PartitionedRateLimiter.Create<HttpContext, string>(HeartbeatRateLimit.Partition);
        var client = Client("203.0.113.11");
        for (int i = 0; i < HeartbeatRateLimit.PermitsPerWindow; i++)
            limiter.AttemptAcquire(client).Dispose();

        using var over = limiter.AttemptAcquire(client);
        Assert.IsFalse(over.IsAcquired, "a client past its per-window budget is rejected (no queueing).");
    }

    [TestMethod]
    public void RateLimit_OneAbusiveClient_DoesNotStarveAnother()
    {
        using var limiter = PartitionedRateLimiter.Create<HttpContext, string>(HeartbeatRateLimit.Partition);
        var abuser = Client("203.0.113.12");
        for (int i = 0; i < HeartbeatRateLimit.PermitsPerWindow * 3; i++)
            limiter.AttemptAcquire(abuser).Dispose();

        using var legit = limiter.AttemptAcquire(Client("198.51.100.7"));
        Assert.IsTrue(legit.IsAcquired, "budgets are per client address — a flood from one must not block another's ping.");
    }

    // ---- token never reaches application logs (Hermes P1 on #453) ---------------------

    private const string SyntheticToken = "0123456789abcdef0123456789abcdef";

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentBag<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Capture(categoryName, Messages);
        public void Dispose() { }

        private sealed class Capture(string category, ConcurrentBag<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                sink.Add($"{category} scope: {state}");
                return null;
            }
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => sink.Add($"{category}: {formatter(state, exception)} {state}");
        }
    }

    private sealed class NoContentHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
    }

    private static (ServiceCollection Services, CapturingLoggerProvider Logs) LoggedServices()
    {
        var logs = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        // Mirror ServiceDefaults: every client gets the standard resilience handler.
        services.ConfigureHttpClientDefaults(http => http.AddStandardResilienceHandler());
        return (services, logs);
    }

    [TestMethod]
    public async Task Forwarder_NeverWritesTheTokenToLogs_EvenAtTrace()
    {
        var (services, logs) = LoggedServices();
        services.AddHeartbeatForwarder(new Uri("http://api.test"))
            .ConfigurePrimaryHttpMessageHandler(() => new NoContentHandler());

        var forwarder = services.BuildServiceProvider().GetRequiredService<HeartbeatForwarder>();
        var status = await forwarder.ForwardAsync(SyntheticToken);

        Assert.AreEqual(HttpStatusCode.NoContent, status, "the ping is still forwarded.");
        Assert.IsFalse(logs.Messages.Any(m => m.Contains(SyntheticToken)),
            "the heartbeat credential must never reach application logs.");
    }

    [TestMethod]
    public async Task Control_DefaultHttpClientLogging_WouldLeakTheToken()
    {
        // Guards the regression above against passing vacuously: the SAME capture sees
        // the token when a client keeps the default HttpClient loggers.
        var (services, logs) = LoggedServices();
        services.AddHttpClient("default-logged", c => c.BaseAddress = new Uri("http://api.test"))
            .ConfigurePrimaryHttpMessageHandler(() => new NoContentHandler());

        var client = services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>().CreateClient("default-logged");
        using var _ = await client.PostAsync($"/heartbeat/{SyntheticToken}", content: null);

        Assert.IsTrue(logs.Messages.Any(m => m.Contains(SyntheticToken)),
            "default HttpClient logging writes the request URI — which is why the forwarder removes it.");
    }

    // ---- composed Web edge → API limiter (Hermes P2 on #453) ---------------------------

    private const string WebAppAddress = "10.0.0.5"; // every forwarded call reaches the API from here

    // The checked-in API budget (appsettings.json RateLimiting: 100 / 100 per minute).
    private static readonly RateLimitSettings CheckedInApiBudget = new()
    {
        TokenLimit = 100,
        TokensPerPeriod = 100,
        ReplenishmentPeriod = TimeSpan.FromMinutes(1),
    };

    private static HttpContext Request(string ip, string path)
    {
        var ctx = Client(ip);
        ctx.Request.Path = path;
        return ctx;
    }

    private sealed class ComposedLimiters : IDisposable
    {
        public PartitionedRateLimiter<HttpContext> Edge { get; } =
            PartitionedRateLimiter.Create<HttpContext, string>(HeartbeatRateLimit.Partition);
        public PartitionedRateLimiter<HttpContext> Api { get; } =
            PartitionedRateLimiter.Create<HttpContext, string>(c => ApiRateLimiting.GlobalPartition(c, CheckedInApiBudget));

        /// <summary>A public ping: edge-limited on the real client, then forwarded from the Web app.</summary>
        public (bool EdgeAdmitted, bool ApiAdmitted) Ping(string clientIp)
        {
            using var edge = Edge.AttemptAcquire(Request(clientIp, "/heartbeat/x"));
            if (!edge.IsAcquired) return (false, false);
            using var api = Api.AttemptAcquire(Request(WebAppAddress, "/heartbeat/x"));
            return (true, api.IsAcquired);
        }

        public bool Console()
        {
            using var lease = Api.AttemptAcquire(Request(WebAppAddress, "/statuscheck/summary"));
            return lease.IsAcquired;
        }

        public void Dispose() { Edge.Dispose(); Api.Dispose(); }
    }

    [TestMethod]
    public void Composed_EdgeAdmittedPingsFromManyClients_NeverExhaustTheConsoleBucket()
    {
        using var limiters = new ComposedLimiters();
        // Four NAT egresses (or attackers), each at its full edge budget: 120 pings > the 100 API budget.
        foreach (var ip in new[] { "203.0.113.1", "203.0.113.2", "203.0.113.3", "203.0.113.4" })
            for (int i = 0; i < HeartbeatRateLimit.PermitsPerWindow; i++)
                Assert.AreEqual((true, true), limiters.Ping(ip), $"edge-admitted ping {i + 1} from {ip} must reach the sink.");

        Assert.IsTrue(limiters.Console(), "heartbeat traffic must not consume the console's per-address bucket.");
    }

    [TestMethod]
    public void Composed_AnAbusiveClient_CannotStarveAnotherClientsPing()
    {
        using var limiters = new ComposedLimiters();
        for (int i = 0; i < HeartbeatRateLimit.PermitsPerWindow * 5; i++)
            limiters.Ping("203.0.113.66");

        Assert.AreEqual((true, true), limiters.Ping("198.51.100.7"),
            "a different client's ping is admitted at the edge AND at the API after a flood.");
    }

    [TestMethod]
    public void Composed_ConsoleTraffic_IsStillLimitedPerAddress()
    {
        using var limiters = new ComposedLimiters();
        for (int i = 0; i < CheckedInApiBudget.TokenLimit; i++)
            Assert.IsTrue(limiters.Console());
        Assert.IsFalse(limiters.Console(), "the heartbeat exemption must not disable the console limiter.");
    }

    [TestMethod]
    public void IsHeartbeatPing_MatchesOnlyTheAnonymousSink()
    {
        Assert.IsTrue(ApiRateLimiting.IsHeartbeatPing(Request(WebAppAddress, "/heartbeat/abc")));
        Assert.IsFalse(ApiRateLimiting.IsHeartbeatPing(Request(WebAppAddress, "/statuscheck/1/heartbeat")),
            "the authenticated token routes stay in the console bucket.");
        Assert.IsFalse(ApiRateLimiting.IsHeartbeatPing(Request(WebAppAddress, "/heartbeats")));
    }
}
