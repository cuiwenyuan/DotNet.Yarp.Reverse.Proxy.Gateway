# Performance Baseline and P0 Optimizations

> This document answers three questions: **how much performance does the gateway itself cost**,
> **which defaults are pure loss**, and **where to look next**.
> All numbers are measured on a single machine (Windows 11 / 16 logical cores / .NET 10.0.303).
> They are meant for **comparison and regression detection** — not for production capacity planning.
> Real bottlenecks are usually the NIC, the backend and TLS handshakes, not loopback numbers.

---

## 1. Method

### 1.1 Why a custom load tester

`wrk` / `bombardier` are not reliably available on Windows Server and cannot run in CI.
Two **zero-NuGet** tools were added (only `FrameworkReference Microsoft.AspNetCore.App`, which keeps
the "two NuGet packages for the whole solution" rule intact):

| Tool | Responsibility | Endpoints |
| --- | --- | --- |
| `tools/GatewayBenchBackend` | Deterministic upstream; removes business logic and backend jitter | `/health`, `/api/echo`, `/api/file`, `/api/stream` |
| `tools/GatewayBench` | Closed-loop load client; reports RPS / P50-P99 / bandwidth / TTFB | — |

The backend pins logging to `Warning` and pre-builds large payloads, so the measurement is not a
measurement of GC and logging.

### 1.2 Three scenarios

| Scenario | Request | Representative load | Metrics |
| --- | --- | --- | --- |
| Small JSON API | `GET /api/echo` (52 bytes) | Typical business API | RPS, P99 |
| Large file | `GET /api/file?bytes=1048576` (1 MB binary) | Attachments / images / static assets | Aggregate MB/s |
| SSE long connection | `GET /api/stream?interval=20&count=50` | Push, progress, log streaming | TTFB, events/s |

### 1.3 Comparison setup

Two runs on the same machine: **direct to backend** (`127.0.0.1:5101`) and **through the gateway**
(`127.0.0.1:8080`). The delta is the gateway's own cost — YARP forwarding plus all governance middleware.
The benchmark config lives in [`scripts/bench.appsettings.json`](../scripts/bench.appsettings.json) and
**raises rate limits and disables caching/circuit breaking**, otherwise you measure governance switches
instead of the proxy path.

Reproduce with:

```powershell
powershell -ExecutionPolicy Bypass -File scripts/benchmark.ps1
```

---

## 2. Baseline

Concurrency 32 (files 8, SSE 20), 15 s per scenario (10 s for files/SSE), 2–3 s warmup, loopback.

| Scenario | Throughput | P50 | P95 | P99 | Bandwidth | TTFB P50 | Errors |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Small JSON · direct | 127,816 req/s | 0.22 ms | 0.39 ms | 1.21 ms | 6.3 MB/s | — | 0 |
| Small JSON · gateway | 33,553 req/s | 0.88 ms | 1.61 ms | 2.28 ms | 1.7 MB/s | — | 0 |
| 1 MB binary · direct | 2,728 req/s | 1.78 ms | 10.5 ms | 19.5 ms | 2,728 MB/s | — | 0 |
| 1 MB binary · gateway | 1,596 req/s | 3.87 ms | 13.2 ms | 23.9 ms | 1,596 MB/s | — | 0 |
| 1 MB text · plain | 1,504 req/s | 4.02 ms | 15.3 ms | 22.2 ms | 1,504 MB/s | — | 0 |
| 1 MB text · gzip | 1,764 req/s | 3.49 ms | 12.5 ms | 21.9 ms | **21.5 MB/s** | — | 0 |
| SSE · direct | 655 events/s | 1,526 ms | 1,533 ms | 1,533 ms | — | 0.54 ms | 0 |
| SSE · gateway | 655 events/s | 1,526 ms | 1,531 ms | 1,532 ms | — | **1.49 ms** | 0 |

### 2.1 Reading the table

1. **Small JSON: the gateway does ~26% of the direct throughput, but P99 only grows by 1.07 ms.**
   The throughput ratio looks dramatic, but "direct" is Kestrel returning a constant while the gateway runs
   ~20 middleware, forwards to a real backend and connects back. **The P99 delta (1.21 → 2.28 ms) is what
   business cares about**: the gateway adds a fixed millisecond-scale cost, not queue amplification.
2. **Large files: 1.6 GB/s through the gateway, 58% of direct.** On loopback the limit is memory copying
   (every byte travels backend → gateway → client twice). On a real 1 GbE/10 GbE link the NIC dominates.
3. **gzip is pure profit: 1/70 of the bytes and slightly higher throughput.** With `Fastest`, DEFLATE costs
   less than moving 1 MB of RAM, so 1,504 → 1,764 req/s while bandwidth drops 1,504 → 21.5 MB/s.
   **Always enable it for compressible content.**
4. **SSE TTFB is 1.49 ms** (0.54 ms direct) and event throughput matches direct exactly (655/s).
   That number used to be **1,526 ms** — see section 3.3.

---

## 3. P0 changes and measured impact

### 3.1 Proxy log body capture now defaults to off

`Gateway:ProxyLogging:LogRequestBody` / `LogResponseBody` used to default to `true`. The cost:

- Request body: `EnableBuffering` + full read + UTF-8 decode + write to log, per request;
- Response body: `MemoryStream` takes over `Response.Body`, so **the whole response lands in memory first**;
- Both write credentials, ID numbers and card numbers into log files.

Measured on the 52-byte JSON scenario (and 52 bytes is already the cheap case):

| Config | Throughput | P99 |
| --- | --- | --- |
| Default (body logging off, after P0) | 33,553 req/s | 2.28 ms |
| `LogRequestBody` + `LogResponseBody` on | 30,237 req/s | 2.55 ms |

**-10%, and the gap grows with response size** (response body logging buffers everything — a 1 MB response
means an extra 1 MB round trip per request). When debugging, enable it per path via `BodyLogRules`
(path substring + status codes) instead of globally.

### 3.2 Response compression now has a minimum size threshold

The framework's `ResponseCompressionOptions` has **only four properties**
(`EnableForHttps`/`Providers`/`MimeTypes`/`ExcludedMimeTypes`) and **no `MinimumBodySize`**
(verified against the public API of `Microsoft.AspNetCore.App.Ref` 10.0.11).
Its semantics are "compress whenever the client accepts gzip", so a 52-byte JSON body becomes a ~100-byte
gzip frame — slower for the client, plus a pointless DEFLATE init/finish per request.

`ThresholdResponseCompressionMiddleware` (pure BCL, equivalent to nginx `gzip_min_length`):

- `Content-Length` known: below threshold → pass through with **zero buffering**; at/above → compress immediately;
- `Content-Length` unknown: buffer until the threshold, or pass through untouched if the body ends first;
- `SendFile`, existing `Content-Encoding`, `Content-Range`, WebSocket upgrades and `text/event-stream` are never intercepted.

Config: `Gateway:Compression` (`Enabled` / `MinimumBodyBytes` / `Level` / `MimeTypes` / `EnableForHttps`).

Measured on 52-byte JSON:

| Threshold | Throughput | Wire bytes | Note |
| --- | --- | --- | --- |
| 1024 (default) | 33,553 req/s | 25.0 MB | small responses skipped |
| 0 (old behaviour) | 34,940 req/s | 25.8 MB | everything compressed |

**Throughput difference is within noise (±5%), but wire bytes are 3% higher.** HTTP headers dominate, so a
compressed tiny body is simply bigger. The real win is "**stop doing pointless work**": one DEFLATE frame
construction saved per request, and 3% fewer useless bytes on the client side.

### 3.3 Surprise finding: the retry middleware buffered every GET response in full

This was not in the original P0 list. The benchmark exposed a **functional defect** that outranks both items above.

To be able to "replay on 502/504 against another node", `RetryMiddleware` collected the **entire response body**
into a `MemoryStream` and only flushed it to the client after `_next` returned — for **every** GET/HEAD/OPTIONS/TRACE,
regardless of status code.

| Scenario | Before | After | Change |
| --- | --- | --- | --- |
| Small JSON throughput | 27,103 req/s | 33,553 req/s | **+24%** |
| 1 MB download throughput | 693 req/s | 1,596 req/s | **+130%** |
| SSE TTFB P50 | **1,526 ms** (whole stream) | 1.49 ms | **streaming restored** |

The SSE row is the serious one: TTFB equal to the whole stream duration means **SSE, progress push and log
streaming through the gateway were not streaming at all**. A 300-second push stream meant 300 seconds of silence.

The fix (`RetryMiddleware` + `PrefixBufferStream`) buffers only when there is something worth retrying, and only a prefix:

1. Downstream **throws** (connect failure/timeout) → nothing was written, retry is free;
2. Status code matches `RetryableStatusCodes` (default 502/504) → buffer ≤64 KB prefix, replayable;
3. Everything else (the vast majority of 200s) → **pass through, zero copy**; once downstream `Flush`es or
   64 KB is exceeded, the request gives up its retry eligibility.

Regression tests are part of the gate (`重试：200 响应边写边到达` / `重试：可重试状态码仍会换节点重放`).

> A related trap that only appears on real Kestrel: `GZipStream.Dispose()` writes the gzip trailer with a
> **synchronous** write into `HttpResponseStream`; on the async pipeline the last 8 bytes are lost and the client
> receives a gzip stream without an end marker — `curl` reports success, the download succeeds, and decompression
> hits EOF. `DisposeAsync()` is required. A regression test with a "no synchronous writes allowed" stream pins this down.

---

## 4. P2: per-request allocation hot spots (first batch measured)

### 4.1 Method

One module at a time, everything else untouched, A/B alternating for two rounds. Scenario is the small JSON
endpoint (52 B, concurrency 32, 15 s): small hot requests amplify "a little allocation per request" best,
while large-file scenarios hide it behind bandwidth.

### 4.2 First candidate: `ProxyLogging`

| Group | Configuration | Throughput (req/s) | P99 (ms) |
| --- | --- | --- | --- |
| A | `ProxyLogging.Enabled=true` + `LogLevel=Information` | 32,960 / 29,808 / 31,937 | 2.42 / 2.52 / 2.43 |
| B | `ProxyLogging.Enabled=false` | 37,968 / 38,642 / 36,719 | 2.11 / 2.07 / 2.20 |
| C | after the fix: `Enabled=true` + `LogLevel=Warning` | 36,491 / 39,357 | 2.17 / 2.07 |

- **A vs B: ~20% throughput, 0.3 ms P99.** Measured with metadata-only logging (bodies off), so the cost is
  not body copying — it is "build a full line per request and write it out".
- **1 MB file scenario differs by 1% (1570 vs 1585 req/s)**, within noise: at that size the bottleneck is
  memory copy and socket writes. This hot spot only affects small-packet/high-rate traffic.

### 4.3 Root cause: the configured level was never applied

Two findings, both "config looks right, behaviour is not":

1. **NewLife's `XTrace` does not read `Microsoft.Extensions.Logging` configuration.** Writing
   `Logging:LogLevel:Default=Warning` had **no effect** on the gateway's own logs (ProxyLogging /
   NginxAccessLog); they kept emitting at Info. So the Warning setting was purely decorative.
2. **Those logs go to `TextFileLog`, not the console** — under `<current dir name>Log/` at the time
   (a directory named `gateway` yielded `gatewayLog/`), rolling every 10 MB. Benchmarking produced
   **873 MB across 88 shards**. NewLife defaults to `LogFileBackups=200`, i.e. a **≈2 GB cap** (oldest
   deleted first), so it does not grow without bound — but that is a steady state of a permanently full
   2 GB on a box that only proxies traffic. (The repo now ships `Config/Core.config` with an explicit
   `LogPath` of `Log`, so the location no longer drifts with the directory name.)

So the 20% bought one string concatenation plus one file write per request.

### 4.4 The fix

No feature changes, no turning logging off — just make configuration effective and stop doing useless work:

| Change | Detail |
| --- | --- |
| Zero-cost short circuit | `Invoke` first asks "will Info actually be emitted?" If not, pass through: no `Stopwatch`, no string building, no touching the response stream |
| Allocation-free timing | `Stopwatch.StartNew()` (one object per request) → `Stopwatch.GetTimestamp()` delta |
| Drop the double prefix | `EmitLog` already writes `[req=xxx]`; `GatewayLogger.Info` added it again — write to `XTrace` directly |
| `StringBuilder` pre-sizing | default capacity 16 resized 4–5 times; start at 256 |

After the fix group C matches group B (39,357 vs 38,642): **"ProxyLogging on at Warn level" now costs the
same as turning it off**. Regression test: `代理日志：被过滤时零成本透传`.

> ⚠️ The default `LogLevel` is still `Information`: keep it for per-request detail (logs go to disk at Info),
> or set `LogLevel` in `Config/Core.config` to `Warn` and ProxyLogging becomes free automatically.
> For long-term access logging prefer `Gateway:NginxAccessLog` (it has a `RetainedFiles` cap) over ProxyLogging.

### 4.5 Follow-up: merging the two log pipelines (implemented)

The fix in 4.4 stopped the bleeding but left the structural issue: the process still had two global
singletons (`ILoggerFactory` and `XTrace`), two configs and two formats, with unrelated providers and
stack traces. The end state is a one-way bridge:

- right after `Build`, `XTrace.Log` is replaced by `XTraceLoggerAdapter` (a subclass of NewLife's `Logger`),
  so gateway logs flow straight into `ILoggerFactory` and share providers with YARP/Kestrel;
- **the level still comes from NewLife's own config** (`LogLevel` in `Config/Core.config`): `Logger.Level`
  already defaults to `Setting.Current.LogLevel`, so nothing should push it back from appsettings —
  one level, one place to change it;
- the host only adds one thing: registers that level as the threshold for the `Gateway` category
  (`AddFilter("Gateway", level)`). Without it the framework default `Logging:LogLevel:Default` drops the
  already-approved logs a second time;
- `NewLifeFileLoggerProvider` is new: after unification the default providers are only Console/Debug, so a
  service or IIS deployment would keep no log at all. The file sink writes through `TextFileLog`, so
  rotation and retention still come from `Core.config`.

End-to-end check (not a load test): with `Default` set to `Warning` in `appsettings`, `[Gateway] PROXY`
lines still appear (proving Core.config wins); setting `LogLevel` to `Warn` in `Core.config` zeroes gateway
logs while `[Yarp]` lines are unaffected and requests still return 200. Startup diagnostics fall back to
the console when the level filters them out, so tuning for throughput never hides the troubleshooting trail.

### 4.6 Second batch: three hot-path micro-optimizations (no measurable throughput change)

The remaining candidates after the first batch are all "one small allocation per request" class. Same approach: change only the ones that need no external behavior change, then run an interleaved A/B against the previous build.

| Change | Before | After |
| --- | --- | --- |
| Rate-limit bucket key | `RemoteIpAddress.ToString()` per request (string allocation + string hash) | `IPAddress` used directly as the `ConcurrentDictionary` key (own `Equals`/`GetHashCode`, no allocation) |
| Token bucket clock | `DateTime.UtcNow.Ticks` (twice per request) | `Environment.TickCount64` (monotonic ms, cheaper call) |
| Status-code counting | `ConcurrentDictionary<int,long>.AddOrUpdate` (bucket lock + delegate) | fixed `long[600]` array with `Interlocked.Increment`, out-of-range goes to `other` |
| `X-Rate-Limit-Limit` | `int.ToString()` per request | pre-formatted once per config generation |

**Interleaved A/B** (alternating the two publishes, one base run then one opt run, 3 rounds, same backend, same config):

| Round | Baseline RPS | Optimized RPS |
| --- | --- | --- |
| 1 | 37,547 | 32,289 |
| 2 | 31,911 | 32,670 |
| 3 | 32,269 | 32,552 |

Dropping round 1 (a first-process-start outlier): baseline 32,090 → optimized 32,611 (**+1.6%**), P99 **2.49 ms** on both sides, and the direction is not stable.

**Conclusion: at 32 concurrent connections these three changes show no trustworthy gain. They are kept as "more correct mechanics", not as "faster".**

- The monotonic clock removes a real hazard: an NTP correction that steps `DateTime.UtcNow` backwards degrades into "no tokens refilled for a long time" (false rate limiting); a forward jump can fill the bucket instantly.
- The array counter removes one dictionary lock per request; that could matter only at higher core counts (this machine has 16 cores and cannot push it).
- One fewer string allocation reduces GC pressure by an amount that is lost in the noise at 33k rps.

### 4.7 One lesson about measurement

Single-run A/B lies. Five consecutive runs of the same build swung the gateway between **30.9k and 33.0k** RPS, and the direct backend swung even more (**111k–146k**, ±13%). That is more than enough to misreport a ±5% change as a big win or a big regression — the first "5% slower after optimizing" reading in this second batch was pure noise.

What works: **alternate base/opt inside the same session** ([`scripts/ab-benchmark.ps1`](../scripts/ab-benchmark.ps1)), restart the gateway between rounds, treat round 1 as warm-up, and read a three-round trend instead of a single number. Always keep the direct numbers as a control: if direct also drops, it is the machine, not the code.

### 4.8 Candidates deliberately dropped

| Candidate | Why we stopped |
| --- | --- |
| `SecurityHeadersMiddleware` 5 × `SetIfAbsent` | Constant headers; 5 dictionary lookups show no measurable difference at 33k rps, and caching `StringValues` costs more complexity than it buys |
| `NginxAccessLogMiddleware` timezone math | Off by default and not on the pipeline when off — no residual cost |
| Further dissecting governance middleware | Per-middleware cost is now below measurement precision (±3%); going further needs a micro-benchmark (e.g. BenchmarkDotNet), which the two-NuGet constraint forbids |

---

## 5. Soak test: 40 minutes and 4 hours measured

Sprint benchmarks measure throughput; only long runs expose leaks. Every scenario above is a 15 s sprint, while the gateway holds several reservoirs — per-IP rate-limit buckets, circuit buckets, the response cache, log sharding — that only show up over time.

Tooling: `scripts/soak.ps1` + `scripts/soak.appsettings.json` (default 45 min, two phases, sample every 5 min; this run used 40 min, sampling every 2 min).

### 5.1 How the reservoirs are forced open

Plain load does not work: one client means one IP and one URL, so the cache always hits and there is exactly one bucket. Two forging switches were added to the load client:

| Switch | Effect |
| --- | --- |
| `--xff-pool 20000` | Forges `X-Forwarded-For` per request across 20,000 client IPs (the gateway only trusts XFF from loopback). The bucket map necessarily saturates and the eviction path runs |
| `--query-pool 12000` | Appends a cycling `k` query parameter, creating 12,000 cache keys, far above `MaxCacheEntries=2000`, forcing continuous eviction |

On the config side (`soak.appsettings.json`) both pools are sized to overflow: `MaxIpBuckets=10000` (below the XFF pool), `BucketIdleMinutes=1` (the 30 min default means "never evict" in any realistic soak), `Cache.MaxCacheEntries=2000` (below the query pool).

**Two-phase load** is the key trick: phase 2 switches to a **disjoint** IP range (`--xff-base`), so every phase-1 bucket goes cold and eviction finally has something to delete.

### 5.2 Results

| Metric | Steady-state range | Verdict |
| --- | --- | --- |
| Working set | 110.4 – 118.9 MB (mean 115.2) | Slightly lower at the end, **no growth trend** |
| Private bytes | 60.3 – 69.2 MB | Same |
| Handle count | 2948 – 3055 (mean 2994) | Oscillates, **no monotonic rise** (the +87 end-to-end delta is the oscillation band, not a leak) |
| Thread count | 85 – 104 | Normal thread-pool scaling |
| Rate-limit buckets | peak 10000 (= `MaxIpBuckets`) | Strictly bounded |
| Bucket eviction | **10000** evicted during phase 2 | **Idle eviction works** |
| Throughput | plateau 8.8k–9.4k req/s, −5.6% overall | No sustained decay (the early 8 min drop is the cache settling into steady-state eviction; it then holds flat) |

Two reading pitfalls, both discovered here:

1. **Bucket count alone cannot prove eviction.** Once the map is full, a new IP triggers eviction and immediately takes the freed slot, so the count sits at 10000 — which looks like "no reclamation", while in reality it is "delete one, insert one". A monotonic counter `gateway_ratelimit_buckets_evicted_total` was added for this; only when it grows is eviction real (it grew by 10000 in phase 2).
2. **`MaxIpBuckets` is an approximate cap**: the implementation checks the count and then inserts, so under concurrency it can overshoot by a few (10002 was observed once). Expected, not a bug.

### 5.3 Four-hour rerun (night of 2026-12-01)

Forty minutes only rules out obvious leaks. This run took `-DurationMinutes 240` to completion: two 120-minute phases, sampled every 5 minutes — 49 points and roughly **195 million requests**, with zero failures in both phases.

| Metric | Steady first → last | Linear slope | Verdict |
| --- | --- | --- | --- |
| Working set | 112.91 → 119.36 MB | +1.68 MB/h | Oscillates within 109.3–126.6 MB, far below the ±20 MB/h bar |
| Private bytes | 62.72 → 77.49 MB | +3.85 MB/h | Hourly slopes +6.01 → +4.20 → **−2.56** → +2.05 MB/h: up and down, so GC heap drift rather than a monotonic leak |
| Handles | 2968 → 2994 | +6.77/h | 2929–3114 throughout, plateau after hour 1 |
| Threads | 93 → 88 | −1.3/h | Normal thread-pool scaling |
| Throughput | 12,769 → 14,317 req/s | — | Phase 2 is 12% higher, inside the established ±13% single-run noise — **not** claimed as an improvement |
| Buckets | peak 10,002 (cap 10,000) | — | Approximate cap, overshoot on the order of concurrency; expected |
| Idle eviction | 10,001 buckets in phase 2 | — | Counter rises monotonically (zero regressions across 49 samples) |
| Cache | 31.3M hits / 2.17M stores (93.5% hit rate) | — | 2,000-entry LRU continuously evicting |
| Log directory | 0 MB | — | At Warn, four hours barely write anything; the 2 GB cap was never stressed |

**Reading pitfalls**:

1. **Private bytes +3.85 MB/h is not a leak.** Hourly segment slopes alternate sign and the 14.77 MB end-to-end gain comes with only 6.45 MB more working set. A true per-request leak would be monotonic over 195 million requests. GC retained heap drifting with allocation patterns is expected — **judging by the end-to-end delta alone misleads**.
2. **Eviction is only visible in the cumulative counter.** Bucket count sits at 10,000–10,002 the whole time, showing nothing; `gateway_ratelimit_buckets_evicted_total` climbing to 10,001 is what proves old buckets were deleted after the IP switch.
3. The 12% phase-2 throughput gap is within known single-run noise, not an optimization.

**Conclusion**: no memory, handle or thread leak over four hours / 195 million requests, buckets strictly bounded with working eviction, and no throughput decay. At the time, eight-hour scale, the SCM service shape and `Metrics.IncludePathLabels=true` were still uncovered (the last one was measured in 5.5).

### 5.4 Not covered here

- **Duration**: 40 minutes (5.2) plus 4 hours (5.3). Eight hours is still uncovered; the claim is "no observable leak within four hours", not "leak-free forever".
- **TLS / HTTP/2**: this run was plain-text h1; encryption and multiplexing are measured separately in section 6.
- **`Metrics.IncludePathLabels=true`**: the path-label cardinality issue was measured and fixed in 5.5.
- **Service shape**: console run, not an SCM service account.

To extend to eight hours, raise `-DurationMinutes` to 480; the script needs no changes.

### 5.5 Path-label cardinality: a real unbounded accumulator (2026-12-02)

With `Metrics.IncludePathLabels=true`, `GatewayMetrics._pathCounts` accumulates counts keyed by the
**first URL segment**. Scanners, random tokens and multi-tenant prefixes can make that segment vary
without limit — this was the last accumulator that was unbounded by design.
`scripts/pathlabels-benchmark.ps1` with `--path-pool 1000000` generates one million distinct prefixes
at concurrency 24. All responses are 404 (random prefixes match no route) by design: metrics are
recorded in the middleware's finally block, independent of status code.

**Before the fix** (60 minutes, 68,578,242 requests):

| Time | Labels | Gateway WS | Private bytes | `/metrics` size | Scrape time |
| --- | --- | --- | --- | --- | --- |
| 0 min | 0 | 71.56 MB | 29.29 MB | 0.01 MB | 55 ms |
| 4 min | 366,059 | 141.5 MB | 96.27 MB | 15.5 MB | 1,160,729 ms |
| 25 min | 1,000,000 | 229.17 MB | 184.83 MB | 42.84 MB | 168,595 ms |
| 58 min | 1,000,000 | 642.26 MB | 599.32 MB | 42.84 MB | 112,589 ms |

There was no cap and no eviction. At one million labels, `/metrics` emitted **42.84 MB** and took
**150 seconds** to scrape — no Prometheus scraper could meet a deadline on that, and every scrape
allocated tens of MB transiently. Working set kept rising from 229 MB to 642 MB after the label count
plateaued; that part cannot be attributed solely to the label table (the count stopped growing) and is
more likely GC heap drift from 19k req/s allocations plus a 43 MB serialization every two minutes.
The unbounded table and scrape cost stand on their own without that memory attribution.

**Fix**: follow the existing `MaxIpBuckets` pattern with `Gateway:Metrics:MaxPathLabels` (default
**1000**). Past the cap, new prefixes go to `path="other"` — totals are preserved, only the breakdown
is lost, the same treatment as out-of-range status codes. Two metrics were added:
`gateway_metrics_path_labels` (current label count, so sampling never has to pull the full text) and
`gateway_metrics_path_labels_overflow_total` (cumulative requests attributed to `other`, proving that
nothing was dropped).

**After the fix** (cap 1000, the same one-million-prefix pool, 12 minutes, 14,075,032 requests):

| Metric | Before (peak) | After (steady) |
| --- | --- | --- |
| Labels | 1,000,000 and still growing | **1,002** (1000 + other + concurrency slack), flat throughout |
| `/metrics` size | 42.84 MB | **0.07 MB** |
| Scrape time | 150,000 ms (peak 1,160,729 ms) | **~300 ms** |
| Gateway WS | 229 → 642 MB after plateau | 83.85 → 87.61 MB, no trend |
| Routed to `other` | no such mechanism | 14,103,554 calls (~99.9%), totals intact |

Twelve minutes is too short to judge a handle trend (1770 → 1838), but the bounded table and the
scrape cost are verified. Test gate #45 pins the cap, the overflow counter, total preservation, and
continued per-path counting for labels already in the table.

---

## 6. TLS and HTTP/2: encryption cost and multiplexing (2026-12-01)

Script: `scripts/tls-benchmark.ps1`. Two methodological differences from the earlier sections, both so that
nothing else gets charged to TLS:

- **Plain-text and TLS endpoints live in the same process.** Same code, same config, same thread pool; the
  only variable is the client-side protocol.
- **The Windows service host** (`Gateway.Service`) is used rather than the web host: only the service host
  consumes `Gateway:Tls` (`ownsTransport=true`); the web host leaves TLS to IIS. This also exercises the
  path that does not sit behind IIS.

The certificate is generated on the fly (self-signed pfx, password passed via `${GW_PFX_PASSWORD}`, removed
from the store afterwards). The client uses `--insecure` — **only chain validation is skipped; the handshake
and symmetric crypto still run**, so the measured cost is real.

### 6.1 Results

16 logical cores / 32 connections (8 for the file case) / 15 s each / 3 rounds, first round dropped,
even rounds reversed.

| Scenario | HTTP | Conns | req/s | P50 ms | P99 ms | MB/s | Gateway CPU |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Direct to backend (baseline) | 1.1 | 32 | 118,662 | 0.24 | 1.33 | 5.9 | — |
| Gateway · plain | 1.1 | 32 | 37,399 | 0.78 | 2.12 | 1.8 | 44.4% |
| Gateway · TLS | 1.1 | 32 | 32,801 | 0.89 | 2.45 | 1.6 | 44.5% |
| Gateway · TLS | **2.0** | 32 | 36,823 | 0.78 | 2.21 | 1.8 | 45.2% |
| Gateway · TLS | **2.0** | **1** | 36,528 | 0.78 | 2.27 | 1.8 | 44.8% |
| Gateway · TLS (1 MB file) | 1.1 | 8 | 1,306 | 5.35 | 22.39 | **1,306** | 45.2% |

### 6.2 Four conclusions

1. **TLS really costs 12.3% throughput and +0.33 ms P99 — while CPU barely moves (44.4% → 44.5%).**
   With AES-NI, symmetric crypto is cheap; the cost sits in record-layer framing and the extra copy.
   "HTTPS burns CPU" is not true at this scale. What actually deserves attention is **new connections per
   second** (full handshakes), not steady-state throughput.
2. **HTTP/2 largely wins the loss back**: 36,823 vs 37,399 plain — **98.5%** of plain text, with P99
   0.24 ms *lower* than TLS on h1.1. ALPN plus HPACK neutralises the encryption overhead.
3. **Single-connection multiplexing is the most practically useful finding**: one TCP connection carrying
   32 concurrent streams reaches 36,528, versus 36,823 for 32 connections (0.8% apart). Connection count is
   no longer a throughput precondition — on both the client→gateway and gateway→upstream sides, connections
   and ports can be cut dramatically.
4. **Bulk transfer is not held back by TLS**: 8 × 1 MB reached 1,306 MB/s at 45.2% CPU, the same order as
   the JSON case. TLS is not the bandwidth bottleneck.

> **Reading the CPU column**: every gateway row sits at 44–45% (≈7 of 16 cores). That does **not** mean the
> gateway is saturated; it is the inherent ceiling of a 32-worker closed loop (0.78 ms per request × 32 ≈ 41k
> req/s). Finding the real ceiling needs more concurrency. The purpose here is a protocol-stack comparison,
> not a throughput maximum.

### 6.3 Two traps that produce wrong conclusions

1. **`--http2` silently downgrading.** `HttpRequestMessage.Version` defaults to `1.1` (non-null) and
   overrides `HttpClient.DefaultRequestVersion` — setting the version only on the client makes `--http2`
   run as 1.1 and then label 1.1 numbers as HTTP/2. It now sets `Version` plus `RequestVersionExact` per
   request (failing loudly when h2 cannot be negotiated) and records the negotiated version in the result's
   `httpVersion` field — **check that column before trusting any row**.
2. **Ordering effects.** The first version reported "TLS is 27% faster than plain text", which is nonsense.
   The direct run had just pushed the backend to 118k req/s; the plain-text gateway run inherited a
   just-saturated backend, while the TLS runs came later with a cooled backend. Reversing even-numbered
   rounds made the numbers self-consistent immediately (TLS −12.3%). This is the same family as the lesson
   in 4.7 — **not only random noise, but systematic position bias**.

---

## 7. WebSocket: bidirectional long-lived connections (2026-12-01)

Script: `scripts/ws-benchmark.ps1`. SSE only proved "server pushes one way", while WebSocket uses the
HTTP/1.1 upgrade path (`GET` + `Upgrade: websocket` + `101 Switching Protocols`); after the 101 the
response body becomes a bidirectional byte stream. That is a different code path from a normal request and
byte-stream benchmarks cannot reach it. The backend gained a `/ws` echo endpoint (echo whatever arrives,
parse nothing) and the client gained `--mode ws`.

### 7.1 Results

16 logical cores / 64-byte text frames / 15 s per group / 2 rounds, first round dropped, even rounds reversed.

| Scenario | Connections | msg/s | RTT P50 ms | RTT P99 ms | Handshakes/s | Handshake P50 ms | Gateway CPU |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Direct backend | 32 | 59,423 | 0.51 | 1.32 | — | — | — |
| Gateway | 32 | 27,965 | 1.09 | 2.19 | — | — | 21.0% |
| Gateway (reconnect per message) | 32 | — | 2.51 | 7.07 | **1,725** | 11.4 | 21.5% |
| Direct backend | 256 | 63,186 | 3.92 | 8.75 | — | — | — |
| Gateway | 256 | 32,453 | 7.60 | 13.87 | — | — | 22.1% |

Per-connection memory (fresh gateway process per group, connections paced at 5 msg/s):

| Connections | msg/s | Gateway peak memory | Peak handles |
| --- | --- | --- | --- |
| 32 | 149 | 93.0 MB | 909 |
| 1,000 | 4,245 | 136.3 MB | 2,862 |

### 7.2 Four conclusions

1. **The upgrade path works unchanged behind the gateway**: RTT P99 is 2.19 ms versus 2.12 ms for plain
   HTTP — same order, so the gateway adds no queueing to bidirectional frames. Each message costs
   **0.59 ms** extra (P50 0.51 → 1.09), the same order as the fixed cost of an HTTP request.
2. **A handshake costs an order of magnitude more than a message**: 1,725 conn/s at P50 11.4 ms. That is
   inevitable (TCP connect + HTTP upgrade + 101 response + two WebSocket state machines on both sides),
   but it is the cost line for a chat-style **reconnect storm** — network flaps, server restarts and
   clients coming online in bulk all hit this path.
3. **About 46 KB and 2 handles per connection**: 1,000 long-lived connections cost ~43 MB of peak memory
   and 1,953 extra handles. Extrapolating, 10,000 connections ≈ 450 MB — the first real number for
   sizing a machine.
4. **The gateway is not the bottleneck; the harness saturates first**: at 256 connections even the direct
   run only reaches 63,186 msg/s (59,423 at 32 connections), an order of magnitude below the theoretical
   connections / RTT ≈ 250k, which means one client process plus one backend process hit the ceiling first.
   So these figures are **ratios (gateway ≈ 47–51% of direct)**, not an absolute ceiling; measuring that
   requires multiple client processes or heavier payloads. Reading "32k at 256 connections" as the
   gateway's limit would be wrong.

### 7.3 Three observability traps

1. **A non-stripped route prefix returns 404 and looks like "the gateway does not support WebSocket".**
   The benchmark `bench.appsettings.json` deliberately does not apply `PathRemovePrefix` on `api-route`
   (the backend's own endpoints carry the `/api` prefix), so the gateway forwards `/api/ws` while the
   backend only serves `/ws`. The tell is the YARP `Proxying to http://...` log line — read it instead of
   guessing from the 404.
2. **Peak working set is a high-water mark, not current usage.** The first version measured 32 and 400
   connections on the same gateway process and read 139 MB both times, producing an absurd
   "−0.4 KB per connection". Each group needs **a fresh gateway process**.
3. **At full speed, memory is dominated by in-flight buffers.** 200 unpaced connections gave
   247 KB/connection; paced at 5 msg/s the same shape gives 46 KB. The former measures buffers, the latter
   measures connection state. Pacing is mandatory when measuring per-connection cost.

> One thing worth recording: the gateway **proxies WebSocket without an explicit `UseWebSockets()`**
> (YARP's `MapReverseProxy` handles the upgrade internally). The real risk is not a missing middleware but
> **some middleware taking over the response body after the 101** — compression, retry and body logging all
> do exactly that. A test now pins that contract (see the test gate, 44 cases).

---

## 8. gRPC: hand-written stub, h2 multiplexing and trailers (2026-12-01)

### 8.1 Why hand-written instead of `Grpc.AspNetCore`

The hard constraint is "at most two NuGet packages in the whole solution". What a reverse proxy must
actually prove for gRPC is only three things: `application/grpc` length-prefixed frames, HTTP/2 stream
multiplexing, and **the `grpc-status` response trailer** — all in the BCL. The backend and the client
therefore each carry a minimal, independent implementation (`tools/GatewayBenchBackend/GrpcStub.cs` and
`tools/GatewayBench/Grpc.cs`). Payloads use real protobuf (`Echo { string text = 1; int32 seq = 2; }`),
frames use "1 compressed flag byte + 4-byte big-endian length", and completion status lives in a real
trailer. The two implementations are **deliberately separate**: if one encodes wrongly and the other
decodes the same way, the error would validate itself; independent code lets a payload mutated by the
proxy become visible.

Pass/fail is a hard contract: a call counts only if ① h2 was negotiated ② HTTP 200 ③ message count and
sequence numbers are right ④ `grpc-status` equals the expectation (0 for success, 5 for the Fail case).
A missing trailer is a failure.

### 8.2 Configuration prerequisites (also real deployment advice)

- The upstream cluster must set `HttpRequest.Version=2` and `HttpRequest.VersionPolicy=RequestVersionExact`.
  Without them YARP forwards over HTTP/1.1 and an h2c upstream rejects the request — see
  `scripts/grpc.appsettings.json`.
- The plaintext ingress endpoint must set `Protocols=Http2`. Cleartext has no ALPN, so Kestrel's default
  `Http1AndHttp2` degrades to HTTP/1.1; only an explicit `Http2` enables h2c prior knowledge (equivalent
  to nginx `listen 8080 http2`). `Protocols` was added to `Gateway:Tls.Endpoints[]` for this, together
  with startup validation and tests (44 cases in the gate).
- Port 8080 serves h2c (gRPC) only; 8081 keeps HTTP/1.1 for `/health`, `/metrics`, `/admin/status`.
  One cleartext port cannot serve h2c and HTTP/1.1 at the same time — without ALPN there is no basis
  for per-connection negotiation.

### 8.3 Measured results (`scripts/grpc-benchmark.ps1`, 2 rounds, first discarded, even rounds reversed)

| Scenario | Concurrency | Calls/s | Messages/s | P50 ms | P99 ms | Reply MB/s | grpc-status |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Direct backend (h2c) | 32 | 102,813 | 102,813 | 0.222 | 1.749 | 6.7 | 0 |
| Via gateway, unary | 32 | 35,835 | 35,835 | 0.779 | 2.425 | 2.3 | 0 |
| Via gateway, unary (32 streams, 1 connection) | 32 | 34,989 | 34,989 | 0.787 | 2.570 | 2.3 | 0 |
| Via gateway, server stream (10 messages) | 32 | 32,861 | 328,614 | 0.832 | 2.708 | 21.3 | 0 |
| Via gateway, bidi stream (10 messages) | 32 | 16,647 | 166,465 | 1.692 | 4.336 | 10.8 | 0 |
| Via gateway, 1 MB message | 8 | 243 | 243 | 29.994 | 83.602 | 243.1 | 0 |
| Via gateway, error path (trailers-only) | 32 | 35,352 | 0 | 0.810 | 2.380 | 0 | 5 |

- **Unary**: the gateway delivers **34.9%** of direct throughput and adds **0.557 ms** P50
  (0.222 → 0.779) — the same order as WebSocket's 0.59 ms/message and plain HTTP's ~1 ms fixed cost,
  not a new gRPC-specific bottleneck.
- **Multiplexing**: at the same concurrency of 32, using **one h2 client connection** achieves **97.6%**
  of the 32-connection throughput, with close P99 (2.57 vs 2.43 ms). Connection count no
  longer determines throughput, consistent with the TLS/HTTP2 round.
- **Streaming is not buffered**: server streaming reaches 329k msg/s at 0.83 ms P50, bidi 166k msg/s
  at 1.69 ms — both in the same league as unary. If any middleware accumulated a whole RPC before
  forwarding, P50 would jump by an order of magnitude.
- **1 MB messages**: 243.1 MB/s, P99 84 ms; h2 flow control and copies behave, gateway CPU ~23% and
  peak working set 160 MB — large messages do not inflate memory.
- **Error path**: a trailers-only `NOT_FOUND(5)` arrives unchanged; zero missing trailers and zero
  status mismatches across all scenarios, and successful calls read `grpc-status` **from a real trailer**
  (zero reads from ordinary headers). YARP does forward response trailers and no governance middleware
  swallows them.
- The two rounds differ slightly (direct 105k → 103k), consistent with the established ±13% single-run
  noise; never treat round-to-round deltas as optimization gains.

### 8.4 Pitfall: `ENHANCE_YOUR_CALM` and the "200 with empty body"

The first run produced 0.03%–0.09% of calls returning **HTTP 200 with an empty body and no trailer**; the
gateway log showed `HTTP/2 error code 'ENHANCE_YOUR_CALM' (0xb)`. The cause was not the gateway: the stub
read exactly one frame and then responded without draining the request stream to EOF. The proxy's
cleanup `RST_STREAM` was counted by Kestrel as client cancellation; past its threshold Kestrel started
rejecting new streams with `ENHANCE_YOUR_CALM`. The fix is explicit EOF-draining in the stub before
replying. Worth recording separately: **a benchmark that treats "HTTP 200" as success would hide this
entirely as high throughput**; only the "must carry grpc-status" assertion caught it.

---

## 9. Feature-path old/new A/B and a 30-minute short soak (2026-12-15)

`bench.appsettings.json` disables `Cache`, `Jwt`, `Waf` and `NginxAccessLog` to isolate variables, so earlier A/B runs never exercised the rewritten bypass capture stream, JWT key cache, WAF backtracking matcher or batched access-log writer. New script `scripts/feature-ab.ps1`: old build is `eb6b69b` (before the fixes), new build is the current tree; each scenario enables only the target feature and otherwise keeps the bench config identical; old/new gateways restart alternately each round, even rounds run reversed, round 1 is discarded. `GatewayBench` gained `--jwt-secret` / `--jwt-rs256-key` signing and `--gen-rsa-keypair` (pure BCL, no new dependency).

**Measurement-environment warning**: during this 60+ minute session the host drifted by several times (direct backend fell from 127k to 35k; the control group swung between 24.7k and 36.9k in single rounds). Wall-clock throughput is therefore only trustworthy when the effect is far above noise or from adjacent paired runs; for JWT/WAF/access-log we also recorded gateway process `CPU µs/req` (includes the 2s warm-up, so absolute values are high, but both builds use the same definition) as a cross-check less affected by host preemption. Cache conclusions point the same way in both the early stable window and later reruns.

| Scenario | Old `eb6b69b` | New (HEAD) | Reading |
|---|---|---|---|
| control (all features off) | 31,918 req/s (stable round) | 32,297 (+1.2%) | within noise |
| cache-hit small JSON | 88,514 req/s, P50 0.32 ms | 87,419 (−1.2%), P50 0.32 ms | flat; cache hits bypass YARP, hence much faster than control |
| cache-miss-stream uncacheable small JSON | 31,817 req/s | 31,969 (+0.5%) | flat; buffering a 52 B response is invisible |
| cache-file-stream uncacheable 1 MB | 705 req/s, P50 8.81 ms, P99 34.2 ms | **1,494 (+111.9%)**, P50 4.07 ms, P99 23.6 ms | old buffered the whole 1 MB in a MemoryStream and copied it again; new streams straight through without capturing |
| cache-sse SSE (20 concurrency) | TTFB P50 **1,529.77 ms** (≈ whole stream) | **1.58 ms** | old held the whole stream before sending; new streams immediately — three orders of magnitude on first byte |
| jwt-hs256 | 28,009 req/s (stable round); CPU 675.3 µs/req | 28,761 (+2.7%); CPU 601.3 (−10.9%) | after subtracting control's 8.6%, JWT-specific CPU 143.7→115.3 µs/req (≈ −20%); wall-clock gain within noise |
| jwt-rs256 | 21,903 req/s (r1); CPU 804.5 µs/req | 24,941 (+13.9%); CPU 722.7 (−10.2%) | after subtracting control, JWT-specific CPU 272.9→236.7 µs/req (−13%); roughly +10–14% throughput, **not multiples** |
| waf default exemptions + URL scan | 11,617 req/s; CPU 635.2 µs/req | 12,061 (+3.8%); CPU 596.5 (−6.1%) | inside control noise (WAF-specific CPU after subtraction 104→110 µs/req); value is mechanism (no per-request regex/allocations), not measurable throughput |
| access-log | 13–20% slower across 5 paired rounds; CPU 669.2 µs/req | paired control; CPU 583.4 (−12.8%) | after subtracting control, logging-specific CPU 137.6→97.4 µs/req (−29%); old flushed under the lock on every line once the file exceeded 64 KB |

Three takeaways:

1. **The only order-of-magnitude difference is streaming broken by cache-on GETs in the old build** — SSE first byte 1530 ms→1.6 ms, 1 MB download +112%. That is a defect fix, not a general throughput optimization; it also explains why "cache enabled by default + ordinary GET" wrecked every streaming response and large download.
2. **JWT and access-log fixes are real but moderate** (cached RSA/HMAC material, cached PEM key, batched flush eliminate per-request RSA import, HMAC object allocation and in-lock disk I/O): roughly +10–20% throughput or −20–30% CPU/request, two orders of magnitude away from "10×".
3. **The WAF exemption regex construction was indeed per-request waste**, but its absolute cost is <2 µs and invisible at 32 concurrency; the fix is kept for ReDoS-safety and zero allocation. Cache hit/miss overhead on small JSON matches the old build (extra Host/Accept-Encoding key fields and unpacked metadata are buried in noise).

### 9.1 30-minute short soak (existing `soak.appsettings.json`)

Command: `powershell -ExecutionPolicy Bypass -File scripts/soak.ps1 -DurationMinutes 30 -SampleSeconds 120`. Two 15-minute phases, sampled every 2 minutes (16 points); workload uses 20,000 forged XFF IPs and 12,000 query keys with cache enabled, `MaxIpBuckets=10000`, `BucketIdleMinutes=1`.

| Metric | This 30-minute run | Reading |
|---|---|---|
| Requests / failures | 24,764,010 / **0** | Phase throughput 14,046 → 14,374 req/s (+2.3%), no decay (host was contended; absolute value ≈43% of normal) |
| Rate-limit buckets | peak 10,000 (= cap); 10,000 evicted in phase 2 | bounded; idle eviction counter grows after the IP-range switch |
| Cache | hits 4,205,647 / stores 161,851 (17.0% hit rate) | continuous eviction under the 2,000-entry cap; bypass capture does not retain responses without bound |
| WorkingSet | 120.4–145.1 MB (14 steady points, mean 127.3, sd 6.3) | sawtooth: 145 MB spike at 20 min dropped back to 126 MB next sample; final 134 MB is another spike |
| Private Bytes | 68.4–93.3 MB (mean 75.2, sd 6.4) | moves with WorkingSet, non-monotonic |
| Handles | 2,985–3,148 (mean 3,065, sd 54) | half-run mean 3041 → 3088, then falls back to 3041; no sustained one-way growth |
| Threads | 37–94 | normal thread-pool scaling |
| Log directory | 0 MB | at Warning level almost nothing hits disk |

**Be honest about the reading**: the script's first/last-point slope is +25 MB/h WorkingSet and +260 handles/h; linear regression gives +23.3 MB/h (t≈2.1) and +190 handles/h (t≈2.0), slightly above the ±20 MB/h threshold in this document. But the shape is "spike then fall back", not monotonic growth (the 145 MB spike at 20 min fell to 126 MB on the next sample; the final 134 MB matches the earlier 130 MB; handles oscillate around 3000±80), and a 30-minute window with 2-minute sampling on a contended host cannot separate GC retained-heap drift from a <20 MB/h slow leak. So this run supports only: **no sustained one-way growth and no throughput decay; it cannot claim "no leak" the way the four-hour run did**. After rewriting the cache capture stream, a four-hour rerun on a quiet machine is recommended before closing the question.

**Coverage limits**: the existing `soak.appsettings.json` leaves WAF off (the default) and triggers no hot reload, so WAF strike-bucket eviction past the 10,000 cap is covered by unit tests (`WAF 状态：封禁桶打满后过期项会被回收…`) and audit append/compaction by unit tests (`配置快照…审计落盘`), not by this soak's memory curve. Exercising those paths in a soak needs a separate config with WAF Mode=3 + attack traffic and periodic reloads.

---

## 10. Middleware ablation and call-stack sampling: where a request's cost goes (2026-12-16)

Sections 2 and 9 measured differences between builds. This section measures one build: turn off each configurable middleware in turn to price it, then sample the gateway's call stacks to see which methods consume the time. Reproduce with `scripts/ablation.ps1` and `scripts/profile-cpu.ps1`; artifacts live in `.artifacts/ablation/out/` and `.artifacts/profile/`.

**Measurement-environment warning**: the host was in a slow state during this run — direct backend 46k req/s, control 11.2k req/s, about one third of the section 2 baseline. Absolute throughput is not comparable with sections 2/9; only paired same-round deltas and structural shares are. The ablation `CPU µs/req` is gateway `TotalProcessorTime` delta / requests, includes the 2 s warm-up window (absolute values ~20% high), and is used for same-batch relative comparisons only.

### 10.1 Middleware ablation

Starting from `bench.appsettings.json` (the proxy chain only), each run flips one component's `Enabled` to `false`, restarts the gateway and pairs it with the adjacent control in the same round; 4 rounds × 10 s + 2 s warm-up, round 1 dropped, even rounds reversed. `direct` is the same-moment floor without the gateway: 46,015 req/s; control is 11,202 req/s (gateway ≈ 24% of direct).

| Component disabled | control → variant CPU (µs/req) | 3 paired ΔCPU (µs/req) | Median (share) | RPS change | Reading |
| --- | --- | --- | --- | --- | --- |
| no-compression | 507.4 → 488.7 | +8.2 / +40.0 / +7.9 | +8.2 (+1.6%) | +2.6% | small, mostly inside noise |
| no-correlation | 522.0 → 490.2 | +45.5 / +25.6 / +24.2 | **+25.6 (+4.9%)** | +0.6% | same sign in all 3 rounds, credible |
| no-security-headers | 514.2 → 488.2 | −2.7 / +29.0 / +51.6 | +29.0 (+5.6%) | +5.3% | direction consistent, magnitude noisy |
| no-aspx | 529.1 → 507.9 | +0.6 / +5.7 / +57.3 | +5.7 (+1.1%) | +2.8% | noise |
| no-request-size | 522.6 → 499.2 | −25.3 / +74.8 / +20.8 | +20.8 (+4.0%) | +6.4% | wide spread; possible at best |
| no-circuit-breaker | 496.2 → 511.3 | −28.9 / −6.7 / −9.9 | −9.9 (−2.0%) | −2.9% | negative is impossible → true cost ≈ 0, noise |
| no-retry | 497.1 → 455.7 | +46.4 / +38.0 / +39.7 | **+39.7 (+8.0%)** | +3.4% | same sign in all 3 rounds; paid even with zero retries |
| no-admin | 484.4 → 520.1 | −32.7 / −58.9 / −15.4 | −32.7 (−6.8%) | −2.2% | negative is impossible → true cost ≈ 0, noise |
| **all-off** | 518.9 → 461.9 | +27.9 / +57.6 / +85.5 | **+57.6 (+11.1%)** | **+9.3%** | all 8 configurable components: ~58 µs/req, ~11% CPU |

How to read it:

- **Noise band is about ±30 µs/req (≈ ±6% of control)**: disabling CircuitBreaker or Admin only skips an early-exit branch, yet their medians came out at −10 and −33 µs/req. Against that yardstick only Retry (+40, all three rounds positive) and CorrelationId (+26, all three positive) stand alone; SecurityHeaders points the right way but its magnitude is not fully trustworthy.
- Summing the per-scenario medians gives 86 µs, above all-off's 58 µs — per-scenario noise adds up. **Trust the all-off total: the 8 configurable components together cost ~58 µs/req (≈11% CPU), and turning all of them off raises RPS from 11,184 to 12,220 (+9.3%).**
- Layers the ablation cannot reach: Metrics, RateLimit, CORS, ForwardedHeaders, the exception backstop, YARP and Kestrel. They stay in control and are broken down by sampling in 10.2.

### 10.2 Call-stack sampling (dotnet-trace)

On Windows dotnet-trace has no `cpu-sampling` profile (that is `collect-linux` only), so this uses `dotnet-sampled-thread-time` (~100 Hz thread-stack sampling):

```powershell
dotnet tool install dotnet-trace --tool-path .artifacts/tools
powershell -ExecutionPolicy Bypass -File scripts/profile-cpu.ps1
```

This capture ran 14 s at 12,822 req/s, 307,731 requests, 0 failures. Of 79,576 samples only **4,486 (5.6%) landed on request stacks containing `Gateway.Core`**; the rest are idle thread-pool/timer/IO threads (which is why sample weights must not be read as CPU time). The shares below count **request-path samples** and describe thread-time distribution including waits, not a pure CPU flame graph; `PollGCWorker` and `?!?` are symbolization artifacts when the sampled leaf is in native/inlined code and were folded into their call sites.

**By layer** (attributed to the deepest Gateway middleware on the stack, including BCL calls it makes synchronously):

| Layer | Share of request samples | Notes |
| --- | --- | --- |
| Downstream proxy path | **68.5%** | HttpClient/loopback socket I/O 31.3%, runtime/BCL under YARP 33.8%, YARP itself 3.3%, Kestrel pipeline 0.2% |
| Gateway middleware | **31.4%** | Metrics 5.4%, Retry 4.7%, CorrelationId 4.4%, other Core 4.3%, RateLimit 2.9%, SecurityHeaders 1.6%, CircuitBreaker 1.3%, CORS 0.9%, everything else ≤0.7% |

Worth noting: WAF / JWT / ResponseCache / access log / IP filter / API key / concurrency limit are already `Enabled=false` in the bench config, yet each still accounts for 0.3%–0.6% — "check the flag and `await next`" brings async state-machine and continuation-switch cost, and 20 middleware layers of it are not free.

**Single-method / call-site hot spots**:

| Hot spot | Share of request samples | Notes |
| --- | --- | --- |
| socket send 24.5% + receive 3.9% + WSASend 1.4% | **≈30%** | HttpClient→backend socket calls over loopback; the single largest item — at small-packet rates this is the I/O itself |
| `Monitor.Enter_Slowpath` | 13.7% | Kestrel Pipe write/read locks, DiagnosticSource `Activity.Tags` lock, Retry buffer pool's `ConcurrentBag` lock |
| PollGC unresolved leaf | 10.1% | symbolization artifact of native/inlined call sites (Stopwatch/TickCount/GC poll etc.) |
| `Debugger.NotifyOfCrossThreadDependency` | 6.9% | Task/await cross-thread continuation machinery |
| time APIs, total | ≈12.5% | `TickCount` 5.4% + `Stopwatch.GetTimestamp` 4.0% + `UtcNow` 1.7% + `TickCount64` 1.4%, scattered across Metrics/CorrelationId/CircuitBreaker/Activity |
| `Activity.Start/Stop` + `ActivityCancellationTokenSource.Rent/ResetTimeout` | ≈4.5% | YARP + HttpClient built-in diagnostics |
| `CorrelationIdMiddleware.NewRequestId` | **1.0%** | largest single method in our own code (47 samples); with its Stopwatch/formatting calls, the whole middleware is 4.4% |
| `CircuitBreakerRegistry.GetOrAdd` | 0.3% | every other method in our code is <0.3% |

Two independent paths agree: correlation-id ablation +4.9% CPU vs 4.4% of request samples; retry ablation +8.0% vs 4.7% of samples (same order, same direction). The cross-method error is about ±2 percentage points, enough to support the ranking below.

### 10.3 Conclusions and next steps

- **Middleware is not where "10×" lives**: turning off all 8 configurable components buys only +9.3% throughput / −11% CPU; the remaining ~89% is YARP + HttpClient + loopback socket + runtime + Kestrel. Micro-optimising middleware alone has a single-digit-percent ceiling.
- Ranked candidates in our own code:
  1. **`RetryMiddleware`**: pays ~8% CPU even with zero retries; sampling points at `ConcurrentBag` buffer-pool lock contention under 32-way concurrency (RentBuffer/ReturnBuffer path ≈ 3.9% of samples), then the per-request `PrefixBufferStream` wrapper. Try a lock-free bounded pool / thread-local cache, or skip the wrapper where retry semantics allow it.
  2. **`CorrelationIdMiddleware`**: ~5% CPU; `NewRequestId` does `Interlocked.Increment` (single cache-line cross-core contention) + `Stopwatch.GetTimestamp` + two `TryFormat` calls + a string allocation per request. A thread-local sequence or precomputed prefix could produce the same 32-hex ID far more cheaply.
  3. **Time and diagnostics**: time APIs total ~12.5%, and Metrics is always on (5.4%) with no config switch; consider reading one coarse timestamp per request and dropping unneeded Activity listeners.
- Closing the ~4× gap to direct requires less framework work per request (upstream connection reuse / HTTP2 multiplexing, fewer diagnostic listeners, a thinner forwarding path), not more middleware. Nothing in these data supports "10× from middleware micro-optimisation without changing architecture".

---

## 11. Hot-path micro-optimizations and re-check (2026-12-16)

Section 10 ranked the candidates; this section implements the first two, re-measures them, and records why the third is left alone. The test suite grows from 74 to **76** cases (two new concurrency cases: pooled retry buffers must not leak state across parallel requests, and per-thread correlation IDs must stay unique).

### 11.1 Changes

- **`RetryMiddleware` buffer pool and pass-through path**
  - The buffer pool moves from `ConcurrentBag` to a **per-thread lock-free slot plus a bounded shared pool (≤64) as fallback**. Cross-thread `TryTake` on `ConcurrentBag` takes a `Monitor`, which was the 3.9% lock hot spot in the trace; rent/return now usually hits the thread-local slot with no atomics and no lock, and only falls back to the shared pool when the returning thread differs.
  - `PrefixBufferStream.WriteAsync` no longer goes through an `async ValueTask` state machine on the pass-through path; it forwards directly to `_inner.WriteAsync`. `FlushAsync` and `FlushToInnerAsync` gained synchronous fast paths as well. A typical 200 response now pays one inlined call.
- **`CorrelationIdMiddleware` ID generation**
  - Removed the per-request global `Interlocked.Increment` (all cores contending on one cache line at 32 concurrency), `Stopwatch.GetTimestamp` and two `TryFormat` calls. Each thread lazily obtains a process-unique `workerId`, the request sequence increments thread-locally, the pair is packed into 128 bits, mixed bijectively with SplitMix64, and written as 32 lowercase hex chars via a lookup loop.
  - Still 32 hex characters and unique within the process; a new 8-thread × 200 concurrent case covers the thread-local state.
- **Item 3 (timestamp reuse / Activity) evaluated and left unchanged**
  - The only remaining timestamp reads in our own request path are two `Stopwatch.GetTimestamp` calls in Metrics and `TickCount64` in rate limit / circuit breaker; each is tens of nanoseconds. Sharing one timestamp through a request feature or `Items` would cost an allocation/lookup of the same order as the timestamp saved.
  - `Activity` instances come from the Kestrel, `HttpClient` and YARP diagnostics pipeline, not our code; disabling them would sacrifice observability and rely on runtime internals for a gain that does not justify the regression risk.

### 11.2 Isolated microbenchmark (same process vs `e0a16d7`)

A temporary console harness calls each middleware directly (fresh `DefaultHttpContext` per request, handler writes 25 bytes to `Stream.Null`, 50k iterations × 2 interleaved rounds; the empty-middleware baseline of 0.4–0.6 µs is `HttpContext`/feature allocation and is subtracted):

| Path | Old overhead (minus noop) | New overhead (minus noop) | 8-thread CPU (old → new) |
| --- | --- | --- | --- |
| Retry (200 pass-through) | ≈1.33–1.42 µs/call | ≈1.04–1.19 µs/call (~−15% to −20%) | 2.5 → 2.3 µs/op |
| CorrelationId | ≈1.09–1.70 µs/call | ≈0.76–1.13 µs/call (~−25% to −30%) | 2.5 → 1.4 µs/op |

CorrelationId drops most under concurrency, matching the removal of the global atomic sequence and its cache-line bouncing. Retry saves little on one thread but loses the pool contention. Both remain microsecond-scale — a few tenths of a percent of the ~300 µs CPU a request costs on this host.

### 11.3 End-to-end re-check

**Old `e0a16d7` vs current build** (`scripts/feature-ab.ps1 -OldRef e0a16d7 -Only control -Rounds 5 -Duration 15 -Warmup 2`, 32 concurrent small JSON, round 1 dropped):

| Metric | old | new | Delta |
| --- | --- | --- | --- |
| RPS | 32,006 | 32,141 | +0.4% |
| Gateway CPU µs/req | 302.3 | 301.9 | −0.1% |
| P50 / P99 ms | 0.89 / 2.47 | 0.89 / 2.50 | within noise |

**Single-component ablation on the current build** (3 rounds × 10s, paired per round, round 1 dropped):

| Disabled component | Before (section 10) | After (this run) |
| --- | --- | --- |
| no-correlation median ΔCPU | +25.6 µs/req (+4.9%) | −6.4 µs/req (−1.9%, inside noise) |
| no-retry median ΔCPU | +39.7 µs/req (+8.0%) | −10.8 µs/req (−3.1%, inside noise) |

Reading:

- End-to-end A/B **cannot resolve** these changes: expected saving is a few tenths of a microsecond per request (~0.1–0.2% CPU), far below the host's ±3–8% round-to-round drift. A 3-round trial once showed −4.1% CPU, but extending to 5 rounds moved it to −0.1% — that was noise.
- This also qualifies section 10: that ablation ran while the host was throttled (control 11k req/s) and its ±30 µs noise band was the same magnitude as the effects, so the 8%/5% Retry/CorrelationId figures are **upper bounds**, not precise values; the 1–2 µs increments from the microbenchmark are their real scale. The sampling split (~30% middleware thread time, ~70% downstream) remains directionally valid.
- **The conclusion stands**: these are sub-single-digit-percent micro-optimizations and do not change "middleware is not where 10× lives". Going further means attacking per-request downstream fixed cost (upstream connection reuse/HTTP2, less framework/diagnostics work, a thinner forwarding implementation), not more nanosecond-shaving inside middleware.

---

## 12. Architecture-level optimizations: synchronous middleware pass-through and upstream HTTP/2 multiplexing (2026-12-16)

Section 11 closed by saying there is no room left in nanosecond-shaving inside middleware: progress requires reducing per-request framework work. This section attacks two sources: (1) **synchronous pass-through** — stop wrapping every middleware in an `async` method that awaits `_next(context)`, which allocates a boxed state machine and continuation per layer even on the disabled/pass-through path; (2) **upstream h2c multiplexing** — use existing YARP cluster settings to collapse 32 concurrent requests from 32 HTTP/1.1 connections to one HTTP/2 connection. The test suite stays **76/76**, with no new NuGet dependency.

### 12.1 Changes

**Synchronous pass-through** (`Gateway.Core` plus the outermost `OriginalRemoteIp` closure):

- Covers `Waf`, `AspxBlocker`, `IpFilter`, `RequestSizeLimit`, `Cors`, `RateLimit`, `ConcurrencyLimit`, `ApiKeyAuth`, `JwtAuth`, `ResponseCache`, `Retry`, `CorrelationId`, `CircuitBreaker`, `AdminStatus`, `NginxAccessLog` and `ProxyLogging`.
- Pattern: `public Task Invoke(HttpContext context)` performs only synchronous pre-checks/header writes and returns `_next(context)` directly on the common path. Genuinely asynchronous branches (reading request bodies, writing 401/403/413/429/503 responses, waiting for a concurrency slot, wrapping the response stream for cache/retry, post-response accounting) move to private async methods reached only when needed.
- `RateLimitMiddleware` completes the entire allowed path synchronously when delay smoothing is off (acquire token + write `X-Rate-Limit-*` headers + forward); when delay is enabled and waiting is actually required it keeps the original wait loop.
- `SecurityHeadersMiddleware` caches its `OnStarting` delegate in the constructor and uses `HttpContext` directly as state, removing the per-request tuple boxing + method-group delegate allocation.
- Semantics are unchanged: switches are still read from the current options per request (hot-reload behavior untouched); only the state-machine/continuation overhead is removed. The bench config has 10+ layers either disabled or passing straight through, and each used to box a state machine just to `await _next`.

**Upstream HTTP/2 multiplexing**:

- No gateway code change is needed — YARP clusters already support `HttpRequest.Version = "2"` and `HttpRequest.VersionPolicy = "RequestVersionExact"`. New script `scripts/upstream-ab.ps1` starts from `scripts/bench.appsettings.json`, changes only the cluster destination port and those two settings, and alternates HTTP/1.1 vs h2c runs (the bench backend already exposes port 5102 with explicit `HttpProtocols.Http2`).
- Caveats: `RequestVersionExact` never silently downgrades — an unsupported backend fails outright (502). h2c prior-knowledge needs the backend to enable cleartext HTTP/2 explicitly (HTTPS backends negotiate via ALPN); cleartext h2c belongs on loopback/trusted networks only; if target concurrency exceeds the server's max streams per connection (Kestrel default 100), set `HttpClient.EnableMultipleHttp2Connections=true` or raise `MaxStreamsPerConnection`. `bench.appsettings.json` stays on HTTP/1.1 so historical baselines keep their definition.

### 12.2 End-to-end results

**Synchronous pass-through** (old `effb97d` vs current build, `scripts/feature-ab.ps1 -OldRef effb97d -Only control -Rounds 5 -Duration 10 -Warmup 2`, 32 concurrent small JSON, round 1 dropped):

| Metric | old | new | Delta |
| --- | --- | --- | --- |
| RPS | 29,291 | 32,588 | **+11.3%** |
| Gateway CPU µs/req | 358.0 | 308.1 | **−13.9%** |
| P50 / P99 ms | 0.99 / 2.75 | 0.88 / 2.55 | both improved |

Every steady round (2–5) agrees: new CPU 296–321 µs/req vs old 343–369 µs/req, RPS 31.0k–33.2k vs 28.9k–30.3k.

**Upstream h2c** (current build, `scripts/upstream-ab.ps1 -Rounds 5 -Duration 10 -Warmup 2`, same 32 concurrent small JSON, round 1 dropped):

| Variant | RPS | P50 ms | P99 ms | Gateway CPU µs/req |
| --- | --- | --- | --- | --- |
| control (HTTP/1.1) | 33,144 | 0.87 | 2.55 | 303.4 |
| h2c (HTTP/2 multiplexing) | 36,294 | 0.78 | 2.45 | 282.5 |
| Delta | **+9.5%** | | | **−6.9%** |

In all four steady rounds h2c beats its paired control on RPS; CPU is lower in three rounds and flat in one. Approximate product of the two changes (across two measurement batches, not one run): old HTTP/1.1 29.3k / 358 µs → current h2c 36.3k / 282.5 µs, about **+24% RPS / −21% CPU**.

Reading: this confirms section 10's diagnosis — the gain comes from cutting per-request framework work (state machines/continuations and upstream connection-pool/socket cost), not from shaving middleware nanoseconds. The remaining gap is still two socket hops, Kestrel/HttpClient protocol handling and YARP forwarding; h2c is only available when the backend supports it.

### 12.3 Verification

- 76/76 unit tests pass; each middleware keeps its original enable/pass/reject/delay/post-accounting semantics (only the synchronous fast path was split out).
- 3-minute soak smoke (`scripts/soak.ps1 -DurationMinutes 3 -SampleSeconds 30`): 2.69 million requests, 0 failures, no throughput decay, and the phase-2 IP switch evicted all 10,000 idle rate-limit buckets. The four-hour rerun was then completed; see section 13.

---

## 13. Four-hour soak rerun (2026-12-16)

After the section 12 changes, the four-hour soak was rerun with the same harness and settings as section 5: `scripts/soak.ps1 -DurationMinutes 240 -SampleSeconds 300 -Phases 2 -OutDir .artifacts/soak-4h`. Concurrency 24, `--xff-pool 20000` / `--query-pool 12000`, two 120-minute phases with disjoint XFF ranges in phase 2, `Core.config` at Warn, and process plus `/metrics` sampling every 300 s.

### 13.1 Results

Together the two bench phases served **203,613,014** requests (`/metrics` counts 203,696,931 including warm-up) with **zero failures**:

| Phase | Duration | Requests | RPS | P50 / P99 ms |
| --- | --- | --- | --- | --- |
| 1 | 7200 s | 105,203,034 | 14,611.5 | 1.417 / 6.649 |
| 2 | 7200 s | 98,409,980 | 13,668.1 | 1.496 / 6.656 |

There were 50 samples (including the start point and the idle gap between phases). Regression uses the 48 points left after dropping the 16:38 start point and the 18:43 phase-gap point; ranges start at 15 minutes when the platform is reached:

| Metric | Steady range | Mean | Full-series regression slope | Reading |
| --- | --- | --- | --- | --- |
| WorkingSet | 118.4–131.3 MB | 125.2 MB | +1.32 MB/h (t=3.43) | No within-phase trend: phase 1 15–120 min +1.26 MB/h (t=1.06), phase 2 −1.02 MB/h (t=−1.11); the combined positive slope comes from the difference in phase means (124.0 vs 126.3 MB), not growth within a phase |
| Private Bytes | 67.9–80.1 MB | 74.5 MB | +1.98 MB/h (t=6.26) | The upper envelope already reached 80.06 MB at 20 min and was 79.57 MB at the end of 4 h; hourly slopes +1.6 → +4.6 → +3.4 → −6.2 MB/h are not monotonic, so this is GC reserved-heap oscillation (not a leak by the 5.3 criterion; per-phase regression t=0.73 / 2.40) |
| Handles | 2903–3099 | 2993 | +4.5/h (t=0.89) | Entire range lies inside the old 4 h band 2929–3114; no one-way growth |
| Threads | 76–100 (35 momentarily in the phase gap) | 83.5 | +0.43/h (t=0.59) | Normal thread-pool scaling |
| Rate-limit buckets | peak 10000 | — | — | Strictly bounded (`MaxIpBuckets=10000`) |
| Idle eviction | 10000 reclaimed in phase 2 | — | — | `evicted` went 0→10000 before 18:48 and stayed there; all phase-1 buckets were removed |
| Response cache | 34,794,476 hits / 1,829,490 stores | — | — | Continuous churn within the 2000-entry cap; hits and stores rise monotonically |
| Log directory | 0 MB | — | — | Nothing written in 4 h at Warn; the 2 GB cap was never exercised |

### 13.2 Throughput and the host slowdown at the end

Phase 2 averaged 13,668 req/s, 6.5% below phase 1, but this is not gateway decay:

- The 17 samples from 18:48 to 20:08 average **15,011 req/s** (phase-1 steady 14,699; +2.1%, inside the single-round noise band).
- From 20:13 throughput falls in steps 12,042 → 8,136 → 7,153 req/s while gateway CPU consumption drops from 7.2 to 3.9 cores and CPU per request rises from 470–480 µs to 550 µs. That matches a host-side CPU supply/slowdown change (process sampling alone cannot distinguish neighbor contention from frequency/scheduling throttling), not requests becoming heavier through self-queuing.
- Over the same window WorkingSet (120.4–129.9 MB), handles (2903–3099) and threads (≤100) do not rise. The tail should be treated as a contaminated window and excluded from throughput regression.

### 13.3 Reading and coverage limits

- 4 h / 203.6 million requests / 0 failures: no monotonic growth in WorkingSet, private bytes, handles or threads; buckets strictly bounded with 10,000 reclaimed after the phase switch; the 2000-entry cache and Warn logging stayed within bounds. Same league as the old 2026-12-01 4 h run in section 5 (195 million requests, WS 109–127 MB, handles 2929–3114).
- Still covers only cleartext HTTP/1.1, loopback backend, console host and 24 concurrency; 8 h scale, SCM service-account shape, TLS/h2, and WAF eviction/audit append (the last two covered by unit tests) remain untested. The `Metrics.IncludePathLabels=true` cardinality bound was verified separately in 5.5.

---

## 14. Transport A/B: ingress h2c and dual-hop HTTP/2 multiplexing (2026-12-16)

Section 12 only verified upstream h2c (client → gateway stayed HTTP/1.1). This section fills in the first round of route A/B:

- **Ingress h2c**: `GatewayBench` gained `--h2c` (cleartext HTTP/2 prior-knowledge, loopback/trusted benchmarking only). Every sample validates the negotiated `httpVersion` and `errors=0`, so a fallback to 1.1 can never be passed off as h2.
- **Unified ingress endpoints**: on top of `scripts/bench.appsettings.json`, the gateway gets Kestrel endpoints 8080 (HTTP/1.1, control) and 8082 (`Protocols=Http2`); all other governance settings are unchanged.
- **Upstream h2c / HttpClient config**: variant-only configuration, no product or default behavior change. New `scripts/transport-ab.ps1`: 6 variants, 5 rounds, 8 s + 2 s warm-up each, 32 concurrency, round 1 dropped, variant order rotated per round, gateway restarted for every sample, gateway process CPU µs/req recorded; artifacts under `.artifacts/transport-ab/out/`.

### 14.1 Results

| Variant | Ingress / upstream | RPS | ΔRPS | P50 / P99 ms | CPU µs/req | ΔCPU |
| --- | --- | --- | --- | --- | --- | --- |
| `h1` (control) | 1.1 / 1.1 | 30,606 | — | 0.95 / 2.68 | 346.4 | — |
| `upstream-h2c` | 1.1 / h2c | 32,729 | +6.9% | 0.87 / 2.68 | 332.3 | −4.0% |
| `entry-h2c-32` | h2c (32 connections) / 1.1 | 33,011 | +7.9% | 0.86 / 2.49 | 311.7 | −10.0% |
| `entry-h2c-1` | h2c (1 connection, 32 streams) / 1.1 | 33,537 | +9.6% | 0.84 / 2.48 | 307.5 | −11.2% |
| `double-h2c-1` | h2c (1 connection) / h2c | 35,858 | +17.2% | 0.82 / 2.32 | 248.7 | −28.2% |
| `double-h2c-multi` | same as `double-h2c-1` + `EnableMultipleHttp2Connections=true` | 35,093 | +14.7% | 0.83 / 2.42 | 253.2 | −26.9% |

Reading:

- **Ingress h2c alone** gives +7.9%–9.6% RPS / −10.0%–11.2% CPU; 32 connections and one connection with 32 streams are close (single connection slightly ahead, inside noise), so the gain is not just "fewer connections": Kestrel's HTTP/2 parsing/HPACK/stream path replaces the per-request protocol cost of 32 HTTP/1.1 connections. Single-connection also costs slightly less CPU (307.5 vs 311.7 µs).
- **Upstream h2c alone** gives +6.9% RPS / −4.0% CPU, same direction as section 12's +9.5% / −6.9%, with magnitude varying with host state and rounds.
- **Dual-hop h2c** is stable in same-round pairs: +17.2% RPS / −28.2% CPU. Approximate multiplication would only be +16.5% RPS / −14% CPU, so the CPU side is super-additive; mechanically both hops drop HTTP/1.1 per-request connection/parsing cost at once. Only same-round deltas versus this run's control are reported, not cross-batch products. Absolute ~36k is still far from direct ~127k and still does not change "not 10×".
- `EnableMultipleHttp2Connections=true` gives no gain (32 concurrent streams are below the default 100-stream limit of a single connection) and is slightly worse in the same rounds (−1.6% RPS / +1.8% CPU, noise); keep the default `false`.
- **HttpClient config scan**: the only YARP `HttpClientConfig` setting relevant to cleartext loopback is `EnableMultipleHttp2Connections` (verified neutral); `MaxConnectionsPerServer` is never reached at 32 concurrency; `RequestHeaderEncoding` / `ResponseHeaderEncoding` default to ASCII/Latin1, already the fastest path; `SslProtocols` / `WebProxy` do not apply. Conclusion: leave `ConfigureHttpClient` unchanged and keep HTTP/1.1 as the product default.
- **Scope**: ingress h2c needs a prior-knowledge-capable client and is for trusted networks only; production HTTP/2 over HTTPS uses ALPN (section 6); upstream h2c needs backend h2c or HTTPS ALPN. Enabling it is only Kestrel endpoint `Protocols=Http2` plus cluster `HttpRequest.Version=2` / `VersionPolicy=RequestVersionExact`; defaults stay as they are.

### 14.2 Route B: remaining per-request cleanup and re-check

- New `GatewayExceptionMiddleware` replaces the async lambda in the host: when downstream completes synchronously it returns the `Task` as-is without an async state machine; synchronous throws and asynchronous faults both become JSON 500, and an already-started response is left alone. Proxy requests are asynchronous anyway, so proxy hot-path allocation is essentially unchanged; this saves a state machine on short-circuit/admin endpoints and synchronous throws, and makes it unit-testable.
- `ResponseCacheMiddleware` passes straight through when disabled and no longer counts `cacheBypass` (enabled-but-uncacheable still counts; the old code paid an `Interlocked.Increment` per request even while disabled).
- `CorsMiddleware` no longer reads the `Origin` header when `AllowedOrigins` is empty and caches pre-joined `Allow-Methods` / `Allow-Headers` by array reference (hot reload replaces array instances), removing two `string.Join` allocations per request.
- Did not add a snapshot "enabled mask / governance dispatcher": after synchronous pass-through each layer is only a few boolean checks, not enough evidence to justify the abstraction.
- Added a `GatewayExceptionMiddleware` unit test and a disabled-cache counter assertion; **77/77 pass**.
- End-to-end re-check (old `298cd78` vs current tree, `scripts/feature-ab.ps1 -OldRef 298cd78 -Only control -Rounds 5 -Duration 10 -Warmup 2`): RPS 31,257 → 31,473 (+0.7%), CPU 313.6 → 312.2 µs/req (−0.4%), with per-round signs flipping; inside noise. Route B is hygiene (removing allocations/counters), not a throughput claim; the round's main gain is route A.
- Stage target: A+B versus same-round control is +17.2% RPS / −28.2% CPU (requires dual-end h2c; ingress-only h2c gives +7.9%–9.6% RPS / −10%–11% CPU, upstream-only +6.9% / −4.0%). The earlier +15%–25% RPS / −10%–20% CPU target is met under dual-end h2c, exceeding on CPU and at the upper edge on RPS; it is still reducing per-request framework/connection cost and does not change the gap to direct or the "not 10×" conclusion. Artifacts: `.artifacts/transport-ab/out/`, `.artifacts/arch-opt/mw-b/out/`.

---

## 15. Eight-hour soak preflight: 1-hour check (night of 2026-12-16 to early 2026-12-17)

Before committing to the full eight-hour soak, the same `scripts/soak.ps1` was run for 60 minutes (2 phases × 30 minutes, 62 samples at 60 s, concurrency 24, `--xff-pool 20000`, `--query-pool 12000`, Warn log level, build `d3e0160`, `soak.appsettings.json`) as a preflight, to confirm the post-architecture-optimization build and host show no early drift.

### 15.1 Throughput and host state

- **52,397,810 requests (~52.4 million), 0 failures**: phase 1 served 26,255,025 (14,586 req/s, P50 1.418 / P99 6.534 ms), phase 2 served 26,142,785 (14,524 req/s, P50 1.421 / P99 6.541 ms) — the two phases match.
- The host stayed stable throughout: the gateway process held **7.0–7.2 cores** and **480–493 µs/request**, with none of the slowdown seen at the end of section 13; per-5-minute throughput ranged 14,249–14,806 req/s.
- Steady-state basis: the first 5 minutes of warm-up and the phase boundary (start of phase 2) are excluded from slopes.

### 15.2 Steady-state slopes

| Metric | Steady range | Phase 1, 5–30 min | Phase 2, 35–61 min | Reading |
| --- | --- | --- | --- | --- |
| WorkingSet | 115.8–135.1 MB | +10.3 MB/h (t=1.41) | −2.0 MB/h (t=−0.59) | Opposite signs; no one-way trend |
| Private Bytes | 64.2–84.2 MB | +7.9 MB/h (t=1.03) | −3.3 MB/h (t=−0.92) | Sawtooth GC retained heap |
| Handles | 2846–3093 | +43.6/h (t=0.60) | +106.7/h (t=1.92, sawtooth) | Around the historical 2903–3099 band, no sustained rise |
| Threads | 75–101 | −9.4/h (t=−1.09) | +15.8/h (t=2.45, sawtooth) | No one-way growth; transient 36 at phase switch |

- Pooled across both phases (5–61 min), the end-to-end WorkingSet slope is +4.5 MB/h (t=2.36), caused by the difference in phase means (120.1 vs 122.4 MB) rather than within-phase growth; handles are −0.2/h over the run (t≈0).
- The auto-generated table in `soak-summary.md` fits from "skip the first 2 points", including the start-up ramp and phase boundary, so it reads high (WorkingSet +10.58 MB/h, handles +50.75/h). Use the per-segment steady slopes above for reading.

### 15.3 Reservoirs and reclamation

- Rate-limit buckets peaked at 10000 (cap 10000); phase 1 had `evicted=0`, and phase 2's disjoint XFF range brought cumulative `evicted` to 10000 — idle reclamation works.
- Cache hits 9,271,715, stores 353,787 (above `MaxCacheEntries=2000`, continuous eviction); `rejected=0`.
- Log directory 0 MB (Warn level); backend WorkingSet 59.1–60.0 MB.

Conclusion: the 1-hour preflight shows no leak signs and no host slowdown, so the full eight-hour run can proceed; the preflight itself does not replace it. Artifacts: `.artifacts/soak-8h-preflight/out/`.

---

## 16. Eight-hour soak rerun: 1 hour + 7 hours (2026-12-17)

Ran the full eight hours of active load with "phase 2 starting at hour 1":

`scripts/soak.ps1 -DurationMinutes 480 -SampleSeconds 300 -Phases 2 -FirstPhaseMinutes 60 -OutDir .artifacts/soak-8h` (`-FirstPhaseMinutes` was added to support unequal phases, commit `2b05276`; validated first with a 1 min + 2 min smoke run). Phase 1 is 60 minutes, phase 2 is 420 minutes; concurrency 24, `--xff-pool 20000` / `--query-pool 12000`, Warn log level, build `d3e0160`, sampling every 300 s, 98 points (13 + 85). Because of the sampling loop's `Start-Sleep`, the script idles for 5 extra minutes between phases (no load; wall clock 485.2 minutes, active load 480 minutes); the gap is excluded from throughput, and phase 2 uses a disjoint XFF range.

### 16.1 Throughput and host state

- **436,089,523 requests (~436 million), 0 failures**: phase 1 served 53,425,093 (14,840 req/s, P50 1.41 / P99 6.53 ms), phase 2 served 382,664,430 (15,185 req/s, P50 1.379 / P99 6.449 ms).
- No host slowdown at any point: every 5-minute interval shows **7.0–7.3 cores** and **467–488 µs/req**. Interval averages: phase 1 7.09 cores / 477.7 µs, phase 2 7.18 cores / 472.8 µs (none of the late-phase drop to 3.9 cores seen in the section 13 four-hour rerun).
- Phase 2 interval mean 15,182 req/s is 2.4% above phase 1's 14,831; per-5-minute intervals ranged 14,531–15,433. CPU per request and P50/P99 are slightly lower, consistent with a warmer steady state after warm-up rather than decay.
- The single largest latency is P2 `max=543.27 ms` while P99 stays at 6.449 ms; it lines up with the one-sample WorkingSet/private-bytes bump at 12:40:18 (see 16.2).

### 16.2 Memory, handles and threads

- Full steady-state linear slopes (5–485 min, n=97): WorkingSet **+0.24 MB/h (t=1.24)**, Private Bytes **+0.53 MB/h (t=2.76)**, handles **+2.84/h (t=1.23)**, threads +1.0/h (t=2.96). The t values are high only because of the many points and low noise; absolute slopes are far below the operating range, and hourly slopes flip sign.
- Steady ranges: WorkingSet 108.3–141.6 MB (mean 123.7); Private Bytes 58.0–89.7 MB (mean 73.0); handles 2913–3172 (mean 3000); threads 73–101 (mean 83; the 35 at the phase switch is the load-client handover transient).
- Phase 2 hourly slopes (WS / Priv, MB/h): +12.0/+12.7, −0.5/+0.6, +11.1/+10.9, −6.1/−2.9, +2.5/+2.5, −7.4/−7.5, −0.4/−0.3 — a GC-heap sawtooth with alternating sign and no monotonic growth. Handles per hour: +99.8, +43.6, +54.6, +37.0, −100.7, −32.3, −54.6, also reclaim-style oscillation.
- One larger sample: 12:40:18 WorkingSet 141.61 MB / private 89.71 MB, back to 126.27 / 74.29 MB five minutes later; that interval's CPU was a normal 470.5 µs/req with stable handles, so it is a single GC high point, not a trend.
- Same league as the older 4 h run (WS 118–131 MB, handles 2903–3099, threads 76–100); eight hours shows no new step up.

### 16.3 Reservoirs, reclamation and limits

- Rate-limit buckets: peak 10000 (cap 10000); phase 1 `evicted=0`, phase 2 with the disjoint XFF range brought cumulative `evicted=10000`, reclaiming all idle buckets; `rejected=0`.
- Cache: cumulative 73,848,711 hits and 2,719,641 stores (`MaxCacheEntries=2000`, continuous eviction), bounded.
- Log directory 0 MB with no files under `Log/` (Warn level). Backend WorkingSet 59.3–61.6 MB, handles 357–499, threads 12–27, normal.
- Coverage limits: still only cleartext HTTP/1.1, loopback backend, console host and 24 concurrency; the SCM service-account shape and WAF eviction/audit append (covered by unit tests) are still not part of this soak.

Conclusion: 8 hours / 436 million requests with zero failures, no leak trend in memory, handles or threads, reservoirs and log bounds behaving; compared with the 4 h rerun only the duration increased and nothing new appeared. Artifacts: `.artifacts/soak-8h/out/`.

---

## 17. Conclusions

- The gateway's **fixed cost is ~1 ms P99**, not a throughput killer; in small-packet/high-rate workloads the
  governance pipeline — not YARP — is the limit.
- The two defaults that genuinely needed changing are changed: **body logging off by default**,
  **compression threshold added**.
- The biggest output of benchmarking was not the numbers but catching the **global buffering in the retry
  middleware**, which had broken streaming end to end.
- The first P2 hot spot (`ProxyLogging`) is located and fixed: **the question was never whether to log, but
  that the configured level was never heard by NewLife**. After the fix, "logging on at Warning" equals
  "logging off" (≈39k req/s), 20% faster than before.
- The second P2 batch (rate-limit key / monotonic clock / status array) is a **mechanics fix**: no throughput
  gain, but it removes the false-rate-limiting hazard from clock steps.
- These numbers are the regression baseline for any future performance work — and any such work **must use an
  interleaved A/B; single-run results are not accepted**.
- Soaks of **40 minutes and four hours** (older 2026-12-01 build) both **found no leak**: working set 110–127 MB with no trend,
  handles 2929–3114, rate-limit buckets strictly bounded with 10001 stale buckets evicted after the phase-2
  IP switch, and no throughput decay. The four-hour run served 195 million requests with zero failures;
  private-bytes hourly slopes alternate sign (GC heap drift, not a leak). The post-architecture 4 h rerun also
  found no leak; see section 13 and the last bullet below; the eight-hour soak was then done in section 16. **The SCM service shape remains uncovered.**
- **TLS costs only 12.3%** (37.4k → 32.8k) with CPU essentially unchanged, and HTTP/2 wins it back to
  98.5%; single-connection multiplexing carries 32 concurrent streams, so connection count is no longer
  a throughput precondition. Handshake rate, not encryption, is what deserves attention.
- **WebSocket is in the same league as plain HTTP**: RTT P99 2.19 ms versus 2.12 ms, 0.59 ms extra per
  message; upgrade handshakes reach 1,725 conn/s (P50 11.4 ms) and are the cost line for reconnect storms;
  each connection costs ~46 KB and 2 handles, so 10,000 connections ≈ 450 MB.
- **`IncludePathLabels` was a real defect**: one million prefixes produced a 42.84 MB `/metrics` and a 150-second scrape; with `MaxPathLabels=1000` the table stays at 1002 labels, scrape is 0.07 MB / 300 ms, and overflow traffic lands in `path="other"` with totals intact.
- **gRPC needs no extra NuGet to be verified**: unary costs 34.9% of direct throughput and +0.557 ms per
  RPC; one h2 connection carries 32 streams at 97.6% of the 32-connection rate; streaming and 1 MB
  messages are not buffered; `grpc-status` and trailers-only errors pass through unchanged. The two
  easy-to-miss settings are upstream `HttpRequest.Version=2` and ingress `Protocols=Http2`.
- **Feature-path A/B found no "10× throughput"**: the only order-of-magnitude difference is the old
  cache buffering whole responses — SSE first byte 1530 ms → 1.6 ms and 1 MB downloads +112%, which is a
  streaming defect fix. JWT and access-log mechanism fixes yield ~10–20% throughput or 20–30% less
  CPU/request; JWT HS256, WAF and small-JSON cache hit/miss stay inside noise. See section 9.
- **Middleware ablation and sampling**: sampling attributes 68.5% of request thread time to the downstream
  path (loopback socket I/O 31%, runtime under YARP 34%, YARP itself 3%) and 31% to gateway middleware.
  Under the throttled host, turning off all 8 configurable components looked like ~11% CPU, but its
  ±30 µs noise band was the same size as the effects, so treat it as an upper bound. Retry's buffer pool
  (thread-local slot + shared fallback, no state machine on pass-through) and CorrelationId generation
  (thread-local sequence, no global atomic) were then optimized: isolated microbenchmarks drop ~15–30%
  each, a 5-round end-to-end A/B shows −0.1% CPU (+0.4% RPS, within noise), and their ablation costs fall
  into the noise band. Micro-optimization does not change "middleware is not where 10× lives". See
  sections 10 and 11.
- **The 30-minute short soak** served 24.76 million requests with zero failures, no throughput decay and
  10,000 bucket evictions; WorkingSet/handles oscillated with spikes that fell back, and their regression
  slopes only slightly exceeded the ±20 MB/h threshold (t≈2). It shows "no sustained one-way growth" and was
  reinforced by the 4 h rerun after the architecture changes (next two bullets); WAF eviction and audit append
  are covered by unit tests and were not part of this soak configuration.
- **Architecture-level optimization (section 12)**: synchronous middleware pass-through removes the async
  state machine from ~12 layers that previously awaited `_next` even when disabled/passing through
  (old `effb97d` → current: +11.3% RPS, −13.9% CPU); upstream h2c multiplexing adds another +9.5% RPS and
  −6.9% CPU (approximate product +24% RPS / −21% CPU). The direction is right — cut per-request
  framework/upstream connection work — but it still does not change the "not 10×" conclusion; h2c requires
  backend support and is not enabled by default.
- **4 h rerun (section 13, 2026-12-16)**: 203.6 million requests, zero failures; WorkingSet 118–131 MB,
  handles 2903–3099, threads 76–100 with no trend; rate-limit buckets peaked at 10000 and phase 2 reclaimed
  10000; 34.79 million cache hits / 1.83 million stores stayed bounded and the log directory stayed at 0 MB.
  A host-side slowdown in the last 30 minutes of phase 2 (gateway CPU 7.2→3.9 cores, CPU/request 470→550 µs,
  with memory/handles/threads flat) pulled the phase-2 mean down 6.5%; the previous 80 steady minutes averaged
  15,011 req/s versus phase 1's 14,699. The eight-hour scale was then covered in section 16; **the SCM service shape remains uncovered.**
- **Dual-hop h2c transport (section 14)**: ingress h2c alone +7.9%–9.6% RPS / −10.0%–11.2% CPU;
  upstream h2c alone +6.9% RPS / −4.0% CPU; dual-hop h2c +17.2% RPS / −28.2% CPU in same-round pairs
  (better than the ~−14% CPU approximate product). 32 connections and one connection with 32 streams are
  comparable; `EnableMultipleHttp2Connections` is neutral and stays off by default; it requires client and
  backend support for h2c or HTTPS ALPN, and defaults are unchanged. Route B (exception middleware,
  disabled-cache accounting removed, pre-joined CORS headers) passes 77/77 tests and measures
  +0.7% RPS / −0.4% CPU, inside noise — no throughput claim.
- **Eight-hour soak preflight (section 15, 2026-12-17)**: 1 hour / 2 phases, 52.4 million requests with
  zero failures, 14,586 / 14,524 req/s, host steady throughout (7.0–7.2 cores, 480–493 µs/request);
  WorkingSet 115.8–135.1 MB, handles 2846–3093, threads 75–101 with no within-phase one-way trend;
  10,000 buckets reclaimed at the phase switch; 9.27 million cache hits / 354k stores; log directory
  0 MB. Conditions are in place to run the full eight hours; the preflight does not replace it.
- **Eight-hour soak (section 16, 2026-12-17)**: 1 h + 7 h (`-FirstPhaseMinutes 60`), **436 million
  requests with zero failures**, 14,840 / 15,185 req/s, no host slowdown at any point (7.0–7.3 cores,
  467–488 µs/request); WorkingSet 108.3–141.6 MB, Private Bytes 58.0–89.7 MB, handles 2913–3172,
  threads 73–101; full-run slopes +0.24 MB/h (t=1.24) / handles +2.84/h (t=1.23), hourly slopes flipping
  sign as GC/reclaim oscillation; phase switch reclaimed 10,000 buckets; 73.85 million cache hits /
  2.72 million stores; log directory 0 MB. Same league as the 4 h run, no leak. **The SCM service
  shape remains uncovered.**

---

> See also: [Architecture](Architecture.en.md) · [Roadmap](Roadmap.en.md) · [nginx migration guide](Nginx-to-Gateway-Migration.en.md)
