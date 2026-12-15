<#
.SYNOPSIS
  网关三场景压测基线：小 JSON API / 大文件下载 / SSE 长连接，直连后端 vs 经网关。

.DESCRIPTION
  自动化做四件事：
    1) 发布网关（net10.0）与压测后端/压测客户端；
    2) 用 scripts/bench.appsettings.json 覆盖发布目录配置（放开限流、关缓存，隔离变量）；
    3) 依次跑「直连」与「经网关」两组，得到网关自身开销；
    4) 把结果写成 markdown 汇总，便于贴进 docs/Performance-Baseline。

  产出目录（默认 .artifacts/bench）：
    gateway/     网关发布产物 + 压测配置
    backend/     压测后端发布产物
    out/         每次运行的 JSON 明细 + 汇总 md

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts/benchmark.ps1
  powershell -ExecutionPolicy Bypass -File scripts/benchmark.ps1 -Concurrency 64 -Duration 30
#>
param(
    [int]$Concurrency = 32,
    [int]$Duration = 15,
    [int]$Warmup = 3,
    [int]$FileConcurrency = 8,
    [string]$BackendPort = "5101",
    [string]$GatewayPort = "8080",
    [string]$OutDir = ".artifacts/bench",
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
$started = @()

function Wait-Health {
    param([string]$Url, [int]$TimeoutSeconds = 30)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $resp = Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec 2
            if ($resp.StatusCode -eq 200) { return }
        } catch {
            # 还没起来，继续等
        }
        Start-Sleep -Milliseconds 300
    }
    throw "服务在 $TimeoutSeconds 秒内没有就绪：$Url"
}

function Invoke-Scenario {
    param(
        [string]$Label,
        [string]$Url,
        [string]$Mode,
        [int]$Workers,
        [switch]$Gzip
    )

    $benchDll = Join-Path $OutDir "bench/GatewayBench.dll"
    $outFile = Join-Path $OutDir "out/$Label.json"
    $args = @($benchDll, "--url", $Url, "--mode", $Mode, "--concurrency", $Workers,
              "--duration", $Duration, "--warmup", $Warmup, "--label", $Label, "--out", $outFile)
    if ($Gzip) { $args += "--gzip" }

    Write-Host "  -> $Label" -ForegroundColor Cyan
    & dotnet @args | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "压测失败：$Label" }
    return (Get-Content $outFile -Raw | ConvertFrom-Json)
}

try {
    New-Item -ItemType Directory -Force -Path (Join-Path $OutDir "out") | Out-Null

    if (-not $SkipPublish) {
        Write-Host "[1/4] 发布网关与压测工具 ..." -ForegroundColor Yellow
        & dotnet publish "src/DotNet.Yarp.Reverse.Proxy.Gateway.Web" -c Release -f net10.0 `
            -o (Join-Path $OutDir "gateway") -p:DebugType=none -p:DebugSymbols=false | Out-Null
        & dotnet publish "tools/GatewayBenchBackend" -c Release -o (Join-Path $OutDir "backend") | Out-Null
        & dotnet publish "tools/GatewayBench" -c Release -o (Join-Path $OutDir "bench") | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "发布失败" }

        # 压测专用配置：放开限流、关闭缓存/熔断/热重载，避免测到的是治理开关而不是网关本身。
        Copy-Item "scripts/bench.appsettings.json" (Join-Path $OutDir "gateway/appsettings.json") -Force

        # 日志级别只认 Config/Core.config（appsettings 的 Logging 管不到 XTrace）；
        # 不调到 Warn，几万条 PROXY 行本身就会成为瓶颈并扭曲吞吐/延迟。
        $coreCfg = Join-Path $OutDir "gateway/Config/Core.config"
        if (Test-Path $coreCfg) {
            $text = [System.IO.File]::ReadAllText($coreCfg, [System.Text.Encoding]::UTF8)
            $text = [regex]::Replace($text, '<LogLevel>.*?</LogLevel>', '<LogLevel>Warn</LogLevel>')
            [System.IO.File]::WriteAllText($coreCfg, $text, (New-Object System.Text.UTF8Encoding($false)))
        }
        Remove-Item (Join-Path $OutDir "gateway/Log") -Recurse -Force -ErrorAction SilentlyContinue
    }

    Write-Host "[2/4] 启动压测后端 $BackendPort ..." -ForegroundColor Yellow
    $backendDll = Join-Path $OutDir "backend/GatewayBenchBackend.dll"
    $backend = Start-Process dotnet -ArgumentList @($backendDll, "--port", $BackendPort) -PassThru -WindowStyle Hidden
    $started += $backend
    Wait-Health "http://127.0.0.1:$BackendPort/health"

    Write-Host "[2/4] 启动网关 $GatewayPort ..." -ForegroundColor Yellow
    $gatewayDll = Join-Path $OutDir "gateway/DotNet.Yarp.Reverse.Proxy.Gateway.Web.dll"
    $contentRoot = (Resolve-Path (Join-Path $OutDir "gateway")).Path
    $gateway = Start-Process dotnet `
        -ArgumentList @($gatewayDll, "--contentRoot", $contentRoot, "--urls", "http://127.0.0.1:$GatewayPort") `
        -PassThru -WindowStyle Hidden
    $started += $gateway
    Wait-Health "http://127.0.0.1:$GatewayPort/health"

    $backendUrl = "http://127.0.0.1:$BackendPort"
    $gatewayUrl = "http://127.0.0.1:$GatewayPort"

    Write-Host "[3/4] 开始压测（每组 $Duration s，预热 $Warmup s）..." -ForegroundColor Yellow
    $results = @()

    # 场景一：小 JSON API —— 看每秒请求数与尾延迟
    $results += Invoke-Scenario -Label "json-direct"  -Url "$backendUrl/api/echo" -Mode json -Workers $Concurrency
    $results += Invoke-Scenario -Label "json-gateway" -Url "$gatewayUrl/api/echo" -Mode json -Workers $Concurrency

    # 场景二：1MB 大文件 —— 看聚合带宽
    $results += Invoke-Scenario -Label "file-direct"  -Url "$backendUrl/api/file?bytes=1048576" -Mode file -Workers $FileConcurrency
    $results += Invoke-Scenario -Label "file-gateway" -Url "$gatewayUrl/api/file?bytes=1048576" -Mode file -Workers $FileConcurrency

    # 场景二补充：可压缩文本，看 gzip 的带宽收益与 CPU 代价
    $results += Invoke-Scenario -Label "text-gateway-plain" -Url "$gatewayUrl/api/file?bytes=1048576&type=text" -Mode file -Workers $FileConcurrency
    $results += Invoke-Scenario -Label "text-gateway-gzip"  -Url "$gatewayUrl/api/file?bytes=1048576&type=text" -Mode file -Workers $FileConcurrency -Gzip

    # 场景三：SSE 长连接 —— 看首包延迟与事件吞吐
    $results += Invoke-Scenario -Label "sse-direct"  -Url "$backendUrl/api/stream?interval=20&count=50" -Mode sse -Workers 20
    $results += Invoke-Scenario -Label "sse-gateway" -Url "$gatewayUrl/api/stream?interval=20&count=50" -Mode sse -Workers 20

    Write-Host "[4/4] 生成汇总 ..." -ForegroundColor Yellow
    $stamp = Get-Date -Format "yyyyMMdd-HHmmss"
    $report = Join-Path $OutDir "out/baseline-$stamp.md"

    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("# 网关压测结果 $stamp")
    $lines.Add("")
    $lines.Add("机器：$env:NUMBER_OF_PROCESSORS 逻辑核 / $([System.Environment]::OSVersion.VersionString) / dotnet $(dotnet --version)")
    $lines.Add("参数：并发 $Concurrency（文件 $FileConcurrency、SSE 20），每场景 $Duration s，预热 $Warmup s")
    $lines.Add("")
    $lines.Add("| 场景 | 请求/秒 | P50 ms | P95 ms | P99 ms | 带宽 MB/s | 事件/秒 | 首包 P50 ms | 失败 |")
    $lines.Add("|---|---|---|---|---|---|---|---|---|")
    foreach ($r in $results) {
        $lines.Add("| $($r.label) | $([math]::Round($r.rps,1)) | $($r.latencyMs.p50) | $($r.latencyMs.p95) | $($r.latencyMs.p99) | $([math]::Round($r.mbPerSecond,1)) | $([math]::Round($r.eventsPerSecond,1)) | $($r.ttfbMs.p50) | $($r.errors) |")
    }
    $lines.Add("")

    # 网关开销 = 1 - 网关RPS / 直连RPS
    $jsonDirect = $results | Where-Object { $_.label -eq "json-direct" }
    $jsonGateway = $results | Where-Object { $_.label -eq "json-gateway" }
    $fileDirect = $results | Where-Object { $_.label -eq "file-direct" }
    $fileGateway = $results | Where-Object { $_.label -eq "file-gateway" }

    if ($jsonDirect -and $jsonGateway -and $jsonDirect.rps -gt 0) {
        $overhead = 100 * (1 - ($jsonGateway.rps / $jsonDirect.rps))
        $lines.Add("小 JSON：经网关吞吐是直连的 $([math]::Round(100 - $overhead,1))%，网关引入的 P99 增量 $([math]::Round($jsonGateway.latencyMs.p99 - $jsonDirect.latencyMs.p99,2)) ms。")
    }
    if ($fileDirect -and $fileGateway -and $fileDirect.rps -gt 0) {
        $lines.Add("大文件：经网关吞吐是直连的 $([math]::Round(100 * $fileGateway.rps / $fileDirect.rps,1))%（纯本机回环，真实网卡下瓶颈通常在链路而非网关）。")
    }
    $lines.Add("")

    Set-Content -Path $report -Value $lines -Encoding UTF8
    Write-Host ""
    Write-Host "汇总已写入 $report" -ForegroundColor Green
    Get-Content $report | Out-Host
}
finally {
    foreach ($p in $started) {
        try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch { }
    }
    Pop-Location
}
