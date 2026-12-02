using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SuperStatus.Data.Constants;
using SuperStatus.Data.DatabaseContext;
using SuperStatus.Data.Entities;
using SuperStatus.Data.Repositories;
using SuperStatus.Services;
using SuperStatus.Services.Alerts;
using SuperStatus.Services.Notifications;

namespace SuperStatus.Tests;

/// <summary>
/// #456: alert delivery — concurrent and bounded, one retry, one DI scope per attempt, no
/// overlap with an attempt that ignores its cancellation (also across ticks), and host
/// shutdown that isn't mistaken for a timeout.
/// </summary>
[TestClass]
public class AlertDeliveryTests
{
    // ---- retry ------------------------------------------------------------

    [TestMethod]
    public async Task FirstAttemptFails_SecondSends_OneAlertDelivered_BothLogged()
    {
        var channel = new FakeChannel("a", (call, _) => call == 1 ? Fail("smtp refused") : Ok());
        await using var f = new Fixture(AlertDeliveryOptions.Default, channel);
        var check = f.AddDownCheck(["a"]);

        await f.EvaluateAsync(check);

        var rows = await f.RowsAsync();
        CollectionAssert.AreEqual(new[] { AlertOutcome.Failed, AlertOutcome.Fired }, rows.Select(r => r.Outcome).ToList());
        Assert.AreEqual("smtp refused", rows[0].ErrorMessage);
        Assert.IsTrue(rows[0].AttemptedUtc <= rows[1].AttemptedUtc);
        Assert.AreEqual(2, channel.Calls);
        Assert.AreEqual(1, channel.DeliveryIds.Distinct().Count(), "both attempts carry the same delivery id");
        Assert.IsFalse(string.IsNullOrEmpty(channel.DeliveryIds.First()));
    }

    [TestMethod]
    public async Task BothAttemptsFail_TwoFailedRows_NoThrow_AnchorsUnchanged_NoFurtherAttempt()
    {
        var channel = new FakeChannel("a", (_, _) => throw new InvalidOperationException("boom"));
        await using var f = new Fixture(AlertDeliveryOptions.Default, channel);
        var check = f.AddDownCheck(["a"]);

        await f.EvaluateAsync(check);
        var (episode, fired) = await f.AnchorsAsync();
        Assert.IsNotNull(episode, "the anchors are persisted before delivery");
        Assert.IsNotNull(fired);

        // Exhausted: the same outage gets no further attempt (reminders are off).
        await f.EvaluateAsync(check);

        Assert.AreEqual(2, channel.Calls);
        var rows = await f.RowsAsync();
        Assert.AreEqual(2, rows.Count);
        Assert.IsTrue(rows.All(r => r.Outcome == AlertOutcome.Failed && r.ErrorMessage == "channel error"));
        Assert.AreEqual((episode, fired), await f.AnchorsAsync(), "a failed delivery never moves the anchors");
    }

    [TestMethod]
    public async Task Skipped_IsNeverRetried()
    {
        var channel = new FakeChannel("a", (_, _) => Task.FromResult(NotificationSendResult.Skipped("not configured")));
        await using var f = new Fixture(AlertDeliveryOptions.Default, channel);

        await f.EvaluateAsync(f.AddDownCheck(["a", "unregistered"]));

        Assert.AreEqual(1, channel.Calls);
        var rows = await f.RowsAsync();
        Assert.AreEqual(2, rows.Count);
        Assert.IsTrue(rows.All(r => r.Outcome == AlertOutcome.Skipped));
    }

    [TestMethod]
    public async Task ReminderAndRecovery_FollowTheSamePath()
    {
        // Every trigger: the first attempt fails, the retry is delivered.
        var channel = new FakeChannel("a", (call, _) => call % 2 == 1 ? Fail("x") : Ok());
        await using var f = new Fixture(AlertDeliveryOptions.Default, channel);
        var check = f.AddDownCheck(["a"], c => c.AlertReminderMinutes = 60);

        await f.EvaluateAsync(check);
        await f.AgeLastAlertAsync(TimeSpan.FromMinutes(61));
        await f.EvaluateAsync(check);
        await f.RecoverAsync(check);

        var rows = await f.RowsAsync();
        CollectionAssert.AreEqual(
            new[]
            {
                (AlertTrigger.Failure, AlertOutcome.Failed), (AlertTrigger.Failure, AlertOutcome.Fired),
                (AlertTrigger.Reminder, AlertOutcome.Failed), (AlertTrigger.Reminder, AlertOutcome.Fired),
                (AlertTrigger.Recovery, AlertOutcome.Failed), (AlertTrigger.Recovery, AlertOutcome.Fired),
            },
            rows.Select(r => (r.Trigger, r.Outcome)).ToList());
        Assert.AreEqual(3, channel.DeliveryIds.Distinct().Count(), "one delivery id per alert");
    }

    // ---- concurrency ------------------------------------------------------

    [TestMethod]
    public async Task HangingChannel_IsRetriedOnce_AndDoesNotDelayAHealthyOne()
    {
        var clock = Stopwatch.StartNew();
        TimeSpan? healthyAt = null, gaveUpAt = null;
        var hanging = new FakeChannel("a-hanging", (call, ct) =>
        {
            if (call == 1) ct.Register(() => gaveUpAt = clock.Elapsed);
            return Hang(ct);
        });
        var healthy = new FakeChannel("b-healthy", (_, _) => { healthyAt = clock.Elapsed; return Ok(); });
        // A generous grace: this channel honours its cancellation, so it must never count as late.
        var options = AlertDeliveryTestUtil.Fast with { AttemptTimeout = TimeSpan.FromSeconds(1), CancelGrace = TimeSpan.FromSeconds(10) };
        await using var f = new Fixture(options, hanging, healthy);
        var check = f.AddDownCheck(["a-hanging", "b-healthy"]);

        clock.Restart();
        await f.EvaluateAsync(check);

        Assert.IsTrue(healthyAt < gaveUpAt, $"the healthy channel sent at {healthyAt}, the hanging one gave up at {gaveUpAt}");
        Assert.IsTrue(clock.Elapsed >= options.AttemptTimeout * 1.9, "the hanging one used both attempts");
        var rows = await f.RowsAsync();
        CollectionAssert.AreEqual(
            new[] { ("a-hanging", AlertOutcome.Failed), ("a-hanging", AlertOutcome.Failed), ("b-healthy", AlertOutcome.Fired) },
            rows.Select(r => (r.ChannelTypeId, r.Outcome)).ToList());
        Assert.IsTrue(rows.Take(2).All(r => r.ErrorMessage == "send timed out"));
        Assert.AreEqual(0, f.Dispatcher.LateCount, "a channel that honours its cancellation is never late");
    }

    [TestMethod]
    public async Task AllProfilesAndChannelsOfACheck_FanOut_AtMostEightAtOnce()
    {
        int running = 0, max = 0;
        var gate = new object();
        var channels = Enumerable.Range(0, 4).Select(i => new FakeChannel($"c{i}", async (_, _) =>
        {
            lock (gate) max = Math.Max(max, ++running);
            await Task.Delay(60);
            lock (gate) running--;
            return NotificationSendResult.Sent("x");
        })).ToArray();
        await using var f = new Fixture(AlertDeliveryOptions.Default, channels);
        var check = f.AddDownCheck(["c0", "c1", "c2", "c3"], profiles: 5);

        await f.EvaluateAsync(check);

        Assert.AreEqual(20, (await f.RowsAsync()).Count(r => r.Outcome == AlertOutcome.Fired), "5 profiles × 4 channels");
        Assert.AreEqual(8, max, "across profiles, and never more than 8");
    }

    // ---- an attempt that ignores its cancellation -------------------------

    [TestMethod]
    public async Task CancellationIgnoringAttempt_IsFailed_NotRetried_KeepsItsScope_AndItsLateExceptionIsObserved()
    {
        Exception? unobserved = null;
        EventHandler<UnobservedTaskExceptionEventArgs> onUnobserved = (_, e) => unobserved = e.Exception;
        TaskScheduler.UnobservedTaskException += onUnobserved;
        try
        {
            var release = new TaskCompletionSource();
            var channel = new FakeChannel("a", async (_, _) =>
            {
                await release.Task; // ignores its token
                throw new InvalidOperationException("late");
            });
            await using var f = new Fixture(AlertDeliveryTestUtil.Fast, channel);

            await f.EvaluateAsync(f.AddDownCheck(["a"]));

            Assert.AreEqual(1, channel.Calls, "a retry would overlap the attempt that is still running");
            var row = (await f.RowsAsync()).Single();
            Assert.AreEqual(AlertOutcome.Failed, row.Outcome);
            Assert.AreEqual("send timed out and did not stop", row.ErrorMessage);
            Assert.AreEqual(1, f.Dispatcher.LateCount);
            Assert.AreEqual(0, f.ScopesDisposed, "its scope lives as long as the attempt");

            release.SetResult();
            await UntilAsync(() => f.Dispatcher.LateCount == 0);
            Assert.AreEqual(1, f.ScopesDisposed, "…and is disposed when it ends");
        }
        finally
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            TaskScheduler.UnobservedTaskException -= onUnobserved;
        }
        Assert.IsFalse(unobserved?.ToString().Contains("late") ?? false, "the late exception is observed");
    }

    [TestMethod]
    public async Task RepeatedReminders_WhileALateAttemptIsPending_NeverOverlapIt()
    {
        var release = new TaskCompletionSource<NotificationSendResult>();
        var stuck = new FakeChannel("a-stuck", (call, _) => call == 1 ? release.Task : Ok());
        var healthy = new FakeChannel("b-healthy", (_, _) => Ok());
        await using var f = new Fixture(AlertDeliveryTestUtil.Fast, stuck, healthy);
        var check = f.AddDownCheck(["a-stuck", "b-healthy"], c => c.AlertReminderMinutes = 60);

        await f.EvaluateAsync(check);
        for (int tick = 0; tick < 3; tick++)
        {
            await f.AgeLastAlertAsync(TimeSpan.FromMinutes(61));
            await f.EvaluateAsync(check);
        }

        Assert.AreEqual(1, stuck.Calls, "no second send to this channel while the first one is pending");
        Assert.AreEqual(1, f.Dispatcher.LateCount, "three more ticks added no survivor");
        Assert.AreEqual(4, healthy.Calls, "the second channel keeps delivering: the alert + three reminders");
        var refused = (await f.RowsAsync()).Where(r => r.ChannelTypeId == "a-stuck" && r.Trigger == AlertTrigger.Reminder).ToList();
        Assert.AreEqual(3, refused.Count);
        Assert.IsTrue(refused.All(r => r.Outcome == AlertOutcome.Failed && r.ErrorMessage == "earlier send still running"));

        // It ends → the next reminder goes out again.
        release.SetResult(NotificationSendResult.Sent("late"));
        await UntilAsync(() => f.Dispatcher.LateCount == 0);
        await f.AgeLastAlertAsync(TimeSpan.FromMinutes(61));
        await f.EvaluateAsync(check);
        Assert.AreEqual(2, stuck.Calls);
        Assert.AreEqual(AlertOutcome.Fired, (await f.RowsAsync()).Last(r => r.ChannelTypeId == "a-stuck").Outcome);
    }

    [TestMethod]
    public async Task LateAttempts_AreBoundedGlobally_AcrossChecksAndTicks()
    {
        var release = new TaskCompletionSource();
        var stuck = new FakeChannel("stuck", async (_, _) => { await release.Task; return NotificationSendResult.Sent("late"); });
        var options = AlertDeliveryTestUtil.Fast with { MaxRunning = 3, MaxLatePerChannel = 100 };
        await using var f = new Fixture(options, stuck);

        // Every check has its own profile, i.e. its own channel: only the global bound applies.
        var checks = Enumerable.Range(0, 6).Select(_ => f.AddDownCheck(["stuck"], c => c.AlertReminderMinutes = 60)).ToList();
        await Task.WhenAll(checks.Select(f.EvaluateAsync));
        await f.AgeLastAlertAsync(TimeSpan.FromMinutes(61));
        await Task.WhenAll(checks.Select(f.EvaluateAsync));

        Assert.AreEqual(3, stuck.Calls, "two ticks × six checks never start more than MaxRunning attempts");
        Assert.AreEqual(3, f.Dispatcher.LateCount);
        Assert.IsTrue((await f.RowsAsync()).Any(r => r.ErrorMessage == "no free delivery slot"));

        // The slots come back when the late attempts end.
        release.SetResult();
        await UntilAsync(() => f.Dispatcher.LateCount == 0);
        await f.AgeLastAlertAsync(TimeSpan.FromMinutes(61));
        foreach (var check in checks) await f.EvaluateAsync(check);
        Assert.AreEqual(6, (await f.RowsAsync()).Count(r => r.Outcome == AlertOutcome.Fired));
    }

    [TestMethod]
    public async Task OneDeadChannel_CannotUseUpTheSlotsOfTheHealthyOnes()
    {
        var dead = new FakeChannel("a-dead", (_, _) => new TaskCompletionSource<NotificationSendResult>().Task);
        var healthy = new FakeChannel("b-healthy", (_, _) => Ok());
        var options = AlertDeliveryTestUtil.Fast with { MaxRunning = 3, MaxLatePerChannel = 2 };
        await using var f = new Fixture(options, dead, healthy);

        var first = f.AddDownCheck(["a-dead", "b-healthy"]);
        var checks = new[] { first }.Concat(Enumerable.Range(0, 5).Select(_ => f.AddDownCheckLinkedTo(first))).ToList();
        foreach (var check in checks) await f.EvaluateAsync(check);

        Assert.AreEqual(2, dead.Calls, "after MaxLatePerChannel survivors nothing more is sent to that channel");
        Assert.AreEqual(6, healthy.Calls, "the healthy channel delivered every check's alert");
    }

    // ---- host shutdown ----------------------------------------------------

    [TestMethod]
    public async Task HostShutdown_PropagatesAtOnce_WithoutARetryOrAFailedRow()
    {
        using var host = new CancellationTokenSource();
        var started = new TaskCompletionSource();
        var ignoring = new FakeChannel("a-ignoring", (_, _) => new TaskCompletionSource<NotificationSendResult>().Task);
        var hanging = new FakeChannel("b-hanging", (_, ct) => { started.TrySetResult(); return Hang(ct); });
        var swallowing = new FakeChannel("c-swallowing", async (_, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return NotificationSendResult.Failed("x", "cancelled");
        });
        var healthy = new FakeChannel("d-healthy", (_, _) => Ok());
        await using var f = new Fixture(AlertDeliveryOptions.Default, ignoring, hanging, swallowing, healthy);
        var check = f.AddDownCheck(["a-ignoring", "b-hanging", "c-swallowing", "d-healthy"]);

        var evaluation = f.EvaluateAsync(check, host.Token);
        await started.Task;
        await UntilAsync(() => ignoring.Calls + swallowing.Calls + healthy.Calls == 3);
        await Task.Delay(100);
        var clock = Stopwatch.StartNew();
        await host.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => evaluation);

        Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(5), $"propagated after {clock.Elapsed}, far below the 15 s attempt timeout");
        Assert.AreEqual((1, 1, 1), (ignoring.Calls, hanging.Calls, swallowing.Calls), "shutdown is not a timeout: nothing is retried");
        var row = (await f.RowsAsync()).Single();
        Assert.AreEqual(("d-healthy", AlertOutcome.Fired), (row.ChannelTypeId, row.Outcome), "what was delivered is still logged");
    }

    // ---- production composition ------------------------------------------

    [TestMethod]
    public void ProductionDefaults_AreRegisteredAndPinned()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(15), AlertDeliveryOptions.Default.AttemptTimeout);
        Assert.AreEqual(TimeSpan.FromSeconds(2), AlertDeliveryOptions.Default.CancelGrace);
        Assert.AreEqual(8, AlertDeliveryOptions.Default.MaxConcurrentPerCheck);
        Assert.AreEqual(64, AlertDeliveryOptions.Default.MaxRunning);
        Assert.AreEqual(8, AlertDeliveryOptions.Default.MaxLatePerChannel);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddApplicationServices(new ConfigurationBuilder().Build());
        using var sp = services.BuildServiceProvider();
        Assert.AreSame(AlertDeliveryOptions.Default, sp.GetRequiredService<AlertDeliveryOptions>());
        using var a = sp.CreateScope();
        using var b = sp.CreateScope();
        Assert.AreSame(a.ServiceProvider.GetRequiredService<AlertDeliveryDispatcher>(),
            b.ServiceProvider.GetRequiredService<AlertDeliveryDispatcher>(), "the late-attempt bound is process-wide");
    }

    [TestMethod]
    public async Task RealEmailAndWebPush_RunInSeparateScopes_AndPrune()
    {
        // The real notifiers on a real DbContext each: SMTP against a loopback server, web
        // push against a stub push service with a live, a gone and a failing device. Two
        // profiles, so two web-push fan-outs prune the same subscription at the same time.
        using var smtp = new LoopbackSmtp();
        var contexts = new ConcurrentBag<SuperStatusDb>();
        await using var f = new Fixture(AlertDeliveryOptions.Default, services =>
        {
            services.AddScoped<ISiteSettingsRepository>(sp =>
            {
                var db = sp.GetRequiredService<SuperStatusDb>();
                contexts.Add(db);
                return new SiteSettingsRepository(db);
            });
            services.AddSingleton<IHttpClientFactory>(new PushServiceFactory());
            services.AddScoped<IEmailNotifier, MailKitEmailNotifier>();
            services.AddSingleton(WebPushFanOutOptions.Default);
            services.AddSingleton<WebPushRotation>();
            services.AddScoped<IWebPushNotifier, WebPushNotifier>();
            services.AddScoped<INotificationProvider, EmailNotificationProvider>();
            services.AddScoped<INotificationProvider, WebPushNotificationProvider>();
            services.AddScoped<INotificationProviderRegistry, NotificationProviderRegistry>();
        });
        var keys = WebPush.VapidHelper.GenerateVapidKeys();
        f.Db.SiteSettingsSet.Add(new SiteSettings
        {
            Id = SiteSettings.SingletonId, UpdatedUtc = DateTime.UtcNow,
            SmtpHost = "127.0.0.1", SmtpPort = smtp.Port, SmtpUseStartTls = false,
            SmtpFromAddress = "status@example.com", AlertDefaultRecipients = "ops@example.com",
            VapidPublicKey = keys.PublicKey, VapidPrivateKey = keys.PrivateKey,
        });
        foreach (var path in new[] { "ok", "gone", "boom" })
            f.Db.PushSubscriptionSet.Add(NewSubscription($"https://push.test/{path}"));
        f.Db.SaveChanges();
        var check = f.AddDownCheck([NotificationChannelTypes.Email, NotificationChannelTypes.WebPush], profiles: 2);

        await f.EvaluateAsync(check);

        var rows = await f.RowsAsync();
        Assert.AreEqual(4, rows.Count(r => r.Outcome == AlertOutcome.Fired),
            string.Join("; ", rows.Select(r => $"{r.ChannelTypeId}={r.Outcome} {r.Reason}{r.ErrorMessage}")));
        Assert.AreEqual(2, smtp.Delivered);
        Assert.AreEqual(4, contexts.Distinct().Count(), "every attempt had its own DbContext");
        Assert.IsFalse(contexts.Contains(f.Db), "…and none of them the evaluator's");
        foreach (var db in contexts)
            Assert.ThrowsExactly<ObjectDisposedException>(() => db.ChangeTracker.Entries().Any(), "disposed with its attempt");
        var left = await f.Db.PushSubscriptionSet.AsNoTracking().Select(s => s.Endpoint).OrderBy(e => e).ToListAsync();
        CollectionAssert.AreEqual(new[] { "https://push.test/boom", "https://push.test/ok" }, left, "only the gone device is pruned");
    }

    // ---- web push: fair fan-out across attempts and deliveries -------------

    // Shortened production times with the production ratio (5 s device : 15 s attempt), so one
    // attempt fits three waves of hanging devices.
    private static AlertDeliveryOptions PushAttempt(int shorter = 10) => AlertDeliveryOptions.Default with
    {
        AttemptTimeout = AlertDeliveryOptions.Default.AttemptTimeout / shorter,
        CancelGrace = TimeSpan.FromSeconds(5),
    };
    private static WebPushFanOutOptions PushFanOut(int concurrency, int shorter = 10) =>
        new(WebPushFanOutOptions.Default.SendTimeout / shorter, concurrency);

    [TestMethod]
    public void WebPush_GuaranteedDevicesPerDelivery_IsPinned()
    {
        var fanOut = WebPushFanOutOptions.Default;
        Assert.AreEqual((TimeSpan.FromSeconds(5), 16), (fanOut.SendTimeout, fanOut.MaxConcurrentSends));
        // A wave starts when the previous one has timed out, strictly inside the attempt.
        int waves = (int)Math.Ceiling(AlertDeliveryOptions.Default.AttemptTimeout / fanOut.SendTimeout);
        Assert.AreEqual(96, 2 * waves * fanOut.MaxConcurrentSends, "the documented guarantee: 48 per attempt, 96 per delivery");
    }

    [TestMethod]
    public async Task WebPush_HangingPrefixOfMoreThanTwoBatchesPerAttempt_TheRetryReachesTheHealthyTail()
    {
        // Production concurrency: 95 hanging devices (almost six batches of 16), the healthy
        // one is the 96th and last guaranteed to be started.
        using var push = new PushService();
        await using var f = PushFixture(push, PushFanOut(WebPushFanOutOptions.Default.MaxConcurrentSends, shorter: 5), PushAttempt(shorter: 5));
        f.AddDevices([.. Names("hang", 95), "ok-tail"]);
        var check = f.AddDownCheck([NotificationChannelTypes.WebPush]);

        await f.EvaluateAsync(check);

        Assert.AreEqual(96, push.Hits.Distinct().Count(), "every device's first send was started");
        Assert.AreEqual(96, push.Hits.Count, "…and none was sent to a second time");
        Assert.AreEqual(1, push.Hits.Count(h => h == "ok-tail"));
        var rows = await f.RowsAsync();
        CollectionAssert.AreEqual(new[] { AlertOutcome.Failed, AlertOutcome.Fired }, rows.Select(r => r.Outcome).ToList(),
            string.Join("; ", rows.Select(r => $"{r.Outcome} {r.Target} {r.ErrorMessage}")));
        Assert.AreEqual("1 device(s)", rows[1].Target);
    }

    [TestMethod]
    public async Task WebPush_AllHanging_StartsDistinctDevices_AndTheNextDeliveriesRotate()
    {
        // 4 at once × 3 waves × 2 attempts = 24 of 30 devices per delivery.
        using var push = new PushService();
        await using var f = PushFixture(push, PushFanOut(4));
        var names = Names("hang", 30);
        f.AddDevices(names);
        var check = f.AddDownCheck([NotificationChannelTypes.WebPush], c => c.AlertReminderMinutes = 60);

        await f.EvaluateAsync(check);
        var first = push.TakeHits();
        Assert.AreEqual(24, first.Count);
        CollectionAssert.AreEquivalent(names.Take(24).ToList(), first, "24 distinct devices, none twice");
        Assert.IsTrue((await f.RowsAsync()).All(r => r.Outcome == AlertOutcome.Failed && r.ErrorMessage == "send timed out"));

        // The reminder begins with the six that were not reached, then the least recently tried.
        await f.AgeLastAlertAsync(TimeSpan.FromMinutes(61));
        await f.EvaluateAsync(check);
        var second = push.TakeHits();
        Assert.AreEqual(24, second.Distinct().Count());
        CollectionAssert.AreEquivalent(names.Skip(24).Concat(names.Take(18)).ToList(), second);
        CollectionAssert.AreEquivalent(names.Skip(24).Take(4).ToList(), second.Take(4).ToList(), "the first wave is the unreached ones");

        // The recovery continues from there, too.
        await f.RecoverAsync(check);
        CollectionAssert.IsSubsetOf(push.TakeHits().Take(4).ToList(), names.Skip(18).Take(6).ToList());
    }

    [TestMethod]
    public async Task WebPush_PartialFirstAttempt_IsContinued_AndADeliveredDeviceIsNeverSentTwice()
    {
        // Two healthy devices in front, then more hanging ones than one attempt can start, and
        // a healthy tail: the first attempt delivers to two, the retry only continues.
        using var push = new PushService();
        await using var f = PushFixture(push, PushFanOut(4));
        f.AddDevices(["ok-1", "ok-2", .. Names("hang", 16), "ok-tail", "gone"]);
        var check = f.AddDownCheck([NotificationChannelTypes.WebPush]);

        await f.EvaluateAsync(check);

        foreach (var ok in new[] { "ok-1", "ok-2", "ok-tail" })
            Assert.AreEqual(1, push.Hits.Count(h => h == ok), $"{ok} got the alert exactly once");
        Assert.AreEqual(20, push.Hits.Distinct().Count(), "every device was started");
        Assert.AreEqual(20, push.Hits.Count, "…once: with the alert delivered, the hanging ones aren't sent it again");
        var rows = await f.RowsAsync();
        CollectionAssert.AreEqual(new[] { AlertOutcome.Fired, AlertOutcome.Fired }, rows.Select(r => r.Outcome).ToList());
        StringAssert.Matches(rows[0].Target!, new System.Text.RegularExpressions.Regex(@"^2 device\(s\), \d+ not reached$"));
        StringAssert.StartsWith(rows[1].Target!, "3 device(s)", "the result counts the devices of both attempts");
    }

    [TestMethod]
    public async Task WebPush_NothingMoreReachedByTheRetry_IsStillSent()
    {
        // The only healthy device was reached by the first attempt; the retry only finds
        // hanging ones. At least one device has the alert → Sent.
        using var push = new PushService();
        await using var f = PushFixture(push, PushFanOut(2));
        f.AddDevices(["ok", .. Names("hang", 10)]);

        await f.EvaluateAsync(f.AddDownCheck([NotificationChannelTypes.WebPush]));

        Assert.AreEqual(1, push.Hits.Count(h => h == "ok"));
        var rows = await f.RowsAsync();
        Assert.AreEqual(2, rows.Count);
        Assert.IsTrue(rows.All(r => r.Outcome == AlertOutcome.Fired && r.Target!.StartsWith("1 device(s)")));
    }

    [TestMethod]
    public async Task WebPush_EveryDeviceReached_PartlyFailing_IsSent_WithoutARetry()
    {
        using var push = new PushService();
        await using var f = PushFixture(push, PushFanOut(4));
        f.AddDevices(["ok", "boom", "hang"]);

        await f.EvaluateAsync(f.AddDownCheck([NotificationChannelTypes.WebPush]));

        Assert.AreEqual(3, push.Hits.Count);
        Assert.AreEqual("1 device(s)", (await f.RowsAsync()).Single().Target);
    }

    [TestMethod]
    public async Task WebPush_CancellationIgnoringClient_KeepsTheProgress()
    {
        // The first wave ignores its cancellation: the attempt is late, so it isn't retried.
        // The devices it started stay recorded (and the ones it hadn't aren't started by the
        // late attempt), so the next delivery begins with the ones that were not reached.
        using var push = new PushService();
        await using var f = PushFixture(push, PushFanOut(4),
            PushAttempt() with { AttemptTimeout = TimeSpan.FromMilliseconds(500), CancelGrace = TimeSpan.FromMilliseconds(500) });
        f.AddDevices([.. Names("deaf", 4), "hang", "ok-tail"]);
        var first = f.AddDownCheck([NotificationChannelTypes.WebPush]);

        await f.EvaluateAsync(first);
        Assert.AreEqual("send timed out and did not stop", (await f.RowsAsync()).Single().ErrorMessage);
        Assert.AreEqual(1, f.Dispatcher.LateCount);
        CollectionAssert.AreEquivalent(Names("deaf", 4), push.TakeHits());

        // While it is pending, another check's alert starts with the unreached devices.
        await f.EvaluateAsync(f.AddDownCheckLinkedTo(first));
        var second = push.TakeHits();
        // (The four deaf ones first would have used up all four slots again.)
        Assert.AreEqual(1, second.Count(h => h == "ok-tail"));
        Assert.AreEqual(1, second.Count(h => h == "hang"));

        push.Release();
        await UntilAsync(() => f.Dispatcher.LateCount == 0);
        Assert.AreEqual(0, push.Hits.Count, "a late attempt starts no further device");

        // Nothing is left behind: the recovery reaches the healthy device, once.
        await f.RecoverAsync(first);
        Assert.AreEqual(1, push.Hits.Count(h => h == "ok-tail"));
        Assert.AreEqual(AlertOutcome.Fired, (await f.RowsAsync()).Last().Outcome);
    }

    [TestMethod]
    public async Task WebPush_AllReachedAndFailed_TheRetrySendsAgain_AfterEveryFirstSend()
    {
        // 4 at once × 3 waves = 12 per attempt: the retry first starts the 13th and 14th
        // device, and only then sends to failed ones again.
        using var push = new PushService();
        await using var f = PushFixture(push, PushFanOut(4));
        var names = Names("hang", 14);
        f.AddDevices(names);

        await f.EvaluateAsync(f.AddDownCheck([NotificationChannelTypes.WebPush]));

        CollectionAssert.AreEquivalent(names, push.Hits.Take(14).ToList(), "every first send comes before any second one");
        Assert.AreEqual(14 + 8, push.Hits.Count, "then two more waves for the least recently started");
        CollectionAssert.AreEquivalent(names.Take(8).ToList(), push.Hits.Skip(14).ToList());
    }

    private static string[] Names(string kind, int count) => Enumerable.Range(1, count).Select(i => $"{kind}-{i:00}").ToArray();

    /// <summary>The real web-push notifier and repositories behind the real dispatcher.</summary>
    private static Fixture PushFixture(PushService push, WebPushFanOutOptions fanOut, AlertDeliveryOptions? attempt = null)
    {
        var f = new Fixture(attempt ?? PushAttempt(), services =>
        {
            services.AddSingleton<IHttpClientFactory>(push);
            services.AddSingleton(fanOut);
            services.AddSingleton<WebPushRotation>();
            services.AddScoped<IWebPushNotifier, WebPushNotifier>();
            services.AddScoped<INotificationProvider, WebPushNotificationProvider>();
            services.AddScoped<INotificationProviderRegistry, NotificationProviderRegistry>();
        });
        var keys = WebPush.VapidHelper.GenerateVapidKeys();
        f.Db.SiteSettingsSet.Add(new SiteSettings
        {
            Id = SiteSettings.SingletonId, UpdatedUtc = DateTime.UtcNow, VapidPublicKey = keys.PublicKey, VapidPrivateKey = keys.PrivateKey,
        });
        f.Db.SaveChanges();
        return f;
    }

    /// <summary>A stub push service: the endpoint's name decides how a device behaves.</summary>
    private sealed class PushService : HttpMessageHandler, IHttpClientFactory
    {
        private readonly TaskCompletionSource _release = new();
        public ConcurrentQueue<string> Hits { get; private set; } = new();
        public void Release() => _release.TrySetResult();
        public List<string> TakeHits()
        {
            var taken = Hits.ToList();
            Hits = new();
            return taken;
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var name = request.RequestUri!.AbsolutePath.TrimStart('/');
            Hits.Enqueue(name);
            if (name.StartsWith("hang")) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (name.StartsWith("deaf")) await _release.Task;
            return new HttpResponseMessage(name.StartsWith("gone") ? HttpStatusCode.Gone
                : name.StartsWith("boom") ? HttpStatusCode.InternalServerError : HttpStatusCode.Created);
        }
    }

    // ---- fixture ----------------------------------------------------------

    private static Task<NotificationSendResult> Ok() => Task.FromResult(NotificationSendResult.Sent("target"));
    private static Task<NotificationSendResult> Fail(string error) => Task.FromResult(NotificationSendResult.Failed("target", error));
    private static async Task<NotificationSendResult> Hang(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return NotificationSendResult.Sent("never");
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(10), "condition not reached in time");
            await Task.Delay(10);
        }
    }

    private sealed class FakeChannel(string typeId, Func<int, CancellationToken, Task<NotificationSendResult>> send) : INotificationProvider
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public ConcurrentQueue<string?> DeliveryIds { get; } = new();
        public NotificationDescriptor Descriptor { get; } = new(typeId, typeId, "x", supportsTest: false);
        public Task<NotificationSendResult> SendAsync(NotificationContext context, CancellationToken cancellationToken = default)
        {
            DeliveryIds.Enqueue(context.DeliveryId);
            return send(Interlocked.Increment(ref _calls), cancellationToken);
        }
    }

    private sealed class ScopeProbe(Action onDispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { onDispose(); return ValueTask.CompletedTask; }
    }

    /// <summary>The real evaluator + dispatcher over a shared in-memory SQLite database with
    /// one connection per scope (like Npgsql in production).</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _keepAlive;
        private readonly ServiceProvider _sp;
        private readonly AsyncServiceScope _scope;
        private int _scopesDisposed;

        public Fixture(AlertDeliveryOptions options, params FakeChannel[] channels)
            : this(options, services => services.AddSingleton<INotificationProviderRegistry>(new NotificationProviderRegistry(channels)))
        { }

        public Fixture(AlertDeliveryOptions options, Action<IServiceCollection> configure)
        {
            var connString = $"DataSource=delivery-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            _keepAlive = new SqliteConnection(connString);
            _keepAlive.Open();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<SuperStatusDb>(o => o.UseSqlite(connString));
            services.AddRepositories();
            services.AddSingleton(options);
            services.AddSingleton<AlertDeliveryDispatcher>();
            services.AddScoped<IAlertEvaluator, AlertEvaluator>();
            configure(services);
            // Counts the scopes the dispatcher opens: resolving the registry arms the probe.
            services.AddScoped(_ => new ScopeProbe(() => Interlocked.Increment(ref _scopesDisposed)));
            var registry = services.Last(d => d.ServiceType == typeof(INotificationProviderRegistry));
            services.Remove(registry);
            services.AddScoped<INotificationProviderRegistry>(sp =>
            {
                sp.GetRequiredService<ScopeProbe>();
                return (INotificationProviderRegistry)(registry.ImplementationInstance
                    ?? ActivatorUtilities.CreateInstance(sp, registry.ImplementationType!));
            });
            _sp = services.BuildServiceProvider();
            _scope = _sp.CreateAsyncScope();
            Db = _scope.ServiceProvider.GetRequiredService<SuperStatusDb>();
            Db.Database.EnsureCreated();
        }

        public SuperStatusDb Db { get; }
        public AlertDeliveryDispatcher Dispatcher => _sp.GetRequiredService<AlertDeliveryDispatcher>();
        public int ScopesDisposed => Volatile.Read(ref _scopesDisposed);

        public StatusCheck AddDownCheck(string[] channels, Action<StatusCheck>? configure = null, int profiles = 1)
        {
            var check = NewCheck();
            configure?.Invoke(check);
            Db.StatusCheckSet.Add(check);
            for (int i = 0; i < profiles; i++)
            {
                var profile = new AlertProfile { Name = $"p{Guid.NewGuid():N}", CreatedUtc = DateTime.UtcNow };
                foreach (var channel in channels)
                    profile.Channels.Add(new AlertProfileChannel { ProviderType = channel, IsEnabled = true });
                Db.StatusCheckAlertProfileSet.Add(new StatusCheckAlertProfile { StatusCheck = check, AlertProfile = profile });
            }
            Db.SaveChanges();
            return check;
        }

        public void AddDevices(string[] names)
        {
            foreach (var name in names)
            {
                Db.PushSubscriptionSet.Add(NewSubscription($"https://push.test/{name}"));
                Db.SaveChanges(); // one by one: the ids follow the given order
            }
        }

        public StatusCheck AddDownCheckLinkedTo(StatusCheck other)
        {
            var check = NewCheck();
            Db.StatusCheckSet.Add(check);
            var profileId = Db.StatusCheckAlertProfileSet.First(l => l.StatusCheckId == other.Id).AlertProfileId;
            Db.StatusCheckAlertProfileSet.Add(new StatusCheckAlertProfile { StatusCheck = check, AlertProfileId = profileId });
            Db.SaveChanges();
            return check;
        }

        private static StatusCheck NewCheck() => new()
        {
            Title = "svc", StatusCheckUrl = "https://svc.test", ServiceLogoUrl = string.Empty,
            AlertOnFailureThreshold = 2, AlertOnRecovery = true,
            ConsecutiveFailures = 2, DownSinceUtc = DateTime.UtcNow.AddHours(-3),
        };

        /// <summary>One tick's evaluation in its own scope, like a scheduler worker.</summary>
        public async Task EvaluateAsync(StatusCheck check) => await EvaluateAsync(check, CancellationToken.None);

        public async Task EvaluateAsync(StatusCheck check, CancellationToken ct)
        {
            await using var scope = _sp.CreateAsyncScope();
            var tracked = await scope.ServiceProvider.GetRequiredService<SuperStatusDb>().StatusCheckSet.SingleAsync(c => c.Id == check.Id, ct);
            await scope.ServiceProvider.GetRequiredService<IAlertEvaluator>()
                .EvaluateAsync(tracked, tracked.ConsecutiveFailures > 0 ? FailType.StatusCode : FailType.NoFail, ct);
        }

        public async Task RecoverAsync(StatusCheck check)
        {
            await Db.StatusCheckSet.Where(c => c.Id == check.Id).ExecuteUpdateAsync(s => s
                .SetProperty(c => c.ConsecutiveFailures, 0).SetProperty(c => c.DownSinceUtc, (DateTime?)null));
            await EvaluateAsync(check);
        }

        public Task AgeLastAlertAsync(TimeSpan age)
        {
            var at = DateTime.UtcNow - age;
            return Db.StatusCheckAlertProfileSet.ExecuteUpdateAsync(s => s.SetProperty(l => l.AlertLastFiredUtc, at));
        }

        public Task<List<AlertDeliveryLog>> RowsAsync() => Db.AlertDeliveryLogSet.AsNoTracking().OrderBy(r => r.Id).ToListAsync();

        public async Task<(DateTime?, DateTime?)> AnchorsAsync()
        {
            var link = await Db.StatusCheckAlertProfileSet.AsNoTracking().SingleAsync();
            return (link.AlertedOutageDownSinceUtc, link.AlertLastFiredUtc);
        }

        public async ValueTask DisposeAsync()
        {
            await _scope.DisposeAsync();
            await _sp.DisposeAsync();
            _keepAlive.Dispose();
        }
    }

    private static PushSubscription NewSubscription(string endpoint)
    {
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var q = ecdh.ExportParameters(false).Q;
        return new PushSubscription
        {
            Endpoint = endpoint, P256dh = B64([0x04, .. q.X!, .. q.Y!]), Auth = B64(RandomNumberGenerator.GetBytes(16)),
            CreatedUtc = DateTime.UtcNow,
        };
    }

    private sealed class PushServiceFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler());
        private sealed class Handler : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                await Task.Delay(30, cancellationToken);
                return new HttpResponseMessage(request.RequestUri!.AbsolutePath switch
                {
                    "/gone" => HttpStatusCode.Gone,
                    "/boom" => HttpStatusCode.InternalServerError,
                    _ => HttpStatusCode.Created,
                });
            }
        }
    }

    /// <summary>Just enough SMTP for MailKit to deliver a message over loopback.</summary>
    private sealed class LoopbackSmtp : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private int _delivered;
        public LoopbackSmtp()
        {
            _listener.Start();
            _ = AcceptAsync();
        }
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Delivered => Volatile.Read(ref _delivered);
        public void Dispose() => _listener.Stop();

        private async Task AcceptAsync()
        {
            try { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync()); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            using var reader = new StreamReader(client.GetStream());
            await using var writer = new StreamWriter(client.GetStream()) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 loopback");
            bool data = false;
            while (await reader.ReadLineAsync() is { } line)
            {
                if (data)
                {
                    if (line != ".") continue;
                    data = false;
                    Interlocked.Increment(ref _delivered);
                    await writer.WriteLineAsync("250 ok");
                }
                else if (line.StartsWith("DATA")) { data = true; await writer.WriteLineAsync("354 go"); }
                else if (line.StartsWith("QUIT")) { await writer.WriteLineAsync("221 bye"); return; }
                else await writer.WriteLineAsync("250 ok");
            }
        }
    }
}
