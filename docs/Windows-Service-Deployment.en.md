# Windows Service Deployment Guide (NewLife.Agent)

Run the gateway as a **Windows service**, with no IIS dependency. Best for: machines where IIS
cannot be installed, workloads needing process-level self-healing, or environments that want the
same hosting logic on Windows, Linux and containers.

> Companion docs: [IIS Deployment Guide](IIS-Deployment.en.md) · [Windows Service Assessment](Windows-Service-NewLifeAgent-Assessment.en.md) ·
> [System Architecture](Architecture.en.md) · **中文版：[Windows 服务部署指南](Windows-Service-Deployment.zh-CN.md)**
>
> Targets `net6.0` / `net8.0` / `net10.0` (examples use `net10.0`).
>
> **Status**: S1 (working host) is complete and smoke-tested. S2 is **closed** — **TLS endpoints (store
> first, pfx fallback, SNI)** and the **configurable drain window** are implemented and verified end to
> end. The service account and directory ACLs are **manual steps** (section 7; no script ships with the
> package — see the rationale there). Load testing and full on-machine acceptance belong to S3.

---

## 1. Prerequisites

- Windows Server 2012 or later.
- **Only the ASP.NET Core Runtime** is required — **no IIS, no Hosting Bundle**.
- Installing the service requires **administrator** rights.

```powershell
dotnet --list-runtimes   # expect Microsoft.AspNetCore.App 10.x
```

---

## 2. Publish

```bash
dotnet publish src/DotNet.Yarp.Reverse.Proxy.Gateway.Service -c Release -f net10.0 -o "C:\gateway"
```

The artifact is deliberately different from the IIS one:

| File | Purpose |
| --- | --- |
| `DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe` / `.dll` | service host |
| `DotNet.Yarp.Reverse.Proxy.Gateway.Hosting.dll` | shared application layer (pipeline, validation, LB policy) |
| `DotNet.Yarp.Reverse.Proxy.Gateway.Core.dll` | governance kernel |
| `NewLife.Agent.dll` | service framework (**service artifact only**) |
| `appsettings.json` | **the same source file** as the Web project (linked, never drifts) |
| `Config\Agent.config` | service metadata and health thresholds (second config system) |
| `wwwroot\` | static landing page |

> There is **no `web.config`** — this host does not go through IIS.

---

## 3. Install and uninstall

In an **administrator** PowerShell, from the publish directory:

```powershell
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -install    # install + start
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -status
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -stop
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -start
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -restart
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -uninstall  # stop + uninstall
```

Service name: **`YarpGateway`** (change `ServiceName` in `Config\Agent.config`). For multiple
instances on one machine, give each a distinct name, directory and port.

---

## 4. Three ways to run

| Mode | Command | Use |
| --- | --- | --- |
| System service | installed, then started by SCM with `-s` | production |
| Foreground | `.\...Service.exe` (**no arguments**) | troubleshooting, containers, CI smoke |
| Simulated run | `.\...Service.exe -run` | development (**needs an interactive terminal**) |

> The no-argument path is an intentional compatibility contract: `dotnet <dll>` starts the gateway.
> Without it, Agent would interpret "no arguments" as "open the interactive menu" and throw in a
> console-less environment.

---

## 5. Listening address and HTTPS

Two modes, pick one:

| Mode | Switch | Where the binding comes from |
| --- | --- | --- |
| Framework (default) | `Gateway:Tls:Enabled = false` | `--urls` → `ASPNETCORE_URLS` → default `http://localhost:5000` |
| **Host owns transport** | `Gateway:Tls:Enabled = true` | **only `Gateway:Tls:Endpoints`**; `--urls` / `ASPNETCORE_URLS` are ignored (the startup log says so) |

### 5.1 Framework mode (default, standard ASP.NET Core rules)

Precedence:

1. command line: `.\...Service.exe --urls "http://0.0.0.0:8080"`
2. environment variable: `ASPNETCORE_URLS=http://0.0.0.0:8080`
3. default `http://localhost:5000`

For production under SCM, set the variable at machine scope so the service process sees it:

```powershell
[Environment]::SetEnvironmentVariable("ASPNETCORE_URLS", "http://0.0.0.0:80", "Machine")
```

> `http://0.0.0.0:80` and IIS port 80 are **mutually exclusive**. See
> [assessment section 4.2](Windows-Service-NewLifeAgent-Assessment.en.md).

### 5.2 Host-owned TLS: certificate store first, pfx as fallback

`Gateway:Tls` lets the gateway listen on 443 and present the certificate itself — no IIS, no
upstream load balancer needed:

```json
"Gateway": {
  "Tls": {
    "Enabled": true,
    "Endpoints": [
      {
        "Name": "https",
        "Address": "0.0.0.0",
        "Port": 443,
        "Certificate": {
          "Subject": "CN=gw.example.com",
          "StoreName": "My",
          "StoreLocation": "LocalMachine"
        },
        "Sni": {
          "api.example.com": {
            "Subject": "CN=api.example.com",
            "StoreName": "My",
            "StoreLocation": "LocalMachine"
          }
        }
      },
      { "Name": "http", "Address": "0.0.0.0", "Port": 80 }
    ]
  }
}
```

| Field | Meaning |
| --- | --- |
| `Address` | IP literal, `*`, `0.0.0.0` (IPv4 only) or `::` (any IPv6, dual stack). **Host names are rejected.** |
| `Port` | 1–65535. |
| `Protocols` | Optional: `Http1` / `Http2` / `Http1AndHttp2`; empty means Kestrel's default. **A plaintext endpoint serving gRPC must set `Http2`** (h2c prior knowledge); invalid values fail before startup. |
| `Certificate` | Leave empty to make the endpoint plain HTTP. |
| `Subject` | Subject match: `CN=gw.example.com` or a bare host name (matched against CN / SAN). |
| `Thumbprint` | SHA-1 thumbprint (spaces allowed). The precise way to pin one certificate during rotation; wins over `Subject`. |
| `StoreName` / `StoreLocation` | Defaults: `My` / `LocalMachine`. |
| `PfxPath` / `PfxPassword` | File fallback. Relative paths resolve against the `appsettings.json` directory; the password supports `${ENV_NAME}`. |
| `Sni` | Per-host certificates on one port, equivalent to nginx `server_name + ssl_certificate`; unmatched names fall back to `Certificate`. |

**Source precedence**: if `Subject`/`Thumbprint` is set the store is queried; only when nothing
matches and `PfxPath` exists does it fall back to the file — **and the fallback reason is logged**
(no silent degradation). Neither configured → startup fails.

**Cleartext HTTP/2 (h2c) and gRPC**: terminating TLS at a front load balancer and forwarding h2c is a
common topology — and one IIS cannot provide. A plaintext endpoint has no ALPN, so Kestrel's default
`Http1AndHttp2` only serves HTTP/1.1; `Protocols: "Http2"` is required explicitly:

```json
"Endpoints": [
  { "Name": "grpc-h2c", "Address": "127.0.0.1", "Port": 8080, "Protocols": "Http2" },
  { "Name": "http",     "Address": "127.0.0.1", "Port": 8081 }
]
```

One cleartext port cannot serve h2c and HTTP/1.1 simultaneously (without ALPN there is no per-connection
negotiation), so put gRPC on its own port and keep `/health`, `/metrics` and `/admin/status` on another.
`--test-config` warns about plaintext endpoints that do not opt into Http2. The upstream cluster must
also set `HttpRequest.Version=2` + `HttpRequest.VersionPolicy=RequestVersionExact`, or YARP forwards
over HTTP/1.1 and the h2c backend rejects the call. See `scripts/grpc.appsettings.json` for a complete
example and [baseline section 8](Performance-Baseline.en.md#8-grpc-hand-written-stub-h2-multiplexing-and-trailers-2026-12-01)
for measurements.

**Never put a pfx password in the file**:

```powershell
[Environment]::SetEnvironmentVariable("GW_PFX_PASSWORD", "***", "Machine")
```

```json
{ "PfxPath": "certs/gw.pfx", "PfxPassword": "${GW_PFX_PASSWORD}" }
```

A missing variable is a hard error naming the variable, instead of silently loading with an empty
password (both cases produce the same unhelpful "password incorrect").

**Rotation**: with the store approach, replace the same-named certificate in `certlm.msc` and run
`-restart` (endpoints and certificates are read at startup; hot reload does not rebind ports). When
several certificates match, the one with a private key and the latest expiry wins.

**Two independent checks**:

1. `--test-config` really loads the certificate (service host path) — missing file, wrong password
   or unusable private key all fail before deployment;
2. the process validates again at startup, **before it starts listening** — so you never get
   "service reports running, 443 aborts every handshake".

> The IIS host ignores `Gateway:Tls` (IIS terminates TLS) and `--test-config` prints an explicit
> warning instead of pretending it took effect. Both hosts share one `appsettings.json`; if the IIS
> side also loaded certificates, CI would need production certificates just to pass precheck.

### 5.3 Private-key permissions: the quietest trap

"Has a private key" is not "the key works". If a certificate was imported without persisting the
key (hand-rolled scripts, some export/import flows), `HasPrivateKey` is still `true` but every
handshake is aborted — clients only see the connection drop.

This build turns that into a **startup failure** with an actionable message:

```
certificate 'CN=gw.example.com' has a private key that cannot be opened: Keyset does not exist.
Re-import it with the key persisted (certlm.msc -> Import with private key, or certutil -importPFX),
and grant the service account read access to the key.
```

Do it right:

- import with the key persisted (`certlm.msc` import wizard, or `certutil -importPFX`);
- if the service runs as a low-privilege account (`NetworkService` …), grant it explicitly:
  `certlm.msc` → certificate → All Tasks → **Manage Private Keys** → add the account with *Read*.

### 5.4 Shutdown and drain window

```json
"Gateway": { "Shutdown": { "DrainSeconds": 30 } }
```

| Value | Behaviour |
| --- | --- |
| default `30` | stop accepting new connections, then wait up to 30 s for in-flight requests |
| `0` | stop immediately (cuts responses in flight; only for pure APIs without long connections) |
| `>600` | rejected by precheck and clamped to 600 (a typo must not prevent the service from stopping) |

- the value drives both `HostOptions.ShutdownTimeout` and `ServiceBase.StopWork`, so they cannot drift;
- **hot reload applies here too**: `GatewayOptions` is an in-place singleton read at stop time, so
  you can shrink the window without a restart;
- SCM waits 30 s by default for a service to exit
  (`HKLM\SYSTEM\CurrentControlSet\Control\ServicesPipeTimeout`). Leave headroom — **keep it ≤ 20 s**,
  otherwise `sc stop` reports a timeout while the process is still draining;
- long-lived connections (SSE / WebSocket / large downloads) are exactly what this window is for:
  inside it they finish gracefully, outside it they are cut.

---

## 6. Configuration

Two files, two responsibilities — do not mix them:

| File | Scope | Activation |
| --- | --- | --- |
| `appsettings.json` | routes / clusters / every governance option | **hot reload on save** (≤1 s, invalid config rejected by the validation gate) |
| `Config\Agent.config` | service name, health thresholds, watchdog, panel | requires a service restart |

Hot reload behaves exactly as under IIS (same `GatewayHotReload`):

```powershell
Invoke-RestMethod http://localhost/admin/status | Select-Object -ExpandProperty hotReload
Invoke-RestMethod -Method Post http://localhost:5000/admin/reload   # manual fallback, localhost only
```

### 6.1 The built-in Agent panel is off

`EnableWebPanel=false` ships as the default. Agent 10.19 already tightened the panel to
first-run local admin password + PBKDF2 salted hash + full authentication and login throttling by
default; remote plaintext access now requires explicit `AllowInsecureRemote=true`. It still opens
port 5580, though — on a public reverse proxy, one fewer control plane means one fewer attack path.
The gateway already exposes `GET /metrics` and `GET /admin/status`. If you really need process-level
management, set `EnableWebPanel=true`, set a strong password locally (or pre-seed a `WebPassword`
hash), and keep `WebBind=127.0.0.1`. Do not use the old `WebAuthLevel` — it was removed in 10.19.

### 6.2 Process-level self-healing (something IIS cannot do)

```xml
<MaxMemory>0</MaxMemory>      <!-- restart when working set exceeds N MB; 0 = unlimited -->
<MaxThread>1000</MaxThread>
<MaxHandle>10000</MaxHandle>
<AutoRestart>0</AutoRestart>  <!-- scheduled restart in minutes; 0 = off -->
<RestartTimeRange>02:00-05:00</RestartTimeRange>
<WatchDog></WatchDog>         <!-- comma-separated services to guard -->
```

Start with generous thresholds, observe for a week, then tighten.

---

## 7. Service account (manual, no script shipped)

Agent installs as **`LocalSystem`** by default — too privileged for a public gateway. Change it:

```powershell
# 1) install (elevated PowerShell, or right-click the exe -> Run as administrator)
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -install

# 2) switch to a built-in low-privilege account
sc.exe config YarpGateway obj= "NT AUTHORITY\NetworkService" password= ""
```

Re-granting is mandatory afterwards — **all four locations**. Missing any one of them shows up as
"starts but does not quite work", often without a clear error:

| Location | Permission | Symptom when missing |
| --- | --- | --- |
| Publish directory | Read + Execute | Service will not start (event log 7000/7009) |
| `Config\` | Write | Startup aborts — Agent generates `Agent/Core/Socket.config` on first run; a read-only dir fails immediately |
| `Log\` | Write | Starts fine, but file logs vanish silently (`XTrace` cannot write and does not complain) |
| Certificate private key | Read | Starts fine, TLS handshake fails (only `certlm` can grant this; `icacls` cannot reach it) |

```powershell
$dir  = 'C:\Gateway'
$acct = 'NT AUTHORITY\NetworkService'

icacls $dir            /grant "${acct}:(OI)(CI)RX"   # read + execute
icacls "$dir\Config"   /grant "${acct}:(OI)(CI)M"    # modify: Agent/Core/Socket.config generation
icacls "$dir\Log"      /grant "${acct}:(OI)(CI)M"    # modify: log writes
```

Certificate private key: `certlm.msc` → certificate → All Tasks → Manage Private Keys → add the
account with **Read**. Using a pfx file instead of the store skips this step, but the pfx itself must
be readable by the account (covered by the publish-directory ACL).

> **Why no install script**: `NewLife.Agent`'s `-install` requires an **elevated interactive context** —
> the official flow is "right-click → Run as administrator". Wrapping it in PowerShell only adds a
> failure point: a user may double-click the script from a non-elevated shell, and UAC cannot prompt
> in a non-interactive session (it fails silently). A script would not replace validation on the
> target machine either. So the manual steps stay — but all four ACL targets are spelled out, because
> that is the **only part that fails silently**.

---

## 8. Verify

```powershell
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -status

Invoke-WebRequest http://localhost/ -SkipHttpErrorCheck
Invoke-WebRequest http://localhost/health -SkipHttpErrorCheck
Invoke-WebRequest http://localhost/metrics -SkipHttpErrorCheck
Invoke-WebRequest http://localhost/admin/status -SkipHttpErrorCheck   # localhost only
Invoke-WebRequest http://localhost/api/health -SkipHttpErrorCheck     # proxy path
```

### 8.1 Preflight (the equivalent of `nginx -t`)

```powershell
# The service host really loads certificates; missing files, bad passwords and unusable
# private keys all fail here, before the service is installed.
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe --test-config
# prints "Configuration OK" (exit code 0); warnings are prefixed with "WARNING:" (e.g. expired cert)
```

Run this before every deployment: it catches "config is right but the certificate isn't installed"
and "the key was imported without persisting it", which otherwise only surface during a handshake.

### 8.2 TLS self-check

```powershell
openssl s_client -connect localhost:443 -servername gw.example.com
openssl s_client -connect localhost:443 -servername api.example.com | openssl x509 -noout -subject
```

Then confirm in a browser that `https://gw.example.com/health` shows no certificate warning.
`--test-config` prints the expiry date; rotating is just replace the certificate and `-restart`,
no configuration change needed.

---

## 9. Logs and troubleshooting

| Location | Content |
| --- | --- |
| `Log\*.log` | XTrace runtime log, including "gateway started / stopping" lifecycle lines |
| Startup diagnostics (console / log) | "listening endpoint configured: https://… (subject, thumbprint, validity)" and "drain window N s" — the first lines to read when TLS misbehaves |
| Event Viewer → Windows Logs → Application | install/start failures |
| Event Viewer (opt-in) | runtime Warning/Error entries (source `DotNet.Yarp.Gateway`) — see below |
| `GET /admin` | human-readable read-only status page (throughput, memory, hot reload, rate limit / breaker / cache / retry, status codes), auto-refreshing |
| `GET /admin/status` | `hotReload.lastError` explains rejected config |

**Also log errors to Event Viewer** (optional): set `Logging:EventLog:Enabled=true` in
`appsettings.json`; the gateway then writes Warning-and-above entries to the Application log
(source `DotNet.Yarp.Gateway`, overridable via `Logging:EventLog:Source`). Off by default,
Warning+ only, implemented through the system `advapi32` with **no new NuGet dependency**.
This lets operators filter by source in Event Viewer instead of digging through `Log\` files first;
it runs alongside file logging without replacing it. Automatically skipped on non-Windows.

**Enable WAF (optional)**: set `Gateway:Waf:Enabled=true` (off by default). Before going live, run in
`Gateway:Waf:Mode=1` (observe) against real traffic and check `gateway_waf_detected_by_category_total`
on `/metrics` to rule out false positives, then switch to `Mode=2` (block). `Mode=3` (auto) temporarily
blocks an IP after repeated strikes. Body scanning (`Waf:ScanBody`) is off by default because it buffers
the body and breaks SSE/WebSocket/gRPC streaming; enable it only for small form endpoints. Blocked
requests return 403, and `governance.waf` on `/admin/status` shows the current mode, blocked IP count and
global-tightening state.

Order: check `Log\` for "gateway started" → check the logged `Content root path` points at the
publish directory → open `GET /admin` for a live overview → check `hotReload` and `governance.waf` on `/admin/status`.

> Under a service the working directory is `C:\Windows\System32`. The host pins ContentRoot to the
> application directory, so `appsettings.json` is always found. If you change the startup path,
> verify the logged `Content root path` is not `System32` — otherwise you get "service running but
> every route 404s".

---

## 10. Relationship to the IIS deployment

Same code, same `appsettings.json`, two host projects:

| Artifact | Host | Prerequisites |
| --- | --- | --- |
| `gateway-<tfm>-v<version>.zip` | `Gateway.Web` | IIS + ANCM + Hosting Bundle |
| `gateway-service-<tfm>-v<version>.zip` | `Gateway.Service` | .NET runtime only |

Pick one per machine (port 80 is exclusive); different machines may use different modes.
Functionally identical — middleware order is owned by `Gateway.Hosting`, and neither host is
allowed to add or remove middleware on its own.

---

## 11. Upgrade and rollback

```powershell
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -stop
Copy-Item -Path "<new-publish>\*" -Destination "C:\gateway" -Recurse -Force
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -start
Invoke-WebRequest http://localhost/health -SkipHttpErrorCheck
```

Stop the service first — the `.exe`/`.dll` are locked while running. To preview config changes:

```powershell
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe --diff-config C:\candidate-appsettings.json
# exit 0 = identical, 1 = differences, 2 = bad arguments/JSON
```

---

## 12. Known limitations

| Item | Status | Plan |
| --- | --- | --- |
| TLS certificates | standardised: `Gateway:Tls` (store first, pfx fallback, SNI) | done (verified end to end) |
| Shutdown drain | configurable: `Gateway:Shutdown:DrainSeconds` (0–600) | done |
| Service account | defaults to `LocalSystem`, manual `sc config` | S2 install script + ACLs |
| Load testing | not done | S3 (IIS vs Service, same config) |
| Real SCM lifecycle | commands and startup path verified; no power-loss/reboot drill | S3 |

---

> See also: [Windows Service Assessment](Windows-Service-NewLifeAgent-Assessment.en.md) ·
> [Roadmap and Backlog](Roadmap.en.md)
