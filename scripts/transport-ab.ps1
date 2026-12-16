<#
.SYNOPSIS
  传输层 A/B：交替对比入口 HTTP/1.1 / h2c 多路复用与上游 h2c、YARP HttpClient 配置。

.DESCRIPTION
  在 scripts/bench.appsettings.json 的基础上仅增加 Kestrel 明文入口端点和变体差异配置：
    - 入口 HTTP/1.1  : http://127.0.0.1:8080（默认，等价既有基线）
    - 入口 h2c       : http://127.0.0.1:8082（Kestrel Protocols=Http2，prior-knowledge）
    - 上游 h2c       : 集群目标改到后台 5102 并设 HttpRequest.Version=2 / RequestVersionExact
  变体：
    h1                 入口 1.1 + 上游 1.1（control）
    upstream-h2c       入口 1.1 + 上游 h2c
    entry-h2c-32       入口 h2c（32 条连接，每连接 1 流）
    entry-h2c-1        入口 h2c（单连接 32 路多路复用，--connections 1）
    double-h2c-1       入口 h2c（单连接）+ 上游 h2c
    double-h2c-multi   同 double-h2c-1，且集群 HttpClient.EnableMultipleHttp2Connections=true
  每轮按轮次轮转变体顺序（去掉首轮），每个样本都重启网关并记录进程 CPU µs/req；
  同时校验实际协商协议（httpVersion）和 errors=0，避免拿降级/失败的样本冒充结果。

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts/transport-ab.ps1
  powershell -ExecutionPolicy Bypass -File scripts/transport-ab.ps1 -Rounds 5 -Duration 10 -Only entry-h2c-1,double-h2c-1
#>
param(
    [int]$Rounds = 5,
    [int]$Concurrency = 32,
    [int]$Duration = 10,
    [int]$Warmup = 2,
    [string]$BackendPort = "5101",
    [string]$BackendH2Port = "5102",
    [string]$GatewayPort = "8080",
    [string]$GatewayH2Port = "8082",
    [string]$OutDir = ".artifacts/transport-ab",
    [string[]]$Only = @(),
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

    $allVariants = @(
        @{ Id = "h1"; Desc = "入口 HTTP/1.1 + 上游 HTTP/1.1（control）"; Port = $GatewayPort; UpstreamH2 = $false; MultiH2 = $false; ClientArgs = @(); Expect = "1.1" },
        @{ Id = "upstream-h2c"; Desc = "入口 HTTP/1.1 + 上游 h2c"; Port = $GatewayPort; UpstreamH2 = $true; MultiH2 = $false; ClientArgs = @(); Expect = "1.1" },
        @{ Id = "entry-h2c-32"; Desc = "入口 h2c（32 连接） + 上游 HTTP/1.1"; Port = $GatewayH2Port; UpstreamH2 = $false; MultiH2 = $false; ClientArgs = @("--h2c"); Expect = "2.0" },
        @{ Id = "entry-h2c-1"; Desc = "入口 h2c（单连接 32 路） + 上游 HTTP/1.1"; Port = $GatewayH2Port; UpstreamH2 = $false; MultiH2 = $false; ClientArgs = @("--h2c", "--connections", "1"); Expect = "2.0" },
        @{ Id = "double-h2c-1"; Desc = "入口 h2c（单连接） + 上游 h2c"; Port = $GatewayH2Port; UpstreamH2 = $true; MultiH2 = $false; ClientArgs = @("--h2c", "--connections", "1"); Expect = "2.0" },
        @{ Id = "double-h2c-multi"; Desc = "同 double-h2c-1 + HttpClient.EnableMultipleHttp2Connections"; Port = $GatewayH2Port; UpstreamH2 = $true; MultiH2 = $true; ClientArgs = @("--h2c", "--connections", "1"); Expect = "2.0" }
    )
    $variants = @($allVariants | Where-Object { $_.Id -eq "h1" -or $Only.Count -eq 0 -or $Only -contains $_.Id })
    if ($variants.Count -lt 2) { throw "至少需要一个非 control 变体（-Only 未匹配）" }

    $rows = New-Object System.Collections.Generic.List[object]
    for ($r = 1; $r -le $Rounds; $r++) {
        Write-Host "[3/4] 第 $r 轮（顺序按轮次轮转）..." -ForegroundColor Cyan
        $n = $variants.Count
        $order = @()
        for ($i = 0; $i -lt $n; $i++) { $order += $variants[(($r - 1 + $i) % $n)] }
        foreach ($v in $order) {
            $cfg = [System.IO.File]::ReadAllText((Join-Path $root "scripts/bench.appsettings.json"), [System.Text.Encoding]::UTF8) | ConvertFrom-Json
            # 所有变体共用同一组 Kestrel 端点配置（8080 HTTP/1.1 + 8082 h2c），只有客户端选哪个端口不同。
            Set-JsonProp $cfg "Kestrel" ([pscustomobject]@{
                Endpoints = [pscustomobject]@{
                    Http1 = [pscustomobject]@{ Url = "http://127.0.0.1:$GatewayPort" }
                    H2C   = [pscustomobject]@{ Url = "http://127.0.0.1:$GatewayH2Port"; Protocols = "Http2" }
                }
            })
            $cluster = $cfg.ReverseProxy.Clusters.'api-cluster'
            if ($v.UpstreamH2) {
                $cluster.Destinations.bench.Address = "http://127.0.0.1:$BackendH2Port/"
                Set-JsonProp $cluster.HttpRequest "Version" "2"
                Set-JsonProp $cluster.HttpRequest "VersionPolicy" "RequestVersionExact"
            }
            if ($v.MultiH2) {
                Set-JsonProp $cluster "HttpClient" ([pscustomobject]@{ EnableMultipleHttp2Connections = $true })
            }
            [System.IO.File]::WriteAllText((Join-Path $gwDir "appsettings.json"), ($cfg | ConvertTo-Json -Depth 32), (New-Object System.Text.UTF8Encoding($false)))

            $gw = Start-Process dotnet -ArgumentList @(
                $gwDll,
                "--contentRoot", $gwDir
            ) -PassThru -WindowStyle Hidden
            try {
                if (-not (Wait-Health "http://127.0.0.1:$GatewayPort/health")) { throw "网关未就绪：r$r $($v.Id)" }
                Start-Sleep -Seconds 1
                $outFile = Join-Path $outAbs ("out/{0}-r{1}.json" -f $v.Id, $r)
                $benchArgs = @(
                    $benchDll,
                    "--url", "http://127.0.0.1:$($v.Port)/api/echo",
                    "--mode", "json",
                    "--concurrency", "$Concurrency",
                    "--duration", "$Duration",
                    "--warmup", "$Warmup",
                    "--label", "$($v.Id)-r$r",
                    "--out", $outFile
                ) + @($v.ClientArgs)
                $cpuStart = (Get-Process -Id $gw.Id).TotalProcessorTime.TotalMilliseconds
                & dotnet @benchArgs | Out-Null
                if ($LASTEXITCODE -ne 0 -or -not (Test-Path $outFile)) { throw "压测失败：r$r $($v.Id)" }
                $cpuMs = (Get-Process -Id $gw.Id).TotalProcessorTime.TotalMilliseconds - $cpuStart
                $x = [System.IO.File]::ReadAllText($outFile, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
                if ($x.errors -gt 0) { throw ("r{0} {1} 出现 {2} 个失败请求" -f $r, $v.Id, $x.errors) }
                $gotVersion = [string]$x.httpVersion
                if ($gotVersion -ne $v.Expect) {
                    throw ("r{0} {1} 协商协议不符：期望 {2}，实际 {3}" -f $r, $v.Id, $v.Expect, $gotVersion)
                }
                $us = if ($x.requests -gt 0) { $cpuMs * 1000.0 / [double]$x.requests } else { 0 }
                $row = [pscustomobject]@{
                    Round = $r; Variant = $v.Id; HttpVersion = $gotVersion
                    Rps = [double]$x.rps; P50 = [double]$x.latencyMs.p50; P99 = [double]$x.latencyMs.p99
                    UsPerReq = [math]::Round($us, 2); Requests = [int64]$x.requests; Errors = [int64]$x.errors
                }
                $rows.Add($row)
                Write-Host ("  r{0} {1,-17} http={2} RPS={3,10:N0}  P50={4,6:N2}  P99={5,6:N2}  CPU={6,6:N1}us/req" -f $r, $v.Id, $gotVersion, $row.Rps, $row.P50, $row.P99, $row.UsPerReq)
            }
            finally {
                if ($gw -and -not $gw.HasExited) { Stop-Process -Id $gw.Id -Force -ErrorAction SilentlyContinue }
                $gw = $null
                Start-Sleep -Seconds 2
            }
        }
    }

    Write-Host "[4/4] 生成汇总 ..." -ForegroundColor Yellow
    $csv = Join-Path $outAbs "out/transport-ab-samples.csv"
    $rows | Export-Csv -Path $csv -NoTypeInformation -Encoding UTF8

    $minRound = if ($Rounds -ge 2) { 2 } else { 1 }
    $controlRows = @($rows | Where-Object { $_.Variant -eq "h1" -and $_.Round -ge $minRound })
    $cRps = Get-Avg $controlRows "Rps"
    $cCpu = Get-Avg $controlRows "UsPerReq"
    $cP50 = Get-Avg $controlRows "P50"
    $cP99 = Get-Avg $controlRows "P99"

    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("# 传输层 A/B 结果 $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')")
    $lines.Add("")
    $lines.Add("- 网关：当前工作树 HEAD；基线配置同 ``scripts/bench.appsettings.json``，仅统一增加 Kestrel 明文端点 8080(HTTP/1.1) 与 8082(HTTP/2)，未改动任何业务配置")
    $lines.Add("- 并发 $Concurrency，每轮 $Duration s + 预热 ${Warmup}s；共 $Rounds 轮，第 1 轮丢弃，变体顺序按轮次轮转；每个样本都重启网关")
    $lines.Add("- 机器：$env:NUMBER_OF_PROCESSORS 逻辑核 / $([System.Environment]::OSVersion.VersionString) / dotnet $(dotnet --version)")
    $lines.Add("")
    $lines.Add("## 变体")
    $lines.Add("")
    $lines.Add("| 变体 | 说明 | 入口协议 | 上游协议 |")
    $lines.Add("| --- | --- | --- | --- |")
    foreach ($v in $variants) {
        $up = if ($v.UpstreamH2) { "h2c" } else { "HTTP/1.1" }
        $lines.Add(("| {0} | {1} | {2} | {3} |" -f $v.Id, $v.Desc, $v.Expect, $up))
    }
    $lines.Add("")
    $lines.Add("## 逐轮明细")
    $lines.Add("")
    $lines.Add("| 轮 | 变体 | HTTP | RPS | P50 ms | P99 ms | CPU µs/req | 失败 |")
    $lines.Add("| --- | --- | --- | --- | --- | --- | --- | --- |")
    foreach ($row in $rows) {
        $lines.Add(("| {0} | {1} | {2} | {3:N0} | {4} | {5} | {6} | {7} |" -f $row.Round, $row.Variant, $row.HttpVersion, $row.Rps, $row.P50, $row.P99, $row.UsPerReq, $row.Errors))
    }
    $lines.Add("")
    $lines.Add("## 稳态均值（丢弃第 1 轮）与相对 control 变化")
    $lines.Add("")
    $lines.Add("| 变体 | RPS | ΔRPS | P50 ms | P99 ms | CPU µs/req | ΔCPU |")
    $lines.Add("| --- | --- | --- | --- | --- | --- | --- |")
    foreach ($v in $variants) {
        $vr = @($rows | Where-Object { $_.Variant -eq $v.Id -and $_.Round -ge $minRound })
        $rps = Get-Avg $vr "Rps"
        $cpu = Get-Avg $vr "UsPerReq"
        $p50 = Get-Avg $vr "P50"
        $p99 = Get-Avg $vr "P99"
        $dRps = if ($cRps -gt 0) { ($rps - $cRps) / $cRps * 100 } else { 0 }
        $dCpu = if ($cCpu -gt 0) { ($cpu - $cCpu) / $cCpu * 100 } else { 0 }
        if ($v.Id -eq "h1") {
            $lines.Add(("| {0} | {1:N0} | — | {2} | {3} | {4:N1} | — |" -f $v.Id, $rps, [math]::Round($p50, 2), [math]::Round($p99, 2), $cpu))
        } else {
            $lines.Add(("| {0} | {1:N0} | {2:+0.0;-0.0;0.0}% | {3} | {4} | {5:N1} | {6:+0.0;-0.0;0.0}% |" -f $v.Id, $rps, $dRps, [math]::Round($p50, 2), [math]::Round($p99, 2), $cpu, $dCpu))
        }
    }
    $lines.Add("")
    $lines.Add("判读：CPU µs/req 是网关进程 CPU 时间/请求，受宿主机抢占影响小于墙钟吞吐；协议字段已校验为实际协商结果，不会把降级样本当 h2 用。")
    $report = Join-Path $outAbs "out/transport-ab-summary.md"
    $lines | Set-Content $report -Encoding UTF8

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
