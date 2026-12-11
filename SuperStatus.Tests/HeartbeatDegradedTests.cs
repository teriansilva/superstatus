using System.Data.Common;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SuperStatus.ApiService;
using SuperStatus.Data.Constants;
using SuperStatus.Data.DatabaseContext;
using SuperStatus.Data.Repositories;
using SuperStatus.Services.Providers;
using SuperStatus.Services.Providers.Heartbeat;
using SuperStatus.Web;

namespace SuperStatus.Tests;

/// <summary>
/// #460: a heartbeat ping can report itself degraded (<c>?status=degraded</c>). Provider
/// classification, the single-statement sink, and strict validation at BOTH ingress layers
/// (the public Web edge and the internal API sink) — a rejected status writes nothing.
/// </summary>
public partial class CheckProviderTests
{
    private static ProbeContext HbCtx(string configJson, DateTime? lastSignalUtc, bool degraded)
        => new(1, "heartbeat", configJson, TimeSpan.FromSeconds(10), lastSignalUtc, degraded);

    // ---- provider -----------------------------------------------------------------------

    [TestMethod]
    public async Task Heartbeat_FreshDegradedPing_IsDegraded_NotDown()
    {
        var probe = await new HeartbeatCheckProvider()
            .ProbeAsync(HbCtx(HbConfig(), DateTime.UtcNow.AddSeconds(-10), degraded: true));

        Assert.AreEqual(FailType.ResponseTime, probe.FailType, "a fresh degraded ping is degraded (alerts as a warning).");
        Assert.IsTrue(probe.Reachable, "the agent is alive.");
        Assert.AreEqual("agent reported degraded", probe.Message);
        Assert.IsNotNull(probe.MetricsJson);
    }

    [TestMethod]
    public async Task Heartbeat_OverdueDegradedPing_IsDown_OverdueWins()
    {
        var probe = await new HeartbeatCheckProvider()
            .ProbeAsync(HbCtx(HbConfig(intervalSeconds: 60, graceSeconds: 60), DateTime.UtcNow.AddHours(-1), degraded: true));

        Assert.AreEqual(FailType.Unreachable, probe.FailType, "a stale degraded flag never masks a dead agent.");
        Assert.IsFalse(probe.Reachable);
    }

    // ---- status parsing -----------------------------------------------------------------

    [TestMethod]
    public void PingStatus_AllowList()
    {
        Assert.IsTrue(HeartbeatPingStatus.TryParse(Array.Empty<string?>(), out var d0) && !d0, "absent = healthy");
        Assert.IsTrue(HeartbeatPingStatus.TryParse(new[] { "ok" }, out var d1) && !d1);
        Assert.IsTrue(HeartbeatPingStatus.TryParse(new[] { "degraded" }, out var d2) && d2);
        foreach (var bad in new[] { "", "down", "Degraded", "OK", " degraded", "warn" })
            Assert.IsFalse(HeartbeatPingStatus.TryParse(new[] { bad }, out _), $"'{bad}' is rejected");
        Assert.IsFalse(HeartbeatPingStatus.TryParse(new[] { "ok", "degraded" }, out _), "a repeated parameter is ambiguous → rejected");
        Assert.IsFalse(HeartbeatPingStatus.TryParse(new[] { "degraded", "degraded" }, out _), "even when the values agree");
    }

    // ---- sink: one statement --------------------------------------------------------------

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public List<string> Commands { get; } = new();
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        { Commands.Add(command.CommandText); return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken); }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        { Commands.Add(command.CommandText); return base.ReaderExecutingAsync(command, eventData, result, cancellationToken); }
        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        { Commands.Add(command.CommandText); return base.ScalarExecutingAsync(command, eventData, result, cancellationToken); }
    }

    [TestMethod]
    public async Task RecordHeartbeat_Degraded_IsOneUpdate_NoRead_AndAPlainPingClearsIt()
    {
        var (db, conn) = Relational(); using var _ = db; using var __ = conn;
        var check = PersistHeartbeatCheck(db, DateTime.UtcNow.AddHours(-1));

        var counter = new CommandCounter();
        using var counted = new SuperStatusDb(new DbContextOptionsBuilder<SuperStatusDb>().UseSqlite(conn).AddInterceptors(counter).Options);
        var repo = new StatusCheckRepository(counted);

        Assert.IsTrue(await repo.RecordHeartbeatAsync(check.HeartbeatToken!, DateTime.UtcNow, degraded: true));
        Assert.AreEqual(1, counter.Commands.Count, "the ping hot path stays exactly one statement…");
        StringAssert.StartsWith(counter.Commands[0].TrimStart(), "UPDATE", "…and it is the UPDATE (no read first).");

        var row = await db.StatusCheckSet.AsNoTracking().FirstAsync(c => c.Id == check.Id);
        Assert.IsTrue(row.LastHeartbeatDegraded);
        Assert.IsTrue(DateTime.UtcNow - row.LastHeartbeatUtc!.Value < TimeSpan.FromMinutes(1), "timestamp + flag land together");

        Assert.IsTrue(await repo.RecordHeartbeatAsync(check.HeartbeatToken!, DateTime.UtcNow));
        Assert.IsFalse((await db.StatusCheckSet.AsNoTracking().FirstAsync(c => c.Id == check.Id)).LastHeartbeatDegraded,
            "a plain ping clears a previously degraded flag");
    }

    [TestMethod]
    public async Task Execute_DegradedPing_IsDegradedEndToEnd_PlainPingRecovers()
    {
        var (db, conn) = Relational(); using var _ = db; using var __ = conn;
        var svc = ServiceWithHeartbeat(db);
        var check = PersistHeartbeatCheck(db, DateTime.UtcNow.AddMinutes(-1));

        await svc.RecordHeartbeatAsync(check.HeartbeatToken!, degraded: true);
        await db.Entry(check).ReloadAsync();
        Assert.AreEqual(FailType.ResponseTime, (await svc.ExecuteStatusCheck(check)).FailType);

        await svc.RecordHeartbeatAsync(check.HeartbeatToken!);
        await db.Entry(check).ReloadAsync();
        Assert.AreEqual(FailType.NoFail, (await svc.ExecuteStatusCheck(check)).FailType);
    }

    // ---- the ping owns the signal: other saves never write it back (Hermes, PR #462) ---------

    [TestMethod]
    [DataRow(true, false, DisplayName = "loaded degraded → plain ping → stale degraded outcome saved")]
    [DataRow(false, true, DisplayName = "loaded healthy → degraded ping → stale healthy outcome saved")]
    public async Task OutcomeSave_AfterAPingLandedSinceLoad_KeepsThePingsSignal(bool loadedDegraded, bool pingDegraded)
    {
        var (db, conn) = Relational(); using var _ = db; using var __ = conn;
        var svc = ServiceWithHeartbeat(db);
        var check = PersistHeartbeatCheck(db, DateTime.UtcNow.AddMinutes(-5));
        check.LastHeartbeatDegraded = loadedDegraded;
        check.ConsecutiveFailures = loadedDegraded ? 2 : 0;
        check.DownSinceUtc = loadedDegraded ? DateTime.UtcNow.AddMinutes(-5) : null;
        await db.SaveChangesAsync();
        var staleStamp = check.LastHeartbeatUtc;

        // The scheduler loaded `check` (tracked, now stale) and probed it; meanwhile a ping lands.
        Assert.IsTrue(await svc.RecordHeartbeatAsync(check.HeartbeatToken!, pingDegraded));

        // …then the earlier outcome is saved from the stale entity (the state changes, so it writes).
        await svc.RecordCheckOutcomeAsync(check, loadedDegraded ? FailType.ResponseTime : FailType.StatusCode);

        var row = await db.StatusCheckSet.AsNoTracking().FirstAsync(c => c.Id == check.Id);
        Assert.AreEqual(pingDegraded, row.LastHeartbeatDegraded, "the ping's flag survives the outcome save");
        Assert.IsTrue(row.LastHeartbeatUtc > staleStamp, "and so does the ping's timestamp");
        Assert.AreEqual(loadedDegraded ? 3 : 1, row.ConsecutiveFailures, "the outcome itself was written");

        using var fresh = new SuperStatusDb(new DbContextOptionsBuilder<SuperStatusDb>().UseSqlite(conn).Options);
        var reloaded = await fresh.StatusCheckSet.Include(c => c.Sla).FirstAsync(c => c.Id == check.Id);
        var next = await ServiceWithHeartbeat(fresh).ExecuteStatusCheck(reloaded);
        Assert.AreEqual(pingDegraded ? FailType.ResponseTime : FailType.NoFail, next.FailType,
            "the next probe sees the acknowledged ping, not the stale outcome");
    }

    [TestMethod]
    public async Task EnableAndConfigEdits_AfterAPingLandedSinceLoad_KeepThePingsSignal()
    {
        var (db, conn) = Relational(); using var _ = db; using var __ = conn;
        var svc = ServiceWithHeartbeat(db);
        var check = PersistHeartbeatCheck(db, DateTime.UtcNow.AddMinutes(-5)); // tracked: every later load in this context returns it stale

        Assert.IsTrue(await svc.RecordHeartbeatAsync(check.HeartbeatToken!, degraded: true));
        await svc.SetEnabledAsync(check.Id, false);
        Assert.IsTrue((await db.StatusCheckSet.AsNoTracking().FirstAsync(c => c.Id == check.Id)).LastHeartbeatDegraded, "pause keeps it");

        var edit = new SuperStatus.Data.ViewModels.StatusCheckViewModelBase
        {
            Id = check.Id, Title = "renamed", ProviderType = HeartbeatCheckProvider.TypeId,
            IntervalSeconds = 60, Enabled = true, ServiceLogoUrl = string.Empty, StatusCheckUrl = string.Empty,
        };
        edit.ProviderConfig["intervalSeconds"] = "3600";
        edit.ProviderConfig["graceSeconds"] = "300";
        await svc.AddOrUpdateStatusCheck(edit);

        var row = await db.StatusCheckSet.AsNoTracking().FirstAsync(c => c.Id == check.Id);
        Assert.AreEqual("renamed", row.Title);
        Assert.IsTrue(row.LastHeartbeatDegraded, "an edit that keeps the heartbeat doesn't own the signal");
    }

    [TestMethod]
    public async Task Convert_DegradedHeartbeat_AwayAndBack_StartsHealthy()
    {
        var (db, conn) = Relational(); using var _ = db; using var __ = conn;
        var svc = ServiceWithHeartbeat(db);

        var hbVm = new SuperStatus.Data.ViewModels.StatusCheckViewModelBase
        {
            Title = "Worker", ProviderType = HeartbeatCheckProvider.TypeId,
            IntervalSeconds = 60, Enabled = true, ServiceLogoUrl = string.Empty, StatusCheckUrl = string.Empty,
        };
        hbVm.ProviderConfig["intervalSeconds"] = "3600";
        hbVm.ProviderConfig["graceSeconds"] = "300";
        var hb = await svc.AddOrUpdateStatusCheck(hbVm);
        Assert.IsTrue(await svc.RecordHeartbeatAsync(hb.HeartbeatToken!, degraded: true));
        await db.Entry(hb).ReloadAsync();
        Assert.IsTrue(hb.LastHeartbeatDegraded);

        var toHttp = new SuperStatus.Data.ViewModels.StatusCheckViewModelBase
        {
            Id = hb.Id, Title = hb.Title, ProviderType = "http",
            IntervalSeconds = 60, Enabled = true, ServiceLogoUrl = string.Empty, StatusCheckUrl = "https://api.example.com/health",
        };
        toHttp.ProviderConfig["url"] = "https://api.example.com/health";
        toHttp.ProviderConfig["expectedStatusCode"] = "200";
        await svc.AddOrUpdateStatusCheck(toHttp);
        Assert.IsFalse((await db.StatusCheckSet.AsNoTracking().FirstAsync(c => c.Id == hb.Id)).LastHeartbeatDegraded,
            "revoking the signal clears its state");

        // Simulate a stale degraded flag on the row (e.g. written before this fix) to prove the
        // mint path resets it rather than merely inheriting the revoke's reset.
        await db.StatusCheckSet.Where(c => c.Id == hb.Id).ExecuteUpdateAsync(x => x.SetProperty(c => c.LastHeartbeatDegraded, true));
        await db.Entry(hb).ReloadAsync();

        hbVm.Id = hb.Id;
        var again = await svc.AddOrUpdateStatusCheck(hbVm);
        Assert.AreNotEqual(string.Empty, again.HeartbeatToken ?? string.Empty, "a fresh token was minted");
        var row = await db.StatusCheckSet.AsNoTracking().FirstAsync(c => c.Id == hb.Id);
        Assert.IsFalse(row.LastHeartbeatDegraded, "a freshly minted heartbeat starts healthy");

        var probe = await new HeartbeatCheckProvider()
            .ProbeAsync(HbCtx(HbConfig(), row.LastHeartbeatUtc, row.LastHeartbeatDegraded));
        Assert.AreEqual(FailType.NoFail, probe.FailType, "no warning before any degraded ping on the new token");
    }

    // ---- ingress: API sink + Web edge -------------------------------------------------------

    private static QueryCollection Query(string queryString)
        => new(QueryHelpers.ParseQuery(queryString));

    private static int StatusOf(IResult result) => ((IStatusCodeHttpResult)result).StatusCode!.Value;

    private static readonly string[] RejectedQueries =
    {
        "?status=", "?status=down", "?status=Degraded", "?status=warn", "?status=ok&status=degraded", "?status=degraded&status=degraded",
    };

    [TestMethod]
    public async Task ApiSink_RejectedStatus_Is400_AndChangesNeitherHeartbeatField()
    {
        var (db, conn) = Relational(); using var _ = db; using var __ = conn;
        var svc = ServiceWithHeartbeat(db);
        var lastPing = DateTime.UtcNow.AddHours(-1);
        var check = PersistHeartbeatCheck(db, lastPing);

        foreach (var q in RejectedQueries)
        {
            var result = await HeartbeatSinkEndpoint.HandleAsync(check.HeartbeatToken!, Query(q), svc, CancellationToken.None);
            Assert.AreEqual(StatusCodes.Status400BadRequest, StatusOf(result), q);
            var row = await db.StatusCheckSet.AsNoTracking().FirstAsync(c => c.Id == check.Id);
            Assert.AreEqual(lastPing, row.LastHeartbeatUtc, $"{q}: timestamp untouched");
            Assert.IsFalse(row.LastHeartbeatDegraded, $"{q}: flag untouched");
        }
    }

    [TestMethod]
    public async Task ApiSink_ValidStatuses_Record_UnknownToken_404()
    {
        var (db, conn) = Relational(); using var _ = db; using var __ = conn;
        var svc = ServiceWithHeartbeat(db);
        var check = PersistHeartbeatCheck(db, DateTime.UtcNow.AddHours(-1));

        Assert.AreEqual(204, StatusOf(await HeartbeatSinkEndpoint.HandleAsync(check.HeartbeatToken!, Query("?status=degraded"), svc, CancellationToken.None)));
        Assert.IsTrue((await db.StatusCheckSet.AsNoTracking().FirstAsync(c => c.Id == check.Id)).LastHeartbeatDegraded);
        Assert.AreEqual(204, StatusOf(await HeartbeatSinkEndpoint.HandleAsync(check.HeartbeatToken!, Query("?status=ok"), svc, CancellationToken.None)));
        Assert.IsFalse((await db.StatusCheckSet.AsNoTracking().FirstAsync(c => c.Id == check.Id)).LastHeartbeatDegraded);
        Assert.AreEqual(404, StatusOf(await HeartbeatSinkEndpoint.HandleAsync("deadbeefdeadbeefdeadbeefdeadbeef", Query("?status=degraded"), svc, CancellationToken.None)));
    }

    /// <summary>Routes the forwarder's request into the real API sink handler + service, so
    /// a test covers the whole Web edge → API sink → DB path without either host.</summary>
    private sealed class SinkHandler(Func<string, IQueryCollection, Task<IResult>> sink) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            var token = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath["/heartbeat/".Length..]);
            var result = await sink(token, new QueryCollection(QueryHelpers.ParseQuery(request.RequestUri.Query)));
            return new HttpResponseMessage((HttpStatusCode)StatusOf(result));
        }
    }

    private static (HeartbeatForwarder Forwarder, SinkHandler Handler) ForwarderInto(SuperStatus.Services.Services.IStatusCheckService svc)
    {
        var handler = new SinkHandler((token, q) => HeartbeatSinkEndpoint.HandleAsync(token, q, svc, CancellationToken.None));
        return (new HeartbeatForwarder(new HttpClient(handler) { BaseAddress = new Uri("http://api.test") }), handler);
    }

    [TestMethod]
    public async Task WebEdge_RejectedStatus_Is400_NeverReachesTheApi_NothingRecorded()
    {
        var (db, conn) = Relational(); using var _ = db; using var __ = conn;
        var svc = ServiceWithHeartbeat(db);
        var lastPing = DateTime.UtcNow.AddHours(-1);
        var check = PersistHeartbeatCheck(db, lastPing);
        var (forwarder, handler) = ForwarderInto(svc);

        foreach (var q in RejectedQueries)
            Assert.AreEqual(400, StatusOf(await HeartbeatPingEndpoint.HandleAsync(check.HeartbeatToken!, Query(q), forwarder, CancellationToken.None)), q);

        Assert.AreEqual(0, handler.Requests.Count, "the edge rejects before forwarding");
        var row = await db.StatusCheckSet.AsNoTracking().FirstAsync(c => c.Id == check.Id);
        Assert.AreEqual(lastPing, row.LastHeartbeatUtc);
        Assert.IsFalse(row.LastHeartbeatDegraded);
    }

    [TestMethod]
    public async Task WebEdge_ToApiSink_DegradedThenPlain_EndToEnd()
    {
        var (db, conn) = Relational(); using var _ = db; using var __ = conn;
        var svc = ServiceWithHeartbeat(db);
        var check = PersistHeartbeatCheck(db, DateTime.UtcNow.AddHours(-1));
        var (forwarder, handler) = ForwarderInto(svc);

        Assert.AreEqual(204, StatusOf(await HeartbeatPingEndpoint.HandleAsync(check.HeartbeatToken!, Query("?status=degraded"), forwarder, CancellationToken.None)));
        Assert.AreEqual("?status=degraded", handler.Requests[^1].Query, "forwarded in canonical form");
        Assert.IsTrue((await db.StatusCheckSet.AsNoTracking().FirstAsync(c => c.Id == check.Id)).LastHeartbeatDegraded);

        Assert.AreEqual(204, StatusOf(await HeartbeatPingEndpoint.HandleAsync(check.HeartbeatToken!, Query(""), forwarder, CancellationToken.None)));
        Assert.AreEqual(string.Empty, handler.Requests[^1].Query, "a healthy ping forwards no query");
        Assert.IsFalse((await db.StatusCheckSet.AsNoTracking().FirstAsync(c => c.Id == check.Id)).LastHeartbeatDegraded);

        Assert.AreEqual(204, StatusOf(await HeartbeatPingEndpoint.HandleAsync(check.HeartbeatToken!, Query("?status=ok"), forwarder, CancellationToken.None)));
        Assert.AreEqual(string.Empty, handler.Requests[^1].Query);
    }
}
