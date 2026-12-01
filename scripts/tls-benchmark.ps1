<#
.SYNOPSIS
  TLS / HTTP2 压测：同一进程内对比 明文 h1.1、TLS h1.1、TLS h2（多连接 / 单连接多路复用）。

.DESCRIPTION
  为什么用 Service 宿主：Gateway:Tls 只在「自己接管传输层」的宿主里生效（ownsTransport=true）。
  Web 宿主把 TLS 交给 IIS，所以这里发布 Service 并以「无参数直跑」模式启动——等价生产形态，
  也顺带验证了 without-IIS 路径在 TLS 下的行为。

  证书：首次运行用 New-SelfSignedCertificate 生成自签名 pfx（口令走环境变量 GW_PFX_PASSWORD），
  导入后立即从证书存储移除，不污染开发机。压测客户端用 --insecure 跳过链校验，
  但握手与对称加解密全程执行，测到的仍是真实 TLS 开销。

  产出（默认 .artifacts/tls）：
    gateway/   Service 发布产物 + certs/gw-local.pfx + 压测配置
    out/       每组 JSON 明细 + 汇总 md（含网关进程 CPU 占用）

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts/tls-benchmark.ps1
  powershell -ExecutionPolicy Bypass -File scripts/tls-benchmark.ps1 -Rounds 3 -Concurrency 64
#>
param(
    [int]$Concurrency = 32,
    [int]$Duration = 15,
    [int]$Warmup = 3,
    [int]$Rounds = 2,
    [int]$FileConcurrency = 8,
    [string]$BackendPort = "5101",
    [string]$HttpPort = "8080",
    [string]$HttpsPort = "8443",
    [string]$OutDir = ".artifacts/tls",
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"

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
            # 还没起来
        }
        Start-Sleep -Milliseconds 300
    }
    throw "服务在 $TimeoutSeconds 秒内没有就绪：$Url"
}

function Wait-Tls {
    param([string]$Url, [int]$TimeoutSeconds = 40)
    # 自签名证书只能用 curl -k 探活：PS 5.1 的 Invoke-WebRequest 没有 -SkipCertificateCheck。
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $code = & curl.exe -sk -o NUL -w "%{http_code}" --max-time 3 $Url 2>$null
        if ($code -eq "200") { return }
        Start-Sleep -Milliseconds 300
    }
    throw "TLS 端点没有就绪（握手失败或端口未监听）：$Url"
}

try {
    New-Item -ItemType Directory -Force -Path (Join-Path $OutDir "out") | Out-Null
    $gwDir = (Resolve-Path (Join-Path $OutDir "gateway") -ErrorAction SilentlyContinue)

    if (-not $SkipPublish) {
        Write-Host "[1/5] 发布 Service 宿主、压测后端与客户端 ..." -ForegroundColor Yellow
        & dotnet publish "src/DotNet.Yarp.Reverse.Proxy.Gateway.Service" -c Release -f net10.0 `
            -o (Join-Path $OutDir "gateway") -p:DebugType=none -p:DebugSymbols=false | Out-Null
        & dotnet publish "tools/GatewayBenchBackend" -c Release -o (Join-Path $OutDir "backend") | Out-Null
        & dotnet publish "tools/GatewayBench" -c Release -o (Join-Path $OutDir "bench") | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "发布失败" }
        $gwDir = (Resolve-Path (Join-Path $OutDir "gateway")).Path
    }
    if (-not $gwDir) { throw "找不到 $OutDir/gateway，先跑一次不带 -SkipPublish 的命令" }

    # ---------------------------------------------------------------------
    # 证书：自签名 pfx，口令只经环境变量传给网关（appsettings 里写 ${GW_PFX_PASSWORD}）
    # ---------------------------------------------------------------------
    Write-Host "[2/5] 准备自签名证书 ..." -ForegroundColor Yellow
    $env:GW_PFX_PASSWORD = "bench-only-" + [Guid]::NewGuid().ToString("N").Substring(0, 8)
    $certDir = Join-Path $gwDir "certs"
    New-Item -ItemType Directory -Force -Path $certDir | Out-Null
    $pfx = Join-Path $certDir "gw-local.pfx"

    $cert = New-SelfSignedCertificate `
        -DnsName "localhost", "gw.local", "127.0.0.1" `
        -CertStoreLocation "Cert:\CurrentUser\My" `
        -NotAfter (Get-Date).AddDays(7) `
        -KeyExportPolicy Exportable `
        -KeyUsage DigitalSignature, KeyEncipherment
    try {
        $secure = ConvertTo-SecureString -String $env:GW_PFX_PASSWORD -Force -AsPlainText
        Export-PfxCertificate -Cert $cert -FilePath $pfx -Password $secure | Out-Null
    } finally {
        # 用完即删：开发机的证书列表不该因为这个脚本多出条目。
        Remove-Item "Cert:\CurrentUser\My\$($cert.Thumbprint)" -Force -ErrorAction SilentlyContinue
    }
    Write-Host "      证书：$pfx（CN=localhost，7 天有效，已从证书存储移除）" -ForegroundColor DarkGray

    # ---------------------------------------------------------------------
    # 配置：一个进程同时监听 明文端口 与 TLS 端口，两组数据来自同一份代码路径
    # ---------------------------------------------------------------------
    # 注意 -Encoding UTF8：PS 5.1 的 Get-Content 默认按 ANSI(GBK) 解码，
    # 直接读带中文注释的 UTF-8 JSON 会解出乱码并让 ConvertFrom-Json 报"应为逗号"。
    $cfg = Get-Content "scripts/bench.appsettings.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    $cfg.Gateway | Add-Member -Force -NotePropertyName Tls -NotePropertyValue ([pscustomobject]@{
        Enabled   = $true
        Endpoints = @(
            [pscustomobject]@{
                Name        = "http"
                Address     = "127.0.0.1"
                Port        = [int]$HttpPort
                Certificate = [pscustomobject]@{}
                Sni         = [pscustomobject]@{}
            }
            [pscustomobject]@{
                Name        = "https"
                Address     = "127.0.0.1"
                Port        = [int]$HttpsPort
                # 相对 pfx 路径按 appsettings.json 所在目录解析；口令必须写单引号，否则 PS 会展开成空。
                Certificate = [pscustomobject]@{
                    PfxPath     = 'certs/gw-local.pfx'
                    PfxPassword = '${GW_PFX_PASSWORD}'
                }
                Sni         = [pscustomobject]@{}
            }
        )
    })
    # 写回时用不带 BOM 的 UTF-8：Set-Content -Encoding UTF8 会加 BOM，
    # 而 appsettings.json 是给 .NET 配置系统读的，保持与仓库内其他文件一致。
    $json = $cfg | ConvertTo-Json -Depth 12
    [System.IO.File]::WriteAllText(
        (Join-Path $gwDir "appsettings.json"), $json,
        (New-Object System.Text.UTF8Encoding($false)))

    # 压测统一用 Warn，避免每请求一行日志把磁盘和 CPU 都吃掉
    $coreCfg = Join-Path $gwDir "Config/Core.config"
    if (Test-Path $coreCfg) {
        $text = [System.IO.File]::ReadAllText($coreCfg, [System.Text.Encoding]::UTF8)
        $text = [regex]::Replace($text, '<LogLevel>.*?</LogLevel>', '<LogLevel>Warn</LogLevel>')
        [System.IO.File]::WriteAllText($coreCfg, $text, (New-Object System.Text.UTF8Encoding($false)))
    }

    Write-Host "[3/5] 启动后端 $BackendPort 与网关（http $HttpPort / https $HttpsPort）..." -ForegroundColor Yellow
    $backendDll = Join-Path $OutDir "backend/GatewayBenchBackend.dll"
    $backend = Start-Process dotnet -ArgumentList @($backendDll, "--port", $BackendPort) -PassThru -WindowStyle Hidden
    $started += $backend
    Wait-Health "http://127.0.0.1:$BackendPort/health"

    $gwDll = Join-Path $gwDir "DotNet.Yarp.Reverse.Proxy.Gateway.Service.dll"
    # 无参数直跑 = 启动网关（Service 宿主的兼容契约）；Tls.Enabled=true 时 --urls 本就会被忽略。
    $gateway = Start-Process dotnet -ArgumentList @($gwDll) -WorkingDirectory $gwDir -PassThru -WindowStyle Hidden
    $started += $gateway
    Wait-Health "http://127.0.0.1:$HttpPort/health"
    Wait-Tls "https://127.0.0.1:$HttpsPort/health"
    Write-Host "      两个端点均已就绪" -ForegroundColor DarkGray

    $backendUrl = "http://127.0.0.1:$BackendPort"
    $gwUrl = "http://127.0.0.1:$HttpPort"
    $gwTlsUrl = "https://127.0.0.1:$HttpsPort"

    # 场景表：同一份网关、同一份配置，只改客户端侧协议
    $scenarios = @(
        @{ Label = "json-direct";        Url = "$backendUrl/api/echo"; Mode = "json"; Workers = $Concurrency;     Extra = @() }
        @{ Label = "gw-http-h1";         Url = "$gwUrl/api/echo";      Mode = "json"; Workers = $Concurrency;     Extra = @() }
        @{ Label = "gw-https-h1";        Url = "$gwTlsUrl/api/echo";   Mode = "json"; Workers = $Concurrency;     Extra = @("--insecure") }
        @{ Label = "gw-https-h2";        Url = "$gwTlsUrl/api/echo";   Mode = "json"; Workers = $Concurrency;     Extra = @("--insecure", "--http2") }
        @{ Label = "gw-https-h2-single"; Url = "$gwTlsUrl/api/echo";   Mode = "json"; Workers = $Concurrency;     Extra = @("--insecure", "--http2", "--connections", "1") }
        @{ Label = "file-https-h1";      Url = "$gwTlsUrl/api/file?bytes=1048576"; Mode = "file"; Workers = $FileConcurrency; Extra = @("--insecure") }
    )

    Write-Host "[4/5] 开始压测（$Rounds 轮，每组 $Duration s，预热 $Warmup s）..." -ForegroundColor Yellow
    $benchDll = Join-Path $OutDir "bench/GatewayBench.dll"
    $all = @()

    foreach ($round in 1..$Rounds) {
        # 偶数轮反序：直连组会把后端压到极限，紧邻它跑的那一组会继承"后端刚被打爆"的状态。
        # 正序时这个倒霉位置永远是明文组，于是 TLS 看起来反而更快——纯顺序偏差。
        # 反序让每个场景各有一半机会处于冷位置，汇总取均值即可抵消。
        $order = if ($Rounds -gt 1 -and $round % 2 -eq 0) { @($scenarios[($scenarios.Count - 1)..0]) } else { $scenarios }
        Write-Host "  === 第 $round 轮（$(if ($round % 2 -eq 0) { '反序' } else { '正序' })）===" -ForegroundColor Magenta
        foreach ($s in $order) {
            $outFile = Join-Path $OutDir "out/$($s.Label)-r$round.json"
            $argv = @($benchDll, "--url", $s.Url, "--mode", $s.Mode, "--concurrency", $s.Workers,
                      "--duration", $Duration, "--warmup", $Warmup,
                      "--label", $s.Label, "--out", $outFile) + $s.Extra

            $cpu0 = $gateway.TotalProcessorTime
            $wall0 = Get-Date
            & dotnet @argv | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "压测失败：$($s.Label)（轮次 $round）" }
            $wall1 = Get-Date
            $gateway.Refresh()
            $cpu1 = $gateway.TotalProcessorTime

            $avgCpu = 0.0
            $elapsed = ($wall1 - $wall0).TotalSeconds
            if ($elapsed -gt 0) {
                $avgCpu = 100.0 * ($cpu1 - $cpu0).TotalSeconds / ($elapsed * $cores)
            }

            $r = Get-Content $outFile -Raw -Encoding UTF8 | ConvertFrom-Json
            $all += [pscustomobject]@{
                Round = $round; Label = $s.Label; Rps = $r.rps
                P50 = $r.latencyMs.p50; P99 = $r.latencyMs.p99; Max = $r.latencyMs.max
                Mbps = $r.mbPerSecond; Errors = $r.errors; Http = $r.httpVersion
                Connections = $r.connections; CpuPercent = [math]::Round($avgCpu, 1)
            }
        }
    }

    # ---------------------------------------------------------------------
    # 汇总：Rounds>1 时丢弃第 1 轮（JIT、TLS 会话票据缓存、连接池预热都在那里）
    # ---------------------------------------------------------------------
    Write-Host "[5/5] 生成汇总 ..." -ForegroundColor Yellow
    $use = if ($Rounds -gt 1) { $all | Where-Object { $_.Round -gt 1 } } else { $all }
    $summary = $use | Group-Object Label | ForEach-Object {
        $g = $_.Group
        [pscustomobject]@{
            Label       = $_.Name
            Http        = ($g | Select-Object -First 1).Http
            Connections = ($g | Select-Object -First 1).Connections
            Rps         = [math]::Round((($g | Measure-Object Rps -Average).Average), 0)
            P50         = [math]::Round((($g | Measure-Object P50 -Average).Average), 2)
            P99         = [math]::Round((($g | Measure-Object P99 -Average).Average), 2)
            Mbps        = [math]::Round((($g | Measure-Object Mbps -Average).Average), 1)
            Cpu         = [math]::Round((($g | Measure-Object CpuPercent -Average).Average), 1)
            Errors      = ($g | Measure-Object Errors -Sum).Sum
        }
    }
    # 按场景表顺序展示，而不是按字母序
    $ordered = foreach ($s in $scenarios) { $summary | Where-Object { $_.Label -eq $s.Label } }

    $stamp = Get-Date -Format "yyyyMMdd-HHmmss"
    $report = Join-Path $OutDir "out/tls-$stamp.md"
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("# TLS / HTTP2 压测 $stamp")
    $lines.Add("")
    $note = if ($Rounds -gt 1) { "汇总丢弃第 1 轮；偶数轮反序以抵消顺序偏差" } else { "单轮，仅供参考" }
    $lines.Add("机器：$cores 逻辑核 / dotnet $(dotnet --version) / 每组 $Duration s、预热 $Warmup s、$Rounds 轮（$note）")
    $lines.Add("")
    $lines.Add("| 场景 | HTTP | 连接 | 请求/秒 | P50 ms | P99 ms | 带宽 MB/s | 网关 CPU | 失败 |")
    $lines.Add("|---|---|---|---|---|---|---|---|---|")
    foreach ($r in $ordered) {
        $lines.Add("| $($r.Label) | $($r.Http) | $($r.Connections) | $($r.Rps) | $($r.P50) | $($r.P99) | $($r.Mbps) | $($r.Cpu)% | $($r.Errors) |")
    }
    $lines.Add("")

    $get = { param($n) $ordered | Where-Object { $_.Label -eq $n } | Select-Object -First 1 }
    $direct = & $get "json-direct"
    $plain  = & $get "gw-http-h1"
    $tlsH1  = & $get "gw-https-h1"
    $tlsH2  = & $get "gw-https-h2"

    if ($direct -and $plain -and $plain.Rps -gt 0) {
        $lines.Add("- **网关开销（明文）**：$($plain.Rps) / $($direct.Rps) = $([math]::Round(100.0 * $plain.Rps / $direct.Rps, 1))%，P99 增量 $([math]::Round($plain.P99 - $direct.P99, 2)) ms。")
    }
    if ($plain -and $tlsH1 -and $plain.Rps -gt 0) {
        $drop = [math]::Round(100.0 * (1 - $tlsH1.Rps / $plain.Rps), 1)
        $lines.Add("- **TLS 代价（h1.1）**：$($tlsH1.Rps) / $($plain.Rps) = 掉 $drop% 吞吐，P99 $($plain.P99) → $($tlsH1.P99) ms，网关 CPU $($plain.Cpu)% → $($tlsH1.Cpu)%。")
    }
    if ($tlsH1 -and $tlsH2 -and $tlsH1.Rps -gt 0) {
        $delta = [math]::Round(100.0 * ($tlsH2.Rps / $tlsH1.Rps - 1), 1)
        $lines.Add("- **HTTP/2（多连接）**：$($tlsH2.Rps) vs h1.1 $($tlsH1.Rps)，$([math]::Sign($delta))$([math]::Abs($delta))%。")
    }
    $lines.Add("")
    $lines.Add("判读：TLS 掉幅若在 10–20% 之间属正常（AES-NI 下对称加密不是瓶颈，成本多在握手与记录层分帧）；")
    $lines.Add("h2 单连接多路复用若显著低于 h1.1，说明瓶颈在单连接内的流调度或吞吐上限，而不是加密。")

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

# 成功路径显式 exit 0：PowerShell 会把最后一条原生命令的退出码带出进程，
# 而 Wait-Tls 里探测用的 curl 在端口尚未就绪时会失败、留下非零值，
# 调用方（CI 或别的脚本）会因此把"探活过"误判成"压测失败"。
exit 0
