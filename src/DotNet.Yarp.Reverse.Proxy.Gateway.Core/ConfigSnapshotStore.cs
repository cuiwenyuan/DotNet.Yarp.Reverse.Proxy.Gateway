using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DotNet.Yarp.Reverse.Proxy.Gateway.Core;

/// <summary>一份可回滚的配置快照的元信息。</summary>
public sealed record ConfigSnapshotInfo(
    string Id,
    DateTimeOffset CreatedAtUtc,
    string Sha256,
    long SizeBytes);

/// <summary>一条配置审计记录（JSONL 落盘）。</summary>
public sealed class ConfigAuditEntry
{
    [JsonPropertyName("at")]
    public string TimestampUtc { get; set; } = "";

    [JsonPropertyName("action")]
    public string Action { get; set; } = "";

    [JsonPropertyName("trigger")]
    public string Trigger { get; set; } = "";

    [JsonPropertyName("actor")]
    public string Actor { get; set; } = "";

    [JsonPropertyName("from")]
    public string? FromSha { get; set; }

    [JsonPropertyName("to")]
    public string? ToSha { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("diff")]
    public string[] Diff { get; set; } = Array.Empty<string>();
}

/// <summary>
/// 配置快照 / 回滚审计存储（纯 BCL，零 NuGet 依赖）。
///
/// 核心原则：**快照只能保存"上一次真正生效过的配置"**。
/// 文件监听触发时磁盘上已经是新内容，若直接拷贝文件会把未经校验的版本留下，
/// 回滚就会落到坏配置上。因此这里在内存中维护 _currentContent：
/// - 启动时用磁盘内容初始化（已通过启动校验）；
/// - 只有热重载闸门通过且成功应用后，才由 RecordChange 提交上一版快照 + 审计；
/// - 校验被拦截时只记一条 blocked 审计，不动快照。
///
/// 容量有硬上限（快照数 / 审计行数 / 单条 diff 行数），避免无界增长。
/// 所有文件访问串行化，且与 GatewayHotReload 的 _gate 无锁耦合（本类自带锁）。
/// </summary>
public sealed class ConfigSnapshotStore
{
    private const string SnapshotPrefix = "snap-";
    private const string SnapshotSuffix = ".json";
    private const string AuditFileName = "audit.jsonl";
    private const int ShaDisplayLength = 16;

    private static readonly JsonSerializerOptions AuditJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly object _gate = new();
    private readonly string _configPath;
    private readonly ConfigAuditOptions _options;
    private readonly string _directory;
    private string _currentContent = "";
    private string _currentSha = "";
    private int _auditLineCount = -1;

    public string Directory => _directory;
    public bool Enabled => _options.Enabled;

    public ConfigSnapshotStore(string configPath, ConfigAuditOptions? options = null)
    {
        _configPath = configPath ?? throw new ArgumentNullException(nameof(configPath));
        _options = options ?? new ConfigAuditOptions();

        var configDir = Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? AppContext.BaseDirectory;
        var configured = string.IsNullOrWhiteSpace(_options.Directory) ? null : _options.Directory!;
        _directory = configured is null
            ? Path.Combine(configDir, ".gateway-snapshots")
            : (Path.IsPathRooted(configured) ? configured : Path.Combine(configDir, configured));
    }

    /// <summary>用启动时的配置初始化"当前生效版本"，并留一份基线快照。</summary>
    public void Initialize(string startupContent)
    {
        lock (_gate)
        {
            _currentContent = startupContent;
            _currentSha = Sha(startupContent);
            if (_options.Enabled) WriteSnapshot(startupContent, _currentSha, "startup");
        }
    }

    /// <summary>
    /// 成功应用新配置后调用：归档上一版、记录 diff 审计、提交新版为当前生效版本。
    /// 返回归档的快照 Id（无变化或关闭时返回 null）。
    /// </summary>
    public string? RecordChange(string newContent, string trigger, string actor)
    {
        var nextSha = Sha(newContent);
        lock (_gate)
        {
            if (string.Equals(nextSha, _currentSha, StringComparison.Ordinal)) return null;
            if (!_options.Enabled)
            {
                _currentContent = newContent;
                _currentSha = nextSha;
                return null;
            }

            var diff = BuildDiff(_currentContent, newContent);
            var id = WriteSnapshot(_currentContent, _currentSha, trigger);
            AppendAudit(new ConfigAuditEntry
            {
                TimestampUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                Action = "reload",
                Trigger = trigger ?? "unknown",
                Actor = string.IsNullOrWhiteSpace(actor) ? "unknown" : actor,
                FromSha = _currentSha,
                ToSha = nextSha,
                Diff = diff
            });

            _currentContent = newContent;
            _currentSha = nextSha;
            return id;
        }
    }

    /// <summary>校验闸门拦截或应用异常时调用：只记审计，不产生快照。</summary>
    public void RecordBlocked(string trigger, string actor, string reason, string? candidateSha = null)
    {
        if (!_options.Enabled) return;
        lock (_gate)
        {
            AppendAudit(new ConfigAuditEntry
            {
                TimestampUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                Action = "blocked",
                Trigger = trigger ?? "unknown",
                Actor = string.IsNullOrWhiteSpace(actor) ? "unknown" : actor,
                FromSha = _currentSha,
                ToSha = candidateSha,
                Message = Truncate(reason, 512)
            });
        }
    }

    /// <summary>回滚成功后补记一条审计（快照写入由调用方负责）。</summary>
    public void RecordRollback(string snapshotId, string actor, string diffMessage)
    {
        if (!_options.Enabled) return;
        lock (_gate)
        {
            AppendAudit(new ConfigAuditEntry
            {
                TimestampUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                Action = "rollback",
                Trigger = "rollback",
                Actor = string.IsNullOrWhiteSpace(actor) ? "unknown" : actor,
                FromSha = _currentSha,
                ToSha = TryParseSha(snapshotId),
                Message = Truncate(diffMessage, 512)
            });
        }
    }

    /// <summary>列出全部快照（按时间倒序），仅含元信息，不含配置正文。</summary>
    public IReadOnlyList<ConfigSnapshotInfo> ListSnapshots()
    {
        if (!_options.Enabled) return Array.Empty<ConfigSnapshotInfo>();
        lock (_gate)
        {
            var result = new List<ConfigSnapshotInfo>();
            try
            {
                if (!System.IO.Directory.Exists(_directory)) return result;
                foreach (var file in System.IO.Directory.EnumerateFiles(_directory, SnapshotPrefix + "*" + SnapshotSuffix))
                {
                    var name = Path.GetFileName(file);
                    if (!TryParseSnapshotName(name, out var created, out var sha)) continue;
                    result.Add(new ConfigSnapshotInfo(name, created, sha, new FileInfo(file).Length));
                }
            }
            catch (Exception ex)
            {
                GatewayLogger.Warn($"枚举配置快照失败：{ex.Message}");
            }
            return result.OrderByDescending(s => s.CreatedAtUtc).ToList();
        }
    }

    /// <summary>读取指定快照的配置正文，并校验文件名中的 SHA 与内容一致（防篡改/误用）。</summary>
    public bool TryReadSnapshot(string id, out string content, out string? error)
    {
        content = "";
        error = null;
        if (!_options.Enabled)
        {
            error = "配置审计未启用";
            return false;
        }

        // 只接受本目录内的合法快照文件名，杜绝 ../ 路径穿越。
        if (string.IsNullOrWhiteSpace(id) || Path.GetFileName(id) != id
            || !id.StartsWith(SnapshotPrefix, StringComparison.Ordinal)
            || !id.EndsWith(SnapshotSuffix, StringComparison.Ordinal))
        {
            error = "非法的快照 Id";
            return false;
        }

        lock (_gate)
        {
            try
            {
                var full = Path.Combine(_directory, id);
                if (!File.Exists(full))
                {
                    error = "快照不存在";
                    return false;
                }
                var text = File.ReadAllText(full);
                var actual = Sha(text);
                // 文件名只存 SHA 前 16 位，比较时也必须取前 16 位（完整 64 位永远不相等）。
                if (!TryParseSnapshotName(id, out _, out var expected)
                    || actual.Length < ShaDisplayLength
                    || !string.Equals(actual.Substring(0, ShaDisplayLength), expected, StringComparison.OrdinalIgnoreCase))
                {
                    error = "快照内容校验失败（SHA 不匹配），已拒绝回滚";
                    return false;
                }
                content = text;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }

    /// <summary>读取最近的审计记录（倒序），用于管理端点展示。</summary>
    public IReadOnlyList<ConfigAuditEntry> ReadAudit(int take)
    {
        if (!_options.Enabled) return Array.Empty<ConfigAuditEntry>();
        var keep = Math.Max(1, _options.MaxAuditEntries);
        var limit = Math.Clamp(take, 1, Math.Min(200, keep));
        lock (_gate)
        {
            try
            {
                var path = Path.Combine(_directory, AuditFileName);
                if (!File.Exists(path)) return Array.Empty<ConfigAuditEntry>();
                var result = new List<ConfigAuditEntry>();
                foreach (var line in File.ReadLines(path))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var entry = JsonSerializer.Deserialize<ConfigAuditEntry>(line, AuditJsonOptions);
                        if (entry is not null) result.Add(entry);
                    }
                    catch (JsonException) { /* 单行损坏不影响其余审计 */ }
                }
                return result.AsEnumerable().Reverse().Take(limit).ToList();
            }
            catch (Exception ex)
            {
                GatewayLogger.Warn($"读取配置审计失败：{ex.Message}");
                return Array.Empty<ConfigAuditEntry>();
            }
        }
    }

    /// <summary>回滚时把候选内容写到临时文件（调用方负责校验后再原子替换）。</summary>
    public string WriteCandidate(string content)
    {
        lock (_gate)
        {
            System.IO.Directory.CreateDirectory(_directory);
            var temp = Path.Combine(_directory, "candidate-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(temp, content, new UTF8Encoding(false));
            return temp;
        }
    }

    public void DeleteCandidate(string path)
    {
        try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); }
        catch { /* 清理失败不影响回滚结果 */ }
    }

    private string WriteSnapshot(string content, string sha, string trigger)
    {
        System.IO.Directory.CreateDirectory(_directory);
        var id = "snap-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfffffff", CultureInfo.InvariantCulture)
            + "-" + sha.Substring(0, ShaDisplayLength) + SnapshotSuffix;
        var full = Path.Combine(_directory, id);
        File.WriteAllText(full, content, new UTF8Encoding(false));

        // 容量硬上限：只保留最近 N 份，避免无界增长（与 path-label 治理同一纪律）。
        try
        {
            var files = System.IO.Directory
                .EnumerateFiles(_directory, SnapshotPrefix + "*" + SnapshotSuffix)
                .OrderByDescending(f => f, StringComparer.Ordinal)
                .Skip(Math.Max(1, _options.MaxSnapshots))
                .ToList();
            foreach (var old in files)
            {
                try { File.Delete(old); }
                catch (Exception ex) { GatewayLogger.Warn($"清理旧快照失败：{ex.Message}"); }
            }
        }
        catch (Exception ex)
        {
            GatewayLogger.Warn($"清理快照目录失败：{ex.Message}");
        }
        return id;
    }

    /// <summary>
    /// 审计追加：直接追加一行（O(1)），仅在超过 MaxAuditEntries 时做一次原子整理。
    /// 旧实现每次都把整个 audit.jsonl 读进内存再全量重写，O(n²) I/O 且崩溃时可能丢全部审计。
    /// </summary>
    private void AppendAudit(ConfigAuditEntry entry)
    {
        try
        {
            System.IO.Directory.CreateDirectory(_directory);
            var path = Path.Combine(_directory, AuditFileName);
            var line = JsonSerializer.Serialize(entry, AuditJsonOptions);
            var keep = Math.Max(1, _options.MaxAuditEntries);

            if (_auditLineCount < 0)
            {
                _auditLineCount = 0;
                if (File.Exists(path))
                {
                    foreach (var existing in File.ReadLines(path))
                    {
                        if (!string.IsNullOrWhiteSpace(existing)) _auditLineCount++;
                    }
                }
            }

            using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
            using (var writer = new StreamWriter(fs, Utf8NoBom))
            {
                writer.WriteLine(line);
            }
            _auditLineCount++;

            // 逻辑上限由 ReadAudit 保证；物理文件允许少量余量（批量整理，避免到上限后每追加一行就全量重写）。
            var compactAt = keep + Math.Max(8, keep / 4);
            if (_auditLineCount > compactAt)
            {
                var lines = new List<string>(_auditLineCount);
                foreach (var existing in File.ReadLines(path))
                {
                    if (!string.IsNullOrWhiteSpace(existing)) lines.Add(existing);
                }
                var skip = lines.Count - keep;
                var tail = skip > 0 ? lines.Skip(skip) : lines;
                var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var writer = new StreamWriter(fs, Utf8NoBom))
                    {
                        foreach (var item in tail) writer.WriteLine(item);
                    }
                    File.Move(temp, path, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 清理失败不影响审计 */ }
                }
                _auditLineCount = keep;
            }
        }
        catch (Exception ex)
        {
            GatewayLogger.Warn($"写入配置审计失败：{ex.Message}");
        }
    }

    private string[] BuildDiff(string oldContent, string newContent)
    {
        try
        {
            var diff = GatewayConfigDiff.Compare(oldContent, newContent);
            if (diff.Error is not null) return new[] { "diff error: " + diff.Error };
            var limit = Math.Max(1, _options.MaxDiffLines);
            return diff.Lines.Count <= limit
                ? diff.Lines.ToArray()
                : diff.Lines.Take(limit).Append($"... (共 {diff.Lines.Count} 行变更，已截断)").ToArray();
        }
        catch (Exception ex)
        {
            return new[] { "diff failed: " + ex.Message };
        }
    }

    private static string Sha(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static string? TryParseSha(string id)
        => TryParseSnapshotName(id, out _, out var sha) ? sha : null;

    private static bool TryParseSnapshotName(string name, out DateTimeOffset created, out string sha)
    {
        created = default;
        sha = "";
        if (!name.StartsWith(SnapshotPrefix, StringComparison.Ordinal)
            || !name.EndsWith(SnapshotSuffix, StringComparison.Ordinal)) return false;
        var stem = name.Substring(SnapshotPrefix.Length,
            name.Length - SnapshotPrefix.Length - SnapshotSuffix.Length);
        var dash = stem.LastIndexOf('-');
        if (dash <= 0 || dash == stem.Length - 1) return false;
        var timePart = stem.Substring(0, dash);
        sha = stem.Substring(dash + 1);
        if (sha.Length != ShaDisplayLength) return false;
        return DateTimeOffset.TryParseExact(timePart, "yyyyMMddHHmmssfffffff",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out created);
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= max ? text : text.Substring(0, max) + "...";
    }
}
