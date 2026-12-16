<#
.SYNOPSIS
  上游传输 A/B：同版本网关分别以 HTTP/1.1 与 HTTP/2(h2c) 多路复用访问后端，交替压测对比。

.DESCRIPTION
  网关到后端默认每条并发请求各占一条 HTTP/1.1 连接（连接池 + 回环 socket 收发）。
  当后端支持 h2c prior-knowledge（明文 HTTP/2，Kestrel 需显式 HttpProtocols.Http2 端点；
  HTTPS 后端则由 ALPN 协商）时，YARP 集群可配置：
    "HttpRequest": { "Version": "2", "VersionPolicy": "RequestVersionExact" }
  让 32 路并发复用一条 HTTP/2 连接（多路复用），减少连接池与 socket 数量。

  本脚本读 scripts/bench.appsettings.json 作为 control，仅修改 api-cluster 的目标端口与
  HttpRequest 版本/策略作为 variant，其余治理配置完全一致；每轮重启网关、交替先后顺序、
  偶数轮反序、丢弃第 1 轮，同时记录 RPS / P50 / P99 / 网关进程 CPU µs/req。

  注意：RequestVersionExact 要求后端真的支持对应协议；不支持时网关会返回 502，不会静默降级。
  h2c 明文仅适合回环/可信内网；跨主机请用 https:// 由 ALPN 协商 HTTP/2。

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts/upstream-ab.ps1
  powershell -ExecutionPolicy Bypass -File scripts/upstream-ab.ps1 -Rounds 5 -Duration 10 -Concurrency 32
#>
param(
    [int]$Rounds = 5,
    [int]$Concurrency = 32,
    [int]$Duration = 10,
    [int]$Warmup = 2,
    [string]$BackendPort = "5101",
    [string]$BackendH2Port = "5102",
    [string]$GatewayPort = "8080",
    [string]$OutDir = ".artifacts/upstream-ab",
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

function Set-JsonProp {
    param($Obj, [string]$Name, $Value)
    if ($Obj.PSObject.Properties.Name -contains $Name) { $Obj.$Name = $Value }
    else { $Obj | Add-Member -NotePropertyName $Name -NotePropertyValue $Value }
}

function Get-Avg {
    param($List, [string]$Prop)
    $vals = @($List | ForEach-Object { $_.$Prop })
    return ($vals | Measure-Object -Average).Average
}

try {
    $outAbs = Join-Path $root $OutDir
    New-Item -ItemType Directory -Force -Path (Join-Path $outAbs "out") | Out-Null
    $gwDir = Join-Path $outAbs "gateway"
    $backendDir = Join-Path $outAbs "backend"
    $benchDir = Join-Path $outAbs "bench"

    if (-not $SkipPublish) {
        Write-Host "[1/4] 发布网关 / 压测后端 / 压测客户端 ..." -ForegroundColor Yellow
        & dotnet publish "src/DotNet.Yarp.Reverse.Proxy.Gateway.Web" -c Release -f net10.0 -o $gwDir -p:DebugType=none -p:DebugSymbols=false | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "网关发布失败" }
        & dotnet publish "tools/GatewayBenchBackend" -c Release -o $backendDir | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "压测后端发布失败" }
        & dotnet publish "tools/GatewayBench" -c Release -o $benchDir | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "压测客户端发布失败" }
    }

    $gwDll = Join-Path $gwDir "DotNet.Yarp.Reverse.Proxy.Gateway.Web.dll"
    $benchDll = Join-Path $benchDir "GatewayBench.dll"
    if (-not (Test-Path $gwDll)) { throw "缺少网关发布：$gwDll（去掉 -SkipPublish 重新发布）" }
    if (-not (Test-Path $benchDll)) { throw "缺少压测客户端：$benchDll（去掉 -SkipPublish 重新发布）" }
    Set-CoreLogWarn $gwDir
    Remove-Item (Join-Path $gwDir "Log") -Recurse -Force -ErrorAction SilentlyContinue

    Write-Host "[2/4] 启动压测后端 HTTP/1.1:$BackendPort / h2c:$BackendH2Port ..." -ForegroundColor Yellow
    $backend = Start-Process dotnet -ArgumentList @(
        (Join-Path $backendDir "GatewayBenchBackend.dll"),
        "--port", $BackendPort,
        "--grpc-port", $BackendH2Port
    ) -PassThru -WindowStyle Hidden
    if (-not (Wait-Health "http://127.0.0.1:$BackendPort/health")) { throw "backend did not become healthy" }

    $rows = New-Object System.Collections.Generic.List[object]
    $variants = @("control", "h2c")

    for ($r = 1; $r -le $Rounds; $r++) {
        $order = if ($r % 2 -eq 0) { @("h2c", "control") } else { @("control", "h2c") }
        foreach ($kind in $order) {
            $cfg = [System.IO.File]::ReadAllText((Join-Path $root "scripts/bench.appsettings.json"), [System.Text.Encoding]::UTF8) | ConvertFrom-Json
            $cluster = $cfg.ReverseProxy.Clusters.'api-cluster'
            if ($kind -eq "h2c") {
                $cluster.Destinations.bench.Address = "http://127.0.0.1:$BackendH2Port/"
                Set-JsonProp $cluster.HttpRequest "Version" "2"
                Set-JsonProp $cluster.HttpRequest "VersionPolicy" "RequestVersionExact"
            }
            [System.IO.File]::WriteAllText((Join-Path $gwDir "appsettings.json"), ($cfg | ConvertTo-Json -Depth 32), (New-Object System.Text.UTF8Encoding($false)))

            $gw = Start-Process dotnet -ArgumentList @(
                $gwDll,
                "--contentRoot", $gwDir,
                "--urls", "http://127.0.0.1:$GatewayPort"
            ) -PassThru -WindowStyle Hidden
            try {
                if (-not (Wait-Health "http://127.0.0.1:$GatewayPort/health")) { throw "网关未就绪：r$r $kind" }
                Start-Sleep -Seconds 1
                $outFile = Join-Path $outAbs ("out/{0}-r{1}.json" -f $kind, $r)
                $cpuStart = (Get-Process -Id $gw.Id).TotalProcessorTime.TotalMilliseconds
                & dotnet $benchDll --url "http://127.0.0.1:$GatewayPort/api/echo" --mode json --concurrency $Concurrency --duration $Duration --warmup $Warmup --label "upstream-$kind-r$r" --out $outFile | Out-Null
                if ($LASTEXITCODE -ne 0 -or -not (Test-Path $outFile)) { throw "压测失败：r$r $kind" }
                $cpuMs = (Get-Process -Id $gw.Id).TotalProcessorTime.TotalMilliseconds - $cpuStart
                $x = [System.IO.File]::ReadAllText($outFile, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
                if ($x.errors -gt 0) { throw ("r{0} {1} 出现 {2} 个失败请求（检查后端 h2c 端点）" -f $r, $kind, $x.errors) }
                $us = if ($x.requests -gt 0) { $cpuMs * 1000.0 / [double]$x.requests } else { 0 }
                $row = [pscustomobject]@{
                    Round = $r; Variant = $kind
                    Rps = [double]$x.rps; P50 = [double]$x.latencyMs.p50; P99 = [double]$x.latencyMs.p99
                    UsPerReq = [math]::Round($us, 2); Requests = [int64]$x.requests; Errors = [int64]$x.errors
                }
                $rows.Add($row)
                Write-Host ("  r{0} {1,-7} RPS={2,10:N0}  P50={3,6:N2}  P99={4,6:N2}  CPU={5,6:N1}us/req" -f $r, $kind, $row.Rps, $row.P50, $row.P99, $row.UsPerReq)
            }
            finally {
                if ($gw -and -not $gw.HasExited) { Stop-Process -Id $gw.Id -Force -ErrorAction SilentlyContinue }
                $gw = $null
                Start-Sleep -Seconds 2
            }
        }
    }

    Write-Host "[3/4] 生成汇总 ..." -ForegroundColor Yellow
    $csv = Join-Path $outAbs "out/upstream-ab-samples.csv"
    $rows | Export-Csv -Path $csv -NoTypeInformation -Encoding UTF8

    $minRound = if ($Rounds -ge 2) { 2 } else { 1 }
    $steadyControl = @($rows | Where-Object { $_.Variant -eq "control" -and $_.Round -ge $minRound })
    $steadyH2c = @($rows | Where-Object { $_.Variant -eq "h2c" -and $_.Round -ge $minRound })
    $cRps = Get-Avg $steadyControl "Rps"; $hRps = Get-Avg $steadyH2c "Rps"
    $cCpu = Get-Avg $steadyControl "UsPerReq"; $hCpu = Get-Avg $steadyH2c "UsPerReq"
    $cP50 = Get-Avg $steadyControl "P50"; $hP50 = Get-Avg $steadyH2c "P50"
    $cP99 = Get-Avg $steadyControl "P99"; $hP99 = Get-Avg $steadyH2c "P99"
    $rpsDelta = if ($cRps -gt 0) { ($hRps - $cRps) / $cRps * 100 } else { 0 }
    $cpuDelta = if ($cCpu -gt 0) { ($hCpu - $cCpu) / $cCpu * 100 } else { 0 }

    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("# 上游传输 A/B 结果 $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')")
    $lines.Add("")
    $lines.Add("- 网关：当前工作树 HEAD；control = ``bench.appsettings.json``（HTTP/1.1）；h2c = 仅改集群目标为 ``http://127.0.0.1:$BackendH2Port/`` + ``HttpRequest.Version=2`` / ``VersionPolicy=RequestVersionExact``")
    $lines.Add("- 并发 $Concurrency，每轮 $Duration s + 预热 ${Warmup}s；共 $Rounds 轮，第 1 轮丢弃，偶数轮反序")
    $lines.Add("- 机器：$env:NUMBER_OF_PROCESSORS 逻辑核 / $([System.Environment]::OSVersion.VersionString) / dotnet $(dotnet --version)")
    $lines.Add("")
    $lines.Add("## 逐轮明细")
    $lines.Add("")
    $lines.Add("| 轮 | 版本 | RPS | P50 ms | P99 ms | CPU µs/req | 失败 |")
    $lines.Add("| --- | --- | --- | --- | --- | --- | --- |")
    foreach ($row in $rows) {
        $lines.Add(("| {0} | {1} | {2:N0} | {3} | {4} | {5} | {6} |" -f $row.Round, $row.Variant, $row.Rps, $row.P50, $row.P99, $row.UsPerReq, $row.Errors))
    }
    $lines.Add("")
    $lines.Add("## 稳态均值（丢弃第 1 轮）")
    $lines.Add("")
    $lines.Add("| 版本 | RPS | P50 ms | P99 ms | CPU µs/req |")
    $lines.Add("| --- | --- | --- | --- | --- |")
    $lines.Add(("| control (HTTP/1.1) | {0:N0} | {1} | {2} | {3:N1} |" -f $cRps, [math]::Round($cP50, 2), [math]::Round($cP99, 2), $cCpu))
    $lines.Add(("| h2c (HTTP/2 多路复用) | {0:N0} | {1} | {2} | {3:N1} |" -f $hRps, [math]::Round($hP50, 2), [math]::Round($hP99, 2), $hCpu))
    $lines.Add("")
    $lines.Add(("h2c 相对 control：RPS **{0:+0.0;-0.0;0.0}%**，CPU µs/req **{1:+0.0;-0.0;0.0}%**。" -f $rpsDelta, $cpuDelta))
    $lines.Add("")
    $lines.Add("判读：CPU µs/req 是网关进程 CPU 时间/请求，受宿主机抢占影响小于墙钟吞吐；两者同向变化才说明是网关卡开启 h2c 的真实收益。")
    $report = Join-Path $outAbs "out/upstream-ab-summary.md"
    $lines | Set-Content $report -Encoding UTF8

    Write-Host "[4/4] 完成" -ForegroundColor Yellow
    $lines | ForEach-Object { Write-Host $_ }
    Write-Host ""
    Write-Host "报告：$report" -ForegroundColor Green
    Write-Host "明细：$csv" -ForegroundColor Green
}
finally {
    foreach ($p in @($gw, $backend)) {
        if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    }
    Pop-Location
}
