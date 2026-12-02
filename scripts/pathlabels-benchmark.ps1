<#
.SYNOPSIS
  路径标签专项长稳：验证 Metrics.IncludePathLabels=true 时 path label 表是否无界增长。

.DESCRIPTION
  GatewayMetrics._pathCounts 以 URL 第一段为 key。压测客户端用 --path-pool 制造大量
  互不相同的第一段（/r123/api/echo 等），逼出这张表的增长。同时采样进程内存/句柄与
  /metrics 的响应体大小和抓取耗时——表越大，抓取成本越高，这是运维侧的真实代价。

  注意：随机前缀不匹配任何 YARP 路由，响应均为 404，这是刻意的。指标记录在
  MetricsMiddleware 的 finally 中，与下游状态码无关；要制造"真实业务前缀"就得为每个
  前缀配一条路由，那不是本测试要验证的东西。

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts/pathlabels-benchmark.ps1 -DurationMinutes 60
#>
param(
    [int]$DurationMinutes = 60,
    [int]$SampleSeconds = 120,
    [int]$Concurrency = 24,
    [int]$PathPool = 1000000,
    [string]$BackendPort = "5101",
    [string]$GatewayPort = "8080",
    [string]$OutDir = ".artifacts/pathlabels",
    [switch]$SkipPublish
)
$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
Push-Location $root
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

function Get-ProcSample {
    param($Process, [string]$Prefix)
    if (-not $Process -or $Process.HasExited) { return @{} }
    try {
        # 每轮重新取进程：直接复用旧 Process 实例会读到缓存的 TotalProcessorTime。
        $p = Get-Process -Id $Process.Id -ErrorAction Stop
        $p.Refresh()
        return @{
            "${Prefix}WSMB"    = [math]::Round($p.WorkingSet64 / 1MB, 2)
            "${Prefix}PrivMB"  = [math]::Round($p.PrivateMemorySize64 / 1MB, 2)
            "${Prefix}Handles" = $p.HandleCount
            "${Prefix}Threads" = $p.Threads.Count
        }
    } catch { return @{} }
}

function Get-MetricValue {
    param([string]$Text, [string]$Name)
    $m = [regex]::Match($Text, "(?m)^$([regex]::Escape($Name))\s+([0-9.eE+-]+)\s*$")
    if ($m.Success) { return [double]$m.Groups[1].Value }
    return 0
}

try {
    New-Item -ItemType Directory -Force -Path (Join-Path $OutDir "out") | Out-Null

    if (-not $SkipPublish) {
        Write-Host "[1/5] publish gateway / backend / bench ..." -ForegroundColor Yellow
        & dotnet publish "src/DotNet.Yarp.Reverse.Proxy.Gateway.Web" -c Release -f net10.0 -o (Join-Path $OutDir "gateway") -p:DebugType=none -p:DebugSymbols=false | Out-Null
        & dotnet publish "tools/GatewayBenchBackend" -c Release -o (Join-Path $OutDir "backend") -p:DebugType=none -p:DebugSymbols=false | Out-Null
        & dotnet publish "tools/GatewayBench" -c Release -o (Join-Path $OutDir "bench") -p:DebugType=none -p:DebugSymbols=false | Out-Null
        Copy-Item "scripts/pathlabels.appsettings.json" (Join-Path $OutDir "gateway/appsettings.json") -Force
    }

    # 日志级别 Warn：默认 Info 每请求一行，几千万请求会把磁盘写爆。
    $coreConfig = Join-Path $OutDir "gateway/Config/Core.config"
    if (Test-Path $coreConfig) {
        (Get-Content $coreConfig -Raw) -replace '<LogLevel>.*?</LogLevel>', '<LogLevel>Warn</LogLevel>' |
            Set-Content $coreConfig -Encoding utf8
    }
    Remove-Item (Join-Path $OutDir "gateway/Log") -Recurse -Force -ErrorAction SilentlyContinue

    Write-Host "[2/5] start backend + gateway ..." -ForegroundColor Yellow
    $backend = Start-Process dotnet -ArgumentList @((Join-Path $OutDir "backend/GatewayBenchBackend.dll"), "--port", $BackendPort) -PassThru -WindowStyle Hidden
    if (-not (Wait-Health "http://127.0.0.1:$BackendPort/health")) { throw "backend did not become healthy" }

    $gwDir = (Resolve-Path (Join-Path $OutDir "gateway")).Path
    $gw = Start-Process dotnet -ArgumentList @((Join-Path $gwDir "DotNet.Yarp.Reverse.Proxy.Gateway.Web.dll"), "--contentRoot", $gwDir, "--urls", "http://127.0.0.1:$GatewayPort") -PassThru -WindowStyle Hidden
    if (-not (Wait-Health "http://127.0.0.1:$GatewayPort/health")) { throw "gateway did not become healthy" }

    $csv = Join-Path $OutDir "out/pathlabels-samples.csv"
    $samples = New-Object System.Collections.Generic.List[object]
    $startTime = Get-Date
    $benchOut = Join-Path $OutDir "out/bench-result.json"

    Write-Host "[3/5] load: $DurationMinutes min, concurrency $Concurrency, path-pool $PathPool" -ForegroundColor Yellow
    Write-Host "      responses are 404 by design (random prefixes match no route); metrics still record them." -ForegroundColor DarkGray

    # 不用 -RedirectStandardOutput：Windows PowerShell 5.1 重建环境变量块时遇到
    # HTTPS_PROXY/https_proxy 这类只差大小写的变量会抛"已添加项"而启动失败。
    $bench = Start-Process dotnet -ArgumentList @(
        (Join-Path $OutDir "bench/GatewayBench.dll"),
        "--url", "http://127.0.0.1:$GatewayPort/api/echo",
        "--mode", "json",
        "--concurrency", $Concurrency,
        "--duration", ($DurationMinutes * 60),
        "--warmup", 3,
        "--label", "pathlabels",
        "--path-pool", $PathPool,
        "--out", $benchOut
    ) -PassThru -WindowStyle Hidden

    Write-Host "[4/5] sampling every ${SampleSeconds}s -> $csv" -ForegroundColor Yellow
    while (-not $bench.HasExited) {
        $row = [ordered]@{
            time       = (Get-Date).ToString("HH:mm:ss")
            elapsedMin = [math]::Round(((Get-Date) - $startTime).TotalMinutes, 2)
        }
        $row += Get-ProcSample $gw "gw"

        try {
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            $metrics = (Invoke-WebRequest -Uri "http://127.0.0.1:$GatewayPort/metrics" -UseBasicParsing -TimeoutSec 60).Content
            $sw.Stop()
            $row.pathLabels = Get-MetricValue $metrics "gateway_metrics_path_labels"
            $row.pathOverflow = Get-MetricValue $metrics "gateway_metrics_path_labels_overflow_total"
            $row.totalRequests = Get-MetricValue $metrics "gateway_requests_total"
            $row.metricsMB = [math]::Round($metrics.Length / 1MB, 2)
            $row.metricsFetchMs = [math]::Round($sw.Elapsed.TotalMilliseconds, 0)
        } catch {
            $row.pathLabels = ""; $row.pathOverflow = ""; $row.totalRequests = ""; $row.metricsMB = ""; $row.metricsFetchMs = ""
        }

        $samples.Add([pscustomobject]$row)
        $samples | Export-Csv -Path $csv -NoTypeInformation -Encoding UTF8
        $shown = '  t={0,6} min  labels={1,9}  gwWS={2,7} MB  Priv={3,7} MB  handles={4,6}  metrics={5,6} MB / {6,5} ms' -f `
            $row.elapsedMin, $row.pathLabels, $row.gwWSMB, $row.gwPrivMB, $row.gwHandles, $row.metricsMB, $row.metricsFetchMs
        Write-Host $shown
        Start-Sleep -Seconds $SampleSeconds
    }

    Write-Host "[5/5] building summary ..." -ForegroundColor Yellow
    Start-Sleep -Seconds 2
    $steady = @($samples | Select-Object -Skip 2)
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("# 路径标签长稳结果 $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')")
    $lines.Add("")
    $lines.Add("- 时长：$DurationMinutes 分钟，并发 $Concurrency，path-pool $PathPool（不重复 URL 第一段）")
    $lines.Add("- 采样：每 ${SampleSeconds}s，共 $($samples.Count) 点（稳态 $($steady.Count) 点）")
    $lines.Add("- 响应 404 属预期：随机前缀不匹配路由；指标在 MetricsMiddleware 的 finally 记录，与状态码无关")
    if (Test-Path $benchOut) {
        $r = Get-Content $benchOut -Raw -Encoding UTF8 | ConvertFrom-Json
        # PowerShell 5.1 把方法实参里的逗号当成 Add 的参数分隔符，-f 只收到第一个值 → FormatError。
        # 先在局部变量里格式化，再传给 Add。
        $summaryLine = "- 压测：{0:N0} 请求，{1:N0} req/s，失败 {2}（404，非网络错误）" -f $r.requests, $r.rps, $r.errors
        $lines.Add($summaryLine)
    }
    $lines.Add("")
    $lines.Add('| 指标 | 首点 | 末点 | 增量 | 斜率/小时 |')
    $lines.Add('| --- | --- | --- | --- | --- |')
    if ($steady.Count -ge 2) {
        $first = $steady[0]; $last = $steady[$steady.Count - 1]
        $hours = ($last.elapsedMin - $first.elapsedMin) / 60.0
        foreach ($field in @('pathLabels', 'pathOverflow', 'gwWSMB', 'gwPrivMB', 'gwHandles', 'gwThreads', 'metricsMB', 'metricsFetchMs')) {
            $a = $first.$field; $b = $last.$field
            if ($null -eq $a -or $a -eq '' -or $null -eq $b -or $b -eq '') { continue }
            $perHour = if ($hours -gt 0) { [math]::Round((($b - $a) / $hours), 2) } else { 0 }
            $lines.Add("| $field | $a | $b | $([math]::Round($b - $a, 2)) | $perHour |")
        }
    }
    $maxLabels = ($samples | ForEach-Object { [double]$_.pathLabels } | Measure-Object -Maximum).Maximum
    $lines.Add("")
    $lines.Add("label 峰值：$maxLabels / 池大小 $PathPool")
    $report = Join-Path $OutDir "out/pathlabels-summary.md"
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
