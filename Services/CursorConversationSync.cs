using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// Cursor 离线按会话冷同步：把来源账号 state.vscdb 里选定的会话（composerHeaders + cursorDiskKV）
/// 搬运到目标账号，同时按工作区 URI 对齐 workspaceStorage 索引。
///
/// 安全约束：
///   - 来源库始终以 ReadOnly 打开，来源账号正在运行也能安全读取；
///   - 目标实例必须先关闭（由调用方检查），防止与运行中的 Electron 进程互相覆盖；
///   - 绝不触碰 ItemTable 中的 cursorAuth/*、secret:* 等登录凭证；
///   - 所有对 cursorDiskKV 的查询均走精确相等或主键范围扫描（&gt;= lo AND &lt; hi），
///     避免 LIKE 触发全表扫描（10 GB 级 state.vscdb 也能毫秒级提取单条会话）。
/// </summary>
public static class CursorConversationSync
{
    private const int MaxBatchComposers = 200;
    private const int MaxBlobsPerSync = 50_000;
    private const long MaxBlobBytesPerSync = 256L * 1024 * 1024;

    private static readonly Regex Hex64Regex = new(@"\b[0-9a-f]{64}\b", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly string[] ComposerKvPrefixes =
    {
        "bubbleId:",
        "checkpointId:",
        "composerConvHeaders:",
        "composerDraft:",
        "inlineDiff:",
        "codeBlockPartialInlineDiffFates:",
        "composerTranscriptHeightTail:",
        "composerRootWriterDiagnostic:",
        "ofsContent:",
    };

    public sealed record ConversationSummary(
        string ComposerId,
        string Name,
        string Subtitle,
        string WorkspaceId,
        string WorkspaceName,
        string Mode,
        long CreatedAt,
        long LastUpdatedAt,
        bool IsArchived,
        string SyncStatus);

    public sealed record SyncResult(
        int Conversations,
        int Subagents,
        int KvRows,
        int Blobs,
        int WorkspaceEntries,
        int UiKeysUpdated,
        IReadOnlyList<string> Notes);

    // ------------------------------------------------------------------ 列表查询

    /// <summary>
    /// 只读列出 sourceDataDir 中最近的顶层会话（排除 subagent），并对照 targetDataDir 标出同步状态：
    /// new（目标没有）/ updated（来源更新更晚）/ synced（目标已有且不旧于来源）。
    /// </summary>
    public static List<ConversationSummary> ListConversations(
        string sourceDataDir,
        string? targetDataDir,
        int limit = 60)
    {
        var sourceDb = StateDbReader.GetStateDbPath(sourceDataDir);
        if (!File.Exists(sourceDb))
        {
            return new List<ConversationSummary>();
        }

        limit = Math.Clamp(limit, 1, 200);
        var wsNames = ReadWorkspaceNames(sourceDataDir);
        var items = new List<(string Id, string Name, string Subtitle, string WsId, string WsName, string Mode, long CreatedAt, long UpdatedAt, bool Archived)>();

        using (var src = OpenReadOnly(sourceDb))
        {
            if (!TableExists(src, "composerHeaders"))
            {
                return new List<ConversationSummary>();
            }

            using var cmd = src.CreateCommand();
            cmd.CommandText =
                "SELECT composerId, workspaceId, createdAt, lastUpdatedAt, isArchived, value " +
                "FROM composerHeaders " +
                "WHERE COALESCE(isSubagent, 0) = 0 " +
                "ORDER BY COALESCE(lastUpdatedAt, createdAt, 0) DESC " +
                "LIMIT $limit";
            cmd.Parameters.AddWithValue("$limit", limit);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var cid = reader.IsDBNull(0) ? "" : reader.GetString(0);
                if (string.IsNullOrWhiteSpace(cid))
                {
                    continue;
                }

                var wsId = reader.IsDBNull(1) ? "" : reader.GetString(1);
                var createdAt = reader.IsDBNull(2) ? 0L : reader.GetInt64(2);
                var updatedAt = reader.IsDBNull(3) ? createdAt : reader.GetInt64(3);
                var archived = !reader.IsDBNull(4) && reader.GetInt64(4) != 0;
                var valueText = reader.IsDBNull(5) ? "" : RawToString(reader.GetValue(5));

                var (name, subtitle, mode) = ParseHeaderMeta(valueText, cid);
                var wsName = ResolveWorkspaceDisplayName(wsId, wsNames);
                items.Add((cid, name, subtitle, wsId, wsName, mode, createdAt, updatedAt, archived));
            }
        }

        var targetTimes = ReadTargetHeaderTimes(targetDataDir, items.Select(i => i.Id).ToList());
        var result = new List<ConversationSummary>(items.Count);

        foreach (var item in items)
        {
            var status = !targetTimes.TryGetValue(item.Id, out var targetUpdatedAt)
                ? "new"
                : item.UpdatedAt > targetUpdatedAt ? "updated" : "synced";

            result.Add(new ConversationSummary(
                item.Id,
                item.Name,
                item.Subtitle,
                item.WsId,
                item.WsName,
                item.Mode,
                item.CreatedAt,
                item.UpdatedAt,
                item.Archived,
                status));
        }

        return result;
    }

    // ------------------------------------------------------------------ 离线同步

    /// <summary>
    /// 把指定 composerIds 及其关联的 subagent、消息气泡、checkpoint、内容寻址 agentKv:blob
    /// 从 sourceDataDir 同步到 targetDataDir。调用方必须先确认目标 Cursor 实例已关闭。
    /// </summary>
    public static SyncResult SyncConversations(
        string sourceDataDir,
        string targetDataDir,
        IReadOnlyList<string> composerIds,
        bool includeUiState)
    {
        if (ShareLinks.PathsEqual(sourceDataDir, targetDataDir))
        {
            throw new InvalidOperationException("来源账号和目标账号不能是同一个。");
        }

        var sourceDbPath = StateDbReader.GetStateDbPath(sourceDataDir);
        var targetDbPath = StateDbReader.GetStateDbPath(targetDataDir);

        if (!File.Exists(sourceDbPath))
        {
            throw new InvalidOperationException("来源账号没有 state.vscdb。");
        }

        if (!File.Exists(targetDbPath))
        {
            throw new InvalidOperationException("目标账号尚未初始化（请先启动登录一次再同步）。");
        }

        var requestedIds = composerIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var notes = new List<string>();
        var copiedConversations = 0;
        var copiedSubagents = 0;
        var copiedKvRows = 0;
        var copiedBlobs = 0;
        var workspaceEntries = 0;

        if (requestedIds.Count > 0)
        {
            var workspaceMap = BuildWorkspaceMap(sourceDataDir, targetDataDir);

            using var src = OpenReadOnly(sourceDbPath);
            if (!TableExists(src, "composerHeaders") || !TableExists(src, "cursorDiskKV"))
            {
                throw new InvalidOperationException("来源账号的数据库结构不支持会话同步。");
            }

            // 1. 解析闭包：选中会话 + 它们关联的 subagentComposerIds / subComposerIds。
            var closure = ExpandComposerClosure(src, requestedIds, notes);
            var requestedSet = requestedIds.ToHashSet(StringComparer.Ordinal);

            // 2. 从来源只读提取全部行数据（composerHeaders + cursorDiskKV + agentKv:blob DAG）。
            var srcHeaderCols = GetColumns(src, "composerHeaders");
            var headerRows = new List<Dictionary<string, object?>>(closure.Count);
            var kvRows = new Dictionary<string, object?>(StringComparer.Ordinal);
            var blobQueue = new Queue<string>();
            var seenBlobs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var wsHeaderValues = new Dictionary<string, List<(string ComposerId, string ValueJson)>>(StringComparer.Ordinal);

            foreach (var cid in closure)
            {
                var header = ReadHeaderRow(src, srcHeaderCols, cid);
                if (header is not null)
                {
                    if (header.TryGetValue("workspaceId", out var rawWs) && rawWs is string srcWsId
                        && !string.IsNullOrWhiteSpace(srcWsId)
                        && !string.Equals(srcWsId, "empty-window", StringComparison.OrdinalIgnoreCase))
                    {
                        var mappedWsId = workspaceMap.TryGetValue(srcWsId, out var dstWs) ? dstWs : srcWsId;
                        header["workspaceId"] = mappedWsId;

                        if (header.TryGetValue("value", out var rawVal) && rawVal is not null)
                        {
                            var valStr = RawToString(rawVal);
                            if (!wsHeaderValues.TryGetValue(mappedWsId, out var list))
                            {
                                wsHeaderValues[mappedWsId] = list = new List<(string, string)>();
                            }

                            list.Add((cid, valStr));
                        }

                        EnsureWorkspaceJsonCopied(sourceDataDir, targetDataDir, srcWsId, mappedWsId);
                    }

                    headerRows.Add(header);
                    if (requestedSet.Contains(cid))
                    {
                        copiedConversations++;
                    }
                    else
                    {
                        copiedSubagents++;
                    }
                }

                // 精确读取 composerData:<cid>
                var composerKey = "composerData:" + cid;
                if (TryReadKvRow(src, composerKey, out var composerVal))
                {
                    kvRows[composerKey] = composerVal;
                    EnqueueBlobsFromComposerData(composerVal, blobQueue, seenBlobs);
                }

                // 索引范围扫描其余关联前缀
                foreach (var prefix in ComposerKvPrefixes)
                {
                    var lo = prefix + cid;
                    var hi = IncrementPrefix(lo);
                    if (hi is null)
                    {
                        continue;
                    }

                    foreach (var (k, v) in ReadKvRange(src, lo, hi))
                    {
                        // 过滤前缀碰撞：要求恰好等于 prefix+cid 或紧跟 ':'
                        if (k.Length > lo.Length && k[lo.Length] != ':')
                        {
                            continue;
                        }

                        kvRows[k] = v;
                    }
                }
            }

            // 3. BFS 沿 Merkle DAG 收集所有被引用的 agentKv:blob:<sha256>
            long totalBlobBytes = 0;
            var hitCap = false;
            while (blobQueue.Count > 0)
            {
                if (copiedBlobs >= MaxBlobsPerSync || totalBlobBytes >= MaxBlobBytesPerSync)
                {
                    hitCap = true;
                    break;
                }

                var hash = blobQueue.Dequeue();
                var blobKey = "agentKv:blob:" + hash;
                if (kvRows.ContainsKey(blobKey))
                {
                    continue;
                }

                if (!TryReadKvRow(src, blobKey, out var blobVal) || blobVal is null)
                {
                    continue;
                }

                var bytes = RawToBytes(blobVal);
                kvRows[blobKey] = blobVal;
                copiedBlobs++;
                totalBlobBytes += bytes.Length;

                EnqueueBlobsFromPayload(bytes, blobQueue, seenBlobs);
            }

            if (hitCap)
            {
                notes.Add($"上下文块达到单次上限（{MaxBlobsPerSync} 块 / 256 MB），已截断多余历史引用");
            }

            // 4. 一次性事务写入目标库（只写 composerHeaders 与 cursorDiskKV，绝不写 ItemTable 凭证）。
            using var dst = OpenReadWrite(targetDbPath);
            EnsureTargetSchema(src, dst);

            var dstHeaderCols = GetColumns(dst, "composerHeaders").ToHashSet(StringComparer.OrdinalIgnoreCase);
            var commonCols = srcHeaderCols.Where(dstHeaderCols.Contains).ToList();

            using (var tx = dst.BeginTransaction())
            {
                if (commonCols.Count > 0 && headerRows.Count > 0)
                {
                    var colList = string.Join(", ", commonCols.Select(Quote));
                    var paramList = string.Join(", ", commonCols.Select((_, i) => $"$p{i}"));

                    using var insertHeader = dst.CreateCommand();
                    insertHeader.Transaction = tx;
                    insertHeader.CommandText =
                        $"INSERT OR REPLACE INTO composerHeaders ({colList}) VALUES ({paramList})";

                    var parameters = commonCols
                        .Select((_, i) =>
                        {
                            var p = new SqliteParameter($"$p{i}", DBNull.Value);
                            insertHeader.Parameters.Add(p);
                            return p;
                        })
                        .ToList();

                    foreach (var row in headerRows)
                    {
                        for (var i = 0; i < commonCols.Count; i++)
                        {
                            var col = commonCols[i];
                            row.TryGetValue(col, out var val);
                            parameters[i].Value = val ?? DBNull.Value;
                        }

                        insertHeader.ExecuteNonQuery();
                    }
                }

                using var insertKv = dst.CreateCommand();
                insertKv.Transaction = tx;
                insertKv.CommandText =
                    "INSERT OR REPLACE INTO cursorDiskKV (key, value) VALUES ($k, $v)";
                var kParam = new SqliteParameter("$k", DBNull.Value);
                var vParam = new SqliteParameter("$v", DBNull.Value);
                insertKv.Parameters.Add(kParam);
                insertKv.Parameters.Add(vParam);

                foreach (var (key, value) in kvRows)
                {
                    if (!IsSafeDiskKvKey(key))
                    {
                        continue;
                    }

                    kParam.Value = key;
                    vParam.Value = value ?? DBNull.Value;
                    insertKv.ExecuteNonQuery();
                    copiedKvRows++;
                }

                tx.Commit();
            }

            // 5. 若目标已有对应的 workspaceStorage state.vscdb，把会话摘要同步进它的 composer.composerData。
            foreach (var (dstWsId, entries) in wsHeaderValues)
            {
                workspaceEntries += MergeWorkspaceComposerData(targetDataDir, dstWsId, entries);
            }
        }

        // 6. 可选：合并去重白名单 UI 状态（最近项目、终端历史、Glass 项目列表）。
        var uiUpdated = 0;
        if (includeUiState)
        {
            var ui = SessionSync.Sync(sourceDataDir, targetDataDir, mergeExisting: true);
            uiUpdated = ui.Copied + ui.Merged;
            if (!string.IsNullOrWhiteSpace(ui.Error))
            {
                notes.Add("UI 状态同步失败：" + ui.Error);
            }
        }

        return new SyncResult(
            copiedConversations,
            copiedSubagents,
            copiedKvRows,
            copiedBlobs,
            workspaceEntries,
            uiUpdated,
            notes);
    }

    public static string FormatSummary(SyncResult r)
    {
        var parts = new List<string>();
        if (r.Conversations > 0)
        {
            var sub = r.Subagents > 0 ? $"（含 {r.Subagents} 个子代理）" : "";
            parts.Add($"同步了 {r.Conversations} 条会话{sub}");
        }

        if (r.Blobs > 0)
        {
            parts.Add($"{r.Blobs} 个上下文块");
        }

        if (r.UiKeysUpdated > 0)
        {
            parts.Add($"合并 {r.UiKeysUpdated} 项界面状态");
        }

        var text = parts.Count > 0
            ? string.Join("，", parts) + "；重启目标账号后生效"
            : "没有需要更新的会话或界面状态。";

        if (r.Notes.Count > 0)
        {
            text += "（" + string.Join("；", r.Notes) + "）";
        }

        return text;
    }

    // ------------------------------------------------------------------ 闭包与 Blob DAG

    private static List<string> ExpandComposerClosure(
        SqliteConnection src,
        IReadOnlyList<string> seeds,
        ICollection<string> notes)
    {
        var result = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(seeds);

        while (queue.Count > 0)
        {
            if (result.Count >= MaxBatchComposers)
            {
                notes.Add($"单次最多同步 {MaxBatchComposers} 条会话（含子代理），已截断超出部分");
                break;
            }

            var cid = queue.Dequeue();
            if (!visited.Add(cid))
            {
                continue;
            }

            result.Add(cid);

            if (!TryReadKvRow(src, "composerData:" + cid, out var raw) || raw is null)
            {
                continue;
            }

            try
            {
                if (JsonNode.Parse(RawToString(raw)) is not JsonObject obj)
                {
                    continue;
                }

                EnqueueStringArray(obj["subagentComposerIds"], queue, visited);
                EnqueueStringArray(obj["subComposerIds"], queue, visited);
            }
            catch
            {
                // 单个 JSON 解析异常不阻塞主流程。
            }
        }

        return result;
    }

    private static void EnqueueStringArray(JsonNode? node, Queue<string> queue, HashSet<string> visited)
    {
        if (node is not JsonArray arr)
        {
            return;
        }

        foreach (var item in arr)
        {
            try
            {
                var id = item?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(id) && !visited.Contains(id!))
                {
                    queue.Enqueue(id!);
                }
            }
            catch
            {
                // 忽略非字符串元素。
            }
        }
    }

    private static void EnqueueBlobsFromComposerData(
        object? rawComposerData,
        Queue<string> queue,
        HashSet<string> seen)
    {
        if (rawComposerData is null)
        {
            return;
        }

        var text = RawToString(rawComposerData);
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        try
        {
            if (JsonNode.Parse(text) is JsonObject obj
                && obj["conversationState"] is JsonValue csVal
                && csVal.TryGetValue<string>(out var cs)
                && !string.IsNullOrEmpty(cs)
                && cs[0] == '~')
            {
                var decoded = Convert.FromBase64String(cs[1..]);
                foreach (var hash in ExtractProtobuf32ByteHashes(decoded, depth: 0))
                {
                    if (seen.Add(hash))
                    {
                        queue.Enqueue(hash);
                    }
                }
            }
        }
        catch
        {
            // Base64 或 JSON 解析失败时继续走正则兜底。
        }

        foreach (Match match in Hex64Regex.Matches(text))
        {
            var h = match.Value;
            if (seen.Add(h))
            {
                queue.Enqueue(h);
            }
        }
    }

    private static void EnqueueBlobsFromPayload(byte[] payload, Queue<string> queue, HashSet<string> seen)
    {
        if (payload.Length == 0)
        {
            return;
        }

        foreach (var hash in ExtractProtobuf32ByteHashes(payload, depth: 0))
        {
            if (seen.Add(hash))
            {
                queue.Enqueue(hash);
            }
        }

        // 若载荷看起来包含 ASCII JSON/文本，也扫描 64 位小写十六进制哈希。
        if (payload.Length <= 512 * 1024 && LooksTextual(payload))
        {
            var text = Encoding.UTF8.GetString(payload);
            foreach (Match match in Hex64Regex.Matches(text))
            {
                var h = match.Value;
                if (seen.Add(h))
                {
                    queue.Enqueue(h);
                }
            }
        }
    }

    /// <summary>
    /// 轻量解析 protobuf 线格式：提取所有 length-delimited 且长度恰好为 32 字节的字段（SHA-256 哈希），
    /// 并对更长的 length-delimited 块有限递归（Cursor 的 conversationState 和 agentKv:blob 用它组织 DAG）。
    /// </summary>
    internal static HashSet<string> ExtractProtobuf32ByteHashes(ReadOnlySpan<byte> data, int depth)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (depth > 4 || data.Length < 2)
        {
            return result;
        }

        var i = 0;
        var n = data.Length;

        while (i < n)
        {
            if (!TryReadVarint(data, ref i, out var tag) || tag == 0)
            {
                break;
            }

            var wire = (int)(tag & 7);
            switch (wire)
            {
                case 0: // varint
                    if (!TryReadVarint(data, ref i, out _))
                    {
                        return result;
                    }

                    break;

                case 1: // 64-bit
                    if (i + 8 > n) return result;
                    i += 8;
                    break;

                case 2: // length-delimited
                    if (!TryReadVarint(data, ref i, out var lenU64) || lenU64 > (ulong)(n - i))
                    {
                        return result;
                    }

                    var len = (int)lenU64;
                    var slice = data.Slice(i, len);
                    i += len;

                    if (len == 32)
                    {
                        result.Add(Convert.ToHexString(slice).ToLowerInvariant());
                    }
                    else if (len > 32 && depth < 4)
                    {
                        foreach (var nested in ExtractProtobuf32ByteHashes(slice, depth + 1))
                        {
                            result.Add(nested);
                        }
                    }

                    break;

                case 5: // 32-bit
                    if (i + 4 > n) return result;
                    i += 4;
                    break;

                default:
                    // 不是合法 protobuf（比如纯文本/JSON），提前退出，零副作用。
                    return result;
            }
        }

        return result;
    }

    private static bool TryReadVarint(ReadOnlySpan<byte> data, ref int index, out ulong value)
    {
        value = 0;
        var shift = 0;
        while (index < data.Length && shift <= 63)
        {
            var b = data[index++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return true;
            }

            shift += 7;
        }

        return false;
    }

    private static bool LooksTextual(byte[] bytes)
    {
        var sample = Math.Min(bytes.Length, 128);
        var printable = 0;
        for (var i = 0; i < sample; i++)
        {
            var b = bytes[i];
            if (b == 0) return false;
            if (b is >= 0x20 and <= 0x7E || b is 0x09 or 0x0A or 0x0D || b >= 0x80)
            {
                printable++;
            }
        }

        return printable * 10 >= sample * 8;
    }

    // ------------------------------------------------------------------ Workspace 对齐

    private static Dictionary<string, string> BuildWorkspaceMap(string sourceDataDir, string targetDataDir)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var srcUris = ReadWorkspaceUris(sourceDataDir);
        var dstUris = ReadWorkspaceUris(targetDataDir);

        var dstByUri = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (wsId, uri) in dstUris)
        {
            if (!dstByUri.ContainsKey(uri))
            {
                dstByUri[uri] = wsId;
            }
        }

        foreach (var (srcWsId, uri) in srcUris)
        {
            if (dstByUri.TryGetValue(uri, out var dstWsId))
            {
                map[srcWsId] = dstWsId;
            }
        }

        return map;
    }

    private static void EnsureWorkspaceJsonCopied(
        string sourceDataDir,
        string targetDataDir,
        string srcWsId,
        string dstWsId)
    {
        try
        {
            var srcJson = Path.Combine(sourceDataDir, "User", "workspaceStorage", srcWsId, "workspace.json");
            var dstJson = Path.Combine(targetDataDir, "User", "workspaceStorage", dstWsId, "workspace.json");
            if (!File.Exists(srcJson) || File.Exists(dstJson))
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(dstJson)!);
            File.Copy(srcJson, dstJson, overwrite: false);
        }
        catch
        {
            // workspace.json 复制失败不影响主库里的会话数据。
        }
    }

    private static int MergeWorkspaceComposerData(
        string targetDataDir,
        string dstWsId,
        List<(string ComposerId, string ValueJson)> entries)
    {
        var wsDb = Path.Combine(targetDataDir, "User", "workspaceStorage", dstWsId, "state.vscdb");
        if (!File.Exists(wsDb) || entries.Count == 0)
        {
            return 0;
        }

        try
        {
            using var db = OpenReadWrite(wsDb);
            if (!TableExists(db, "ItemTable"))
            {
                return 0;
            }

            using var tx = db.BeginTransaction();
            string? existingRaw = null;
            using (var sel = db.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT value FROM ItemTable WHERE key = 'composer.composerData'";
                var raw = sel.ExecuteScalar();
                if (raw is not null and not DBNull)
                {
                    existingRaw = RawToString(raw);
                }
            }

            JsonObject root;
            if (!string.IsNullOrWhiteSpace(existingRaw) && JsonNode.Parse(existingRaw) is JsonObject parsed)
            {
                root = parsed;
            }
            else
            {
                root = new JsonObject
                {
                    ["allComposers"] = new JsonArray(),
                    ["selectedComposerIds"] = new JsonArray(),
                    ["lastFocusedComposerIds"] = new JsonArray(),
                };
            }

            if (root["allComposers"] is not JsonArray allComposers)
            {
                allComposers = new JsonArray();
                root["allComposers"] = allComposers;
            }

            var indexById = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < allComposers.Count; i++)
            {
                var existingId = ReadJsonString(allComposers[i]?["composerId"]);
                if (!string.IsNullOrWhiteSpace(existingId))
                {
                    indexById[existingId!] = i;
                }
            }

            var updated = 0;
            foreach (var (cid, valJson) in entries)
            {
                JsonNode? entryNode;
                try
                {
                    entryNode = JsonNode.Parse(valJson);
                }
                catch
                {
                    continue;
                }

                if (entryNode is not JsonObject obj)
                {
                    continue;
                }

                if (indexById.TryGetValue(cid, out var idx))
                {
                    allComposers[idx] = obj;
                }
                else
                {
                    allComposers.Add(obj);
                    indexById[cid] = allComposers.Count - 1;
                }

                updated++;
            }

            if (updated > 0)
            {
                using var upsert = db.CreateCommand();
                upsert.Transaction = tx;
                upsert.CommandText =
                    "INSERT INTO ItemTable (key, value) VALUES ('composer.composerData', $v) " +
                    "ON CONFLICT(key) DO UPDATE SET value = excluded.value";
                upsert.Parameters.AddWithValue("$v", root.ToJsonString(CompactJson));
                upsert.ExecuteNonQuery();
            }

            tx.Commit();
            return updated;
        }
        catch
        {
            return 0;
        }
    }

    private static Dictionary<string, string> ReadWorkspaceUris(string dataDir)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var wsRoot = Path.Combine(dataDir, "User", "workspaceStorage");
        if (!Directory.Exists(wsRoot))
        {
            return result;
        }

        try
        {
            foreach (var dir in Directory.GetDirectories(wsRoot))
            {
                var wsId = Path.GetFileName(dir);
                var jsonPath = Path.Combine(dir, "workspace.json");
                if (!File.Exists(jsonPath))
                {
                    continue;
                }

                try
                {
                    if (JsonNode.Parse(File.ReadAllText(jsonPath)) is not JsonObject obj)
                    {
                        continue;
                    }

                    var rawUri = ReadJsonString(obj["folder"]) ?? ReadJsonString(obj["workspace"]);
                    if (!string.IsNullOrWhiteSpace(rawUri))
                    {
                        result[wsId] = NormalizeUri(rawUri!);
                    }
                }
                catch
                {
                    // 忽略损坏的 workspace.json。
                }
            }
        }
        catch
        {
            // 目录不可读时返回空映射。
        }

        return result;
    }

    private static Dictionary<string, string> ReadWorkspaceNames(string dataDir)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (wsId, uri) in ReadWorkspaceUris(dataDir))
        {
            var trimmed = uri.TrimEnd('/', '\\');
            var slash = trimmed.LastIndexOfAny(new[] { '/', '\\' });
            var label = slash >= 0 && slash < trimmed.Length - 1 ? trimmed[(slash + 1)..] : trimmed;
            if (!string.IsNullOrWhiteSpace(label))
            {
                result[wsId] = label;
            }
        }

        return result;
    }

    private static string ResolveWorkspaceDisplayName(string wsId, Dictionary<string, string> wsNames)
    {
        if (string.IsNullOrWhiteSpace(wsId) || string.Equals(wsId, "empty-window", StringComparison.OrdinalIgnoreCase))
        {
            return "空窗口";
        }

        if (wsNames.TryGetValue(wsId, out var name))
        {
            return name;
        }

        return wsId.Length > 10 ? wsId[..10] : wsId;
    }

    private static string NormalizeUri(string rawUri)
    {
        try
        {
            var text = Uri.UnescapeDataString(rawUri.Trim());
            return text.Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
        }
        catch
        {
            return rawUri.Trim().ToLowerInvariant();
        }
    }

    // ------------------------------------------------------------------ SQLite 辅助

    private static Dictionary<string, long> ReadTargetHeaderTimes(string? targetDataDir, List<string> ids)
    {
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(targetDataDir) || ids.Count == 0)
        {
            return map;
        }

        var dbPath = StateDbReader.GetStateDbPath(targetDataDir);
        if (!File.Exists(dbPath))
        {
            return map;
        }

        try
        {
            using var db = OpenReadOnly(dbPath);
            if (!TableExists(db, "composerHeaders"))
            {
                return map;
            }

            using var cmd = db.CreateCommand();
            var placeholders = string.Join(",", ids.Select((_, i) => $"$id{i}"));
            cmd.CommandText =
                $"SELECT composerId, COALESCE(lastUpdatedAt, createdAt, 0) FROM composerHeaders WHERE composerId IN ({placeholders})";
            for (var i = 0; i < ids.Count; i++)
            {
                cmd.Parameters.AddWithValue($"$id{i}", ids[i]);
            }

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                map[reader.GetString(0)] = reader.GetInt64(1);
            }
        }
        catch
        {
            // 目标库暂不可读时按未同步处理。
        }

        return map;
    }

    private static Dictionary<string, object?>? ReadHeaderRow(
        SqliteConnection db,
        IReadOnlyList<string> cols,
        string composerId)
    {
        if (cols.Count == 0)
        {
            return null;
        }

        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT {string.Join(", ", cols.Select(Quote))} FROM composerHeaders WHERE composerId = $id";
        cmd.Parameters.AddWithValue("$id", composerId);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < cols.Count; i++)
        {
            row[cols[i]] = reader.IsDBNull(i) ? null : reader.GetValue(i);
        }

        return row;
    }

    private static bool TryReadKvRow(SqliteConnection db, string key, out object? value)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT value FROM cursorDiskKV WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            value = null;
            return false;
        }

        value = reader.IsDBNull(0) ? null : reader.GetValue(0);
        return true;
    }

    private static List<(string Key, object? Value)> ReadKvRange(SqliteConnection db, string lo, string hi)
    {
        var rows = new List<(string, object?)>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM cursorDiskKV WHERE key >= $lo AND key < $hi";
        cmd.Parameters.AddWithValue("$lo", lo);
        cmd.Parameters.AddWithValue("$hi", hi);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            rows.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetValue(1)));
        }

        return rows;
    }

    private static void EnsureTargetSchema(SqliteConnection src, SqliteConnection dst)
    {
        foreach (var table in new[] { "composerHeaders", "cursorDiskKV" })
        {
            if (TableExists(dst, table))
            {
                continue;
            }

            using var sel = src.CreateCommand();
            sel.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = $name";
            sel.Parameters.AddWithValue("$name", table);
            if (sel.ExecuteScalar() is string ddl && !string.IsNullOrWhiteSpace(ddl))
            {
                using var create = dst.CreateCommand();
                create.CommandText = ddl;
                create.ExecuteNonQuery();
            }
        }
    }

    private static bool IsSafeDiskKvKey(string key) =>
        !string.IsNullOrWhiteSpace(key)
        && !key.Contains("cursorAuth", StringComparison.OrdinalIgnoreCase)
        && !key.Contains("auth0", StringComparison.OrdinalIgnoreCase)
        && !key.Contains("oauth2", StringComparison.OrdinalIgnoreCase)
        && !key.StartsWith("secret:", StringComparison.OrdinalIgnoreCase);

    private static (string Name, string Subtitle, string Mode) ParseHeaderMeta(string valueJson, string composerId)
    {
        var fallbackName = "会话 " + (composerId.Length > 8 ? composerId[..8] : composerId);
        if (string.IsNullOrWhiteSpace(valueJson))
        {
            return (fallbackName, "", "");
        }

        try
        {
            if (JsonNode.Parse(valueJson) is JsonObject obj)
            {
                var name = ReadJsonString(obj["name"]) ?? ReadJsonString(obj["subtitle"]) ?? fallbackName;
                var subtitle = ReadJsonString(obj["subtitle"]) ?? "";
                if (string.Equals(subtitle, name, StringComparison.Ordinal))
                {
                    subtitle = "";
                }

                var mode = ReadJsonString(obj["unifiedMode"]) ?? ReadJsonString(obj["forceMode"]) ?? "";
                return (name, subtitle, mode);
            }
        }
        catch
        {
            // 忽略 JSON 异常。
        }

        return (fallbackName, "", "");
    }

    /// <summary>生成严格大于所有以 prefix 开头字符串的最小上界，让 SQLite 走索引范围扫描。</summary>
    internal static string? IncrementPrefix(string prefix)
    {
        if (string.IsNullOrEmpty(prefix))
        {
            return null;
        }

        var chars = prefix.ToCharArray();
        for (var i = chars.Length - 1; i >= 0; i--)
        {
            if (chars[i] < char.MaxValue)
            {
                chars[i] = (char)(chars[i] + 1);
                return new string(chars, 0, i + 1);
            }
        }

        return null;
    }

    private static SqliteConnection OpenReadOnly(string path)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
            DefaultTimeout = 15,
        };
        var db = new SqliteConnection(builder.ToString());
        db.Open();
        return db;
    }

    private static SqliteConnection OpenReadWrite(string path)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 20,
        };
        var db = new SqliteConnection(builder.ToString());
        db.Open();
        using var pragma = db.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 15000";
        pragma.ExecuteNonQuery();
        return db;
    }

    private static bool TableExists(SqliteConnection db, string table)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name";
        cmd.Parameters.AddWithValue("$name", table);
        return cmd.ExecuteScalar() is not null;
    }

    private static List<string> GetColumns(SqliteConnection db, string table)
    {
        var cols = new List<string>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({Quote(table)})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            cols.Add(reader.GetString(1));
        }

        return cols;
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    private static string RawToString(object raw) => raw switch
    {
        string s => s,
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        _ => raw.ToString() ?? string.Empty,
    };

    private static byte[] RawToBytes(object raw) => raw switch
    {
        byte[] bytes => bytes,
        string s => Encoding.UTF8.GetBytes(s),
        _ => Encoding.UTF8.GetBytes(raw.ToString() ?? string.Empty),
    };

    private static string? ReadJsonString(JsonNode? node)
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
