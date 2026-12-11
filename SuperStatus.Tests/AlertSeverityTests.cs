using System.Text.Json;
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
/// #460: degraded results alert as warnings, never as DOWN. The issue's transition table
/// (T1–T8) on the pure rules, the evaluator end to end (independent profiles, severity
/// hygiene on every healthy path, the audit row), and the wording on every channel —
/// including that a retried delivery keeps its severity.
/// </summary>
[TestClass]
public class AlertSeverityTests
{
    private static readonly DateTime T0 = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);

    private const AlertSeverity Up = AlertSeverity.Up;
    private const AlertSeverity Degraded = AlertSeverity.Degraded;
    private const AlertSeverity Down = AlertSeverity.Down;

    /// <summary>Drives <see cref="AlertRules.Decide(StatusCheck, AlertSeverity, DateTime, DateTime?, DateTime?, AlertSeverity?)"/>
    /// over a sample sequence, keeping the check's episode state exactly like
    /// <c>StatusCheckService.RecordCheckOutcomeAsync</c> and one link's anchors exactly like
    /// the evaluator. Each step records the headline verb it fired (or null).</summary>
    private sealed class Sim
    {
        public StatusCheck Check { get; }
        public DateTime Now { get; private set; } = T0;
        public DateTime? Episode { get; set; }
        public DateTime? LastFired { get; set; }
        public AlertSeverity? Handled { get; set; }
        public AlertDecision? Last { get; private set; }

        public Sim(int threshold = 1, int outageMin = 0, int throttleMin = 0, int reminderMin = 0)
            => Check = new StatusCheck
            {
                Title = "svc", StatusCheckUrl = "https://svc.test", ServiceLogoUrl = string.Empty,
                AlertOnFailureThreshold = threshold, AlertOnOutageMinutes = outageMin,
                AlertThrottleMinutes = throttleMin, AlertReminderMinutes = reminderMin, AlertOnRecovery = true,
            };

        public string? Step(AlertSeverity sample, double advanceMinutes = 1)
        {
            Now = Now.AddMinutes(advanceMinutes);
            if (sample == Up) { Check.ConsecutiveFailures = 0; Check.DownSinceUtc = null; }
            else { Check.ConsecutiveFailures++; Check.DownSinceUtc ??= Now; }

            var d = AlertRules.Decide(Check, sample, Now, Episode, LastFired, Handled);
            Last = d;
            if (d.WriteAlertedOutage) { Episode = d.AlertedOutageDownSinceUtc; Handled = d.AlertedSeverity; }
            if (d.WriteAlertLastFired) LastFired = d.AlertLastFiredUtc;
            return d.Action switch
            {
                AlertAction.Fire => AlertText.Verb(d.Trigger, d.Severity),
                AlertAction.Suppress => "suppressed " + AlertText.Verb(d.Trigger, d.Severity),
                _ => null,
            };
        }

        public string?[] Run(params AlertSeverity[] samples) => samples.Select(s => Step(s)).ToArray();
    }

    // ---- transition table ----------------------------------------------------------

    [TestMethod]
    public void T1_degraded_down_degraded_down_up_warnsThenEscalatesOnce_recoversOnce()
    {
        var sim = new Sim(threshold: 1, throttleMin: 30, reminderMin: 60);
        CollectionAssert.AreEqual(
            new[] { "WARNING", "DOWN", null, null, "RECOVERED" },
            sim.Run(Degraded, Down, Degraded, Down, Up),
            "escalation fires once per episode (and inside the 30-min throttle); flaps don't re-fire");
        Assert.IsNull(sim.Handled, "recovery clears the handled severity with the episode");
        Assert.IsNull(sim.Episode);
    }

    [TestMethod]
    public void T2_throttleSuppressedWarning_cannotSwallowTheEscalation()
    {
        var sim = new Sim(threshold: 1, throttleMin: 30) { LastFired = T0.AddMinutes(-5) }; // a previous episode fired 5 min ago
        CollectionAssert.AreEqual(new[] { "suppressed WARNING", "DOWN" }, sim.Run(Degraded, Down));
        Assert.AreEqual(Down, sim.Handled);
        Assert.AreEqual(AlertTrigger.Failure, sim.Last!.Trigger);
        Assert.AreEqual(Down, sim.Last.Severity);
    }

    [TestMethod]
    public void T3_down_thenDegraded_isNotAnEscalation_recoversOnce()
    {
        var sim = new Sim(threshold: 1);
        CollectionAssert.AreEqual(new[] { "DOWN", null, "RECOVERED" }, sim.Run(Down, Degraded, Up));
    }

    [TestMethod]
    public void T4_degradedForTwoHours_warnsThenRemindsAsStillDegraded()
    {
        var sim = new Sim(threshold: 1, throttleMin: 30, reminderMin: 60);
        Assert.AreEqual("WARNING", sim.Step(Degraded));
        Assert.IsNull(sim.Step(Degraded, 30));
        Assert.AreEqual("STILL DEGRADED", sim.Step(Degraded, 30));
        Assert.AreEqual("STILL DEGRADED", sim.Step(Degraded, 60));
        Assert.AreEqual(Degraded, sim.Last!.Severity);
        Assert.AreEqual(Degraded, sim.Handled, "a reminder never raises the handled severity");
    }

    [TestMethod]
    public void T6_preSeverityEpisode_nullHandled_readsAsDown_remindsByCurrentSeverity_neverEscalates()
    {
        var down = T0.AddHours(-3);
        var sim = new Sim(threshold: 2, reminderMin: 60) { Episode = down, LastFired = T0.AddMinutes(-61), Handled = null };
        sim.Check.ConsecutiveFailures = 9;
        sim.Check.DownSinceUtc = down;

        Assert.AreEqual("STILL DOWN", sim.Step(Down), "an in-flight (pre-#460) episode keeps reminding as down");
        Assert.AreEqual("STILL DEGRADED", sim.Step(Degraded, 61), "reminder wording follows the current sample");
        Assert.IsNull(sim.Step(Down), "null handled severity = handled-down: no escalation re-fire");
        Assert.AreEqual(AlertSeverity.Down, sim.Handled ?? AlertSeverity.Down);
    }

    [TestMethod]
    public void T7_thresholdTwo_episodeWide_warnAtSecondDegraded_escalateAtFirstDown()
    {
        var sim = new Sim(threshold: 2);
        CollectionAssert.AreEqual(new[] { null, "WARNING", "DOWN" }, sim.Run(Degraded, Degraded, Down));
    }

    [TestMethod]
    public void T8_thresholdTwo_metAtADownSample_firstAlertIsAlreadyDown_noWarning()
    {
        var sim = new Sim(threshold: 2);
        CollectionAssert.AreEqual(new[] { null, "DOWN" }, sim.Run(Degraded, Down));
        Assert.AreEqual(Down, sim.Handled);
    }

    [TestMethod]
    public void OutageTriggeredWarning_isAWarning_notAnOutage()
    {
        var sim = new Sim(threshold: 0, outageMin: 5);
        string?[] fired = Enumerable.Range(0, 6).Select(_ => sim.Step(Degraded)).ToArray();
        CollectionAssert.AreEqual(new[] { null, null, null, null, null, "WARNING" }, fired);
        Assert.AreEqual(AlertTrigger.Outage, sim.Last!.Trigger, "the trigger is still the outage rule…");
        Assert.AreEqual(Degraded, sim.Last.Severity, "…but it is delivered as a warning");
    }

    [TestMethod]
    public void SuppressedEpisode_recovery_clearsHandledSeverity_withoutARecoveryNotice()
    {
        var sim = new Sim(threshold: 1, throttleMin: 30) { LastFired = T0.AddMinutes(-5) };
        Assert.AreEqual("suppressed WARNING", sim.Step(Degraded));
        Assert.IsNull(sim.Step(Up), "a never-alerted episode earns no recovery notice");
        Assert.IsNull(sim.Handled);
        Assert.IsNull(sim.Episode);
    }

    [TestMethod]
    public void LegacyBoolOverload_isUnchanged_downAndUp()
    {
        var check = new StatusCheck { AlertOnFailureThreshold = 1, ConsecutiveFailures = 1, DownSinceUtc = T0 };
        var d = AlertRules.Decide(check, isFailure: true, T0);
        Assert.AreEqual(AlertAction.Fire, d.Action);
        Assert.AreEqual(Down, d.Severity, "pre-#460 callers keep meaning 'down'");
    }

    [TestMethod]
    public void SeverityFromFailType_isProviderAgnostic()
    {
        Assert.AreEqual(Up, AlertSeverities.From(FailType.NoFail));
        Assert.AreEqual(Degraded, AlertSeverities.From(FailType.ResponseTime));
        Assert.AreEqual(Down, AlertSeverities.From(FailType.StatusCode));
        Assert.AreEqual(Down, AlertSeverities.From(FailType.Unreachable));
    }

    // ---- wording ---------------------------------------------------------------------

    private static StatusCheck WordingCheck() => new()
    {
        Id = 7, Title = "svc", StatusCheckUrl = "https://svc.test", ServiceLogoUrl = string.Empty,
        ConsecutiveFailures = 4, DownSinceUtc = DateTime.UtcNow.AddHours(-2).AddMinutes(-1),
    };

    /// <summary>The chat text every chat channel posts (via Slack, whose body is <c>{"text": …}</c>).</summary>
    private static string Chat(AlertTrigger trigger, AlertSeverity severity) => ChatAsync(trigger, severity).GetAwaiter().GetResult();

    private static async Task<string> ChatAsync(AlertTrigger trigger, AlertSeverity severity)
    {
        var handler = new RecordingHandler();
        var slack = new SlackNotificationProvider(new Factory(handler), NullLogger<SlackNotificationProvider>.Instance);
        var config = JsonSerializer.Serialize(new { url = "https://hooks.slack.com/services/x" });
        var result = await slack.SendAsync(new NotificationContext(WordingCheck(), trigger, configJson: config, severity: severity));
        Assert.AreEqual(NotificationOutcome.Sent, result.Outcome);
        using var doc = JsonDocument.Parse(handler.Bodies.Single());
        return doc.RootElement.GetProperty("text").GetString()!;
    }

    [TestMethod]
    public void Chat_warning_reminder_escalation_recovery()
    {
        Assert.AreEqual("WARNING: svc\nhttps://svc.test\n" + AlertText.DegradedExplanation, Chat(AlertTrigger.Failure, Degraded));
        Assert.AreEqual("WARNING: svc\nhttps://svc.test\n" + AlertText.DegradedExplanation, Chat(AlertTrigger.Outage, Degraded));
        Assert.AreEqual("STILL DEGRADED: svc\nhttps://svc.test\nDegraded for 2h 1m", Chat(AlertTrigger.Reminder, Degraded));
        Assert.AreEqual("DOWN: svc\nhttps://svc.test\nConsecutive failures: 4", Chat(AlertTrigger.Failure, Down), "escalation / down unchanged");
        Assert.AreEqual("STILL DOWN: svc\nhttps://svc.test\nStill down for 2h 1m\nConsecutive failures: 4", Chat(AlertTrigger.Reminder, Down));
        Assert.AreEqual("Recovered: svc\nhttps://svc.test", Chat(AlertTrigger.Recovery, Up));
        Assert.IsFalse(Chat(AlertTrigger.Failure, Degraded).Contains("DOWN"), "a warning never says DOWN");
    }

    [TestMethod]
    public void NotificationContext_defaultSeverity_keepsPreSeverityMeaning()
    {
        Assert.AreEqual(Down, new NotificationContext(WordingCheck(), AlertTrigger.Failure).Severity);
        Assert.AreEqual(Up, new NotificationContext(WordingCheck(), AlertTrigger.Recovery).Severity);
    }

    [TestMethod]
    public void Email_subjectAndBody_byseverity()
    {
        var c = WordingCheck();
        Assert.AreEqual("[WARNING] svc", MailKitEmailNotifier.BuildSubject(c, AlertTrigger.Failure, Degraded));
        Assert.AreEqual("[STILL DEGRADED] svc", MailKitEmailNotifier.BuildSubject(c, AlertTrigger.Reminder, Degraded));
        Assert.AreEqual("[DOWN] svc", MailKitEmailNotifier.BuildSubject(c, AlertTrigger.Failure, Down));
        StringAssert.Contains(MailKitEmailNotifier.BuildAlertBody(c, AlertTrigger.Failure, Degraded), "svc is degraded (still up, but not fully healthy).");
        StringAssert.Contains(MailKitEmailNotifier.BuildAlertBody(c, AlertTrigger.Failure, Degraded), "Degraded since:");
        StringAssert.Contains(MailKitEmailNotifier.BuildAlertBody(c, AlertTrigger.Reminder, Degraded), "svc is still degraded (for 2h 1m).");
        StringAssert.Contains(MailKitEmailNotifier.BuildAlertBody(c, AlertTrigger.Reminder, Down), "svc is still down (for 2h 1m).");
    }

    [TestMethod]
    public void WebPush_titleAndBody_byseverity()
    {
        using var warn = JsonDocument.Parse(WebPushNotifier.BuildPayload(WordingCheck(), AlertTrigger.Failure, Degraded));
        Assert.AreEqual("WARNING: svc", warn.RootElement.GetProperty("title").GetString());
        Assert.AreEqual("svc is degraded (still up, but not fully healthy).", warn.RootElement.GetProperty("body").GetString());
        using var still = JsonDocument.Parse(WebPushNotifier.BuildPayload(WordingCheck(), AlertTrigger.Reminder, Degraded));
        Assert.AreEqual("STILL DEGRADED: svc", still.RootElement.GetProperty("title").GetString());
        using var down = JsonDocument.Parse(WebPushNotifier.BuildPayload(WordingCheck(), AlertTrigger.Failure, Down));
        Assert.AreEqual("DOWN: svc", down.RootElement.GetProperty("title").GetString());
    }

    // ---- webhook payload ---------------------------------------------------------------

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static async Task<string> WebhookBody(AlertTrigger trigger, AlertSeverity severity, string payloadTemplate = "")
    {
        var handler = new RecordingHandler();
        var provider = new WebhookNotificationProvider(new Factory(handler), NullLogger<WebhookNotificationProvider>.Instance);
        var config = new WebhookChannelSettings("https://hook.example/fire", payloadTemplate).ToJson();
        var result = await provider.SendAsync(new NotificationContext(WordingCheck(), trigger, configJson: config, severity: severity));
        Assert.AreEqual(NotificationOutcome.Sent, result.Outcome);
        return handler.Bodies.Single();
    }

    [TestMethod]
    public async Task Webhook_defaultPayload_carriesSeverity_forWarningEscalationAndRecovery()
    {
        using var warn = JsonDocument.Parse(await WebhookBody(AlertTrigger.Failure, Degraded));
        Assert.AreEqual("degraded", warn.RootElement.GetProperty("severity").GetString());
        Assert.AreEqual("failure", warn.RootElement.GetProperty("trigger").GetString());
        using var remind = JsonDocument.Parse(await WebhookBody(AlertTrigger.Reminder, Degraded));
        Assert.AreEqual("degraded", remind.RootElement.GetProperty("severity").GetString());
        using var down = JsonDocument.Parse(await WebhookBody(AlertTrigger.Failure, Down));
        Assert.AreEqual("down", down.RootElement.GetProperty("severity").GetString());
        using var rec = JsonDocument.Parse(await WebhookBody(AlertTrigger.Recovery, Up));
        Assert.AreEqual("up", rec.RootElement.GetProperty("severity").GetString(), "recovery announces the state it reached");
    }

    [TestMethod]
    public async Task Webhook_template_severityPlaceholder()
    {
        var body = await WebhookBody(AlertTrigger.Failure, Degraded, """{"s":"{severity}","t":"{trigger}"}""");
        Assert.AreEqual("""{"s":"degraded","t":"failure"}""", body);
    }

    // ---- evaluator end to end -------------------------------------------------------

    /// <summary>Stands in for the email channel (the type id LinkProfile wires), records
    /// every attempt's severity + rendered chat message, and can fail the first attempt.</summary>
    private sealed class CapturingProvider : INotificationProvider
    {
        public NotificationDescriptor Descriptor { get; } = new(NotificationChannelTypes.Email, "Capture", "mail");
        public List<(AlertTrigger Trigger, AlertSeverity Severity, string Headline)> Sends { get; } = new();
        public int FailFirst { get; set; }

        public Task<NotificationSendResult> SendAsync(NotificationContext context, CancellationToken cancellationToken = default)
        {
            lock (Sends)
            {
                Sends.Add((context.Trigger, context.Severity, $"{AlertText.Verb(context.Trigger, context.Severity)}: {context.Check.Title}"));
                if (FailFirst > 0) { FailFirst--; return Task.FromResult(NotificationSendResult.Failed("ops", "boom")); }
            }
            return Task.FromResult(NotificationSendResult.Sent("ops"));
        }
    }

    private static (SuperStatusDb Db, SqliteConnection Conn) Db()
    {
        var conn = new SqliteConnection("Filename=:memory:");
        conn.Open();
        var db = new SuperStatusDb(new DbContextOptionsBuilder<SuperStatusDb>().UseSqlite(conn).Options);
        db.Database.EnsureCreated();
        return (db, conn);
    }

    private static AlertEvaluator Eval(SuperStatusDb db, INotificationProvider provider)
        => new(new StatusCheckLinkRepository(db), new AlertDeliveryLogRepository(db),
               AlertDeliveryTestUtil.Dispatcher(new NotificationProviderRegistry(new[] { provider })),
               NullLogger<AlertEvaluator>.Instance);

    private static StatusCheck NewCheck(SuperStatusDb db, int threshold = 1)
    {
        var check = new StatusCheck
        {
            Title = "svc", StatusCheckUrl = "https://svc.test", ServiceLogoUrl = string.Empty,
            AlertOnFailureThreshold = threshold, AlertOnRecovery = true,
        };
        db.StatusCheckSet.Add(check);
        db.SaveChanges();
        return check;
    }

    /// <summary>Mirrors RecordCheckOutcomeAsync, then evaluates.</summary>
    private static async Task Tick(SuperStatusDb db, AlertEvaluator eval, StatusCheck check, FailType failType)
    {
        if (failType == FailType.NoFail) { check.ConsecutiveFailures = 0; check.DownSinceUtc = null; }
        else { check.ConsecutiveFailures++; check.DownSinceUtc ??= DateTime.UtcNow; }
        await db.SaveChangesAsync();
        await eval.EvaluateAsync(check, failType);
    }

    [TestMethod]
    public async Task Evaluator_degradedThenDown_warnsThenEscalates_logsSeverity()
    {
        var (db, conn) = Db(); using var _ = db; using var __ = conn;
        var cap = new CapturingProvider();
        var eval = Eval(db, cap);
        var check = NewCheck(db);
        LinkedTargetTestUtil.LinkProfile(db, check);

        await Tick(db, eval, check, FailType.ResponseTime);
        await Tick(db, eval, check, FailType.Unreachable);
        await Tick(db, eval, check, FailType.Unreachable);
        await Tick(db, eval, check, FailType.NoFail);

        CollectionAssert.AreEqual(new[] { Degraded, Down, Up }, cap.Sends.Select(s => s.Severity).ToArray());
        Assert.AreEqual("WARNING: svc", cap.Sends[0].Headline);
        Assert.AreEqual("DOWN: svc", cap.Sends[1].Headline);
        Assert.AreEqual("RECOVERED: svc", cap.Sends[2].Headline);

        var logs = await db.AlertDeliveryLogSet.OrderBy(l => l.Id).ToListAsync();
        CollectionAssert.AreEqual(new AlertSeverity?[] { Degraded, Down, Up }, logs.Select(l => l.Severity).ToArray());
        var link = db.StatusCheckAlertProfileSet.Single();
        Assert.IsNull(link.AlertedSeverity);
        Assert.IsNull(link.AlertedOutageDownSinceUtc);
    }

    [TestMethod]
    public async Task T5_twoProfiles_decideOnTheirOwnAnchors()
    {
        var (db, conn) = Db(); using var _ = db; using var __ = conn;
        var cap = new CapturingProvider();
        var eval = Eval(db, cap);
        var check = NewCheck(db);
        var a = LinkedTargetTestUtil.LinkProfile(db, check);
        var b = LinkedTargetTestUtil.LinkProfile(db, check);

        // The check is already degraded; profile B handled this episode as a warning, A never did.
        check.ConsecutiveFailures = 3; check.DownSinceUtc = DateTime.UtcNow.AddMinutes(-10);
        var linkB = db.StatusCheckAlertProfileSet.Single(l => l.AlertProfileId == b.Id);
        linkB.AlertedOutageDownSinceUtc = check.DownSinceUtc; linkB.AlertedSeverity = Degraded; linkB.AlertLastFiredUtc = DateTime.UtcNow.AddMinutes(-9);
        await db.SaveChangesAsync();

        await eval.EvaluateAsync(check, FailType.ResponseTime);
        var first = await db.AlertDeliveryLogSet.ToListAsync();
        Assert.AreEqual(1, first.Count, "only A fires (its first warning); B already handled the episode");
        Assert.AreEqual(a.Id, first[0].AlertProfileId);
        Assert.AreEqual(Degraded, first[0].Severity);

        await eval.EvaluateAsync(check, FailType.Unreachable);
        var escalations = await db.AlertDeliveryLogSet.Where(l => l.Severity == Down).ToListAsync();
        CollectionAssert.AreEquivalent(new[] { a.Id, b.Id }, escalations.Select(l => l.AlertProfileId!.Value).ToArray(),
            "both escalate once, each from its own handled severity");
        Assert.IsTrue(db.StatusCheckAlertProfileSet.All(l => l.AlertedSeverity == Down));
    }

    [TestMethod]
    public async Task ChannelLessProfile_recovery_clearsStaleSeverity_reEnableStartsFresh()
    {
        var (db, conn) = Db(); using var _ = db; using var __ = conn;
        var cap = new CapturingProvider();
        var eval = Eval(db, cap);
        var check = NewCheck(db);
        LinkedTargetTestUtil.LinkProfile(db, check, emailEnabled: false);

        // A stale episode handled as a warning while the profile still had its channel.
        var link = db.StatusCheckAlertProfileSet.Single();
        link.AlertedOutageDownSinceUtc = DateTime.UtcNow.AddHours(-1); link.AlertedSeverity = Degraded;
        await db.SaveChangesAsync();

        await Tick(db, eval, check, FailType.NoFail); // healthy while channel-less
        Assert.IsNull(link.AlertedSeverity, "cleared on the channel-less healthy path too");
        Assert.IsNull(link.AlertedOutageDownSinceUtc);

        db.AlertProfileChannelSet.Single(c => c.ProviderType == NotificationChannelTypes.Email).IsEnabled = true;
        await db.SaveChangesAsync();
        await Tick(db, eval, check, FailType.ResponseTime);
        Assert.AreEqual(1, cap.Sends.Count);
        Assert.AreEqual(Degraded, cap.Sends[0].Severity, "a fresh warning, not a phantom escalation");
    }

    [TestMethod]
    public async Task RetriedDelivery_keepsItsSeverityAndWording()
    {
        var (db, conn) = Db(); using var _ = db; using var __ = conn;
        var cap = new CapturingProvider { FailFirst = 1 };
        var eval = Eval(db, cap);
        var check = NewCheck(db);
        LinkedTargetTestUtil.LinkProfile(db, check);

        await Tick(db, eval, check, FailType.ResponseTime);

        Assert.AreEqual(2, cap.Sends.Count, "#456: a failed attempt is retried once");
        Assert.AreEqual(cap.Sends[0], cap.Sends[1], "the retry carries the identical trigger + severity + wording");
        Assert.AreEqual(Degraded, cap.Sends[1].Severity);
        Assert.IsTrue((await db.AlertDeliveryLogSet.ToListAsync()).All(l => l.Severity == Degraded));
    }
}
