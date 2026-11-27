using System.IO;
using Microsoft.Data.Sqlite;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// Codex 开启会话共享时，把副账号自己已有的会话并进主账号。
///
/// 为什么不能只挂链接：thread/list 走的是 state_5.sqlite 的 threads 表，
/// 而且只认 rollout_path 落在本账号 CODEX_HOME\sessions 下的行（实测：只设 CODEX_SQLITE_HOME
/// 不挂 sessions，列表是空的；两样都做才列得出来）。副账号原来的会话在它自己的库里，
/// 不并过去就等于共享之后它们全没了。
///
/// 副账号的会话全是 history_mode = 'paginated'，正文在 thread_history_1.sqlite 里、
/// 按 rollout 文件的字节偏移索引，所以 rollout 文件原样复制、历史行原样搬，偏移不会错。
///
/// 只增不改：主账号已有的线程 id 一律跳过（INSERT OR IGNORE）。副账号自己的库不动，
/// 撤销共享后它还能看到共享之前的会话。调用方负责确认副账号没在运行；主账号可以在跑，
/// SQLite 的 WAL 本来就支持多进程，写入前用 BEGIN IMMEDIATE 等它让出写锁。
/// </summary>
public static class CodexThreadMerge
{
    public sealed record Result(int Files, int Threads);

    private static readonly string[] RolloutDirs = { "sessions", "archived_sessions" };

    private static readonly string[] HistoryTables =
    {
        "thread_turns", "thread_items", "thread_history_projection_state", "thread_realtime_items",
    };

    public static Result Merge(string subHome, string mainHome, string sqliteHome, ICollection<string> notes) =>
        Merge(subHome, subHome, mainHome, sqliteHome, notes, allowLinkedSource: false);

    /// <summary>
    /// 泛化的增量合并：把 srcHome / srcSqliteHome 里目标还没有的线程合并进 dstHome / dstSqliteHome。
    /// 只增不改（INSERT OR IGNORE），rollout_path 重写到 dstHome 下，项目按根目录集合对齐。
    /// </summary>
    public static Result Merge(
        string srcHome,
        string srcSqliteHome,
        string dstHome,
        string dstSqliteHome,
        ICollection<string> notes,
        bool allowLinkedSource = false)
    {
        var files = 0;
        var extraSrcHomes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in RolloutDirs)
        {
            var srcDir = Path.Combine(srcHome, dir);
            var dstDir = Path.Combine(dstHome, dir);
            if (allowLinkedSource && ReparsePoint.IsLink(srcDir))
            {
                var linkedTarget = ReparsePoint.GetTarget(srcDir);
                var linkedParent = linkedTarget is null ? null : Path.GetDirectoryName(linkedTarget.TrimEnd('\\', '/'));
                if (!string.IsNullOrWhiteSpace(linkedParent))
                {
                    extraSrcHomes.Add(linkedParent);
                }
            }

            files += CopyRollouts(srcDir, dstDir, notes, allowLinkedSource);
        }

        var srcState = Path.Combine(srcSqliteHome, "state_5.sqlite");
        var dstState = Path.Combine(dstSqliteHome, "state_5.sqlite");
        if (!File.Exists(srcState) || ShareLinks.PathsEqual(srcState, dstState))
        {
            return new Result(files, 0);
        }

        if (!File.Exists(dstState))
        {
            notes.Add("目标账号还没有会话库（先启动一次目标账号），暂未合并会话");
            return new Result(files, 0);
        }

        try
        {
            var ids = NewThreadIds(srcState, dstState);
            if (ids.Count == 0)
            {
                return new Result(files, 0);
            }

            // 先搬历史、再搬线程：线程行一出现就会被列出来，那时正文必须已经在了。
            CopyThreadRows(Path.Combine(srcSqliteHome, "thread_history_1.sqlite"),
                Path.Combine(dstSqliteHome, "thread_history_1.sqlite"), ids, HistoryTables);
            CopyThreadRows(Path.Combine(srcSqliteHome, "goals_1.sqlite"),
                Path.Combine(dstSqliteHome, "goals_1.sqlite"), ids, new[] { "thread_goals" });
            MergeState(srcState, dstState, ids, srcHome, extraSrcHomes, dstHome);

            return new Result(files, ids.Count);
        }
        catch (Exception ex)
        {
            notes.Add("合并会话失败：" + ex.Message);
            return new Result(files, 0);
        }
    }

    // ------------------------------------------------------------------ rollout 文件

    /// <summary>原样复制，同名跳过（文件名带线程 id，不会撞）。源与目标指向同一物理目录时跳过。</summary>
    private static int CopyRollouts(string sourceDir, string targetDir, ICollection<string> notes, bool allowLinkedSource)
    {
        if (allowLinkedSource)
        {
            if (!Directory.Exists(sourceDir))
            {
                return 0;
            }

            var resolvedSrc = ReparsePoint.IsLink(sourceDir) ? ReparsePoint.GetTarget(sourceDir) ?? sourceDir : sourceDir;
            var resolvedDst = ReparsePoint.IsLink(targetDir) ? ReparsePoint.GetTarget(targetDir) ?? targetDir : targetDir;
            if (ShareLinks.PathsEqual(resolvedSrc, resolvedDst))
            {
                return 0;
            }
        }
        else if (!ReparsePoint.IsRealDirectory(sourceDir))
        {
            return 0;
        }

        var copied = 0;
        var failed = 0;
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            try
            {
                var relative = Path.GetRelativePath(sourceDir, file);
                var dest = Path.Combine(targetDir, relative);
                if (File.Exists(dest))
                {
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, overwrite: false);
                copied++;
            }
            catch
            {
                failed++;
            }
        }

        if (failed > 0)
        {
            notes.Add($"{Path.GetFileName(sourceDir)} 有 {failed} 个文件没复制成功");
        }

        return copied;
    }

    // ------------------------------------------------------------------ 数据库

    private static List<string> NewThreadIds(string srcState, string dstState)
    {
        using var db = Open(dstState);
        Attach(db, srcState);

        var ids = new List<string>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id FROM src.threads WHERE id NOT IN (SELECT id FROM main.threads)";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    private static void CopyThreadRows(string srcPath, string dstPath, IReadOnlyList<string> ids, IEnumerable<string> tables)
    {
        if (!File.Exists(srcPath) || !File.Exists(dstPath))
        {
            return;
        }

        using var db = Open(dstPath);
        Attach(db, srcPath);
        InWriteTransaction(db, () =>
        {
            FillIds(db, ids);
            foreach (var table in tables)
            {
                CopyRows(db, table, "thread_id");
            }
        });
    }

    private static void MergeState(
        string srcState,
        string dstState,
        IReadOnlyList<string> ids,
        string srcHome,
        IReadOnlyCollection<string> extraSrcHomes,
        string dstHome)
    {
        using var db = Open(dstState);
        Attach(db, srcState);
        InWriteTransaction(db, () =>
        {
            FillIds(db, ids);

            CopyAll(db, "thread_sections");
            var projectMap = MergeProjects(db);

            CopyRows(db, "threads", "id");

            foreach (var (from, to) in projectMap)
            {
                if (from == to)
                {
                    continue;
                }

                Exec(db, "UPDATE main.threads SET project_id = $to WHERE project_id = $from AND id IN (SELECT id FROM temp.merge_ids)",
                    ("$to", to), ("$from", from));
            }

            // rollout 文件已经复制到目标账号的目录树里，路径跟着改过去；
            // 不改的话目标账号的 thread/list 会把不在自己 CODEX_HOME\sessions 下的线程过滤掉。
            var rewrites = new List<(string Id, string Path)>();
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT id, rollout_path FROM main.threads WHERE id IN (SELECT id FROM temp.merge_ids)";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.GetString(0);
                    var path = reader.GetString(1);
                    var rewritten = RewriteRolloutPath(path, srcHome, dstHome);
                    if (string.Equals(rewritten, path, StringComparison.Ordinal))
                    {
                        foreach (var alt in extraSrcHomes)
                        {
                            var candidate = RewriteRolloutPath(path, alt, dstHome);
                            if (!string.Equals(candidate, path, StringComparison.Ordinal))
                            {
                                rewritten = candidate;
                                break;
                            }
                        }
                    }

                    if (!string.Equals(rewritten, path, StringComparison.Ordinal))
                    {
                        rewrites.Add((id, rewritten));
                    }
                }
            }

            foreach (var (id, path) in rewrites)
            {
                Exec(db, "UPDATE main.threads SET rollout_path = $p WHERE id = $id", ("$p", path), ("$id", id));
            }

            CopyRows(db, "thread_dynamic_tools", "thread_id");
            CopyRows(db, "thread_read_receipts", "thread_id");
            CopyRows(db, "thread_attachments", "thread_id");
            CopyRows(db, "thread_spawn_edges", "child_thread_id");
        });
    }

    /// <summary>
    /// 项目按根目录集合对齐：主账号已有同样根目录的项目就复用它的 id（否则侧边栏会出现两个同名项目），
    /// 没有才把副账号的项目搬过去，排在最后。返回 副账号项目 id → 主账号项目 id。
    /// </summary>
    private static Dictionary<string, string> MergeProjects(SqliteConnection db)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!TableExists(db, "src", "projects") || !TableExists(db, "main", "projects"))
        {
            return map;
        }

        var source = ReadProjects(db, "src");
        var target = ReadProjects(db, "main");

        var nextPosition = 0L;
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT COALESCE(MAX(position), -1) + 1 FROM main.projects";
            nextPosition = Convert.ToInt64(cmd.ExecuteScalar());
        }

        foreach (var (id, roots) in source)
        {
            var match = roots.Length == 0
                ? null
                : target.FirstOrDefault(kv => kv.Value == roots).Key;
            if (match is not null)
            {
                map[id] = match;
                continue;
            }

            if (!target.ContainsKey(id))
            {
                var columns = CommonColumns(db, "projects");
                var list = string.Join(", ", columns.Select(Quote));
                Exec(db, $"INSERT OR IGNORE INTO main.projects ({list}) SELECT {list} FROM src.projects WHERE id = $id", ("$id", id));
                Exec(db, "UPDATE main.projects SET position = $pos WHERE id = $id", ("$pos", nextPosition++), ("$id", id));

                var rootColumns = CommonColumns(db, "project_roots");
                if (rootColumns.Count > 0)
                {
                    var rootList = string.Join(", ", rootColumns.Select(Quote));
                    Exec(db, $"INSERT OR IGNORE INTO main.project_roots ({rootList}) SELECT {rootList} FROM src.project_roots WHERE project_id = $id", ("$id", id));
                }

                target[id] = roots;
            }

            map[id] = id;
        }

        return map;
    }

    /// <summary>项目 id → 规范化后的根目录集合（排序后用 | 连接，便于比较）。</summary>
    private static Dictionary<string, string> ReadProjects(SqliteConnection db, string schema)
    {
        var roots = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var hasRoots = TableExists(db, schema, "project_roots");

        using var cmd = db.CreateCommand();
        cmd.CommandText = hasRoots
            ? $"SELECT p.id, r.path FROM {schema}.projects p LEFT JOIN {schema}.project_roots r ON r.project_id = p.id"
            : $"SELECT id, NULL FROM {schema}.projects";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            if (!roots.TryGetValue(id, out var list))
            {
                roots[id] = list = new List<string>();
            }

            if (!reader.IsDBNull(1))
            {
                list.Add(NormalizeRoot(reader.GetString(1)));
            }
        }

        return roots.ToDictionary(
            kv => kv.Key,
            kv => string.Join("|", kv.Value.Distinct().OrderBy(p => p, StringComparer.Ordinal)),
            StringComparer.Ordinal);
    }

    private static string NormalizeRoot(string path)
    {
        var text = StripLongPrefix(path).Replace('/', '\\').TrimEnd('\\');
        return text.ToLowerInvariant();
    }

    /// <summary>副账号 CODEX_HOME\sessions\... → 主账号 CODEX_HOME\sessions\...；别的路径原样返回。</summary>
    internal static string RewriteRolloutPath(string path, string subHome, string mainHome)
    {
        var raw = StripLongPrefix(path);
        var home = StripLongPrefix(Path.GetFullPath(subHome)).TrimEnd('\\');

        foreach (var dir in RolloutDirs)
        {
            var prefix = home + "\\" + dir + "\\";
            if (raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return Path.Combine(mainHome, dir, raw[prefix.Length..]);
            }
        }

        return path;
    }

    private static string StripLongPrefix(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;

    // ------------------------------------------------------------------ SQL 工具

    private static SqliteConnection Open(string path)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 30,
        };

        var db = new SqliteConnection(builder.ToString());
        db.Open();
        Exec(db, "PRAGMA busy_timeout = 15000");
        return db;
    }

    private static void Attach(SqliteConnection db, string path) =>
        Exec(db, "ATTACH DATABASE $path AS src", ("$path", path));

    private static void InWriteTransaction(SqliteConnection db, Action body)
    {
        Exec(db, "BEGIN IMMEDIATE");
        try
        {
            body();
            Exec(db, "COMMIT");
        }
        catch
        {
            try { Exec(db, "ROLLBACK"); } catch { }
            throw;
        }
    }

    private static void FillIds(SqliteConnection db, IReadOnlyList<string> ids)
    {
        Exec(db, "CREATE TEMP TABLE IF NOT EXISTS merge_ids (id TEXT PRIMARY KEY)");
        Exec(db, "DELETE FROM temp.merge_ids");

        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO temp.merge_ids (id) VALUES ($id)";
        var parameter = cmd.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in ids)
        {
            parameter.Value = id;
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>按两边共有的列复制属于待合并线程的行。两边版本不同也不会因为多一列少一列失败。</summary>
    private static void CopyRows(SqliteConnection db, string table, string keyColumn)
    {
        var columns = CommonColumns(db, table);
        if (!columns.Contains(keyColumn, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        var list = string.Join(", ", columns.Select(Quote));
        Exec(db, $"INSERT OR IGNORE INTO main.{Quote(table)} ({list}) SELECT {list} FROM src.{Quote(table)} " +
                 $"WHERE {Quote(keyColumn)} IN (SELECT id FROM temp.merge_ids)");
    }

    private static void CopyAll(SqliteConnection db, string table)
    {
        var columns = CommonColumns(db, table);
        if (columns.Count == 0)
        {
            return;
        }

        var list = string.Join(", ", columns.Select(Quote));
        Exec(db, $"INSERT OR IGNORE INTO main.{Quote(table)} ({list}) SELECT {list} FROM src.{Quote(table)}");
    }

    private static List<string> CommonColumns(SqliteConnection db, string table)
    {
        var target = Columns(db, "main", table);
        var source = Columns(db, "src", table).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return target.Where(source.Contains).ToList();
    }

    private static List<string> Columns(SqliteConnection db, string schema, string table)
    {
        var columns = new List<string>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"PRAGMA {schema}.table_info({Quote(table)})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static bool TableExists(SqliteConnection db, string schema, string table)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT 1 FROM {schema}.sqlite_master WHERE type = 'table' AND name = $name";
        cmd.Parameters.AddWithValue("$name", table);
        return cmd.ExecuteScalar() is not null;
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    private static void Exec(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        cmd.ExecuteNonQuery();
    }
}
