using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CursorAccountSwitcher.Models;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// Codex 与 Antigravity 的配置同步（MCP / Skills / Rules / AGENTS.md）。
///
/// 采用与 Cursor SettingsSync 相同的安全策略：
///   - 哈希保护：记录每个同步文件的 SHA-256；目标被本账号单独改过则跳过，绝不覆盖用户修改；
///   - 快速路径：优先比对文件大小与修改时间，未变化直接跳过（0 字节读取、不重复算 SHA-256）；
///   - 过滤大体积与虚拟环境目录（.venv* / venv* / node_modules / .git / __pycache__ / *.egg-info 等）
///     以及二进制/压缩包与超过 2 MB 的文件，避免把 Python 虚拟环境拷贝到副账号拖慢启动；
///   - 哈希账本独立存放在各副账号自己的 tool-config-hashes.json，不撑大 accounts.json；
///   - 白名单路径：绝不触碰 auth.json、jetski-standalone-oauth-token、config.json（sidecar 绑定）
///     与 permissionGrants（项目命令授权）。
///   - Codex 的 config.toml 只追加目标里没有的 [mcp_servers*] 段落和顶层模型偏好。
/// </summary>
public static class ToolConfigSync
{
    public sealed record SyncResult(
        int SyncedFiles,
        int AddedConfigSections,
        int Skipped,
        int Failed)
    {
        public bool Changed => SyncedFiles > 0 || AddedConfigSections > 0;
    }

    private const string HashLedgerFileName = "tool-config-hashes.json";
    private const long MaxSyncFileBytes = 2L * 1024 * 1024; // 2 MB

    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly Regex TableHeader = new(@"^\s*\[(?<name>[^\]]+)\]\s*(?:#.*)?$", RegexOptions.Compiled);
    private static readonly Regex TopKeyLine = new(@"^\s*(?<key>model|model_reasoning_effort|personality)\s*=", RegexOptions.Compiled);

    private static readonly HashSet<string> ExcludedDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", "__pycache__", ".pytest_cache", ".mypy_cache", ".ruff_cache",
        ".cache", ".tox", ".nox", ".idea", ".vscode", "dist", "build", "target", "bin", "obj",
        "out", "coverage", "htmlcov", "logs", "tmp", "temp", "site-packages",
    };

    private static readonly HashSet<string> ExcludedFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tmp", ".pyc", ".pyo", ".pyd", ".exe", ".dll", ".so", ".dylib", ".whl",
        ".zip", ".tar", ".gz", ".7z", ".rar", ".mp4", ".mov", ".avi", ".pdb",
        ".lib", ".obj", ".o", ".a", ".db", ".sqlite", ".sqlite3", ".log",
    };

    internal static bool IsExcludedDir(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        if (ExcludedDirNames.Contains(name)) return true;
        if (name.StartsWith(".venv", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.StartsWith("venv", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".egg-info", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".dist-info", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static bool IsExcludedFile(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return !string.IsNullOrEmpty(ext) && ExcludedFileExtensions.Contains(ext);
    }

    /// <summary>清理旧版写入 accounts.json 的 codex:/ag: 技能哈希，保持 accounts.json 轻量。</summary>
    public static bool PruneLegacyHashes(IEnumerable<AccountProfile> profiles)
    {
        var changed = false;
        foreach (var profile in profiles)
        {
            if (profile.SyncedHashes.Count == 0) continue;
            var legacyKeys = profile.SyncedHashes.Keys
                .Where(k => k.StartsWith("codex:", StringComparison.OrdinalIgnoreCase)
                            || k.StartsWith("ag:", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (legacyKeys.Count == 0) continue;

            // 把仍有价值（非排除目录）的旧哈希迁移到各账号独立账本里，再从 accounts.json 移除。
            var ledgerPath = LedgerPathFor(profile);
            if (!string.IsNullOrWhiteSpace(ledgerPath))
            {
                var ledger = LoadLedger(ledgerPath);
                var migrated = false;
                foreach (var key in legacyKeys)
                {
                    if (!IsExcludedHashKey(key) && !ledger.ContainsKey(key))
                    {
                        ledger[key] = profile.SyncedHashes[key];
                        migrated = true;
                    }
                }

                if (migrated)
                {
                    SaveLedger(ledgerPath, ledger);
                }
            }

            foreach (var key in legacyKeys)
            {
                profile.SyncedHashes.Remove(key);
            }

            changed = true;
        }

        return changed;
    }

    private static bool IsExcludedHashKey(string key)
    {
        var colon = key.IndexOf(':');
        var rel = colon >= 0 ? key[(colon + 1)..] : key;
        var parts = rel.Split('/', '\\');
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (IsExcludedDir(parts[i])) return true;
        }

        return parts.Length > 0 && IsExcludedFile(parts[^1]);
    }

    private static string? LedgerPathFor(AccountProfile profile)
    {
        if (profile.IsMain) return null;
        return profile.App switch
        {
            AppKind.Codex when !string.IsNullOrWhiteSpace(profile.DataDir) =>
                Path.Combine(Path.GetFullPath(profile.DataDir), HashLedgerFileName),
            AppKind.Antigravity when !string.IsNullOrWhiteSpace(profile.HomeDir) =>
                Path.Combine(Path.GetFullPath(profile.HomeDir!), HashLedgerFileName),
            _ => null,
        };
    }

    private static Dictionary<string, string> LoadLedger(string path)
    {
        try
        {
            if (!File.Exists(path)) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var json = File.ReadAllText(path);
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return dict is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(dict, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void SaveLedger(string path, Dictionary<string, string> ledger)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(ledger), Utf8NoBom);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
        }
    }

    /// <summary>从主账号把 MCP / Skills / 规则同步到目标副账号。调用方负责确认副账号未在运行。</summary>
    public static SyncResult SyncFromMain(AccountProfile profile)
    {
        if (profile.IsMain)
        {
            return new SyncResult(0, 0, 0, 0);
        }

        var ledgerPath = LedgerPathFor(profile);
        var ledger = ledgerPath is not null
            ? LoadLedger(ledgerPath)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var beforeCount = ledger.Count;

        var result = profile.App switch
        {
            AppKind.Codex => SyncCodex(CodexShare.MainHome, profile.DataDir, ledger),
            AppKind.Antigravity when !string.IsNullOrWhiteSpace(profile.HomeDir) =>
                SyncAntigravity(
                    Path.Combine(SessionShare.UserProfile, ".gemini"),
                    Path.Combine(Path.GetFullPath(profile.HomeDir!), ".gemini"),
                    ledger),
            _ => new SyncResult(0, 0, 0, 0),
        };

        if (ledgerPath is not null && (result.SyncedFiles > 0 || ledger.Count != beforeCount))
        {
            SaveLedger(ledgerPath, ledger);
        }

        return result;
    }

    public static string FormatSummary(SyncResult r)
    {
        var parts = new List<string>();
        if (r.SyncedFiles > 0) parts.Add($"同步了 {r.SyncedFiles} 个技能/规则/MCP 文件");
        if (r.AddedConfigSections > 0) parts.Add($"补充 {r.AddedConfigSections} 项 config.toml MCP/模型配置");
        if (r.Skipped > 0) parts.Add($"保留 {r.Skipped} 个本账号已修改文件");
        if (r.Failed > 0) parts.Add($"{r.Failed} 项失败");

        return parts.Count > 0 ? string.Join("，", parts) : "MCP / Skills / 规则配置已是最新。";
    }

    // ------------------------------------------------------------------ Codex

    public static SyncResult SyncCodex(
        string mainHome,
        string targetHome,
        IDictionary<string, string> syncedHashes)
    {
        if (ShareLinks.PathsEqual(mainHome, targetHome) || !Directory.Exists(mainHome))
        {
            return new SyncResult(0, 0, 0, 0);
        }

        Directory.CreateDirectory(targetHome);
        int synced = 0, skipped = 0, failed = 0;

        SyncFile(
            Path.Combine(mainHome, "AGENTS.md"),
            Path.Combine(targetHome, "AGENTS.md"),
            "codex:AGENTS.md",
            syncedHashes, ref synced, ref skipped, ref failed);

        SyncDirectory(
            Path.Combine(mainHome, "rules"),
            Path.Combine(targetHome, "rules"),
            "codex:rules",
            excludedTopDirs: Array.Empty<string>(),
            syncedHashes, ref synced, ref skipped, ref failed);

        // .system 是 Codex 内置托管技能目录，不参与用户自定义技能同步。
        SyncDirectory(
            Path.Combine(mainHome, "skills"),
            Path.Combine(targetHome, "skills"),
            "codex:skills",
            excludedTopDirs: new[] { ".system" },
            syncedHashes, ref synced, ref skipped, ref failed);

        var addedToml = SyncCodexConfigToml(
            Path.Combine(mainHome, "config.toml"),
            Path.Combine(targetHome, "config.toml"));

        return new SyncResult(synced, addedToml, skipped, failed);
    }

    /// <summary>
    /// 从主账号 config.toml 中安全补齐目标缺少的顶层 model/reasoning/personality 与 [mcp_servers*] 段落。
    /// 目标已有同名键或段落一律保留，不覆盖；原子写入。
    /// </summary>
    internal static int SyncCodexConfigToml(string mainConfigPath, string targetConfigPath)
    {
        if (!File.Exists(mainConfigPath) || ShareLinks.PathsEqual(mainConfigPath, targetConfigPath))
        {
            return 0;
        }

        try
        {
            var srcLines = File.ReadAllLines(mainConfigPath);
            var (srcTopKeys, srcMcpSections) = ExtractCodexConfigParts(srcLines);
            if (srcTopKeys.Count == 0 && srcMcpSections.Count == 0)
            {
                return 0;
            }

            var dstText = File.Exists(targetConfigPath) ? File.ReadAllText(targetConfigPath) : "";
            var dstLines = dstText.Length > 0 ? dstText.Replace("\r\n", "\n").Split('\n') : Array.Empty<string>();
            var (dstTopKeys, dstSectionNames) = InspectTargetConfig(dstLines);

            var missingTop = srcTopKeys.Where(kv => !dstTopKeys.Contains(kv.Key)).ToList();
            var missingSections = srcMcpSections.Where(s => !dstSectionNames.Contains(s.HeaderKey)).ToList();

            if (missingTop.Count == 0 && missingSections.Count == 0)
            {
                return 0;
            }

            var nl = dstText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var sb = new StringBuilder();

            // 顶层键插在第一个 [section] 之前（否则在 TOML 里会被归到前一个表下！）
            if (missingTop.Count > 0)
            {
                var firstTableIdx = Array.FindIndex(dstLines, l => TableHeader.IsMatch(l));
                if (firstTableIdx < 0)
                {
                    if (dstText.Length > 0)
                    {
                        sb.Append(dstText.TrimEnd('\r', '\n')).Append(nl);
                    }

                    foreach (var (_, line) in missingTop)
                    {
                        sb.Append(line.TrimEnd('\r')).Append(nl);
                    }
                }
                else
                {
                    for (var i = 0; i < firstTableIdx; i++)
                    {
                        sb.Append(dstLines[i]).Append(nl);
                    }

                    foreach (var (_, line) in missingTop)
                    {
                        sb.Append(line.TrimEnd('\r')).Append(nl);
                    }

                    sb.Append(nl);
                    for (var i = firstTableIdx; i < dstLines.Length; i++)
                    {
                        sb.Append(dstLines[i]);
                        if (i < dstLines.Length - 1) sb.Append(nl);
                    }
                }
            }
            else
            {
                sb.Append(dstText);
            }

            if (missingSections.Count > 0)
            {
                if (sb.Length > 0 && !sb.ToString().EndsWith('\n'))
                {
                    sb.Append(nl);
                }

                foreach (var sec in missingSections)
                {
                    sb.Append(nl);
                    foreach (var line in sec.Lines)
                    {
                        sb.Append(line.TrimEnd('\r')).Append(nl);
                    }
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetConfigPath)!);
            var temp = targetConfigPath + ".tmp";
            File.WriteAllText(temp, sb.ToString(), Utf8NoBom);
            File.Move(temp, targetConfigPath, overwrite: true);
            return missingTop.Count + missingSections.Count;
        }
        catch
        {
            return 0;
        }
    }

    private sealed record TomlSection(string HeaderKey, List<string> Lines);

    private static (List<(string Key, string Line)> TopKeys, List<TomlSection> McpSections) ExtractCodexConfigParts(string[] lines)
    {
        var topKeys = new List<(string, string)>();
        var sections = new List<TomlSection>();
        var inTop = true;
        TomlSection? current = null;

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            var tm = TableHeader.Match(line);
            if (tm.Success)
            {
                inTop = false;
                var name = tm.Groups["name"].Value.Trim();
                if (IsMcpSection(name))
                {
                    current = new TomlSection(name.ToLowerInvariant(), new List<string> { line });
                    sections.Add(current);
                }
                else
                {
                    current = null;
                }

                continue;
            }

            if (inTop)
            {
                var km = TopKeyLine.Match(line);
                if (km.Success)
                {
                    topKeys.Add((km.Groups["key"].Value.ToLowerInvariant(), line));
                }

                continue;
            }

            if (current is not null)
            {
                current.Lines.Add(line);
            }
        }

        // 去掉每个段落末尾多余空行，保持文件整洁。
        foreach (var sec in sections)
        {
            while (sec.Lines.Count > 1 && string.IsNullOrWhiteSpace(sec.Lines[^1]))
            {
                sec.Lines.RemoveAt(sec.Lines.Count - 1);
            }
        }

        return (topKeys, sections);
    }

    private static (HashSet<string> TopKeys, HashSet<string> Sections) InspectTargetConfig(string[] lines)
    {
        var topKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inTop = true;

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            var tm = TableHeader.Match(line);
            if (tm.Success)
            {
                inTop = false;
                sections.Add(tm.Groups["name"].Value.Trim().ToLowerInvariant());
                continue;
            }

            if (inTop)
            {
                var km = TopKeyLine.Match(line);
                if (km.Success)
                {
                    topKeys.Add(km.Groups["key"].Value.ToLowerInvariant());
                }
            }
        }

        return (topKeys, sections);
    }

    private static bool IsMcpSection(string headerName) =>
        headerName.Equals("mcp_servers", StringComparison.OrdinalIgnoreCase)
        || headerName.StartsWith("mcp_servers.", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ Antigravity

    public static SyncResult SyncAntigravity(
        string mainGeminiDir,
        string targetGeminiDir,
        IDictionary<string, string> syncedHashes)
    {
        if (ShareLinks.PathsEqual(mainGeminiDir, targetGeminiDir) || !Directory.Exists(mainGeminiDir))
        {
            return new SyncResult(0, 0, 0, 0);
        }

        int synced = 0, skipped = 0, failed = 0;

        SyncFile(
            Path.Combine(mainGeminiDir, "GEMINI.md"),
            Path.Combine(targetGeminiDir, "GEMINI.md"),
            "ag:GEMINI.md",
            syncedHashes, ref synced, ref skipped, ref failed);

        SyncFile(
            Path.Combine(mainGeminiDir, "config", "mcp_config.json"),
            Path.Combine(targetGeminiDir, "config", "mcp_config.json"),
            "ag:config/mcp_config.json",
            syncedHashes, ref synced, ref skipped, ref failed);

        SyncDirectory(
            Path.Combine(mainGeminiDir, "config", "skills"),
            Path.Combine(targetGeminiDir, "config", "skills"),
            "ag:config/skills",
            excludedTopDirs: new[] { "node_modules", ".git" },
            syncedHashes, ref synced, ref skipped, ref failed);

        return new SyncResult(synced, 0, skipped, failed);
    }

    // ------------------------------------------------------------------ 通用哈希保护复制

    private static void SyncDirectory(
        string sourceDir,
        string targetDir,
        string keyPrefix,
        string[] excludedTopDirs,
        IDictionary<string, string> syncedHashes,
        ref int synced,
        ref int skipped,
        ref int failed)
    {
        if (!Directory.Exists(sourceDir) || ReparsePoint.IsLink(sourceDir))
        {
            return;
        }

        var excluded = new HashSet<string>(excludedTopDirs, StringComparer.OrdinalIgnoreCase);
        SyncDirectoryCore(sourceDir, targetDir, keyPrefix, excluded, isTop: true, syncedHashes, ref synced, ref skipped, ref failed);
    }

    private static void SyncDirectoryCore(
        string sourceDir,
        string targetDir,
        string keyPrefix,
        HashSet<string> excludedTopDirs,
        bool isTop,
        IDictionary<string, string> syncedHashes,
        ref int synced,
        ref int skipped,
        ref int failed)
    {
        string[] files;
        string[] dirs;
        try
        {
            files = Directory.GetFiles(sourceDir);
            dirs = Directory.GetDirectories(sourceDir);
        }
        catch
        {
            failed++;
            return;
        }

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (IsExcludedFile(name)) continue;
            SyncFile(file, Path.Combine(targetDir, name), keyPrefix + "/" + name,
                syncedHashes, ref synced, ref skipped, ref failed);
        }

        foreach (var dir in dirs)
        {
            var name = Path.GetFileName(dir);
            if (IsExcludedDir(name)) continue;
            if (isTop && excludedTopDirs.Contains(name)) continue;
            if (ReparsePoint.IsLink(dir)) continue;

            SyncDirectoryCore(dir, Path.Combine(targetDir, name), keyPrefix + "/" + name,
                excludedTopDirs, isTop: false, syncedHashes, ref synced, ref skipped, ref failed);
        }
    }

    private static void SyncFile(
        string source,
        string target,
        string hashKey,
        IDictionary<string, string> syncedHashes,
        ref int synced,
        ref int skipped,
        ref int failed)
    {
        try
        {
            var srcInfo = new FileInfo(source);
            if (!srcInfo.Exists || srcInfo.Length > MaxSyncFileBytes)
            {
                return;
            }

            var dstInfo = new FileInfo(target);
            if (dstInfo.Exists)
            {
                // 快速路径：NTFS 修改时间精度为 100ns；大小与修改时间完全一致时说明两边都未改动，
                // 直接跳过，避免每次启动对几百个技能文件重复做 SHA-256 哈希。
                if (dstInfo.Length == srcInfo.Length
                    && dstInfo.LastWriteTimeUtc == srcInfo.LastWriteTimeUtc)
                {
                    return;
                }

                var sourceHash = ComputeHash(source);
                var targetHash = ComputeHash(target);
                if (string.Equals(targetHash, sourceHash, StringComparison.OrdinalIgnoreCase))
                {
                    syncedHashes[hashKey] = targetHash;
                    try { File.SetLastWriteTimeUtc(target, srcInfo.LastWriteTimeUtc); } catch { }
                    return;
                }

                if (syncedHashes.TryGetValue(hashKey, out var lastWritten) && !string.IsNullOrEmpty(lastWritten))
                {
                    if (!string.Equals(targetHash, lastWritten, StringComparison.OrdinalIgnoreCase))
                    {
                        skipped++;
                        return;
                    }
                }
                else if (dstInfo.LastWriteTimeUtc > srcInfo.LastWriteTimeUtc)
                {
                    skipped++;
                    return;
                }

                CopyWithTimestamp(source, target, srcInfo.LastWriteTimeUtc);
                syncedHashes[hashKey] = sourceHash;
                synced++;
                return;
            }

            var newHash = ComputeHash(source);
            CopyWithTimestamp(source, target, srcInfo.LastWriteTimeUtc);
            syncedHashes[hashKey] = newHash;
            synced++;
        }
        catch
        {
            failed++;
        }
    }

    private static void CopyWithTimestamp(string source, string target, DateTime sourceWriteTimeUtc)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + ".tmp";
        File.Copy(source, temp, overwrite: true);
        try { File.SetLastWriteTimeUtc(temp, sourceWriteTimeUtc); } catch { }
        File.Move(temp, target, overwrite: true);
        try { File.SetLastWriteTimeUtc(target, sourceWriteTimeUtc); } catch { }
    }

    private static string ComputeHash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
