<#
.SYNOPSIS
  功能路径新旧版 A/B：在缓存 / JWT / WAF / 访问日志分别开启时，交替压测旧版与新版网关。

.DESCRIPTION
  bench.appsettings.json 把缓存、JWT、WAF、访问日志几乎全部关掉了，所以常规压测
  测不到这些功能路径。本脚本为每个功能生成一份配置（其余变量保持一致），在同一台
  机器、同一个后端、同一组压测工具下交替启动旧版（-OldRef，默认 eb6b69b）与新版
  网关，每轮重启进程、偶数轮反序执行，丢弃第 1 轮作为预热。

  场景：
    control           功能关闭，作为机器噪声/漂移对照
    cache-hit         缓存命中路径（固定 URL，重复命中）
    cache-miss-stream 缓存开启但响应不可缓存：新版零拷贝直通，旧版仍整段缓冲
    cache-file-stream 缓存开启 + 1MB 文件响应（不可缓存）：大响应流式能力对比
    cache-sse         缓存开启 + SSE：新版保持流式首包，旧版会攒到流结束才吐
    jwt-hs256         JWT HS256 校验（旧版每请求 ResolveSecret + new HMACSHA256）
    jwt-rs256         JWT RS256 校验（旧版每请求 ImportFromPem + 新建 RSA）
    waf               WAF 开启（旧版每请求为豁免规则拼正则）
    access-log        访问日志开启（旧版累计文件字节判断导致每行 Flush）

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts/feature-ab.ps1
  powershell -ExecutionPolicy Bypass -File scripts/feature-ab.ps1 -Only waf,access-log -Rounds 3
#>
param(
    [string]$OldRef = "eb6b69b",
    [int]$Rounds = 3,
    [int]$Concurrency = 32,
    [int]$Duration = 15,
    [int]$Warmup = 3,
    [string]$BackendPort = "5101",
    [string]$GatewayPort = "8080",
    [string]$OutDir = ".artifacts/feature-ab",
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

$hsSecret = "bench-jwt-hs256-secret-2026"
$publicKeyPem = ""
$rsaKeyPath = ""

$scenarios = @(
    @{
        Id = "control"; Desc = "基线（功能关闭）"; Mode = "json"; UrlPath = "/api/echo"; Concurrency = 0
        Apply = { param($c, $ctx) }
        ExtraArgs = @()
    },
    @{
        Id = "cache-hit"; Desc = "响应缓存命中"; Mode = "json"; UrlPath = "/api/echo"; Concurrency = 0
        Apply = { param($c, $ctx)
            $c.Gateway.Cache.Enabled = $true
            $c.Gateway.Cache.DefaultTtlSeconds = 30
            $c.Gateway.Cache.MaxCacheEntries = 10000
            $c.Gateway.Cache.CacheableStatusCodes = @(200)
        }
        ExtraArgs = @()
    },
    @{
        Id = "cache-miss-stream"; Desc = "缓存开启 + 不可缓存响应（小 JSON 透传）"; Mode = "json"; UrlPath = "/api/echo"; Concurrency = 0
        Apply = { param($c, $ctx)
            $c.Gateway.Cache.Enabled = $true
            $c.Gateway.Cache.DefaultTtlSeconds = 30
            $c.Gateway.Cache.MaxCacheEntries = 10000
            # 200 不在可缓存状态码里：旧版仍把整个响应攒进 MemoryStream 再拷贝；
            # 新版 Decide() 立即判定不捕获，边写边直通。
            $c.Gateway.Cache.CacheableStatusCodes = @(201)
        }
        ExtraArgs = @()
    },
    @{
        Id = "cache-file-stream"; Desc = "缓存开启 + 1MB 文件响应（不可缓存）"; Mode = "file"; UrlPath = "/api/file?bytes=1048576"; Concurrency = 8
        Apply = { param($c, $ctx)
            $c.Gateway.Cache.Enabled = $true
            $c.Gateway.Cache.DefaultTtlSeconds = 30
            $c.Gateway.Cache.MaxCacheEntries = 10000
            $c.Gateway.Cache.CacheableStatusCodes = @(201)
        }
        ExtraArgs = @()
    },
    @{
        Id = "cache-sse"; Desc = "缓存开启 + SSE 长连接"; Mode = "sse"; UrlPath = "/api/stream?interval=20&count=50"; Concurrency = 20
        Apply = { param($c, $ctx)
            $c.Gateway.Cache.Enabled = $true
            $c.Gateway.Cache.DefaultTtlSeconds = 30
            $c.Gateway.Cache.MaxCacheEntries = 10000
            $c.Gateway.Cache.CacheableStatusCodes = @(201)
        }
        ExtraArgs = @()
    },
    @{
        Id = "jwt-hs256"; Desc = "JWT HS256 校验"; Mode = "json"; UrlPath = "/api/echo"; Concurrency = 0
        Apply = { param($c, $ctx)
            Set-JsonProp $c.Gateway.Auth "Jwt" ([pscustomobject]@{
                Enabled = $true; Secret = $hsSecret; PublicKeyPem = ""; Issuer = ""; Audience = ""
                ClockSkewSeconds = 60; RequireExpiry = $true; ClaimsHeader = "X-Jwt-Sub"
            })
        }
        ExtraArgs = @("--jwt-secret", $hsSecret)
    },
    @{
        Id = "jwt-rs256"; Desc = "JWT RS256 校验"; Mode = "json"; UrlPath = "/api/echo"; Concurrency = 0
        Apply = { param($c, $ctx)
            Set-JsonProp $c.Gateway.Auth "Jwt" ([pscustomobject]@{
                Enabled = $true; Secret = ""; PublicKeyPem = $ctx.PublicKeyPem; Issuer = ""; Audience = ""
                ClockSkewSeconds = 60; RequireExpiry = $true; ClaimsHeader = "X-Jwt-Sub"
            })
        }
        ExtraArgs = @("--jwt-rs256-key", $rsaKeyPath)
    },
    @{
        Id = "waf"; Desc = "WAF 开启（URL 检测 + 默认豁免规则）"; Mode = "json"; UrlPath = "/api/echo"; Concurrency = 0
        Apply = { param($c, $ctx)
            Set-JsonProp $c.Gateway "Waf" ([pscustomobject]@{ Enabled = $true; Mode = 2; ScanUrl = $true; ScanBody = $false })
        }
        ExtraArgs = @()
    },
    @{
        Id = "access-log"; Desc = "Nginx 访问日志开启"; Mode = "json"; UrlPath = "/api/echo"; Concurrency = 0; CleanLogs = $true
        Apply = { param($c, $ctx)
            $c.Gateway.NginxAccessLog.Enabled = $true
            $c.Gateway.NginxAccessLog.Format = "combined"
            $c.Gateway.NginxAccessLog.Path = "logs/access.log"
            $c.Gateway.NginxAccessLog.MaxFileBytes = 104857600
            $c.Gateway.NginxAccessLog.RetainedFiles = 2
            $c.Gateway.NginxAccessLog.IgnoreStatusCodes = @()
            $c.Gateway.NginxAccessLog.IncludeCorrelationId = $false
        }
        ExtraArgs = @()
    }
)

if ($Only.Count -gt 0) {
    $scenarios = @($scenarios | Where-Object { $Only -contains $_.Id })
    if ($scenarios.Count -eq 0) { throw "没有匹配的场景：$($Only -join ', ')" }
}

try {
    $outAbs = Join-Path $root $OutDir
    New-Item -ItemType Directory -Force -Path (Join-Path $outAbs "out") | Out-Null
    $keysDir = Join-Path $outAbs "keys"
    $keyPrefix = Join-Path $keysDir "jwt-rsa"

    if (-not $SkipPublish) {
        Write-Host "[1/4] 发布新版网关 / 旧版网关($OldRef) / 压测工具 ..." -ForegroundColor Yellow
        $newDir = Join-Path $outAbs "gateway-new"
        $oldDir = Join-Path $outAbs "gateway-old"
        & dotnet publish "src/DotNet.Yarp.Reverse.Proxy.Gateway.Web" -c Release -f net10.0 -o $newDir -p:DebugType=none -p:DebugSymbols=false | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "新版网关发布失败" }
        & dotnet publish "tools/GatewayBenchBackend" -c Release -o (Join-Path $outAbs "backend") | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "压测后端发布失败" }
        & dotnet publish "tools/GatewayBench" -c Release -o (Join-Path $outAbs "bench") | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "压测客户端发布失败" }

        $oldSrc = Join-Path $outAbs "old-src"
        & git worktree prune
        if (Test-Path $oldSrc) { & git worktree remove --force $oldSrc 2>$null; Remove-Item $oldSrc -Recurse -Force -ErrorAction SilentlyContinue }
        & git worktree add --detach $oldSrc $OldRef | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "无法检出旧版 $OldRef" }
        try {
            & dotnet publish (Join-Path $oldSrc "src/DotNet.Yarp.Reverse.Proxy.Gateway.Web") -c Release -f net10.0 -o $oldDir -p:DebugType=none -p:DebugSymbols=false | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "旧版网关发布失败（$OldRef）" }
        } finally {
            & git worktree remove --force $oldSrc 2>$null
        }
    }

    $benchDll = Join-Path $outAbs "bench/GatewayBench.dll"
    if (-not (Test-Path $benchDll)) { throw "缺少压测客户端：$benchDll（去掉 -SkipPublish 重新发布）" }
    if (-not (Test-Path ($keyPrefix + ".pub"))) {
        & dotnet $benchDll --gen-rsa-keypair $keyPrefix | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "RSA 密钥生成失败" }
    }
    $publicKeyPem = [System.IO.File]::ReadAllText($keyPrefix + ".pub")
    $rsaKeyPath = $keyPrefix + ".key"
    $ctx = @{ PublicKeyPem = $publicKeyPem; RsaKeyPath = $rsaKeyPath }
    # 场景表在脚本顶部构造，此时 $rsaKeyPath 还是空串，这里补上实际密钥路径。
    foreach ($sc in $scenarios) {
        if ($sc.Id -eq "jwt-rs256") { $sc.ExtraArgs = @("--jwt-rs256-key", $rsaKeyPath) }
    }

    $variants = @(
        @{ Name = "old"; Dir = (Join-Path $outAbs "gateway-old") },
        @{ Name = "new"; Dir = (Join-Path $outAbs "gateway-new") }
    )
    foreach ($v in $variants) {
        if (-not (Test-Path (Join-Path $v.Dir "DotNet.Yarp.Reverse.Proxy.Gateway.Web.dll"))) { throw "缺少网关发布目录：$($v.Dir)" }
        Set-CoreLogWarn $v.Dir
        Remove-Item (Join-Path $v.Dir "Log") -Recurse -Force -ErrorAction SilentlyContinue
    }

    Write-Host "[2/4] 启动压测后端 $BackendPort ..." -ForegroundColor Yellow
    $backend = Start-Process dotnet -ArgumentList @((Join-Path $outAbs "backend/GatewayBenchBackend.dll"), "--port", $BackendPort) -PassThru -WindowStyle Hidden
    if (-not (Wait-Health "http://127.0.0.1:$BackendPort/health")) { throw "backend did not become healthy" }

    $rows = New-Object System.Collections.Generic.List[object]
    $scenarioIndex = 0
    foreach ($sc in $scenarios) {
        $scenarioIndex++
        Write-Host ("[3/4] 场景 {0}/{1}: {2} — {3}" -f $scenarioIndex, $scenarios.Count, $sc.Id, $sc.Desc) -ForegroundColor Cyan
        $scDir = Join-Path $outAbs ("setup/" + $sc.Id)
        New-Item -ItemType Directory -Force -Path $scDir | Out-Null

        for ($r = 1; $r -le $Rounds; $r++) {
            $order = if ($r % 2 -eq 0) { @($variants)[($variants.Count - 1)..0] } else { $variants }
            foreach ($v in $order) {
                $cfg = [System.IO.File]::ReadAllText((Join-Path $root "scripts/bench.appsettings.json"), [System.Text.Encoding]::UTF8) | ConvertFrom-Json
                & $sc.Apply $cfg $ctx
                $cfgPath = Join-Path $v.Dir "appsettings.json"
                $json = $cfg | ConvertTo-Json -Depth 32
                [System.IO.File]::WriteAllText($cfgPath, $json, (New-Object System.Text.UTF8Encoding($false)))
                if ($sc.CleanLogs) {
                    Remove-Item (Join-Path $v.Dir "logs") -Recurse -Force -ErrorAction SilentlyContinue
                }

                $gw = Start-Process dotnet -ArgumentList @(
                    (Join-Path $v.Dir "DotNet.Yarp.Reverse.Proxy.Gateway.Web.dll"),
                    "--contentRoot", $v.Dir,
                    "--urls", "http://127.0.0.1:$GatewayPort"
                ) -PassThru -WindowStyle Hidden
                try {
                    if (-not (Wait-Health "http://127.0.0.1:$GatewayPort/health")) { throw "网关未就绪：$($sc.Id) r$r $($v.Name)" }
                    Start-Sleep -Seconds 1

                    $useConc = if ($sc.Concurrency -gt 0) { $sc.Concurrency } else { $Concurrency }
                    $url = "http://127.0.0.1:$GatewayPort$($sc.UrlPath)"
                    $outFile = Join-Path $outAbs ("out/{0}-r{1}-{2}.json" -f $sc.Id, $r, $v.Name)
                    $benchArgs = @(
                        $benchDll,
                        "--url", $url,
                        "--mode", $sc.Mode,
                        "--concurrency", $useConc,
                        "--duration", $Duration,
                        "--warmup", $Warmup,
                        "--label", "$($sc.Id)-r$r-$($v.Name)",
                        "--out", $outFile
                    ) + $sc.ExtraArgs
                    # 宿主机 CPU 抢占会让墙钟吞吐大幅抖动，但网关进程自身消耗的 CPU 时间
                    # （µs/请求）相对稳定，用它作为每条功能路径的"实际工作量"对照。
                    $cpuStart = (Get-Process -Id $gw.Id).TotalProcessorTime.TotalMilliseconds
                    & dotnet @benchArgs | Out-Null
                    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $outFile)) { throw "压测失败：$($sc.Id) r$r $($v.Name)" }
                    $cpuMs = (Get-Process -Id $gw.Id).TotalProcessorTime.TotalMilliseconds - $cpuStart
                    $x = [System.IO.File]::ReadAllText($outFile, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
                    if ($x.errors -gt 0) { throw ("场景 {0} r{1} {2} 出现 {3} 个失败请求（检查配置/认证）" -f $sc.Id, $r, $v.Name, $x.errors) }
                    $usPerReq = if ($x.requests -gt 0) { $cpuMs * 1000.0 / [double]$x.requests } else { 0 }

                    $row = [pscustomobject]@{
                        Scenario = $sc.Id
                        Round = $r
                        Variant = $v.Name
                        Rps = [double]$x.rps
                        P50 = [double]$x.latencyMs.p50
                        P99 = [double]$x.latencyMs.p99
                        TtfbP50 = [double]$x.ttfbMs.p50
                        MbPerSec = [double]$x.mbPerSecond
                        EventsPerSec = [double]$x.eventsPerSecond
                        UsPerReq = [math]::Round($usPerReq, 2)
                        Errors = [int64]$x.errors
                        Requests = [int64]$x.requests
                    }
                    $rows.Add($row)
                    Write-Host ("  r{0} {1,-3} RPS={2,10:N0}  P50={3,7}  P99={4,7}  TTFB50={5,8}  MB/s={6,8:N1}  CPU={7,6:N1}us/req  err={8}" -f `
                        $r, $v.Name, $row.Rps, $row.P50, $row.P99, $row.TtfbP50, $row.MbPerSec, $row.UsPerReq, $row.Errors)
                }
                finally {
                    if ($gw -and -not $gw.HasExited) { Stop-Process -Id $gw.Id -Force -ErrorAction SilentlyContinue }
                    $gw = $null
                    Start-Sleep -Seconds 2
                }
            }
        }
    }

    Write-Host "[4/4] 生成汇总 ..." -ForegroundColor Yellow
    $csv = Join-Path $outAbs "out/feature-ab-samples.csv"
    $rows | Export-Csv -Path $csv -NoTypeInformation -Encoding UTF8

    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("# 功能路径新旧版 A/B 结果 $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')")
    $lines.Add("")
    $lines.Add("- 旧版：``$OldRef``；新版：当前工作树 HEAD")
    $lines.Add("- 并发 $Concurrency（文件 8 / SSE 20），每轮 $Duration s + 预热 ${Warmup}s；共 $Rounds 轮，第 1 轮丢弃，偶数轮反序")
    $lines.Add("- 机器：$env:NUMBER_OF_PROCESSORS 逻辑核 / $([System.Environment]::OSVersion.VersionString) / dotnet $(dotnet --version)")
    $lines.Add("- 只看第 2 轮起的均值；单轮波动参考已有的 ±3%~±13% 噪声带")
    $lines.Add("")
    $lines.Add("## 逐轮明细")
    $lines.Add("")
    $lines.Add("| 场景 | 轮 | 版本 | RPS | P50 ms | P99 ms | TTFB P50 ms | MB/s | CPU µs/req | 失败 |")
    $lines.Add("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |")
    foreach ($row in $rows) {
        $lines.Add(("| {0} | {1} | {2} | {3:N0} | {4} | {5} | {6} | {7:N1} | {8} | {9} |" -f `
            $row.Scenario, $row.Round, $row.Variant, $row.Rps, $row.P50, $row.P99, $row.TtfbP50, $row.MbPerSec, $row.UsPerReq, $row.Errors))
    }
    $lines.Add("")
    $lines.Add("## 稳态均值（丢弃第 1 轮）")
    $lines.Add("")
    $lines.Add("| 场景 | old RPS | new RPS | 变化 | old P50/P99 | new P50/P99 | old TTFB50 | new TTFB50 | old MB/s | new MB/s | old CPU µs/req | new CPU µs/req | CPU 变化 |")
    $lines.Add("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |")
    $minRound = if ($Rounds -ge 2) { 2 } else { 1 }
    foreach ($sc in $scenarios) {
        $steady = @($rows | Where-Object { $_.Scenario -eq $sc.Id -and $_.Round -ge $minRound })
        $oldRows = @($steady | Where-Object { $_.Variant -eq "old" })
        $newRows = @($steady | Where-Object { $_.Variant -eq "new" })
        if ($oldRows.Count -eq 0 -or $newRows.Count -eq 0) { continue }
        $oldRps = Get-Avg $oldRows "Rps"; $newRps = Get-Avg $newRows "Rps"
        $oldP50 = Get-Avg $oldRows "P50"; $newP50 = Get-Avg $newRows "P50"
        $oldP99 = Get-Avg $oldRows "P99"; $newP99 = Get-Avg $newRows "P99"
        $oldTtfb = Get-Avg $oldRows "TtfbP50"; $newTtfb = Get-Avg $newRows "TtfbP50"
        $oldMb = Get-Avg $oldRows "MbPerSec"; $newMb = Get-Avg $newRows "MbPerSec"
        $oldCpu = Get-Avg $oldRows "UsPerReq"; $newCpu = Get-Avg $newRows "UsPerReq"
        $delta = if ($oldRps -gt 0) { ($newRps - $oldRps) / $oldRps * 100 } else { 0 }
        $cpuDelta = if ($oldCpu -gt 0) { ($newCpu - $oldCpu) / $oldCpu * 100 } else { 0 }
        $lines.Add(("| {0} | {1:N0} | {2:N0} | {3:+0.0;-0.0;0.0}% | {4}/{5} | {6}/{7} | {8:N2} | {9:N2} | {10:N1} | {11:N1} | {12:N1} | {13:N1} | {14:+0.0;-0.0;0.0}% |" -f `
            $sc.Id, $oldRps, $newRps, $delta, [math]::Round($oldP50,2), [math]::Round($oldP99,2), [math]::Round($newP50,2), [math]::Round($newP99,2), $oldTtfb, $newTtfb, $oldMb, $newMb, $oldCpu, $newCpu, $cpuDelta))
    }
    $lines.Add("")
    $lines.Add("判读：control 的变化代表机器噪声/漂移；场景变化应明显超出 control 才能归因于代码。
CPU µs/req 是网关进程的 CPU 时间/请求，受宿主机抢占影响较小，用来交叉验证墙钟吞吐的差异。")
    $lines.Add("SSE 场景看 TTFB P50（旧版缓存中间件把整条流攒进 MemoryStream 再拷贝，首包≈整条流时长）。")
    $lines.Add("文件场景看 MB/s（旧版缓存开启时把 1MB 响应完整缓冲后再拷贝一遍）。")
    $report = Join-Path $outAbs "out/feature-ab-summary.md"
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
