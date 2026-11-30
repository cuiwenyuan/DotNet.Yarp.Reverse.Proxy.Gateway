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

## 4. Next (P2, after the baseline)

The baseline is what makes P2 possible: "it feels slow" can now become "this module costs X%". Candidates by suspicion:

| Candidate | Symptom | How to verify |
| --- | --- | --- |
| `ProxyLoggingMiddleware` builds `StringBuilder`/URL strings per request | even metadata-only logging allocates strings 3× per request | disable `ProxyLogging.Enabled`, rerun |
| `RateLimitMiddleware` builds an IP bucket key per request | per-IP bucketing means one `IPAddress.ToString()` per request | disable rate limiting, compare |
| `NginxAccessLogMiddleware` computes local timezone offset per request | time formatting may run even when disabled | already off by default; confirm no residue |
| `GatewayMetrics` status-code dictionary write | one dictionary lookup + counter increment per request | `Metrics.Enabled=false` |
| `SecurityHeadersMiddleware` 5 × `SetIfAbsent` per response | constant headers, could be pre-encoded | disable security headers |

Method is fixed: **switch off one module at a time, run the same scenarios, record RPS and P99 deltas.**
No intuition-driven optimization, no structural changes outside the baseline.

---

## 5. Conclusions

- The gateway's **fixed cost is ~1 ms P99**, not a throughput killer; in small-packet/high-rate workloads the
  governance pipeline — not YARP — is the limit.
- The two defaults that genuinely needed changing are changed: **body logging off by default**,
  **compression threshold added**.
- The biggest output of benchmarking was not the numbers but catching the **global buffering in the retry
  middleware**, which had broken streaming end to end.
- These numbers are the regression baseline for any future performance work.

---

> See also: [Architecture](Architecture.en.md) · [Roadmap](Roadmap.en.md) · [nginx migration guide](Nginx-to-Gateway-Migration.en.md)
