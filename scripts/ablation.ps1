<#
.SYNOPSIS
  中间件消融：逐个关闭 bench 配置里的可选中间件，量化每个组件在每请求上的固定开销。

.DESCRIPTION
  bench.appsettings.json 只启用了"代理链路"必需的中间件（压缩、安全头、扩展名黑名单、
  请求体限制、熔断、重试、管理端点、指标、限流、CORS、YARP），其余功能开关本来就是 false。
  常规压测算出来的是"全部打开"的总成本；本脚本在同一份发布、同一台机器上，每轮重启网关，
  每次只关掉一个组件（以及最后全部关掉），与紧跟其前后的 control 成对比较。

  输出两套指标：
    - RPS / P50 / P99：墙钟吞吐，受宿主机抢占影响较大；
    - 网关进程 CPU µs/req：网关自身 CPU 时间 / 请求数，用来确认差异确实来自网关工作量。
  找不到配置开关的组件（Metrics、RateLimit、CORS、ForwardedHeaders、YARP）不在消融列表里，
  它们的成本留在 control 中，用 dotnet-trace CPU 采样另做拆解。

  场景：
    direct              直连压测后端（不经网关），作为整条网关链路的地板
    no-compression      关闭响应压缩
    no-correlation      关闭 X-Request-ID
    no-security-headers 关闭安全响应头
    no-aspx             关闭扩展名黑名单（Security）
    no-request-size     关闭请求体大小限制
    no-circuit-breaker  关闭熔断
    no-retry            关闭重试包装
    no-admin            关闭 /admin/status 与 /admin/reload
    all-off             以上全部关闭（只剩 Metrics / RateLimit / CORS / 转发头 / YARP）

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts/ablation.ps1
  powershell -ExecutionPolicy Bypass -File scripts/ablation.ps1 -Only no-compression,all-off -Rounds 3
#>
param(
    [int]$Rounds = 3,
    [int]$Concurrency = 32,
    [int]$Duration = 10,
    [int]$Warmup = 2,
    [string]$BackendPort = "5101",
    [string]$GatewayPort = "8080",
    [string]$OutDir = ".artifacts/ablation",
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

# 关闭清单：每个 Action 接收配置对象，只改一个组件的 Enabled。
$switches = @(
    @{ Id = "no-compression";      Desc = "关闭响应压缩";          Action = { param($c) $c.Gateway.Compression.Enabled = $false } },
    @{ Id = "no-correlation";      Desc = "关闭 X-Request-ID";     Action = { param($c) $c.Gateway.CorrelationId.Enabled = $false } },
    @{ Id = "no-security-headers"; Desc = "关闭安全响应头";        Action = { param($c) $c.Gateway.SecurityHeaders.Enabled = $false } },
    @{ Id = "no-aspx";             Desc = "关闭扩展名黑名单";      Action = { param($c) $c.Gateway.Security.Enabled = $false } },
    @{ Id = "no-request-size";     Desc = "关闭请求体大小限制";    Action = { param($c) $c.Gateway.RequestSize.Enabled = $false } },
    @{ Id = "no-circuit-breaker";  Desc = "关闭熔断";              Action = { param($c) $c.Gateway.CircuitBreaker.Enabled = $false } },
    @{ Id = "no-retry";            Desc = "关闭重试包装";          Action = { param($c) $c.Gateway.Retry.Enabled = $false } },
    @{ Id = "no-admin";            Desc = "关闭管理端点";          Action = { param($c) $c.Gateway.Admin.Enabled = $false } }
)

$scenarios = New-Object System.Collections.Generic.List[object]
$scenarios.Add(@{ Id = "direct"; Desc = "直连后端（不经网关）"; IsDirect = $true; Actions = @() })
foreach ($s in $switches) {
    $scenarios.Add(@{ Id = $s.Id; Desc = $s.Desc; IsDirect = $false; Actions = @($s.Action) })
}
$scenarios.Add(@{
    Id = "all-off"; Desc = "以上组件全部关闭"; IsDirect = $false
    Actions = @($switches | ForEach-Object { $_.Action })
})

if ($Only.Count -gt 0) {
    $filtered = @($scenarios | Where-Object { $Only -contains $_.Id })
    if ($filtered.Count -eq 0) { throw "没有匹配的场景：$($Only -join ', ')" }
    $scenarios = New-Object System.Collections.Generic.List[object]
    foreach ($f in $filtered) { $scenarios.Add($f) }
}

# 对每个场景生成一份配置；control 用原始 bench 配置。
function New-Config {
    param($Scenario, [switch]$Apply)
    $cfg = [System.IO.File]::ReadAllText((Join-Path $root "scripts/bench.appsettings.json"), [System.Text.Encoding]::UTF8) | ConvertFrom-Json
    if ($Apply) {
        foreach ($a in $Scenario.Actions) { & $a $cfg }
    }
    return $cfg
}

try {
    $outAbs = Join-Path $root $OutDir
    New-Item -ItemType Directory -Force -Path (Join-Path $outAbs "out") | Out-Null
    $gwDir = Join-Path $outAbs "gateway"

    if (-not $SkipPublish) {
        Write-Host "[1/4] 发布当前网关 / 压测后端 / 压测客户端 ..." -ForegroundColor Yellow
        & dotnet publish "src/DotNet.Yarp.Reverse.Proxy.Gateway.Web" -c Release -f net10.0 -o $gwDir -p:DebugType=none -p:DebugSymbols=false | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "网关发布失败" }
        & dotnet publish "tools/GatewayBenchBackend" -c Release -o (Join-Path $outAbs "backend") | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "压测后端发布失败" }
        & dotnet publish "tools/GatewayBench" -c Release -o (Join-Path $outAbs "bench") | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "压测客户端发布失败" }
    }

    $gwDll = Join-Path $gwDir "DotNet.Yarp.Reverse.Proxy.Gateway.Web.dll"
    $benchDll = Join-Path $outAbs "bench/GatewayBench.dll"
    if (-not (Test-Path $gwDll)) { throw "缺少网关发布：$gwDll（去掉 -SkipPublish 重新发布）" }
    if (-not (Test-Path $benchDll)) { throw "缺少压测客户端：$benchDll（去掉 -SkipPublish 重新发布）" }
    Set-CoreLogWarn $gwDir
    Remove-Item (Join-Path $gwDir "Log") -Recurse -Force -ErrorAction SilentlyContinue

    Write-Host "[2/4] 启动压测后端 $BackendPort ..." -ForegroundColor Yellow
    $backend = Start-Process dotnet -ArgumentList @((Join-Path $outAbs "backend/GatewayBenchBackend.dll"), "--port", $BackendPort) -PassThru -WindowStyle Hidden
    if (-not (Wait-Health "http://127.0.0.1:$BackendPort/health")) { throw "backend did not become healthy" }

    $rows = New-Object System.Collections.Generic.List[object]

    function Invoke-Run {
        param([string]$ScenarioId, [string]$Variant, [int]$Round, [string]$Url, [switch]$WithGateway)
        $outFile = Join-Path $outAbs ("out/{0}-r{1}-{2}.json" -f $ScenarioId, $Round, $Variant)
        $benchArgs = @(
            $benchDll,
            "--url", $Url,
            "--mode", "json",
            "--concurrency", $Concurrency,
            "--duration", $Duration,
            "--warmup", $Warmup,
            "--label", "$ScenarioId-r$Round-$Variant",
            "--out", $outFile
        )
        $script:gw = $null
        if ($WithGateway) {
            $script:gw = Start-Process dotnet -ArgumentList @(
                $gwDll,
                "--contentRoot", $gwDir,
                "--urls", "http://127.0.0.1:$GatewayPort"
            ) -PassThru -WindowStyle Hidden
            if (-not (Wait-Health "http://127.0.0.1:$GatewayPort/health")) { throw "网关未就绪：$ScenarioId r$Round $Variant" }
            Start-Sleep -Seconds 1
        }
        try {
            $cpuMs = 0.0
            if ($WithGateway) {
                $cpuStart = (Get-Process -Id $script:gw.Id).TotalProcessorTime.TotalMilliseconds
                & dotnet @benchArgs | Out-Null
                if ($LASTEXITCODE -ne 0 -or -not (Test-Path $outFile)) { throw "压测失败：$ScenarioId r$Round $Variant" }
                $cpuMs = (Get-Process -Id $script:gw.Id).TotalProcessorTime.TotalMilliseconds - $cpuStart
            } else {
                & dotnet @benchArgs | Out-Null
                if ($LASTEXITCODE -ne 0 -or -not (Test-Path $outFile)) { throw "压测失败：$ScenarioId r$Round $Variant" }
            }
            $x = [System.IO.File]::ReadAllText($outFile, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
            if ($x.errors -gt 0) { throw ("场景 {0} r{1} {2} 出现 {3} 个失败请求" -f $ScenarioId, $Round, $Variant, $x.errors) }
            $usPerReq = if ($WithGateway -and $x.requests -gt 0) { $cpuMs * 1000.0 / [double]$x.requests } else { 0 }
            $row = [pscustomobject]@{
                Scenario = $ScenarioId
                Round = $Round
                Variant = $Variant
                Rps = [double]$x.rps
                P50 = [double]$x.latencyMs.p50
                P99 = [double]$x.latencyMs.p99
                UsPerReq = [math]::Round($usPerReq, 2)
                Errors = [int64]$x.errors
                Requests = [int64]$x.requests
            }
            $rows.Add($row)
            Write-Host ("  r{0} {1,-19} RPS={2,10:N0}  P50={3,6:N2}  P99={4,6:N2}  CPU={5,6:N1}us/req" -f `
                $Round, $Variant, $row.Rps, $row.P50, $row.P99, $row.UsPerReq)
        }
        finally {
            if ($script:gw -and -not $script:gw.HasExited) { Stop-Process -Id $script:gw.Id -Force -ErrorAction SilentlyContinue }
            $script:gw = $null
            if ($WithGateway) { Start-Sleep -Seconds 2 }
        }
    }

    $idx = 0
    foreach ($sc in $scenarios) {
        $idx++
        Write-Host ("[3/4] 场景 {0}/{1}: {2} — {3}" -f $idx, $scenarios.Count, $sc.Id, $sc.Desc) -ForegroundColor Cyan
        for ($r = 1; $r -le $Rounds; $r++) {
            if ($sc.IsDirect) {
                Invoke-Run -ScenarioId $sc.Id -Variant "direct" -Round $r -Url "http://127.0.0.1:$BackendPort/api/echo"
                continue
            }
            # 每轮先写配置（control 与 variant 共用网关目录，启动前覆盖 appsettings.json）。
            $pair = @("control", "variant")
            if ($r % 2 -eq 0) { $pair = @("variant", "control") }
            foreach ($kind in $pair) {
                $cfg = if ($kind -eq "variant") { New-Config -Scenario $sc -Apply } else { New-Config -Scenario $sc }
                $cfgPath = Join-Path $gwDir "appsettings.json"
                $json = $cfg | ConvertTo-Json -Depth 32
                [System.IO.File]::WriteAllText($cfgPath, $json, (New-Object System.Text.UTF8Encoding($false)))
                Invoke-Run -ScenarioId $sc.Id -Variant $kind -Round $r -Url "http://127.0.0.1:$GatewayPort/api/echo" -WithGateway
            }
        }
    }

    Write-Host "[4/4] 生成汇总 ..." -ForegroundColor Yellow
    $csv = Join-Path $outAbs "out/ablation-samples.csv"
    $rows | Export-Csv -Path $csv -NoTypeInformation -Encoding UTF8

    $minRound = if ($Rounds -ge 2) { 2 } else { 1 }
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("# 中间件消融结果 $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')")
    $lines.Add("")
    $lines.Add("- 网关：当前工作树 HEAD；场景逐个把配置项改成 ``false``，其余与 ``scripts/bench.appsettings.json`` 一致")
    $lines.Add("- 并发 $Concurrency，每轮 $Duration s + 预热 ${Warmup}s；共 $Rounds 轮，丢弃第 1 轮，偶数轮反序")
    $lines.Add("- 机器：$env:NUMBER_OF_PROCESSORS 逻辑核 / $([System.Environment]::OSVersion.VersionString) / dotnet $(dotnet --version)")
    $lines.Add("- 每个场景的 variant 都与同轮紧邻的 control 成对比较；CPU µs/req 只统计网关进程自身 CPU 时间")
    $lines.Add("")
    $lines.Add("## 逐轮明细")
    $lines.Add("")
    $lines.Add("| 场景 | 轮 | 变体 | RPS | P50 ms | P99 ms | CPU µs/req | 失败 |")
    $lines.Add("| --- | --- | --- | --- | --- | --- | --- | --- |")
    foreach ($row in $rows) {
        $lines.Add(("| {0} | {1} | {2} | {3:N0} | {4:N2} | {5:N2} | {6:N1} | {7} |" -f `
            $row.Scenario, $row.Round, $row.Variant, $row.Rps, $row.P50, $row.P99, $row.UsPerReq, $row.Errors))
    }
    $lines.Add("")
    $lines.Add("## 稳态均值与开销（丢弃第 1 轮）")
    $lines.Add("")
    $lines.Add("| 场景 | 说明 | control RPS | variant RPS | RPS 变化 | control CPU | variant CPU | 逐轮配对 ΔCPU µs/req | ΔCPU 中位数 | 中位占比 |")
    $lines.Add("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |")
    foreach ($sc in $scenarios) {
        $steady = @($rows | Where-Object { $_.Scenario -eq $sc.Id -and $_.Round -ge $minRound })
        if ($sc.IsDirect) {
            if ($steady.Count -eq 0) { continue }
            $dRps = Get-Avg $steady "Rps"; $dP50 = Get-Avg $steady "P50"; $dP99 = Get-Avg $steady "P99"
            # 取所有非 direct 场景的 control 稳态均值作为"网关完整链路"对照
            $allControl = @($rows | Where-Object { $_.Scenario -ne "direct" -and $_.Variant -eq "control" -and $_.Round -ge $minRound })
            if ($allControl.Count -gt 0) {
                $cRps = Get-Avg $allControl "Rps"; $cCpu = Get-Avg $allControl "UsPerReq"
                $ratio = if ($dRps -gt 0) { $cRps / $dRps } else { 0 }
                $lines.Add(("| direct | {0} | {1:N0}（直连 {2:N0}） | — | 网关为直连的 {3:P0} | {4:N1} | — | — | — | — |" -f `
                    $sc.Desc, $cRps, $dRps, $ratio, $cCpu))
            } else {
                $lines.Add(("| direct | {0} | — | {1:N0} | — | — | — | — | — | — |" -f $sc.Desc, $dRps))
            }
            continue
        }
        $cRows = @($steady | Where-Object { $_.Variant -eq "control" })
        $vRows = @($steady | Where-Object { $_.Variant -eq "variant" })
        if ($cRows.Count -eq 0 -or $vRows.Count -eq 0) { continue }
        $cRps = Get-Avg $cRows "Rps"; $vRps = Get-Avg $vRows "Rps"
        $cCpu = Get-Avg $cRows "UsPerReq"; $vCpu = Get-Avg $vRows "UsPerReq"
        $rpsDelta = if ($cRps -gt 0) { ($vRps - $cRps) / $cRps * 100 } else { 0 }
        $paired = @()
        foreach ($c1 in $cRows) {
            $v1 = @($vRows | Where-Object { $_.Round -eq $c1.Round }) | Select-Object -First 1
            if ($v1) {
                $d = [double]$c1.UsPerReq - [double]$v1.UsPerReq
                $pct = if ($c1.UsPerReq -gt 0) { $d / [double]$c1.UsPerReq * 100 } else { 0 }
                $paired += ("r{0}:{1:+0.0;-0.0;0.0}({2:+0;-0}%)" -f $c1.Round, $d, $pct)
            }
        }
        $deltas = @($cRows | ForEach-Object {
            $c1 = $_; $v1 = @($vRows | Where-Object { $_.Round -eq $c1.Round }) | Select-Object -First 1
            if ($v1) { [double]$c1.UsPerReq - [double]$v1.UsPerReq }
        } | Sort-Object)
        $med = 0.0
        if ($deltas.Count -gt 0) {
            $mid = [int][math]::Floor($deltas.Count / 2)
            if ($deltas.Count % 2 -eq 1) { $med = $deltas[$mid] } else { $med = ($deltas[$mid - 1] + $deltas[$mid]) / 2 }
        }
        $medPct = if ($cCpu -gt 0) { $med / $cCpu * 100 } else { 0 }
        $lines.Add(("| {0} | {1} | {2:N0} | {3:N0} | {4:+0.0;-0.0;0.0}% | {5:N1} | {6:N1} | {7} | {8:+0.0;-0.0;0.0} | {9:+0.0;-0.0;0.0}% |" -f `
            $sc.Id, $sc.Desc, $cRps, $vRps, $rpsDelta, $cCpu, $vCpu, ($paired -join " "), $med, $medPct))
    }
    $lines.Add("")
    $lines.Add("判读：变体是「关掉某组件」，所以 variant 比 control 快/省 CPU 的部分就是该组件在热路径上的成本。")
    $lines.Add("RPS 受宿主机抢占影响大，优先看 CPU µs/req；差值小于 1%~2% 可视为噪声。")
    $report = Join-Path $outAbs "out/ablation-summary.md"
    $lines | Set-Content $report -Encoding UTF8
    Write-Host ""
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
