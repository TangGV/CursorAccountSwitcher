using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// 同步「会话体验类」数据：最近打开的项目、终端历史、编辑器布局等。
///
/// 这些键存在各自数据目录的 state.vscdb 里，不同账号默认是空白的。
/// 只同步白名单内的 UI 状态键，绝不触碰 cursorAuth/* 登录凭证和
/// 任何带账号 ID 的 key（避免把 A 账号的 ID 写到 B 账号里）。
/// </summary>
public static class SessionSync
{
    /// <summary>
    /// 允许同步的 key（白名单）。全部是纯 UI 状态，不含账号身份信息。
    /// </summary>
    private static readonly string[] WhitelistedKeys =
    {
        "history.recentlyOpenedPathsList",
        "workspaceMetadata.entries",
        "terminal.history.entries.commands",
        "terminal.history.entries.dirs",
        "cursor/glass.additionalProjects",
        "workbench.customize.primitiveSourceSnapshot.mcps.v3",
        "workbench.customize.primitiveSourceSnapshot.subagents.v3",
    };

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>判断某个 key 是否允许同步：白名单内，且不含账号相关标记。</summary>
    private static bool IsSyncable(string key)
    {
        if (!WhitelistedKeys.Contains(key))
        {
            return false;
        }

        // 防御性检查：任何带 auth0 / google-oauth2 等身份标记的键都不碰。
        return !key.Contains("auth0", StringComparison.OrdinalIgnoreCase)
               && !key.Contains("oauth2", StringComparison.OrdinalIgnoreCase)
               && !key.Contains("cursorAuth", StringComparison.OrdinalIgnoreCase)
               && !key.StartsWith("secret:", StringComparison.OrdinalIgnoreCase);
    }

    public sealed record SessionSyncResult(int Copied, int Skipped, string? Error, int Merged = 0);

    /// <summary>
    /// 把主账号的会话类 UI 状态复制到目标账号（启动前自动调用）。
    /// 目标已有值且非空时跳过（保留目标账号自己的使用轨迹），只在目标为空时填充。
    /// </summary>
    public static SessionSyncResult SyncFromMain(string mainDataDir, string targetDataDir) =>
        Sync(mainDataDir, targetDataDir, mergeExisting: false);

    /// <summary>
    /// 把来源账号的白名单 UI 状态同步到目标账号。
    /// <paramref name="mergeExisting"/> 为 true 时，对列表类键做增量合并去重（保留目标原有顺序，把来源缺失项补进去），
    /// 而不是目标非空就跳过。调用方负责确认目标实例没在运行。
    /// </summary>
    public static SessionSyncResult Sync(string sourceDataDir, string targetDataDir, bool mergeExisting)
    {
        var sourceDb = Path.Combine(sourceDataDir, "User", "globalStorage", "state.vscdb");
        var targetDb = Path.Combine(targetDataDir, "User", "globalStorage", "state.vscdb");

        if (ShareLinks.PathsEqual(sourceDb, targetDb))
        {
            return new SessionSyncResult(0, 0, null);
        }

        if (!File.Exists(sourceDb))
        {
            return new SessionSyncResult(0, 0, "来源账号 state.vscdb 不存在");
        }

        // 目标库必须已存在（即目标实例至少启动过一次），否则不主动创建，
        // 交给 Cursor 自己初始化，避免写出结构不完整的库。
        if (!File.Exists(targetDb))
        {
            return new SessionSyncResult(0, 0, "目标账号尚未初始化");
        }

        var copied = 0;
        var merged = 0;
        var skipped = 0;

        try
        {
            var values = ReadWhitelisted(sourceDb);
            if (values.Count == 0)
            {
                return new SessionSyncResult(0, 0, null);
            }

            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = targetDb,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                DefaultTimeout = 15,
            };

            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();

            using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout = 10000";
                pragma.ExecuteNonQuery();
            }

            using var tx = connection.BeginTransaction();
            foreach (var (key, value) in values)
            {
                if (!IsSyncable(key))
                {
                    continue;
                }

                var existing = ReadSingleValue(connection, tx, key);
                if (!string.IsNullOrWhiteSpace(existing))
                {
                    if (!mergeExisting || !TryMergeValue(key, existing!, value, out var combined))
                    {
                        skipped++;
                        continue;
                    }

                    UpsertItem(connection, tx, key, combined);
                    merged++;
                    continue;
                }

                UpsertItem(connection, tx, key, value);
                copied++;
            }

            tx.Commit();
        }
        catch (Exception ex)
        {
            return new SessionSyncResult(copied, skipped, ex.Message, merged);
        }

        return new SessionSyncResult(copied, skipped, null, merged);
    }

    private static void UpsertItem(SqliteConnection connection, SqliteTransaction tx, string key, string value)
    {
        using var insert = connection.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText =
            "INSERT INTO ItemTable (key, value) VALUES ($k, $v) " +
            "ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        insert.Parameters.AddWithValue("$k", key);
        insert.Parameters.AddWithValue("$v", value);
        insert.ExecuteNonQuery();
    }

    private static Dictionary<string, string> ReadWhitelisted(string dbPath)
    {
        var result = new Dictionary<string, string>();

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
            DefaultTimeout = 15,
        };

        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();

        using var command = connection.CreateCommand();
        var placeholders = string.Join(",", WhitelistedKeys.Select((_, i) => $"$k{i}"));
        command.CommandText = $"SELECT key, value FROM ItemTable WHERE key IN ({placeholders})";
        for (var i = 0; i < WhitelistedKeys.Length; i++)
        {
            command.Parameters.AddWithValue($"$k{i}", WhitelistedKeys[i]);
        }

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetString(0);
            var value = RawToString(reader.GetValue(1));

            if (!string.IsNullOrWhiteSpace(value))
            {
                result[key] = value;
            }
        }

        return result;
    }

    private static string? ReadSingleValue(SqliteConnection connection, SqliteTransaction tx, string key)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT value FROM ItemTable WHERE key = $k";
        command.Parameters.AddWithValue("$k", key);

        var raw = command.ExecuteScalar();
        return raw is null or DBNull ? null : RawToString(raw);
    }

    private static string RawToString(object raw) => raw switch
    {
        string s => s,
        byte[] bytes => System.Text.Encoding.UTF8.GetString(bytes),
        _ => raw.ToString() ?? string.Empty,
    };

    // ------------------------------------------------------------------ JSON 合并去重

    /// <summary>
    /// 把来源的列表项增量合并进目标已有 JSON，保留目标原有条目，只追加来源里目标没有的项。
    /// 没有新增任何项、或该键不支持合并时返回 false（不触发多余写入）。
    /// </summary>
    internal static bool TryMergeValue(string key, string existingJson, string sourceJson, out string mergedJson)
    {
        mergedJson = existingJson;

        try
        {
            return key switch
            {
                "history.recentlyOpenedPathsList" => MergeObjectEntries(
                    existingJson, sourceJson, RecentlyOpenedKey, maxItems: 500, out mergedJson),
                "workspaceMetadata.entries" => MergeObjectEntries(
                    existingJson, sourceJson, WorkspaceMetaKey, maxItems: 200, out mergedJson),
                "terminal.history.entries.commands" or "terminal.history.entries.dirs" => MergeObjectEntries(
                    existingJson, sourceJson, TerminalEntryKey, maxItems: 200, out mergedJson),
                "cursor/glass.additionalProjects" => MergeTopLevelArray(
                    existingJson, sourceJson, GlassProjectKey, maxItems: 200, out mergedJson),
                _ => false,
            };
        }
        catch
        {
            return false;
        }
    }

    private static bool MergeObjectEntries(
        string existingJson,
        string sourceJson,
        Func<JsonNode?, string?> keySelector,
        int maxItems,
        out string mergedJson)
    {
        mergedJson = existingJson;

        if (JsonNode.Parse(existingJson) is not JsonObject dstObj
            || JsonNode.Parse(sourceJson) is not JsonObject srcObj
            || dstObj["entries"] is not JsonArray dstEntries
            || srcObj["entries"] is not JsonArray srcEntries)
        {
            return false;
        }

        if (!AppendMissing(dstEntries, srcEntries, keySelector, maxItems))
        {
            return false;
        }

        mergedJson = dstObj.ToJsonString(CompactJson);
        return true;
    }

    private static bool MergeTopLevelArray(
        string existingJson,
        string sourceJson,
        Func<JsonNode?, string?> keySelector,
        int maxItems,
        out string mergedJson)
    {
        mergedJson = existingJson;

        if (JsonNode.Parse(existingJson) is not JsonArray dstArray
            || JsonNode.Parse(sourceJson) is not JsonArray srcArray)
        {
            return false;
        }

        if (!AppendMissing(dstArray, srcArray, keySelector, maxItems))
        {
            return false;
        }

        mergedJson = dstArray.ToJsonString(CompactJson);
        return true;
    }

    private static bool AppendMissing(
        JsonArray dst,
        JsonArray src,
        Func<JsonNode?, string?> keySelector,
        int maxItems)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in dst)
        {
            var k = keySelector(item);
            if (!string.IsNullOrWhiteSpace(k))
            {
                seen.Add(k!);
            }
        }

        var added = 0;
        foreach (var item in src)
        {
            if (dst.Count >= maxItems)
            {
                break;
            }

            if (item is null)
            {
                continue;
            }

            var k = keySelector(item);
            if (string.IsNullOrWhiteSpace(k) || !seen.Add(k!))
            {
                continue;
            }

            dst.Add(item.DeepClone());
            added++;
        }

        return added > 0;
    }

    private static string? RecentlyOpenedKey(JsonNode? node)
    {
        if (node is not JsonObject obj) return null;
        return ReadString(obj["folderUri"])
               ?? ReadString(obj["fileUri"])
               ?? ReadString(obj["workspace"]?["configPath"]);
    }

    private static string? WorkspaceMetaKey(JsonNode? node)
    {
        if (node is not JsonObject obj) return null;
        return ReadString(obj["workspaceId"]) ?? ReadString(obj["folderUri"]);
    }

    private static string? TerminalEntryKey(JsonNode? node)
    {
        if (node is not JsonObject obj) return null;
        return ReadString(obj["key"]);
    }

    private static string? GlassProjectKey(JsonNode? node)
    {
        if (node is not JsonObject obj) return null;
        return ReadString(obj["id"]) ?? ReadString(obj["name"]);
    }

    private static string? ReadString(JsonNode? node)
    {
        try
        {
            var text = node?.GetValue<string>();
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        catch
        {
            return null;
        }
    }
}
