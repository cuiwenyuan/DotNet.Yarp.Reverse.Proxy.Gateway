# Roadmap and Backlog

> This is a **trigger-based backlog**, not a delivery commitment. Every item has an explicit trigger — if it is not triggered, it is not built. That keeps complexity from arriving early just to look busy.
>
> Status: `Approved` (decided, waiting for trigger) · `Under evaluation` (idea only) · `Rejected` (declined, reason kept)

---

## 1. S1 implemented: Windows Service host (NewLife.Agent)

### 1.1 Decision record

| Item | Content |
| --- | --- |
| Date | 2026-11-23 |
| Decision | **Allow a third NuGet package, `NewLife.Agent`**, for Windows Service deployment |
| Shape | **A standalone host project**; `Gateway.Web` is not modified, and `Gateway.Core`'s dependency constraint is unchanged |
| Timing | **Started and completed S1 on 2026-11-24** (working host, dual-host smoke passed); S2/S3 in 1.4 |
| Basis | [Windows Service Deployment Assessment](Windows-Service-NewLifeAgent-Assessment.en.md) (with PoC evidence) |
| Deployment guide | [Windows Service Deployment Guide](Windows-Service-Deployment.en.md) |

### 1.2 Target shape

Key trade-off: **the Windows Service host gets its own project instead of a branch inside `Gateway.Web`**, so the two hosts do not contaminate each other — the IIS artifact should not carry `NewLife.Agent.dll`, and the service artifact should not carry `web.config`.

```
src/
├── DotNet.Yarp.Reverse.Proxy.Gateway.Core        # governance middleware (only 2 packages: NewLife.Core)
│                                                  no YARP dependency, stays portable
├── DotNet.Yarp.Reverse.Proxy.Gateway.Hosting     # [implemented] pipeline + ConfigValidator + WeightedLoadBalancingPolicy
│                                                  depends on Core + Yarp.ReverseProxy (total package count unchanged)
├── DotNet.Yarp.Reverse.Proxy.Gateway.Web         # IIS/ANCM host (references Hosting; now a thin shell)
└── DotNet.Yarp.Reverse.Proxy.Gateway.Service     # [implemented] Windows Service host
                                                   references Hosting + NewLife.Agent (the only third package)
```

**Why the extra `Hosting` layer**: the pipeline order currently lives in `Web/Program.cs`, and `ConfigValidator` plus `WeightedLoadBalancingPolicy` also sit under `Web` — but all three are *application* concerns, not *host* concerns. Both hosts need them, so extracting them is what makes "one pipeline, two hostings" possible; otherwise the two middleware orders will drift apart sooner or later.

Cost: `Gateway.Hosting` will depend on YARP while `Core` still will not — **the package count stays at 2** (`Yarp.ReverseProxy` + `NewLife.Core`), merely redistributed across projects; the third package appears only in `Service`. The substance of the rule (no third-party governance libraries) is untouched.

### 1.3 Triggers (any one is enough to start)

> **Triggered (2026-11-24)**: the decision was made to land the host form early — build "S1 works" now so a
> real deployment need can use it immediately without another assessment round. The conditions below now
> only prioritise S2/S3.

1. A deployment target where **IIS cannot be installed** (minimal OS, locked-down server, container, cloud host).
2. Need for **process-level self-healing**: memory/thread/handle threshold restarts, scheduled restart windows, watchdog — an IIS app pool can only bluntly stop after repeated crashes.
3. Need to move the gateway to **Linux systemd** or make it a container entry point (the same `ServiceBase` code is cross-platform).
4. The operational friction of IIS sites and the gateway **fighting over port 80** becomes unacceptable and the gateway should own the entry point.
5. Need `WebSocket`/`gRPC` but the environment cannot install the IIS WebSocket feature.

> Conversely: if the target already has IIS and only needs one reverse-proxy site, **staying on IIS is less work** — TLS, certificates, logging and the GUI are free. Do not do this "because the architecture looks cleaner".

### 1.4 Phased tasks

| Stage | Tasks | Acceptance |
| --- | --- | --- |
| **S1 host works** ✅ | ~~① Create `Gateway.Hosting`… ② switch `Gateway.Web`… ③ create `Gateway.Service`…~~ **All done (2026-11-24)**: `Hosting` owns the pipeline/validation/LB/CLI; `Web/Program.cs` is a 3-line shell; `Service` has the `ServiceBase` host, three-way entry split, `ContentRootPath=AppContext.BaseDirectory`, panel off | **Verified**: 3 TFMs build with 0 errors; 22/22 tests; both hosts pass `--test-config`; Web direct run serves `/`, `/health`, `/admin/status`, `/metrics`; Service no-arg run identical; the `-run` path proves `StartWork` starts Kestrel (listening on 18091); proxy chain `/api/probe` returns 200 after rewrite + LB + health-check failover |
| **S2 production-ready** ✅ closed | ① Kestrel endpoints and TLS (certificate store `Subject`/`Thumbprint` first, pfx fallback, SNI) ✅ ② Configurable drain window `Gateway:Shutdown:DrainSeconds` (0–600, aligned with `HostOptions.ShutdownTimeout`) ✅ ③ ~~Low-privilege service account + directory ACL script~~ **closed 2026-12-01**, covered by manual steps in the deployment docs ④ ~~Install/uninstall scripts~~ **closed 2026-12-01**: `-install`/`-uninstall` ship with NewLife.Agent, whose official flow requires Run-as-administrator; the `gateway-service-<tfm>-v<version>.zip` artifact is already in CI ⑤ Docs + README sync ✅ | ①② verified (see progress); ③④ rationale below; the full install → proxy → hot reload → stop → uninstall cycle moves to S3 on the target machine |
| **S3 validation** | ① Real SCM lifecycle (including power-loss/reboot recovery) ② Same-config IIS vs Service load test (small high-frequency + large transfers; RPS, p50/p99, CPU, working set) ③ Long-lived connection drain test | Load-test results written into the assessment; status upgraded from "assessed" to "verified" |

**Progress**: S1 done (~1 person-day including the `Hosting` extraction and dual-host smoke).
S2 items ①②⑤ are done:

- **TLS (2026-11-25)**: new `Gateway:Tls` (`Enabled` + `Endpoints[]` with `Address`/`Port`/`Certificate`/`Sni`).
  Certificate source is the **store first (`Subject` or `Thumbprint` + `StoreName`/`StoreLocation`), pfx as
  fallback**, and the pfx password supports `${ENV}`. Certificates resolve at **Build time** (before
  listening), and "private key reference present but unopenable" is a startup failure too; `--test-config`
  really loads certificates on the service host. The IIS host ignores the node with a warning (IIS
  terminates TLS). Verified: store certificate `CN=gw-e2e.local` handshakes, SNI `alt.gw.local` swaps the
  certificate, and a connection without SNI falls back to the default.
- **Drain window (2026-11-25)**: `Gateway:Shutdown:DrainSeconds` drives both `HostOptions.ShutdownTimeout`
  and `StopWork`; it is read at stop time (hot reload applies), and precheck rejects values above 600.
- Also fixed a real-world-only trap: redirected console output garbled Chinese (Windows code page 936);
  it now switches to UTF-8 when output is redirected.

**S2 wrap-up decision (2026-12-01): ③④ closed, S2 is done.**
Rationale: `NewLife.Agent`'s `-install` requires an **elevated interactive context**; the official flow is
"right-click the exe → Run as administrator". Wrapping it in PowerShell only adds a failure point — the
script may be launched from a non-elevated shell, and UAC cannot prompt in a non-interactive session
(silent failure). A script would not replace validation on the target machine either. The install and
uninstall commands already ship with Agent (`-install`/`-uninstall`/`-status`/`-restart`) and CI already
produces `gateway-service-<tfm>-v<version>.zip`, so the only real gap in ④ was the script chapter.

The ACL knowledge is not lost: section 7 of the deployment docs now spells out all four grant targets
with their symptoms — publish directory `RX`, `Config\` **write**, `Log\` **write**, certificate private
key **read**. The "`Config\` needs write access" item was missing before and is a genuine trap: Agent
generates `Config/{Agent,Core,Socket}.config` on first start, and a read-only directory makes startup
**fail outright** rather than degrade.
S3 depends on the load-test environment.

### 1.5 Four traps to read before implementing

From PoC measurements; see [assessment section 7](Windows-Service-NewLifeAgent-Assessment.en.md):

1. Under a service, `CurrentDirectory` is `C:\Windows\System32` → set `ContentRootPath=AppContext.BaseDirectory` explicitly, or every route 404s.
2. Running with no arguments opens the Agent menu (and throws with no TTY) → split the entry three ways to keep the "`dotnet xxx.dll` starts the gateway" contract.
3. The Agent web panel is on by default with `admin/admin` on port 5580 → production must set `EnableWebPanel=false`.
4. `StartWork`/`StopWork` overrides must be `public` (`protected` fails with CS0507).

### 1.6 Explicitly out of scope

- No changes to `Core` middleware logic, the YARP configuration model, or existing CLI switch semantics.
- No configuration UI or graphical installer for service mode.
- Does not replace IIS deployment — both coexist, the deployer chooses.

---

## 2. Performance baseline (P0 / P1 / both P2 batches done 2026-12-01)

See [Performance Baseline and P0 Optimizations](Performance-Baseline.en.md).

| Phase | Content | Result |
| --- | --- | --- |
| **P0 default fixes** | (1) `ProxyLogging.LogRequestBody/LogResponseBody` now default to `false`; (2) new `Gateway:Compression` (`MinimumBodyBytes`, etc.) backed by `ThresholdResponseCompressionMiddleware` replacing framework compression | body logging off: **+10% RPS**; compression threshold saves 3% useless wire bytes |
| **P1 baseline** | New `tools/GatewayBenchBackend` + `tools/GatewayBench` (zero NuGet) + `scripts/benchmark.ps1`; three scenarios (small JSON / 1 MB file / SSE) × direct vs through gateway | Baseline table captured; gateway fixed cost ≈ **1 ms P99** |
| **P1 by-product (severe)** | Benchmarking revealed `RetryMiddleware` buffered the **entire response body for every GET**, making SSE TTFB equal to the whole stream (1,526 ms) | Changed to "retryable status codes only + ≤64 KB prefix": small JSON **+24%**, 1 MB file **+130%**, SSE TTFB **1.49 ms** |
| **P2 batch 1 (ProxyLogging) 2026-12-01** | Measured the cost of disabling it: **+20% RPS, P99 −0.3 ms**. Root cause was not "should we log" but that NewLife `XTrace` **ignores `Logging:LogLevel`** (Warning still emitted everything, to `TextFileLog` on disk) | Zero-cost short circuit + allocation-free timing + no double prefix: after the fix "on at Warn" matches "off" (≈39k req/s) |
| **Unified logging pipeline (option B) 2026-12-01** | Two coexisting global log systems: two configs, two formats, unrelated providers | `XTrace.Log` replaced by `XTraceLoggerAdapter`, so gateway logs flow into `ILoggerFactory`; level still comes from `Config/Core.config` (option 2), and the host just registers it as the `Gateway` category threshold; a file sink keeps service-mode logs alive |
| **P2 batch 2 (hot-path mechanics) 2026-12-01** | ① rate-limit bucket key `string`→`IPAddress` (drops the per-request `RemoteIpAddress.ToString()`) ② clock `DateTime.UtcNow`→`Environment.TickCount64` (also removes the false-rate-limiting hazard from NTP steps) ③ status codes `ConcurrentDictionary`→`long[600]` + `Interlocked` ④ `X-Rate-Limit-Limit` pre-formatted | Interleaved A/B measured **+1.6%, inside noise**, P99 2.49 ms on both sides. Recorded as a mechanics fix, not a speed-up |
| **P2 deliberately dropped** | Security headers 5 × `SetIfAbsent`, `NginxAccessLog` timezone math, further middleware dissection | Per-middleware cost is now below measurement precision (±3%); going further needs BenchmarkDotNet, which the two-NuGet constraint forbids. See [baseline 4.8](Performance-Baseline.en.md#48-candidates-deliberately-dropped) |
| **Soak test (done 2026-12-01)** | New `scripts/soak.ps1` + `soak.appsettings.json`; two-phase load forges XFF to saturate the bucket map and uses a query pool to force cache eviction; `/metrics` gained `gateway_ratelimit_buckets` and `gateway_ratelimit_buckets_evicted_total` | 40 min + **4 h**: 195 million requests with zero failures, working set 110–127 MB with no trend, handles 2929–3114 oscillating, buckets strictly bounded, phase 2 evicted 10001 stale buckets, no throughput decay. **No leak found**; see [baseline section 5.3](Performance-Baseline.en.md#53-four-hour-rerun-night-of-2026-12-01). Re-run as an eight-hour soak on 2026-12-17 (1 h + 7 h; 436 million requests, zero failures, no leak); see [baseline section 16](Performance-Baseline.en.md#16-eight-hour-soak-rerun-1-hour--7-hours-2026-12-17) |
| **TLS / HTTP2 (done 2026-12-01)** | New `scripts/tls-benchmark.ps1` (self-signed cert, dual endpoints in one process); `GatewayBench` gained `--http2` / `--insecure` / `--connections` and records the negotiated version | Measured: TLS costs 12.3% throughput with CPU unchanged; HTTP/2 recovers 98.5% of plain text; **one connection carries 32 concurrent streams** on par with 32 connections (0.8% apart); 1 MB file at 1,306 MB/s |
| **WebSocket (done 2026-12-01)** | `/ws` echo endpoint on the backend, `--mode ws` on the client, `scripts/ws-benchmark.ps1`; measures round-trip latency, upgrade handshake rate, per-connection memory | RTT P99 2.19 ms (HTTP 2.12 ms), +0.59 ms per message; 1,725 handshakes/s; ~46 KB and 2 handles per connection (10k connections ≈ 450 MB). **The gateway is not the bottleneck — one client process saturates first (63k msg/s)** |
| **gRPC (done 2026-12-01)** | Hand-written gRPC stub (real protobuf frames + HTTP/2 trailers, zero added NuGet); `--mode grpc` on `GatewayBench`, four gRPC methods on `GatewayBenchBackend`, `scripts/grpc-benchmark.ps1`, and `Protocols` on `Gateway:Tls.Endpoints[]` to enable h2c | Unary: direct 102,813 vs gateway 35,835 rpc/s (34.9%), +0.557 ms P50; one connection with 32 streams = 97.6% of 32 connections; server stream 329k msg/s, bidi 166k msg/s; 1 MB at 243.1 MB/s; `grpc-status` and trailers-only errors all pass through. See [baseline section 8](Performance-Baseline.en.md#8-grpc-hand-written-stub-h2-multiplexing-and-trailers-2026-12-01) |
| **Path-label cardinality (done 2026-12-02)** | Added `Metrics.MaxPathLabels` (default 1000) and `gateway_metrics_path_labels{,_overflow_total}`; `scripts/pathlabels-benchmark.ps1` + `pathlabels.appsettings.json` | Before: one million labels meant 42.84 MB `/metrics` and a 150-second scrape; after: 1002 labels, 0.07 MB / 300 ms. See [baseline section 5.5](Performance-Baseline.en.md#55-path-label-cardinality-a-real-unbounded-accumulator-2026-12-02) |
| **NewLife dependency upgrade (done 2026-12-02)** | `NewLife.Core` 12.0.2026.1024 → 12.1.2026.1201, `NewLife.Agent` 10.18.2026.1024 → 10.19.2026.1201; adapts to Agent 10.19's "background StartWork + authenticated web panel" | All three TFMs build and the 45-item gate passes; the service host gained Start/Stop mutual exclusion to avoid a background-start/stop race; the panel stays off by default |
| **Read-only status page + Windows Event Log (done 2026-12-13)** | Two "zero-dependency moat" items picked from the competitor review: ①`/admin` read-only status page (inline HTML/CSS/JS, polls `/admin/status`, reuses redaction, GET-only with no embedded data or write ops, disable via `Admin:DashboardEnabled`) ②`Logging:EventLog` writes Warning+ to Event Viewer via `advapi32` P/Invoke, off by default, auto-skipped on non-Windows | 45→47 gate items pass; `/admin` smoke returns HTML+CSP, JS passes `node --check`; two-package rule intact |
| **Known performance gaps (remaining)** | Load testing in the real SCM service shape | Listed under section 3; never in the P0–P2 scope — "never measured", not "unfinished" |

## 3. Under evaluation

| Item | Value | Prerequisite |
| --- | --- | --- |
| ~~Windows Event Log output~~ done | Implemented via `advapi32` P/Invoke — zero new NuGet, two-package rule intact; Warning+, off by default | See section 2; deployment guide section 9 |
| ~~Lightweight WAF (rule set)~~ ✅ done | Ported Cube 6.17 built-in signatures (28 combined regexes / 29 scanner UAs / 34 honeypots / protocol anomalies), pure BCL with zero new packages | See section 2 and README 8.5; run in Mode=1 first to validate false positives |
| ~~Read-only dashboard page~~ done | Positioned as a "gateway runtime" page (throughput/memory/hot reload/governance), distinct from the Agent "process management" panel; browser polls `/admin/status` and reuses its redaction | See section 2 |
| ~~Dedicated gRPC validation~~ done | Verified with a hand-written stub, avoiding `Grpc.AspNetCore` and the NuGet constraint; results in baseline section 8 | — |
| ~~Throughput under self-managed TLS / HTTP/2~~ done | TLS costs 12.3%, h2 recovers to 98.5%, 1 MB at 1,306 MB/s; results in baseline section 6 | — |
| Load test in the real SCM service shape | All benchmarks run as a console app; under a service account (low privilege, no console, `ContentRoot=AppContext.BaseDirectory`) thread-pool and GC behaviour may differ | Needs a real machine and the manual account switch in section 7 of the deployment docs (no script dependency) |
| ~~Extend the soak to 4–8 h~~ ✅ 4 h and 8 h both done | 4 h: 195 million requests; 8 h: 436 million requests, zero failures, no leak; eight hours is the same league as four hours with nothing new | `scripts/soak.ps1 -DurationMinutes 480 -FirstPhaseMinutes 60` (1 h + 7 h), keeping `LogLevel=Warn` so the disk does not fill |

## 4. Done (archive for traceability)

| Item | Date | Note |
| --- | --- | --- |
| Full ingress governance middleware set | 2026-08 | Rate limit, CORS, auth, cache, circuit breaker, retry, IP filter, JWT |
| Config hot reload + validation gate | 2026-11-20 | NewLife.Core watcher + fingerprint de-dup + rollback on invalid config |
| Governance metrics in `/metrics` | 2026-11-23 | Prometheus text + `governance` node |
| Test gate (22 assertions) | 2026-11-23 | Zero-NuGet console runner, wired into CI |
| nginx converter, tier 1 | 2026-11-23 | include/map/rewrite/multi-server + `--diff-config` |
| Architecture diagrams (PNG + collapsed Mermaid) | 2026-11-23 | Static images that do not depend on a Mermaid renderer |
| Windows Service assessment | 2026-11-23 | See section 1 above |
| Performance baseline + P0 | 2026-12-01 | See section 2 and [Performance Baseline](Performance-Baseline.en.md); also fixed the retry middleware's global buffering that broke SSE streaming |
| Read-only status page + Windows Event Log | 2026-12-13 | Self-contained `/admin` HTML page; P/Invoke event-log sink (Warning+, off by default) |
| Config snapshots / rollback / audit | 2026-12-13 | Archive the last live config before every successful reload; diff audit + SHA tamper check + hard caps; one-click rollback through the same validation gate. Top-tier competitor gap, pure BCL with zero new dependencies |
| WAF threat detection | 2026-12-13 | Ported the ThreatDetector signature set from NewLife.Cube 6.17.2026.1202 (combined regexes / scanners / honeypots / protocol anomalies), zero new NuGet; four modes + auto-block + exemptions + `gateway_waf_*` metrics. ScanBody off by default to protect SSE/WS/gRPC streaming; tests 48→50 |

---

> See also: [Performance Baseline and P0](Performance-Baseline.en.md) · [Windows Service Deployment Assessment](Windows-Service-NewLifeAgent-Assessment.en.md) · [System Architecture](Architecture.en.md) · [IIS Deployment Guide](IIS-Deployment.en.md)
