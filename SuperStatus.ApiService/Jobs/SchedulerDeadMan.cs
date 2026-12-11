namespace SuperStatus.Scheduler
{
    /// <summary>
    /// #456: pings an operator-configured URL (<c>SuperStatus__DeadManUrl</c>, off by default)
    /// after a status-check tick that made progress, so an external dead-man service notices a
    /// stalled scheduler or a dead host. At most one ping per <see cref="MinInterval"/>; a
    /// failed ping never throws.
    /// <para>
    /// The URL is a credential (whoever has it can fake a healthy scheduler), so it must not
    /// reach logs or traces. The client is therefore a plain <see cref="HttpClient"/> of its
    /// own rather than an IHttpClientFactory one: no request logging, no resilience handler
    /// (which logs and retries), and <see cref="CreateHandler"/> switches HTTP tracing off.
    /// Our own log lines carry a status code or an exception TYPE, never a message.
    /// </para>
    /// </summary>
    public sealed class SchedulerDeadMan : IDisposable
    {
        /// <summary>Configuration key; <c>SuperStatus__DeadManUrl</c> as an environment variable.</summary>
        public const string ConfigurationKey = "SuperStatus:DeadManUrl";

        public static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(10);
        public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(1);

        private readonly Uri? _url;
        private readonly HttpClient _client;
        private readonly TimeProvider _time;
        private readonly ILogger<SchedulerDeadMan> _logger;
        private long? _lastPing;

        public SchedulerDeadMan(string? configuredUrl, HttpMessageHandler handler, TimeProvider time, ILogger<SchedulerDeadMan> logger, TimeSpan? timeout = null)
        {
            _client = new HttpClient(handler) { Timeout = timeout ?? PingTimeout };
            _time = time;
            _logger = logger;
            if (string.IsNullOrWhiteSpace(configuredUrl))
                return; // off
            if (Uri.TryCreate(configuredUrl.Trim(), UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps)
                _url = url;
            else
                _logger.LogError("SuperStatus__DeadManUrl is not an absolute https URL; the scheduler dead-man ping is off.");
        }

        public bool IsEnabled => _url is not null;

        /// <summary>Redirects are not followed and no trace activity (nor a traceparent
        /// header) is created for this client's requests.</summary>
        public static SocketsHttpHandler CreateHandler() => new()
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ActivityHeadersPropagator = null, // removes the tracing handler: nothing to instrument
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

        /// <summary>Pings if enabled, due and <paramref name="tick"/> made progress.</summary>
        public async Task PingAsync(StatusCheckTickResult tick, CancellationToken cancellationToken)
        {
            if (_url is null || !tick.MadeProgress || cancellationToken.IsCancellationRequested)
                return;
            if (_lastPing is { } last && _time.GetElapsedTime(last) < MinInterval)
                return;
            _lastPing = _time.GetTimestamp();

            try
            {
                using var response = await _client.GetAsync(_url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode)
                    _logger.LogWarning("Scheduler dead-man ping was not accepted (HTTP {StatusCode}).", (int)response.StatusCode);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Shutdown.
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Scheduler dead-man ping failed ({ExceptionType}).", ex.GetType().Name);
            }
        }

        public void Dispose() => _client.Dispose();
    }

    public static class SchedulerDeadManRegistration
    {
        public static IServiceCollection AddSchedulerDeadMan(this IServiceCollection services, IConfiguration configuration)
            => services.AddSingleton(sp => new SchedulerDeadMan(
                configuration[SchedulerDeadMan.ConfigurationKey],
                SchedulerDeadMan.CreateHandler(),
                TimeProvider.System,
                sp.GetRequiredService<ILogger<SchedulerDeadMan>>()));
    }
}
