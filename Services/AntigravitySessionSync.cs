using System.IO;
using CursorAccountSwitcher.Models;
using Microsoft.Data.Sqlite;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// Antigravity 点击同步与备份合并。
///
/// 与 SessionShare（NTFS junction 实时共享）互补：
///   - 未开启共享的账号：按 UUID 增量把 conversations / brain / annotations 从来源账号复制到目标账号，
///     并同步项目清单（剥离授权）。language_server 盯着 conversations 目录自动对账，无需手改摘要库。
///   - 已开启共享的账号：立刻同步项目清单，同时把之前开启共享时留档在 *.bak-* 里的旧会话补并进主账号。
/// </summary>
public static class AntigravitySessionSync
{
    public sealed record SyncResult(
        int Conversations,
        int Brains,
        int Annotations,
        int ProjectsAdded,
        int ProjectsUploaded,
        int ProjectsRemoved,
        bool AlreadyShared,
        IReadOnlyList<string> Notes)
    {
        public bool Changed =>
            Conversations > 0 || Brains > 0 || Annotations > 0
            || ProjectsAdded > 0 || ProjectsUploaded > 0 || ProjectsRemoved > 0;
    }

    private static readonly string[] IgnoredExtensions = { ".tmp", ".sync-tmp", ".wal", ".shm", ".journal" };

    /// <summary>
    /// 从 source 同步会话与项目清单到 target（只增不改，绝不覆盖目标已有会话）。
    /// </summary>
    public static SyncResult SyncBetween(AccountProfile source, AccountProfile target)
    {
        if (source.App != AppKind.Antigravity || target.App != AppKind.Antigravity)
        {
            throw new InvalidOperationException("只能在 Antigravity 账号之间同步。");
        }

        if (string.Equals(source.Id, target.Id, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("来源账号和目标账号不能是同一个。");
        }

        var srcStore = SessionShare.StoreRootFor(source)
            ?? throw new InvalidOperationException($"读不到「{source.Name}」的数据目录。");
        var dstStore = SessionShare.StoreRootFor(target)
            ?? throw new InvalidOperationException($"读不到「{target.Name}」的数据目录。");

        var notes = new List<string>();
        var alreadyShared = PointsToSameConversations(srcStore, dstStore);

        var conversations = 0;
        var brains = 0;
        var annotations = 0;

        if (!alreadyShared)
        {
            var merged = MergeDirectory(srcStore, dstStore, notes);
            conversations += merged.Conversations;
            brains += merged.Brains;
            annotations += merged.Annotations;
        }
        else
        {
            // 已共享：conversations/brain/annotations 物理上是同一份，顺手把之前留档的 *.bak-* 补齐。
            if (!target.IsMain)
            {
                var bak = MergeBackupsToMain(target, notes);
                conversations += bak.Conversations;
                brains += bak.Brains;
                annotations += bak.Annotations;
            }

            if (!source.IsMain)
            {
                var bak = MergeBackupsToMain(source, notes);
                conversations += bak.Conversations;
                brains += bak.Brains;
                annotations += bak.Annotations;
            }
        }

        var projAdded = 0;
        var projUploaded = 0;
        var projRemoved = 0;

        // 项目清单以主账号为集散点：副账号同步时会自动双向对账（上行新增 + 下行镜像）。
        if (!target.IsMain)
        {
            var mirror = ProjectMirror.Sync(target, notes);
            projAdded += mirror.Added;
            projUploaded += mirror.Uploaded;
            projRemoved += mirror.Removed;
        }
        else if (!source.IsMain)
        {
            // 副 → 主：跑一次源副账号的 Sync，把副账号新建的项目上传到主账号。
            var mirror = ProjectMirror.Sync(source, notes);
            projUploaded += mirror.Uploaded;
        }

        return new SyncResult(
            conversations,
            brains,
            annotations,
            projAdded,
            projUploaded,
            projRemoved,
            alreadyShared,
            notes);
    }

    /// <summary>
    /// 已共享账号的一键即时同步：立刻双向同步项目清单，并把历史 *.bak-* 备份里还没进共享目录的会话补进去。
    /// 若传入的是主账号，则同步所有已开启共享的副账号。
    /// </summary>
    public static SyncResult SyncSharedNow(AccountProfile profile, IReadOnlyList<AccountProfile> allProfiles)
    {
        if (profile.App != AppKind.Antigravity)
        {
            throw new InvalidOperationException("只有 Antigravity 账号支持这个操作。");
        }

        var notes = new List<string>();
        var targets = profile.IsMain
            ? allProfiles.Where(p => p.App == AppKind.Antigravity && !p.IsMain && SessionShare.Inspect(p).Status == "on").ToList()
            : new List<AccountProfile> { profile };

        var conversations = 0;
        var brains = 0;
        var annotations = 0;
        var projAdded = 0;
        var projUploaded = 0;
        var projRemoved = 0;

        foreach (var sub in targets)
        {
            if (sub.IsMain)
            {
                continue;
            }

            var bak = MergeBackupsToMain(sub, notes);
            conversations += bak.Conversations;
            brains += bak.Brains;
            annotations += bak.Annotations;

            var mirror = ProjectMirror.Sync(sub, notes);
            projAdded += mirror.Added;
            projUploaded += mirror.Uploaded;
            projRemoved += mirror.Removed;
        }

        return new SyncResult(
            conversations,
            brains,
            annotations,
            projAdded,
            projUploaded,
            projRemoved,
            AlreadyShared: true,
            notes);
    }

    /// <summary>
    /// 把某个副账号的 *.bak-* 留档目录里尚未存在于主账号的会话补并进主账号。不删、不改原备份。
    /// </summary>
    public static (int Conversations, int Brains, int Annotations) MergeBackupsToMain(
        AccountProfile subProfile,
        ICollection<string> notes)
    {
        if (subProfile.App != AppKind.Antigravity || subProfile.IsMain)
        {
            return (0, 0, 0);
        }

        var storeRoot = SessionShare.StoreRootFor(subProfile);
        if (storeRoot is null || !Directory.Exists(storeRoot))
        {
            return (0, 0, 0);
        }

        var targetRoot = SessionShare.StoreRoot;
        var conversations = 0;
        var brains = 0;
        var annotations = 0;

        foreach (var name in SessionShare.Names)
        {
            string[] backups;
            try
            {
                backups = Directory.GetDirectories(storeRoot, name + ".bak-*")
                    .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch
            {
                continue;
            }

            var destDir = Path.Combine(targetRoot, name);
            foreach (var backup in backups)
            {
                switch (name)
                {
                    case "conversations":
                        conversations += MergeConversations(backup, destDir, notes);
                        break;
                    case "brain":
                        brains += MergeBrains(backup, destDir, notes);
                        break;
                    case "annotations":
                        annotations += MergeAnnotations(backup, destDir);
                        break;
                }
            }
        }

        return (conversations, brains, annotations);
    }

    /// <summary>
    /// 把 sourceRoot 下的 conversations / brain / annotations 增量合并进 targetRoot（只增不覆盖）。
    /// </summary>
    public static (int Conversations, int Brains, int Annotations) MergeDirectory(
        string sourceRoot,
        string targetRoot,
        ICollection<string> notes)
    {
        if (ShareLinks.PathsEqual(sourceRoot, targetRoot))
        {
            return (0, 0, 0);
        }

        var conversations = MergeConversations(
            Path.Combine(sourceRoot, "conversations"),
            Path.Combine(targetRoot, "conversations"),
            notes);

        var brains = MergeBrains(
            Path.Combine(sourceRoot, "brain"),
            Path.Combine(targetRoot, "brain"),
            notes);

        var annotations = MergeAnnotations(
            Path.Combine(sourceRoot, "annotations"),
            Path.Combine(targetRoot, "annotations"));

        return (conversations, brains, annotations);
    }

    /// <summary>
    /// 开启共享前（真实目录改名留档之前）把单个子目录里主账号还没有的数据补进共享目录。
    /// </summary>
    internal static int MergeSubDir(string name, string sourceDir, string targetDir, ICollection<string> notes) =>
        name switch
        {
            "conversations" => MergeConversations(sourceDir, targetDir, notes),
            "brain" => MergeBrains(sourceDir, targetDir, notes),
            "annotations" => MergeAnnotations(sourceDir, targetDir),
            _ => 0,
        };

    /// <summary>
    /// 增量复制 conversations 下的独立会话文件（&lt;uuid&gt;.db / .pb）。
    /// 对 .db 使用 SQLite 在线备份 API 先生成干净的独立快照再原子改名，
    /// 即使来源实例正在运行且处于 WAL 模式也能拿到一致的副本，也不会让目标的 watcher 读到半个文件。
    /// </summary>
    internal static int MergeConversations(string sourceDir, string targetDir, ICollection<string> notes)
    {
        if (!Directory.Exists(sourceDir) || ShareLinks.PathsEqual(sourceDir, targetDir))
        {
            return 0;
        }

        Directory.CreateDirectory(targetDir);

        var copied = 0;
        var failed = 0;

        foreach (var source in SafeGetFiles(sourceDir))
        {
            var fileName = Path.GetFileName(source);
            if (IsIgnoredArtifact(fileName))
            {
                continue;
            }

            var dest = Path.Combine(targetDir, fileName);
            if (File.Exists(dest))
            {
                continue;
            }

            try
            {
                if (fileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
                {
                    CopySqliteSnapshot(source, dest);
                }
                else
                {
                    CopyAtomicIfMissing(source, dest);
                }

                copied++;
            }
            catch
            {
                failed++;
            }
        }

        if (failed > 0)
        {
            notes.Add($"conversations 有 {failed} 个会话未能复制（可能正在被占用）");
        }

        return copied;
    }

    /// <summary>按会话 UUID 子目录增量复制 brain 产物；目标已存在的同名文件跳过。</summary>
    internal static int MergeBrains(string sourceDir, string targetDir, ICollection<string> notes)
    {
        if (!Directory.Exists(sourceDir) || ShareLinks.PathsEqual(sourceDir, targetDir))
        {
            return 0;
        }

        Directory.CreateDirectory(targetDir);

        var copiedDirs = 0;
        var failedFiles = 0;

        string[] subDirs;
        try
        {
            subDirs = Directory.GetDirectories(sourceDir);
        }
        catch
        {
            return 0;
        }

        foreach (var sub in subDirs)
        {
            var id = Path.GetFileName(sub);
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            var destSub = Path.Combine(targetDir, id);
            var copiedAnyInDir = false;

            foreach (var file in SafeEnumerateAllFiles(sub))
            {
                var rel = Path.GetRelativePath(sub, file);
                if (IsIgnoredArtifact(Path.GetFileName(rel)))
                {
                    continue;
                }

                var dest = Path.Combine(destSub, rel);
                if (File.Exists(dest))
                {
                    continue;
                }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    CopyAtomicIfMissing(file, dest);
                    copiedAnyInDir = true;
                }
                catch
                {
                    failedFiles++;
                }
            }

            if (copiedAnyInDir)
            {
                copiedDirs++;
            }
        }

        if (failedFiles > 0)
        {
            notes.Add($"brain 有 {failedFiles} 个产物文件未能复制");
        }

        return copiedDirs;
    }

    /// <summary>
    /// 增量复制 annotations/*.pbtxt。只补目标没有且带 last_user_view_time 的已读记录。
    /// </summary>
    internal static int MergeAnnotations(string sourceDir, string targetDir)
    {
        if (!Directory.Exists(sourceDir) || ShareLinks.PathsEqual(sourceDir, targetDir))
        {
            return 0;
        }

        Directory.CreateDirectory(targetDir);
        var merged = 0;

        foreach (var source in SafeGetFiles(sourceDir, "*.pbtxt"))
        {
            var dest = Path.Combine(targetDir, Path.GetFileName(source));
            try
            {
                if (File.Exists(dest))
                {
                    continue;
                }

                var text = File.ReadAllText(source);
                if (!text.Contains("last_user_view_time", StringComparison.Ordinal))
                {
                    continue;
                }

                CopyAtomicIfMissing(source, dest);
                merged++;
            }
            catch
            {
                // 单条失败不影响整体。
            }
        }

        return merged;
    }

    public static string FormatSummary(SyncResult r)
    {
        var parts = new List<string>();
        if (r.Conversations > 0) parts.Add($"同步了 {r.Conversations} 个会话");
        if (r.Brains > 0) parts.Add($"{r.Brains} 个产物目录");
        if (r.Annotations > 0) parts.Add($"{r.Annotations} 条已读状态");
        if (r.ProjectsAdded > 0) parts.Add($"镜像 {r.ProjectsAdded} 个项目");
        if (r.ProjectsUploaded > 0) parts.Add($"上传 {r.ProjectsUploaded} 个新建项目");
        if (r.ProjectsRemoved > 0) parts.Add($"移除 {r.ProjectsRemoved} 个已删项目");

        var text = parts.Count > 0
            ? string.Join("，", parts)
            : r.AlreadyShared
                ? "会话已实时共享，项目清单也已是最新。"
                : "没有发现需要同步的新会话或项目。";

        if (r.Notes.Count > 0)
        {
            text += "（" + string.Join("；", r.Notes) + "）";
        }

        return text;
    }

    // ------------------------------------------------------------------ 内部工具

    private static bool PointsToSameConversations(string storeA, string storeB)
    {
        var a = ResolveTarget(Path.Combine(storeA, "conversations"));
        var b = ResolveTarget(Path.Combine(storeB, "conversations"));
        return ShareLinks.PathsEqual(a, b);
    }

    private static string ResolveTarget(string path)
    {
        if (ReparsePoint.IsLink(path))
        {
            var target = ReparsePoint.GetTarget(path);
            if (!string.IsNullOrWhiteSpace(target))
            {
                return target;
            }
        }

        return path;
    }

    private static bool IsIgnoredArtifact(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return true;
        }

        if (fileName.Contains("-wal", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("-shm", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("-journal", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var ext in IgnoredExtensions)
        {
            if (fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void CopySqliteSnapshot(string sourceDb, string destDb)
    {
        var temp = destDb + "." + Guid.NewGuid().ToString("N")[..8] + ".sync-tmp";
        try
        {
            var backedUp = false;
            try
            {
                var srcCs = new SqliteConnectionStringBuilder
                {
                    DataSource = sourceDb,
                    Mode = SqliteOpenMode.ReadOnly,
                    Cache = SqliteCacheMode.Shared,
                    Pooling = false,
                    DefaultTimeout = 5,
                }.ToString();

                var dstCs = new SqliteConnectionStringBuilder
                {
                    DataSource = temp,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = false,
                    DefaultTimeout = 5,
                }.ToString();

                using (var src = new SqliteConnection(srcCs))
                using (var dst = new SqliteConnection(dstCs))
                {
                    src.Open();
                    dst.Open();
                    src.BackupDatabase(dst);
                }

                backedUp = File.Exists(temp) && new FileInfo(temp).Length > 0;
            }
            catch
            {
                // 如果不是标准 SQLite（比如将来改格式）或源被独占锁，退回到普通文件复制。
                TryDelete(temp);
                backedUp = false;
            }

            if (!backedUp)
            {
                File.Copy(sourceDb, temp, overwrite: true);
            }

            if (!File.Exists(destDb))
            {
                File.Move(temp, destDb);
            }
            else
            {
                TryDelete(temp);
            }
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static void CopyAtomicIfMissing(string source, string dest)
    {
        var temp = dest + "." + Guid.NewGuid().ToString("N")[..8] + ".sync-tmp";
        try
        {
            File.Copy(source, temp, overwrite: true);
            if (!File.Exists(dest))
            {
                File.Move(temp, dest);
            }
            else
            {
                TryDelete(temp);
            }
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 忽略清理失败。
        }
    }

    private static IEnumerable<string> SafeGetFiles(string dir, string pattern = "*")
    {
        try
        {
            return Directory.Exists(dir) ? Directory.GetFiles(dir, pattern) : Array.Empty<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static IEnumerable<string> SafeEnumerateAllFiles(string dir)
    {
        try
        {
            return Directory.Exists(dir)
                ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList()
                : Array.Empty<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }
}
