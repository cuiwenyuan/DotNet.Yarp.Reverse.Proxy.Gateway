using Microsoft.Extensions.Configuration;
using System.Text;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Hosting;

/// <summary>
/// 受校验闸门保护的 ReverseProxy 配置源（YARP LoadFromConfig 专用）。
///
/// 背景：YARP LoadFromConfig(builder.Configuration...) 会跟随 appsettings.json 的
/// reloadOnChange 自行热加载；这绕过了 GatewayHotReload 的校验闸门——非法 JSON/非法路由
/// 会直接生效或抛错，而 Gateway 段却"保留旧配置"，两条路径各说各话。
///
/// 做法：启动时把 builder.Configuration 的 ReverseProxy 段复制到独立的内存配置根
/// （自身不订阅文件），YARP 订阅这一份；只有 GatewayHotReload 校验通过后，
/// 才由宿主回调 <see cref="ApplyJson"/> 原子替换内容并触发变更令牌。
/// </summary>
internal sealed class GatedReverseProxyConfiguration
{
    private readonly object _gate = new();
    private readonly ReloadableProvider _provider;
    private readonly ConfigurationRoot _root;

    public GatedReverseProxyConfiguration(IConfiguration startupConfiguration)
    {
        _provider = new ReloadableProvider();
        _provider.Replace(Flatten(startupConfiguration.GetSection("ReverseProxy")));
        _root = new ConfigurationRoot(new IConfigurationProvider[] { _provider });
    }

    /// <summary>交给 YARP LoadFromConfig 的配置节。</summary>
    public IConfigurationSection Section => _root.GetSection("ReverseProxy");

    /// <summary>校验通过的新配置内容：替换 ReverseProxy 段并通知 YARP 重新加载。</summary>
    public void ApplyJson(string json)
    {
        var parsed = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
            .Build();
        var next = Flatten(parsed.GetSection("ReverseProxy"));
        lock (_gate)
        {
            _provider.Replace(next);
            _root.Reload();
        }
    }

    private static Dictionary<string, string?> Flatten(IConfigurationSection section)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in section.AsEnumerable())
        {
            if (kv.Value is null) continue;
            map[kv.Key] = kv.Value;
        }
        return map;
    }

    /// <summary>可原子替换整份键值表的配置 provider（不碰磁盘，不自行重载）。</summary>
    private sealed class ReloadableProvider : ConfigurationProvider
    {
        private volatile Dictionary<string, string?> _values =
            new(StringComparer.OrdinalIgnoreCase);

        public void Replace(Dictionary<string, string?> values) => _values = values;

        public override bool TryGet(string key, out string? value)
            => _values.TryGetValue(key, out value);

        public override void Set(string key, string? value)
        {
            var copy = new Dictionary<string, string?>(_values, StringComparer.OrdinalIgnoreCase)
            {
                [key] = value
            };
            _values = copy;
        }

        public override void Load()
        {
            // 内容由 Replace 注入，Load 本身不再读源；ConfigurationRoot.Reload 会继续 RaiseChanged。
        }

        public override IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath)
        {
            var values = _values;
            var prefix = string.IsNullOrEmpty(parentPath)
                ? string.Empty
                : parentPath + ConfigurationPath.KeyDelimiter;
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in values.Keys)
            {
                if (prefix.Length > 0 && !key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (key.Length <= prefix.Length) continue;
                var rest = key.Substring(prefix.Length);
                var sep = rest.IndexOf(ConfigurationPath.KeyDelimiter, StringComparison.Ordinal);
                keys.Add(sep >= 0 ? rest.Substring(0, sep) : rest);
            }
            foreach (var earlier in earlierKeys) keys.Add(earlier);
            var result = new List<string>(keys);
            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }
    }
}
