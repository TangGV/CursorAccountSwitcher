using System.IO;
using System.Text;
using System.Text.Json;
using CursorAccountSwitcher.Models;
using CursorAccountSwitcher.Services;

namespace CursorAccountSwitcher;

public sealed partial class UiBridge
{
    private readonly object _vaultGate = new();
    private string _pendingVaultToken = "";
    private List<VaultTransfer.VaultEntry> _pendingVaultEntries = new();

    // ------------------------------------------------------------------ 托盘 / 窗口几何集成

    public IReadOnlyList<DesktopIntegration.TrayAccountItem> GetTrayQuickAccounts()
    {
        try
        {
            var profiles = _store.Profiles.ToList();
            var snapshot = new RuntimeSnapshot();

            var ordered = profiles
                .Select((p, idx) => (Profile: p, Running: snapshot.IsRunning(p), Index: idx))
                .OrderBy(x => x.Running ? 0 : 1)
                .ThenBy(x => x.Profile.Pinned ? 0 : 1)
                .ThenBy(x => x.Profile.IsMain ? 0 : 1)
                .ThenBy(x => x.Profile.SortOrder)
                .ThenBy(x => x.Index)
                .Take(12)
                .Select(x =>
                {
                    var prefix = x.Profile.App switch
                    {
                        AppKind.Antigravity => "AG",
                        AppKind.Codex => "Codex",
                        _ => "Cursor",
                    };
                    var dot = x.Running ? "● " : "○ ";
                    return new DesktopIntegration.TrayAccountItem(x.Profile.Id, $"{dot}[{prefix}] {x.Profile.Name}");
                })
                .ToList();

            return ordered;
        }
        catch
        {
            return Array.Empty<DesktopIntegration.TrayAccountItem>();
        }
    }

    public void QuickActivateFromTray(string id)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _window.Dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        var profile = FindProfile(id);
                        var running = await Task.Run(() => new RuntimeSnapshot().IsRunning(profile));
                        if (running)
                        {
                            await OpenWindowAsync(id);
                        }
                        else
                        {
                            await LaunchAsync(id);
                        }

                        await PushAsync();
                    }
                    catch
                    {
                    }
                });
            }
            catch
            {
            }
        });
    }

    public void UpdateWindowBounds(double left, double top, double width, double height, bool maximized)
    {
        _prefs.WindowLeft = left;
        _prefs.WindowTop = top;
        _prefs.WindowWidth = width;
        _prefs.WindowHeight = height;
        _prefs.WindowMaximized = maximized;
        _prefs.Save();
    }

    private object ExitApp()
    {
        if (_window is MainWindow mw)
        {
            mw.ExitApplication();
        }
        else
        {
            _window.Close();
        }

        return new { ok = true };
    }

    // ------------------------------------------------------------------ 置顶 / 备注 / 排序

    private object TogglePin(string id)
    {
        var profile = FindProfile(id);
        profile.Pinned = !profile.Pinned;
        _store.Save();
        return new
        {
            pinned = profile.Pinned,
            message = profile.Pinned ? $"已置顶「{profile.Name}」" : $"已取消置顶「{profile.Name}」",
        };
    }

    private object SetNote(JsonElement arg)
    {
        var profile = FindProfile(ArgString(arg, "id"));
        var note = ArgString(arg, "note").Trim();
        if (note.Length > 60) note = note[..60];
        profile.Note = string.IsNullOrWhiteSpace(note) ? null : note;
        _store.Save();
        return new
        {
            note = profile.Note ?? "",
            message = profile.Note is null ? "已清除备注" : "已保存备注",
        };
    }

    private object MoveAccount(JsonElement arg)
    {
        var profile = FindProfile(ArgString(arg, "id"));
        var dir = arg.ValueKind == JsonValueKind.Object
                  && arg.TryGetProperty("dir", out var d)
                  && d.ValueKind == JsonValueKind.Number
                  && d.TryGetInt32(out var parsed)
            ? parsed
            : 0;

        var moved = _store.MoveInApp(profile, dir);
        return new
        {
            moved,
            message = moved ? "已调整顺序" : "已在该分组边界，无法继续移动",
        };
    }

    // ------------------------------------------------------------------ Codex / Antigravity 配置同步

    private async Task<object?> SyncToolConfigAsync(string id)
    {
        var profile = FindProfile(id);
        if (profile.App == AppKind.Cursor)
        {
            if (profile.IsMain)
            {
                throw new InvalidOperationException("主账号本身是配置来源。");
            }

            var cursorRes = await Task.Run(() => SettingsSync.SyncFromMain(DefaultDir(profile), profile.DataDir, profile.SyncedHashes));
            if (cursorRes.Synced.Count > 0 || cursorRes.Skipped.Count > 0)
            {
                _store.Save();
            }

            var msg = cursorRes.Synced.Count > 0
                ? $"已同步 {cursorRes.Synced.Count} 个设置文件" + (cursorRes.Skipped.Count > 0 ? $"（保留 {cursorRes.Skipped.Count} 个本账号改动）" : "")
                : "Cursor 设置已是最新。";
            return new { message = msg };
        }

        if (profile.IsMain)
        {
            // 对主账号点击「同步配置」时，顺手把配置同步到所有未运行的同应用副账号。
            var snapshot = await Task.Run(() => new RuntimeSnapshot());
            var subs = _store.Profiles.Where(p => p.App == profile.App && !p.IsMain).ToList();
            if (subs.Count == 0)
            {
                throw new InvalidOperationException($"还没有 {AppCatalog.Label(profile.App)} 副账号。");
            }

            var syncedTotal = 0;
            var tomlTotal = 0;
            var skippedRunning = 0;
            await Task.Run(() =>
            {
                foreach (var sub in subs)
                {
                    if (snapshot.IsRunning(sub))
                    {
                        skippedRunning++;
                        continue;
                    }

                    var r = ToolConfigSync.SyncFromMain(sub);
                    syncedTotal += r.SyncedFiles;
                    tomlTotal += r.AddedConfigSections;
                }
            });

            var suffix = skippedRunning > 0 ? $"（跳过 {skippedRunning} 个运行中副账号）" : "";
            var summary = syncedTotal > 0 || tomlTotal > 0
                ? $"已向副账号同步 {syncedTotal} 个技能/规则/MCP 文件、{tomlTotal} 项配置{suffix}"
                : $"所有空闲副账号的配置已是最新{suffix}";
            return new { message = summary };
        }

        if (await Task.Run(() => new RuntimeSnapshot().IsRunning(profile)))
        {
            throw new InvalidOperationException($"「{profile.Name}」正在运行，请先关闭它再同步 MCP / Skills 配置。");
        }

        var res = await Task.Run(() => ToolConfigSync.SyncFromMain(profile));
        return new { message = ToolConfigSync.FormatSummary(res) };
    }

    // ------------------------------------------------------------------ 智能切最充裕 Codex + 全部关闭

    private string? FindBestIdleCodexId(IReadOnlyList<AccountProfile> profiles, RuntimeSnapshot snapshot)
    {
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string? bestId = null;
        var bestScore = -1;

        var codexList = profiles.Where(p => p.App == AppKind.Codex && p.HasLogin).ToList();
        if (codexList.Count < 2)
        {
            return null;
        }

        foreach (var p in codexList)
        {
            if (snapshot.IsRunning(p))
            {
                continue;
            }

            var summary = _usageLedger.GetSummary(p);
            var score = EffectiveCodexRemainingScore(summary?.Quota, nowUnix);
            if (score > bestScore)
            {
                bestScore = score;
                bestId = p.Id;
            }
        }

        return bestScore >= 0 ? bestId : null;
    }

    /// <summary>
    /// 计算 Codex 离线余量评分（0~100）：取所有未过期窗口的最小剩余 %；窗口已过重置时间视为 100%；
    /// 无本地限额日志的已登录账号视为 100（大概率全新未耗尽）。
    /// </summary>
    private static int EffectiveCodexRemainingScore(LocalQuotaSnapshot? quota, long nowUnix)
    {
        if (quota is null || quota.Windows.Count == 0)
        {
            return 100;
        }

        var minRem = 100;
        foreach (var w in quota.Windows)
        {
            var rem = (w.ResetsAtUnix > 0 && nowUnix >= w.ResetsAtUnix) ? 100 : w.RemainingPercent;
            if (rem < minRem)
            {
                minRem = rem;
            }
        }

        return minRem;
    }

    private async Task<object?> SwitchBestCodexAsync()
    {
        var profiles = _store.Profiles.ToList();
        var (bestId, bestName, score) = await Task.Run(() =>
        {
            var snapshot = new RuntimeSnapshot();
            MaybeSampleLocalUsage(profiles, snapshot, force: true);
            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var id = FindBestIdleCodexId(profiles, snapshot);
            if (id is null)
            {
                return ((string?)null, "", -1);
            }

            var p = profiles.First(x => x.Id == id);
            var sc = EffectiveCodexRemainingScore(_usageLedger.GetSummary(p)?.Quota, nowUnix);
            return ((string?)p.Id, p.Name, sc);
        });

        if (bestId is null)
        {
            throw new InvalidOperationException("没有可切换的空闲已登录 Codex 账号。");
        }

        await SwitchToAsync(bestId);
        return new { message = $"已自动切换到最充裕的 Codex 账号「{bestName}」（预计余量 {score}%）" };
    }

    private async Task<object?> CloseAllAsync(string appKey)
    {
        AppKind? filter = string.IsNullOrWhiteSpace(appKey) ? null : AppCatalog.Parse(appKey);
        var profiles = _store.Profiles.ToList();

        var targets = await Task.Run(() =>
        {
            var snapshot = new RuntimeSnapshot();
            MaybeSampleLocalUsage(profiles, snapshot, force: true);
            return profiles
                .Where(p => (filter is null || p.App == filter.Value) && snapshot.IsRunning(p))
                .ToList();
        });

        if (targets.Count == 0)
        {
            return new { message = "当前没有正在运行的实例。" };
        }

        var closed = new List<string>();
        foreach (var p in targets)
        {
            if (await CloseInstanceAsync(p))
            {
                await WaitUntilStoppedAsync(p);
                closed.Add(p.Name);
            }
        }

        return new
        {
            count = closed.Count,
            message = closed.Count > 0
                ? $"已关闭 {closed.Count} 个实例（{string.Join("、", closed)}）"
                : "没有实例被关闭。",
        };
    }

    // ------------------------------------------------------------------ 离线用量总览 + 导出 CSV

    private async Task<object?> GetUsageOverviewAsync()
    {
        var profiles = _store.Profiles.ToList();
        return await Task.Run(() =>
        {
            var snapshot = new RuntimeSnapshot();
            MaybeSampleLocalUsage(profiles, snapshot, force: true);
            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            var items = new List<(AccountProfile Profile, AccountUsageSummary Summary)>();
            foreach (var p in profiles)
            {
                if (p.App == AppKind.Cursor) continue;
                var sum = _usageLedger.GetSummary(p);
                if (sum is not null)
                {
                    items.Add((p, sum));
                }
            }

            long grandToday = 0, grandWeek = 0, grandAllTime = 0;
            var dayTotals = new Dictionary<string, (long Total, long Codex, long Antigravity)>(StringComparer.Ordinal);
            var orderedDays = new List<string>(7);
            for (var i = 0; i < 7; i++)
            {
                var d = DateTime.Today.AddDays(-i).ToString("yyyy-MM-dd");
                orderedDays.Add(d);
                dayTotals[d] = (0, 0, 0);
            }

            foreach (var (p, s) in items)
            {
                grandToday += s.TodayTokens;
                grandWeek += s.WeekTokens;
                grandAllTime += s.AllTimeTokens;

                foreach (var pt in s.DailyHistory)
                {
                    if (!dayTotals.TryGetValue(pt.Date, out var cur)) continue;
                    var cx = cur.Codex + (p.App == AppKind.Codex ? pt.Total : 0);
                    var ag = cur.Antigravity + (p.App == AppKind.Antigravity ? pt.Total : 0);
                    dayTotals[pt.Date] = (cur.Total + pt.Total, cx, ag);
                }
            }

            var leaderboard = items
                .OrderByDescending(x => x.Summary.WeekTokens)
                .ThenByDescending(x => x.Summary.AllTimeTokens)
                .Select(x => new
                {
                    id = x.Profile.Id,
                    name = x.Profile.Name,
                    app = AppCatalog.ToKey(x.Profile.App),
                    appLabel = AppCatalog.Label(x.Profile.App),
                    email = x.Profile.DisplayEmail,
                    hasLogin = x.Profile.HasLogin,
                    note = x.Profile.Note ?? "",
                    todayTokens = x.Summary.TodayTokens,
                    weekTokens = x.Summary.WeekTokens,
                    allTimeTokens = x.Summary.AllTimeTokens,
                    todayInput = x.Summary.TodayBreakdown.Input,
                    todayCached = x.Summary.TodayBreakdown.CachedInput,
                    todayOutput = x.Summary.TodayBreakdown.Output,
                    quota = x.Summary.Quota is null ? null : FormatQuotaDto(x.Summary.Quota, nowUnix),
                })
                .ToList();

            var dailyTrend = orderedDays.Select(d => new
            {
                date = d,
                total = dayTotals[d].Total,
                codex = dayTotals[d].Codex,
                antigravity = dayTotals[d].Antigravity,
            }).ToList();

            return new
            {
                grandToday,
                grandWeek,
                grandAllTime,
                leaderboard,
                dailyTrend,
            };
        });
    }

    private async Task<object?> ExportUsageCsvAsync()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出纯离线用量统计 CSV",
            FileName = $"offline-usage-{DateTime.Now:yyyyMMdd-HHmm}.csv",
            DefaultExt = ".csv",
            Filter = "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
            AddExtension = true,
            OverwritePrompt = true,
        };

        if (dialog.ShowDialog(_window) != true)
        {
            return new { message = "" };
        }

        var profiles = _store.Profiles.ToList();
        var path = dialog.FileName;

        var rowsWritten = await Task.Run(() =>
        {
            MaybeSampleLocalUsage(profiles, new RuntimeSnapshot(), force: true);
            var sb = new StringBuilder();
            sb.AppendLine("应用,账号名称,邮箱,备注,今日Token,近7天Token,历史累计Token,日期,当日总Token,当日输入,当日缓存读,当日输出,当日思考");

            var count = 0;
            foreach (var p in profiles.Where(x => x.App is AppKind.Codex or AppKind.Antigravity))
            {
                var s = _usageLedger.GetSummary(p);
                if (s is null) continue;
                foreach (var d in s.DailyHistory)
                {
                    sb.Append(CsvCell(AppCatalog.Label(p.App))).Append(',')
                        .Append(CsvCell(p.Name)).Append(',')
                        .Append(CsvCell(p.CachedEmail ?? "")).Append(',')
                        .Append(CsvCell(p.Note ?? "")).Append(',')
                        .Append(s.TodayTokens).Append(',')
                        .Append(s.WeekTokens).Append(',')
                        .Append(s.AllTimeTokens).Append(',')
                        .Append(CsvCell(d.Date)).Append(',')
                        .Append(d.Total).Append(',')
                        .Append(d.Input).Append(',')
                        .Append(d.CachedInput).Append(',')
                        .Append(d.Output).Append(',')
                        .Append(d.Reasoning)
                        .AppendLine();
                    count++;
                }
            }

            // 带 UTF-8 BOM 方便 Excel 直接双击打开不乱码。
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            return count;
        });

        return new { message = $"已导出 {rowsWritten} 条离线统计记录到 {Path.GetFileName(path)}" };
    }

    private static string CsvCell(string value)
    {
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
        {
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        return value;
    }

    // ------------------------------------------------------------------ 磁盘占用与安全清缓存

    private async Task<object?> AnalyzeStorageAsync()
    {
        var profiles = _store.Profiles.ToList();
        return await Task.Run(() =>
        {
            var snapshot = new RuntimeSnapshot();
            var items = profiles.Select(p =>
            {
                var r = StorageManager.Analyze(p);
                var running = snapshot.IsRunning(p);
                return new
                {
                    id = r.ProfileId,
                    name = r.Name,
                    app = r.App,
                    appLabel = AppCatalog.Label(p.App),
                    isMain = r.IsMain,
                    isRunning = running,
                    totalBytes = r.TotalBytes,
                    totalText = StorageManager.FormatBytes(r.TotalBytes),
                    cacheBytes = r.CacheBytes,
                    cacheText = StorageManager.FormatBytes(r.CacheBytes),
                    backupBytes = r.BackupBytes,
                    backupText = StorageManager.FormatBytes(r.BackupBytes),
                    backupCount = r.BackupCount,
                };
            }).OrderByDescending(x => x.totalBytes).ToList();

            var grandTotal = items.Sum(x => x.totalBytes);
            var grandCache = items.Sum(x => x.cacheBytes);
            var grandBackup = items.Sum(x => x.backupBytes);

            return new
            {
                grandTotal,
                grandTotalText = StorageManager.FormatBytes(grandTotal),
                grandCache,
                grandCacheText = StorageManager.FormatBytes(grandCache),
                grandBackup,
                grandBackupText = StorageManager.FormatBytes(grandBackup),
                items,
            };
        });
    }

    private async Task<object?> CleanStorageAsync(JsonElement arg)
    {
        var id = ArgString(arg, "id");
        var includeBackups = arg.ValueKind == JsonValueKind.Object
                             && arg.TryGetProperty("includeBackups", out var b)
                             && b.ValueKind == JsonValueKind.True;
        var allStopped = arg.ValueKind == JsonValueKind.Object
                         && arg.TryGetProperty("allStopped", out var allEl)
                         && allEl.ValueKind == JsonValueKind.True;

        if (!allStopped)
        {
            var profile = FindProfile(id);
            if (await Task.Run(() => new RuntimeSnapshot().IsRunning(profile)))
            {
                throw new InvalidOperationException($"「{profile.Name}」正在运行，请先关闭它再清理缓存。");
            }

            var res = await Task.Run(() => StorageManager.Clean(profile, includeBackups));
            return new { message = $"「{profile.Name}」{res.Message}", freedBytes = res.FreedBytes };
        }

        var profiles = _store.Profiles.ToList();
        var (freed, cleanedProfiles, skippedRunning) = await Task.Run(() =>
        {
            var snapshot = new RuntimeSnapshot();
            long totalFreed = 0;
            var cleaned = 0;
            var skipped = 0;

            foreach (var p in profiles)
            {
                if (snapshot.IsRunning(p))
                {
                    skipped++;
                    continue;
                }

                var r = StorageManager.Clean(p, includeBackups);
                if (r.FreedBytes > 0)
                {
                    totalFreed += r.FreedBytes;
                    cleaned++;
                }
            }

            return (totalFreed, cleaned, skipped);
        });

        var note = skippedRunning > 0 ? $"（跳过 {skippedRunning} 个运行中账号）" : "";
        return new
        {
            freedBytes = freed,
            message = freed > 0
                ? $"已清理 {cleanedProfiles} 个账号，共释放 {StorageManager.FormatBytes(freed)}{note}"
                : $"没有可清理的缓存{note}",
        };
    }

    // ------------------------------------------------------------------ 加密整包与云端二处免登录

    private object GetCloudConfig() => CloudVaultSync.ToView(CloudVaultSync.LoadConfig());

    private object SaveCloudConfig(JsonElement arg)
    {
        var provider = ArgString(arg, "provider");
        var folderPath = arg.TryGetProperty("folderPath", out var fp) && fp.ValueKind == JsonValueKind.String ? fp.GetString() : null;
        var fileName = arg.TryGetProperty("fileName", out var fn) && fn.ValueKind == JsonValueKind.String ? fn.GetString() : null;
        var webDavUrl = arg.TryGetProperty("webDavUrl", out var wu) && wu.ValueKind == JsonValueKind.String ? wu.GetString() : null;
        var webDavUser = arg.TryGetProperty("webDavUser", out var wus) && wus.ValueKind == JsonValueKind.String ? wus.GetString() : null;
        var webDavPwd = arg.TryGetProperty("webDavPassword", out var wp) && wp.ValueKind == JsonValueKind.String ? wp.GetString() : null;
        var gistToken = arg.TryGetProperty("gistToken", out var gt) && gt.ValueKind == JsonValueKind.String ? gt.GetString() : null;
        var gistId = arg.TryGetProperty("gistId", out var gi) && gi.ValueKind == JsonValueKind.String ? gi.GetString() : null;

        var saved = CloudVaultSync.SaveConfig(provider, folderPath, fileName, webDavUrl, webDavUser, webDavPwd, gistToken, gistId);
        return new
        {
            message = "云同步设置已保存（凭据已用本机 DPAPI 加密保护）",
            config = CloudVaultSync.ToView(saved),
        };
    }

    private object PickCloudFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择用于云同步加密账号包的文件夹（如 OneDrive / 坚果云同步目录）",
        };

        return dialog.ShowDialog(_window) == true
            ? new { path = dialog.FolderName }
            : new { path = "" };
    }

    private List<AccountProfile> SelectVaultProfiles(JsonElement arg)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (arg.ValueKind == JsonValueKind.Object
            && arg.TryGetProperty("profileIds", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } s)
                {
                    ids.Add(s);
                }
            }
        }

        return ids.Count > 0
            ? _store.Profiles.Where(p => ids.Contains(p.Id)).ToList()
            : _store.Profiles.Where(p => p.HasLogin).ToList();
    }

    private async Task<object?> ExportVaultFileAsync(JsonElement arg)
    {
        var password = ArgString(arg, "password");
        var targets = SelectVaultProfiles(arg);
        if (targets.Count == 0)
        {
            throw new InvalidOperationException("请至少选择一个已登录的账号。");
        }

        var exported = await Task.Run(() => VaultTransfer.ExportEncrypted(targets, password));

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "保存端到端加密账号包（二处免登录）",
            FileName = $"accounts-vault-{DateTime.Now:yyyyMMdd}.casvault.json",
            DefaultExt = ".json",
            Filter = "加密账号包 (*.casvault.json;*.json)|*.casvault.json;*.json|所有文件 (*.*)|*.*",
            AddExtension = true,
            OverwritePrompt = true,
        };

        if (dialog.ShowDialog(_window) != true)
        {
            return new { message = "" };
        }

        await Task.Run(() => File.WriteAllText(dialog.FileName, exported.VaultJson, new UTF8Encoding(false)));
        var skipNote = exported.SkippedReasons.Count > 0 ? $"（跳过 {exported.SkippedReasons.Count} 个未登录或不可读账号）" : "";
        return new
        {
            message = $"已加密导出 {exported.ExportedCount} 个账号到 {Path.GetFileName(dialog.FileName)}{skipNote}",
            exportedCount = exported.ExportedCount,
        };
    }

    private object PickVaultFile()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择加密账号包（.casvault.json）",
            Filter = "加密账号包 (*.casvault.json;*.json)|*.casvault.json;*.json|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };

        if (dialog.ShowDialog(_window) != true)
        {
            return new { path = "" };
        }

        var meta = VaultTransfer.InspectEnvelope(File.ReadAllText(dialog.FileName, Encoding.UTF8));
        return new
        {
            path = dialog.FileName,
            fileName = Path.GetFileName(dialog.FileName),
            accountCount = meta.AccountCount,
            exportedAt = meta.ExportedAt,
            machine = meta.Machine,
        };
    }

    private async Task<object?> DecryptVaultFileAsync(JsonElement arg)
    {
        var path = ArgString(arg, "path");
        var password = ArgString(arg, "password");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new InvalidOperationException("请先选择有效的加密账号包文件。");
        }

        var vaultJson = await Task.Run(() => File.ReadAllText(path, Encoding.UTF8));
        return await StageDecryptedVaultAsync(vaultJson, password);
    }

    private async Task<object?> PushCloudVaultAsync(JsonElement arg)
    {
        var password = ArgString(arg, "password");
        var targets = SelectVaultProfiles(arg);
        if (targets.Count == 0)
        {
            throw new InvalidOperationException("请至少选择一个已登录的账号。");
        }

        var cfg = CloudVaultSync.LoadConfig();
        var exported = await Task.Run(() => VaultTransfer.ExportEncrypted(targets, password));
        var detail = await CloudVaultSync.PushAsync(cfg, exported.VaultJson);
        var skipNote = exported.SkippedReasons.Count > 0 ? $"；跳过 {exported.SkippedReasons.Count} 个未登录账号" : "";

        return new
        {
            message = $"已打包加密 {exported.ExportedCount} 个账号 · {detail}{skipNote}",
            config = CloudVaultSync.ToView(cfg),
        };
    }

    private async Task<object?> PullCloudVaultAsync(JsonElement arg)
    {
        var password = ArgString(arg, "password");
        var cfg = CloudVaultSync.LoadConfig();
        var vaultJson = await CloudVaultSync.PullAsync(cfg);
        return await StageDecryptedVaultAsync(vaultJson, password, CloudVaultSync.ToView(cfg));
    }

    /// <summary>
    /// 解密后的登录密文只缓存在 C# 内存里，绝不发给前端 JS；前端只拿到脱敏后的预览列表供用户勾选还原。
    /// </summary>
    private async Task<object> StageDecryptedVaultAsync(string vaultJson, string password, CloudVaultSync.CloudConfigView? updatedConfig = null)
    {
        var decrypted = await Task.Run(() => VaultTransfer.Decrypt(vaultJson, password));
        var snapshot = await Task.Run(() => new RuntimeSnapshot());

        var token = Guid.NewGuid().ToString("N");
        lock (_vaultGate)
        {
            _pendingVaultToken = token;
            _pendingVaultEntries = decrypted.Entries;
        }

        var preview = decrypted.Entries.Select(e =>
        {
            var match = VaultTransfer.FindMatchingProfile(_store, e);
            var running = match is not null && snapshot.IsRunning(match);
            return new
            {
                entryId = e.EntryId,
                app = e.App,
                appLabel = e.AppLabel,
                name = e.Name,
                isMain = e.IsMain,
                email = e.Email ?? "已登录",
                plan = e.Plan ?? "",
                note = e.Note ?? "",
                pinned = e.Pinned,
                matchAction = match is null ? "create" : "restore",
                matchTargetName = match?.Name ?? e.Name,
                targetRunning = running,
            };
        }).ToList();

        return new
        {
            vaultToken = token,
            exportedAt = decrypted.Meta.ExportedAt,
            machine = decrypted.Meta.Machine,
            accountCount = preview.Count,
            entries = preview,
            config = updatedConfig,
        };
    }

    private async Task<object?> RestoreVaultEntriesAsync(JsonElement arg)
    {
        var token = ArgString(arg, "vaultToken");
        var selectedIds = new HashSet<string>(StringComparer.Ordinal);
        if (arg.ValueKind == JsonValueKind.Object
            && arg.TryGetProperty("entryIds", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } s)
                {
                    selectedIds.Add(s);
                }
            }
        }

        List<VaultTransfer.VaultEntry> chosen;
        lock (_vaultGate)
        {
            if (string.IsNullOrEmpty(token) || !string.Equals(token, _pendingVaultToken, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("解密会话已过期，请重新拉取或选择账号包。");
            }

            chosen = selectedIds.Count > 0
                ? _pendingVaultEntries.Where(e => selectedIds.Contains(e.EntryId)).ToList()
                : _pendingVaultEntries.ToList();
        }

        if (chosen.Count == 0)
        {
            throw new InvalidOperationException("请至少勾选一个要还原的账号。");
        }

        var result = await Task.Run(() =>
        {
            var snapshot = new RuntimeSnapshot();
            return VaultTransfer.RestoreEntries(_store, chosen, p => snapshot.IsRunning(p));
        });

        lock (_vaultGate)
        {
            _pendingVaultToken = "";
            _pendingVaultEntries = new List<VaultTransfer.VaultEntry>();
        }

        _projectWatcher.Refresh();

        return new
        {
            message = VaultTransfer.FormatRestoreSummary(result),
            restored = result.Restored,
            createdProfiles = result.CreatedProfiles,
            skippedRunning = result.SkippedRunning,
            failed = result.Failed,
            details = result.Details,
        };
    }
}
