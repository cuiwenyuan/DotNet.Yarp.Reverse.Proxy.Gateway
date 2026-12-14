using System.Text.RegularExpressions;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// WAF 威胁检测结果。移植自 NewLife.Cube.Services.ThreatResult（仅数据模型，无依赖）。
/// </summary>
public sealed class WafThreat
{
    /// <summary>威胁类别：SQL注入 / XSS / 路径遍历 / 命令注入 / 文件包含 / 扫描器 / 蜜罐探测 / 危险后缀 / 协议异常 / Log4j / XXE / SSRF / 反序列化 / NemesIIS。</summary>
    public string Category { get; set; } = string.Empty;

    /// <summary>命中的特征名或规则说明。</summary>
    public string Pattern { get; set; } = string.Empty;

    /// <summary>命中位置：Url / Body / UserAgent。</summary>
    public string Target { get; set; } = string.Empty;

    /// <summary>威胁等级：1=可疑仅记录；2=攻击可拦截。</summary>
    public int Level { get; set; }

    /// <summary>命中片段（截断后），供审计回溯。</summary>
    public string Snippet { get; set; } = string.Empty;

    public override string ToString() => $"[{Category}]{Pattern}@{Target}";
}

/// <summary>
/// 内置 WAF 威胁特征库，移植自 NewLife.Cube 6.17.2026.1202 的 ThreatDetector。
/// 仅用 BCL（Regex/Uri），不引用 NewLife.Cube 或其任何 NuGet 依赖。
///
/// 检测顺序按开销从低到高：协议异常 → NemesIIS 专用特征 → 蜜罐路径 → 扫描器 UA → 攻击载荷（Url/Body）；
/// 检出即返回首个命中。误报控制沿用 Cube 思路：以组合式特征为主，避免宽泛关键词。
/// </summary>
public static class WafDetector
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// NemesIIS（CVE-2026-142748）专用特征，本库自研补充（Cube 原库无）。
    /// 2026-12 披露的 .NET Framework 经典 ASP.NET 编译期 VB 注入，已入 CISA KEV 且在野利用：
    /// 请求路径经三点穿越/冒号走私等 Gadget 送达 WinSxS 下的 default.aspx，编译时物理路径未转义
    /// 写入 <c>#ExternalSource("…")</c>，弯引号（U+201C/U+201D/U+FF02）闭合字符串、
    /// 行分隔符（U+2028/U+2029/U+0085）另起一行，注入的 VB.NET 静态构造函数执行任意命令。
    /// 公开利用链中载荷/padding/WinSxS 锚点均可变，"弯引号 + ,1) + 行分隔符"这一逃逸对不可变（请求层不变量）。
    /// 该洞不影响 ASP.NET Core，但网关后端常混布 .NET Framework 站点（含 Exchange/SharePoint/WSUS），
    /// 作为虚拟补丁前置拦截。单独成组并在蜜罐检测之前检查：利用路径必含 .aspx 锚点，
    /// 走通用管线会被"危险后缀"抢先命中，丢失 NemesIIS 归因。
    /// </summary>
    private static readonly (string Category, string Pattern, Regex Regex, int Level)[] NemesiisPatterns =
    {
        ("NemesIIS", "编译器逃逸对", R(@"[\u201C\u201D\uFF02]\s*,\s*1\s*\)\s*[\u2028\u2029\u0085]"), 2),
        ("NemesIIS", "VB注入指令", R(@"(#externalsource\b|shared\s+sub\s+new)"), 2),
        ("NemesIIS", "%u编码逃逸字符", R(@"%u201[cdf]|%u202[89]|%u0085|%uff02"), 2),
        ("NemesIIS", "WinSxS锚点探测", R(@"(aspnet_webadmin|b03f5f7f11d50a3a)"), 2)
    };

    /// <summary>扫描器 UA 指纹。都是明确的扫描/攻击工具，不含 curl 等通用客户端，避免误伤 API 调用。</summary>
    private static readonly string[] ScannerUas =
    {
        "sqlmap", "nikto", "acunetix", "nessus", "nmap", "masscan", "wpscan",
        "dirbuster", "dirb ", "gobuster", "havij", "netsparker", "appscan",
        "webinspect", "zgrab", "nuclei", "xray", "behinder", "ice scorpion", "antsword"
    };

    /// <summary>蜜罐路径。正常业务不会访问的敏感路径，命中即扫描探测行为。</summary>
    private static readonly string[] HoneypotPaths =
    {
        "/phpmyadmin", "/wp-admin", "/wp-login.php", "/.env", "/.git/", "/.svn/",
        "/actuator", "/admin-console", "/manager/html", "/shell.jsp", "/shell.aspx",
        "/eval.php", "/c99.php", "/webshell", "/xmlrpc.php", "/cgi-bin/", "/awstats",
        "/web-inf/", "/console/", "/solr/", "/jenkins/"
    };

    /// <summary>危险文件后缀。纯 .NET 体系网关出现这些脚本路径即为入侵探测。</summary>
    private static readonly Regex DangerousExtension = R(@"\.(php|jsp|asp|aspx|ashx|cgi|pl|py|rb|sh|war)(\?|$)|\.(php|jsp|asp|aspx)$");

    /// <summary>
    /// 攻击载荷特征。组合式正则，尽量降低误报；Level 2=拦截级，1=记录级。
    /// 逐条移植自 Cube ThreatDetector._attackPatterns（28 条）。
    /// </summary>
    private static readonly (string Category, string Pattern, Regex Regex, int Level)[] AttackPatterns =
    {
        // SQL 注入
        ("SQL注入", "union select", R(@"\bunion\s+(all\s+)?select\b"), 2),
        ("SQL注入", "select from", R(@"\bselect\s+.+\s+from\s+\w+"), 2),
        ("SQL注入", "sql注释截断", R(@"('|"")(\s|;)?(--|#|/\*)"), 2),
        ("SQL注入", "sleep注入", R(@"\bsleep\s*\("), 2),
        ("SQL注入", "benchmark注入", R(@"\bbenchmark\s*\("), 2),
        ("SQL注入", "xp_cmdshell", R(@"\bxp_cmdshell\b"), 2),
        ("SQL注入", "information_schema", R(@"\binformation_schema\b"), 2),
        ("SQL注入", "报错注入", R(@"\b(updatexml|extractvalue|load_file)\s*\("), 2),
        ("SQL注入", "waitfor delay", R(@"\bwaitfor\s+delay\b"), 2),
        ("SQL注入", "or真值", R(@"\bor\s+['""]?\d+['""]?\s*=\s*['""]?\d+"), 2),
        // XSS
        ("XSS", "script标签", R(@"<\s*script\b"), 2),
        ("XSS", "javascript协议", R(@"javascript\s*:"), 2),
        ("XSS", "事件属性", R(@"\bon(error|load|click|focus|mouseover|toggle)\s*="), 2),
        ("XSS", "document.cookie", R(@"document\.cookie"), 2),
        ("XSS", "iframe/object", R(@"<\s*(iframe|object|embed)\b"), 2),
        // 路径遍历
        ("路径遍历", "多级../", R(@"(\.\./){2,}"), 2),
        // 三点穿越须在单级 ../ 之前：.../ 本身含 ../，否则会被单级规则抢先归因
        ("路径遍历", "三点穿越", R(@"\.{3,}/"), 1),
        ("路径遍历", "单级../", R(@"\.\./"), 1),
        ("路径遍历", "编码../", R(@"%2e%2e"), 2),
        ("路径遍历", "敏感文件", R(@"(/etc/(passwd|shadow|hosts)|win\.ini|boot\.ini|/proc/self/environ)"), 2),
        // 命令注入
        ("命令注入", "分隔符命令", R(@"[;|&]\s*(cat|whoami|wget|curl|nc|bash|sh|uname)(\s|$|/)"), 2),
        ("命令注入", "子shell", R(@"\$\([a-z_/]"), 1),
        ("命令注入", "shell路径", R(@"(/bin/(sh|bash)|bash\s+-i)\b"), 2),
        // 文件包含
        ("文件包含", "协议封装", R(@"\b(php|file|data|expect|zip|phar)://"), 2),
        // Log4Shell
        ("Log4j", "jndi注入", R(@"\$\{jndi:"), 2),
        ("Log4j", "大小写绕过", R(@"\$\{(lower|upper):j"), 2),
        // XXE
        ("XXE", "ENTITY声明", R(@"<!entity\b"), 2),
        // SSRF 云元数据
        ("SSRF", "云元数据", R(@"(169\.254\.169\.254|100\.100\.100\.200|/latest/meta-data/|metadata\.google)"), 2),
        // 反序列化
        ("反序列化", "Java序列化头", R(@"rO0AB"), 2),
        ("反序列化", "PHP序列化", R(@"\bO:\d+:"), 1)
    };

    /// <summary>
    /// 检测请求威胁。检出返回首个命中，未检出返回 null。
    /// </summary>
    /// <param name="url">请求地址，含查询字符串。</param>
    /// <param name="body">请求体（仅文本类型，调用方限制大小）。</param>
    /// <param name="userAgent">User-Agent。</param>
    public static WafThreat? Detect(string? url, string? body = null, string? userAgent = null)
    {
        var threat = DetectProtocolAnomaly(url);
        if (threat is not null) return threat;

        var decoded = UrlDecode(url);

        // NemesIIS 特征优先归因：利用路径必含 .aspx 锚点，不提前查会被蜜罐"危险后缀"抢先（见 NemesiisPatterns 注释）
        threat = MatchPatterns(decoded, "Url", NemesiisPatterns);
        if (threat is not null) return threat;

        threat = DetectHoneypot(decoded);
        if (threat is not null) return threat;

        threat = DetectScanner(userAgent);
        if (threat is not null) return threat;

        threat = MatchPatterns(decoded, "Url");
        if (threat is not null) return threat;

        // 双重编码：解码一次后再查一次，覆盖 %252e%252e 之类绕过
        if (!string.Equals(decoded, url, StringComparison.Ordinal))
        {
            var twice = UrlDecode(decoded);
            if (!string.Equals(twice, decoded, StringComparison.Ordinal))
            {
                threat = MatchPatterns(twice, "Url", NemesiisPatterns);
                if (threat is not null) return threat;
                threat = MatchPatterns(twice, "Url");
                if (threat is not null) return threat;
            }
        }

        if (!string.IsNullOrEmpty(body))
        {
            threat = MatchPatterns(body, "Body", NemesiisPatterns);
            if (threat is null) threat = MatchPatterns(body, "Body");
            if (threat is null)
            {
                var bodyDecoded = UrlDecode(body);
                if (!string.Equals(bodyDecoded, body, StringComparison.Ordinal))
                {
                    threat = MatchPatterns(bodyDecoded, "Body", NemesiisPatterns);
                    if (threat is null) threat = MatchPatterns(bodyDecoded, "Body");
                }
            }
            if (threat is not null) return threat;
        }

        return null;
    }

    /// <summary>协议异常：超长地址、空字节、双重编码、控制字符。</summary>
    private static WafThreat? DetectProtocolAnomaly(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        if (url.Length > 2048) return Create("协议异常", "超长URL", "Url", 1, url);
        if (url.Contains("%00", StringComparison.OrdinalIgnoreCase)) return Create("协议异常", "空字节", "Url", 2, url);
        if (url.Contains("%25", StringComparison.OrdinalIgnoreCase)
            && Regex.IsMatch(url, "%25[0-9a-fA-F]{2}", RegexOptions.None, RegexTimeout))
            return Create("协议异常", "双重编码", "Url", 1, url);

        var decoded = UrlDecode(url);
        if (decoded is not null)
        {
            if (decoded.Contains('\0')) return Create("协议异常", "空字节", "Url", 2, url);
            foreach (var c in decoded)
            {
                if (c < ' ' && c != '\t' && c != '\r' && c != '\n')
                    return Create("协议异常", "控制字符", "Url", 1, url);
            }
        }
        return null;
    }

    /// <summary>蜜罐路径：对路径部分（去掉查询串）匹配敏感路径与危险脚本后缀。</summary>
    private static WafThreat? DetectHoneypot(string? decodedUrl)
    {
        if (string.IsNullOrEmpty(decodedUrl)) return null;
        var path = decodedUrl;
        var q = path.IndexOf('?');
        if (q >= 0) path = path[..q];
        if (path.Length == 0) return null;

        var lower = path.ToLowerInvariant();
        foreach (var honeypot in HoneypotPaths)
        {
            if (lower.Contains(honeypot, StringComparison.Ordinal))
                return Create("蜜罐探测", honeypot, "Url", 2, path);
        }
        var match = DangerousExtension.Match(lower);
        if (match.Success) return Create("危险后缀", match.Value, "Url", 2, path);
        return null;
    }

    /// <summary>扫描器指纹检测。</summary>
    private static WafThreat? DetectScanner(string? userAgent)
    {
        if (string.IsNullOrEmpty(userAgent)) return null;
        var lower = userAgent.ToLowerInvariant();
        foreach (var ua in ScannerUas)
        {
            if (lower.Contains(ua, StringComparison.Ordinal))
                return Create("扫描器", ua, "UserAgent", 2, userAgent);
        }
        return null;
    }

    /// <summary>攻击载荷正则匹配。单条正则超时则跳过，绝不让检测拖垮请求。</summary>
    private static WafThreat? MatchPatterns(string? text, string target)
        => MatchPatterns(text, target, AttackPatterns);

    private static WafThreat? MatchPatterns(
        string? text, string target, (string Category, string Pattern, Regex Regex, int Level)[] patterns)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (text.Length > 65536) text = text[..65536];

        foreach (var (category, pattern, regex, level) in patterns)
        {
            Match match;
            try { match = regex.Match(text); }
            catch (RegexMatchTimeoutException) { continue; }
            if (match.Success) return Create(category, pattern, target, level, match.Value);
        }
        return null;
    }

    private static WafThreat Create(string category, string pattern, string target, int level, string? snippet)
        => new()
        {
            Category = category,
            Pattern = pattern,
            Target = target,
            Level = level,
            Snippet = Cut(snippet, 100)
        };

    /// <summary>URL 解码。畸形输入不抛异常，返回原样。</summary>
    private static string? UrlDecode(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (!text.Contains('%') && !text.Contains('+')) return text;
        try { return Uri.UnescapeDataString(text.Replace('+', ' ')); }
        catch { return text; }
    }

    private static string? Cut(string? text, int max)
        => text is not null && text.Length > max ? text[..max] : text;

    private static Regex R(string pattern)
        => new(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);
}
