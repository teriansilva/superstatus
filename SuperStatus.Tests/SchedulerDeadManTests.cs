using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SuperStatus.Scheduler;

namespace SuperStatus.Tests;

/// <summary>
/// #456: the scheduler's optional dead-man ping — it proves check PROGRESS (a persisted
/// result or an empty tick), never breaks or floods, and its URL (a credential) reaches
/// neither a log line nor a trace nor a redirect target.
/// </summary>
[TestClass]
public class SchedulerDeadManTests
{
    private const string Secret = "synthetic-ping-id";
    private const string Url = $"https://deadman.test/{Secret}";
    private static readonly StatusCheckTickResult Progress = new(Due: 3, Persisted: 1);

    // ---- when it pings ----------------------------------------------------

    [DataTestMethod]
    [DataRow(0, 0, 1, DisplayName = "an empty tick pings")]
    [DataRow(3, 1, 1, DisplayName = "one persisted result pings, even when the other checks threw")]
    [DataRow(3, 0, 0, DisplayName = "a tick where every due check failed to persist doesn't")]
    public async Task Scheduler_PingsOnlyAfterATickThatMadeProgress(int due, int persisted, int expectedPings)
    {
        var handler = new StubHandler();
        await RunSchedulerAsync(handler, _ => Task.FromResult(new StatusCheckTickResult(due, persisted)));
        Assert.AreEqual(expectedPings, handler.Requests.Count);
        Assert.IsTrue(handler.Requests.All(r => r == $"GET {Url}"));
    }

    [TestMethod]
    public async Task Scheduler_ThrowingTick_DoesNotPing()
    {
        var handler = new StubHandler();
        await RunSchedulerAsync(handler, _ => throw new InvalidOperationException("boom"));
        Assert.AreEqual(0, handler.Requests.Count);
    }

    [TestMethod]
    public async Task Scheduler_HungTick_AndShutdown_DoNotPing()
    {
        var handler = new StubHandler();
        // Hangs until the host stops, then returns as if it had completed.
        await RunSchedulerAsync(handler, async ct =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return Progress;
        });
        Assert.AreEqual(0, handler.Requests.Count);
    }

    [TestMethod]
    public async Task Scheduler_FailingPing_NeverBreaksTheLoop()
    {
        int ticks = 0;
        var time = new ManualTime();
        var handler = new StubHandler(_ => throw new HttpRequestException("down"));
        await RunSchedulerAsync(handler, _ => { ticks++; time.Advance(SchedulerDeadMan.MinInterval); return Task.FromResult(Progress); }, time);
        Assert.IsTrue(ticks >= 2, $"the scheduler kept ticking ({ticks})");
        Assert.IsTrue(handler.Requests.Count >= 2, "and kept trying");
    }

    [TestMethod]
    public async Task HangingUrl_IsBoundedByTheTimeout()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(10), SchedulerDeadMan.PingTimeout, "the production bound");
        var handler = new StubHandler(async ct => { await Task.Delay(Timeout.Infinite, ct); return new HttpResponseMessage(); });
        using var deadMan = New(handler, timeout: TimeSpan.FromMilliseconds(200));
        var clock = Stopwatch.StartNew();
        await deadMan.PingAsync(Progress, CancellationToken.None);
        Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(5), $"{clock.Elapsed}");
    }

    [TestMethod]
    public async Task AtMostOncePerMinute_AlsoWhenPingsFail()
    {
        Assert.AreEqual(TimeSpan.FromMinutes(1), SchedulerDeadMan.MinInterval);
        var time = new ManualTime();
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var deadMan = New(handler, time);

        for (int second = 0; second <= 120; second += 10)
        {
            await deadMan.PingAsync(Progress, CancellationToken.None);
            time.Advance(TimeSpan.FromSeconds(10));
        }

        Assert.AreEqual(3, handler.Requests.Count, "at 0, 60 and 120 s");
    }

    // ---- configuration ----------------------------------------------------

    [DataTestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("  ")]
    [DataRow("http://deadman.test/" + Secret)]
    [DataRow("ftp://deadman.test/" + Secret)]
    [DataRow("/relative/" + Secret)]
    [DataRow("not a url " + Secret)]
    public async Task OffByDefault_AndHttpsOnly(string? configured)
    {
        var logs = new CapturingLoggerProvider();
        var handler = new StubHandler();
        using var deadMan = New(handler, logs: logs, url: configured);

        await deadMan.PingAsync(Progress, CancellationToken.None);

        Assert.IsFalse(deadMan.IsEnabled);
        Assert.AreEqual(0, handler.Requests.Count);
        Assert.AreEqual(string.IsNullOrWhiteSpace(configured) ? 0 : 1, logs.Messages.Count, "a rejected value is reported, once");
        Assert.IsFalse(logs.Messages.Any(m => m.Contains(Secret)), "…but never echoed");
    }

    [TestMethod]
    public void Registration_ReadsTheEnvironmentStyleKey()
    {
        static SchedulerDeadMan Resolve(params KeyValuePair<string, string?>[] settings)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSchedulerDeadMan(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
            return services.BuildServiceProvider().GetRequiredService<SchedulerDeadMan>();
        }
        Assert.IsFalse(Resolve().IsEnabled, "off by default");
        Assert.IsTrue(Resolve(new KeyValuePair<string, string?>("SuperStatus:DeadManUrl", Url)).IsEnabled);
    }

    [TestMethod]
    public async Task HostedScheduler_GetsTheRegisteredDeadMan()
    {
        // The scheduler takes it as an optional dependency; DI must really inject it.
        var handler = new StubHandler();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IStatusCheckTick>(new FakeTick(_ => Task.FromResult(Progress)));
        services.AddSingleton(new SchedulerIntervals(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10)));
        services.AddSingleton(New(handler));
        services.AddHostedService<StatusCheckSchedulerService>();
        await using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var scheduler = sp.GetServices<IHostedService>().Single();

        await scheduler.StartAsync(CancellationToken.None);
        for (int i = 0; i < 500 && handler.Requests.IsEmpty; i++) await Task.Delay(10);
        await scheduler.StopAsync(CancellationToken.None);

        Assert.AreEqual(1, handler.Requests.Count);
    }

    [TestMethod]
    public void SelfHostCompose_ForwardsTheSettingToTheApi()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "docker-compose.yml"))) dir = dir.Parent;
        var compose = File.ReadAllText(Path.Combine(dir.FullName, "docker-compose.yml"));
        var api = compose[compose.IndexOf("\n  api:\n", StringComparison.Ordinal)..compose.IndexOf("\n  web:\n", StringComparison.Ordinal)];
        StringAssert.Contains(api, "\n      SuperStatus__DeadManUrl:\n", "null-map: forwarded when set, omitted (off) when not");
    }

    // ---- the URL stays private --------------------------------------------

    [DataTestMethod]
    [DataRow("exception")]
    [DataRow("timeout")]
    [DataRow("status")]
    [DataRow("ok")]
    public async Task Url_NeverReachesALogLine_EvenAtTrace(string outcome)
    {
        var logs = new CapturingLoggerProvider();
        var handler = new StubHandler(async ct =>
        {
            if (outcome == "exception") throw new HttpRequestException($"could not reach {Url}", new InvalidOperationException(Url));
            if (outcome == "timeout") await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(outcome == "ok" ? HttpStatusCode.OK : HttpStatusCode.NotFound) { ReasonPhrase = Secret };
        });
        using var deadMan = New(handler, logs: logs, timeout: TimeSpan.FromMilliseconds(200));

        await deadMan.PingAsync(Progress, CancellationToken.None);

        Assert.AreEqual(outcome == "ok" ? 0 : 1, logs.Messages.Count);
        Assert.IsFalse(logs.Messages.Any(m => m.Contains(Secret) || m.Contains("deadman.test")), string.Join("\n", logs.Messages));
    }

    [TestMethod]
    public async Task RealHandler_FollowsNoRedirect_AndCreatesNoTrace()
    {
        using var server = new LoopbackHttps();
        var activities = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        var metricTags = new ConcurrentQueue<string>();
        using var meters = new MeterListener { InstrumentPublished = (i, l) => { if (i.Meter.Name.StartsWith("System.Net")) l.EnableMeasurementEvents(i); } };
        meters.SetMeasurementEventCallback<double>((_, _, tags, _) => { foreach (var t in tags) metricTags.Enqueue($"{t.Key}={t.Value}"); });
        meters.SetMeasurementEventCallback<long>((_, _, tags, _) => { foreach (var t in tags) metricTags.Enqueue($"{t.Key}={t.Value}"); });
        meters.Start();

        var handler = SchedulerDeadMan.CreateHandler();
        server.Trust(handler);
        using (var deadMan = New(handler, url: server.Url(Secret)))
            await deadMan.PingAsync(Progress, CancellationToken.None);

        var request = server.Requests.Single(); // …/elsewhere was not requested
        StringAssert.StartsWith(request, $"GET /{Secret} ");
        Assert.IsFalse(request.Contains("traceparent", StringComparison.OrdinalIgnoreCase), request);
        Assert.IsFalse(activities.Any(a => a.Source.Name == "System.Net.Http"), "no HTTP activity at all");
        Assert.IsFalse(activities.Any(Mentions), "no activity carries the URL");
        Assert.IsFalse(metricTags.Any(t => t.Contains(Secret)), "HTTP metrics carry the host at most, never the path");

        // Control: the SAME listener sees the URL of a client with the default handler, and
        // that client follows the redirect.
        using var plain = new SocketsHttpHandler();
        server.Trust(plain);
        using var control = new HttpClient(plain);
        using var _ = await control.GetAsync(server.Url(Secret));
        Assert.IsTrue(activities.Any(Mentions), "default HTTP instrumentation records the URL");
        Assert.IsTrue(server.Requests.Any(r => r.StartsWith("GET /elsewhere")), "default handlers follow redirects");

        static bool Mentions(Activity a) => a.TagObjects.Any(t => t.Value?.ToString()?.Contains(Secret) == true);
    }

    // ---- helpers ----------------------------------------------------------

    private static SchedulerDeadMan New(HttpMessageHandler handler, TimeProvider? time = null, CapturingLoggerProvider? logs = null, string? url = Url, TimeSpan? timeout = null)
    {
        var factory = LoggerFactory.Create(b => { b.SetMinimumLevel(LogLevel.Trace); if (logs is not null) b.AddProvider(logs); });
        return new SchedulerDeadMan(url, handler, time ?? TimeProvider.System, factory.CreateLogger<SchedulerDeadMan>(), timeout);
    }

    private static async Task RunSchedulerAsync(StubHandler handler, Func<CancellationToken, Task<StatusCheckTickResult>> tick, TimeProvider? time = null)
    {
        using var deadMan = New(handler, time);
        var scheduler = new StatusCheckSchedulerService(new FakeTick(tick),
            new SchedulerIntervals(TimeSpan.FromMilliseconds(20), TimeSpan.FromMinutes(1)),
            LoggerFactory.Create(_ => { }).CreateLogger<StatusCheckSchedulerService>(), deadMan);
        await scheduler.StartAsync(CancellationToken.None);
        await Task.Delay(300);
        await scheduler.StopAsync(CancellationToken.None);
    }

    private sealed class FakeTick(Func<CancellationToken, Task<StatusCheckTickResult>> run) : IStatusCheckTick
    {
        public Task<StatusCheckTickResult> RunDueChecksAsync(CancellationToken cancellationToken = default) => run(cancellationToken);
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _now = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _now);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _now, by.Ticks);
    }

    private sealed class StubHandler(Func<CancellationToken, Task<HttpResponseMessage>>? respond = null) : HttpMessageHandler
    {
        public ConcurrentQueue<string> Requests { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue($"{request.Method} {request.RequestUri}");
            return respond?.Invoke(cancellationToken) ?? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentBag<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Capture(Messages);
        public void Dispose() { }

        private sealed class Capture(ConcurrentBag<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => sink.Add($"{formatter(state, exception)} {state} {exception}");
        }
    }

    /// <summary>A loopback HTTPS server with its own throwaway certificate that redirects
    /// every request to /elsewhere and answers 200 there.</summary>
    private sealed class LoopbackHttps : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 _certificate;

        public LoopbackHttps()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            request.CertificateExtensions.Add(names.Build());
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            _certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);
            _listener.Start();
            _ = AcceptAsync();
        }

        public ConcurrentQueue<string> Requests { get; } = new();
        public string Url(string path) => $"https://localhost:{((IPEndPoint)_listener.LocalEndpoint).Port}/{path}";

        /// <summary>Validates against exactly this certificate — validation stays on.</summary>
        public void Trust(SocketsHttpHandler handler) => handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            CustomTrustStore = { _certificate },
            RevocationMode = X509RevocationMode.NoCheck,
        };

        public void Dispose() { _listener.Stop(); _certificate.Dispose(); }

        private async Task AcceptAsync()
        {
            try { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync()); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            await using var tls = new SslStream(client.GetStream());
            await tls.AuthenticateAsServerAsync(_certificate);
            using var reader = new StreamReader(tls);
            await using var writer = new StreamWriter(tls) { NewLine = "\r\n", AutoFlush = true };
            var request = string.Empty;
            while (await reader.ReadLineAsync() is { Length: > 0 } line) request += line + "\n";
            Requests.Enqueue(request);
            await writer.WriteAsync(request.StartsWith("GET /elsewhere")
                ? "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                : $"HTTP/1.1 302 Found\r\nLocation: {Url("elsewhere")}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        }
    }
}
