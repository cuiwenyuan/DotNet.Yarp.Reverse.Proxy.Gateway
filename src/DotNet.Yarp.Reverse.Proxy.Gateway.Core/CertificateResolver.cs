using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>
/// 证书解析：把配置里的 <see cref="CertificateReference"/> 变成可用的 <see cref="X509Certificate2"/>。
/// 纯 BCL（System.Security.Cryptography.X509Certificates），零第三方 NuGet，也不依赖 ASP.NET Core。
///
/// 查找顺序（对应评估报告里的「证书存储优先、pfx 兜底」）：
///   1) 配了 Subject/Thumbprint → 查证书存储；
///   2) 存储没找到（或没配）→ 用 PfxPath 从文件加载；
///   3) 都没有 → 抛出可读错误，启动直接失败（而不是 443 静默不监听）。
/// </summary>
public static class CertificateResolver
{
    /// <summary>
    /// 解析证书。失败时抛出 <see cref="InvalidOperationException"/>，消息里包含尝试过的来源与实际原因。
    /// </summary>
    /// <param name="reference">证书引用配置。</param>
    /// <param name="baseDirectory">pfx 相对路径的基准目录（通常是 appsettings.json 所在目录）。</param>
    /// <param name="log">可选日志回调（用于报告"存储未命中、已回退到 pfx"这类降级事实）。</param>
    public static X509Certificate2 Resolve(CertificateReference reference, string? baseDirectory = null, Action<string>? log = null)
    {
        if (reference is null || reference.IsEmpty)
        {
            throw new InvalidOperationException(
                "Certificate reference is empty: configure either Subject/Thumbprint (certificate store) or PfxPath (file).");
        }

        var errors = new List<string>();
        var hasStoreQuery = !String.IsNullOrWhiteSpace(reference.Subject) || !String.IsNullOrWhiteSpace(reference.Thumbprint);
        var hasPfx = !String.IsNullOrWhiteSpace(reference.PfxPath);
        X509Certificate2? loaded = null;

        if (hasStoreQuery)
        {
            try
            {
                loaded = FindInStore(reference, log);
            }
            catch (Exception ex)
            {
                errors.Add("store: " + ex.Message);
                if (!hasPfx)
                {
                    // 没有兜底来源时不要吞掉异常：启动失败比"配了 TLS 结果没监听"好得多。
                    throw new InvalidOperationException(
                        $"Failed to load certificate from store ({reference}): {ex.Message}", ex);
                }
                log?.Invoke($"证书存储未命中，回退到 pfx 文件：{ex.Message}");
            }
        }

        if (loaded is null && hasPfx)
        {
            try
            {
                loaded = LoadFromFile(reference, baseDirectory, log);
            }
            catch (Exception ex)
            {
                errors.Add("file: " + ex.Message);
            }
        }

        if (loaded is null)
            throw new InvalidOperationException("Unable to load certificate (" + String.Join("; ", errors) + ")");

        // 最后一道闸门：私钥"存在"不等于"能用"。
        // 证书以不含 PersistKeySet 的方式导入、或服务账户对私钥文件没有读权限时，
        // HasPrivateKey 仍然为 true，但握手会直接被中止（客户端只看到 EOF），
        // 而 Kestrel 默认日志级别下未必留下可读的原因。在这里提前暴露。
        EnsurePrivateKeyUsable(loaded);
        return loaded;
    }

    /// <summary>验证私钥能否真正打开；不能打开则抛出带排查方向的异常。</summary>
    private static void EnsurePrivateKeyUsable(X509Certificate2 cert)
    {
        try
        {
            using var rsa = cert.GetRSAPrivateKey();
            if (rsa is not null)
            {
                _ = rsa.KeySize; // 触发一次真实访问，部分提供程序在取属性时才报错
                return;
            }

            using var ecdsa = cert.GetECDsaPrivateKey();
            if (ecdsa is not null)
            {
                _ = ecdsa.KeySize;
                return;
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"certificate '{cert.Subject}' has a private key that cannot be opened: {ex.Message}. " +
                "Re-import it with the key persisted (certlm.msc -> Import with private key, or certutil -importPFX), " +
                "and grant the service account read access to the key (certlm.msc -> All Tasks -> Manage Private Keys).", ex);
        }

        throw new InvalidOperationException(
            $"certificate '{cert.Subject}' exposes no usable private key (RSA/ECDSA). " +
            "Make sure the certificate was imported together with its private key.");
    }

    /// <summary>解析并返回是否成功（不抛异常），供预检使用。</summary>
    public static bool TryResolve(CertificateReference reference, string? baseDirectory, out X509Certificate2? certificate, out string? error)
    {
        try
        {
            certificate = Resolve(reference, baseDirectory);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            certificate = null;
            error = ex.Message;
            return false;
        }
    }

    // ------------------------------------------------------------------ 证书存储

    private static X509Certificate2 FindInStore(CertificateReference reference, Action<string>? log)
    {
        if (!Enum.TryParse<StoreName>(reference.StoreName, ignoreCase: true, out var storeName))
            throw new InvalidOperationException($"Unknown StoreName '{reference.StoreName}' (expected My/Root/CA/TrustedPeople/...)");

        if (!Enum.TryParse<StoreLocation>(reference.StoreLocation, ignoreCase: true, out var location))
            throw new InvalidOperationException($"Unknown StoreLocation '{reference.StoreLocation}' (expected LocalMachine or CurrentUser)");

        var thumbprint = NormalizeThumbprint(reference.Thumbprint);

        using var store = new X509Store(storeName, location);
        // 只读打开：预检与服务启动都不应该对证书存储产生写副作用。
        store.Open(OpenFlags.ReadOnly);

        var matches = new List<X509Certificate2>();
        foreach (var cert in store.Certificates)
        {
            if (thumbprint.Length > 0)
            {
                if (NormalizeThumbprint(cert.Thumbprint).Equals(thumbprint, StringComparison.OrdinalIgnoreCase))
                    matches.Add(cert);
            }
            else if (MatchesSubject(cert, reference.Subject))
            {
                matches.Add(cert);
            }
        }

        if (matches.Count == 0)
        {
            var condition = thumbprint.Length > 0 ? $"thumbprint={thumbprint}" : $"subject={reference.Subject}";
            throw new InvalidOperationException($"no certificate found in {location}/{storeName} with {condition}");
        }

        // 多张命中时（轮换期常见）：优先有私钥的、其次到期时间最晚的。
        // 与 nginx 不同，这里不做"第一张"这种随机选择——证书轮换撞上随机选会偶发握手失败。
        var chosen = matches
            .OrderByDescending(c => c.HasPrivateKey)
            .ThenByDescending(c => c.NotAfter)
            .First();

        if (!chosen.HasPrivateKey)
        {
            throw new InvalidOperationException(
                $"certificate '{chosen.Subject}' in {location}/{storeName} has no private key " +
                "(make sure the certificate was imported with its key, e.g. certlm.msc -> Import with private key)");
        }

        if (matches.Count > 1)
            log?.Invoke($"证书存储命中 {matches.Count} 张，已选择私钥可用且到期最晚的一张：{Describe(chosen)}");

        return chosen;
    }

    /// <summary>主题匹配：既接受完整 DN（含 '='），也接受裸主机名（按 CN 与 SAN 首选 DNS 匹配）。</summary>
    private static bool MatchesSubject(X509Certificate2 cert, string subject)
    {
        var target = (subject ?? String.Empty).Trim();
        if (target.Length == 0) return false;

        if (target.Contains('='))
        {
            var dn = NormalizeDn(cert.SubjectName?.Name);
            if (dn.Length > 0 && dn.Equals(NormalizeDn(target), StringComparison.OrdinalIgnoreCase)) return true;

            // 允许只写单属性片段（最常见的是 CN=xxx）。
            if (target.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
            {
                var cn = cert.GetNameInfo(X509NameType.SimpleName, forIssuer: false) ?? String.Empty;
                return cn.Equals(target.Substring(3).Trim(), StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        // 裸主机名：先比 CN，再比 SAN 里的首个 DNS 名（GetNameInfo 会优先返回 SAN）。
        var simple = cert.GetNameInfo(X509NameType.SimpleName, forIssuer: false) ?? String.Empty;
        if (simple.Equals(target, StringComparison.OrdinalIgnoreCase)) return true;

        var dns = cert.GetNameInfo(X509NameType.DnsName, forIssuer: false) ?? String.Empty;
        return dns.Equals(target, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeDn(string? dn) =>
        (dn ?? String.Empty).Replace(" ", String.Empty).Trim().ToLowerInvariant();

    private static string NormalizeThumbprint(string? thumbprint)
    {
        if (String.IsNullOrWhiteSpace(thumbprint)) return String.Empty;
        // 指纹常被复制成带空格/小写的形式，统一成大写无分隔符再比较。
        var chars = thumbprint.Where(Uri.IsHexDigit).ToArray();
        return new string(chars).ToUpperInvariant();
    }

    // ------------------------------------------------------------------ pfx 文件

    private static X509Certificate2 LoadFromFile(CertificateReference reference, string? baseDirectory, Action<string>? log)
    {
        var path = reference.PfxPath.Trim();
        if (!Path.IsPathRooted(path) && !String.IsNullOrWhiteSpace(baseDirectory))
            path = Path.Combine(baseDirectory, path);
        path = Path.GetFullPath(path);

        if (!File.Exists(path))
            throw new FileNotFoundException($"pfx file not found: {path}");

        var password = ExpandEnvironment(reference.PfxPassword);

        X509Certificate2 cert;
        try
        {
            // 不指定 X509KeyStorageFlags.MachineKeySet：默认把私钥导入"当前账户"的密钥容器，
            // 任何账户（含 LocalSystem/NetworkService/普通用户）都能成功导入，不需要管理员权限，
            // 且私钥只对该账户可见（机器级容器反而更宽）。
            // 代价：换服务账户后私钥不可见，需要重新导入或改用证书存储——已写入部署文档。
            cert = LoadPfx(path, password);
        }
        catch (CryptographicException ex)
        {
            throw new CryptographicException(
                $"failed to load pfx '{path}': {ex.Message} " +
                "(wrong password, corrupted file, or the file is not a PKCS#12 bundle)", ex);
        }

        if (!cert.HasPrivateKey)
            throw new InvalidOperationException($"pfx '{path}' does not contain a private key");

        log?.Invoke($"已从文件加载证书：{Describe(cert)}（{path}）");
        return cert;
    }

    private static X509Certificate2 LoadPfx(string path, string password)
    {
        // .NET 9+ 把 X509Certificate2 的构造函数标记为过时（SYSLIB0057），替代品 X509CertificateLoader
        // 在 net6/net8 上不存在。项目铁律是"代码零条件编译"，所以这里用 pragma 局部静音，
        // 而不是 #if NET9_0_OR_GREATER 引出一条只在部分 TFM 存在的代码路径。
#pragma warning disable SYSLIB0057
        return new X509Certificate2(path, password);
#pragma warning restore SYSLIB0057
    }

    /// <summary>
    /// 展开 <c>${ENV_NAME}</c> 形式的环境变量引用。
    /// 整串引用且变量缺失时直接报错——"空口令"和"没配口令"在 pfx 上会产生完全一样的
    /// "password incorrect" 报错，提前说清楚能省掉一轮排查。
    /// </summary>
    internal static string ExpandEnvironment(string? value)
    {
        if (String.IsNullOrEmpty(value)) return String.Empty;
        if (!value.Contains("${", StringComparison.Ordinal)) return value;

        var whole = Regex.Match(value, @"^\$\{([A-Za-z_][A-Za-z0-9_]*)\}$");
        if (whole.Success)
        {
            var name = whole.Groups[1].Value;
            var resolved = Environment.GetEnvironmentVariable(name);
            if (resolved is null)
                throw new InvalidOperationException($"environment variable '{name}' is not set (referenced by PfxPassword)");
            return resolved;
        }

        return Regex.Replace(value, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}",
            m => Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? String.Empty);
    }

    // ------------------------------------------------------------------ 日志与检查

    /// <summary>证书摘要（主题 + 指纹前 16 位 + 有效期），用于启动日志；不含任何私密信息。</summary>
    public static string Describe(X509Certificate2 cert)
    {
        var thumb = cert.Thumbprint ?? String.Empty;
        var shortThumb = thumb.Length > 16 ? thumb.Substring(0, 16) + "…" : thumb;
        return $"{cert.Subject} [{shortThumb}] {cert.NotBefore:yyyy-MM-dd}~{cert.NotAfter:yyyy-MM-dd}";
    }

    /// <summary>证书是否已过期（过期不阻断启动——与 nginx 一致，由客户端决定是否拒绝；但要显式告警）。</summary>
    public static bool IsExpired(X509Certificate2 cert, DateTime? utcNow = null) =>
        cert.NotAfter.ToUniversalTime() < (utcNow ?? DateTime.UtcNow);

    /// <summary>证书是否尚未生效（系统时钟偏差或证书签发时间异常时出现）。</summary>
    public static bool IsNotYetValid(X509Certificate2 cert, DateTime? utcNow = null) =>
        cert.NotBefore.ToUniversalTime() > (utcNow ?? DateTime.UtcNow);
}
