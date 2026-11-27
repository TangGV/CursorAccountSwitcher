using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CursorAccountSwitcher.Models;
using Microsoft.Data.Sqlite;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// 纯离线本地用量与额度分析引擎（零网络请求，绝不调用任何远端或本地服务接口）。
///
/// 数据来源完全来自本机磁盘（只读）：
///   - Codex：
///     1. CODEX_HOME\sessions\**\*.jsonl 中 token_count 事件自带的 rate_limits（剩余百分比 + 重置时间）
///        与 total_token_usage（Input / Cached / Output / Reasoning 拆分）；
///     2. state_5.sqlite 的 threads 表（tokens_used + creator_account_id）。
///   - Antigravity：
///     1. conversations\*.db 的 steps.metadata protobuf：field 1 为时间戳，field 9 为 ModelUsage
///        （field 2=input, field 3=output, field 5=cache_read）；
///     2. Antigravity 本地不缓存剩余额度百分比，因此仅统计精确本地 Token 消耗。
///
/// 持久化账本放在 %APPDATA%\CursorAccountSwitcher\local-usage-ledger.json，
/// 靠文件修改时间/大小/最大步骤号水位实现毫秒级增量扫描，并在共享会话场景下把新增增量归因给当前运行账号。
/// </summary>
public sealed class LocalUsageLedger
{
    private const int LedgerVersion = 1;
    private const int KeepDailyHistoryDays = 30;
    private const int RecentRolloutScanDays = 8;
    private const int MaxRecentRolloutFiles = 40;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly object _dataGate = new();
    private readonly object _sampleGate = new();
    private readonly string _filePath;
    private LedgerData _data;

    public LocalUsageLedger(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(AppPrefs.RootDir, "local-usage-ledger.json");
        _data = Load(_filePath);
    }

    /// <summary>执行一轮纯离线本地增量采样（Codex + Antigravity；不触碰 Cursor）。</summary>
    public void SampleAll(IReadOnlyList<AccountProfile> allProfiles, IReadOnlyCollection<string> runningProfileIds)
    {
        lock (_sampleGate)
        {
            var dirty = false;
            try
            {
                dirty |= SampleCodex(allProfiles, runningProfileIds);
            }
            catch
            {
                // 单应用采样异常不影响另一应用与主界面。
            }

            try
            {
                dirty |= SampleAntigravity(allProfiles, runningProfileIds);
            }
            catch
            {
            }

            if (dirty)
            {
                lock (_dataGate)
                {
                    SaveLocked();
                }
            }
        }
    }

    public void RemoveProfile(string profileId)
    {
        lock (_dataGate)
        {
            var changed = _data.CodexQuotas.Remove(profileId)
                          | _data.DailyTokens.Remove(profileId)
                          | _data.AllTimeTokens.Remove(profileId)
                          | _data.CodexKnownTotals.Remove(profileId);
            if (changed)
            {
                SaveLocked();
            }
        }
    }

    /// <summary>获取某个账号的离线统计汇总。Cursor 返回 null。</summary>
    public AccountUsageSummary? GetSummary(AccountProfile profile)
    {
        if (profile.App == AppKind.Cursor)
        {
            return null;
        }

        lock (_dataGate)
        {
            var today = DateTime.Now.ToString("yyyy-MM-dd");
            var weekCutoff = DateTime.Today.AddDays(-6);

            _data.DailyTokens.TryGetValue(profile.Id, out var days);
            var todayBreakdown = days is not null && days.TryGetValue(today, out var tb)
                ? tb.Clone()
                : new LocalTokenCounters();

            long weekTokens = 0;
            long recordedDailyTotal = 0;
            if (days is not null)
            {
                foreach (var (dateStr, counters) in days)
                {
                    recordedDailyTotal += counters.Total;
                    if (DateTime.TryParse(dateStr, out var dt) && dt >= weekCutoff)
                    {
                        weekTokens += counters.Total;
                    }
                }
            }

            var allTimeBreakdown = _data.AllTimeTokens.TryGetValue(profile.Id, out var atb)
                ? atb.Clone()
                : new LocalTokenCounters();

            var knownTotal = profile.App == AppKind.Codex
                && _data.CodexKnownTotals.TryGetValue(profile.Id, out var kt)
                ? kt
                : 0L;

            var allTimeTokens = Math.Max(allTimeBreakdown.Total, Math.Max(knownTotal, recordedDailyTotal));

            var history = new List<DailyTokenPoint>(7);
            for (var i = 0; i < 7; i++)
            {
                var dateKey = DateTime.Today.AddDays(-i).ToString("yyyy-MM-dd");
                LocalTokenCounters? c = null;
                days?.TryGetValue(dateKey, out c);
                history.Add(new DailyTokenPoint(
                    dateKey,
                    c?.Total ?? 0,
                    c?.Input ?? 0,
                    c?.CachedInput ?? 0,
                    c?.Output ?? 0,
                    c?.Reasoning ?? 0));
            }

            if (profile.App == AppKind.Codex)
            {
                var quota = _data.CodexQuotas.TryGetValue(profile.Id, out var q) ? CloneQuota(q) : null;
                var shared = CodexShare.Inspect(profile).Status == "on";
                var note = shared
                    ? "纯离线统计：限额来自本地会话日志（最后一次对话记录），Token 来自 state_5.sqlite 与 rollout 增量；共享会话续聊增量归入当前运行账号。"
                    : "纯离线统计：限额与 Token 均来自本账号本地会话库与 rollout 日志（零网络请求）。";

                return new AccountUsageSummary(
                    quota,
                    quota is null ? "暂无本地限额日志（完成一次对话后自动出现）" : null,
                    todayBreakdown.Total,
                    weekTokens,
                    allTimeTokens,
                    todayBreakdown,
                    allTimeBreakdown,
                    history,
                    shared,
                    note);
            }

            var agShared = SessionShare.Inspect(profile).Status == "on";
            var agNote = agShared
                ? "纯离线统计：Token 从本地 conversations/*.db 增量解析（零网络请求）；历史共享对话默认计入主账号，后续新增对话归入当前运行账号。"
                : "纯离线统计：Token 从本账号本地 conversations/*.db 增量解析（零网络请求）。";

            return new AccountUsageSummary(
                Quota: null,
                QuotaNote: "Antigravity 本地文件不缓存剩余额度百分比，此处仅离线统计本地 Token 消耗。",
                todayBreakdown.Total,
                weekTokens,
                allTimeTokens,
                todayBreakdown,
                allTimeBreakdown,
                history,
                agShared,
                agNote);
        }
    }

    // ------------------------------------------------------------------ Codex 纯离线分析

    private bool SampleCodex(IReadOnlyList<AccountProfile> allProfiles, IReadOnlyCollection<string> runningIds)
    {
        var profiles = allProfiles.Where(p => p.App == AppKind.Codex).ToList();
        if (profiles.Count == 0)
        {
            return false;
        }

        var acctToProfile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dbGroups = new Dictionary<string, List<AccountProfile>>(StringComparer.OrdinalIgnoreCase);
        var sessionsGroups = new Dictionary<string, List<AccountProfile>>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in profiles)
        {
            var acctId = CodexLoginReader.ReadAccountId(p.DataDir);
            if (!string.IsNullOrWhiteSpace(acctId) && !acctToProfile.ContainsKey(acctId!))
            {
                acctToProfile[acctId!] = p.Id;
            }

            var sqliteHome = CodexShare.SqliteHomeFor(p);
            var dbPath = Path.Combine(sqliteHome, "state_5.sqlite");
            if (File.Exists(dbPath))
            {
                var fullDb = Path.GetFullPath(dbPath);
                if (!dbGroups.TryGetValue(fullDb, out var list))
                {
                    dbGroups[fullDb] = list = new List<AccountProfile>();
                }

                list.Add(p);
            }

            var home = p.IsMain ? CodexShare.MainHome : p.DataDir;
            var sessDir = ResolveRealPath(Path.Combine(home, "sessions"));
            if (Directory.Exists(sessDir))
            {
                var fullSess = Path.GetFullPath(sessDir);
                if (!sessionsGroups.TryGetValue(fullSess, out var sList))
                {
                    sessionsGroups[fullSess] = sList = new List<AccountProfile>();
                }

                sList.Add(p);
            }
        }

        var runningCodex = profiles.Where(p => runningIds.Contains(p.Id)).ToList();
        var todayKey = DateTime.Now.ToString("yyyy-MM-dd");
        var recentCutoffUtc = DateTime.UtcNow.AddDays(-RecentRolloutScanDays);
        var recentCutoffUnix = new DateTimeOffset(recentCutoffUtc).ToUnixTimeSeconds();

        var knownTotals = profiles.ToDictionary(p => p.Id, _ => 0L, StringComparer.Ordinal);
        var dirty = false;

        // 1. 扫描各 state_5.sqlite 的 threads
        foreach (var (dbPath, owners) in dbGroups)
        {
            var rows = ReadCodexThreads(dbPath);
            foreach (var row in rows)
            {
                if (!string.IsNullOrWhiteSpace(row.CreatorAccountId)
                    && acctToProfile.TryGetValue(row.CreatorAccountId!, out var creatorPid)
                    && knownTotals.ContainsKey(creatorPid))
                {
                    knownTotals[creatorPid] += row.TokensUsed;
                }
                else if (owners.Count == 1)
                {
                    knownTotals[owners[0].Id] += row.TokensUsed;
                }

                if (row.TokensUsed <= 0)
                {
                    continue;
                }

                CodexThreadWatermark? existing;
                lock (_dataGate)
                {
                    _data.CodexThreads.TryGetValue(row.Id, out existing);
                }

                if (existing is null)
                {
                    // 首次见到该线程：若最近 8 天内有更新，解析其 rollout 按日还原近 7 天消耗与最新限额；
                    // 更老的线程只记录水位，不重复读历史 JSONL。
                    var parsed = row.UpdatedAt >= recentCutoffUnix
                        ? ParseRolloutFull(row.RolloutPath, recentCutoffUtc)
                        : null;

                    var mark = new CodexThreadWatermark
                    {
                        Total = row.TokensUsed,
                        Input = parsed?.LatestTotals.Input ?? 0,
                        CachedInput = parsed?.LatestTotals.CachedInput ?? 0,
                        Output = parsed?.LatestTotals.Output ?? 0,
                        Reasoning = parsed?.LatestTotals.Reasoning ?? 0,
                    };

                    var ownerId = ResolveCodexOwner(
                        row.CreatorAccountId ?? parsed?.CreatorAccountId,
                        owners,
                        acctToProfile,
                        runningCodex,
                        preferRunningOnDelta: false);

                    lock (_dataGate)
                    {
                        _data.CodexThreads[row.Id] = mark;
                        dirty = true;

                        if (ownerId is not null && parsed is not null)
                        {
                            foreach (var (dayKey, c) in parsed.DailyDeltas)
                            {
                                AddDailyLocked(ownerId, dayKey, c.Total, c.Input, c.CachedInput, c.Output, c.Reasoning);
                            }

                            if (parsed.LatestQuota is not null)
                            {
                                UpdateQuotaIfNewerLocked(ownerId, parsed.LatestQuota);
                            }
                        }
                        else if (ownerId is not null && row.CreatedAt >= new DateTimeOffset(DateTime.Today).ToUnixTimeSeconds())
                        {
                            // 今天新建但 rollout 路径不可达时，按 threads.tokens_used 兜底计入今日。
                            AddDailyLocked(ownerId, todayKey, row.TokensUsed, 0, 0, 0, 0);
                        }
                    }

                    continue;
                }

                if (row.TokensUsed > existing.Total)
                {
                    var deltaTotal = row.TokensUsed - existing.Total;
                    var tail = ParseRolloutTail(row.RolloutPath);

                    long dIn = 0, dCache = 0, dOut = 0, dReason = 0;
                    if (tail?.LatestTotals is { Total: > 0 } lt)
                    {
                        dIn = Math.Max(0, lt.Input - existing.Input);
                        dCache = Math.Max(0, lt.CachedInput - existing.CachedInput);
                        dOut = Math.Max(0, lt.Output - existing.Output);
                        dReason = Math.Max(0, lt.Reasoning - existing.Reasoning);
                    }

                    var ownerId = ResolveCodexOwner(
                        row.CreatorAccountId ?? tail?.CreatorAccountId,
                        owners,
                        acctToProfile,
                        runningCodex,
                        preferRunningOnDelta: true);

                    lock (_dataGate)
                    {
                        existing.Total = row.TokensUsed;
                        if (tail?.LatestTotals is { Total: > 0 } lt2)
                        {
                            existing.Input = Math.Max(existing.Input, lt2.Input);
                            existing.CachedInput = Math.Max(existing.CachedInput, lt2.CachedInput);
                            existing.Output = Math.Max(existing.Output, lt2.Output);
                            existing.Reasoning = Math.Max(existing.Reasoning, lt2.Reasoning);
                        }

                        if (ownerId is not null)
                        {
                            AddDailyLocked(ownerId, todayKey, deltaTotal, dIn, dCache, dOut, dReason);
                            AddAllTimeLocked(ownerId, deltaTotal, dIn, dCache, dOut, dReason);
                            if (tail?.LatestQuota is not null)
                            {
                                UpdateQuotaIfNewerLocked(ownerId, tail.LatestQuota);
                            }
                        }

                        dirty = true;
                    }
                }
            }
        }

        // 2. 更新各账号的明确归属历史总额
        lock (_dataGate)
        {
            foreach (var (pid, total) in knownTotals)
            {
                if (!_data.CodexKnownTotals.TryGetValue(pid, out var prev) || prev != total)
                {
                    _data.CodexKnownTotals[pid] = total;
                    dirty = true;
                }
            }
        }

        // 3. 兜底：检查最近修改的 rollout 文件，确保每个有日志的 Codex 账号都有最新的本地 rate_limits 快照。
        foreach (var (sessDir, owners) in sessionsGroups)
        {
            var recentFiles = EnumerateRecentRollouts(sessDir, MaxRecentRolloutFiles);
            foreach (var file in recentFiles)
            {
                var mtimeUnix = new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeSeconds();
                var fileKey = file.FullName.ToLowerInvariant();
                long prevSeenMtime;
                lock (_dataGate)
                {
                    _data.CodexRolloutMtimes.TryGetValue(fileKey, out prevSeenMtime);
                }

                if (prevSeenMtime >= mtimeUnix)
                {
                    continue;
                }

                var tail = ParseRolloutTail(file.FullName);
                lock (_dataGate)
                {
                    _data.CodexRolloutMtimes[fileKey] = mtimeUnix;
                    if (tail?.LatestQuota is not null)
                    {
                        var preferRunning = prevSeenMtime > 0;
                        var ownerId = ResolveCodexOwner(
                            tail.CreatorAccountId,
                            owners,
                            acctToProfile,
                            runningCodex,
                            preferRunningOnDelta: preferRunning);
                        if (ownerId is not null && UpdateQuotaIfNewerLocked(ownerId, tail.LatestQuota))
                        {
                            dirty = true;
                        }
                    }
                    else
                    {
                        dirty = true;
                    }
                }
            }
        }

        return dirty;
    }

    // ------------------------------------------------------------------ Antigravity 纯离线分析

    private bool SampleAntigravity(IReadOnlyList<AccountProfile> allProfiles, IReadOnlyCollection<string> runningIds)
    {
        var profiles = allProfiles.Where(p => p.App == AppKind.Antigravity).ToList();
        if (profiles.Count == 0)
        {
            return false;
        }

        var convGroups = new Dictionary<string, List<AccountProfile>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in profiles)
        {
            var store = SessionShare.StoreRootFor(p);
            if (string.IsNullOrWhiteSpace(store))
            {
                continue;
            }

            var convDir = ResolveRealPath(Path.Combine(store, "conversations"));
            if (!Directory.Exists(convDir))
            {
                continue;
            }

            var full = Path.GetFullPath(convDir);
            if (!convGroups.TryGetValue(full, out var list))
            {
                convGroups[full] = list = new List<AccountProfile>();
            }

            list.Add(p);
        }

        if (convGroups.Count == 0)
        {
            return false;
        }

        var runningAg = profiles.Where(p => runningIds.Contains(p.Id)).ToList();
        var dirty = false;

        foreach (var (convDir, owners) in convGroups)
        {
            FileInfo[] files;
            try
            {
                files = new DirectoryInfo(convDir).GetFiles("*.db", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                continue;
            }

            foreach (var fi in files)
            {
                var fileKey = fi.FullName.ToLowerInvariant();
                AgFileWatermark? mark;
                lock (_dataGate)
                {
                    _data.AntigravityFiles.TryGetValue(fileKey, out mark);
                }

                var walPath = fi.FullName + "-wal";
                var walTicks = 0L;
                var walLen = 0L;
                if (File.Exists(walPath))
                {
                    try
                    {
                        var walFi = new FileInfo(walPath);
                        walTicks = walFi.LastWriteTimeUtc.Ticks;
                        walLen = walFi.Length;
                    }
                    catch
                    {
                    }
                }

                var ticks = Math.Max(fi.LastWriteTimeUtc.Ticks, walTicks);
                var len = fi.Length + walLen;
                if (mark is not null && mark.LastWriteTicks == ticks && mark.LastLength == len)
                {
                    continue;
                }

                var lastIdx = mark?.LastMaxStepIdx ?? -1;
                var scan = ReadAntigravityNewSteps(fi.FullName, lastIdx, fi.LastWriteTime);
                if (scan is null)
                {
                    continue;
                }

                var isIncremental = mark is not null || (DateTime.UtcNow - fi.LastWriteTimeUtc).TotalMinutes <= 10;
                var ownerId = ResolveAntigravityOwner(owners, runningAg, isIncremental);

                lock (_dataGate)
                {
                    if (mark is null)
                    {
                        mark = new AgFileWatermark();
                        _data.AntigravityFiles[fileKey] = mark;
                    }

                    mark.LastWriteTicks = ticks;
                    mark.LastLength = len;
                    if (scan.MaxStepIdx > mark.LastMaxStepIdx)
                    {
                        mark.LastMaxStepIdx = scan.MaxStepIdx;
                    }

                    if (ownerId is not null && scan.Total.Total > 0)
                    {
                        mark.Total += scan.Total.Total;
                        AddAllTimeLocked(ownerId, scan.Total.Total, scan.Total.Input, scan.Total.CachedInput, scan.Total.Output, 0);

                        var minDailyDate = DateTime.Today.AddDays(-KeepDailyHistoryDays);
                        foreach (var (dayKey, counters) in scan.Daily)
                        {
                            if (DateTime.TryParse(dayKey, out var dt) && dt >= minDailyDate)
                            {
                                AddDailyLocked(ownerId, dayKey, counters.Total, counters.Input, counters.CachedInput, counters.Output, 0);
                            }
                        }
                    }

                    dirty = true;
                }
            }
        }

        return dirty;
    }

    private static string? ResolveAntigravityOwner(
        List<AccountProfile> owners,
        List<AccountProfile> runningAg,
        bool preferRunning)
    {
        if (owners.Count == 1)
        {
            return owners[0].Id;
        }

        if (preferRunning)
        {
            var active = owners.Where(o => runningAg.Any(r => r.Id == o.Id)).ToList();
            if (active.Count == 1)
            {
                return active[0].Id;
            }
        }

        return owners.FirstOrDefault(o => o.IsMain)?.Id ?? owners.FirstOrDefault()?.Id;
    }

    internal sealed record AgScanResult(
        long MaxStepIdx,
        LocalTokenCounters Total,
        Dictionary<string, LocalTokenCounters> Daily);

    /// <summary>
    /// 只读扫描单个 Antigravity conversations\*.db 中 idx &gt; afterIdx 的步骤，
    /// 解析 steps.metadata 的 protobuf：field 1 = 时间戳，field 9 = ModelUsage（input/output/cache_read）。
    /// </summary>
    internal static AgScanResult? ReadAntigravityNewSteps(string dbPath, long afterIdx, DateTime fallbackLocalTime)
    {
        try
        {
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Shared,
                Pooling = false,
                DefaultTimeout = 5,
            }.ToString();

            using var db = new SqliteConnection(cs);
            db.Open();

            using (var check = db.CreateCommand())
            {
                check.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'steps'";
                if (check.ExecuteScalar() is null)
                {
                    return null;
                }
            }

            var maxIdx = afterIdx;
            var total = new LocalTokenCounters();
            var daily = new Dictionary<string, LocalTokenCounters>(StringComparer.Ordinal);
            var fallbackDay = fallbackLocalTime.ToString("yyyy-MM-dd");

            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT idx, metadata FROM steps WHERE idx > $after AND metadata IS NOT NULL ORDER BY idx ASC";
            cmd.Parameters.AddWithValue("$after", afterIdx);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var idx = reader.GetInt64(0);
                if (idx > maxIdx) maxIdx = idx;

                if (reader.GetValue(1) is not byte[] md || md.Length < 4)
                {
                    continue;
                }

                if (!TryParseAntigravityStepMetadata(md, out var unixSec, out var input, out var output, out var cacheRead))
                {
                    continue;
                }

                var stepTotal = input + output + cacheRead;
                if (stepTotal <= 0)
                {
                    continue;
                }

                var dayKey = unixSec > 1_600_000_000L
                    ? DateTimeOffset.FromUnixTimeSeconds(unixSec).ToLocalTime().ToString("yyyy-MM-dd")
                    : fallbackDay;

                total.Add(stepTotal, input, cacheRead, output, 0);
                if (!daily.TryGetValue(dayKey, out var bucket))
                {
                    daily[dayKey] = bucket = new LocalTokenCounters();
                }

                bucket.Add(stepTotal, input, cacheRead, output, 0);
            }

            return new AgScanResult(maxIdx, total, daily);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 解析 Antigravity steps.metadata protobuf：
    ///   field 1 (bytes) -> google.protobuf.Timestamp { field 1 = seconds }
    ///   field 9 (bytes) -> ModelUsage { field 2 = input_tokens, field 3 = output_tokens, field 5 = cache_read_tokens }
    /// </summary>
    internal static bool TryParseAntigravityStepMetadata(
        ReadOnlySpan<byte> data,
        out long unixSeconds,
        out long inputTokens,
        out long outputTokens,
        out long cacheReadTokens)
    {
        unixSeconds = 0;
        inputTokens = 0;
        outputTokens = 0;
        cacheReadTokens = 0;

        var hasUsage = false;
        var i = 0;
        var n = data.Length;

        while (i < n)
        {
            if (!TryReadVarint(data, ref i, out var tag) || tag == 0)
            {
                break;
            }

            var fieldNum = (int)(tag >> 3);
            var wire = (int)(tag & 7);

            switch (wire)
            {
                case 0:
                    if (!TryReadVarint(data, ref i, out _)) return hasUsage;
                    break;
                case 1:
                    if (i + 8 > n) return hasUsage;
                    i += 8;
                    break;
                case 2:
                    if (!TryReadVarint(data, ref i, out var lenU64) || lenU64 > (ulong)(n - i))
                    {
                        return hasUsage;
                    }

                    var len = (int)lenU64;
                    var slice = data.Slice(i, len);
                    i += len;

                    if (fieldNum == 1 && unixSeconds == 0)
                    {
                        unixSeconds = ParseTimestampSeconds(slice);
                    }
                    else if (fieldNum == 9)
                    {
                        if (ParseModelUsage(slice, out var inp, out var outp, out var cache))
                        {
                            inputTokens += inp;
                            outputTokens += outp;
                            cacheReadTokens += cache;
                            hasUsage = true;
                        }
                    }

                    break;
                case 5:
                    if (i + 4 > n) return hasUsage;
                    i += 4;
                    break;
                default:
                    return hasUsage;
            }
        }

        return hasUsage;
    }

    private static long ParseTimestampSeconds(ReadOnlySpan<byte> data)
    {
        var i = 0;
        var n = data.Length;
        while (i < n)
        {
            if (!TryReadVarint(data, ref i, out var tag) || tag == 0) break;
            var fn = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            if (wire == 0)
            {
                if (!TryReadVarint(data, ref i, out var val)) break;
                if (fn == 1) return (long)val;
            }
            else if (wire == 2)
            {
                if (!TryReadVarint(data, ref i, out var l) || l > (ulong)(n - i)) break;
                i += (int)l;
            }
            else if (wire == 1) { if (i + 8 > n) break; i += 8; }
            else if (wire == 5) { if (i + 4 > n) break; i += 4; }
            else break;
        }

        return 0;
    }

    private static bool ParseModelUsage(
        ReadOnlySpan<byte> data,
        out long input,
        out long output,
        out long cacheRead)
    {
        input = 0;
        output = 0;
        cacheRead = 0;
        var i = 0;
        var n = data.Length;

        while (i < n)
        {
            if (!TryReadVarint(data, ref i, out var tag) || tag == 0) break;
            var fn = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            if (wire == 0)
            {
                if (!TryReadVarint(data, ref i, out var val)) break;
                switch (fn)
                {
                    case 2: input = (long)val; break;
                    case 3: output = (long)val; break;
                    case 5: cacheRead = (long)val; break;
                }
            }
            else if (wire == 2)
            {
                if (!TryReadVarint(data, ref i, out var l) || l > (ulong)(n - i)) break;
                i += (int)l;
            }
            else if (wire == 1) { if (i + 8 > n) break; i += 8; }
            else if (wire == 5) { if (i + 4 > n) break; i += 4; }
            else break;
        }

        // 防御性过滤：只把合理范围的数值当成 Token 计数（避免误把随机字节解析成天文数字）。
        const long MaxSingleStepTokens = 50_000_000L;
        if (input < 0 || input > MaxSingleStepTokens
            || output < 0 || output > MaxSingleStepTokens
            || cacheRead < 0 || cacheRead > MaxSingleStepTokens)
        {
            input = output = cacheRead = 0;
            return false;
        }

        return input > 0 || output > 0 || cacheRead > 0;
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

    // ------------------------------------------------------------------ Codex Rollout / SQLite 解析

    private sealed record ThreadRow(
        string Id,
        long TokensUsed,
        string? CreatorAccountId,
        long CreatedAt,
        long UpdatedAt,
        string? RolloutPath);

    internal sealed record RolloutParsed(
        string? CreatorAccountId,
        LocalTokenCounters LatestTotals,
        Dictionary<string, LocalTokenCounters> DailyDeltas,
        LocalQuotaSnapshot? LatestQuota);

    private static List<ThreadRow> ReadCodexThreads(string dbPath)
    {
        var list = new List<ThreadRow>();
        try
        {
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Shared,
                Pooling = false,
                DefaultTimeout = 5,
            }.ToString();

            using var db = new SqliteConnection(cs);
            db.Open();

            var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var info = db.CreateCommand())
            {
                info.CommandText = "PRAGMA table_info(threads)";
                using var r = info.ExecuteReader();
                while (r.Read()) cols.Add(r.GetString(1));
            }

            if (!cols.Contains("id") || !cols.Contains("tokens_used"))
            {
                return list;
            }

            var creatorCol = cols.Contains("creator_account_id") ? "creator_account_id" : "NULL";
            var rolloutCol = cols.Contains("rollout_path") ? "rollout_path" : "NULL";
            var createdCol = cols.Contains("created_at") ? "COALESCE(created_at, 0)" : "0";
            var updatedCol = cols.Contains("updated_at") ? "COALESCE(updated_at, 0)" : "0";

            using var cmd = db.CreateCommand();
            cmd.CommandText =
                $"SELECT id, COALESCE(tokens_used, 0), {creatorCol}, {createdCol}, {updatedCol}, {rolloutCol} FROM threads";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.IsDBNull(0) ? "" : reader.GetString(0);
                if (string.IsNullOrWhiteSpace(id)) continue;
                list.Add(new ThreadRow(
                    id,
                    reader.IsDBNull(1) ? 0L : reader.GetInt64(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? 0L : reader.GetInt64(3),
                    reader.IsDBNull(4) ? 0L : reader.GetInt64(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5)));
            }
        }
        catch
        {
        }

        return list;
    }

    /// <summary>流式扫描单个较新的 Codex rollout，按单调递增差值拆分近几天的每日 Token 与最新限额。</summary>
    internal static RolloutParsed? ParseRolloutFull(string? rolloutPath, DateTime minUtcDate)
    {
        var clean = CleanPath(rolloutPath);
        if (clean is null || !File.Exists(clean))
        {
            return null;
        }

        try
        {
            using var fs = new FileStream(clean, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);

            string? creatorAcctId = null;
            var latest = new LocalTokenCounters();
            var daily = new Dictionary<string, LocalTokenCounters>(StringComparer.Ordinal);
            LocalQuotaSnapshot? latestQuota = null;

            long prevTotal = 0, prevIn = 0, prevCache = 0, prevOut = 0, prevReason = 0;
            var lineNo = 0;

            while (sr.ReadLine() is { } line)
            {
                lineNo++;
                if (lineNo == 1)
                {
                    creatorAcctId = TryReadSessionCreatorAccountId(line);
                }

                if (!line.Contains("\"token_count\"", StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var tsUtc = ParseIsoUtc(root);

                    if (payload.TryGetProperty("info", out var info)
                        && info.ValueKind == JsonValueKind.Object
                        && info.TryGetProperty("total_token_usage", out var usage)
                        && usage.ValueKind == JsonValueKind.Object)
                    {
                        var curTotal = ReadLong(usage, "total_tokens");
                        var curIn = ReadLong(usage, "input_tokens");
                        var curCache = ReadLong(usage, "cached_input_tokens");
                        var curOut = ReadLong(usage, "output_tokens");
                        var curReason = ReadLong(usage, "reasoning_output_tokens");

                        if (curTotal > prevTotal)
                        {
                            var dT = curTotal - prevTotal;
                            var dI = Math.Max(0, curIn - prevIn);
                            var dC = Math.Max(0, curCache - prevCache);
                            var dO = Math.Max(0, curOut - prevOut);
                            var dR = Math.Max(0, curReason - prevReason);

                            if (tsUtc is null || tsUtc.Value >= minUtcDate)
                            {
                                var dayKey = (tsUtc ?? File.GetLastWriteTimeUtc(clean))
                                    .ToLocalTime()
                                    .ToString("yyyy-MM-dd");
                                if (!daily.TryGetValue(dayKey, out var bucket))
                                {
                                    daily[dayKey] = bucket = new LocalTokenCounters();
                                }

                                bucket.Add(dT, dI, dC, dO, dR);
                            }

                            prevTotal = curTotal;
                            prevIn = Math.Max(prevIn, curIn);
                            prevCache = Math.Max(prevCache, curCache);
                            prevOut = Math.Max(prevOut, curOut);
                            prevReason = Math.Max(prevReason, curReason);

                            latest.Total = prevTotal;
                            latest.Input = prevIn;
                            latest.CachedInput = prevCache;
                            latest.Output = prevOut;
                            latest.Reasoning = prevReason;
                        }
                    }

                    if (payload.TryGetProperty("rate_limits", out var rl) && rl.ValueKind == JsonValueKind.Object)
                    {
                        var snap = ParseCodexRateLimits(rl, tsUtc);
                        if (snap is not null)
                        {
                            latestQuota = snap;
                        }
                    }
                }
                catch
                {
                }
            }

            return new RolloutParsed(creatorAcctId, latest, daily, latestQuota);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>快速读取 rollout 第一行（归属账号）+ 末尾 128 KB（最新 token_count 与 rate_limits）。</summary>
    internal static RolloutParsed? ParseRolloutTail(string? rolloutPath)
    {
        var clean = CleanPath(rolloutPath);
        if (clean is null || !File.Exists(clean))
        {
            return null;
        }

        try
        {
            using var fs = new FileStream(clean, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length == 0)
            {
                return null;
            }

            string? creatorAcctId = null;
            // 读前 8 KB 取第一行 session_meta
            var headLen = (int)Math.Min(fs.Length, 8192);
            var headBuf = new byte[headLen];
            var headRead = fs.Read(headBuf, 0, headLen);
            var headText = Encoding.UTF8.GetString(headBuf, 0, headRead);
            var nl = headText.IndexOf('\n');
            var firstLine = nl >= 0 ? headText[..nl] : headText;
            creatorAcctId = TryReadSessionCreatorAccountId(firstLine);

            // 读末尾 128 KB 倒序找最新一条 token_count
            var tailLen = (int)Math.Min(fs.Length, 128 * 1024);
            fs.Seek(-tailLen, SeekOrigin.End);
            var tailBuf = new byte[tailLen];
            var tailRead = fs.Read(tailBuf, 0, tailLen);
            var lines = Encoding.UTF8.GetString(tailBuf, 0, tailRead).Split('\n');

            var latest = new LocalTokenCounters();
            LocalQuotaSnapshot? latestQuota = null;
            var gotTotals = false;

            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i].Trim();
                if (!line.StartsWith('{') || !line.Contains("\"token_count\"", StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var tsUtc = ParseIsoUtc(root);

                    if (!gotTotals
                        && payload.TryGetProperty("info", out var info)
                        && info.ValueKind == JsonValueKind.Object
                        && info.TryGetProperty("total_token_usage", out var usage)
                        && usage.ValueKind == JsonValueKind.Object)
                    {
                        latest.Total = ReadLong(usage, "total_tokens");
                        latest.Input = ReadLong(usage, "input_tokens");
                        latest.CachedInput = ReadLong(usage, "cached_input_tokens");
                        latest.Output = ReadLong(usage, "output_tokens");
                        latest.Reasoning = ReadLong(usage, "reasoning_output_tokens");
                        gotTotals = true;
                    }

                    if (latestQuota is null
                        && payload.TryGetProperty("rate_limits", out var rl)
                        && rl.ValueKind == JsonValueKind.Object)
                    {
                        latestQuota = ParseCodexRateLimits(rl, tsUtc);
                    }

                    if (gotTotals && latestQuota is not null)
                    {
                        break;
                    }
                }
                catch
                {
                }
            }

            return new RolloutParsed(creatorAcctId, latest, new Dictionary<string, LocalTokenCounters>(), latestQuota);
        }
        catch
        {
            return null;
        }
    }

    private static LocalQuotaSnapshot? ParseCodexRateLimits(JsonElement rl, DateTime? tsUtc)
    {
        var windows = new List<LocalQuotaWindow>();
        TryAddWindow(rl, "primary", windows);
        TryAddWindow(rl, "secondary", windows);

        if (windows.Count == 0)
        {
            return null;
        }

        string? planType = rl.TryGetProperty("plan_type", out var pt) && pt.ValueKind == JsonValueKind.String
            ? pt.GetString()
            : null;

        string? creditsBalance = null;
        var unlimited = false;
        if (rl.TryGetProperty("credits", out var cr) && cr.ValueKind == JsonValueKind.Object)
        {
            if (cr.TryGetProperty("unlimited", out var ul) && ul.ValueKind == JsonValueKind.True)
            {
                unlimited = true;
            }

            if (cr.TryGetProperty("balance", out var bal) && bal.ValueKind == JsonValueKind.String)
            {
                var b = bal.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(b) && b != "0")
                {
                    creditsBalance = b;
                }
            }
        }

        var observed = tsUtc is not null
            ? new DateTimeOffset(DateTime.SpecifyKind(tsUtc.Value, DateTimeKind.Utc)).ToUnixTimeSeconds()
            : DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        return new LocalQuotaSnapshot
        {
            Windows = windows,
            PlanType = planType,
            CreditsBalance = creditsBalance,
            Unlimited = unlimited,
            ObservedAtUnix = observed,
        };
    }

    private static void TryAddWindow(JsonElement rl, string propName, List<LocalQuotaWindow> list)
    {
        if (!rl.TryGetProperty(propName, out var w) || w.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (!w.TryGetProperty("used_percent", out var upEl) || upEl.ValueKind != JsonValueKind.Number)
        {
            return;
        }

        var usedDouble = upEl.GetDouble();
        var used = Math.Clamp((int)Math.Round(usedDouble), 0, 100);
        var remaining = Math.Clamp(100 - used, 0, 100);
        var minutes = w.TryGetProperty("window_minutes", out var wm) && wm.ValueKind == JsonValueKind.Number
            ? wm.GetInt32()
            : 0;
        var resetsAt = w.TryGetProperty("resets_at", out var ra) && ra.ValueKind == JsonValueKind.Number
            ? ra.GetInt64()
            : 0L;

        list.Add(new LocalQuotaWindow
        {
            Label = FormatWindowLabel(minutes, propName == "primary" ? "短期" : "周限"),
            WindowMinutes = minutes,
            UsedPercent = used,
            RemainingPercent = remaining,
            ResetsAtUnix = resetsAt,
        });
    }

    private static string FormatWindowLabel(int minutes, string fallback)
    {
        if (minutes <= 0) return fallback;
        if (minutes < 60) return $"{minutes}m";
        if (minutes < 1440) return $"{(int)Math.Round(minutes / 60.0)}h";
        return $"{(int)Math.Round(minutes / 1440.0)}d";
    }

    private static string? TryReadSessionCreatorAccountId(string firstLine)
    {
        try
        {
            using var doc = JsonDocument.Parse(firstLine);
            if (doc.RootElement.TryGetProperty("payload", out var payload)
                && payload.ValueKind == JsonValueKind.Object
                && payload.TryGetProperty("creator_account_id", out var el)
                && el.ValueKind == JsonValueKind.String)
            {
                var id = el.GetString()?.Trim();
                return string.IsNullOrWhiteSpace(id) ? null : id;
            }
        }
        catch
        {
        }

        return null;
    }

    private static DateTime? ParseIsoUtc(JsonElement root)
    {
        if (root.TryGetProperty("timestamp", out var el) && el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString();
            if (!string.IsNullOrWhiteSpace(s)
                && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            {
                return dto.UtcDateTime;
            }
        }

        return null;
    }

    /// <summary>
    /// 按 Codex 的 sessions\YYYY\MM\DD 目录倒序剪枝扫描最近文件，避免全目录遍历几千个历史 jsonl。
    /// </summary>
    private static List<FileInfo> EnumerateRecentRollouts(string sessionsDir, int maxCount)
    {
        var collected = new List<FileInfo>(maxCount * 2);
        try
        {
            var root = new DirectoryInfo(sessionsDir);
            if (!root.Exists) return collected;

            // 顶层直接存放的 jsonl（若有）
            foreach (var f in root.EnumerateFiles("*.jsonl", SearchOption.TopDirectoryOnly))
            {
                collected.Add(f);
            }

            // 年 → 月 → 日 倒序遍历，拿够最新文件即停止，跳过更早月份。
            var years = root.GetDirectories().OrderByDescending(d => d.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var year in years)
            {
                foreach (var f in year.EnumerateFiles("*.jsonl", SearchOption.TopDirectoryOnly))
                {
                    collected.Add(f);
                }

                var months = year.GetDirectories().OrderByDescending(d => d.Name, StringComparer.OrdinalIgnoreCase);
                foreach (var month in months)
                {
                    foreach (var f in month.EnumerateFiles("*.jsonl", SearchOption.TopDirectoryOnly))
                    {
                        collected.Add(f);
                    }

                    var days = month.GetDirectories().OrderByDescending(d => d.Name, StringComparer.OrdinalIgnoreCase);
                    foreach (var day in days)
                    {
                        foreach (var f in day.EnumerateFiles("*.jsonl", SearchOption.TopDirectoryOnly))
                        {
                            collected.Add(f);
                        }

                        if (collected.Count >= maxCount * 2)
                        {
                            return collected
                                .OrderByDescending(f => f.LastWriteTimeUtc)
                                .Take(maxCount)
                                .ToList();
                        }
                    }
                }
            }

            return collected
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(maxCount)
                .ToList();
        }
        catch
        {
            return collected;
        }
    }

    private static string? ResolveCodexOwner(
        string? creatorAccountId,
        List<AccountProfile> owners,
        Dictionary<string, string> acctToProfile,
        List<AccountProfile> runningCodex,
        bool preferRunningOnDelta)
    {
        if (preferRunningOnDelta && owners.Count > 1)
        {
            var active = owners.Where(o => runningCodex.Any(r => r.Id == o.Id)).ToList();
            if (active.Count == 1)
            {
                return active[0].Id;
            }
        }

        if (!string.IsNullOrWhiteSpace(creatorAccountId)
            && acctToProfile.TryGetValue(creatorAccountId!, out var mapped))
        {
            return mapped;
        }

        if (owners.Count == 1)
        {
            return owners[0].Id;
        }

        var singleRunning = owners.Where(o => runningCodex.Any(r => r.Id == o.Id)).ToList();
        if (singleRunning.Count == 1)
        {
            return singleRunning[0].Id;
        }

        return owners.FirstOrDefault(o => o.IsMain)?.Id ?? owners.FirstOrDefault()?.Id;
    }

    // ------------------------------------------------------------------ 内部账本辅助

    private bool UpdateQuotaIfNewerLocked(string profileId, LocalQuotaSnapshot incoming)
    {
        if (_data.CodexQuotas.TryGetValue(profileId, out var prev)
            && prev.ObservedAtUnix >= incoming.ObservedAtUnix)
        {
            return false;
        }

        _data.CodexQuotas[profileId] = CloneQuota(incoming);
        return true;
    }

    private void AddDailyLocked(
        string profileId,
        string dateKey,
        long total,
        long input,
        long cached,
        long output,
        long reasoning)
    {
        if (total <= 0) return;
        if (!_data.DailyTokens.TryGetValue(profileId, out var days))
        {
            _data.DailyTokens[profileId] = days = new Dictionary<string, LocalTokenCounters>(StringComparer.Ordinal);
        }

        if (!days.TryGetValue(dateKey, out var bucket))
        {
            days[dateKey] = bucket = new LocalTokenCounters();
        }

        bucket.Add(total, input, cached, output, reasoning);
        PruneOldDays(days, KeepDailyHistoryDays);
    }

    private void AddAllTimeLocked(
        string profileId,
        long total,
        long input,
        long cached,
        long output,
        long reasoning)
    {
        if (total <= 0) return;
        if (!_data.AllTimeTokens.TryGetValue(profileId, out var bucket))
        {
            _data.AllTimeTokens[profileId] = bucket = new LocalTokenCounters();
        }

        bucket.Add(total, input, cached, output, reasoning);
    }

    private static void PruneOldDays(Dictionary<string, LocalTokenCounters> map, int keepDays)
    {
        if (map.Count <= keepDays) return;
        var cutoff = DateTime.Today.AddDays(-keepDays);
        foreach (var k in map.Keys.ToList())
        {
            if (DateTime.TryParse(k, out var dt) && dt < cutoff)
            {
                map.Remove(k);
            }
        }
    }

    private static string ResolveRealPath(string path)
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

    private static string? CleanPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    private static long ReadLong(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var v)
            ? v
            : 0L;

    private static LocalQuotaSnapshot CloneQuota(LocalQuotaSnapshot s) => new()
    {
        PlanType = s.PlanType,
        CreditsBalance = s.CreditsBalance,
        Unlimited = s.Unlimited,
        ObservedAtUnix = s.ObservedAtUnix,
        Windows = s.Windows.Select(w => new LocalQuotaWindow
        {
            Label = w.Label,
            WindowMinutes = w.WindowMinutes,
            RemainingPercent = w.RemainingPercent,
            UsedPercent = w.UsedPercent,
            ResetsAtUnix = w.ResetsAtUnix,
        }).ToList(),
    };

    private static LedgerData Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<LedgerData>(File.ReadAllText(path), JsonOpts);
                if (loaded is not null && loaded.Version == LedgerVersion)
                {
                    return loaded;
                }
            }
        }
        catch
        {
        }

        return new LedgerData { Version = LedgerVersion };
    }

    private void SaveLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            var temp = _filePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_data, JsonOpts), Utf8NoBom);
            File.Move(temp, _filePath, overwrite: true);
        }
        catch
        {
        }
    }

    private sealed class LedgerData
    {
        public int Version { get; set; } = LedgerVersion;
        public Dictionary<string, LocalQuotaSnapshot> CodexQuotas { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, LocalTokenCounters>> DailyTokens { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, LocalTokenCounters> AllTimeTokens { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, long> CodexKnownTotals { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, CodexThreadWatermark> CodexThreads { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, long> CodexRolloutMtimes { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, AgFileWatermark> AntigravityFiles { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class CodexThreadWatermark
    {
        public long Total { get; set; }
        public long Input { get; set; }
        public long CachedInput { get; set; }
        public long Output { get; set; }
        public long Reasoning { get; set; }
    }

    private sealed class AgFileWatermark
    {
        public long LastWriteTicks { get; set; }
        public long LastLength { get; set; }
        public long LastMaxStepIdx { get; set; } = -1;
        public long Total { get; set; }
    }
}
