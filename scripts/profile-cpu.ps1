<#
.SYNOPSIS
  用 dotnet-trace 对压测中的网关做 CPU 采样，产出 speedscope 文件用于按中间件归因。

.DESCRIPTION
  以 bench.appsettings.json（功能全关、只留代理链路）启动当前 HEAD 的网关，压测客户端以
  固定并发打 /api/echo；在压测进入稳态后，用 EventPipe 的 dotnet-sampled-thread-time profile 以 ~100Hz 采样网关
  线程调用栈 12~14 秒，直接导出 .speedscope.json（可用 speedscope.app 打开，也可用脚本统计）。

  依赖 dotnet-trace（纯诊断工具，不是项目依赖）：
    dotnet tool install dotnet-trace --tool-path .artifacts/tools
  脚本默认使用 .artifacts/tools/dotnet-trace.exe，也可用 -TraceTool 指定路径或 PATH 中的命令。

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts/profile-cpu.ps1
  powershell -ExecutionPolicy Bypass -File scripts/profile-cpu.ps1 -Duration 30 -TraceSeconds 15
#>
param(
    [int]$Concurrency = 32,
    [int]$Duration = 24,
    [int]$Warmup = 3,
    [int]$TraceDelaySeconds = 4,
    [int]$TraceSeconds = 14,
    [string]$BackendPort = "5101",
    [string]$GatewayPort = "8080",
    [string]$OutDir = ".artifacts/profile",
    [string]$TraceTool = "",
    [switch]$SkipPublish
)
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
Push-Location $root
$backend = $null
$gw = $null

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

function Set-CoreLogWarn {
    param([string]$Dir)
    $cfgPath = Join-Path $Dir "Config/Core.config"
    if (-not (Test-Path $cfgPath)) { return }
    $text = [System.IO.File]::ReadAllText($cfgPath, [System.Text.Encoding]::UTF8)
    $text = [regex]::Replace($text, '<LogLevel>.*?</LogLevel>', '<LogLevel>Warn</LogLevel>')
    [System.IO.File]::WriteAllText($cfgPath, $text, (New-Object System.Text.UTF8Encoding($false)))
}

try {
    $outAbs = Join-Path $root $OutDir
    New-Item -ItemType Directory -Force -Path $outAbs | Out-Null
    $gwDir = Join-Path $outAbs "gateway"

    $traceCmd = $TraceTool
    if (-not $traceCmd) {
        $local = Join-Path $root ".artifacts/tools/dotnet-trace.exe"
        if (Test-Path $local) { $traceCmd = $local }
        else {
            $found = Get-Command dotnet-trace -ErrorAction SilentlyContinue
            if ($found) { $traceCmd = $found.Source }
        }
    }
    if (-not $traceCmd -or -not (Test-Path $traceCmd)) {
        throw "找不到 dotnet-trace，请先执行：dotnet tool install dotnet-trace --tool-path .artifacts/tools"
    }

    if (-not $SkipPublish) {
        Write-Host "[1/4] 发布网关 / 压测后端 / 压测客户端 ..." -ForegroundColor Yellow
        & dotnet publish "src/DotNet.Yarp.Reverse.Proxy.Gateway.Web" -c Release -f net10.0 -o $gwDir -p:DebugType=none -p:DebugSymbols=false | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "网关发布失败" }
        & dotnet publish "tools/GatewayBenchBackend" -c Release -o (Join-Path $outAbs "backend") | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "压测后端发布失败" }
        & dotnet publish "tools/GatewayBench" -c Release -o (Join-Path $outAbs "bench") | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "压测客户端发布失败" }
    }

    $gwDll = Join-Path $gwDir "DotNet.Yarp.Reverse.Proxy.Gateway.Web.dll"
    $benchDll = Join-Path $outAbs "bench/GatewayBench.dll"
    if (-not (Test-Path $gwDll)) { throw "缺少网关发布：$gwDll" }
    if (-not (Test-Path $benchDll)) { throw "缺少压测客户端：$benchDll" }
    Set-CoreLogWarn $gwDir
    $cfg = [System.IO.File]::ReadAllText((Join-Path $root "scripts/bench.appsettings.json"), [System.Text.Encoding]::UTF8) | ConvertFrom-Json
    [System.IO.File]::WriteAllText((Join-Path $gwDir "appsettings.json"), ($cfg | ConvertTo-Json -Depth 32), (New-Object System.Text.UTF8Encoding($false)))

    Write-Host "[2/4] 启动后端 $BackendPort 与网关 $GatewayPort ..." -ForegroundColor Yellow
    $backend = Start-Process dotnet -ArgumentList @((Join-Path $outAbs "backend/GatewayBenchBackend.dll"), "--port", $BackendPort) -PassThru -WindowStyle Hidden
    if (-not (Wait-Health "http://127.0.0.1:$BackendPort/health")) { throw "backend did not become healthy" }
    $gw = Start-Process dotnet -ArgumentList @($gwDll, "--contentRoot", $gwDir, "--urls", "http://127.0.0.1:$GatewayPort") -PassThru -WindowStyle Hidden
    if (-not (Wait-Health "http://127.0.0.1:$GatewayPort/health")) { throw "网关未就绪" }
    Start-Sleep -Seconds 1

    Write-Host "[3/4] 压测 + CPU 采样 ..." -ForegroundColor Yellow
    $benchOut = Join-Path $outAbs "bench-result.json"
    $benchArgs = @(
        $benchDll,
        "--url", "http://127.0.0.1:$GatewayPort/api/echo",
        "--mode", "json",
        "--concurrency", $Concurrency,
        "--duration", $Duration,
        "--warmup", $Warmup,
        "--label", "profile-cpu",
        "--out", $benchOut
    )
    $benchProc = Start-Process dotnet -ArgumentList $benchArgs -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds $TraceDelaySeconds

    $traceBase = Join-Path $outAbs ("trace-" + (Get-Date -Format "yyyyMMdd-HHmmss"))
    $durationTs = "00:00:{0:00}" -f $TraceSeconds
    & $traceCmd collect -p $gw.Id --profile dotnet-sampled-thread-time --duration $durationTs -o $traceBase --format Speedscope
    if ($LASTEXITCODE -ne 0) { throw "dotnet-trace 采集失败" }

    $benchProc.WaitForExit(120000) | Out-Null
    if (-not (Test-Path $benchOut)) { throw "压测结果未生成" }
    $x = [System.IO.File]::ReadAllText($benchOut, [System.Text.Encoding]::UTF8) | ConvertFrom-Json

    Write-Host "[4/4] 完成" -ForegroundColor Yellow
    Write-Host ("压测：{0:N0} req/s，请求 {1}，失败 {2}" -f $x.rps, $x.requests, $x.errors)
    Write-Host ("跟踪文件：{0}.speedscope.json" -f $traceBase)
}
finally {
    foreach ($p in @($gw, $backend)) {
        if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    }
    Pop-Location
}
