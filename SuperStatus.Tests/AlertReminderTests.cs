using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SuperStatus.Data.Constants;
using SuperStatus.Data.DatabaseContext;
using SuperStatus.Data.Entities;
using SuperStatus.Data.Repositories;
using SuperStatus.Services.Alerts;
using SuperStatus.Services.Notifications;

namespace SuperStatus.Tests;

/// <summary>
/// Issue #454: opt-in reminder alerts while a check stays down. Pure rule table,
/// message wording, and the evaluator end to end (reminder keeps the episode,
/// advances the anchor, recovery still fires exactly once).
/// </summary>
[TestClass]
public class AlertReminderTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private static StatusCheck Check(int reminderMin, int throttleMin = 0, bool onRecovery = true,
        DateTime? downSince = null, DateTime? alertedEpisode = null, DateTime? lastFired = null)
        => new()
        {
            Title = "svc",
            StatusCheckUrl = "https://svc.test",
            ServiceLogoUrl = string.Empty,
            AlertOnFailureThreshold = 2,
            AlertOnRecovery = onRecovery,
            AlertThrottleMinutes = throttleMin,
            AlertReminderMinutes = reminderMin,
            ConsecutiveFailures = 9,
            DownSinceUtc = downSince,
            AlertedOutageDownSinceUtc = alertedEpisode,
            AlertLastFiredUtc = lastFired,
        };

    // ---- rule table -----------------------------------------------------------

    [TestMethod]
    public void Reminder_firesAfterInterval_keepsEpisode_advancesAnchor()
    {
        var down = Now.AddMinutes(-90);
        var d = AlertRules.Decide(Check(60, downSince: down, alertedEpisode: down, lastFired: Now.AddMinutes(-60)), isFailure: true, Now);
        Assert.AreEqual(AlertAction.Fire, d.Action);
        Assert.AreEqual(AlertTrigger.Reminder, d.Trigger);
        Assert.AreEqual(down, d.AlertedOutageDownSinceUtc, "episode marker unchanged");
        Assert.AreEqual(Now, d.AlertLastFiredUtc, "anchor advances so the next reminder is spaced");
        Assert.IsTrue(d.WriteAlertLastFired);
    }

    [TestMethod]
    public void Reminder_notBeforeInterval()
    {
        var down = Now.AddMinutes(-90);
        var d = AlertRules.Decide(Check(60, downSince: down, alertedEpisode: down, lastFired: Now.AddMinutes(-59)), isFailure: true, Now);
        Assert.AreEqual(AlertAction.None, d.Action);
    }

    [TestMethod]
    public void Reminder_zero_isOff_existingBehaviourUnchanged()
    {
        var down = Now.AddDays(-2);
        var d = AlertRules.Decide(Check(0, downSince: down, alertedEpisode: down, lastFired: down.AddMinutes(1)), isFailure: true, Now);
        Assert.AreEqual(AlertAction.None, d.Action, "default 0 keeps one-alert-per-episode");
    }

    [TestMethod]
    public void Reminder_throttleIsTheFloor()
    {
        var down = Now.AddHours(-3);
        var early = AlertRules.Decide(Check(10, throttleMin: 30, downSince: down, alertedEpisode: down, lastFired: Now.AddMinutes(-20)), isFailure: true, Now);
        Assert.AreEqual(AlertAction.None, early.Action, "reminder 10 < throttle 30 → wait for the throttle");
        var due = AlertRules.Decide(Check(10, throttleMin: 30, downSince: down, alertedEpisode: down, lastFired: Now.AddMinutes(-30)), isFailure: true, Now);
        Assert.AreEqual(AlertTrigger.Reminder, due.Trigger);
    }

    [TestMethod]
    public void Reminder_notForThrottleSuppressedEpisode()
    {
        // The episode was consumed by the throttle (marker set) but never fired:
        // the last-fired anchor predates this episode's DownSinceUtc.
        var down = Now.AddHours(-5);
        var d = AlertRules.Decide(Check(15, downSince: down, alertedEpisode: down, lastFired: down.AddMinutes(-10)), isFailure: true, Now);
        Assert.AreEqual(AlertAction.None, d.Action);
    }

    [TestMethod]
    public void Recovery_afterReminders_firesOnce_andClearsEpisode()
    {
        var down = Now.AddHours(-4);
        // last reminder fired 5 minutes ago, within the episode
        var d = AlertRules.Decide(Check(60, downSince: null, alertedEpisode: down, lastFired: Now.AddMinutes(-5)), isFailure: false, Now);
        Assert.AreEqual(AlertAction.Fire, d.Action);
        Assert.AreEqual(AlertTrigger.Recovery, d.Trigger);
        Assert.IsNull(d.AlertedOutageDownSinceUtc);
        Assert.IsTrue(d.WriteAlertedOutage);
    }

    [TestMethod]
    public void Reminder_firesAtExactIntervalBoundary()
    {
        var down = Now.AddHours(-2);
        var d = AlertRules.Decide(Check(60, downSince: down, alertedEpisode: down, lastFired: Now.AddMinutes(-60)), isFailure: true, Now);
        Assert.AreEqual(AlertTrigger.Reminder, d.Trigger, "elapsed == interval is due (>=)");
    }

    [TestMethod]
    public void Reminder_noCatchUpBurst_afterLongSilence()
    {
        // 5 h since the last fire with a 60-min interval → ONE reminder now, and the
        // anchor moves to now, so the next tick is not due again.
        var down = Now.AddHours(-6);
        var first = AlertRules.Decide(Check(60, downSince: down, alertedEpisode: down, lastFired: Now.AddHours(-5)), isFailure: true, Now);
        Assert.AreEqual(AlertTrigger.Reminder, first.Trigger);
        var next = AlertRules.Decide(Check(60, downSince: down, alertedEpisode: down, lastFired: first.AlertLastFiredUtc), isFailure: true, Now.AddMinutes(1));
        Assert.AreEqual(AlertAction.None, next.Action, "no backlog of missed reminders is replayed");
    }

    [TestMethod]
    public void Reminder_switchedOffMidOutage_stops()
    {
        var down = Now.AddHours(-3);
        var d = AlertRules.Decide(Check(0, downSince: down, alertedEpisode: down, lastFired: Now.AddHours(-2)), isFailure: true, Now);
        Assert.AreEqual(AlertAction.None, d.Action);
    }

    [TestMethod]
    public void Reminder_priorFireFromAnEarlierOutage_doesNotCount()
    {
        // A fresh outage whose marker was consumed by the throttle: the last fire
        // belongs to the PREVIOUS outage → this episode never alerted → no reminder.
        var down = Now.AddMinutes(-90);
        var d = AlertRules.Decide(Check(30, downSince: down, alertedEpisode: down, lastFired: down.AddHours(-1)), isFailure: true, Now);
        Assert.AreEqual(AlertAction.None, d.Action);
    }

    [TestMethod]
    public void Limits_clampToSupportedRange()
    {
        Assert.AreEqual(0, AlertReminderLimits.Clamp(-1));
        Assert.AreEqual(60, AlertReminderLimits.Clamp(60));
        Assert.AreEqual(10080, AlertReminderLimits.Clamp(int.MaxValue));
        Assert.AreEqual(10080, AlertReminderLimits.MaxMinutes, "7 days");
    }

    // ---- wording --------------------------------------------------------------

    [TestMethod]
    public void DownFor_formats()
    {
        Assert.IsNull(AlertText.DownFor(null, Now));
        Assert.AreEqual("1m", AlertText.DownFor(Now.AddSeconds(-5), Now));
        Assert.AreEqual("45m", AlertText.DownFor(Now.AddMinutes(-45), Now));
        Assert.AreEqual("2h 5m", AlertText.DownFor(Now.AddMinutes(-125), Now));
        Assert.AreEqual("3d 4h", AlertText.DownFor(Now.AddHours(-76), Now));
        Assert.AreEqual("1m", AlertText.DownFor(Now.AddMinutes(5), Now), "clock skew never yields a negative duration");
    }

    // ---- evaluator end to end -------------------------------------------------

    private sealed class CountingEmail : IEmailNotifier
    {
        public List<AlertTrigger> Triggers { get; } = new();
        public EmailSendResult Result { get; set; } = EmailSendResult.Sent("ops@example.com");
        public bool IsConfigured(SiteSettings settings) => true;
        public Task<EmailSendResult> SendAlertAsync(StatusCheck check, AlertTrigger trigger, string? recipientsOverride = null, CancellationToken cancellationToken = default, AlertSeverity? severity = null)
        {
            lock (Triggers) Triggers.Add(trigger); // #456: channels are sent to concurrently
            return Task.FromResult(Result);
        }
        public Task<EmailSendResult> SendTestAsync(string? toOverride, CancellationToken cancellationToken = default)
            => Task.FromResult(EmailSendResult.Sent("ops@example.com"));
    }

    [TestMethod]
    public async Task Evaluator_reminder_thenRecovery_onceEach()
    {
        using var conn = new SqliteConnection("Filename=:memory:");
        conn.Open();
        using var db = new SuperStatusDb(new DbContextOptionsBuilder<SuperStatusDb>().UseSqlite(conn).Options);
        db.Database.EnsureCreated();
        var email = new CountingEmail();
        var eval = new AlertEvaluator(new StatusCheckLinkRepository(db), new AlertDeliveryLogRepository(db),
            AlertDeliveryTestUtil.Dispatcher(new NotificationProviderRegistry(new INotificationProvider[] { new EmailNotificationProvider(email) })),
            NullLogger<AlertEvaluator>.Instance);

        var check = new StatusCheck
        {
            Title = "svc", StatusCheckUrl = "https://svc.test", ServiceLogoUrl = string.Empty,
            AlertOnFailureThreshold = 2, AlertOnRecovery = true, AlertReminderMinutes = 60,
        };
        db.StatusCheckSet.Add(check);
        db.SaveChanges();
        LinkedTargetTestUtil.LinkProfile(db, check, emailEnabled: true, usesSiteDefaultRecipients: true, webPushEnabled: false);
        var link = db.StatusCheckAlertProfileSet.Single(l => l.StatusCheckId == check.Id);

        // 1. first alert
        // the outage began 90 min ago, so a first alert ~61 min ago lies inside the episode
        check.ConsecutiveFailures = 2; check.DownSinceUtc = DateTime.UtcNow.AddMinutes(-90);
        await db.SaveChangesAsync();
        await eval.EvaluateAsync(check, FailType.StatusCode);
        var episode = link.AlertedOutageDownSinceUtc;
        Assert.IsNotNull(episode);

        // 2. still down, interval not elapsed → nothing
        check.ConsecutiveFailures = 3; await db.SaveChangesAsync();
        await eval.EvaluateAsync(check, FailType.StatusCode);
        CollectionAssert.AreEqual(new[] { AlertTrigger.Failure }, email.Triggers);

        // 3. pretend the last alert was 61 min ago → reminder
        link.AlertLastFiredUtc = DateTime.UtcNow.AddMinutes(-61); await db.SaveChangesAsync();
        await eval.EvaluateAsync(check, FailType.StatusCode);
        CollectionAssert.AreEqual(new[] { AlertTrigger.Failure, AlertTrigger.Reminder }, email.Triggers);
        Assert.AreEqual(episode, link.AlertedOutageDownSinceUtc, "reminder keeps the episode marker");
        Assert.IsTrue(link.AlertLastFiredUtc > DateTime.UtcNow.AddMinutes(-1), "reminder advances the anchor");
        Assert.AreEqual(1, await db.AlertDeliveryLogSet.CountAsync(x => x.Trigger == AlertTrigger.Reminder));

        // 4. next tick right after → no second reminder
        await eval.EvaluateAsync(check, FailType.StatusCode);
        Assert.AreEqual(2, email.Triggers.Count);

        // 5. recovery fires exactly once
        check.ConsecutiveFailures = 0; check.DownSinceUtc = null; await db.SaveChangesAsync();
        await eval.EvaluateAsync(check, FailType.NoFail);
        await eval.EvaluateAsync(check, FailType.NoFail);
        CollectionAssert.AreEqual(new[] { AlertTrigger.Failure, AlertTrigger.Reminder, AlertTrigger.Recovery }, email.Triggers);
        Assert.IsNull(link.AlertedOutageDownSinceUtc);
    }

    private static AlertEvaluator Eval(SuperStatusDb db, IEmailNotifier email)
        => new(new StatusCheckLinkRepository(db), new AlertDeliveryLogRepository(db),
               AlertDeliveryTestUtil.Dispatcher(new NotificationProviderRegistry(new INotificationProvider[] { new EmailNotificationProvider(email) })),
               NullLogger<AlertEvaluator>.Instance);

    private static StatusCheck NewDownCheck(SuperStatusDb db, int reminderMin, string title = "svc", int profiles = 1)
    {
        var check = new StatusCheck
        {
            Title = title, StatusCheckUrl = "https://svc.test", ServiceLogoUrl = string.Empty,
            AlertOnFailureThreshold = 2, AlertOnRecovery = true, AlertReminderMinutes = reminderMin,
            ConsecutiveFailures = 2, DownSinceUtc = DateTime.UtcNow.AddHours(-3),
        };
        db.StatusCheckSet.Add(check);
        db.SaveChanges();
        for (var i = 0; i < profiles; i++)
            LinkedTargetTestUtil.LinkProfile(db, check, emailEnabled: true, usesSiteDefaultRecipients: true, webPushEnabled: false);
        return check;
    }

    [TestMethod]
    [DataRow("failed")]
    [DataRow("skipped")]
    public async Task Evaluator_unsuccessfulInitialDelivery_stillCountsAsAlerted_reminderFollows(string kind)
    {
        // Semantics (#454): "alerted" is decision/attempt-based — the anchors are
        // persisted before delivery, so a Failed or Skipped first send still starts
        // the reminder clock (no confirmed-receipt bookkeeping).
        using var conn = new SqliteConnection("Filename=:memory:"); conn.Open();
        using var db = new SuperStatusDb(new DbContextOptionsBuilder<SuperStatusDb>().UseSqlite(conn).Options);
        db.Database.EnsureCreated();
        var email = new CountingEmail
        {
            Result = kind == "failed" ? EmailSendResult.Failed("ops@example.com", "smtp refused") : EmailSendResult.Skipped("smtp not configured"),
        };
        var eval = Eval(db, email);
        var check = NewDownCheck(db, 60);

        await eval.EvaluateAsync(check, FailType.StatusCode);
        var first = await db.AlertDeliveryLogSet.ToListAsync();
        Assert.AreEqual(kind == "failed" ? 2 : 1, first.Count, "#456: a Failed send is retried once, a Skipped one never");
        Assert.IsTrue(first.All(r => r.Outcome == (kind == "failed" ? AlertOutcome.Failed : AlertOutcome.Skipped)));
        email.Triggers.Clear();
        var link = db.StatusCheckAlertProfileSet.Single();
        Assert.IsNotNull(link.AlertLastFiredUtc, "an unsuccessful attempt still advances the anchor");

        link.AlertLastFiredUtc = DateTime.UtcNow.AddMinutes(-61); await db.SaveChangesAsync();
        email.Result = EmailSendResult.Sent("ops@example.com");
        await eval.EvaluateAsync(check, FailType.StatusCode);
        CollectionAssert.AreEqual(new[] { AlertTrigger.Reminder }, email.Triggers);
    }

    [TestMethod]
    public async Task Evaluator_independentProfiles_remindOnTheirOwnAnchors()
    {
        using var conn = new SqliteConnection("Filename=:memory:"); conn.Open();
        using var db = new SuperStatusDb(new DbContextOptionsBuilder<SuperStatusDb>().UseSqlite(conn).Options);
        db.Database.EnsureCreated();
        var email = new CountingEmail();
        var eval = Eval(db, email);
        var check = NewDownCheck(db, 60, profiles: 2);
        await eval.EvaluateAsync(check, FailType.StatusCode); // both profiles fire Failure

        var links = db.StatusCheckAlertProfileSet.OrderBy(l => l.AlertProfileId).ToList();
        links[0].AlertLastFiredUtc = DateTime.UtcNow.AddMinutes(-61); // due
        links[1].AlertLastFiredUtc = DateTime.UtcNow.AddMinutes(-10); // not due
        await db.SaveChangesAsync();
        await eval.EvaluateAsync(check, FailType.StatusCode);

        var reminders = await db.AlertDeliveryLogSet.Where(x => x.Trigger == AlertTrigger.Reminder).ToListAsync();
        Assert.AreEqual(1, reminders.Count);
        Assert.AreEqual(links[0].AlertProfileId, reminders[0].AlertProfileId);
    }

    [TestMethod]
    public async Task Evaluator_anchorsSurviveReload_noDuplicateReminder()
    {
        using var conn = new SqliteConnection("Filename=:memory:"); conn.Open();
        var opts = new DbContextOptionsBuilder<SuperStatusDb>().UseSqlite(conn).Options;
        long checkId;
        var email = new CountingEmail();
        using (var db = new SuperStatusDb(opts))
        {
            db.Database.EnsureCreated();
            var check = NewDownCheck(db, 60);
            checkId = check.Id;
            await Eval(db, email).EvaluateAsync(check, FailType.StatusCode);
            db.StatusCheckAlertProfileSet.Single().AlertLastFiredUtc = DateTime.UtcNow.AddMinutes(-61);
            await db.SaveChangesAsync();
            await Eval(db, email).EvaluateAsync(check, FailType.StatusCode); // reminder
        }
        using (var db2 = new SuperStatusDb(opts)) // fresh context = persisted anchors only
        {
            var check = db2.StatusCheckSet.Single(c => c.Id == checkId);
            await Eval(db2, email).EvaluateAsync(check, FailType.StatusCode);
            CollectionAssert.AreEqual(new[] { AlertTrigger.Failure, AlertTrigger.Reminder }, email.Triggers,
                "the reloaded anchor (just fired) is not due again");
            Assert.AreEqual(2, await db2.AlertDeliveryLogSet.CountAsync());
        }
    }

    [TestMethod]
    public async Task Evaluator_notDue_writesNothing()
    {
        using var conn = new SqliteConnection("Filename=:memory:"); conn.Open();
        using var db = new SuperStatusDb(new DbContextOptionsBuilder<SuperStatusDb>().UseSqlite(conn).Options);
        db.Database.EnsureCreated();
        var email = new CountingEmail();
        var eval = Eval(db, email);
        var check = NewDownCheck(db, 60);
        await eval.EvaluateAsync(check, FailType.StatusCode);
        var anchor = db.StatusCheckAlertProfileSet.AsNoTracking().Single().AlertLastFiredUtc;

        for (var i = 0; i < 5; i++)
            await eval.EvaluateAsync(check, FailType.StatusCode);

        Assert.AreEqual(1, await db.AlertDeliveryLogSet.CountAsync(), "no delivery/log rows before a reminder is due");
        Assert.AreEqual(anchor, db.StatusCheckAlertProfileSet.AsNoTracking().Single().AlertLastFiredUtc, "anchor untouched");
        Assert.AreEqual(1, email.Triggers.Count);
    }

    /// <summary>A slow web-push transport that always fails — models a hung/erroring
    /// channel sitting next to a healthy one (#456: a Failed send is retried once).</summary>
    private sealed class SlowFailingPush(TimeSpan delay) : IWebPushNotifier
    {
        public int Calls;
        public bool IsConfigured(SiteSettings settings) => true;
        public async Task<WebPushSendResult> SendAlertAsync(StatusCheck check, AlertTrigger trigger, NotificationProgress? progress = null, CancellationToken cancellationToken = default, AlertSeverity? severity = null)
        {
            Interlocked.Increment(ref Calls);
            await Task.Delay(delay, cancellationToken);
            return WebPushSendResult.Failed("1 device(s)", "push service 503");
        }
    }

    [TestMethod]
    public async Task Evaluator_fanOut_200Outages_twoChannels_slowFailingChannel_withinCadence()
    {
        // Load boundary (#454 review): 200 simultaneous outages, each linked to ONE
        // profile with TWO enabled channels (email ok + web push slow-and-failing).
        // A pass with every reminder due must (a) send exactly one reminder per
        // due link on the healthy channel (the failing one is retried once, #456),
        // (b) write exactly one log row per attempt,
        // (c) finish inside one check cadence (60 s), and (d) the immediate next
        // pass must add no sends and no rows.
        const int checks = 200;
        var cadence = TimeSpan.FromSeconds(60);
        var channelLatency = TimeSpan.FromMilliseconds(20);
        using var conn = new SqliteConnection("Filename=:memory:"); conn.Open();
        using var db = new SuperStatusDb(new DbContextOptionsBuilder<SuperStatusDb>().UseSqlite(conn).Options);
        db.Database.EnsureCreated();
        var email = new CountingEmail();
        var push = new SlowFailingPush(channelLatency);
        var eval = new AlertEvaluator(new StatusCheckLinkRepository(db), new AlertDeliveryLogRepository(db),
            AlertDeliveryTestUtil.Dispatcher(new NotificationProviderRegistry(new INotificationProvider[] { new EmailNotificationProvider(email), new WebPushNotificationProvider(push) })),
            NullLogger<AlertEvaluator>.Instance);

        var all = new List<StatusCheck>();
        for (var i = 0; i < checks; i++)
        {
            var c = new StatusCheck
            {
                Title = $"svc{i}", StatusCheckUrl = "https://svc.test", ServiceLogoUrl = string.Empty,
                AlertOnFailureThreshold = 2, AlertOnRecovery = true, AlertReminderMinutes = 60,
                ConsecutiveFailures = 2, DownSinceUtc = DateTime.UtcNow.AddHours(-3),
            };
            db.StatusCheckSet.Add(c); db.SaveChanges();
            LinkedTargetTestUtil.LinkProfile(db, c, emailEnabled: true, usesSiteDefaultRecipients: true, webPushEnabled: true);
            all.Add(c);
        }
        foreach (var c in all) await eval.EvaluateAsync(c, FailType.StatusCode);          // initial alerts
        Assert.AreEqual(checks * 3, await db.AlertDeliveryLogSet.CountAsync(), "one email + two push attempts per check");
        foreach (var l in db.StatusCheckAlertProfileSet) l.AlertLastFiredUtc = DateTime.UtcNow.AddMinutes(-61);
        await db.SaveChangesAsync();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var c in all) await eval.EvaluateAsync(c, FailType.StatusCode);          // all due
        sw.Stop();
        var rowsAfterReminders = await db.AlertDeliveryLogSet.CountAsync();
        foreach (var c in all) await eval.EvaluateAsync(c, FailType.StatusCode);          // none due

        Assert.AreEqual(checks, email.Triggers.Count(t => t == AlertTrigger.Reminder), "one email reminder per due link");
        Assert.AreEqual(checks * 4, push.Calls, "two push attempts per link for the alert + two for the reminder");
        Assert.AreEqual(checks * 3, await db.AlertDeliveryLogSet.CountAsync(x => x.Trigger == AlertTrigger.Reminder), "one row per attempt");
        Assert.AreEqual(checks * 2, await db.AlertDeliveryLogSet.CountAsync(x => x.Trigger == AlertTrigger.Reminder && x.ChannelTypeId == "webpush"));
        Assert.AreEqual(rowsAfterReminders, await db.AlertDeliveryLogSet.CountAsync(), "the immediate next pass adds nothing");
        Assert.IsTrue(sw.Elapsed < cadence,
            $"a full reminder pass ({checks} links × 2 channels, {channelLatency.TotalMilliseconds} ms channel latency) took {sw.Elapsed}, over the {cadence} cadence");
        Console.WriteLine($"#454 fan-out: {checks} due links × 2 channels in {sw.ElapsedMilliseconds} ms (budget {cadence.TotalSeconds} s)");
    }
}
