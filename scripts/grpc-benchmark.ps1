<#
.SYNOPSIS
  gRPC 压测：一元/服务端流/双向流/大消息 + 单连接多路复用 + trailer 正确性。

.DESCRIPTION
  为什么不用 Grpc.Net.Client：项目有"整个解决方案最多两个 NuGet"的硬约束。
  gRPC 的开销其实全在 HTTP/2 上（帧、流、trailer），协议库只是代码生成和错误映射。
  所以后端与客户端都用手写的 gRPC 存根：真正的 application/grpc 帧格式、
  真正的 HTTP/2 trailer（grpc-status），而不是"用一个看起来像 gRPC 的普通 POST"。

  要回答的问题：
    1) 网关给一元 gRPC 加了多少固定开销（与直连同一后端对照）
    2) 单条 h2 连接上 32 路并发是否打折（多路复用的意义就在这里）
    3) 流式与大消息是否被中间某个中间件缓冲（看每帧延迟与 1MB 带宽）
    4) grpc-status 与 grpc-message 有没有被代理吞掉（这是 gRPC 兼容性的硬判据）

  入口 h2c（明文 HTTP/2）与上游 h2c 都需要显式配置，见 scripts/grpc.appsettings.json。
  每组之间交替正反序、丢弃第 1 轮，避免单轮 ±13% 噪声造成假结论。

  产出（默认 .artifacts/grpc）：out/ 每组 JSON 明细 + 汇总 md。

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts/grpc-benchmark.ps1
  powershell -ExecutionPolicy Bypass -File scripts/grpc-benchmark.ps1 -Rounds 3 -Duration 10 -Concurrency 64
#>
param(
    [int]$Concurrency = 32,
    [int]$Duration = 6,
    [int]$Warmup = 2,
    [int]$Rounds = 2,
    [int]$BigSize = 1048576,
    [int]$BigConcurrency = 8,
    [string]$BackendPort = "5101",
    [string]$GrpcBackendPort = "5102",
    [string]$GrpcPort = "8080",
    [string]$AdminPort = "8081",
    [string]$OutDir = ".artifacts/grpc",
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
$started = @()
$cores = [Environment]::ProcessorCount

function Wait-Health {
    param([string]$Url, [int]$TimeoutSeconds = 40)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $resp = Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec 2
            if ($resp.StatusCode -eq 200) { return }
        } catch {
            # 服务还没起来
        }
        Start-Sleep -Milliseconds 300
    }
    throw "服务在 $TimeoutSeconds 秒内没有就绪：$Url"
}

function Stop-ProcessQuiet {
    param($Process)
    try { Stop-Process -Id $Process.Id -Force -ErrorAction SilentlyContinue } catch { }
    try { $Process.WaitForExit(5000) | Out-Null } catch { }
}

# 只量化网关进程的峰值内存：gRPC 连接数不多，这里主要看大消息是否把内存顶上去。
function Measure-Peak {
    param([int]$ProcessId, [int]$Seconds)
    return Start-Job -ScriptBlock {
        param($id, $sec)
        $peakWs = 0L; $peakHandles = 0
        $deadline = (Get-Date).AddSeconds($sec)
        while ((Get-Date) -lt $deadline) {
            try {
                $p = Get-Process -Id $id -ErrorAction Stop
                if ($p.WorkingSet64 -gt $peakWs) { $peakWs = $p.WorkingSet64 }
                if ($p.HandleCount -gt $peakHandles) { $peakHandles = $p.HandleCount }
            } catch { break }
            Start-Sleep -Milliseconds 400
        }
        [pscustomobject]@{ PeakWsMB = [math]::Round($peakWs / 1MB, 1); PeakHandles = $peakHandles }
    } -ArgumentList $ProcessId, $Seconds
}

try {
    New-Item -ItemType Directory -Force -Path (Join-Path $OutDir "out") | Out-Null
    $gwDir = Resolve-Path (Join-Path $OutDir "gateway") -ErrorAction SilentlyContinue

    if (-not $SkipPublish) {
        Write-Host "[1/5] 发布服务宿主、gRPC 后端与客户端 ..." -ForegroundColor Yellow
        # 必须是 Service 宿主：Gateway:Tls（h2c 端点）只在 ownsTransport=true 时被消费。
        & dotnet publish "src/DotNet.Yarp.Reverse.Proxy.Gateway.Service" -c Release -f net10.0 `
            -o (Join-Path $OutDir "gateway") -p:DebugType=none -p:DebugSymbols=false | Out-Null
        & dotnet publish "tools/GatewayBenchBackend" -c Release -o (Join-Path $OutDir "backend") | Out-Null
        & dotnet publish "tools/GatewayBench" -c Release -o (Join-Path $OutDir "bench") | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "发布失败" }
        $gwDir = (Resolve-Path (Join-Path $OutDir "gateway")).Path
    }
    if (-not $gwDir) { throw "找不到 $OutDir/gateway，先跑一次不带 -SkipPublish 的命令" }

    # PS 5.1 默认按 ANSI(GBK) 读 UTF-8 JSON，中文注释会让 ConvertFrom-Json 报"应为逗号"。
    $cfg = Get-Content "scripts/grpc.appsettings.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    [System.IO.File]::WriteAllText(
        (Join-Path $gwDir "appsettings.json"), ($cfg | ConvertTo-Json -Depth 12),
        (New-Object System.Text.UTF8Encoding($false)))

    # 日志级别只认 Config/Core.config（appsettings 的 Logging 管不到 XTrace）。
    # 不调到 Warn，几万条 PROXY 行本身就会成为瓶颈并扭曲延迟。
    $coreCfg = Join-Path $gwDir "Config/Core.config"
    if (Test-Path $coreCfg) {
        $text = [System.IO.File]::ReadAllText($coreCfg, [System.Text.Encoding]::UTF8)
        $text = [regex]::Replace($text, '<LogLevel>.*?</LogLevel>', '<LogLevel>Warn</LogLevel>')
        [System.IO.File]::WriteAllText($coreCfg, $text, (New-Object System.Text.UTF8Encoding($false)))
    }

    Write-Host "[2/5] 启动后端（HTTP/1.1 $BackendPort + h2c $GrpcBackendPort）与网关 ..." -ForegroundColor Yellow
    $backend = Start-Process dotnet -ArgumentList @(
        (Join-Path $OutDir "backend/GatewayBenchBackend.dll"), "--port", $BackendPort, "--grpc-port", $GrpcBackendPort
    ) -PassThru -WindowStyle Hidden
    $started += $backend
    Wait-Health "http://127.0.0.1:$BackendPort/health"

    # 无参数 = 直接前台运行（Service 宿主的三分流之一）。ContentRoot 取 AppContext.BaseDirectory，
    # 所以必须指定 WorkingDirectory；不能传 --contentRoot，那会进 Agent 参数分支。
    $gateway = Start-Process dotnet -ArgumentList @(
        (Join-Path $gwDir "DotNet.Yarp.Reverse.Proxy.Gateway.Service.dll")
    ) -WorkingDirectory $gwDir -PassThru -WindowStyle Hidden
    $started += $gateway
    # 健康检查走 8081（HTTP/1.1 端点）；8080 是 h2c-only，Invoke-WebRequest 连不上是正常的。
    Wait-Health "http://127.0.0.1:$AdminPort/health"
    Write-Host "      两端就绪（8080 仅 h2 / 8081 HTTP/1.1）" -ForegroundColor DarkGray

    $benchDll = Join-Path $OutDir "bench/GatewayBench.dll"
    $direct = "http://127.0.0.1:$GrpcBackendPort/grpc/bench.Echo/"
    $gw = "http://127.0.0.1:$GrpcPort/grpc/bench.Echo/"

    $scenarios = @(
        @{ Label = "grpc-unary-direct"; Url = "${direct}Unary";        Call = "unary";         Workers = $Concurrency;   Conn = 0; Size = 64;     Count = 1;  Expect = 0 }
        @{ Label = "grpc-unary";        Url = "${gw}Unary";             Call = "unary";         Workers = $Concurrency;   Conn = 0; Size = 64;     Count = 1;  Expect = 0 }
        # 同一并发、只把连接数压到 1：32 路流复用一条 h2 连接，这才是 h2 该比较的形状。
        @{ Label = "grpc-unary-mux";    Url = "${gw}Unary";             Call = "unary";         Workers = $Concurrency;   Conn = 1; Size = 64;     Count = 1;  Expect = 0 }
        @{ Label = "grpc-server-stream";Url = "${gw}ServerStream";      Call = "server-stream"; Workers = $Concurrency;   Conn = 0; Size = 64;     Count = 10; Expect = 0 }
        @{ Label = "grpc-bidi";         Url = "${gw}Bidi";              Call = "bidi";          Workers = $Concurrency;   Conn = 0; Size = 64;     Count = 10; Expect = 0 }
        @{ Label = "grpc-big";          Url = "${gw}Unary";             Call = "unary";         Workers = $BigConcurrency; Conn = 0; Size = $BigSize;Count = 1; Expect = 0 }
        # 正确性用例：trailers-only 的 NOT_FOUND(5)，必须原样到达客户端。
        @{ Label = "grpc-fail";         Url = "${gw}Fail";              Call = "fail";          Workers = $Concurrency;   Conn = 0; Size = 64;     Count = 1;  Expect = 5 }
    )

    Write-Host "[3/5] 开始压测（$Rounds 轮，每组 $Duration s，预热 $Warmup s）..." -ForegroundColor Yellow
    $all = @()

    foreach ($round in 1..$Rounds) {
        $order = if ($Rounds -gt 1 -and $round % 2 -eq 0) { @($scenarios[($scenarios.Count - 1)..0]) } else { $scenarios }
        Write-Host "  === 第 $round 轮（$(if ($round % 2 -eq 0) { '反序' } else { '正序' })）===" -ForegroundColor Magenta

        foreach ($s in $order) {
            $outFile = Join-Path $OutDir "out/$($s.Label)-r$round.json"
            $argv = @($benchDll,
                "--url", $s.Url, "--mode", "grpc", "--grpc-call", $s.Call,
                "--grpc-size", $s.Size, "--grpc-count", $s.Count,
                "--concurrency", $s.Workers, "--duration", $Duration, "--warmup", $Warmup,
                "--label", $s.Label, "--out", $outFile)
            if ($s.Conn -gt 0) { $argv += @("--connections", $s.Conn) }

            $sample = Measure-Peak -ProcessId $gateway.Id -Seconds ($Duration + $Warmup + 5)
            # 每次重新取进程对象：Process 实例会缓存 TotalProcessorTime。
            $cpu0 = (Get-Process -Id $gateway.Id).TotalProcessorTime
            $wall0 = Get-Date
            & dotnet @argv | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "压测失败：$($s.Label)（轮次 $round）" }
            $wall1 = Get-Date
            $cpu1 = (Get-Process -Id $gateway.Id).TotalProcessorTime
            $peak = Receive-Job -Job $sample -Wait -AutoRemoveJob

            $elapsed = ($wall1 - $wall0).TotalSeconds
            $avgCpu = 0.0
            if ($elapsed -gt 0) { $avgCpu = 100.0 * ($cpu1 - $cpu0).TotalSeconds / ($elapsed * $cores) }

            $r = Get-Content $outFile -Raw -Encoding UTF8 | ConvertFrom-Json
            $observed = [string]$r.grpcStatusObserved
            $missing = [int]$r.grpcStatusMissing
            $mismatch = [int]$r.grpcStatusMismatch
            $errors = [int]$r.errors
            $fromHeader = [int]$r.grpcStatusFromHeader
            $requests = [int]$r.requests

            # 正确性硬判据：gRPC 响应必须有结束状态，且等于预期。
            # 这一条失败就把整个基准标成无效——"吞吐高但 trailer 丢了"不是能用的网关。
            if ($missing -ne 0 -or $mismatch -ne 0 -or $observed -ne [string]$s.Expect) {
                throw "$($s.Label)：grpc-status 不正确（观测 $observed / 期望 $($s.Expect)，缺失 $missing，不符 $mismatch）"
            }
            # 成功响应必须从真正的 trailer 读到状态；Fail 是 trailers-only，状态本来就在 header 里。
            if ($s.Call -eq 'fail') {
                if ($fromHeader -ne $requests) { throw "$($s.Label)：trailers-only 状态未从 header 读到（$fromHeader/$requests）" }
            } elseif ($fromHeader -ne 0) {
                throw "$($s.Label)：$fromHeader 次 grpc-status 来自普通响应头而非 trailer"
            }
            if ($errors -ne 0) { throw "$($s.Label)：有 $errors 次调用失败，数据不可用于对比" }

            $all += [pscustomobject]@{
                Round = $round; Label = $s.Label; Workers = $s.Workers; Conn = $s.Conn
                Rps = $r.rps; MsgPerSec = $r.grpcMessagesPerSecond
                P50 = $r.latencyMs.p50; P99 = $r.latencyMs.p99
                MbPerSec = $r.mbPerSecond
                Status = $observed; Missing = $missing; Mismatch = $mismatch; FromHeader = $fromHeader
                PeakWsMB = $peak.PeakWsMB; CpuPercent = [math]::Round($avgCpu, 1)
            }
        }
    }

    Write-Host "[4/5] 汇总 ..." -ForegroundColor Yellow
    $use = if ($Rounds -gt 1) { $all | Where-Object { $_.Round -gt 1 } } else { $all }
    $summary = $use | Group-Object Label | ForEach-Object {
        $g = $_.Group
        [pscustomobject]@{
            Label      = $_.Name
            Workers    = ($g | Select-Object -First 1).Workers
            Conn       = ($g | Select-Object -First 1).Conn
            Rps        = [math]::Round((($g | Measure-Object Rps -Average).Average), 0)
            MsgPerSec  = [math]::Round((($g | Measure-Object MsgPerSec -Average).Average), 0)
            P50        = [math]::Round((($g | Measure-Object P50 -Average).Average), 3)
            P99        = [math]::Round((($g | Measure-Object P99 -Average).Average), 3)
            MbPerSec   = [math]::Round((($g | Measure-Object MbPerSec -Average).Average), 1)
            Status     = ($g | Select-Object -First 1).Status
            FromHeader = ($g | Select-Object -First 1).FromHeader
            PeakWsMB   = [math]::Round((($g | Measure-Object PeakWsMB -Average).Average), 1)
            Cpu        = [math]::Round((($g | Measure-Object CpuPercent -Average).Average), 1)
        }
    }
    $ordered = foreach ($s in $scenarios) { $summary | Where-Object { $_.Label -eq $s.Label } }

    $stamp = Get-Date -Format "yyyyMMdd-HHmmss"
    $report = Join-Path $OutDir "out/grpc-$stamp.md"
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("# gRPC（手写 stub）压测 $stamp")
    $lines.Add("")
    $note = if ($Rounds -gt 1) { "汇总丢弃第 1 轮；偶数轮反序抵消顺序偏差" } else { "单轮，仅供参考" }
    $lines.Add("机器：$cores 逻辑核 / dotnet $(dotnet --version) / 每组 $Duration s、预热 $Warmup s、$Rounds 轮（$note）")
    $lines.Add("入口：h2c 明文 HTTP/2（$GrpcPort，Protocols=Http2）；上游 h2c（$GrpcBackendPort）。`$Gateway:Tls` 只由服务宿主消费。")
    $lines.Add("判据：每条调用必须拿到 grpc-status（0 或 Fail 用例的 5）；缺失/不符即整组作废。")
    $lines.Add("")
    $lines.Add("| 场景 | 并发 | 连接 | 调用/秒 | 消息/秒 | P50 ms | P99 ms | 回包 MB/s | grpc-status | 网关峰值内存 | 网关 CPU |")
    $lines.Add("|---|---|---|---|---|---|---|---|---|---|---|")
    foreach ($r in $ordered) {
        $isDirect = $r.Label -eq "grpc-unary-direct"
        $mem = if ($isDirect) { "—" } else { "$($r.PeakWsMB) MB" }
        $cpu = if ($isDirect) { "—" } else { "$($r.Cpu)%" }
        $conn = if ($r.Conn -gt 0) { "$($r.Conn)（复用）" } else { "$($r.Workers)" }
        $lines.Add("| $($r.Label) | $($r.Workers) | $conn | $($r.Rps) | $($r.MsgPerSec) | $($r.P50) | $($r.P99) | $($r.MbPerSec) | $($r.Status) | $mem | $cpu |")
    }
    $lines.Add("")

    $get = { param($n) $ordered | Where-Object { $_.Label -eq $n } | Select-Object -First 1 }
    $direct = & $get "grpc-unary-direct"
    $gw1 = & $get "grpc-unary"
    $mux = & $get "grpc-unary-mux"
    $stream = & $get "grpc-server-stream"
    $bidi = & $get "grpc-bidi"
    $big = & $get "grpc-big"

    if ($direct -and $gw1 -and $direct.Rps -gt 0) {
        $pct = [math]::Round(100.0 * $gw1.Rps / $direct.Rps, 1)
        $delta = [math]::Round($gw1.P50 - $direct.P50, 3)
        $lines.Add("- **一元调用**：直连 $($direct.Rps) rpc/s vs 经网关 $($gw1.Rps) rpc/s = $pct%；P50 增量 $delta ms（$($direct.P50) → $($gw1.P50)）。")
        $lines.Add("  单连接串行往返时吞吐由 RTT 决定，这里的 P50 差值就是网关对每个 RPC 的固定开销。")
    }
    if ($gw1 -and $mux -and $gw1.Rps -gt 0) {
        $pct = [math]::Round(100.0 * $mux.Rps / $gw1.Rps, 1)
        $lines.Add("- **多路复用**：同样 $($Concurrency) 并发，1 条 h2 连接承载全部流时吞吐是 $($mux.Rps) / $($gw1.Rps) = $pct%，P99 $($mux.P99) ms vs $($gw1.P99) ms。")
        $lines.Add("  两条路径的差别只是 TCP/连接数（上游都是 h2c）；若单连接明显更慢，说明有逐连接的串行化。")
    }
    if ($stream -and $bidi -and $gw1) {
        $lines.Add("- **流式**：服务端流 $($stream.MsgPerSec) msg/s（每次 $($stream.Workers) 并发 × 10 条），双向流 $($bidi.MsgPerSec) msg/s；")
        $lines.Add("  两者 P50 分别为 $($stream.P50) ms / $($bidi.P50) ms，与一元 $($gw1.P50) ms 同量级说明没有按 RPC 整段缓冲。")
    }
    if ($big) {
        $lines.Add("- **1MB 消息**：$($big.Rps) rpc/s、$($big.MbPerSec) MB/s、P99 $($big.P99) ms。gRPC 默认 4MB 消息上限，这里的 1MB 用来验证 h2 流控窗口与拷贝开销。")
    }
    $lines.Add("- **trailer 透传**：全部场景 grpc-status 缺失 0、不符 0，且成功调用的状态**全部来自真正的 trailer**（从普通响应头读到 0 次）；Fail 用例观测到 5（NOT_FOUND），状态按规范来自 header。")
    $lines.Add("")
    $lines.Add("配置要点：上游必须 `HttpRequest.Version=2` + `VersionPolicy=RequestVersionExact`，")
    $lines.Add("否则按 HTTP/1.1 转发，h2c 后端会直接拒绝；入口明文端点必须 `Protocols=Http2`，")
    $lines.Add("因为明文没有 ALPN，默认的 Http1AndHttp2 实际只有 HTTP/1.1。详见 scripts/grpc.appsettings.json。")

    Set-Content -Path $report -Value $lines -Encoding UTF8
    Write-Host ""
    Get-Content $report | Out-Host
    Write-Host "汇总已写入 $report" -ForegroundColor Green
}
finally {
    foreach ($p in $started) {
        try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch { }
    }
    Pop-Location
}

# 探活用的 Invoke-WebRequest 在服务未就绪时失败会留下非零退出码，别让调用方误判成压测失败。
exit 0
