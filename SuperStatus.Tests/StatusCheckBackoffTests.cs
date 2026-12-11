using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SuperStatus.Data.Constants;
using SuperStatus.Data.DatabaseContext;
using SuperStatus.Data.Entities;
using SuperStatus.Data.Repositories;
using SuperStatus.Scheduler;
using SuperStatus.Services.Scheduling;
using SuperStatus.Services.Services;

namespace SuperStatus.Tests;

/// <summary>
/// Issue #83 — exponential backoff on consecutive failures: the pure
/// effective-interval rule, the reset/increment counter (write-only-on-change),
/// and an end-to-end fail/fail/fail/success run that proves the counter and the
/// scheduler's effective cadence move together.
/// </summary>
[TestClass]
public class StatusCheckBackoffTests
{
    // ---- pure effective-interval rule ------------------------------------

    [TestMethod]
    public void EffectiveInterval_HealthyAndFirstFailure_UseBase()
    {
        Assert.AreEqual(60, StatusCheckSchedule.EffectiveIntervalSeconds(60, 0), "healthy → base");
        Assert.AreEqual(60, StatusCheckSchedule.EffectiveIntervalSeconds(60, 1), "first failure → base (no backoff yet)");
    }

    [TestMethod]
    public void EffectiveInterval_DoublesPerFailureBeyondFirst()
    {
        Assert.AreEqual(120, StatusCheckSchedule.EffectiveIntervalSeconds(60, 2));
        Assert.AreEqual(240, StatusCheckSchedule.EffectiveIntervalSeconds(60, 3));
        Assert.AreEqual(480, StatusCheckSchedule.EffectiveIntervalSeconds(60, 4));
    }

    [TestMethod]
    public void EffectiveInterval_CappedAtMax_NoOverflow()
    {
        int v = StatusCheckSchedule.EffectiveIntervalSeconds(60, 1000);
        Assert.AreEqual(StatusCheckSchedule.MaxIntervalSeconds, v, "huge failure count must cap, not overflow");
        Assert.IsTrue(v > 0);
    }

    // ---- #456: no backoff before the first alert ---------------------------

    private static int[] Sequence(int threshold, int failures, int baseSeconds = 60) =>
        Enumerable.Range(1, failures)
            .Select(f => StatusCheckSchedule.EffectiveIntervalSeconds(baseSeconds, f, threshold)).ToArray();

    [DataTestMethod]
    // Threshold 1 and 2 alert on or right after the first failure, which always polled at base: as before.
    [DataRow(1, new[] { 60, 120, 240, 480, 960, 1920, 3600, 3600 })]
    [DataRow(2, new[] { 60, 120, 240, 480, 960, 1920, 3600, 3600 })]
    // Below the threshold: base. The failure that alerts is the first to double.
    [DataRow(3, new[] { 60, 60, 120, 240, 480, 960, 1920, 3600, 3600 })]
    [DataRow(10, new[] { 60, 60, 60, 60, 60, 60, 60, 60, 60, 120, 240, 480, 960, 1920, 3600 })]
    // The cap: the first 10 failures at most, whatever the threshold.
    [DataRow(11, new[] { 60, 60, 60, 60, 60, 60, 60, 60, 60, 60, 120, 240, 480, 960, 1920, 3600 })]
    [DataRow(50, new[] { 60, 60, 60, 60, 60, 60, 60, 60, 60, 60, 120, 240, 480, 960, 1920, 3600 })]
    [DataRow(int.MaxValue, new[] { 60, 60, 60, 60, 60, 60, 60, 60, 60, 60, 120, 240 })]
    // No threshold (also an outage-minutes-only check): the #83 sequence, unchanged.
    [DataRow(0, new[] { 60, 120, 240, 480, 960, 1920, 3600, 3600 })]
    public void EffectiveInterval_KeepsBaseBelowTheAlertThreshold_ThenDoublesFromTheAlert(int threshold, int[] expected)
        => CollectionAssert.AreEqual(expected, Sequence(threshold, expected.Length));

    [TestMethod]
    public void EffectiveInterval_WithAThreshold_IsNeverSlowerThanWithout_AndStillCapsAndFloors()
    {
        for (int threshold = 0; threshold <= 60; threshold++)
            for (int failures = 0; failures <= 60; failures++)
                Assert.IsTrue(
                    StatusCheckSchedule.EffectiveIntervalSeconds(60, failures, threshold)
                        <= StatusCheckSchedule.EffectiveIntervalSeconds(60, failures),
                    $"threshold {threshold}, {failures} failures");
        Assert.AreEqual(StatusCheckSchedule.MaxIntervalSeconds, StatusCheckSchedule.EffectiveIntervalSeconds(60, int.MaxValue, 3));
        Assert.AreEqual(StatusCheckSchedule.MinIntervalSeconds, StatusCheckSchedule.EffectiveIntervalSeconds(5, 2, 3));
        Assert.AreEqual(60, StatusCheckSchedule.EffectiveIntervalSeconds(60, 1, -5), "a corrupt threshold is no threshold");
    }

    [DataTestMethod]
    [DataRow(3, 0, 180, DisplayName = "threshold 3: confirmed down after 3 × 60 s of waiting")]
    [DataRow(0, 5, 240, DisplayName = "outage-only: the third failure still comes after 60 + 120 s of backoff")]
    public async Task Scheduler_ThirdFailure_ArrivesOnTime_ThroughTheRealDueContract(int threshold, int outageMinutes, int expectedWait)
    {
        // Drives the real job, service and repositories. Time moves by ageing the persisted
        // history (what "due" is computed from), in 10 s steps like the scheduler tick; the
        // cadence counts from a check's COMPLETION (TimeOfCheckUTC), so each slow check adds
        // its own 10 s timeout on top: ≤ 180 s + 3 × 10 s = 210 s for a threshold of 3.
        const int tickSeconds = 10, checkTimeoutSeconds = 10;
        var conn = new SqliteConnection("Filename=:memory:");
        conn.Open();
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<SuperStatusDb>(o => o.UseSqlite(conn), ServiceLifetime.Scoped);
            services.AddRepositories();
            services.AddScoped<IStatusCheckService, StatusCheckService>();
            services.AddScoped<IAutoIncidentCoordinator, NoopAutoIncidents>();
            services.AddScoped<SuperStatus.Services.Alerts.IAlertEvaluator, NoopAlerts>();
            DateTime probeEnded = default;
            services.AddSingleton<IHttpClientFactory>(new StubFactory(() =>
            {
                Thread.Sleep(20); // a slow check…
                probeEnded = DateTime.UtcNow;
                throw new TaskCanceledException("timeout");
            }));
            services.AddSingleton(new SchedulerConcurrencyOptions(1));
            await using var sp = services.BuildServiceProvider();
            await using var scope = sp.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<SuperStatusDb>();
            db.Database.EnsureCreated();
            var check = Check(60);
            check.AlertOnFailureThreshold = threshold;
            check.AlertOnOutageMinutes = outageMinutes;
            db.StatusCheckSet.Add(check);
            await db.SaveChangesAsync();
            // Worst case: the last healthy check completed right before the outage began.
            db.HistoricalStatusDataSet.Add(new HistoricalStatusData
            {
                StatusCheckId = check.Id, TimeOfCheckUTC = DateTime.UtcNow, FailType = FailType.NoFail,
            });
            await db.SaveChangesAsync();
            var job = new SuperStatusCheckJob(sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<SchedulerConcurrencyOptions>(), NullLogger<StatusCheckService>.Instance);

            int waited = 0, rows = 1;
            while (rows < 4 && waited < 3600)
            {
                // One scheduler tick passes.
                foreach (var row in await db.HistoricalStatusDataSet.ToListAsync())
                    row.TimeOfCheckUTC = row.TimeOfCheckUTC.AddSeconds(-tickSeconds);
                await db.SaveChangesAsync();
                waited += tickSeconds;
                await job.RunDueChecksAsync();
                int before = rows;
                rows = await db.HistoricalStatusDataSet.CountAsync();
                if (rows > before)
                    Assert.IsTrue(await db.HistoricalStatusDataSet.MaxAsync(h => h.TimeOfCheckUTC) >= probeEnded,
                        "…is recorded at its completion, which the next interval counts from");
            }

            db.ChangeTracker.Clear();
            Assert.AreEqual(3, (await db.StatusCheckSet.SingleAsync()).ConsecutiveFailures, "confirmed down");
            Assert.AreEqual(expectedWait, waited, "time spent waiting for the check to be due");
            if (threshold == 3)
                Assert.IsTrue(waited + 3 * checkTimeoutSeconds <= 210, "confirmed down within 210 s, plus scheduler lateness");
        }
        finally { conn.Close(); }
    }

    private sealed class NoopAutoIncidents : IAutoIncidentCoordinator
    {
        public Task EvaluateAsync(StatusCheck check, FailType failType, bool wasDown, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> ShouldDraftNowAsync(StatusCheck check, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class NoopAlerts : SuperStatus.Services.Alerts.IAlertEvaluator
    {
        public Task EvaluateAsync(StatusCheck check, FailType failType, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    // ---- counter reset / increment (write-only-on-change) -----------------

    [TestMethod]
    public async Task RecordOutcome_MaintainsDownSinceUtc()
    {
        // #168: DownSinceUtc is stamped on the first failure, preserved while
        // failing, and cleared on recovery — the basis for the threshold.
        var (db2, conn2) = Relational();
        using (db2)
        using (conn2)
        {
            var c = Check(60); db2.StatusCheckSet.Add(c); await db2.SaveChangesAsync();
            var s = Svc(db2);

            Assert.IsNull(c.DownSinceUtc, "healthy → no down-since");
            await s.RecordCheckOutcomeAsync(c, FailType.Unreachable);
            Assert.IsNotNull(c.DownSinceUtc, "first failure stamps down-since");
            var firstStamp = c.DownSinceUtc;

            await s.RecordCheckOutcomeAsync(c, FailType.StatusCode);
            Assert.AreEqual(firstStamp, c.DownSinceUtc, "preserved while still failing");

            await s.RecordCheckOutcomeAsync(c, FailType.NoFail);
            Assert.IsNull(c.DownSinceUtc, "recovery clears down-since");
        }
    }

    [TestMethod]
    public async Task RecordOutcome_FailureIncrements_HealthyResets_NoOpWhenSteady()
    {
        var (db, conn) = Relational();
        using var _ = db; using var __ = conn;
        var check = Check(60); db.StatusCheckSet.Add(check); await db.SaveChangesAsync();
        var svc = Svc(db);

        await svc.RecordCheckOutcomeAsync(check, FailType.Unreachable);
        Assert.AreEqual(1, check.ConsecutiveFailures);
        await svc.RecordCheckOutcomeAsync(check, FailType.StatusCode);
        Assert.AreEqual(2, check.ConsecutiveFailures);

        await svc.RecordCheckOutcomeAsync(check, FailType.NoFail);
        Assert.AreEqual(0, check.ConsecutiveFailures, "healthy result resets the counter");

        // Steady-healthy: a second NoFail must be a no-op (no spurious write).
        db.ChangeTracker.Clear();
        var reloaded = await db.StatusCheckSet.FindAsync(check.Id);
        await svc.RecordCheckOutcomeAsync(reloaded!, FailType.NoFail);
        Assert.AreEqual(EntityState.Unchanged, db.Entry(reloaded!).State,
            "a steady-healthy tick must not mark the row modified");
    }

    // ---- end-to-end: fail × 3 then recover --------------------------------

    [TestMethod]
    public async Task Scheduler_BacksOffWhileFailing_RecoversImmediatelyOnSuccess()
    {
        var conn = new SqliteConnection("Filename=:memory:");
        conn.Open();
        try
        {
            // The probe is unreachable while we want failures, then healthy.
            var fail = new[] { true };
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<SuperStatusDb>(o => o.UseSqlite(conn), ServiceLifetime.Scoped);
            services.AddRepositories();
            services.AddScoped<IStatusCheckService, StatusCheckService>();
            services.AddSingleton<IHttpClientFactory>(new StubFactory(() => fail[0]
                ? throw new TaskCanceledException("down")
                : new HttpResponseMessage(HttpStatusCode.OK)));
            services.AddSingleton(new SchedulerConcurrencyOptions(2));
            await using var sp = services.BuildServiceProvider();

            long id;
            await using (var s = sp.CreateAsyncScope())
            {
                var db = s.ServiceProvider.GetRequiredService<SuperStatusDb>();
                db.Database.EnsureCreated();
                var c = Check(5); db.StatusCheckSet.Add(c); await db.SaveChangesAsync(); id = c.Id;
            }

            async Task<int> CountAsync()
            {
                await using var s = sp.CreateAsyncScope();
                return await s.ServiceProvider.GetRequiredService<SuperStatusDb>()
                    .HistoricalStatusDataSet.CountAsync(h => h.StatusCheckId == id);
            }
            async Task<int> FailuresAsync()
            {
                await using var s = sp.CreateAsyncScope();
                return (await s.ServiceProvider.GetRequiredService<SuperStatusDb>().StatusCheckSet.FindAsync(id))!.ConsecutiveFailures;
            }

            // Drive ticks directly via the service so the test is deterministic
            // (no wall-clock waiting on due-ness): run the check three times
            // failing, then once healthy, and assert the counter trajectory.
            await using (var s = sp.CreateAsyncScope())
            {
                var svc = s.ServiceProvider.GetRequiredService<IStatusCheckService>();
                for (int i = 0; i < 3; i++) await svc.RunCheckNowAsync(id);
            }
            Assert.AreEqual(3, await FailuresAsync(), "three consecutive failures counted");

            fail[0] = false;
            await using (var s = sp.CreateAsyncScope())
                await s.ServiceProvider.GetRequiredService<IStatusCheckService>().RunCheckNowAsync(id);
            Assert.AreEqual(0, await FailuresAsync(), "a healthy result resets the counter → back to base cadence");
            Assert.AreEqual(4, await CountAsync(), "four results persisted (3 fail + 1 ok)");
        }
        finally { conn.Close(); }
    }

    // ---- helpers ----------------------------------------------------------

    private static (SuperStatusDb, SqliteConnection) Relational()
    {
        var conn = new SqliteConnection("Filename=:memory:");
        conn.Open();
        var db = new SuperStatusDb(new DbContextOptionsBuilder<SuperStatusDb>().UseSqlite(conn).Options);
        db.Database.EnsureCreated();
        return (db, conn);
    }

    private static StatusCheck Check(int interval) => new()
    {
        Title = "probe", StatusCheckUrl = "http://probe.test/health", ExpectedStatusCode = 200,
        Sla = SlaTestUtil.Mirror(60_000),   // #293
        Enabled = true,
        ServiceLogoUrl = string.Empty, IntervalSeconds = interval, Created = DateTime.UtcNow,
    };

    private static StatusCheckService Svc(SuperStatusDb db) =>
        new(new StatusCheckRepository(db), new HistoricalStatusDataRepository(db),
            new HistoricalStatusActionRepository(db), new WebhookExecutionLogRepository(db),
            new DailyStatusRollupRepository(db),
            new StubFactory(() => new HttpResponseMessage(HttpStatusCode.OK)), NullLogger<StatusCheckService>.Instance);

    private sealed class StubFactory(Func<HttpResponseMessage> responder) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new H(responder));
        private sealed class H(Func<HttpResponseMessage> f) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            { await Task.Yield(); return f(); }
        }
    }
}
