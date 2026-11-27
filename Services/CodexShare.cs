using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using CursorAccountSwitcher.Models;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// Codex 会话共享：副账号的会话目录挂到主账号的同一份目录上，会话库用 CODEX_SQLITE_HOME 指到主账号。
///
/// 依据（来自 codex.exe 与桌面版 app.asar）：
///   - 状态库 state_5.sqlite、正文库 thread_history_1.sqlite 等都放在 sqlite_home，
///     默认等于 CODEX_HOME，可以用环境变量 CODEX_SQLITE_HOME 改；桌面版主进程也认这个变量。
///   - thread/list 只列 rollout_path 落在本账号 CODEX_HOME\sessions 下的线程，
///     所以 sessions / archived_sessions 也必须是同一份（junction）。
///   - thread-writer-locks 是「同一个线程同时只能有一个进程写」的锁目录，按 CODEX_HOME 存。
///     会话共享之后两个账号可能同时续写同一个会话，锁不共享就等于没锁，必须一起挂。
///
/// 不共享的：auth.json（登录）、config.toml（模型、MCP、权限）、.codex-global-state（窗口和侧边栏偏好）、
/// 浏览器数据。额度跟着登录走，所以切到哪个账号就扣哪个账号的。
/// </summary>
public static class CodexShare
{
    private static readonly string[] SharedNames = { "sessions", "archived_sessions", "thread-writer-locks" };

    public static IReadOnlyList<string> Names => SharedNames;

    /// <summary>主账号的 CODEX_HOME，唯一事实源。</summary>
    public static string MainHome => CodexLocator.DefaultCodexHome;

    /// <summary>主账号的 sqlite_home：config.toml 顶层配了就用它，否则就是 CODEX_HOME 本身。</summary>
    public static string SqliteHome => ReadSqliteHome(Path.Combine(MainHome, "config.toml")) ?? MainHome;

    public sealed record CodexSyncResult(
        int Files,
        int Threads,
        int Trusted,
        bool AlreadyShared,
        IReadOnlyList<string> Notes);

    /// <summary>某个 Codex 账号当前实际使用的会话库目录（共享中则为主账号的 SqliteHome）。</summary>
    public static string SqliteHomeFor(AccountProfile profile)
    {
        if (profile.IsMain || Inspect(profile).Status == "on")
        {
            return Path.GetFullPath(SqliteHome);
        }

        var home = Path.GetFullPath(profile.DataDir);
        return ReadSqliteHome(Path.Combine(home, "config.toml")) ?? home;
    }

    /// <summary>
    /// 点击同步：把 source 的新会话与信任工作区增量合并到 target（只增不改）。
    /// 若两边已经共享同一份会话库，则跳过合并、只补工作区信任。调用方负责确认 target 没在运行。
    /// </summary>
    public static CodexSyncResult SyncBetween(AccountProfile source, AccountProfile target)
    {
        if (source.App != AppKind.Codex || target.App != AppKind.Codex)
        {
            throw new InvalidOperationException("只能在 Codex 账号之间同步。");
        }

        if (string.Equals(source.Id, target.Id, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("来源账号和目标账号不能是同一个。");
        }

        var srcHome = Path.GetFullPath(source.IsMain ? MainHome : source.DataDir);
        var dstHome = Path.GetFullPath(target.IsMain ? MainHome : target.DataDir);
        var srcSqlite = SqliteHomeFor(source);
        var dstSqlite = SqliteHomeFor(target);

        var notes = new List<string>();
        var alreadyShared = ShareLinks.PathsEqual(srcSqlite, dstSqlite);

        var files = 0;
        var threads = 0;
        if (!alreadyShared)
        {
            var merged = CodexThreadMerge.Merge(
                srcHome, srcSqlite, dstHome, dstSqlite, notes, allowLinkedSource: true);
            files = merged.Files;
            threads = merged.Threads;
        }

        var trusted = SyncTrustBetween(srcHome, dstHome);
        return new CodexSyncResult(files, threads, trusted, alreadyShared, notes);
    }

    public static string FormatSyncSummary(CodexSyncResult r)
    {
        var parts = new List<string>();
        if (r.Threads > 0) parts.Add($"合并了 {r.Threads} 个会话");
        else if (r.Files > 0) parts.Add($"补齐了 {r.Files} 个会话文件");
        if (r.Trusted > 0) parts.Add($"补充 {r.Trusted} 个工作区信任");

        var text = parts.Count > 0
            ? string.Join("，", parts)
            : r.AlreadyShared
                ? "会话已实时共享，工作区信任也已是最新。"
                : "没有发现需要同步的新会话或工作区信任。";

        if (r.Notes.Count > 0)
        {
            text += "（" + string.Join("；", r.Notes) + "）";
        }

        return text;
    }

    public static bool CanShare(AccountProfile profile, out string reason)
    {
        reason = "";
        if (profile.App != AppKind.Codex)
        {
            reason = "只有 Codex 账号支持这种会话共享。";
            return false;
        }

        if (profile.IsMain)
        {
            reason = "主账号是会话的事实源，不需要共享。";
            return false;
        }

        if (!IsSandboxHome(profile.DataDir))
        {
            reason = "这个账号没有独立的 CODEX_HOME，无法共享。";
            return false;
        }

        return true;
    }

    // ------------------------------------------------------------------ 查询

    public static ShareState Inspect(AccountProfile profile)
    {
        if (!CanShare(profile, out var reason))
        {
            return new ShareState("unsupported", reason, MainHome, Array.Empty<string>());
        }

        var links = ShareLinks.Inspect(profile.DataDir, MainHome, SharedNames);
        var detail = ShareLinks.Describe(links, "已在用主账号的会话和会话库。", "使用自己的会话目录。");
        return new ShareState(links.Status, detail, MainHome, links.Linked);
    }

    /// <summary>
    /// 副账号的启动环境。共享生效时多带一个 CODEX_SQLITE_HOME；
    /// 链接不完整时不带——库共享了而 sessions 没共享，列表照样是空的，还会把新会话写进别人的库。
    /// </summary>
    public static IReadOnlyDictionary<string, string> LaunchEnvironment(AccountProfile profile)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CODEX_HOME"] = Path.GetFullPath(profile.DataDir),
        };

        if (Inspect(profile).Status == "on")
        {
            environment["CODEX_SQLITE_HOME"] = Path.GetFullPath(SqliteHome);
        }

        return environment;
    }

    // ------------------------------------------------------------------ 打开 / 撤销

    /// <summary>
    /// 建立共享。幂等。顺序：先把这个账号原有的会话并进主账号，再挂链接，最后补工作区信任。
    /// 调用方负责确认这个账号的实例没在运行。
    /// </summary>
    public static ShareResult Enable(AccountProfile profile)
    {
        if (!CanShare(profile, out var reason))
        {
            return new ShareResult(false, reason, Inspect(profile));
        }

        var before = Inspect(profile);
        if (before.Status == "error")
        {
            return new ShareResult(false, before.Detail, before);
        }

        var home = Path.GetFullPath(profile.DataDir);
        var notes = new List<string>();

        var merged = CodexThreadMerge.Merge(home, MainHome, SqliteHome, notes);
        if (merged.Threads > 0)
        {
            notes.Add($"这个账号原有的 {merged.Threads} 个会话已并入共享");
        }

        var changed = ShareLinks.Link(home, MainHome, SharedNames, notes);

        var trusted = SyncTrust(profile);
        if (trusted > 0)
        {
            notes.Add($"补了 {trusted} 个工作区信任");
        }

        var state = Inspect(profile);
        var ok = state.Status == "on";
        var message = ok
            ? changed > 0
                ? "已开启会话共享，下次启动就能看到主账号的会话。"
                : "会话共享已经生效。"
            : "会话共享没有完全生效。";

        if (notes.Count > 0)
        {
            message += " " + string.Join("；", notes);
        }

        return new ShareResult(ok, message, state);
    }

    /// <summary>
    /// 撤销共享：摘链接、还原原目录。共享期间在这个账号里新建的会话留在主账号那边（主账号和其他共享账号还看得到），
    /// 这个账号恢复成共享之前的样子。
    /// </summary>
    public static ShareResult Disable(AccountProfile profile)
    {
        if (!CanShare(profile, out var reason))
        {
            return new ShareResult(false, reason, Inspect(profile));
        }

        var notes = new List<string>();
        var changed = ShareLinks.Unlink(Path.GetFullPath(profile.DataDir), SharedNames, notes);

        var message = changed > 0
            ? "已撤销会话共享，这个账号恢复使用自己的会话目录；共享期间新建的会话仍保留在主账号。"
            : "这个账号本来就没有共享会话。";

        if (notes.Count > 0)
        {
            message += " " + string.Join("；", notes);
        }

        return new ShareResult(true, message, Inspect(profile));
    }

    // ------------------------------------------------------------------ 工作区信任

    private static readonly Regex ProjectHeader = new(
        @"^\s*\[\s*projects\s*\.\s*(?:'(?<sq>[^']*)'|""(?<dq>(?:[^""\\]|\\.)*)"")\s*\]\s*(?:#.*)?$",
        RegexOptions.Compiled);

    private static readonly Regex TableHeader = new(@"^\s*\[", RegexOptions.Compiled);

    private static readonly Regex TrustedLine = new(@"^\s*trust_level\s*=\s*[""']trusted[""']", RegexOptions.Compiled);

    private static readonly Regex SqliteHomeLine = new(
        @"^\s*sqlite_home\s*=\s*(?:'(?<sq>[^']*)'|""(?<dq>(?:[^""\\]|\\.)*)"")",
        RegexOptions.Compiled);

    /// <summary>
    /// 把主账号信任过的工作区补进这个账号的 config.toml。
    ///
    /// 为什么需要：会话共享之后，在副账号里继续主账号的会话，工作目录在副账号眼里是「没信任过的文件夹」，
    /// 会被降成只读沙箱或者再问一遍——切账号就不是无缝的了。
    /// 只追加、不修改：这个账号自己写过的 [projects.*] 一律保留，哪怕信任级别不同。
    /// 返回追加的条数。调用方负责确认实例没在运行（运行中的 Codex 会整文件改写 config.toml）。
    /// </summary>
    public static int SyncTrust(AccountProfile profile)
    {
        if (!CanShare(profile, out _))
        {
            return 0;
        }

        return SyncTrustBetween(MainHome, Path.GetFullPath(profile.DataDir));
    }

    /// <summary>把 sourceHome 信任过的工作区补进 targetHome 的 config.toml（只追加、不覆盖已有条目）。</summary>
    public static int SyncTrustBetween(string sourceHome, string targetHome)
    {
        if (ShareLinks.PathsEqual(sourceHome, targetHome))
        {
            return 0;
        }

        try
        {
            var mainConfig = Path.Combine(sourceHome, "config.toml");
            if (!File.Exists(mainConfig))
            {
                return 0;
            }

            var trusted = TrustedProjects(File.ReadAllLines(mainConfig));
            if (trusted.Count == 0)
            {
                return 0;
            }

            var subConfig = Path.Combine(targetHome, "config.toml");
            var text = File.Exists(subConfig) ? File.ReadAllText(subConfig) : "";
            var known = ProjectKeys(text.Split('\n'));

            var missing = trusted.Where(t => !known.Contains(t.Key)).ToList();
            if (missing.Count == 0)
            {
                return 0;
            }

            var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var builder = new StringBuilder(text);
            if (builder.Length > 0 && !text.EndsWith('\n'))
            {
                builder.Append(newline);
            }

            foreach (var (_, header) in missing)
            {
                builder.Append(newline).Append(header.Trim()).Append(newline)
                    .Append("trust_level = \"trusted\"").Append(newline);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(subConfig)!);
            var temp = subConfig + ".tmp";
            File.WriteAllText(temp, builder.ToString(), new UTF8Encoding(false));
            File.Move(temp, subConfig, overwrite: true);
            return missing.Count;
        }
        catch
        {
            // 信任补不上只是多问一次，不影响共享本身。
            return 0;
        }
    }

    /// <summary>主账号里 trust_level = "trusted" 的工作区：规范化 key → 原始表头。</summary>
    private static List<(string Key, string Header)> TrustedProjects(IEnumerable<string> lines)
    {
        var result = new List<(string, string)>();
        string? key = null;
        string? header = null;

        foreach (var line in lines)
        {
            var match = ProjectHeader.Match(line);
            if (match.Success)
            {
                key = NormalizeProjectKey(match);
                header = line;
                continue;
            }

            if (TableHeader.IsMatch(line))
            {
                key = null;
                continue;
            }

            if (key is not null && header is not null && TrustedLine.IsMatch(line))
            {
                result.Add((key, header));
                key = null;
            }
        }

        return result;
    }

    private static HashSet<string> ProjectKeys(IEnumerable<string> lines)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var match = ProjectHeader.Match(line.TrimEnd('\r'));
            if (match.Success)
            {
                keys.Add(NormalizeProjectKey(match));
            }
        }

        return keys;
    }

    private static string NormalizeProjectKey(Match match)
    {
        var raw = match.Groups["sq"].Success
            ? match.Groups["sq"].Value
            : match.Groups["dq"].Value.Replace(@"\\", @"\");
        return raw.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
    }

    /// <summary>只读顶层（第一个 [表] 之前）的 sqlite_home。</summary>
    private static string? ReadSqliteHome(string configPath)
    {
        try
        {
            if (!File.Exists(configPath))
            {
                return null;
            }

            foreach (var line in File.ReadLines(configPath))
            {
                if (TableHeader.IsMatch(line))
                {
                    break;
                }

                var match = SqliteHomeLine.Match(line);
                if (!match.Success)
                {
                    continue;
                }

                var value = match.Groups["sq"].Success
                    ? match.Groups["sq"].Value
                    : match.Groups["dq"].Value.Replace(@"\\", @"\");
                return Path.IsPathRooted(value) && Directory.Exists(value) ? value : null;
            }
        }
        catch
        {
            // 读不出来按默认值处理。
        }

        return null;
    }

    private static bool IsSandboxHome(string dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            return false;
        }

        try
        {
            var full = Path.GetFullPath(dataDir).TrimEnd('\\');
            var root = Path.GetFullPath(AppPrefs.RootDir).TrimEnd('\\') + "\\";
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                   && !ShareLinks.PathsEqual(full, MainHome);
        }
        catch
        {
            return false;
        }
    }
}
