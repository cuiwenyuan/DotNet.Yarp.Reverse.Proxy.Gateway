# 性能基线与 P0 优化

> 本文回答三个问题：**网关本身吃掉多少性能**、**哪些默认配置是纯亏的**、**下一步该动哪里**。
> 所有数字都是本机实测（Windows 11 / 16 逻辑核 / .NET 10.0.303），用于**横向对比与回归检测**，
> 不能当作生产容量规划依据——真实环境的瓶颈通常在网卡、后端与 TLS 握手，而不是这里的回环数字。

---

## 1. 测试方法

### 1.1 为什么自研压测工具

`wrk` / `bombardier` 在 Windows Server 上没有可靠的获取途径，也无法在 CI 里跑。
因此新增两个**零 NuGet** 的工具（只用 `FrameworkReference Microsoft.AspNetCore.App`，不破坏"整个解决方案只允许两个 NuGet"的约束）：

| 工具 | 职责 | 端点 |
| --- | --- | --- |
| `tools/GatewayBenchBackend` | 确定性上游，排除业务逻辑与后端抖动 | `/health`、`/api/echo`、`/api/file`、`/api/stream` |
| `tools/GatewayBench` | 闭环保压客户端，输出 RPS / P50-P99 / 带宽 / 首包 | — |

压测后端故意把日志级别压到 `Warning`、把大响应体预生成并缓存，避免"测出来的是 GC 和日志"。

### 1.2 三个场景

| 场景 | 请求 | 代表负载 | 关注指标 |
| --- | --- | --- | --- |
| 小 JSON API | `GET /api/echo`（52 字节） | 典型业务 API | RPS、P99 |
| 大文件下载 | `GET /api/file?bytes=1048576`（1MB 二进制） | 附件/图片/静态资源 | 聚合带宽 MB/s |
| SSE 长连接 | `GET /api/stream?interval=20&count=50` | 推送、进度、日志流 | 首包延迟（TTFF）、事件/秒 |

### 1.3 对比方式

同一台机器上跑两组：**直连后端**（`127.0.0.1:5101`）与**经网关**（`127.0.0.1:8080`）。
两者的差值就是网关自身开销——包括 YARP 转发 + 全部治理中间件。
压测配置见 [`scripts/bench.appsettings.json`](../scripts/bench.appsettings.json)：**放开限流、关闭缓存/熔断**，
否则测到的是治理开关而不是代理链路。

一键复现：

```powershell
powershell -ExecutionPolicy Bypass -File scripts/benchmark.ps1
```

---

## 2. 基线结果

并发 32（文件 8、SSE 20），每场景 15s（文件/SSE 10s），预热 2–3s，16 逻辑核本机回环。

| 场景 | 吞吐 | P50 | P95 | P99 | 带宽 | 首包 P50 | 失败 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 小 JSON · 直连 | 127,816 req/s | 0.22 ms | 0.39 ms | 1.21 ms | 6.3 MB/s | — | 0 |
| 小 JSON · 经网关 | 33,553 req/s | 0.88 ms | 1.61 ms | 2.28 ms | 1.7 MB/s | — | 0 |
| 1MB 二进制 · 直连 | 2,728 req/s | 1.78 ms | 10.5 ms | 19.5 ms | 2,728 MB/s | — | 0 |
| 1MB 二进制 · 经网关 | 1,596 req/s | 3.87 ms | 13.2 ms | 23.9 ms | 1,596 MB/s | — | 0 |
| 1MB 文本 · 不压缩 | 1,504 req/s | 4.02 ms | 15.3 ms | 22.2 ms | 1,504 MB/s | — | 0 |
| 1MB 文本 · gzip | 1,764 req/s | 3.49 ms | 12.5 ms | 21.9 ms | **21.5 MB/s** | — | 0 |
| SSE · 直连 | 655 events/s | 1,526 ms | 1,533 ms | 1,533 ms | — | 0.54 ms | 0 |
| SSE · 经网关 | 655 events/s | 1,526 ms | 1,531 ms | 1,532 ms | — | **1.49 ms** | 0 |

### 2.1 怎么读这张表

1. **小 JSON：经网关吞吐约为直连的 26%，P99 只多 1.07 ms。**
   吞吐倍率看着吓人，但注意直连是"Kestrel 直接返回一个常量"，网关则要跑完 20 个中间件 +
   YARP 转发 + 后端真实连接。**P99 从 1.21 ms 到 2.28 ms 才是对业务有意义的部分**：
   网关加的是"1 毫秒级"的固定成本，不是排队放大。
2. **大文件：网关带宽 1.6 GB/s，是直连的 58%。**
   本机回环下瓶颈在内存拷贝（每字节走两次：后端→网关→客户端），
   真实网卡千兆/万兆环境下这个差距会被链路带宽掩盖。
3. **gzip 是纯赚的：字节数降到 1/70，吞吐反而略升。**
   压缩级别用 `Fastest` 后，DEFLATE 的 CPU 成本低于"多搬 1MB 内存"的成本，
   所以 1,504 → 1,764 req/s、线缆带宽 1,504 → 21.5 MB/s。**可压缩内容一定要开**。
4. **SSE 首包 1.49 ms**（直连 0.54 ms），事件吞吐与直连完全一致（655/s），
   说明长连接链路没有额外排队。这个数字在第 3 节之前是 **1,526 ms**——见下。

---

## 3. P0 改动与实测收益

P0 的两条结论先写在前面：**默认配置里有两处"纯亏"，第三个问题是压测才暴露出来的**。

### 3.1 代理日志的请求体/响应体记录，默认改为关闭

`Gateway:ProxyLogging:LogRequestBody` / `LogResponseBody` 此前默认 `true`。代价：

- 请求体：每请求 `EnableBuffering` + 完整读一遍 + UTF-8 解码 + 落日志；
- 响应体：用 `MemoryStream` 接管 `Response.Body`，**整个响应先落内存再拷给客户端**；
- 两者都把口令、身份证、银行卡等敏感字段写进日志文件。

实测（52 字节 JSON，仅 52 字节就已经差这么多）：

| 配置 | 吞吐 | P99 |
| --- | --- | --- |
| 默认（体日志关闭，P0 后） | 33,553 req/s | 2.28 ms |
| `LogRequestBody` + `LogResponseBody` 打开 | 30,237 req/s | 2.55 ms |

**差距 -10%，而且响应体越大差距越大**（响应体日志是全量缓冲，1MB 响应相当于每请求多一次 1MB 内存往返）。
排障需要时按路径开启更划算：`BodyLogRules` 支持"路径包含 + 状态码"精确命中，不要全局打开。

### 3.2 响应压缩增加最小体积阈值

框架的 `ResponseCompressionOptions` **只有 4 个属性**（`EnableForHttps`/`Providers`/`MimeTypes`/`ExcludedMimeTypes`），
没有 `MinimumBodySize`（已核对 `Microsoft.AspNetCore.App.Ref` 10.0.11 的公开 API）。
它的语义是"客户端接受 gzip 就压"，于是 52 字节的 JSON 会被包成 ~100 字节的 gzip 帧——
客户端更慢、网关白付一次 DEFLATE 初始化与收尾。

新增 `ThresholdResponseCompressionMiddleware`（纯 BCL，等价 nginx `gzip_min_length`）：

- `Content-Length` 已知：小于阈值直接透传（**零缓冲**），大于等于阈值立即压缩；
- `Content-Length` 未知：缓冲到阈值才切 gzip，不足阈值就原样透传；
- `SendFile`、已有 `Content-Encoding`、`Content-Range`、WebSocket 升级、`text/event-stream` 一律不接管。

配置：`Gateway:Compression`（`Enabled` / `MinimumBodyBytes` / `Level` / `MimeTypes` / `EnableForHttps`）。

实测（52 字节 JSON）：

| 阈值 | 吞吐 | 线缆字节 | 说明 |
| --- | --- | --- | --- |
| 1024（默认） | 33,553 req/s | 25.0 MB | 小响应不压 |
| 0（等价旧行为） | 34,940 req/s | 25.8 MB | 每个响应都压 |

**吞吐差异落在本机噪声内（±5%），但线缆字节多 3%**——因为 HTTP 头占了大头，压缩后的小响应反而更大。
所以这条的收益主要是"**别做无意义的活**"：省掉每请求一次 DEFLATE 帧构造，并让客户端少收 3% 的无用字节。
它在大流量小响应的网关上是稳定收益，只是单机单次测不出来。

### 3.3 意外发现：重试中间件把每个 GET 的响应体整段缓冲了

这一条不在原计划的 P0 里，是压测直接暴露的**功能性缺陷**，严重程度高于前两条：

`RetryMiddleware` 为了让"命中 502/504 后能换节点重放"，把**整个响应体**收进 `MemoryStream`，
等下游 `_next` 返回后再一次性吐给客户端——而且对**所有** GET/HEAD/OPTIONS/TRACE 生效，无论状态码。

后果：

| 场景 | 修复前 | 修复后 | 变化 |
| --- | --- | --- | --- |
| 小 JSON 吞吐 | 27,103 req/s | 33,553 req/s | **+24%** |
| 1MB 下载吞吐 | 693 req/s | 1,596 req/s | **+130%** |
| SSE 首包 P50 | **1,526 ms**（= 整条流时长） | 1.49 ms | **流式恢复** |

SSE 那一行是最要命的：首包等于整条流的时长，意味着**网关上的 SSE / 进度推送 / 日志流全都不是流式的**，
客户端要等后端把整条流写完才收到第一个字节。300 秒的推送流就是 300 秒的空白。

修复方式（`RetryMiddleware` + `PrefixBufferStream`）——只在真正有重试价值时才缓冲，且只缓冲前缀：

1. 下游**抛异常**（连接失败/超时）→ 一个字节都没写，天然可重试；
2. 响应状态码命中 `RetryableStatusCodes`（默认 502/504）→ 缓冲 ≤64KB 前缀，可整段重放；
3. 其余情况（绝大多数 200）→ **直接透传，零拷贝**；一旦下游 `Flush` 或超过 64KB，放弃该请求的重试资格。

回归用例已加进测试门禁（`重试：200 响应边写边到达` / `重试：可重试状态码仍会换节点重放`）。

> 顺带修掉一个只在真实 Kestrel 上出现的坑：`GZipStream.Dispose()` 用**同步写**把 gzip 尾帧写到
> `HttpResponseStream`，在异步管道里最后 8 字节会丢，客户端拿到"缺结束标记"的 gzip——
> `curl` 不报错、下载成功、解压直接 EOF。必须 `DisposeAsync()`。回归用例用"禁止同步写的流"钉住这个契约。

---

## 4. P2：每请求分配热点（第一批已实测）

### 4.1 方法

固定为"一次只动一个模块，其余配置完全不动，A/B 交替跑两轮"，场景用小 JSON（52B，并发 32，15s）——
小包高频最能放大"每请求一点分配"的成本，大文件场景会被带宽掩盖。

### 4.2 第一个候选：`ProxyLogging`

| 组 | 配置 | 吞吐（req/s） | P99（ms） |
| --- | --- | --- | --- |
| A | `ProxyLogging.Enabled=true` + `LogLevel=Information` | 32,960 / 29,808 / 31,937 | 2.42 / 2.52 / 2.43 |
| B | `ProxyLogging.Enabled=false` | 37,968 / 38,642 / 36,719 | 2.11 / 2.07 / 2.20 |
| C | 修复后：`Enabled=true` + `LogLevel=Warning` | 36,491 / 39,357 | 2.17 / 2.07 |

- **A vs B：吞吐差约 20%，P99 差 0.3 ms。**这是"只记元数据、不记体"的前提下测出来的，
  说明成本不在体拷贝，而在"每请求拼一整行再写出去"。
- **1MB 文件场景两者差 1%（1570 vs 1585 req/s）**，在噪声内——大流量下瓶颈是内存拷贝与 socket 写，
  日志成本被掩盖。所以这条只影响小包高频场景。

### 4.3 根因：配置写了级别，日志根本没听

排查时发现两件事，都是"配置对了但行为不对"：

1. **NewLife 的 `XTrace` 不读 `Microsoft.Extensions.Logging` 的配置。**
   `appsettings.json` 里写 `Logging:LogLevel:Default=Warning`，对网关自己写的日志（ProxyLogging /
   NginxAccessLog）**完全无效**，它们照旧按 Info 输出。于是"我已经配了 Warning"只是心理安慰。
2. **日志实际落到 `TextFileLog`，不是控制台。**当时日志写在 `<当前目录名>Log/`（如 `gatewayLog/`）下，
   按 10MB 分片滚动。压测期间生成了 **873 MB / 88 个分片**。
   NewLife 默认 `LogFileBackups=200`，即**约 2GB 封顶**（超过就删最旧的），所以不会无限增长——
   但那是"长期稳定写满 2GB"的稳态，对一台只做反向代理的机器仍然是纯浪费。
   （现在仓库预置了 `Config/Core.config`，`LogPath` 明确为 `Log`，不再随目录名漂移。）

也就是说：20% 的吞吐换来的，是每请求一次字符串拼接 + 一次文件写入。

### 4.4 修复

不改功能、不关日志，只让"配置真正生效 + 省掉无用的活"：

| 改动 | 说明 |
| --- | --- |
| 零成本短路 | `Invoke` 进来先判断"当前会不会输出 Info"，不会就直接透传：不建 `Stopwatch`、不拼串、不碰响应流 |
| 零分配计时 | `Stopwatch.StartNew()`（每请求一个对象）→ `Stopwatch.GetTimestamp()` 差值 |
| 去掉二次前缀 | 原来 `EmitLog` 行内已有 `[req=xxx]`，`GatewayLogger.Info` 又拼一遍；改为直写 `XTrace` |
| `StringBuilder` 预分配 | 默认 16 容量会扩容 4~5 次，按 256 起步 |

修复后 C 组追平 B 组（39,357 vs 38,642），**即"打开 ProxyLogging 但级别为 Warn"与"关掉它"等价**。
回归用例：`代理日志：被过滤时零成本透传`。

> ⚠️ 默认 `LogLevel` 仍是 `Information`：需要逐请求明细时保持它，会让日志按 Info 落盘；
> 只想看告警就把 `Config/Core.config` 的 `LogLevel` 设成 `Warn`，此时 ProxyLogging 自动零成本。
> 若要长期保留访问日志，建议用 `Gateway:NginxAccessLog`（有 `RetainedFiles` 上限），而不是靠 ProxyLogging。

### 4.5 后续：把两条日志管道合并成一条（已实施）

4.4 的"启动时把 appsettings 级别推给 XTrace"只是止血：它解决了性能，但没解决**结构**问题——
进程里始终有两套全局单例（`ILoggerFactory` 与 `XTrace`）、两套配置、两种格式，堆栈与 provider 互不相干。
最终改为单向桥接：

- `XTrace.Log` 在 `Build` 之后立刻被替换成 `XTraceLoggerAdapter`（继承 NewLife 的 `Logger`），
  于是网关自有日志直接进 `ILoggerFactory`，与 YARP/Kestrel 用同一批 provider；
- **级别仍以 NewLife 原生配置为准**（`Config/Core.config` 的 `LogLevel`）。`Logger.Level` 的默认值就是
  `Setting.Current.LogLevel`，所以不需要也不应该再从 appsettings 反向覆盖——同一个级别只有一处能改；
- 宿主只额外做一件事：把同一级别登记成 `Gateway` 这个 category 的放行门槛
  （`AddFilter("Gateway", level)`），否则框架默认的 `Logging:LogLevel:Default` 会把已过闸的日志**二次**丢掉；
- 新增 `NewLifeFileLoggerProvider`：统一到 `ILoggerFactory` 后默认 provider 只有 Console/Debug，
  服务与 IIS 场景会一条日志都留不下，文件 sink 必须显式补上（直接用 `TextFileLog`，滚动与保留份数沿用 `Core.config`）。

实测（端到端，非压测）：`appsettings` 把 `Default` 调成 `Warning` 后，`[Gateway] PROXY` 仍然输出
（证明 Core.config 优先）；把 `Core.config` 的 `LogLevel` 改成 `Warn` 后网关日志归零、`[Yarp]` 日志不受影响，
请求仍返回 200。启动诊断在被级别过滤时会补写控制台，避免"为了性能把排障线索一起关掉"。

### 4.6 第二批：热路径三处微优化（实测无吞吐差异）

第一批之后，剩余的候选都是"每请求一次小分配"级别的成本。做法相同：挑不需要改外部行为的几处一起改，然后与旧版本做交替 A/B。

| 改动 | 原来 | 现在 |
| --- | --- | --- |
| 限流分桶 key | 每请求 `RemoteIpAddress.ToString()`（分配字符串 + 字符串哈希） | 直接用 `IPAddress` 作 `ConcurrentDictionary` 键（自带 `Equals`/`GetHashCode`，不分配） |
| 令牌桶取时间 | `DateTime.UtcNow.Ticks`（每请求两次） | `Environment.TickCount64`（单调毫秒，体积小、调用便宜） |
| 状态码计数 | `ConcurrentDictionary<int,long>.AddOrUpdate`（取桶锁 + 委托） | 定长 `long[600]` 数组，`Interlocked.Increment`，越界归 `other` |
| `X-Rate-Limit-Limit` | 每请求 `int.ToString()` | 每代配置预格式化一次 |

**交叉 A/B 结果**（交替启动两份发布，一轮 base → 一轮 opt，共 3 轮，同一后端、同一配置）：

| 轮次 | 基线 RPS | 优化 RPS |
| --- | --- | --- |
| 1 | 37,547 | 32,289 |
| 2 | 31,911 | 32,670 |
| 3 | 32,269 | 32,552 |

剔除第 1 轮（首个进程启动后的异常值）后：基线 32,090 → 优化 32,611（**+1.6%**），P99 都是 **2.49 ms**，方向不稳定。

**结论：这三处在 32 并发下测不出可信收益，保留它们的理由是"更正确的机制"而不是"更快"**：

- 单调时钟修掉了一个真实隐患——NTP 校时回拨会让 `DateTime.UtcNow` 倒退，退化为长时间不补充令牌（误限流）；向前跳一次则可能把桶瞬间灌满。
- 数组计数取消了每请求一次字典锁，核数再翻倍时才可能体现出来（当前机器 16 核，压不出瓶颈）。
- 少一次字符串分配属于减 GC 压力，在这个量级（33k rps）淹没在噪声里。

### 4.7 关于测量方法的一条教训

单轮 A/B 会骗人。同一份代码连跑 5 轮，网关 RPS 在 **30.9k–33.0k** 摆动；直连后端的摆动更大（**111k–146k**，±13%）。这足以把 ±5% 的改动误判成"显著提升"或"显著回退"——第二批第一次"优化后慢 5%"就是噪声造成的。

可靠做法：**同一进程内交替跑 base/opt**（[`scripts/ab-benchmark.ps1`](../scripts/ab-benchmark.ps1)），每轮之间重启网关、保留第一轮作为预热丢弃，看 3 轮趋势而不是单点数字；同时用直连数字做对照，直连也变慢就说明是机器状态而不是代码。

### 4.8 不再继续挖的候选

| 候选 | 为什么停 |
| --- | --- |
| `SecurityHeadersMiddleware` 的 5 次 `SetIfAbsent` | 常量头，5 次字典查找在 33k rps 下无可测差异；预编码要引入 `StringValues` 缓存，收益不抵复杂度 |
| `NginxAccessLogMiddleware` 时区计算 | 默认关闭，关闭时不在管线上，没有残余开销 |
| 继续拆解治理中间件 | 单中间件成本已低于测量精度（噪声 ±3%），再做就要换微观基准（如 BenchmarkDotNet），而项目约束不允许引入第三方包 |

---

## 5. 长稳（soak）：40 分钟实测

短跑压测看吞吐，长跑才看泄漏。前面所有场景都是 15 秒的冲刺，而网关里有一堆"蓄水池"——per-IP 限流分桶、熔断分桶、响应缓存、日志分片——它们只在长时间运行中才会暴露问题。

工具：`scripts/soak.ps1` + `scripts/soak.appsettings.json`（默认 45 分钟、两阶段、每 5 分钟采样，本次用 40 分钟 / 每 2 分钟采样）。

### 5.1 怎么把"蓄水池"逼出来

直接压是不行的：单客户端只有一个 IP、一个 URL，缓存永远命中、分桶永远只有一个。所以给压测客户端加了两个伪造开关：

| 开关 | 作用 |
| --- | --- |
| `--xff-pool 20000` | 每请求伪造 `X-Forwarded-For`，循环覆盖 2 万个客户端 IP（网关只信任本机来的 XFF）。分桶表必然被打满，回收路径被激活 |
| `--query-pool 12000` | URL 追加循环变化的 `k` 参数，制造 1.2 万个缓存键，远超 `MaxCacheEntries=2000`，逼出持续淘汰 |

配置侧（`soak.appsettings.json`）把两个池子按"能溢出"设定：`MaxIpBuckets=10000`（小于 XFF 池）、`BucketIdleMinutes=1`（默认 30 分钟在几小时的 soak 里等于永不回收，压不出回收）、`Cache.MaxCacheEntries=2000`（小于查询池）。

**两阶段负载**是关键：第 2 段换一批**互不相交**的 IP 段（`--xff-base`），第 1 段的桶才会全部"冷却"，回收才有对象可删。

### 5.2 结果

| 指标 | 稳态区间 | 结论 |
| --- | --- | --- |
| WorkingSet | 110.4 – 118.9 MB（均值 115.2） | 首末略降，**无增长趋势** |
| Private Bytes | 60.3 – 69.2 MB | 同上 |
| 句柄数 | 2948 – 3055（均值 2994） | 上下震荡、**无单调上升**（端到端 +87 属震荡幅度，不是泄漏） |
| 线程数 | 85 – 104 | 线程池正常伸缩 |
| 限流分桶 | 峰值 10000（= `MaxIpBuckets`） | 严格有界 |
| 分桶回收 | 第 2 段累计回收 **10000** 个 | **空闲回收生效** |
| 吞吐 | 段落稳态 8.8k–9.4k req/s，全程 −5.6% | 无持续衰减（前 8 分钟的下降是缓存进入稳态淘汰后的平台落差，之后持平） |

判读注意两件事，都是这次踩出来的：

1. **不能只看分桶数判断回收**。表打满后，新 IP 一边触发回收一边立刻补位，数量恒定在 10000——看着像"没回收"，其实"删多少补多少"。为此新增了累加计数器 `gateway_ratelimit_buckets_evicted_total`，它涨了才算真回收（本次第 2 段涨了 10000）。
2. **`MaxIpBuckets` 是近似上限**：实现是"先查数量再插入"，并发下最多超出线程数个（实测峰值出现过 10002），属预期，不是 bug。

### 5.3 这次没覆盖的

- **时长**：40 分钟。真正的泄漏（比如每请求几字节）要 4–8 小时才显著，因此本结论是"40 分钟内无可观测泄漏"，不是"永不泄漏"。
- **TLS / HTTP/2**：仍是明文 h1。
- **`Metrics.IncludePathLabels=true`**：路径标签表是另一个无界增长点（按前缀累计），默认关闭，这轮没测。
- **服务形态**：console 直跑，非 SCM 服务账户。

后续要补的话，把 `-DurationMinutes` 提到 240 即可，脚本本身不用改。

---

## 6. 结论

- 网关的**固定成本约 1 ms**（P99 增量），不是吞吐杀手；小包高频场景下吞吐受限于治理管线而非 YARP。
- 默认配置里真正该改的两处已改：**体日志默认关**、**压缩加阈值**。
- 压测最大的产出不是数字，而是抓到了"**重试中间件全局缓冲**"这个把流式能力整体打断的缺陷。
- P2 第一个热点（`ProxyLogging`）已定位并修复：**不是日志该不该开，而是配置的级别从来没被 NewLife 听过**。
  修复后"开着日志 + Warning 级别"与"关掉日志"同速（≈39k req/s），比修复前快 20%。
- P2 第二批（限流 key / 单调时钟 / 状态码数组）是**机制修正**：无吞吐收益，但修掉了 NTP 回拨误限流的隐患。
- 基线数字写进本文，后续任何性能改动都以这张表做回归对比，并且**必须用交替 A/B，不接受单轮结论**。
- 长稳 40 分钟**没发现泄漏**：WorkingSet 110–119 MB 无增长趋势、句柄在 2948–3055 之间震荡、限流分桶严格有界且第 2 段换 IP 后回收了 10000 个旧桶、吞吐进入平台后不再衰减。仍缺 4–8 小时量级与 TLS/HTTP2 覆盖。

---

> 相关文档：[系统架构](Architecture.zh-CN.md) · [计划与待办](Roadmap.zh-CN.md) · [nginx 迁移指南](Nginx-to-Gateway-Migration.md)
