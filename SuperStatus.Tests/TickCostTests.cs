using System.Diagnostics;
using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SuperStatus.Data.Constants;
using SuperStatus.Data.DatabaseContext;
using SuperStatus.Data.Entities;
using SuperStatus.Scheduler;
using SuperStatus.Services.Alerts;
using SuperStatus.Services.Notifications;
using SuperStatus.Services.Services;

namespace SuperStatus.Tests;

/// <summary>
/// #456: the cost of a whole scheduler tick (checks + anchors + delivery + audit rows + the
/// dead-man ping) against its 60 s budget, with the default concurrency and the real job,
/// evaluator, dispatcher and repositories.
/// <para>
/// The slow-channel case uses a 50th of the production timeouts so the suite stays fast and
/// projects the measured overhead onto the production ones. Set
/// <c>SUPERSTATUS_TICK_COST_FULL=1</c> to measure it with the production timeouts instead.
/// </para>
/// </summary>
[TestClass]
public class TickCostTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private const int DefaultConcurrency = 8; // SuperStatusConfig.MaxConcurrentChecks
    private static bool Full => Environment.GetEnvironmentVariable("SUPERSTATUS_TICK_COST_FULL") == "1";

    [TestMethod]
    public async Task SlowChannels_WholeTick_StaysInBudget()
    {
        // 8 checks × 2 profiles × 3 channels, all alerting in one tick: one channel hangs into
        // its timeout on both attempts, one is slow and then fails, one is healthy. The
        // dead-man URL hangs into its timeout too.
        const int checks = 8, profiles = 2;
        double scale = Full ? 1 : 1.0 / 50;
        var options = AlertDeliveryOptions.Default with { AttemptTimeout = AlertDeliveryOptions.Default.AttemptTimeout * scale };
        var pingTimeout = SchedulerDeadMan.PingTimeout * scale;
        var channels = new[]
        {
            new Channel("a-hanging", Timeout.InfiniteTimeSpan, fails: true),
            new Channel("b-slow-failing", options.AttemptTimeout * 0.6, fails: true),
            new Channel("c-healthy", TimeSpan.Zero, fails: false),
        };

        var (elapsed, result, rows) = await RunTickAsync(checks, profiles, channels, options, pingTimeout);

        Assert.AreEqual(new StatusCheckTickResult(checks, checks), result);
        Assert.AreEqual(checks * profiles * 5, rows.Count, "two attempts on each failing channel, one on the healthy one");
        Assert.AreEqual(checks * profiles, rows.Count(r => r.Outcome == AlertOutcome.Fired));
        // What the tick must wait for: ceil(checks / concurrency) rounds of two timed-out
        // attempts, plus the ping. Everything else is overhead.
        var rounds = Math.Ceiling((double)checks / DefaultConcurrency);
        var waiting = options.AttemptTimeout * 2 * rounds + pingTimeout;
        var fullWaiting = AlertDeliveryOptions.Default.AttemptTimeout * 2 * rounds + SchedulerDeadMan.PingTimeout;
        var projected = elapsed - waiting + fullWaiting;
        Console.WriteLine($"#456 slow channels: {checks} checks × {profiles} profiles × {channels.Length} channels, concurrency {DefaultConcurrency}: "
            + $"measured {elapsed.TotalSeconds:F2} s at scale {scale:F2}, projected {projected.TotalSeconds:F2} s (budget {Budget.TotalSeconds} s)");
        Assert.IsTrue(projected <= Budget, $"the tick takes {projected} with the production timeouts, over the {Budget} budget");
    }

    [TestMethod]
    public async Task TwoHundredOutages_TwoChannels_WholeTick_StaysInBudget()
    {
        // #454's load case through the whole tick: 200 checks × 1 profile × 2 channels, one of
        // them slow (20 ms) and failing, hence retried.
        const int checks = 200;
        var channels = new[]
        {
            new Channel("a-ok", TimeSpan.Zero, fails: false),
            new Channel("b-failing", TimeSpan.FromMilliseconds(20), fails: true),
        };

        var (elapsed, result, rows) = await RunTickAsync(checks, 1, channels, AlertDeliveryOptions.Default, TimeSpan.FromMilliseconds(200));

        Assert.AreEqual(new StatusCheckTickResult(checks, checks), result);
        Assert.AreEqual(checks * 3, rows.Count, "one row per attempt");
        Console.WriteLine($"#456 load: {checks} checks × 1 profile × 2 channels, concurrency {DefaultConcurrency}: {elapsed.TotalSeconds:F2} s (budget {Budget.TotalSeconds} s)");
        Assert.IsTrue(elapsed <= Budget, $"the tick took {elapsed}, over the {Budget} budget");
    }

    private static async Task<(TimeSpan Elapsed, StatusCheckTickResult Result, List<AlertDeliveryLog> Rows)> RunTickAsync(
        int checks, int profiles, Channel[] channels, AlertDeliveryOptions options, TimeSpan pingTimeout)
    {
        // One connection per scope to a shared in-memory database, like Npgsql in production.
        var connString = $"DataSource=tickcost-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        using var keepAlive = new SqliteConnection(connString);
        keepAlive.Open();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<SuperStatusDb>(o => o.UseSqlite(connString));
        services.AddRepositories();
        services.AddScoped<IStatusCheckService, StatusCheckService>();
        services.AddScoped<IAutoIncidentCoordinator, NoopAutoIncidents>();
        services.AddScoped<IAlertEvaluator, AlertEvaluator>();
        services.AddSingleton(options);
        services.AddSingleton<AlertDeliveryDispatcher>();
        foreach (var channel in channels) services.AddSingleton<INotificationProvider>(channel);
        services.AddScoped<INotificationProviderRegistry, NotificationProviderRegistry>();
        services.AddSingleton<IHttpClientFactory>(new FailingProbeFactory());
        services.AddSingleton(new SchedulerConcurrencyOptions(DefaultConcurrency));
        await using var sp = services.BuildServiceProvider();

        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SuperStatusDb>();
        db.Database.EnsureCreated();
        var sla = SlaTestUtil.Mirror(60_000);
        var linked = Enumerable.Range(0, profiles).Select(p => new AlertProfile
        {
            Name = $"profile {p}", CreatedUtc = DateTime.UtcNow,
            Channels = channels.Select(c => new AlertProfileChannel { ProviderType = c.Descriptor.TypeId, IsEnabled = true }).ToList(),
        }).ToList();
        for (int i = 0; i < checks; i++)
        {
            // One failure below its threshold: this tick's failure alerts.
            var check = new StatusCheck
            {
                Title = $"svc{i}", StatusCheckUrl = "http://svc.test", ExpectedStatusCode = 200, ServiceLogoUrl = string.Empty,
                Enabled = true, IntervalSeconds = 60, Created = DateTime.UtcNow, Sla = sla,
                AlertOnFailureThreshold = 2, ConsecutiveFailures = 1, DownSinceUtc = DateTime.UtcNow.AddMinutes(-1),
            };
            db.StatusCheckSet.Add(check);
            foreach (var profile in linked)
                db.StatusCheckAlertProfileSet.Add(new StatusCheckAlertProfile { StatusCheck = check, AlertProfile = profile });
        }
        await db.SaveChangesAsync();

        var job = new SuperStatusCheckJob(sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<SchedulerConcurrencyOptions>(), NullLogger<StatusCheckService>.Instance);
        using var deadMan = new SchedulerDeadMan("https://deadman.test/ping", new HangingHandler(), TimeProvider.System,
            NullLogger<SchedulerDeadMan>.Instance, pingTimeout);

        var clock = Stopwatch.StartNew();
        var result = await job.RunDueChecksAsync();
        await deadMan.PingAsync(result, CancellationToken.None);
        clock.Stop();

        return (clock.Elapsed, result, await db.AlertDeliveryLogSet.AsNoTracking().ToListAsync());
    }

    private sealed class Channel(string typeId, TimeSpan latency, bool fails) : INotificationProvider
    {
        public NotificationDescriptor Descriptor { get; } = new(typeId, typeId, "x", supportsTest: false);
        public async Task<NotificationSendResult> SendAsync(NotificationContext context, CancellationToken cancellationToken = default)
        {
            await Task.Delay(latency, cancellationToken);
            return fails ? NotificationSendResult.Failed("target", "refused") : NotificationSendResult.Sent("target");
        }
    }

    private sealed class NoopAutoIncidents : IAutoIncidentCoordinator
    {
        public Task EvaluateAsync(StatusCheck check, FailType failType, bool wasDown, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> ShouldDraftNowAsync(StatusCheck check, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class FailingProbeFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler());
        private sealed class Handler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        }
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
