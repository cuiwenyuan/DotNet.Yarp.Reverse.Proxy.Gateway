<#
.SYNOPSIS
  长稳压测（soak）：持续打压并在固定间隔采样进程内存/句柄/线程/GC 与网关内部"蓄水池"规模。

.DESCRIPTION
  短跑压测看吞吐，长跑才看泄漏。本脚本盯的是四类只在长时间运行中才暴露的结构：
    1) per-IP 限流分桶（MaxIpBuckets 封顶 + 空闲回收）——用 --xff-pool 伪造 2 万个客户端 IP 逼它跑淘汰；
    2) 响应缓存（MaxCacheEntries + LRU）——用 --query-pool 制造比容量更大的键空间；
    3) 日志文件（按天分片、10MB 切分、默认保留 200 份）；
    4) GC 堆与句柄数是否单向增长。

  判据不是"内存涨了就泄漏"：稳态下 WorkingSet 涨到平台后应基本持平。所以脚本给出
  第 2 个采样点到最后一个采样点的线性斜率（MB/小时）与句柄增量，并同时记录吞吐是否衰减。

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts/soak.ps1
  powershell -ExecutionPolicy Bypass -File scripts/soak.ps1 -DurationMinutes 180 -SampleSeconds 300
  powershell -ExecutionPolicy Bypass -File scripts/soak.ps1 -DurationMinutes 3 -SampleSeconds 30   # 冒烟验证脚本本身
  powershell -ExecutionPolicy Bypass -File scripts/soak.ps1 -DurationMinutes 480 -SampleSeconds 300 -FirstPhaseMinutes 60   # 8 小时，Phase 2 从第 1 小时开始（1h + 7h）
#>
param(
    [int]$DurationMinutes = 45,
    [int]$SampleSeconds = 300,
    [int]$Phases = 2,
    [int]$FirstPhaseMinutes = 0,   # >0 时第 1 段只跑这么长，其余时长均分给后续段（如 480/60 => 1h + 7h）
    [int]$Concurrency = 24,
    [int]$XffPool = 20000,
    [int]$QueryPool = 12000,
    [int]$MaxIpBuckets = 10000,
    [string]$BackendPort = "5101",
    [string]$GatewayPort = "8080",
    [string]$OutDir = ".artifacts/soak",
    [switch]$SkipPublish
)
$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
Push-Location $root
$started = @()
$gw = $null
$backend = $null
$bench = $null

function Wait-Health {
    param([string]$Url, [int]$TimeoutSeconds = 30)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            if ((Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec 2).StatusCode -eq 200) { return $true }
        } catch { }
        Start-Sleep -Milliseconds 300
    }
    return $false
}

function Get-MetricValue {
    param([string]$Text, [string]$Name)
    $m = [regex]::Match($Text, "(?m)^$([regex]::Escape($Name))\s+([0-9.eE+-]+)\s*$")
    if ($m.Success) { return [double]$m.Groups[1].Value }
    return 0
}

function Get-DirSizeMB {
    param([string]$Path)
    if (-not (Test-Path $Path)) { return 0 }
    $sum = (Get-ChildItem $Path -File -Recurse -ErrorAction SilentlyContinue | Measure-Object -Property Length -Sum).Sum
    if (-not $sum) { return 0 }
    return [math]::Round($sum / 1MB, 2)
}

function Get-ProcSample {
    param($Process, [string]$Prefix)
    if (-not $Process -or $Process.HasExited) { return @{} }
    try {
        $p = Get-Process -Id $Process.Id -ErrorAction Stop
        $p.Refresh()
        return @{
            "${Prefix}WSMB"    = [math]::Round($p.WorkingSet64 / 1MB, 2)
            "${Prefix}PrivMB"  = [math]::Round($p.PrivateMemorySize64 / 1MB, 2)
            "${Prefix}Handles" = $p.HandleCount
            "${Prefix}Threads" = $p.Threads.Count
            "${Prefix}CPU"     = [math]::Round($p.TotalProcessorTime.TotalSeconds, 1)
        }
    } catch { return @{} }
}

try {
    New-Item -ItemType Directory -Force -Path (Join-Path $OutDir "out") | Out-Null

    if (-not $SkipPublish) {
        Write-Host "[1/5] publish gateway / backend / bench ..." -ForegroundColor Yellow
        & dotnet publish "src/DotNet.Yarp.Reverse.Proxy.Gateway.Web" -c Release -f net10.0 -o (Join-Path $OutDir "gateway") -p:DebugType=none -p:DebugSymbols=false | Out-Null
        & dotnet publish "tools/GatewayBenchBackend" -c Release -o (Join-Path $OutDir "backend") | Out-Null
        & dotnet publish "tools/GatewayBench" -c Release -o (Join-Path $OutDir "bench") | Out-Null
        Copy-Item "scripts/soak.appsettings.json" (Join-Path $OutDir "gateway/appsettings.json") -Force
    }

    # 日志级别改 Warn：默认 Info 是"每请求一行落盘"，几小时下来会写掉几十 GB，
    # 磁盘 I/O 会盖住我们要观察的内存/句柄信号。这同时也是文档给长期运行的建议值。
    $coreConfig = Join-Path $OutDir "gateway/Config/Core.config"
    if (Test-Path $coreConfig) {
        (Get-Content $coreConfig -Raw) -replace '<LogLevel>.*?</LogLevel>', '<LogLevel>Warn</LogLevel>' |
            Set-Content $coreConfig -Encoding utf8
    }
    Remove-Item (Join-Path $OutDir "gateway/Log") -Recurse -Force -ErrorAction SilentlyContinue

    Write-Host "[2/5] start backend + gateway ..." -ForegroundColor Yellow
    $backend = Start-Process dotnet -ArgumentList @((Join-Path $OutDir "backend/GatewayBenchBackend.dll"), "--port", $BackendPort) -PassThru -WindowStyle Hidden
    $started += $backend
    if (-not (Wait-Health "http://127.0.0.1:$BackendPort/health")) { throw "backend did not become healthy" }

    $gwDir = (Resolve-Path (Join-Path $OutDir "gateway")).Path
    $gw = Start-Process dotnet -ArgumentList @((Join-Path $gwDir "DotNet.Yarp.Reverse.Proxy.Gateway.Web.dll"), "--contentRoot", $gwDir, "--urls", "http://127.0.0.1:$GatewayPort") -PassThru -WindowStyle Hidden
    $started += $gw
    if (-not (Wait-Health "http://127.0.0.1:$GatewayPort/health")) { throw "gateway did not become healthy" }

    # 各段秒数：默认把 DurationMinutes 均分给各段；-FirstPhaseMinutes 让第 1 段提前结束，
    # 例如 -DurationMinutes 480 -FirstPhaseMinutes 60 => Phase 2 从第 1 小时开始（1h + 7h）。
    if ($FirstPhaseMinutes -gt 0) {
        if ($FirstPhaseMinutes -ge $DurationMinutes) {
            throw "-FirstPhaseMinutes($FirstPhaseMinutes) 必须小于 -DurationMinutes($DurationMinutes)"
        }
        $restCount = [math]::Max(1, $Phases - 1)
        $restSeconds = [math]::Max(60, [math]::Round(($DurationMinutes - $FirstPhaseMinutes) * 60 / $restCount))
        $phaseSecondsList = @([int]($FirstPhaseMinutes * 60))
        for ($i = 1; $i -lt $Phases; $i++) { $phaseSecondsList += [int]$restSeconds }
    } else {
        $perPhaseSeconds = [math]::Max(60, [math]::Round($DurationMinutes * 60 / $Phases))
        $phaseSecondsList = @(1..$Phases | ForEach-Object { [int]$perPhaseSeconds })
    }
    $phaseDesc = ($phaseSecondsList | ForEach-Object { [math]::Round($_ / 60.0, 1) }) -join " / "
    $csv = Join-Path $OutDir "out/soak-samples.csv"
    $samples = New-Object System.Collections.Generic.List[object]
    $startTime = Get-Date
    $benchResults = @()

    Write-Host "[3/5] start load: $Phases phase(s): $phaseDesc min, concurrency $Concurrency, xff-pool $XffPool, query-pool $QueryPool" -ForegroundColor Yellow
    Write-Host "      phase 2 uses a disjoint XFF range, so phase-1 buckets should go idle and be evicted." -ForegroundColor DarkGray

    for ($phase = 1; $phase -le $Phases; $phase++) {
        $phaseSeconds = $phaseSecondsList[$phase - 1]
        # 两阶段用互不相交的 IP 段（10.x 里的不同 /8 段）：第 2 阶段开始时，第 1 阶段的桶全部变"冷"，
        # 空闲回收（BucketIdleMinutes）才有机会真正删除条目——这是"只涨不降"能否被证伪的关键。
        $xffBase = ($phase - 1) * 1048576
        $benchOut = Join-Path $OutDir "out/bench-result-p$phase.json"
        # 注意：这里不能用 -RedirectStandardOutput —— Windows PowerShell 5.1 重建环境变量块时
        # 遇到 HTTPS_PROXY/https_proxy 这类"只差大小写"的变量会抛"已添加项"而启动失败。
        # 压测客户端只在结束时输出几行，让它继承控制台即可，结果仍从 --out 的 JSON 读。
        $bench = Start-Process dotnet -ArgumentList @(
            (Join-Path $OutDir "bench/GatewayBench.dll"),
            "--url", "http://127.0.0.1:$GatewayPort/api/echo",
            "--mode", "json",
            "--concurrency", $Concurrency,
            "--duration", $phaseSeconds,
            "--warmup", 3,
            "--label", "soak-p$phase",
            "--xff-pool", $XffPool,
            "--xff-base", $xffBase,
            "--query-pool", $QueryPool,
            "--out", $benchOut
        ) -PassThru -WindowStyle Hidden

        Write-Host "[4/5] phase $phase/$Phases ($([math]::Round($phaseSeconds/60.0,1)) min) sampling every ${SampleSeconds}s -> $csv" -ForegroundColor Yellow

        while (-not $bench.HasExited) {
            $elapsedMin = [math]::Round(((Get-Date) - $startTime).TotalMinutes, 2)
            $row = [ordered]@{
                time       = (Get-Date).ToString("HH:mm:ss")
                phase      = $phase
                elapsedMin = $elapsedMin
            }

            $row += Get-ProcSample $gw "gw"
            $row += Get-ProcSample $backend "be"

            try {
                $metrics = (Invoke-WebRequest -Uri "http://127.0.0.1:$GatewayPort/metrics" -UseBasicParsing -TimeoutSec 10).Content
                $row.buckets = Get-MetricValue $metrics "gateway_ratelimit_buckets"
                $row.totalRequests = Get-MetricValue $metrics "gateway_requests_total"
                $row.allowed = Get-MetricValue $metrics "gateway_ratelimit_allowed_total"
                $row.rejected = Get-MetricValue $metrics "gateway_ratelimit_rejected_total"
                $row.cacheHits = Get-MetricValue $metrics "gateway_cache_hits_total"
                $row.cacheStores = Get-MetricValue $metrics "gateway_cache_stored_total"
                $row.inflight = Get-MetricValue $metrics "gateway_concurrency_inflight"
                $row.evicted = Get-MetricValue $metrics "gateway_ratelimit_buckets_evicted_total"
            } catch {
                $row.buckets = ""; $row.totalRequests = ""; $row.allowed = ""; $row.rejected = ""
                $row.cacheHits = ""; $row.cacheStores = ""; $row.inflight = ""; $row.evicted = ""
            }

            $row.logDirMB = Get-DirSizeMB (Join-Path $OutDir "gateway/Log")
            $samples.Add([pscustomobject]$row)

            $samples | Export-Csv -Path $csv -NoTypeInformation -Encoding UTF8
            $shown = "  p{0} t={1,6} min  gwWS={2,7} MB  handles={3,6}  threads={4,4}  buckets={5,6}  req={6}" -f `
                $phase, $elapsedMin, $row.gwWSMB, $row.gwHandles, $row.gwThreads, $row.buckets, $row.totalRequests
            Write-Host $shown

            Start-Sleep -Seconds $SampleSeconds
        }

        if (Test-Path $benchOut) { $benchResults += (Get-Content $benchOut -Raw | ConvertFrom-Json) }
        $bench = $null
    }

    Write-Host "[5/5] load finished, building summary ..." -ForegroundColor Yellow
    Start-Sleep -Seconds 2

    # 斜率只看稳态段（丢掉前两个采样点：JIT、连接池、分桶预热都在那里）
    $steady = @($samples | Select-Object -Skip 2)
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("# Soak 结果 $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')")
    $lines.Add("")
    $lines.Add("- 总时长：$DurationMinutes 分钟（$Phases 段：$phaseDesc 分钟），并发 $Concurrency")
    $lines.Add("- 负载：xf-pool $XffPool（伪造客户端 IP）、query-pool $QueryPool（制造缓存键）")
    $lines.Add("- 采样：每 ${SampleSeconds}s 一次，共 $($samples.Count) 点（稳态分析用后 $($steady.Count) 点）")
    foreach ($r in $benchResults) {
        $lines.Add(("- 第 {0} 段吞吐：{1:N0} req/s，P50 {2} ms，P99 {3} ms，失败 {4}" -f $r.label, $r.rps, $r.latencyMs.p50, $r.latencyMs.p99, $r.errors))
    }
    $lines.Add("")
    $lines.Add("| 指标 | 首点 | 末点 | 增量 | 斜率/小时 |")
    $lines.Add("| --- | --- | --- | --- | --- |")
    if ($steady.Count -ge 2) {
        $first = $steady[0]
        $last = $steady[$steady.Count - 1]
        $hours = ($last.elapsedMin - $first.elapsedMin) / 60.0
        foreach ($field in @("gwWSMB", "gwPrivMB", "gwHandles", "gwThreads", "beWSMB", "logDirMB")) {
            $a = $first.$field
            $b = $last.$field
            if ($null -eq $a -or $a -eq "" -or $null -eq $b -or $b -eq "") { continue }
            $perHour = if ($hours -gt 0) { [math]::Round((($b - $a) / $hours), 2) } else { 0 }
            $lines.Add("| $field | $a | $b | $([math]::Round($b - $a, 2)) | $perHour |")
        }
    }

    # 分桶：既看"有没有超上限"，也看"第 2 段换新 IP 段后老桶有没有被回收"
    $maxBuckets = ($samples | ForEach-Object { [double]$_.buckets } | Measure-Object -Maximum).Maximum
    $lines.Add("| buckets 峰值 | - | $maxBuckets | - | - |")
    if ($Phases -ge 2) {
        $p1 = @($samples | Where-Object { $_.phase -eq 1 })
        $p2 = @($samples | Where-Object { $_.phase -eq 2 })
        if ($p1.Count -gt 0 -and $p2.Count -gt 0) {
            $p1End = [double]$p1[$p1.Count - 1].buckets
            $p2End = [double]$p2[$p2.Count - 1].buckets
            $evStart = [double]$p2[0].evicted
            $evEnd = [double]$p2[$p2.Count - 1].evicted
            $evDelta = $evEnd - $evStart
            $lines.Add("| buckets 第1段末 | - | $p1End | - | - |")
            $lines.Add("| buckets 第2段末 | - | $p2End | - | - |")
            $lines.Add("| 第2段累计回收桶数 | - | $evDelta | - | - |")
            $lines.Add("")
            $lines.Add("注意：分桶数在表打满后会恒定在上限（新 IP 一边触发回收一边补位），**不能**用它判断回收是否生效。")
            if ($evDelta -gt 0) {
                $lines.Add("**空闲回收生效**：第 2 段用全新 IP 段打压期间，累计回收了 $evDelta 个空闲桶。")
            } else {
                $lines.Add("**空闲回收未生效（需排查）**：第 2 段全程没有任何桶被回收，说明 `BucketIdleMinutes` 没能删掉已冷却的桶。")
            }
            if ($maxBuckets -gt $MaxIpBuckets) {
                $lines.Add("")
                $lines.Add("另：分桶峰值 $maxBuckets 略超 `MaxIpBuckets`($MaxIpBuckets)——上限是""先查后加""的近似约束，最多超出并发数个，属预期。")
            }
        }
    }
    $lines.Add("")
    $lines.Add('判读：`gwWSMB` 斜率在 ±20 MB/小时以内视为稳态；`gwHandles` 持续单向增长说明有句柄泄漏；')
    $lines.Add('`gwPrivMB` 要看逐小时分段斜率是否单调——GC 保留堆会漂移，单看端到端增量会误判；')
    $lines.Add('`buckets` 上限是近似的（峰值可比 MaxIpBuckets 多出并发数个），回收要看 `evicted` 是否增长，不是桶数下降。')

    $report = Join-Path $OutDir "out/soak-summary.md"
    $lines | Set-Content $report -Encoding utf8
    Write-Host ""
    $lines | ForEach-Object { Write-Host $_ }
    Write-Host ""
    Write-Host "报告：$report" -ForegroundColor Green
    Write-Host "明细：$csv" -ForegroundColor Green
}
finally {
    foreach ($p in @($bench, $gw, $backend)) {
        if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    }
    Pop-Location
}
