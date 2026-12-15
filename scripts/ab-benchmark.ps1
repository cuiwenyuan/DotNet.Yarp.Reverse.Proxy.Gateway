# Interleaved A/B benchmark: alternate two gateway publish dirs against one backend.
#
# Why interleaved: a single-run comparison of the same build swings 30.9k-33.0k RPS on a 16-core box
# (+-13% on the direct backend). That is enough to misreport a 5% change as a win or a regression.
# Alternating base/opt inside one session keeps the machine state comparable.
#
# Usage:
#   1) publish the two variants into .artifacts/bench/<name> (see scripts/benchmark.ps1 for the publish lines)
#   2) powershell -ExecutionPolicy Bypass -File scripts/ab-benchmark.ps1 -Dirs gateway-base,gateway-opt -Rounds 3
# Read the trend of rounds 2..N, discard round 1 as warm-up, and keep the direct numbers as a control.
param(
    [string]$Dirs = "gateway-base,gateway-opt",
    [int]$Rounds = 3,
    [int]$Concurrency = 32,
    [int]$Duration = 15,
    [int]$Warmup = 3,
    [string]$BackendPort = "5101",
    [string]$GatewayPort = "8080",
    [string]$OutDir = ".artifacts/bench"
)
$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
Push-Location $root
$backend = $null
try {
    $backend = Start-Process dotnet -ArgumentList @((Join-Path $OutDir "backend/GatewayBenchBackend.dll"), "--port", $BackendPort) -PassThru -WindowStyle Hidden
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadline) {
        try { if ((Invoke-WebRequest -Uri "http://127.0.0.1:$BackendPort/health" -UseBasicParsing -TimeoutSec 2).StatusCode -eq 200) { break } } catch { }
        Start-Sleep -Milliseconds 300
    }
    Start-Sleep -Seconds 1

    $names = $Dirs.Split(",") | ForEach-Object { $_.Trim() } | Where-Object { $_ }
    # 日志级别只认 Config/Core.config（appsettings 的 Logging 管不到 XTrace），统一调到 Warn。
    foreach ($d in $names) {
        $cfgPath = Join-Path (Join-Path $OutDir $d) "Config/Core.config"
        if (Test-Path $cfgPath) {
            $text = [System.IO.File]::ReadAllText($cfgPath, [System.Text.Encoding]::UTF8)
            $text = [regex]::Replace($text, '<LogLevel>.*?</LogLevel>', '<LogLevel>Warn</LogLevel>')
            [System.IO.File]::WriteAllText($cfgPath, $text, (New-Object System.Text.UTF8Encoding($false)))
        }
    }
    for ($r = 1; $r -le $Rounds; $r++) {
        # 偶数轮反序执行，抵消"同一轮内先跑的变体占便宜/吃亏"的顺序偏差。
        $order = if ($r % 2 -eq 0) { @($names)[($names.Count - 1)..0] } else { $names }
        foreach ($d in $order) {
            $dir = Join-Path $OutDir $d
            $gw = Start-Process dotnet -ArgumentList @((Join-Path $dir "DotNet.Yarp.Reverse.Proxy.Gateway.Web.dll"), "--contentRoot", (Resolve-Path $dir).Path, "--urls", "http://127.0.0.1:$GatewayPort") -PassThru -WindowStyle Hidden
            try {
                $deadline = (Get-Date).AddSeconds(30)
                while ((Get-Date) -lt $deadline) {
                    try { if ((Invoke-WebRequest -Uri "http://127.0.0.1:$GatewayPort/health" -UseBasicParsing -TimeoutSec 2).StatusCode -eq 200) { break } } catch { }
                    Start-Sleep -Milliseconds 300
                }
                Start-Sleep -Seconds 1
                $out = Join-Path $OutDir "out/ab-r$r-$d.json"
                & dotnet (Join-Path $OutDir "bench/GatewayBench.dll") --url "http://127.0.0.1:$GatewayPort/api/echo" --mode json --concurrency $Concurrency --duration $Duration --warmup $Warmup --label "r$r-$d" --out $out | Out-Null
                $x = Get-Content $out -Raw | ConvertFrom-Json
                Write-Host ("  {0,-14} RPS={1,9:N0}  P50={2,6}  P99={3,6}  err={4}" -f $d, $x.rps, $x.latencyMs.p50, $x.latencyMs.p99, $x.errors)
            }
            finally {
                if ($gw -and -not $gw.HasExited) { Stop-Process -Id $gw.Id -Force -ErrorAction SilentlyContinue }
                Start-Sleep -Seconds 2
            }
        }
    }
}
finally {
    if ($backend -and -not $backend.HasExited) { Stop-Process -Id $backend.Id -Force -ErrorAction SilentlyContinue }
    Pop-Location
}
