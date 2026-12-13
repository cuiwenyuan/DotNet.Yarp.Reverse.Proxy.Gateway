# Windows 服务部署指南（NewLife.Agent）

把网关作为 **Windows 服务**运行，不依赖 IIS。适合：目标机不能装 IIS、需要进程级自愈、  
需要与 Linux/容器共用同一套宿主逻辑的场景。

> 配套文档：[IIS 安装部署指南](IIS-Deployment.zh-CN.md) · [Windows 服务技术评估](Windows-Service-NewLifeAgent-Assessment.zh-CN.md) ·  
> [系统架构](Architecture.zh-CN.md) · **English: [Windows Service Deployment](Windows-Service-Deployment.en.md)**
>
> 适用版本：`net6.0` / `net8.0` / `net10.0`（下文以 `net10.0` 为例）。
>
> **实施状态**：S1（宿主可用）已完成并通过冒烟；S2 **已结项**——**TLS 端点（证书存储优先 + pfx 兜底 + SNI）**
> 与 **可配置排空窗口** 已实施并通过端到端验证；服务账户与目录 ACL 改为**手工步骤**（见第 7 节，不随包提供脚本），
> 理由见该节说明；压测与真机全流程验收归入 S3。



---

## 1. 前置条件

- Windows Server 2012 及以上（与 IIS 方案相同）。
- **只需 ASP.NET Core Runtime**（.NET 10 / 8 / 6），**不需要 IIS、不需要 Hosting Bundle**。
- 安装服务需要**管理员权限**。

```powershell
dotnet --list-runtimes   # 应能看到 Microsoft.AspNetCore.App 10.x
```

---

## 2. 发布

```bash
dotnet publish src/DotNet.Yarp.Reverse.Proxy.Gateway.Service -c Release -f net10.0 -o "C:\gateway"
```

产物特征（与 IIS 产物刻意区分）：

| 文件                                                       | 说明                              |
| -------------------------------------------------------- | ------------------------------- |
| `DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe` / `.dll` | 服务宿主                            |
| `DotNet.Yarp.Reverse.Proxy.Gateway.Hosting.dll`          | 共享的应用层（管线、校验、负载策略）              |
| `DotNet.Yarp.Reverse.Proxy.Gateway.Core.dll`             | 治理内核                            |
| `NewLife.Agent.dll`                                      | 服务框架（**只有服务产物带这个**）             |
| `appsettings.json`                                       | 与 Web 项目**同一份源文件**（链接生成，不会各自漂移） |
| `Config\Agent.config`                                    | 服务元数据与健康阈值（第二套配置体系）             |
| `wwwroot\`                                               | 静态首页                            |

> 产物里**没有 `web.config`** —— 这个宿主不经 IIS，不需要它。

---

## 3. 安装与卸载

以**管理员**身份打开 PowerShell，进入发布目录：

```powershell
# 安装并启动（等价 sc create + sc start）
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -install

# 查看状态
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -status

# 停止 / 启动 / 重启
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -stop
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -start
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -restart

# 停止并卸载
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -uninstall
```

服务名：**`YarpGateway`**（在 `Config\Agent.config` 的 `ServiceName` 中修改；同一台机器多实例时  
必须改成不同名字，并各自使用独立目录与端口）。

---

## 4. 三种运行方式

| 方式   | 命令                          | 用途               |
| ---- | --------------------------- | ---------------- |
| 系统服务 | 安装后由 SCM 以 `-s` 拉起          | 生产               |
| 前台直跑 | `.\...Service.exe`（**无参数**） | 排查、容器、CI 冒烟      |
| 模拟运行 | `.\...Service.exe -run`     | 开发调试（**需交互式终端**） |

> **无参数直跑**是刻意保留的兼容契约：`dotnet <dll>` 就等于启动网关。  
> 若不加这层兼容，Agent 会把无参数解释成「进交互菜单」，在无控制台环境直接抛异常。

---

## 5. 监听端口与 HTTPS

两种模式，二选一：

| 模式 | 开关 | 监听来源 |
| --- | --- | --- |
| 交给框架（默认） | `Gateway:Tls:Enabled = false` | `--urls` → `ASPNETCORE_URLS` → 默认 `http://localhost:5000` |
| **本进程接管** | `Gateway:Tls:Enabled = true` | **只用 `Gateway:Tls:Endpoints`**；`--urls` / `ASPNETCORE_URLS` 被忽略（启动日志会写明） |

### 5.1 交给框架（默认，沿用 ASP.NET Core 规则）

优先级：

1. 命令行：`.\...Service.exe --urls "http://0.0.0.0:8080"`
2. 环境变量：`ASPNETCORE_URLS=http://0.0.0.0:8080`
3. 默认 `http://localhost:5000`

生产建议：

```powershell
# 以服务方式运行时，环境变量要在「系统」级别设置，否则 SCM 拉起的进程读不到
[Environment]::SetEnvironmentVariable("ASPNETCORE_URLS", "http://0.0.0.0:80", "Machine")
```

> `http://0.0.0.0:80` 与 IIS 的 80 端口**互斥**：两者只能有一个占用。  
> 详见[技术评估第 4.2 节](Windows-Service-NewLifeAgent-Assessment.zh-CN.md)。

### 5.2 自管 TLS：证书存储优先，pfx 兜底

`Gateway:Tls` 让网关自己监听 443 并出示证书，不需要 IIS、不需要前置 LB：

```json
"Gateway": {
  "Tls": {
    "Enabled": true,
    "Endpoints": [
      {
        "Name": "https",
        "Address": "0.0.0.0",
        "Port": 443,
        "Certificate": {
          "Subject": "CN=gw.example.com",
          "StoreName": "My",
          "StoreLocation": "LocalMachine"
        },
        "Sni": {
          "api.example.com": {
            "Subject": "CN=api.example.com",
            "StoreName": "My",
            "StoreLocation": "LocalMachine"
          }
        }
      },
      { "Name": "http", "Address": "0.0.0.0", "Port": 80 }
    ]
  }
}
```

| 字段 | 说明 |
| --- | --- |
| `Address` | IP 字面量、`*`、`0.0.0.0`（仅 IPv4）、`::`（IPv6 任意，双栈）。**不接受主机名**。 |
| `Port` | 1–65535。 |
| `Protocols` | 可选，`Http1` / `Http2` / `Http1AndHttp2`，留空沿用 Kestrel 默认。**明文端点要跑 gRPC 必须写 `Http2`**（h2c prior knowledge）；非法值在启动前报错。 |
| `Certificate` | 留空 = 该端点只跑 HTTP。 |
| `Subject` | 主题匹配，`CN=gw.example.com` 或裸主机名（按 CN / SAN 匹配）均可。 |
| `Thumbprint` | 指纹（SHA-1，可带空格）。证书轮换期最精确的锁定方式，与 `Subject` 同时配时优先。 |
| `StoreName` / `StoreLocation` | 默认 `My` / `LocalMachine`。 |
| `PfxPath` / `PfxPassword` | 文件兜底。相对路径按 `appsettings.json` 所在目录解析；口令支持 `${ENV_NAME}`。 |
| `Sni` | 同一端口按主机名换证书，等价 nginx 的多个 `server_name + ssl_certificate`；未命中的主机名回退到 `Certificate`。 |

**来源优先级**：配了 `Subject`/`Thumbprint` 就查证书存储；查不到且配了 `PfxPath` 才回退到文件，**并在日志里写明回退原因**（降级不静默）。两者都没有 → 启动直接失败。

**明文 HTTP/2（h2c）与 gRPC**：前置 LB 终止 TLS 后以 h2c 回源是很常见的拓扑，也是 IIS 做不到的。
明文端点没有 ALPN，Kestrel 默认的 `Http1AndHttp2` 实际只会跑 HTTP/1.1——必须显式写 `Protocols: "Http2"`：

```json
"Endpoints": [
  { "Name": "grpc-h2c", "Address": "127.0.0.1", "Port": 8080, "Protocols": "Http2" },
  { "Name": "http",     "Address": "127.0.0.1", "Port": 8081 }
]
```

同一个明文端口不能同时服务 h2c 与 HTTP/1.1（没有 ALPN 就无法按连接协商），所以把 gRPC 与
`/health`、`/metrics`、`/admin/status` 分到两个端口；`--test-config` 会对"明文但未显式开 Http2"
的端点给出提示。上游集群还必须配 `HttpRequest.Version=2` +
`HttpRequest.VersionPolicy=RequestVersionExact`，否则 YARP 会按 HTTP/1.1 转发，h2c 后端直接拒绝。
完整可运行示例见 `scripts/grpc.appsettings.json`，实测结论见
[性能基线第 8 节](Performance-Baseline.zh-CN.md#8-grpc手写协议-stub-下的-h2-多路复用与-trailer2026-12-01)。

**pfx 口令不要写明文**：

```powershell
[Environment]::SetEnvironmentVariable("GW_PFX_PASSWORD", "***", "Machine")
```

```json
{ "PfxPath": "certs/gw.pfx", "PfxPassword": "${GW_PFX_PASSWORD}" }
```

变量没设置时会**直接报错并指出变量名**，而不是拿空口令去试（两种情况报错一模一样，很难查）。

**证书轮换**：证书存储方案只需在 `certlm.msc` 里换掉同名证书，再 `-restart`（监听端点与证书在启动时读取，热重载不会重绑端口）。多张同名证书命中时，取「有私钥且到期最晚」的那张。

**启动期双重校验**：

1. `--test-config` 会真实加载证书（服务宿主档），证书缺失/口令错/私钥不可用都在部署前失败；
2. 进程启动时再校验一次，且**发生在开始监听之前**——不会出现「服务显示运行中、443 却握手失败」。

> IIS 宿主会忽略 `Gateway:Tls`（TLS 由 IIS 终止），`--test-config` 会给出明确警告而不是假装生效。  
> 之所以这样设计：同一份 `appsettings.json` 被两个宿主共用，若 IIS 侧也去加载证书，CI 上就没有证书可查。

### 5.3 私钥权限：最容易被静默踩中的坑

证书「有私钥」不等于「能用」。若以不会持久化私钥的方式导入（自写脚本、某些导出/导入流程），
`HasPrivateKey` 仍为 `true`，但握手会**直接中止**，客户端只看到连接被断开。

本版本把这种情况变成**启动失败**，错误信息自带排查方向：

```
certificate 'CN=gw.example.com' has a private key that cannot be opened: 密钥集不存在。
Re-import it with the key persisted (certlm.msc -> Import with private key, or certutil -importPFX),
and grant the service account read access to the key.
```

正确做法：

- 导入时勾选「**将此密钥标记为可导出**」或用 `certutil -importPFX`（默认持久化私钥）；
- 服务账户若换成了 `NetworkService` 等低权限账户，必须额外授权：`certlm.msc` → 证书 → 所有任务 → **管理私钥** → 添加该账户「读取」。

### 5.4 停机与排空窗口

```json
"Gateway": { "Shutdown": { "DrainSeconds": 30 } }
```

| 值 | 行为 |
| --- | --- |
| 默认 `30` | 停止时停止接受新连接，并在 30 秒内等待在途请求自然结束 |
| `0` | 立即停止（会硬断正在传输的响应，仅适合无长连接的纯 API） |
| `>600` | 预检直接报错，按 600 处理（配置笔误不应让服务停不下来） |

- 该值同时作用于 `HostOptions.ShutdownTimeout` 与 `ServiceBase.StopWork`，两处不会不一致；
- **热重载对排空窗口也生效**：`GatewayOptions` 是原地更新的单例，停止时才读取——所以可以「先调小、再停机」；
- SCM 等待服务退出的默认超时是 30 秒（`HKLM\SYSTEM\CurrentControlSet\Control\ServicesPipeTimeout`）。排空窗口要留余量，**建议 ≤ 20 秒**，否则 `sc stop` 会先报超时；
- 长连接（SSE / WebSocket / 大文件下载）是最需要这个窗口的场景：窗口内它们能自然收尾，窗口外才被强制断开。

---

## 6. 配置

两套配置，职责不同，**不要混用**：

| 文件                    | 管什么                                    | 生效方式                       |
| --------------------- | -------------------------------------- | -------------------------- |
| `appsettings.json`    | 路由 / 集群 / 全部治理参数（限流、IP、CORS、熔断、认证、日志…） | **保存即热重载**（≤1s，校验闸门拦截非法配置） |
| `Config\Agent.config` | 服务名、显示名、健康阈值、看门狗、面板开关                  | 改后**重启服务**                 |

热重载行为与 IIS 方案完全一致（同一个 `GatewayHotReload`）：

```powershell
# 验证热重载已生效
Invoke-RestMethod http://localhost/admin/status | Select-Object -ExpandProperty hotReload
# 手动兜底（仅 localhost）
Invoke-RestMethod -Method Post http://localhost:5000/admin/reload
```

### 6.1 关于 Agent 自带的管理面板

默认**已关闭**（`Config\Agent.config` 的 `EnableWebPanel=false`）。

Agent 10.19 虽已把面板安全模型改为「首次在本机设置管理员口令 + PBKDF2 加盐哈希 + 默认全量鉴权与登录限速」，
远程明文访问也要显式 `AllowInsecureRemote=true`，但它仍会额外监听 5580。对公网反向代理来说，少一个管理面
就少一条攻击路径。网关自身已有两个只读端点，日常够用：

- `GET /metrics` —— Prometheus 文本，接监控
- `GET /admin/status` —— 运行状态 JSON（版本、启动时间、内存、热重载、治理快照）

确实需要进程级管理面板时，改 `EnableWebPanel=true` + 在本机设强口令（或预置 `WebPassword` 哈希）+
保持 `WebBind=127.0.0.1`；不要用旧的 `WebAuthLevel`（10.19 已删除该项）。

### 6.2 进程级自愈（IIS 没有的能力）

`Config\Agent.config`：

```xml
<MaxMemory>0</MaxMemory>      
<MaxThread>1000</MaxThread>   
<MaxHandle>10000</MaxHandle>  
<AutoRestart>0</AutoRestart>  
<RestartTimeRange>02:00-05:00</RestartTimeRange>  
<WatchDog></WatchDog>         
```

建议先给宽松阈值，观察一周再收紧；`AutoRestart` 配合低峰时段使用。

---

## 7. 服务账户（手工执行，不提供脚本）

Agent 默认以 **`LocalSystem`** 安装。对公网网关权限过高，**生产必须改**：

```powershell
# 1) 安装（管理员 PowerShell，或右键"以管理员身份运行"exe）
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -install

# 2) 改成内置低权限账户
sc.exe config YarpGateway obj= "NT AUTHORITY\NetworkService" password= ""
```

改账户后**必须重新授权，四处缺一不可**。少任何一处都会表现为"能启动但功能不全"，且不一定有明确错误：

| 位置 | 权限 | 缺失后的现象 |
| --- | --- | --- |
| 发布目录 | 读取 + 执行 | 服务直接起不来（事件日志 7000/7009） |
| `Config\` | 写入 | 启动失败——Agent 首次启动要生成 `Agent/Core/Socket.config`，目录只读即中止 |
| `Log\` | 写入 | 能启动，但文件日志静默丢失（`XTrace` 写不进去也不报错） |
| 证书私钥 | 读取 | 能启动，TLS 握手失败（只有 `certlm` 能给，`icacls` 覆盖不到） |

```powershell
$dir  = 'C:\Gateway'
$acct = 'NT AUTHORITY\NetworkService'

icacls $dir            /grant "${acct}:(OI)(CI)RX"   # 读 + 执行
icacls "$dir\Config"   /grant "${acct}:(OI)(CI)M"    # 改：需生成 Agent/Core/Socket.config
icacls "$dir\Log"      /grant "${acct}:(OI)(CI)M"    # 改：写日志
```

证书私钥：`certlm.msc` → 证书 → 目标证书 → 所有任务 → 管理私钥 → 添加该账户「读取」。
用 pfx 文件而非证书存储时跳过这一步，但要让 pfx 本身对该账户可读（同样属于发布目录 ACL）。

> **为什么没有安装脚本**：`NewLife.Agent` 的 `-install` 要求**提升权限的交互式上下文**，官方流程
> 就是"右键 → 以管理员身份运行"。在外面包一层 PowerShell 只会多一个失败点：用户可能在未提升的
> shell 里双击脚本，而 UAC 在非交互场景下无法弹窗（静默失败）。何况脚本也替代不了目标机验收。
> 因此这里保留手工步骤，但把"改账户后必须授权的四个位置"写全——这是**唯一会静默失败**的地方。

---

## 8. 验证部署

```powershell
# 状态
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -status

# 端点
Invoke-WebRequest http://localhost/ -SkipHttpErrorCheck            # 静态首页
Invoke-WebRequest http://localhost/health -SkipHttpErrorCheck      # ok
Invoke-WebRequest http://localhost/metrics -SkipHttpErrorCheck     # Prometheus 文本
Invoke-WebRequest http://localhost/admin/status -SkipHttpErrorCheck # 状态 JSON（仅本机）

# 代理（后端可达时 200；后端未起时 502/503）
Invoke-WebRequest http://localhost/api/health -SkipHttpErrorCheck
```

### 8.1 部署前预检（等价 nginx -t）

```powershell
# 服务宿主会真实加载 TLS 证书；证书缺失/私钥不可用/端口越界都在这步失败
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe --test-config
# 输出 Configuration OK（退出码 0）；有告警会以 WARNING: 前缀列出（如证书已过期）
```

CI 与上线前都应跑这一步：它能拦住「配置写对了但证书没装」「私钥导入没带密钥」这类只在握手时炸的错误。

### 8.2 TLS 自检

```powershell
# 证书链与协议
openssl s_client -connect localhost:443 -servername gw.example.com

# SNI 是否命中正确证书（多域名时逐条验）
openssl s_client -connect localhost:443 -servername api.example.com | openssl x509 -noout -subject
```

浏览器侧再确认一遍：`https://gw.example.com/health` 不应出现证书告警。  
`--test-config` 会提示证书到期日；到期前更换证书后 `-restart` 即可，不需要改配置。

---

## 9. 日志与排错

| 位置                        | 内容                                      |
| ------------------------- | --------------------------------------- |
| `Log\*.log`（发布目录）         | XTrace 运行日志（含「网关已启动 / 正在停止网关」等服务生命周期记录） |
| 启动诊断（控制台 / 日志）            | 「监听端点已配置：https://…（证书主题、指纹、有效期）」与「排空窗口 N 秒」——TLS 出问题先看这几行 |
| 事件查看器 → Windows 日志 → 应用程序 | 服务安装/启动失败（来源含 `YarpGateway`）            |
| 事件查看器（可选开启）            | 网关运行期的 Warning/Error（来源 `DotNet.Yarp.Gateway`）——见下方事件日志小节 |
| `GET /admin`              | 人可读的只读状态页（吞吐、内存、热重载、限流/熔断/缓存/重试、状态码分布），浏览器自动刷新 |
| `GET /admin/status`       | `hotReload.lastError` 看配置被闸门拒绝的原因       |

**把错误也写进事件查看器**（可选）：在 `appsettings.json` 设
`Logging:EventLog:Enabled=true`，网关会把 Warning 及以上日志写进事件查看器的
Application 日志（来源 `DotNet.Yarp.Gateway`，可用 `Logging:EventLog:Source` 改）。默认关闭、
只收 Warning+，用系统 `advapi32` 实现，**不新增任何 NuGet**。这样运维排错时不必先翻 `Log\` 文件，
直接在事件查看器里按来源过滤即可；与文件日志并行、互不替代。非 Windows 平台自动跳过。

**启用 WAF（可选）**：`Gateway:Waf:Enabled=true` 开启威胁检测（默认关）。上线前先用
`Gateway:Waf:Mode=1`（观察模式）跑一段真实流量，在 `/metrics` 看 `gateway_waf_detected_by_category_total`
确认无误报，再切 `Mode=2`（拦截）。`Mode=3`（自动）可在同 IP 连续攻击后自动封禁一段时间。
请求体扫描 `Waf:ScanBody` 默认关闭——它会缓冲请求体并破坏 SSE/WebSocket/gRPC 流式；确需开启只针对小体积表单接口。
被拦截请求返回 403，`/admin/status` 的 `governance.waf` 显示当前模式、封禁 IP 数与全局收紧状态。

**排错顺序**：先看 `Log\` 里有没有「网关已启动」→ 再看 `Content root path` 是否指向发布目录  
→ 需要实时概览就打开 `GET /admin` → 最后看 `/admin/status` 的 `hotReload`、`governance.waf` 与降级字段。

> 服务模式下当前工作目录是 `C:\Windows\System32`。宿主已显式把 ContentRoot 指向程序目录，  
> 因此 `appsettings.json` 一定能被读到；若你自行改了启动方式，务必确认日志里的  
> `Content root path` 不是 `System32`——否则会出现「服务在跑、所有路由 404」的诡异现象。

---

## 10. 与 IIS 部署的关系

两种部署方式**共用同一份代码、同一份 appsettings.json**，只是两个宿主项目：

| 产物                                | 宿主                | 依赖                          |
| --------------------------------- | ----------------- | --------------------------- |
| `gateway-<tfm>-v<版本>.zip`         | `Gateway.Web`     | IIS + ANCM + Hosting Bundle |
| `gateway-service-<tfm>-v<版本>.zip` | `Gateway.Service` | 只需 .NET 运行时                 |

同一台机器上**二选一**（80 端口互斥）；不同机器可以各用各的。  
功能上完全对等：路由、治理、热重载、`/metrics`、`/admin/status` 全部一致——  
中间件顺序由 `Gateway.Hosting` 统一编排，两个宿主不允许各自增删。

---

## 11. 升级与回滚

```powershell
# 1) 停服务（必须先停：exe/dll 被进程占用时无法覆盖）
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -stop

# 2) 覆盖发布文件（保留 Config\Agent.config 与 appsettings.json 的生产值）
Copy-Item -Path "<new-publish>\*" -Destination "C:\gateway" -Recurse -Force

# 3) 启动并验证
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe -start
Invoke-WebRequest http://localhost/health -SkipHttpErrorCheck
```

回滚：保留上一版目录快照，覆盖回去再启动。配置变更可用 `--diff-config` 先比对：

```powershell
.\DotNet.Yarp.Reverse.Proxy.Gateway.Service.exe --diff-config C:\candidate-appsettings.json
# 退出码 0=等价、1=有差异、2=参数/解析错误
```

---

## 12. 已知限制

| 项           | 现状                                 | 计划                       |
| ----------- | ---------------------------------- | ------------------------ |
| TLS 证书      | 已标准化：`Gateway:Tls`（证书存储优先、pfx 兜底、SNI 多域名） | 已完成（端到端验证）              |
| 停机排空        | 已可配置：`Gateway:Shutdown:DrainSeconds`（0–600） | 已完成                      |
| 服务账户        | 默认 `LocalSystem`，需手工 `sc config` 改 | S2 提供安装脚本 + ACL          |
| 压测          | 未做                                 | S3（IIS vs Service 同配置对比） |
| 真实 SCM 生命周期 | 已在开发机验证命令与启动路径，未做断电/重启恢复演练         | S3                       |

---

> 相关：[Windows 服务技术评估](Windows-Service-NewLifeAgent-Assessment.zh-CN.md)（为什么这样设计、与 IIS 的逐项对比） ·  
> [计划与待办](Roadmap.zh-CN.md)（S2/S3 任务清单）
