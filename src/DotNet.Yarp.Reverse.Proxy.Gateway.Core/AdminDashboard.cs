using System.Text;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// 只读状态页：把一个自包含的 HTML 页面直接吐给浏览器，页面用 fetch 轮询
/// <c>/admin/status</c> 取数并渲染成人看得懂的卡片。
///
/// 为什么不把数据内嵌进 HTML：
///   · /admin/status 本身已按"本机/远端"做了脱敏（错误详情、熔断分桶只对 localhost 可见）；
///   · 页面让浏览器自己去请求这个端点，脱敏规则自然复用，不会出现"页面可见但 API 不可见"的越权；
///   · HTML 是纯静态字符串，不随请求分配数据快照，热路径零成本。
///
/// 零依赖：整页只有内联 CSS + 原生 JS（fetch），不引任何 CDN，符合离线/内网运维场景。
/// </summary>
public static class AdminDashboard
{
    // 占位符用 %%...%%，避开 CSS/JS 里无处不在的花括号——绝不能用 string.Format。
    private const string StatusToken = "%%STATUS_PATH%%";
    private const string ReloadToken = "%%RELOAD_PATH%%";

    /// <summary>渲染状态页。两个路径会被安全地嵌入为 JS 单引号字符串。</summary>
    public static string RenderPage(string statusPath, string reloadPath)
    {
        return HtmlTemplate
            .Replace(StatusToken, "'" + EscapeForJs(statusPath) + "'", StringComparison.Ordinal)
            .Replace(ReloadToken, "'" + EscapeForJs(reloadPath) + "'", StringComparison.Ordinal);
    }

    private const string HtmlTemplate = @"<!DOCTYPE html>
<html lang=""zh-CN"">
<head>
<meta charset=""utf-8"">
<meta name=""viewport"" content=""width=device-width, initial-scale=1"">
<title>网关运行状态</title>
<style>
:root{--bg:#f6f7f9;--card:#fff;--ink:#1f2430;--muted:#6b7280;--line:#e5e7eb;--accent:#2563eb;--ok:#0f9d58;--warn:#d97706;--bad:#dc2626}
*{box-sizing:border-box}
body{margin:0;background:var(--bg);color:var(--ink);font:14px/1.5 -apple-system,BlinkMacSystemFont,""Segoe UI"",Roboto,""Microsoft YaHei"",sans-serif}
.wrap{max-width:1080px;margin:0 auto;padding:28px 20px 48px}
h1{font-size:20px;font-weight:600;margin:0 0 4px}
.sub{color:var(--muted);font-size:13px;margin-bottom:24px}
.bar{display:flex;align-items:center;gap:12px;margin-bottom:24px;flex-wrap:wrap}
.pill{background:var(--card);border:1px solid var(--line);border-radius:999px;padding:6px 12px;font-size:12px;color:var(--muted)}
.pill b{color:var(--ink);font-weight:600}
.dot{display:inline-block;width:8px;height:8px;border-radius:50%;background:var(--muted);margin-right:6px}
.dot.ok{background:var(--ok)}.dot.bad{background:var(--bad)}
.grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(220px,1fr));gap:14px;margin-bottom:24px}
.card{background:var(--card);border:1px solid var(--line);border-radius:12px;padding:16px 18px}
.card h2{font-size:12px;font-weight:600;color:var(--muted);margin:0 0 12px;text-transform:uppercase;letter-spacing:.04em}
.kv{display:flex;justify-content:space-between;gap:12px;padding:5px 0;border-bottom:1px dashed var(--line)}
.kv:last-child{border-bottom:0}
.kv span{color:var(--muted)}
.kv b{font-weight:600;font-variant-numeric:tabular-nums;text-align:right;word-break:break-all}
.big{font-size:26px;font-weight:600;font-variant-numeric:tabular-nums;line-height:1.2}
table{width:100%;border-collapse:collapse;font-size:13px}
th,td{text-align:left;padding:7px 10px;border-bottom:1px solid var(--line)}
th{color:var(--muted);font-weight:600;font-size:12px}
td.num{text-align:right;font-variant-numeric:tabular-nums}
.badge{display:inline-block;padding:2px 8px;border-radius:6px;font-size:12px;background:#eef2ff;color:var(--accent)}
.badge.ok{background:#e7f6ee;color:var(--ok)}.badge.warn{background:#fdf2e3;color:var(--warn)}.badge.bad{background:#fdeaea;color:var(--bad)}
.err{background:#fdeaea;color:var(--bad);border:1px solid #f5c6c6;border-radius:10px;padding:12px 16px;margin-bottom:20px;display:none}
.foot{margin-top:28px;color:var(--muted);font-size:12px}
code{background:#f0f1f3;border-radius:4px;padding:1px 6px;font-size:12px}
@media(max-width:600px){.wrap{padding:18px 14px}}
</style>
</head>
<body>
<div class=""wrap"">
  <h1>网关运行状态</h1>
  <div class=""sub"">DotNet.Yarp.Reverse.Proxy.Gateway · 只读状态页</div>

  <div class=""bar"">
    <span class=""pill""><span id=""conn"" class=""dot""></span><span id=""connText"">连接中…</span></span>
    <span class=""pill"">更新时间 <b id=""updated"">—</b></span>
    <span class=""pill"">自动刷新 <b>5 秒</b></span>
  </div>

  <div id=""err"" class=""err""></div>

  <div class=""grid"">
    <div class=""card"">
      <h2>请求吞吐</h2>
      <div class=""big"" id=""totalRequests"">—</div>
      <div class=""sub"" style=""margin:2px 0 10px"">累计请求</div>
      <div class=""kv""><span>在途</span><b id=""inFlight"">—</b></div>
      <div class=""kv""><span>平均耗时</span><b id=""avgMs"">—</b></div>
      <div class=""kv""><span>最大耗时</span><b id=""maxMs"">—</b></div>
    </div>
    <div class=""card"">
      <h2>进程</h2>
      <div class=""kv""><span>版本</span><b id=""version"">—</b></div>
      <div class=""kv""><span>运行时长</span><b id=""uptime"">—</b></div>
      <div class=""kv""><span>启动于</span><b id=""started"">—</b></div>
      <div class=""kv""><span>工作集</span><b id=""ws"">—</b></div>
      <div class=""kv""><span>托管内存</span><b id=""managed"">—</b></div>
    </div>
    <div class=""card"">
      <h2>热重载</h2>
      <div class=""kv""><span>状态</span><b id=""hotState"">—</b></div>
      <div class=""kv""><span>重载次数</span><b id=""hotCount"">—</b></div>
      <div class=""kv""><span>最近重载</span><b id=""hotAt"">—</b></div>
      <div class=""kv""><span>最近错误</span><b id=""hotErr"">—</b></div>
    </div>
    <div class=""card"">
      <h2>并发上限</h2>
      <div class=""kv""><span>状态</span><b id=""ccState"">—</b></div>
      <div class=""kv""><span>当前 / 上限</span><b id=""ccNow"">—</b></div>
      <div class=""kv""><span>峰值</span><b id=""ccPeak"">—</b></div>
      <div class=""kv""><span>拒绝</span><b id=""ccReject"">—</b></div>
    </div>
  </div>

  <div class=""grid"">
    <div class=""card"">
      <h2>限流</h2>
      <div class=""kv""><span>放行</span><b id=""rlAllowed"">—</b></div>
      <div class=""kv""><span>拒绝 (429)</span><b id=""rlRejected"">—</b></div>
      <div class=""kv""><span>延迟放行</span><b id=""rlDelayed"">—</b></div>
    </div>
    <div class=""card"">
      <h2>熔断</h2>
      <div class=""kv""><span>拒绝</span><b id=""cbRejected"">—</b></div>
      <div class=""kv""><span>失败 / 成功</span><b id=""cbFs"">—</b></div>
      <div class=""kv""><span>分桶状态</span><b id=""cbStates"">—</b></div>
    </div>
    <div class=""card"">
      <h2>缓存</h2>
      <div class=""kv""><span>命中 / 未命中</span><b id=""cacheHM"">—</b></div>
      <div class=""kv""><span>写入 / 绕过</span><b id=""cacheSB"">—</b></div>
    </div>
    <div class=""card"">
      <h2>重试</h2>
      <div class=""kv""><span>请求数</span><b id=""retryReq"">—</b></div>
      <div class=""kv""><span>尝试次数</span><b id=""retryAtt"">—</b></div>
      <div class=""kv""><span>耗尽 / 失败</span><b id=""retryEF"">—</b></div>
    </div>
  </div>

  <div class=""card"" style=""margin-bottom:24px"">
    <h2>状态码分布</h2>
    <table><thead><tr><th>状态码</th><th style=""text-align:right"">数量</th></tr></thead>
    <tbody id=""codes""><tr><td colspan=""2"" style=""color:var(--muted)"">等待数据…</td></tr></tbody></table>
  </div>

  <div class=""foot"">
    数据来自 <code id=""apiPath"">/admin/status</code>（与 API 使用同一套本机/远端脱敏规则）。
    需要手动重载请在本机调用 <code id=""reloadPath"">/admin/reload</code>。此页面只读，不提供任何写操作。
  </div>
</div>
<script>
(function () {
  ""use strict"";
  var STATUS = %%STATUS_PATH%%;
  var RELOAD = %%RELOAD_PATH%%;
  var el = function (id) { return document.getElementById(id); };
  var set = function (id, v) { var n = el(id); if (n) n.textContent = (v === null || v === undefined || v === '') ? '—' : String(v); };
  var num = function (v) { return (v === null || v === undefined) ? '—' : Number(v).toLocaleString(); };
  var ms = function (v) { return (v === null || v === undefined) ? '—' : (Math.round(v * 100) / 100) + ' ms'; };
  var when = function (v) { if (!v) return '—'; var d = new Date(v); return isNaN(d) ? String(v) : d.toLocaleString(); };
  var uptime = function (s) {
    if (s === null || s === undefined) return '—';
    s = Math.max(0, Math.floor(s));
    var d = Math.floor(s / 86400), h = Math.floor(s % 86400 / 3600), m = Math.floor(s % 3600 / 60), sec = s % 60;
    return (d ? d + ' 天 ' : '') + (h ? h + ' 时 ' : '') + (m ? m + ' 分 ' : '') + sec + ' 秒';
  };
  var badge = function (text, kind) {
    var n = el('hotState');
    if (!n) return;
    n.innerHTML = '';
    var b = document.createElement('span');
    b.className = 'badge' + (kind ? ' ' + kind : '');
    b.textContent = text;
    n.appendChild(b);
  };
  var apiPath = el('apiPath'); if (apiPath) apiPath.textContent = STATUS;
  var reloadPath = el('reloadPath'); if (reloadPath) reloadPath.textContent = RELOAD;

  function render(d) {
    var g = d.governance || {};
    var rl = g.rateLimit || {}, cb = g.circuitBreaker || {}, cache = g.cache || {}, retry = g.retry || {};
    var m = d.metrics || {}, hot = d.hotReload, cc = d.concurrency;

    set('version', d.version);
    set('uptime', uptime(d.uptimeSeconds));
    set('started', when(d.startedAt));
    set('ws', (d.workingSetMB !== undefined ? d.workingSetMB + ' MB' : '—'));
    set('managed', (d.managedMemoryMB !== undefined ? d.managedMemoryMB + ' MB' : '—'));

    set('totalRequests', num(m.totalRequests));
    set('inFlight', num(m.inFlight));
    var n = Number(m.totalRequests);
    set('avgMs', (n > 0 && m.totalDurationMs !== undefined) ? ms(m.totalDurationMs / n) : '—');
    set('maxMs', ms(m.maxDurationMs));

    if (hot) {
      badge(hot.enabled ? '已启用' : '已关闭', hot.enabled ? 'ok' : 'warn');
      set('hotCount', num(hot.reloadCount));
      set('hotAt', when(hot.lastReloadAt));
      set('hotErr', hot.lastError || '无');
    } else { badge('未配置', 'warn'); set('hotCount', '—'); set('hotAt', '—'); set('hotErr', '—'); }

    if (cc) {
      set('ccState', cc.enabled ? '已启用' : '已关闭');
      set('ccNow', num(cc.inFlight) + ' / ' + num(cc.maxConcurrent));
      set('ccPeak', num(cc.peakInFlight));
      set('ccReject', num(cc.rejected));
    } else { set('ccState', '未配置'); set('ccNow', '—'); set('ccPeak', '—'); set('ccReject', '—'); }

    set('rlAllowed', num(rl.allowed));
    set('rlRejected', num(rl.rejected));
    set('rlDelayed', num(rl.delayed));
    set('cbRejected', num(cb.rejected));
    set('cbFs', num(cb.failures) + ' / ' + num(cb.successes));
    var states = cb.states;
    set('cbStates', states ? Object.keys(states).length + ' 个分桶' : '仅本机可见');
    set('cacheHM', num(cache.hits) + ' / ' + num(cache.misses));
    set('cacheSB', num(cache.stored) + ' / ' + num(cache.bypassed));
    set('retryReq', num(retry.requests));
    set('retryAtt', num(retry.attempts));
    set('retryEF', num(retry.exhausted) + ' / ' + num(retry.failures));

    var codes = m.statusCodes || {}, tbody = el('codes');
    tbody.innerHTML = '';
    var keys = Object.keys(codes).sort();
    if (!keys.length) {
      var tr0 = document.createElement('tr'), td0 = document.createElement('td');
      td0.colSpan = 2; td0.style.color = 'var(--muted)'; td0.textContent = '暂无数据';
      tr0.appendChild(td0); tbody.appendChild(tr0);
    } else {
      keys.forEach(function (k) {
        var tr = document.createElement('tr'), a = document.createElement('td'), b = document.createElement('td');
        var s = document.createElement('span');
        s.className = 'badge' + (k.charAt(0) === '2' ? ' ok' : (k.charAt(0) === '5' ? ' bad' : (k.charAt(0) === '4' ? ' warn' : '')));
        s.textContent = k; a.appendChild(s);
        b.className = 'num'; b.textContent = num(codes[k]);
        tr.appendChild(a); tr.appendChild(b); tbody.appendChild(tr);
      });
    }
  }

  function fail(msg) {
    el('conn').className = 'dot bad';
    set('connText', '连接失败');
    var e = el('err'); e.style.display = 'block'; e.textContent = msg;
  }

  function refresh() {
    fetch(STATUS, { cache: 'no-store', headers: { 'Accept': 'application/json' } })
      .then(function (r) { if (!r.ok) throw new Error('HTTP ' + r.status); return r.json(); })
      .then(function (d) {
        el('conn').className = 'dot ok';
        set('connText', '已连接');
        el('err').style.display = 'none';
        set('updated', new Date().toLocaleTimeString());
        render(d);
      })
      .catch(function (e) { fail('无法读取 ' + STATUS + '：' + e.message + '。请确认 Admin.Enabled=true 且路径正确。'); });
  }

  refresh();
  setInterval(refresh, 5000);
})();
</script>
</body>
</html>";

    /// <summary>把字符串转义成 JS 单引号字面量的内容（防配置里的引号/反斜杠破坏脚本）。</summary>
    private static string EscapeForJs(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var sb = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '\'': sb.Append("\\'"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '<': sb.Append("\\u003c"); break;
                case '\u2028': sb.Append("\\u2028"); break;
                case '\u2029': sb.Append("\\u2029"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }
}
