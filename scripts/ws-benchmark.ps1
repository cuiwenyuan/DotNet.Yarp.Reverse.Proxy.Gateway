<#
.SYNOPSIS
  WebSocket 压测：消息往返延迟、握手（升级）速率、每连接内存占用。

.DESCRIPTION
  为什么单独做 WS：SSE 只覆盖"服务端单向推"，而 WebSocket 是双向帧转发，走的是
  HTTP/1.1 的 Upgrade 升级路径（GET + Upgrade 头 + 101 Switching Protocols），
  与普通请求是两条不同的代码路径，字节流型压测完全覆盖不到。

  三组数据回答三个不同的问题：
    1) 稳态消息：同一批连接上一来一回（满速），测消息往返延迟与单位消息开销
    2) 握手速率：--ws-reconnect 让每条消息都新建连接，测的纯粹是升级握手成本
       （聊天类应用的"重连风暴"就落在这条路径上）
    3) 每连接内存：两组不同规模的"活着但空闲"连接，各起一个全新网关进程，
       用峰值内存差值算单连接占用

  为什么第 3 组必须重启网关：进程的 WorkingSet 是历史水位，压过一轮之后不会回落，
  同一进程里连着测两个规模只会得到"没有增长"的假结论（实测两组都读成 139 MB）。

  产出（默认 .artifacts/ws）：out/ 每组 JSON 明细 + 汇总 md。

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts/ws-benchmark.ps1
  powershell -ExecutionPolicy Bypass -File scripts/ws-benchmark.ps1 -Rounds 3 -Concurrency 64 -ScaleConcurrency 2000
#>
param(
    [int]$Concurrency = 32,
    [int]$Duration = 15,
    [int]$Warmup = 3,
    [int]$Rounds = 2,
    [int]$ScaleConcurrency = 1000,
    [int]$ScaleDuration = 12,
    [int]$ThroughputConcurrency = 256,
    [string]$BackendPort = "5101",
    [string]$HttpPort = "8080",
    [string]$OutDir = ".artifacts/ws",
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"
# 探活用的 Invoke-WebRequest 会画进度条，把压测输出搅成一团。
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
            # 尚未就绪
        }
        Start-Sleep -Milliseconds 300
    }
    throw "服务在 $TimeoutSeconds 秒内没有就绪：$Url"
}

function Start-Gateway {
    param([string]$Dir, [string]$Port)
    $p = Start-Process dotnet -ArgumentList @(
        (Join-Path $Dir "DotNet.Yarp.Reverse.Proxy.Gateway.Web.dll"),
        "--contentRoot", $Dir, "--urls", "http://127.0.0.1:$Port"
    ) -PassThru -WindowStyle Hidden
    $script:started += $p
    Wait-Health "http://127.0.0.1:$Port/health"
    return $p
}

function Stop-ProcessQuiet {
    param($Process)
    try { Stop-Process -Id $Process.Id -Force -ErrorAction SilentlyContinue } catch { }
    try { $Process.WaitForExit(5000) | Out-Null } catch { }
}

# 采样网关进程内存：放独立 job 里轮询，避免与压测客户端抢同一个控制台
# （PS 5.1 的 Start-Process -RedirectStandardOutput 在 HTTPS_PROXY/https_proxy 并存时会抛"已添加项"）。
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
            Start-Sleep -Milliseconds 500
        }
        [pscustomobject]@{ PeakWsMB = [math]::Round($peakWs / 1MB, 1); PeakHandles = $peakHandles }
    } -ArgumentList $ProcessId, $Seconds
}

try {
    New-Item -ItemType Directory -Force -Path (Join-Path $OutDir "out") | Out-Null
    $gwDir = Resolve-Path (Join-Path $OutDir "gateway") -ErrorAction SilentlyContinue

    if (-not $SkipPublish) {
        Write-Host "[1/5] 发布网关（Web 宿主）、压测后端与客户端 ..." -ForegroundColor Yellow
        & dotnet publish "src/DotNet.Yarp.Reverse.Proxy.Gateway.Web" -c Release -f net10.0 `
            -o (Join-Path $OutDir "gateway") -p:DebugType=none -p:DebugSymbols=false | Out-Null
        & dotnet publish "tools/GatewayBenchBackend" -c Release -o (Join-Path $OutDir "backend") | Out-Null
        & dotnet publish "tools/GatewayBench" -c Release -o (Join-Path $OutDir "bench") | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "发布失败" }
        $gwDir = (Resolve-Path (Join-Path $OutDir "gateway")).Path
    }
    if (-not $gwDir) { throw "找不到 $OutDir/gateway，先跑一次不带 -SkipPublish 的命令" }

    # 配置：压测专用（放开限流、关缓存），日志统一 Warn。
    # -Encoding UTF8 必须写：PS 5.1 默认按 ANSI(GBK) 读，带中文注释的 UTF-8 JSON 会解析失败。
    $cfg = Get-Content "scripts/bench.appsettings.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    $json = $cfg | ConvertTo-Json -Depth 12
    [System.IO.File]::WriteAllText(
        (Join-Path $gwDir "appsettings.json"), $json,
        (New-Object System.Text.UTF8Encoding($false)))

    $coreCfg = Join-Path $gwDir "Config/Core.config"
    if (Test-Path $coreCfg) {
        $text = [System.IO.File]::ReadAllText($coreCfg, [System.Text.Encoding]::UTF8)
        $text = [regex]::Replace($text, '<LogLevel>.*?</LogLevel>', '<LogLevel>Warn</LogLevel>')
        [System.IO.File]::WriteAllText($coreCfg, $text, (New-Object System.Text.UTF8Encoding($false)))
    }

    Write-Host "[2/5] 启动后端 $BackendPort 与网关 $HttpPort ..." -ForegroundColor Yellow
    $backend = Start-Process dotnet -ArgumentList @(
        (Join-Path $OutDir "backend/GatewayBenchBackend.dll"), "--port", $BackendPort
    ) -PassThru -WindowStyle Hidden
    $started += $backend
    Wait-Health "http://127.0.0.1:$BackendPort/health"

    $gateway = Start-Gateway -Dir $gwDir -Port $HttpPort
    Write-Host "      两端就绪" -ForegroundColor DarkGray

    $benchDll = Join-Path $OutDir "bench/GatewayBench.dll"
    $directWs = "ws://127.0.0.1:$BackendPort/ws"
    $gwWs = "ws://127.0.0.1:$HttpPort/api/ws"

    $scenarios = @(
        @{ Label = "ws-direct";     Url = $directWs; Mode = "ws"; Workers = $Concurrency; Duration = $Duration; Extra = @() }
        @{ Label = "ws-gateway";    Url = $gwWs;     Mode = "ws"; Workers = $Concurrency; Duration = $Duration; Extra = @() }
        @{ Label = "ws-handshake";  Url = $gwWs;     Mode = "ws"; Workers = $Concurrency; Duration = $Duration; Extra = @("--ws-reconnect") }
        # 32 条连接的吞吐由 RTT 决定（吞吐 ≈ 连接数/RTT），不代表网关能力上限。
        # 这两组在同一并发下做直连/网关对照：压测客户端与后端本身也会饱和，
        # 只跑网关组会把"客户端到顶"误记成"网关到顶"。
        @{ Label = "ws-throughput-direct"; Url = $directWs; Mode = "ws"; Workers = $ThroughputConcurrency; Duration = $Duration; Extra = @() }
        @{ Label = "ws-throughput"; Url = $gwWs;     Mode = "ws"; Workers = $ThroughputConcurrency; Duration = $Duration; Extra = @() }
    )

    Write-Host "[3/5] 开始压测（$Rounds 轮，每组 $Duration s，预热 $Warmup s）..." -ForegroundColor Yellow
    $all = @()

    foreach ($round in 1..$Rounds) {
        # 偶数轮反序：直连组会把后端压到极限，紧邻它跑的那组会继承"后端刚被打爆"的状态。
        $order = if ($Rounds -gt 1 -and $round % 2 -eq 0) { @($scenarios[($scenarios.Count - 1)..0]) } else { $scenarios }
        Write-Host "  === 第 $round 轮（$(if ($round % 2 -eq 0) { '反序' } else { '正序' })）===" -ForegroundColor Magenta
        foreach ($s in $order) {
            $outFile = Join-Path $OutDir "out/$($s.Label)-r$round.json"
            $argv = @($benchDll, "--url", $s.Url, "--mode", $s.Mode, "--concurrency", $s.Workers,
                      "--duration", $s.Duration, "--warmup", $Warmup,
                      "--label", $s.Label, "--out", $outFile) + $s.Extra

            $sample = Measure-Peak -ProcessId $gateway.Id -Seconds ($s.Duration + $Warmup + 5)
            # 每次重新取进程对象：Process 实例会缓存 TotalProcessorTime，复用同一个对象会读到旧值。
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
            $all += [pscustomobject]@{
                Round = $round; Label = $s.Label; Workers = $s.Workers
                MsgPerSec = $r.rps
                P50 = $r.latencyMs.p50; P99 = $r.latencyMs.p99
                ConnPerSec = $r.wsConnectionsPerSecond
                ConnP50 = $r.connectLatencyMs.p50
                PeakWsMB = $peak.PeakWsMB; PeakHandles = $peak.PeakHandles
                CpuPercent = [math]::Round($avgCpu, 1)
                Errors = $r.errors
            }
        }
    }

    # ---------------------------------------------------------------------
    # 每连接内存：每组起全新网关进程，避免 WorkingSet 历史水位污染差值。
    # 用 --ws-interval 200 把连接压成"活着但空闲"（每连接 5 msg/s）；
    # 满速时内存由在途缓冲区主导，量到的不是连接状态。
    Write-Host "[4/5] 每连接内存（每组独立网关进程，连接限速 5 msg/s）..." -ForegroundColor Yellow
    $idle = @()
    foreach ($n in @($Concurrency, $ScaleConcurrency)) {
        Stop-ProcessQuiet $gateway
        Start-Sleep -Seconds 2
        $gateway = Start-Gateway -Dir $gwDir -Port $HttpPort

        $outFile = Join-Path $OutDir "out/ws-idle-$n.json"
        $secs = if ($n -ge $ScaleConcurrency) { $ScaleDuration } else { $Duration }
        Write-Host "      $n 条连接，$secs s ..." -ForegroundColor DarkGray

        $sample = Measure-Peak -ProcessId $gateway.Id -Seconds ($secs + 6)
        & dotnet @($benchDll, "--url", $gwWs, "--mode", "ws", "--concurrency", $n,
                   "--duration", $secs, "--warmup", 0, "--ws-interval", 200,
                   "--label", "ws-idle-$n", "--out", $outFile) | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "空闲连接压测失败：$n 条" }
        $peak = Receive-Job -Job $sample -Wait -AutoRemoveJob

        $r = Get-Content $outFile -Raw -Encoding UTF8 | ConvertFrom-Json
        $idle += [pscustomobject]@{
            Workers = $n; MsgPerSec = $r.rps; Errors = $r.errors
            PeakWsMB = $peak.PeakWsMB; PeakHandles = $peak.PeakHandles
        }
    }

    # ---------------------------------------------------------------------
    Write-Host "[5/5] 汇总 ..." -ForegroundColor Yellow
    $use = if ($Rounds -gt 1) { $all | Where-Object { $_.Round -gt 1 } } else { $all }
    $summary = $use | Group-Object Label | ForEach-Object {
        $g = $_.Group
        [pscustomobject]@{
            Label      = $_.Name
            Workers    = ($g | Select-Object -First 1).Workers
            MsgPerSec  = [math]::Round((($g | Measure-Object MsgPerSec -Average).Average), 0)
            P50        = [math]::Round((($g | Measure-Object P50 -Average).Average), 3)
            P99        = [math]::Round((($g | Measure-Object P99 -Average).Average), 3)
            ConnPerSec = [math]::Round((($g | Measure-Object ConnPerSec -Average).Average), 1)
            ConnP50    = [math]::Round((($g | Measure-Object ConnP50 -Average).Average), 1)
            PeakWsMB   = [math]::Round((($g | Measure-Object PeakWsMB -Average).Average), 1)
            Cpu        = [math]::Round((($g | Measure-Object CpuPercent -Average).Average), 1)
            Errors     = ($g | Measure-Object Errors -Sum).Sum
        }
    }
    $ordered = foreach ($s in $scenarios) { $summary | Where-Object { $_.Label -eq $s.Label } }

    $stamp = Get-Date -Format "yyyyMMdd-HHmmss"
    $report = Join-Path $OutDir "out/ws-$stamp.md"
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("# WebSocket 压测 $stamp")
    $lines.Add("")
    $note = if ($Rounds -gt 1) { "汇总丢弃第 1 轮；偶数轮反序以抵消顺序偏差" } else { "单轮，仅供参考" }
    $lines.Add("机器：$cores 逻辑核 / dotnet $(dotnet --version) / 每组 $Duration s、预热 $Warmup s、$Rounds 轮（$note）")
    $lines.Add("载荷：每帧 64 字节文本，收到回显才算一次往返")
    $lines.Add("")
    $lines.Add("| 场景 | 连接 | 消息/秒 | 往返 P50 ms | 往返 P99 ms | 握手/秒 | 握手 P50 ms | 网关峰值内存 | 网关 CPU | 失败 |")
    $lines.Add("|---|---|---|---|---|---|---|---|---|---|")
    foreach ($r in $ordered) {
        # 直连组不经过网关，网关内存/CPU 对它是噪声，直接留空。
        $isDirect = $r.Label -like "ws-direct*" -or $r.Label -eq "ws-throughput-direct"
        $mem = if ($isDirect) { "—" } else { "$($r.PeakWsMB) MB" }
        $cpu = if ($isDirect) { "—" } else { "$($r.Cpu)%" }
        $lines.Add("| $($r.Label) | $($r.Workers) | $($r.MsgPerSec) | $($r.P50) | $($r.P99) | $($r.ConnPerSec) | $($r.ConnP50) | $mem | $cpu | $($r.Errors) |")
    }
    $lines.Add("")
    $lines.Add("每连接内存（独立网关进程 + 连接限速 5 msg/s）：")
    $lines.Add("")
    $lines.Add("| 连接数 | 消息/秒 | 网关峰值内存 | 峰值句柄 | 失败 |")
    $lines.Add("|---|---|---|---|---|")
    foreach ($i in $idle) {
        $lines.Add("| $($i.Workers) | $([math]::Round($i.MsgPerSec, 0)) | $($i.PeakWsMB) MB | $($i.PeakHandles) | $($i.Errors) |")
    }
    $lines.Add("")

    $get = { param($n) $ordered | Where-Object { $_.Label -eq $n } | Select-Object -First 1 }
    $direct = & $get "ws-direct"
    $gw = & $get "ws-gateway"
    $hs = & $get "ws-handshake"
    $thr = & $get "ws-throughput"
    $thrDirect = & $get "ws-throughput-direct"

    if ($direct -and $gw -and $direct.MsgPerSec -gt 0) {
        $pct = [math]::Round(100.0 * $gw.MsgPerSec / $direct.MsgPerSec, 1)
        $rtt = [math]::Round($gw.P50 - $direct.P50, 3)
        $lines.Add("- **稳态消息**：网关 $($gw.MsgPerSec) msg/s vs 直连 $($direct.MsgPerSec) msg/s = $pct%，往返 P50 增量 $rtt ms。")
        $lines.Add("  单连接串行往返时吞吐由 RTT 决定（吞吐 ≈ 1/RTT），所以这条差值衡量的是**每条消息的单位开销**，不是吞吐上限。")
    }
    if ($hs) {
        $lines.Add("- **握手速率**：$($hs.ConnPerSec) conn/s，握手 P50 $($hs.ConnP50) ms。这是升级路径（GET + Upgrade + 101）的成本，聊天类应用的重连风暴落在这里。")
    }
    if ($thr) {
        if ($thrDirect -and $thrDirect.MsgPerSec -gt 0) {
            $tpct = [math]::Round(100.0 * $thr.MsgPerSec / $thrDirect.MsgPerSec, 1)
            $lines.Add("- **同一并发（$($thr.Workers) 条）下的直连对照**：直连 $($thrDirect.MsgPerSec) msg/s vs 网关 $($thr.MsgPerSec) msg/s = $tpct%。")
            $lines.Add("  两组都远低于 连接数/RTT 的理论值，说明**压测工具自身（单客户端进程 + 单后端进程）先饱和了**：")
            $lines.Add("  所以这里给的是「网关相对直连的比例」，不是网关的绝对天花板；要压绝对上限，必须多客户端进程或更大载荷。")
        } else {
            $lines.Add("- **高并发**：$($thr.Workers) 条连接满速 $($thr.MsgPerSec) msg/s，往返 P50 $($thr.P50) ms，网关 CPU $($thr.Cpu)%。")
        }
    }
    if ($idle.Count -eq 2) {
        $small = $idle[0]; $big = $idle[1]
        $deltaConn = $big.Workers - $small.Workers
        $deltaMb = [math]::Round($big.PeakWsMB - $small.PeakWsMB, 1)
        $perConn = if ($deltaConn -gt 0) { [math]::Round($deltaMb * 1024 / $deltaConn, 1) } else { 0 }
        $lines.Add("- **每连接内存约 $perConn KB**：$($small.Workers) → $($big.Workers) 条空闲长连接，网关峰值内存 $($small.PeakWsMB) → $($big.PeakWsMB) MB（+$deltaMb MB）。")
        $lines.Add("  每组都是新起的网关进程，从同一起点量增量；连接限速 5 msg/s，避免在途缓冲区污染这个数字。")
    }
    $lines.Add("")
    $lines.Add("判读：WS 的往返 P99 若与普通 HTTP 的 P99 同量级，说明网关对双向帧没有额外排队；")
    $lines.Add("握手速率远低于消息速率是正常的（多了 TCP 建连 + HTTP 升级 + 101 响应），要关注它是否随并发线性扩展。")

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

# 显式 exit 0：探活用的 Invoke-WebRequest 在服务未就绪时失败会留下非零退出码，
# 调用方会因此把"探活过"误判成"压测失败"。
exit 0
