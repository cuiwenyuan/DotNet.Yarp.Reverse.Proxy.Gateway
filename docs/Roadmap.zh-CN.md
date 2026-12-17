# 计划与待办（Roadmap）

> 本文是**待触发清单**，不是排期承诺。每条都有明确的触发条件——没触发就不做，避免为了"看起来在推进"而提前引入复杂度。
>
> 状态标记：`已批准`（决策已定，等触发） · `待评估`（有想法，未定） · `不做`（已否决，保留理由）

---

## 1. 已实施 S1：Windows 服务宿主（NewLife.Agent）

### 1.1 决策记录

| 项 | 内容 |
| --- | --- |
| 决策日期 | 2026-11-23 |
| 决策 | **允许引入第 3 个 NuGet 包 `NewLife.Agent`**，用于 Windows 服务部署 |
| 形态 | **独立宿主项目**，不改造现有 `Gateway.Web`；`Gateway.Core` 的依赖约束不变 |
| 实施时机 | **2026-11-24 已启动并完成 S1**（宿主可用、双宿主冒烟通过）；S2/S3 见 1.4 |
| 依据 | [Windows 服务部署技术评估](Windows-Service-NewLifeAgent-Assessment.zh-CN.md)（含 PoC 实测） |
| 部署文档 | [Windows 服务部署指南](Windows-Service-Deployment.zh-CN.md) |

### 1.2 目标形态

关键取舍：**Windows 服务宿主单独一个项目，而不是给 `Gateway.Web` 加分支**。理由是让两个宿主互不污染——IIS 部署产物里不应出现 `NewLife.Agent.dll`，服务部署产物里也不应带 `web.config`。

```
src/
├── DotNet.Yarp.Reverse.Proxy.Gateway.Core        # 治理中间件（仅 2 包：NewLife.Core）
│                                                  不依赖 YARP，保持可移植
├── DotNet.Yarp.Reverse.Proxy.Gateway.Hosting     # [已实现] 管线组装 + ConfigValidator + WeightedLoadBalancingPolicy
│                                                  依赖 Core + Yarp.ReverseProxy（包总数不变）
├── DotNet.Yarp.Reverse.Proxy.Gateway.Web         # IIS/ANCM 宿主（引 Hosting，已改为薄壳）
└── DotNet.Yarp.Reverse.Proxy.Gateway.Service     # [已实现] Windows 服务宿主
                                                   引 Hosting + NewLife.Agent（唯一的第 3 个包）
```

**为什么多一层 `Hosting`**：现在管线顺序写在 `Web/Program.cs` 里，`ConfigValidator` 和 `WeightedLoadBalancingPolicy` 也在 `Web` 下——这三样本质是"应用层"而非"宿主层"。两个宿主都要用，抽出来才能"一套管线、两种托管"，否则迟早漂移成两份不一样的中间件顺序。

代价：`Gateway.Hosting` 会依赖 YARP，`Core` 仍然不依赖——**包总数仍是 2 个**（`Yarp.ReverseProxy` + `NewLife.Core`），只是在项目间重新分布；第 3 个包只出现在 `Service` 项目里。铁律的实质（不引第三方治理库）没有被削弱。

### 1.3 触发条件（满足任意一条再做）

> **已触发（2026-11-24）**：决定提前落地宿主形态——先把"S1 可用"做出来，真实部署需求出现时直接启用，
> 不必再等一次评估。下列条件留给后续判断 S2/S3 的优先级。

1. 出现**不能安装 IIS** 的部署环境（最小化系统、受管控服务器、容器/云主机）。
2. 需要**进程级自愈**：内存/线程/句柄阈值重启、定时重启窗口、看门狗——IIS 应用池只能粗暴地"连续崩溃就停"。
3. 需要把网关**移植到 Linux systemd** 或做成容器入口（同一套 `ServiceBase` 代码可跨平台）。
4. IIS 站点与网关**抢 80 端口**的运维摩擦不可接受，决定让网关独占入口。
5. 需要 `WebSocket`/`gRPC` 但环境不允许装 IIS WebSocket 功能。

> 反过来说：如果部署环境本来就有 IIS、且只需要一个反代站点，**继续用 IIS 更省事**（TLS/证书/日志/图形化运维都是白送的）。不要为了"架构更干净"去做。

### 1.4 分阶段任务

| 阶段 | 任务 | 验收标准 |
| --- | --- | --- |
| **S1 宿主可用** ✅ | ~~①新建 `Gateway.Hosting`…②`Gateway.Web` 改为调用 `Hosting`…③新建 `Gateway.Service`…~~ **全部完成（2026-11-24）**：`Hosting` 承载管线/校验/负载策略/CLI；`Web/Program.cs` 已缩为 3 行薄壳；`Service` 含 `ServiceBase` 宿主、入口三分流、`ContentRootPath=AppContext.BaseDirectory`、面板关闭 | **已验证**：三框架 0 错误；单测 22/22；两宿主 `--test-config` 均 OK；Web 前台直跑 `/`、`/health`、`/admin/status`、`/metrics` 正常；Service 无参数直跑同样正常；`-run` 路径下 `StartWork` 接通 Kestrel（18091 监听成功）；代理链路 `/api/probe` 经 rewrite、LB、健康检查切换后返回 200 |
| **S2 生产就绪** ✅ 结项 | ①Kestrel 端点与 TLS（证书存储 `Subject`/`Thumbprint` 优先，pfx 兜底，SNI 多域名）✅ 完成 ②排空窗口可配置 `Gateway:Shutdown:DrainSeconds`（0–600，对齐 `HostOptions.ShutdownTimeout`）✅ 完成 ③~~服务账户改低权限 + 目录 ACL 脚本~~ **2026-12-01 主动关闭**，改由部署文档手工步骤覆盖 ④~~安装/卸载脚本~~ **2026-12-01 主动关闭**：`-install`/`-uninstall` 已由 NewLife.Agent 提供，官方要求右键管理员执行；产物 `gateway-service-<tfm>-v<版本>.zip` 已在 CI ⑤文档 `docs/Windows-Service-Deployment.{zh-CN,en}.md` + README 同步 ✅ 完成 | ①② 已验证（见下方进度）；③④ 决策理由见下方进度；"安装→代理→热重载→停止→卸载"全流程验收移交 S3 在目标机执行 |
| **S3 验证** | ①真实 SCM 生命周期（含断电/重启后自恢复）②同配置下 IIS vs Service 压测（小包高频 + 大文件，RPS/p50/p99/CPU/工作集）③长连接排空实测 | 压测结论写入评估报告；评估状态从"已评估"升级为"已验证" |

**进度**：S1 已完成（实际约 1 人日，含 `Hosting` 抽取与双宿主冒烟）。S2 已完成 ②⑤ 与 ①：

- **TLS（2026-11-25）**：新增 `Gateway:Tls`（`Enabled` + `Endpoints[]`，支持 `Address`/`Port`/`Certificate`/`Sni`），
  证书来源为**证书存储优先（`Subject` 或 `Thumbprint` + `StoreName`/`StoreLocation`）、pfx 兜底**，pfx 口令支持 `${ENV}`。
  证书在 **Build 阶段**解析（早于监听），并把"私钥引用存在但打不开"也变成启动失败；`--test-config` 在服务宿主档真实加载证书。
  IIS 宿主忽略该节点并给出警告（TLS 由 IIS 终止）。实测：存储证书 `CN=gw-e2e.local` 握手成功、SNI `alt.gw.local` 换证正确、无 SNI 回退默认证书。
- **排空窗口（2026-11-25）**：`Gateway:Shutdown:DrainSeconds` 同时驱动 `HostOptions.ShutdownTimeout` 与 `StopWork`，
  停止时读取（热重载即生效），预检拒绝 >600 的配置。实测启动日志输出"排空窗口 45 秒"。
- 同时修掉一个只有真实环境才会暴露的坑：控制台输出被重定向时中文变乱码（Windows 默认代码页 936），
  现改为重定向时自动切 UTF-8。

**S2 收尾决策（2026-12-01）：③④ 主动关闭，S2 就此结项。**
理由：`NewLife.Agent` 的 `-install` 要求**提升权限的交互式上下文**，官方流程就是"右键 → 以管理员身份运行 exe"。
在外面包一层 PowerShell 只会多一个失败点——用户可能在未提升的 shell 里双击脚本，而 UAC 在非交互场景无法弹窗（静默失败），
脚本也替代不了目标机验收。安装/卸载命令本身已由 Agent 提供（`-install`/`-uninstall`/`-status`/`-restart`），
CI 也已产出 `gateway-service-<tfm>-v<版本>.zip`，所以 ④ 的实际缺口只是"脚本章节"。

ACL 知识没有随之丢弃：部署文档第 7 节已把**改账户后必须授权的四个位置**连现象一起写全——
发布目录 `RX`、`Config\` **写**、`Log\` **写**、证书私钥**读**。
其中"`Config\` 需要写权限"是此前文档缺失的一条真实坑：Agent 首次启动要生成
`Config/{Agent,Core,Socket}.config`，目录只读会**直接启动失败**（而不是降级运行）。

S3 视压测环境而定。

### 1.5 实施时必读的四个坑

来自 PoC 实测，详见[评估报告第 7 节](Windows-Service-NewLifeAgent-Assessment.zh-CN.md)：

1. 服务模式 `CurrentDirectory` 是 `C:\Windows\System32` → 必须显式 `ContentRootPath=AppContext.BaseDirectory`，否则全 404。
2. 无参数启动进入 Agent 交互菜单（无 TTY 直接抛异常）→ 入口必须三分流，保住"`dotnet xxx.dll` 即启动"的契约。
3. Agent Web 面板默认开启 + `admin/admin` + 占 5580 → 生产必须 `EnableWebPanel=false`。
4. `StartWork/StopWork` 覆写必须 `public`（写 `protected` 报 CS0507）。

### 1.6 明确不做（本次范围外）

- 不改 `Core` 的中间件逻辑、不改 YARP 配置模型、不改现有 CLI 参数语义。
- 不做服务模式下的配置界面/图形化安装器。
- 不替换 IIS 部署方式——两者并存，由部署方二选一。

---

## 2. 性能基线（P0 / P1 / P2 两批均已完成 2026-12-01）

详见 [性能基线与 P0 优化](Performance-Baseline.zh-CN.md)。

| 阶段 | 内容 | 结果 |
| --- | --- | --- |
| **P0 默认值纠偏** | ①`ProxyLogging.LogRequestBody/LogResponseBody` 默认改为 `false` ②新增 `Gateway:Compression`（`MinimumBodyBytes` 等），用自研 `ThresholdResponseCompressionMiddleware` 替换框架压缩 | 体日志关闭 **+10% RPS**；压缩阈值省 3% 无用线缆字节 |
| **P1 压测基线** | 新增 `tools/GatewayBenchBackend` + `tools/GatewayBench`（零 NuGet）+ `scripts/benchmark.ps1`，三场景（小 JSON / 1MB 文件 / SSE）× 直连与经网关对比 | 基线表已落档；网关固定成本 ≈ **1 ms P99** |
| **P1 副产品（严重）** | 压测发现 `RetryMiddleware` 对**所有 GET 整段缓冲响应体**，导致 SSE 首包 = 整条流时长（1,526 ms） | 改为"仅可重试状态码 + ≤64KB 前缀"缓冲：小 JSON **+24%**、1MB 文件 **+130%**、SSE 首包 **1.49 ms** |
| **P2 第一批（ProxyLogging）2026-12-01** | 实测关闭 `ProxyLogging` 的差值：**+20% RPS / P99 −0.3 ms**；根因不是"日志该不该开"，而是 NewLife `XTrace` **不读 `Logging:LogLevel`**（配了 Warning 仍全量输出，且写 `TextFileLog` 到磁盘） | 零成本短路 + 零分配计时 + 去二次前缀：修复后"开日志 + Warn"追平"关日志"（≈39k req/s） |
| **日志管道统一（B 方案）2026-12-01** | 两条全局日志体系并存：配置两套、格式两套、provider 互不相干 | `XTrace.Log` 换成 `XTraceLoggerAdapter`，网关日志进 `ILoggerFactory`；级别仍以 `Config/Core.config` 为准（方案 2），宿主只把同级别登记成 `Gateway` category 门槛；新增文件 sink 防止服务模式丢日志 |
| **P2 第二批（热路径机制修正）2026-12-01** | ①限流分桶键 `string`→`IPAddress`（去掉每请求 `RemoteIpAddress.ToString()`）②计时 `DateTime.UtcNow`→`Environment.TickCount64`（顺带修掉 NTP 回拨导致误限流的隐患）③状态码计数 `ConcurrentDictionary`→`long[600]`+`Interlocked` ④`X-Rate-Limit-Limit` 预格式化 | 交替 A/B 实测 **+1.6%，在噪声内**，P99 均为 2.49 ms。定位为"机制修正"，不宣称提速 |
| **P2 明确不做** | 安全头 5 次 `SetIfAbsent`、`NginxAccessLog` 时区计算、继续拆治理中间件 | 单中间件成本已低于测量精度（±3%）；再往下需 BenchmarkDotNet，与"禁第三方包"冲突。理由见[性能基线 4.8](Performance-Baseline.zh-CN.md#48-不再继续挖的候选) |
| **长稳 soak（已完成 2026-12-01）** | 新增 `scripts/soak.ps1` + `soak.appsettings.json`；两阶段负载用伪造 XFF 打满分桶表、用查询池逼出缓存淘汰；新增 `/metrics` 的 `gateway_ratelimit_buckets` 与 `gateway_ratelimit_buckets_evicted_total` | 40 分钟 + **4 小时实测**：4 小时 1.95 亿请求零失败、WS 110–127 MB 无趋势、句柄 2929–3114 震荡、分桶严格有界且第 2 段回收 10001 个旧桶、吞吐无衰减。**未发现泄漏**；见[性能基线第 5.3 节](Performance-Baseline.zh-CN.md#53-4-小时复测2026-12-01-夜)。2026-12-17 补做 8 小时（1h+7h，4.36 亿请求零失败、无泄漏），见[性能基线第 16 节](Performance-Baseline.zh-CN.md#16-8-小时长稳复测1-小时--7-小时2026-12-17) |
| **TLS / HTTP2（已完成 2026-12-01）** | 新增 `scripts/tls-benchmark.ps1`（自签证书 + 同一进程双端点）；`GatewayBench` 加 `--http2` / `--insecure` / `--connections`，并记录实际协商版本 | 实测：TLS 掉 12.3% 吞吐、CPU 几乎不动；HTTP/2 补回至明文 98.5%；**单连接承载 32 路并发**与 32 连接持平（差 0.8%）；1MB 文件 1,306 MB/s |
| **WebSocket（已完成 2026-12-01）** | 后端 `/ws` 回声端点、客户端 `--mode ws`、`scripts/ws-benchmark.ps1`；测往返延迟、升级握手速率、每连接内存 | 往返 P99 2.19 ms（HTTP 2.12 ms）、每消息 +0.59 ms；握手 1,725 conn/s；每连接约 46 KB + 2 句柄（1 万连接 ≈ 450 MB）。**网关不是瓶颈，单客户端进程先饱和（63k msg/s）** |
| **gRPC（已完成 2026-12-01）** | 手写 gRPC stub（真 protobuf 帧 + HTTP/2 trailer，零新增 NuGet）；`GatewayBench` 加 `--mode grpc`，`GatewayBenchBackend` 加四条 gRPC 方法；`scripts/grpc-benchmark.ps1`；`Gateway:Tls.Endpoints[].Protocols` 支持 h2c | 一元：直连 102,813 vs 网关 35,835 rpc/s（34.9%）、P50 +0.557 ms；单连接 32 路 = 多连接 97.6%；服务端流 328k msg/s、双向流 166k msg/s；1MB 243.1 MB/s；`grpc-status` 与 trailers-only 错误全数透传。见[性能基线第 8 节](Performance-Baseline.zh-CN.md#8-grpc手写协议-stub-下的-h2-多路复用与-trailer2026-12-01) |
| **路径标签基数（已完成 2026-12-02）** | 新增 `Metrics.MaxPathLabels`（默认 1000）与 `gateway_metrics_path_labels{,_overflow_total}`；`scripts/pathlabels-benchmark.ps1` + `pathlabels.appsettings.json` | 修复前 100 万标签 → `/metrics` 42.84 MB / 抓取 150 秒；修复后稳定 1002 个标签、0.07 MB / 300 ms，见[性能基线第 5.5 节](Performance-Baseline.zh-CN.md#55-路径标签基数一个真实的无界增长点2026-12-02) |
| **NewLife 依赖升级（已完成 2026-12-02）** | `NewLife.Core` 12.0.2026.1024 → 12.1.2026.1201，`NewLife.Agent` 10.18.2026.1024 → 10.19.2026.1201；适配 Agent 10.19「StartWork 后台执行 + 面板全量鉴权」 | 三目标框架构建与 45 项门禁通过；服务宿主补 Start/Stop 互斥，避免后台启动与停止竞态；面板仍默认关闭 |
| **只读状态页 + Windows 事件日志（已完成 2026-12-13）** | 竞品对标后选的两项「零依赖强化护城河」：①`/admin` 只读状态页（内联 HTML/CSS/JS，轮询 `/admin/status`，复用脱敏，GET-only 无数据无写操作，`Admin:DashboardEnabled` 可关）②`Logging:EventLog` 用 `advapi32` P/Invoke 把 Warning+ 写入事件查看器，默认关、非 Windows 自动跳过 | 45→47 项门禁通过；`/admin` 冒烟返回 HTML+CSP、JS `node --check` 通过；两包铁律不变 |
| **性能空白（仍已知未覆盖）** | 真实 SCM 服务形态压测 | 见下节"待评估"；不在 P0–P2 范围内，属"从没测过"而非"没做完" |

## 3. 待评估（有想法，未定）

| 项 | 价值 | 前置条件 |
| --- | --- | --- |
| ~~Windows 事件日志输出~~ ✅ 已完成 | 用 `advapi32` P/Invoke 实现，零新增 NuGet，不破坏两包铁律；Warning+ 默认关 | 见第 2 节；文档见部署指南第 9 节 |
| ~~轻量 WAF（规则集）~~ ✅ 已完成 | 从 NewLife.Cube 6.17 移植内置特征库（28 组合正则/29 扫描器 UA/34 蜜罐/协议异常），纯 BCL 零新增包 | 见第 2 节与 README 8.5；先用 Mode=1 观察验证误报率 |
| ~~只读 Dashboard 状态页~~ ✅ 已完成 | 定位为「网关运行状态」页（吞吐/内存/热重载/治理），与 Agent 的「进程管理」面板职责分开；浏览器轮询 `/admin/status`，复用其脱敏 | 见第 2 节 |
| ~~gRPC 专项验证~~ ✅ 已完成 | 手写 stub 绕开 `Grpc.AspNetCore`，不增 NuGet；结论见"性能基线"第 8 节 | — |
| ~~自管 TLS / HTTP/2 下的吞吐~~ ✅ 已完成 | TLS 掉 12.3%、h2 补回 98.5%、1MB 1,306 MB/s；结论见"性能基线"第 6 节 | — |
| 真实 SCM 服务形态压测 | 压测全是 console 直跑；服务模式下 LocalSystem→低权限账户、无控制台、`ContentRoot=AppContext.BaseDirectory`，线程池与 GC 行为可能不同 | 需真机 + 按部署文档第 7 节手工改低权限账户（不再依赖脚本） |
| ~~延长 soak 到 4–8 小时~~ ✅ 4 小时 + 8 小时均完成 | 4 小时 1.95 亿、8 小时 4.36 亿请求零失败、无泄漏；8 小时与 4 小时同量级，未出现新异常 | `scripts/soak.ps1 -DurationMinutes 480 -FirstPhaseMinutes 60`（1h+7h）；`LogLevel` 保持 `Warn` 避免磁盘写爆 |

## 4. 已完成（归档，便于回溯）

| 项 | 完成时间 | 说明 |
| --- | --- | --- |
| 入口治理中间件全集 | 2026-08 | 限流/跨域/认证/缓存/熔断/重试/IP/JWT 等 |
| 配置热重载 + 校验闸门 | 2026-11-20 | NewLife.Core watcher + 指纹去重 + 非法配置回滚 |
| 治理指标进 `/metrics` | 2026-11-23 | Prometheus 文本 + `governance` 节点 |
| 测试门禁（22 项） | 2026-11-23 | 零 NuGet 控制台测试器，进 CI |
| nginx 转换器增强（第一梯队） | 2026-11-23 | include/map/rewrite/多 server + `--diff-config` |
| 架构图（PNG + Mermaid 折叠） | 2026-11-23 | 不依赖 Mermaid 渲染器的静态图 |
| Windows 服务部署技术评估 | 2026-11-23 | 见本文第 1 节 |
| 性能基线 + P0 优化 | 2026-12-01 | 见本文第 2 节与[性能基线](Performance-Baseline.zh-CN.md)；同时修掉重试中间件全局缓冲导致 SSE 不流式的缺陷 |
| 只读状态页 + Windows 事件日志 | 2026-12-13 | `/admin` 自包含 HTML 状态页；P/Invoke 事件日志 sink（Warning+，默认关闭） |
| 配置快照 / 回滚 / 审计 | 2026-12-13 | 每次成功重载前归档上一版已生效配置；diff 审计 + SHA 防篡改 + 容量硬上限；一键回滚走同一校验闸门。竞品对标第一梯队，纯 BCL 零新增依赖 |
| WAF 威胁检测 | 2026-12-13 | 从 NewLife.Cube 6.17.2026.1202 移植 ThreatDetector 特征库（组合正则/扫描器/蜜罐/协议异常），零新增 NuGet；四级模式 + 自动封禁 + 豁免 + `gateway_waf_*` 指标。ScanBody 默认关以保护 SSE/WS/gRPC 流式；测试 48→50 |

---

> 配套文档：[性能基线与 P0 优化](Performance-Baseline.zh-CN.md) · [Windows 服务部署技术评估](Windows-Service-NewLifeAgent-Assessment.zh-CN.md) · [系统架构](Architecture.zh-CN.md) · [IIS 安装部署指南](IIS-Deployment.zh-CN.md)
