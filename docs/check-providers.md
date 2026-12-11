# Check providers — architecture & trust boundary

Epic [#271](https://git.superstatus.io/superstatus.io/superstatus/issues/271);
Phase 1 = [#312](https://git.superstatus.io/superstatus.io/superstatus/issues/312).

A **check** used to be hardwired to "`GET url` → assert HTTP status + response
time". That check type is now a **provider** behind a small in-process seam, so new
things to monitor (AI/LLM endpoints, agent heartbeats, TCP/DNS/TLS-cert, …) become
plugins on the one engine rather than bespoke features.

The engine keeps everything it already does — scheduling, history, uptime, rollups,
incidents, and email/push/webhook alerting. A provider answers only two questions:

- **how do I probe this target** (`ProbeAsync`), and
- **what does its config look like** (`Descriptor` → versioned `ConfigSchema`).

## The contract (`SuperStatus.Services/Providers`)

```
ICheckProvider
  Descriptor { TypeId, DisplayName, Icon, ConfigSchema (versioned), MetricDefs,
               Description, Direction (pull|push) }
  Task<ProbeResult> ProbeAsync(ProbeContext ctx, CancellationToken ct)

ProbeResult  { FailType, LatencyMs, Reachable, HttpStatusCode?, MetricsJson?, Message }
ProbeContext { CheckId, CheckTitle, ConfigJson (validated), per-probe Timeout }
```

- `Description` + `Direction` (#335) are operator-facing descriptor metadata for UI
  surfaces (the Plugins page): one sentence on what the provider does, and whether it
  probes out (`pull`: http, ai) or waits for the target to ping in (`push`: heartbeat).
  Server-driven so no UI carries page-local provider prose.

- `ConfigSchema` is a **closed field vocabulary** — `text | number | bool | secret |
  select` — so the edit dialog renders any provider's form generically. There is no
  arbitrary form engine; the vocabulary grows only when a real provider needs it.
- `MetricDefs` are **typed up front**. A provider may only emit metrics it declared.
  **Phase 1 ships zero metrics** — `HistoricalStatusData.MetricsJson` is always null;
  retention/query semantics are defined when Phase 2 lands.

The engine adapts a `ProbeResult` back onto the existing `HistoricalStatusData` fields
(`FailType`, `HttpStatusCode`, `ResponseTimeInMs`, `CheckFailed`), so every downstream
read — status, history, rollups, auto-incident, alerts, the public `/api/status`, and
run-now — is byte-for-byte unchanged. The cross-cutting latency SLO (the linked SLA's
slow threshold → `ResponseTime`/degraded) stays in the engine, not in any provider.

## Trust boundary (decided in Phase 1, before any provider-loading code)

> **In-process providers are trusted, first-party, reviewed code.** They run inside the
> API process with full access — no sandbox. This tier is for code the maintainers
> wrote and reviewed.

> **Untrusted / community code is out of scope until Phase 4.** The only path permitted
> to run code the maintainers did not review is the later **out-of-process** plugin
> protocol (an exec / HTTP runner returning normalized JSON, optionally WASM-sandboxed),
> which must be **time- and resource-bounded and sandboxed**. Untrusted code must
> **never** be loaded in-process.

This boundary is documented **now**, in Phase 1, so that the in-process registry
(`ICheckProviderRegistry`) is never mistaken for a general "plugin loader" that could
safely run untrusted code. The registry only ever holds first-party `ICheckProvider`
implementations wired through DI.

| Tier | Trust | Isolation | Status |
|---|---|---|---|
| In-process C# providers (`ICheckProvider`) | Trusted, first-party, reviewed | None (full process access) | **Phase 1+** |
| Out-of-process runner (exec / HTTP / WASM) | Untrusted / community | Sandboxed, time- & resource-bounded | **Phase 4 (later / experimental)** |

## Safety guarantees (Phase 1)

- **Probe containment.** Every probe runs under a per-probe timeout and a hard
  try/catch (`StatusCheckService.RunProbeSafelyAsync`). A provider that throws or hangs
  is converted to a normalized `down` / `Unreachable` result and **never** propagates
  into the scheduler tick, backoff, auto-incident, or alert pipeline.
- **Config validation & versioning.** Stored `ConfigJson` is validated against the
  provider's current `ConfigSchema` on load (`ConfigSchema.Validate`). Invalid /
  unparseable / incompatible-version config, **and an unknown/missing `ProviderType`**,
  **disable the check and surface the reason calmly** in the console — never a crash,
  never a silent default probe. The exact same gate (`StatusCheckService.ResolveProbe`)
  is consulted by both the scheduled tick and the manual run-now path.
- **Secrets safe by default.** `secret`-typed config fields follow the existing
  SMTP/AI-key rule: write-only on the API boundary, **masked on read** (never echoed),
  **preserved when re-saved blank** (`ProviderConfigWriter`), and never serialized into
  the public status API or the dashboard. The rule lands with the vocabulary in Phase 1,
  before any credential-bearing provider exists, so none can leak a credential by
  default.

## Data model

- `StatusCheck` gains `ProviderType` (default `http`) + `ConfigJson` (provider config).
  Existing HTTP checks migrate to `ProviderType = http` with `ConfigJson` populated from
  the legacy `StatusCheckUrl` / `ExpectedStatusCode` columns, which stay live and
  authoritative for old read consumers in Phase 1 (no column deprecation — later/explicit).
- `HistoricalStatusData` gains a nullable `MetricsJson` (unused in Phase 1; populated by
  metric-emitting providers from Phase 2a).

## Metrics (Phase 2a, #317)

A provider declares typed `MetricDef`s (`Key`, `Label`, `Unit`, `Kind` = gauge|counter,
optional warn/crit thresholds) on its `Descriptor.MetricDefs`. On each tick it may emit a
flat `{ key: number }` object in `ProbeResult.MetricsJson`; the engine **sanitizes it
against the declared defs** (`MetricsValidator`) before persisting — **only declared,
finite, numeric keys survive** (undeclared/non-numeric/`NaN`/`Infinity` are dropped; an
empty result stays `null`, so an HTTP check still persists `null`). There is **no
unbounded blob and no free-form metric**.

**Retention & query (2a).** Metrics live on `HistoricalStatusData.MetricsJson`, so they
share the **raw-tick window only (≈72 h)** and are pruned with it — there is **no metric
rollup or long-term store in 2a** (that's a later, explicit step, like the day rollups).

Read API:

- `GET /statuscheck/providers` — each descriptor now includes `metrics[]` (the declared
  `MetricDef`s) so a consumer knows how to label/threshold.
- `GET /statuscheck/{id}/metrics?count=N` — `{ statusCheckId, providerType, metricDefs[],
  samples[] }` where each `sample` is `{ timeUtc, values: { key: number } }` from the
  recent raw ticks (ascending by time). Dashboard rendering of this is **Phase 2c**.

`MostRecentState` (the dashboard's up/degraded/down) derives from the stored `FailType`
the provider classified — provider-agnostic, identical to pre-#317 for HTTP, and correct
for non-HTTP providers (whose `HttpStatusCode` is always 0).

## AI / LLM canary provider (`ai`, Phase 2a, #317)

An OpenAI-compatible LLM canary. Config (rendered by the schema-driven dialog): `baseUrl`,
`model`, `apiKey` (**secret**), `prompt`, `expectContains`, optional `maxTokens` /
`ttftThresholdMs` / `minTokensPerSec`. It `POST`s `{baseUrl}/chat/completions` with
`stream:true` (and `stream_options.include_usage`), measures **TTFT** at the first content
token, accumulates content, and computes throughput; it tolerates a non-streaming endpoint
by falling back to a plain completion parse. It has a longer per-probe ceiling
(`Descriptor.ProbeTimeout`, 30s) than HTTP.

Outcomes map onto the existing `FailType` so incidents / alerts / `/api/status` / rollups
are unchanged:

| Condition | `FailType` | State |
|---|---|---|
| transport error / timeout / non-2xx | `Unreachable` | down |
| reachable but `expectContains` not found | `StatusCode` | down |
| content OK but TTFT > threshold or tok/s < floor | `ResponseTime` | degraded |
| otherwise | `NoFail` | up |

Metrics emitted: `ttft_ms`, `tokens_per_sec`, `latency_ms`, `completion_tokens`. The API
key is write-only/masked (the Phase-1 `secret` rule) and never reaches logs, the public
API, incidents, or the dashboard; probe errors are logged by **exception type only**.

## Agent-heartbeat provider (`heartbeat`, Phase 2b, #320)

> **Status: registered** — parked 2026-07-07, re-enabled 2026-12-01 (operator decision,
> [infrastructure-docs#529](https://git.superstatus.io/superstatus.io/infrastructure-docs/issues/529)):
> a public, off-site instance can't probe private hosts, so they report in by pinging out.
> The heartbeat endpoints below are still mapped **only while the provider is registered**
> (`SuperStatus.ApiService/Services/ServiceRegistration.cs`), so un-registering it again
> removes the anonymous ping sink with no other change.

The first **push / dead-man's-switch** provider: instead of SuperStatus probing outward, an
agent / cron job / worker **pings inward** each run, and the check goes **down** when a ping
is overdue. This is the inverse of `http`/`ai` — there is no outbound call.

- **The generic seam extension is one optional field:** `ProbeContext.LastSignalUtc` — the
  UTC of the last inbound ping the engine recorded for this check. Pull providers
  (`http`/`ai`) receive `null`; only the engine knows a check's last signal, so the provider
  stays stateless and never reads app state.
- **Config** (schema-driven dialog): `intervalSeconds` (how often the agent is expected to
  ping) + `graceSeconds` (allowed lateness). The probe is **up** while
  `now − LastSignalUtc ≤ interval + grace`, **down** once overdue, and down until the first
  ping (`LastSignalUtc == null` ⇒ infinitely overdue).
- **Metric:** `seconds_since_heartbeat` (gauge, declared like any Phase-2a metric and kept
  by `MetricsValidator`). Emitted whenever there has been a ping; a "never pinged" age is
  not a number, so no metric is written that tick.

Outcomes map onto the existing `FailType` (incidents / alerts / `/api/status` / rollups
unchanged):

| Condition | `FailType` | State |
|---|---|---|
| ping within `interval + grace` | `NoFail` | up |
| ping within `interval + grace`, sent with `?status=degraded` (#460) | `ResponseTime` | degraded |
| overdue (or never pinged) | `Unreachable` | down |

**Reporting degraded (#460).** An agent that is alive but wants attention (disk filling up,
a non-critical job failing) pings with `?status=degraded` instead of going silent:

```bash
curl -fsS -X POST "https://status.example.com/heartbeat/<token>?status=degraded"
```

The check turns **degraded** and alerts as a warning (`WARNING:` / `STILL DEGRADED:`), not as
`DOWN`. The next plain ping (or `?status=ok`) makes it up again, and an overdue ping is down no
matter what the last one said. Keep withholding the ping for real failures. `status` is
strictly validated at both the public edge and the API sink: absent, `ok` and `degraded` are
accepted; anything else (an empty value, another word, different case, or the parameter
given twice) returns **400** and records nothing, so a misconfigured agent goes down instead
of looking healthy. The flag is written by the same single `UPDATE` as the timestamp
(`StatusCheck.LastHeartbeatDegraded`), and only `ProbeContext.LastSignalDegraded` exposes it
to the provider. No free text from the agent is stored or shown. **The ping owns the signal:**
outcome, enable/pause, token-regenerate and ordinary edit saves go through
`UpdateExceptSignalAndSave`, which never writes `LastHeartbeatUtc` / `LastHeartbeatDegraded`,
so a save from an entity loaded before a ping can't write a stale signal back. Only a
provider change that mints or revokes the heartbeat writes them, and both reset the flag.

### The ping endpoint & token

- On **create** of a `heartbeat` check the service generates an unguessable, URL-safe token
  (128-bit CSPRNG hex) and stamps `LastHeartbeatUtc = now` (so a fresh check has its full
  interval + grace before it can flip down).
- **`GET`/`POST /heartbeat/{token}`** — anonymous, rate-limited, empty-body **204** on a
  match / flat **404** for any unknown or rotated token. The token *is* the credential, so
  there is no user identity; the lookup is a single atomic, partial-unique-indexed timestamp
  `UPDATE` (no entity is materialised, so the token never enters the change tracker). The
  public face is the **Web** app (the API service is internal-only); it forwards to the internal
  sink over a **dedicated, log-free HttpClient** (`SuperStatus.Web/HeartbeatForwarder.cs`,
  `RemoveAllLoggers()`): the default `System.Net.Http.HttpClient.*` loggers write the request
  URI at Information, which would put a replayable credential into application logs.
- **Not covered by the app:** the token is in the URL path, so a reverse proxy's access log —
  and OpenTelemetry HTTP traces, when an exporter is configured — can still record it. Treat
  those as sensitive, or **Regenerate** a token that leaked.
- **Rate limiting.** *Per client at the public edge* (`SuperStatus.Web/HeartbeatRateLimit.cs`):
  30 pings / min per client address (fixed window, no queue, **429** past it), keyed on the
  authentic client address behind the proxy. That fits ~30 agents behind one NAT egress pinging
  once a minute. *At the API* (`SuperStatus.ApiService/ApiRateLimiting.cs`) the ping sink is
  **exempt from the per-address console bucket** — every forwarded ping arrives from the Web app,
  so in that bucket a few NAT egresses would exhaust the console's budget and starve each other
  into false "down" alerts — and instead has its own **concurrency** bound (32 in flight, 64
  queued). The client identity is deliberately not forwarded across the hop: a client-address
  header trusted by the internal API would be spoofable from the container network.
- The token is treated as a **secret**: it never rides the anonymous read VM / public status
  API. The edit dialog fetches it over an **authenticated** path
  (`GET /statuscheck/{id}/heartbeat`) to render the ping URL, and **Regenerate**
  (`POST …/heartbeat/regenerate`) rotates it — the old URL stops working immediately because
  the token is the lookup key.

## Alert severity: warnings vs. outages (#460)

Every sample is **up**, **degraded** or **down**, classified from `FailType` for every provider:
`ResponseTime` (slow http/ai, or a degraded heartbeat) is degraded; `StatusCode` and
`Unreachable` are down. A degraded check alerts as a **warning**, never as `DOWN`:

| Situation | Chat / web push headline | Email subject |
|---|---|---|
| first alert, check degraded | `WARNING: <title>` | `[WARNING] <title>` |
| reminder, check degraded now | `STILL DEGRADED: <title>` ("Degraded for 1d 4h") | `[STILL DEGRADED] <title>` |
| first alert / escalation, check down | `DOWN: <title>` (`OUTAGE:` for the outage-minutes rule) | `[DOWN] <title>` |
| reminder, check down now | `STILL DOWN: <title>` | `[STILL DOWN] <title>` |
| recovery | `Recovered: <title>` | `[RECOVERED] <title>` |

Webhook payloads carry `"severity": "degraded" | "down" | "up"` (recovery = `up`), also as the
`{severity}` template placeholder; the existing `status` field is unchanged.

**Episodes and escalation** (`AlertRules.Decide`). An episode is a run of non-up samples. The
failure threshold counts degraded and down samples alike, and the first alert carries the
current severity. Each linked profile records the **highest severity it handled** in the episode
(`StatusCheckAlertProfile.AlertedSeverity`, fired or throttle-suppressed). The first down sample
after a warning was handled is an **escalation**: one `DOWN` per episode, **not throttled**, so a
throttled or earlier warning can never hold back an outage. Later down → degraded → down flaps
in the same episode don't re-fire. Reminders follow the check's current state, and recovery
fires once as before. Episodes that were in progress before #460 have no recorded severity;
they count as already handled at down, so they never escalate (reminders still say
`STILL DEGRADED` while the check is degraded). Each alert-log row also stores the severity it
was sent with (`AlertDeliveryLog.Severity`), which the admin log doesn't show yet.

The severity is fixed when the alert is decided and travels with the delivery
(`AlertDelivery.Severity` → `NotificationContext.Severity`), so every channel and the #456 retry
word the alert identically.

## Alert timing & delivery (#456)

**When the first alert fires.** A failing check backs off (its interval doubles per failure, up
to an hour), but not before it has alerted: while `ConsecutiveFailures` is below the check's
failure threshold it keeps its base interval, for at most the first **10** failures. The failure
that reaches the threshold is the first to double it. At a base of 60 s:

| Failure threshold | Interval after failure 1, 2, 3, … |
|---|---|
| 0 (off, e.g. outage-minutes only), 1 and 2 | 60, 120, 240, 480, … (as without a threshold) |
| 3 | 60, 60, 120, 240, 480, … |
| 10 | 60 × 9, then 120, 240, … |
| 11 and more | 60 × 10, then 120, 240, … |

The interval counts from a check's completion, so a 60 s check with a 10 s timeout and a
threshold of 3 is **confirmed down within 210 s** (3 × (60 + 10)), plus scheduler lateness.
Delivery comes on top of that.

**How it is delivered** (`SuperStatus.Services/Alerts/AlertDeliveryDispatcher.cs`). An alert, a
reminder and a recovery all go out the same way:

- All channels of all the check's linked profiles are sent to **at once** (8 at a time), each in
  its own DI scope. A slow channel doesn't hold up the others, so a **second channel is the
  fallback**: give a profile two that don't share a failure (e.g. email and a chat webhook).
- An attempt is cancelled after **15 s**. A `Failed` attempt (a timeout included) is **retried
  once**, immediately; `Skipped` (not configured, throttled) never is. The delivery log has one
  row per attempt.
- **Browser push** sends to 16 devices at once with 5 s each. Every device gets its first send
  before any device gets a second one: an attempt that was cut off is retried with the devices it
  didn't reach, also when others already have the alert, and a device that has it is never sent
  it again. Only when every device was tried and none has the alert are the failed ones sent it a
  second time. One device reached across both attempts is a delivered alert (`Fired`); the target
  shows how many were `not reached` so far. Even when every device hangs, **96 devices per
  alert** (48 per attempt) are guaranteed a start, as long as the push client honours its
  cancellation. A longer list continues with the least recently tried devices in the next alert,
  reminder or recovery (kept in memory; a restart starts over in subscription order).
- The retry may duplicate an alert the receiver accepted but acknowledged too late. A duplicate
  beats a lost alert; Matrix drops it by transaction ID.
- An attempt that ignores its cancellation is logged as `Failed` and not retried. Until it ends,
  nothing else is sent to that channel for that check ("earlier send still running"), and after
  8 such sends for any check. At most 64 sends run in the process, pending ones included. A
  restart clears them.
- **If both attempts fail on every channel, that outage gets no further attempt** unless the
  check has reminders, and then only after `max(reminder, throttle)` minutes. Delivery doesn't
  survive a process crash between deciding and sending.

**What it costs.** Delivery is part of the scheduler tick. A check whose channel hangs into both
timeouts takes about 30 s, shared by the `MaxConcurrentChecks` (8) workers: up to 8 checks
alerting in one tick through a dead channel take about 30 s, and every further 8 add 30 s.
Channels over HTTP give up sooner (10 s per attempt).

## Roadmap

| Phase | Scope |
|---|---|
| **1** | Provider seam + HTTP parity (this). Registry, `HttpCheckProvider`, schema-driven edit dialog, migration, probe safety, trust-boundary doc. No new providers/metrics. |
| **2** | AI/LLM canary + agent-heartbeat providers; typed `MetricDefs` + retention/query semantics; dashboard metric rendering. |
| **3** | More built-in providers: TCP port, DNS, TLS cert-expiry, ICMP ping. |
| **4** | Out-of-process plugin protocol (any-language, untrusted-safe, sandboxed). The only tier permitted to run untrusted code. |
