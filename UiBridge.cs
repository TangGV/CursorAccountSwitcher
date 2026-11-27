using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using CursorAccountSwitcher.Models;
using CursorAccountSwitcher.Services;
using Microsoft.Web.WebView2.Core;

namespace CursorAccountSwitcher;

/// <summary>
/// WebView2 界面与本地服务之间的桥。前端用 JSON 发请求，这里回 JSON。
/// 所有跨进程/文件系统操作都集中在这里，前端只负责渲染。
/// </summary>
public sealed partial class UiBridge
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Window _window;
    private readonly CoreWebView2 _core;
    private readonly ProfileStore _store;
    private readonly AppPrefs _prefs;
    private readonly DispatcherTimer _statusTimer;
    private readonly ProjectMirrorWatcher _projectWatcher;
    private readonly LocalUsageLedger _usageLedger;
    private long _lastUsageSampleTicks;
    private int _usageSampling;
    // 同一时刻只跑一次查询：连着点刷新、定时推送撞上手动刷新时，后来的直接复用正在进行的结果。
    private Task<List<object>>? _inflight;

    public UiBridge(Window window, CoreWebView2 core)
    {
        _window = window;
        _core = core;
        _prefs = AppPrefs.Load();
        _store = ProfileStore.Load();
        _projectWatcher = new ProjectMirrorWatcher(() => _store.Profiles.ToList());
        _usageLedger = new LocalUsageLedger();

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _statusTimer.Tick += (_, _) => _ = PushAsync();
        _statusTimer.Start();

        window.Closed += (_, _) =>
        {
            _statusTimer.Stop();
            _projectWatcher.Dispose();
        };
    }

    private AppKind CurrentApp => AppCatalog.Parse(_prefs.ActiveApp);

    // ------------------------------------------------------------------ 桥

    public void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string raw;
        try
        {
            raw = e.TryGetWebMessageAsString();
        }
        catch
        {
            return;
        }

        _ = HandleAsync(raw);    }

    private async Task HandleAsync(string raw)
    {
        long id = 0;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            id = root.GetProperty("id").GetInt64();
            var method = root.GetProperty("method").GetString() ?? "";
            var arg = root.TryGetProperty("arg", out var a) ? a : default;

            var data = await DispatchAsync(method, arg);
            await ReplyAsync(id, true, data, null);
        }
        catch (Exception ex)
        {
            await ReplyAsync(id, false, null, ex.Message);
        }
    }

    private async Task ReplyAsync(long id, bool ok, object? data, string? error)
    {
        var payload = new JsonObject
        {
            ["id"] = id,
            ["ok"] = ok,
        };
        if (ok)
        {
            payload["data"] = data is null ? null : JsonSerializer.SerializeToNode(data, Json);
        }
        else
        {
            payload["error"] = error ?? "未知错误";
        }

        var json = payload.ToJsonString(Json);
        // 参数化注入，避免手动拼接字符串时的转义问题。
        var script = $"window.__resolve({JsonSerializer.Serialize(json)});";
        try
        {
            await _core.ExecuteScriptAsync(script);
        }
        catch
        {
            // 页面已关闭，忽略。
        }
    }

    private async Task<object?> DispatchAsync(string method, JsonElement arg) => method switch
    {
        "getSettings" => await GetSettingsAsync(),
        "setSettings" => SetSettings(arg),
        "listAccounts" => await ListAccountsAsync(arg),
        "launch" => await LaunchAsync(ArgString(arg, "id")),
        "open" => await OpenWindowAsync(ArgString(arg, "id")),
        "restart" => await RestartAsync(ArgString(arg, "id")),
        "close" => await CloseAsync(ArgString(arg, "id")),
        "switchTo" => await SwitchToAsync(ArgString(arg, "id")),
        "openProject" => await OpenProjectAsync(ArgString(arg, "id")),
        "add" => AddAccount(arg),
        "rename" => RenameAccount(arg),
        "remove" => await RemoveAccountAsync(arg),
        "openDir" => OpenDir(ArgString(arg, "id")),
        "copyDir" => CopyDir(ArgString(arg, "id")),
        "openPrefs" => OpenPrefs(),
        "getShareState" => GetShareState(),
        "enableShare" => await SetShareAsync(ArgString(arg, "id"), enable: true),
        "disableShare" => await SetShareAsync(ArgString(arg, "id"), enable: false),
        "listCursorSessions" => await ListCursorSessionsAsync(arg),
        "syncCursorSessions" => await SyncCursorSessionsAsync(arg),
        "syncAntigravitySessions" => await SyncAntigravitySessionsAsync(arg),
        "syncCodexSessions" => await SyncCodexSessionsAsync(arg),
        "getUsageDetail" => await GetUsageDetailAsync(arg),
        "getUsageOverview" => await GetUsageOverviewAsync(),
        "exportUsageCsv" => await ExportUsageCsvAsync(),
        "togglePin" => TogglePin(ArgString(arg, "id")),
        "setNote" => SetNote(arg),
        "moveAccount" => MoveAccount(arg),
        "syncToolConfig" => await SyncToolConfigAsync(ArgString(arg, "id")),
        "switchBestCodex" => await SwitchBestCodexAsync(),
        "closeAll" => await CloseAllAsync(ArgString(arg, "app")),
        "analyzeStorage" => await AnalyzeStorageAsync(),
        "cleanStorage" => await CleanStorageAsync(arg),
        "getCloudConfig" => GetCloudConfig(),
        "saveCloudConfig" => SaveCloudConfig(arg),
        "pickCloudFolder" => PickCloudFolder(),
        "exportVaultFile" => await ExportVaultFileAsync(arg),
        "pickVaultFile" => PickVaultFile(),
        "decryptVaultFile" => await DecryptVaultFileAsync(arg),
        "pushCloudVault" => await PushCloudVaultAsync(arg),
        "pullCloudVault" => await PullCloudVaultAsync(arg),
        "restoreVaultEntries" => await RestoreVaultEntriesAsync(arg),
        "exitApp" => ExitApp(),
        "exportLogin" => await ExportLoginAsync(arg),
        "pickLoginFile" => PickLoginFile(),
        "importLogin" => await ImportLoginAsync(arg),
        "copyLogin" => await CopyLoginAsync(arg),
        "importLoginText" => await ImportLoginTextAsync(arg),
        _ => throw new InvalidOperationException($"未知方法：{method}"),
    };

    private static string ArgString(JsonElement arg, string name)
    {
        if (arg.ValueKind != JsonValueKind.Object) return "";
        return arg.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";
    }

    // ------------------------------------------------------------------ 设置

    private Task<object> GetSettingsAsync()
    {
        var hotkeyActive = _window is MainWindow mw && mw.HotkeyActive;
        var activeApp = AppCatalog.ToKey(CurrentApp);
        var syncSettings = _prefs.SyncSettingsFromMain;
        var syncSession = _prefs.SyncSessionFromMain;
        var syncToolConfigs = _prefs.SyncToolConfigsFromMain;
        var shareAntigravitySessions = _prefs.ShareAntigravitySessions;
        var shareCodexSessions = _prefs.ShareCodexSessions;
        var useClassicWindow = _prefs.UseClassicWindow;
        var minimizeToTray = _prefs.MinimizeToTray;
        var globalHotkeyEnabled = _prefs.GlobalHotkeyEnabled;
        var theme = string.Equals(_prefs.Theme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";

        return Task.Run<object>(() =>
        {
            var cursorInstall = FindInstall(AppKind.Cursor);
            var antigravityInstall = FindInstall(AppKind.Antigravity);
            var codexInstall = FindInstall(AppKind.Codex);
            return new
            {
                activeApp,
                appLabel = "账号",
                supportsWindowMode = true,
                supportsSync = true,
                syncSettings,
                syncSession,
                syncToolConfigs,
                shareAntigravitySessions,
                shareCodexSessions,
                projectWatcherActive = _projectWatcher.WatchedDirectoryCount > 0,
                useClassicWindow,
                minimizeToTray,
                globalHotkeyEnabled,
                hotkeyActive,
                startWithWindows = AutoStartService.IsEnabled(),
                theme,
                installPath = cursorInstall?.Path,
                installVersion = cursorInstall?.Version ?? "",
                installLabel = cursorInstall is null ? "" : Path.GetFileName(Path.GetDirectoryName(cursorInstall.Value.Path)),
                otherVersions = OtherVersions(AppKind.Cursor, cursorInstall?.Path),
                cursorVersion = cursorInstall?.Version ?? "",
                antigravityPath = antigravityInstall?.Path,
                antigravityVersion = antigravityInstall?.Version ?? "",
                codexPath = codexInstall?.Path,
                codexVersion = codexInstall?.Version ?? "",
            };
        });
    }

    // 安装版本信息几乎不变，但收集一次要扫注册表和开始菜单（上百毫秒）。
    private static readonly TimeSpan VersionsCacheTtl = TimeSpan.FromMinutes(5);
    private static (List<string> Others, DateTime Expires)? _otherVersionsCache;
    private static readonly object VersionsCacheGate = new();

    private List<string> OtherVersions(AppKind app, string? chosenPath)
    {
        if (chosenPath is null) return new List<string>();

        lock (VersionsCacheGate)
        {
            if (_otherVersionsCache is { } cached && cached.Expires > DateTime.UtcNow)
            {
                return cached.Others;
            }
        }

        IEnumerable<(string Path, string Version)> installs = app switch
        {
            AppKind.Antigravity => AntigravityLocator.CollectInstalls().Select(i => (i.ExePath, i.Version)),
            AppKind.Codex => Array.Empty<(string, string)>(),
            _ => CursorLocator.CollectInstalls().Select(i => (i.ExePath, i.Version)),
        };

        var others = installs
            .Where(i => !PathsEqual(i.Path, chosenPath))
            .Select(i => i.Version)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct()
            .ToList();

        lock (VersionsCacheGate)
        {
            _otherVersionsCache = (others, DateTime.UtcNow + VersionsCacheTtl);
        }

        return others;
    }
    private object SetSettings(JsonElement arg)
    {
        if (arg.ValueKind == JsonValueKind.Object)
        {
            if (arg.TryGetProperty("syncSettings", out var a) && a.ValueKind is JsonValueKind.True or JsonValueKind.False)
                _prefs.SyncSettingsFromMain = a.GetBoolean();
            if (arg.TryGetProperty("syncSession", out var b) && b.ValueKind is JsonValueKind.True or JsonValueKind.False)
                _prefs.SyncSessionFromMain = b.GetBoolean();
            if (arg.TryGetProperty("syncToolConfigs", out var tc) && tc.ValueKind is JsonValueKind.True or JsonValueKind.False)
                _prefs.SyncToolConfigsFromMain = tc.GetBoolean();
            if (arg.TryGetProperty("minimizeToTray", out var tray) && tray.ValueKind is JsonValueKind.True or JsonValueKind.False)
                _prefs.MinimizeToTray = tray.GetBoolean();
            if (arg.TryGetProperty("globalHotkeyEnabled", out var hk) && hk.ValueKind is JsonValueKind.True or JsonValueKind.False)
                _prefs.GlobalHotkeyEnabled = hk.GetBoolean();
            if (arg.TryGetProperty("startWithWindows", out var auto) && auto.ValueKind is JsonValueKind.True or JsonValueKind.False)
                AutoStartService.SetEnabled(auto.GetBoolean());
            if (_window is MainWindow desktopWin)
            {
                desktopWin.ApplyDesktopPrefs(_prefs.MinimizeToTray, _prefs.GlobalHotkeyEnabled);
            }
            if (arg.TryGetProperty("shareAntigravitySessions", out var share) && share.ValueKind is JsonValueKind.True or JsonValueKind.False)
                _prefs.ShareAntigravitySessions = share.GetBoolean();
            if (arg.TryGetProperty("shareCodexSessions", out var codexShare) && codexShare.ValueKind is JsonValueKind.True or JsonValueKind.False)
                _prefs.ShareCodexSessions = codexShare.GetBoolean();
            if (arg.TryGetProperty("useClassicWindow", out var c) && c.ValueKind is JsonValueKind.True or JsonValueKind.False)
                _prefs.UseClassicWindow = c.GetBoolean();
            if (arg.TryGetProperty("activeApp", out var app) && app.ValueKind == JsonValueKind.String)
                _prefs.ActiveApp = AppCatalog.ToKey(AppCatalog.Parse(app.GetString()));
            if (arg.TryGetProperty("theme", out var theme) && theme.ValueKind == JsonValueKind.String)
            {
                _prefs.Theme = string.Equals(theme.GetString(), "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
                if (_window is MainWindow mainWin)
                {
                    mainWin.ApplyTheme(_prefs.Theme);
                }
            }
            _prefs.Save();
        }
        return new { ok = true };
    }

    public void SavePrefs() => _prefs.Save();

    // ------------------------------------------------------------------ 账号

    private async Task<object?> ListAccountsAsync(JsonElement arg)
    {
        var deep = arg.ValueKind == JsonValueKind.Object
                   && arg.TryGetProperty("deep", out var d)
                   && d.ValueKind == JsonValueKind.True;

        return await CollectAsync(deep);
    }

    /// <summary>
    /// 取账号列表。同一时刻只有一次查询在跑，后来的调用直接等同一个结果，
    /// 所以连点刷新不会排队堆出一串几秒的查询。
    /// </summary>
    private Task<List<object>> CollectAsync(bool deep)
    {
        var inflight = _inflight;
        if (inflight is not null)
        {
            return inflight;
        }

        var profiles = _store.Profiles.ToList();
        var task = Task.Run(() => ListDtos(profiles, deep));
        _inflight = task;

        // 任务结束后清掉句柄，下次请求才会真正重查。
        _ = task.ContinueWith(_ =>
        {
            Interlocked.CompareExchange(ref _inflight, null, task);
        }, TaskScheduler.Default);

        return task;
    }

    private List<object> ListDtos(bool deep) => ListDtos(_store.Profiles.ToList(), deep);

    private List<object> ListDtos(IReadOnlyList<AccountProfile> profiles, bool deep)
    {
        // 进程表和窗口表各查一次，账号数量不影响耗时。
        var snapshot = new RuntimeSnapshot();
        var notices = CollectNotices(profiles);
        ScheduleLocalUsageSample(profiles, snapshot, force: deep);

        var bestCodexId = FindBestIdleCodexId(profiles, snapshot);

        return profiles
            .Select((profile, index) => (profile, index))
            .OrderBy(x => x.profile.App switch
            {
                AppKind.Antigravity => 1,
                AppKind.Codex => 2,
                _ => 0,
            })
            .ThenBy(x => x.profile.Pinned ? 0 : 1)
            .ThenBy(x => x.profile.IsMain ? 0 : 1)
            .ThenBy(x => x.profile.SortOrder)
            .ThenBy(x => x.index)
            .Select(x => ToDto(x.profile, snapshot, notices, deep, bestCodexId))
            .ToList();
    }

    /// <summary>
    /// 读最近的通知并判断归属，返回 账号 ID → 最新一条通知。
    ///
    /// 为什么要在切换器里做这件事：Windows 点 toast 只会按 AUMID 拉起默认实例
    /// （见 NotificationFeed 的说明），所以「哪条通知属于哪个账号」必须自己记，
    /// 用户直接点卡片上的通知就能跳到正确的窗口。
    /// </summary>
    private static Dictionary<string, NotificationFeed.Item> CollectNotices(IReadOnlyList<AccountProfile> profiles)
    {
        var result = new Dictionary<string, NotificationFeed.Item>(StringComparer.OrdinalIgnoreCase);

        var items = NotificationFeed.ReadRecent();
        if (items.Count == 0)
        {
            return result;
        }

        foreach (var item in items)
        {
            var attribution = NotificationAttribution.Attribute(item, profiles);
            if (attribution.ProfileId is null)
            {
                continue;
            }

            // items 按时间倒序，先到先得 = 每个账号只留最新一条。
            if (!result.ContainsKey(attribution.ProfileId))
            {
                result[attribution.ProfileId] = item;
            }
        }

        return result;
    }

    /// <summary>定时把状态推给前端（保持卡片上的运行状态实时）。</summary>
    private async Task PushAsync()
    {
        try
        {
            var items = await CollectAsync(deep: false);
            var json = JsonSerializer.Serialize(items, Json);
            var script = $"window.__updateList && window.__updateList({JsonSerializer.Serialize(json)});";
            await _core.ExecuteScriptAsync(script);
        }
        catch
        {
            // 页面未就绪或已关闭时忽略。
        }
    }

    private object ToDto(AccountProfile p, RuntimeSnapshot snapshot,
        IReadOnlyDictionary<string, NotificationFeed.Item> notices, bool deep, string? bestCodexId = null)
    {
        var pids = snapshot.PidsOf(p);
        var isRunning = pids.Count > 0;
        // 进程在但窗口不可见：用户关掉的是窗口，应用还挂在托盘里。
        var isHidden = isRunning && !snapshot.HasVisibleWindow(pids);
        var share = InspectShare(p);

        if (deep)
        {
            if (p.App == AppKind.Antigravity)
            {
                p.CachedEmail = AntigravityLoginReader.ReadUsername(p.DataDir);
                p.Membership = null;
            }
            else if (p.App == AppKind.Codex)
            {
                var info = CodexLoginReader.Read(p.DataDir);
                p.CachedEmail = info.Email;
                p.Membership = info.Plan;
            }
            else
            {
                var info = StateDbReader.Read(p.DataDir);
                p.CachedEmail = info?.Email;
                p.Membership = info?.Membership;
            }
        }

        return new
        {
            id = p.Id,
            name = p.Name,
            app = AppCatalog.ToKey(p.App),
            dataDir = p.DataDir,
            isMain = p.IsMain,
            pinned = p.Pinned,
            note = p.Note ?? "",
            sortOrder = p.SortOrder,
            isBestCodex = bestCodexId is not null && string.Equals(bestCodexId, p.Id, StringComparison.Ordinal),
            isRunning,
            isHidden,
            hasLogin = p.HasLogin,
            displayEmail = p.DisplayEmail,
            membershipText = p.MembershipText,
            statusText = StatusText(p, isRunning, isHidden),
            dataDirExists = SafeExists(p.DataDir),
            shareStatus = share?.Status,
            shareBadge = share is null ? "" : ShareLinks.BadgeText(share),
            shareDetail = share?.Detail ?? "",
            canShare = share?.Status is "off" or "partial",
            usage = BuildUsageCardDto(p),
            notice = notices.TryGetValue(p.Id, out var n)
                ? new { title = n.Title, body = n.Body, at = n.Arrival.ToString("MM-dd HH:mm") }
                : null,
        };
    }

    private static string StatusText(AccountProfile p, bool isRunning, bool isHidden)
    {
        if (isHidden)
        {
            return p.HasLogin ? "已在后台 · 窗口已关闭" : "后台运行 · 未登录";
        }

        if (isRunning)
        {
            return p.HasLogin ? "运行中" : "运行中 · 未登录";
        }

        return p.HasLogin ? "已登录 · 未启动" : "未登录";
    }

    private static bool SafeExists(string path)
    {
        try { return Directory.Exists(path); }
        catch { return false; }
    }

    private AccountProfile FindProfile(string id)
    {
        var profile = _store.Profiles.FirstOrDefault(p => p.Id == id);
        if (profile is null)
        {
            throw new InvalidOperationException("找不到这个账号，可能已被移除。");
        }
        return profile;
    }

    // ------------------------------------------------------------------ 启动 / 关闭

    private async Task<object?> LaunchAsync(string id)
    {
        var profile = FindProfile(id);
        var exe = await Task.Run(() => RequireExe(profile.App));

        if (profile.App == AppKind.Codex)
        {
            return await LaunchCodexAsync(profile, exe, settleMs: 250);
        }

        var runningMessage = await TryShowRunningAsync(profile);
        if (runningMessage is not null)
        {
            return new { message = runningMessage };
        }

        return await StartInstanceAsync(profile, exe, settleMs: 250);
    }

    /// <summary>
    /// 已经在跑就不再开新窗口，而是把现有窗口显示出来并切到前台。
    /// 用户点窗口的关闭按钮只是把窗口藏起来（进程还在托盘），这时也能恢复。
    /// 返回 null 表示没在运行，可以真正启动。
    /// </summary>
    private static async Task<string?> TryShowRunningAsync(AccountProfile profile) =>
        await Task.Run(() =>
        {
            var snapshot = new RuntimeSnapshot();
            var pids = snapshot.PidsOf(profile);
            if (pids.Count == 0)
            {
                return null;
            }

            if (snapshot.TryShowAny(pids))
            {
                return $"「{profile.Name}」已经在运行，已切换到它的窗口。";
            }

            return $"「{profile.Name}」的进程还在后台运行，但没找到窗口。可以先关掉它再重新启动。";
        }).ConfigureAwait(true);

    /// <summary>真正启动一个新实例。调用方已经确认它没在运行。</summary>
    private async Task<object?> StartInstanceAsync(AccountProfile profile, string exe, int settleMs = 1500)
    {
        if (profile.App == AppKind.Codex)
        {
            return await LaunchCodexAsync(profile, exe, settleMs);
        }

        var mode = WindowModeFor(profile);
        await Task.Run(() =>
        {
            PrepareDataDir(profile, idle: true);

            try
            {
                InstanceService.Launch(
                    exe,
                    profile.DataDir,
                    DefaultDir(profile),
                    mode,
                    environment: AppCatalog.IsolatedEnvironment(profile));
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("启动失败：" + ex.Message);
            }
        });

        if (settleMs > 0)
        {
            await Task.Delay(settleMs);
        }

        return new { message = $"正在启动「{profile.Name}」…" };
    }

    /// <summary>
    /// 启动 Codex 副实例。登录、会话、配置通过 CODEX_HOME 隔离在这个账号自己的目录里，
    /// 窗口数据用 --user-data-dir 指到同一个目录（商店版 26.1111+ 认这个参数）。
    /// 归属判断也按命令行里的这个目录走，和 Cursor / Antigravity 一致。
    /// </summary>
    private async Task<object?> LaunchCodexAsync(AccountProfile profile, string exe, int settleMs = 1000)
    {
        var runningMessage = await TryShowRunningAsync(profile);
        if (runningMessage is not null)
        {
            return new { message = runningMessage };
        }

        await Task.Run(() =>
        {
            PrepareDataDir(profile, idle: true);

            try
            {
                InstanceService.Launch(
                    exe,
                    profile.DataDir,
                    DefaultDir(profile),
                    mode: null,
                    environment: profile.IsMain ? null : CodexShare.LaunchEnvironment(profile));
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("启动失败：" + ex.Message);
            }
        });

        if (settleMs > 0)
        {
            await Task.Delay(settleMs);
        }

        return new { message = $"正在启动「{profile.Name}」…" };
    }

    /// <summary>
    /// 启动前准备：确保目录存在，按偏好同步设置与会话。
    /// <paramref name="idle"/> 表示调用方已经确认这个账号没在运行——换链接、写项目清单、改 config.toml
    /// 都只能在这时候做，运行中的实例握着旧目录的句柄、也会整文件改写这些配置。
    /// </summary>
    private void PrepareDataDir(AccountProfile profile, bool idle)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(profile.HomeDir))
            {
                Directory.CreateDirectory(profile.HomeDir);
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("创建数据目录失败：" + ex.Message);
        }

        if (idle && !profile.IsMain)
        {
            PrepareShare(profile);
        }

        if (profile.IsMain) return;

        try
        {
            Directory.CreateDirectory(profile.DataDir);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("创建数据目录失败：" + ex.Message);
        }

        if (profile.App != AppKind.Cursor)
        {
            if (idle && _prefs.SyncToolConfigsFromMain)
            {
                try
                {
                    ToolConfigSync.SyncFromMain(profile);
                }
                catch
                {
                    // 配置同步失败不阻断账号启动。
                }
            }

            return;
        }

        if (_prefs.SyncSettingsFromMain)
        {
            var result = SettingsSync.SyncFromMain(DefaultDir(profile), profile.DataDir, profile.SyncedHashes);
            if (result.Synced.Count > 0 || result.Skipped.Count > 0)
            {
                _store.Save();
            }
        }

        if (_prefs.SyncSessionFromMain)
        {
            SessionSync.SyncFromMain(DefaultDir(profile), profile.DataDir);
        }
    }

    /// <summary>
    /// 共享开关打开时，启动前把链接补齐，并把会话之外跟着走的东西对齐：
    /// Antigravity 是项目清单（两个方向），Codex 是工作区信任。
    /// 共享失败按「用自己目录」处理，启动本身不受影响。
    /// </summary>
    private void PrepareShare(AccountProfile profile)
    {
        try
        {
            switch (profile.App)
            {
                case AppKind.Antigravity when _prefs.ShareAntigravitySessions:
                    if (SessionShare.Inspect(profile).Status != "on")
                    {
                        SessionShare.Enable(profile);
                    }
                    else
                    {
                        SessionShare.SyncProjects(profile);
                    }

                    _projectWatcher.Refresh();
                    break;

                case AppKind.Antigravity:
                    // 开关关着但这个账号单独开过共享：项目清单照样要跟上。
                    SessionShare.SyncProjects(profile);
                    _projectWatcher.Refresh();
                    break;

                case AppKind.Codex when _prefs.ShareCodexSessions:
                    if (CodexShare.Inspect(profile).Status != "on")
                    {
                        CodexShare.Enable(profile);
                    }
                    else
                    {
                        CodexShare.SyncTrust(profile);
                    }

                    break;

                case AppKind.Codex when CodexShare.Inspect(profile).Status == "on":
                    CodexShare.SyncTrust(profile);
                    break;
            }
        }
        catch
        {
            // 见方法注释。
        }
    }

    private static ShareState? InspectShare(AccountProfile profile) => profile.App switch
    {
        AppKind.Antigravity => SessionShare.Inspect(profile),
        AppKind.Codex => CodexShare.Inspect(profile),
        _ => null,
    };

    /// <summary>
    /// 「打开」：只把已有窗口显示出来并切到前台，不启动新进程。
    /// 进程不在运行时给出提示，由用户决定用「重启」拉起来。
    /// </summary>
    private async Task<object?> OpenWindowAsync(string id)
    {
        var profile = FindProfile(id);

        // 枚举进程和窗口都要走系统 API，放到后台线程，别卡住界面。
        var result = await Task.Run(() =>
        {
            var snapshot = new RuntimeSnapshot();
            var pids = snapshot.PidsOf(profile);

            if (pids.Count == 0)
            {
                return $"「{profile.Name}」没有在运行，用「重启」或「启动」把它拉起来。";
            }

            if (!snapshot.TryShowAny(pids))
            {
                return $"没找到「{profile.Name}」的窗口，它可能在后台运行。用「重启」重新打开。";
            }

            return "";
        });

        if (result.Length > 0)
        {
            throw new InvalidOperationException(result);
        }

        return new { message = $"已切到「{profile.Name}」的窗口" };
    }

    /// <summary>「重启」：先关掉现有实例，再按当前偏好重新启动。</summary>
    private async Task<object?> RestartAsync(string id)
    {
        var profile = FindProfile(id);
        var exe = await Task.Run(() => RequireExe(profile.App));

        if (await CloseInstanceAsync(profile))
        {
            // 等进程真正退干净，否则新进程会把请求转给旧实例然后就退出。
            await WaitUntilStoppedAsync(profile);
        }

        return await StartInstanceAsync(profile, exe);
    }

    /// <summary>等进程真正消失（关闭/重启后进程收尾需要一点时间）。</summary>
    private static async Task WaitUntilStoppedAsync(AccountProfile profile)
    {
        for (var i = 0; i < 15; i++)
        {
            var stillRunning = await Task.Run(() => new RuntimeSnapshot().IsRunning(profile))
                .ConfigureAwait(true);

            if (!stillRunning)
            {
                return;
            }

            await Task.Delay(400);
        }
    }

    private async Task<object?> CloseAsync(string id)
    {
        var profile = FindProfile(id);

        if (profile.App is AppKind.Codex or AppKind.Antigravity)
        {
            await Task.Run(() => MaybeSampleLocalUsage(_store.Profiles.ToList(), new RuntimeSnapshot(), force: true));
        }

        if (!await CloseInstanceAsync(profile))
        {
            throw new InvalidOperationException($"没有找到「{profile.Name}」的运行实例。");
        }

        // 从点关闭到进程真正消失有一段收尾时间，等它落定再回前端，
        // 否则卡片要等定时刷新才变，看起来像「已经关了还显示运行中」。
        await WaitUntilStoppedAsync(profile);
        return new { message = $"已关闭「{profile.Name}」" };
    }

    /// <summary>
    /// 结束某个账号的实例。返回是否真的找到了实例。
    ///
    /// 三种应用的退出行为不一样，实测结果：
    ///   - Cursor / Antigravity（VS Code）：窗口可见时发 WM_CLOSE 会走正常退出，有未保存内容会弹提示。
    ///     窗口隐藏时先显示出来再发，否则它只会再隐藏一次。
    ///   - Codex 桌面版：完全不响应 WM_CLOSE（隐藏态、显示态、taskkill 不带 /F 都试过，
    ///     一律当成「隐藏到托盘」），只能结束进程树。它是对话应用，没有未保存文件，
    ///     强杀代价可接受，所以只给它很短的时间窗口、避免用户白等。
    /// </summary>
    private async Task<bool> CloseInstanceAsync(AccountProfile profile) =>
        await Task.Run(() =>
        {
            var snapshot = new RuntimeSnapshot();
            var pids = snapshot.PidsOf(profile);
            if (pids.Count == 0)
            {
                return false;
            }

            var gracefulWait = profile.App == AppKind.Codex ? 1500 : 6000;

            foreach (var pid in pids)
            {
                var window = snapshot.TryGetWindow(pid, out var info) ? info : default;

                if (window.Handle == IntPtr.Zero)
                {
                    NativeWindows.KillTree(pid);
                    continue;
                }

                // 隐藏的窗口先叫出来：WM_CLOSE 对隐藏窗口多半无效，
                // 而且用户也看不到可能弹出的保存提示。
                // Codex 不响应 WM_CLOSE，显示出来只会闪一下，跳过。
                if (!window.Visible && profile.App != AppKind.Codex)
                {
                    NativeWindows.TryShowAndActivate(window.Handle);
                }

                if (NativeWindows.TryCloseGracefully(pid, window.Handle, gracefulWait))
                {
                    continue;
                }

                NativeWindows.KillTree(pid);
            }

            // Antigravity 的语言服务是另一个进程，主进程走了它可能还占着目录。
            if (profile.App == AppKind.Antigravity)
            {
                foreach (var pid in snapshot.LanguageServerPids(pids))
                {
                    NativeWindows.KillTree(pid);
                }
            }

            return true;
        }).ConfigureAwait(true);

    private async Task<object?> OpenProjectAsync(string id)
    {
        var profile = FindProfile(id);
        var exe = await Task.Run(() => RequireExe(profile.App));

        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = $"选择要用「{profile.Name}」打开的项目文件夹",
        };

        if (dialog.ShowDialog(_window) != true)
        {
            return new { message = "" };
        }

        var folder = dialog.FolderName;
        var mode = WindowModeFor(profile);
        await Task.Run(() =>
        {
            var idle = !new RuntimeSnapshot().IsRunning(profile);
            PrepareDataDir(profile, idle);
            InstanceService.Launch(
                exe,
                profile.DataDir,
                DefaultDir(profile),
                mode,
                folder,
                profile.App == AppKind.Codex && !profile.IsMain
                    ? CodexShare.LaunchEnvironment(profile)
                    : AppCatalog.IsolatedEnvironment(profile));
        });
        return new { message = "已发出打开请求" };
    }

    /// <summary>
    /// 「切换到这个账号」：关掉同一应用里其它正在运行的账号，再启动（或叫出）这一个。
    ///
    /// 配合会话共享就是无缝换号：A 账号额度用完了，一键切到 B，侧边栏还是那批会话，接着聊。
    /// 不关也能并行跑，但同一个会话两边同时开着容易互相覆盖已读和草稿，切换语义更干净。
    /// </summary>
    private async Task<object?> SwitchToAsync(string id)
    {
        var profile = FindProfile(id);
        var exe = await Task.Run(() => RequireExe(profile.App));

        var others = await Task.Run(() =>
        {
            var snapshot = new RuntimeSnapshot();
            if (profile.App is AppKind.Codex or AppKind.Antigravity)
            {
                MaybeSampleLocalUsage(_store.Profiles.ToList(), snapshot, force: true);
            }
            return _store.Profiles
                .Where(p => p.App == profile.App && p.Id != profile.Id && snapshot.IsRunning(p))
                .ToList();
        });

        var closed = new List<string>();
        foreach (var other in others)
        {
            if (await CloseInstanceAsync(other))
            {
                await WaitUntilStoppedAsync(other);
                closed.Add(other.Name);
            }
        }

        var runningMessage = await TryShowRunningAsync(profile);
        if (runningMessage is null)
        {
            await StartInstanceAsync(profile, exe);
        }

        var prefix = closed.Count > 0 ? $"已关闭「{string.Join("」「", closed)}」，" : "";
        return new { message = $"{prefix}已切换到「{profile.Name}」" };
    }

    /// <summary>
    /// 当前偏好的窗口模式。Codex 没有这些窗口参数，返回 null。
    /// </summary>
    private InstanceService.WindowMode? WindowModeFor(AccountProfile profile) => profile.App switch
    {
        AppKind.Cursor => _prefs.UseClassicWindow
            ? InstanceService.WindowMode.Editor
            : InstanceService.WindowMode.Agent,
        _ => null,
    };

    // ------------------------------------------------------------------ 增删改

    private object AddAccount(JsonElement arg)
    {
        var name = ArgString(arg, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException("名字不能为空。");
        }

        var requested = ArgString(arg, "app");
        var app = string.IsNullOrWhiteSpace(requested) ? CurrentApp : AppCatalog.Parse(requested);
        var profile = _store.Add(name.Trim(), app);
        if (app == AppKind.Antigravity)
        {
            _projectWatcher.Refresh();
        }
        return new { id = profile.Id, name = profile.Name };
    }

    private object RenameAccount(JsonElement arg)
    {
        var profile = FindProfile(ArgString(arg, "id"));
        var name = ArgString(arg, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException("名字不能为空。");
        }

        profile.Name = name.Trim();
        _store.Save();
        return new { ok = true };
    }

    private async Task<object?> RemoveAccountAsync(JsonElement arg)
    {
        var profile = FindProfile(ArgString(arg, "id"));

        if (profile.IsMain)
        {
            throw new InvalidOperationException("主账号不能移除。");
        }

        if (await Task.Run(() => new RuntimeSnapshot().IsRunning(profile)))
        {
            throw new InvalidOperationException("这个账号正在运行，请先关闭它再移除。");
        }

        var deleteData = arg.ValueKind == JsonValueKind.Object
                         && arg.TryGetProperty("deleteData", out var d)
                         && d.ValueKind == JsonValueKind.True;

        var dataPath = AppCatalog.SandboxRoot(profile) ?? profile.DataDir;

        // 先摘掉会话共享链接：junction 在递归删除时会被当成普通目录，
        // 顺着链接就会删到主账号的会话数据。RemoveJunction 只摘链接不碰目标。
        if (profile.App == AppKind.Antigravity && SessionShare.CanShare(profile, out _)
            && SessionShare.StoreRootFor(profile) is { } storeRoot)
        {
            ShareLinks.RemoveLinks(storeRoot, SessionShare.Names);
        }

        if (profile.App == AppKind.Codex && CodexShare.CanShare(profile, out _))
        {
            ShareLinks.RemoveLinks(profile.DataDir, CodexShare.Names);
        }

        if (deleteData && SafeExists(dataPath))
        {
            try
            {
                Directory.Delete(dataPath, recursive: true);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("删除数据目录失败：" + ex.Message);
            }
        }

        _store.Remove(profile);
        _usageLedger.RemoveProfile(profile.Id);
        if (profile.App == AppKind.Antigravity)
        {
            _projectWatcher.Refresh();
        }
        return new { ok = true };
    }

    // ------------------------------------------------------------------ 杂项

    private object OpenDir(string id)
    {
        var profile = FindProfile(id);
        OpenPath(AppCatalog.BrowseDir(profile));
        return new { ok = true };
    }

    private object CopyDir(string id)
    {
        var profile = FindProfile(id);
        Clipboard.SetText(AppCatalog.BrowseDir(profile));
        return new { ok = true };
    }

    private object OpenPrefs()
    {
        OpenPath(AppPrefs.RootDir);
        return new { ok = true };
    }

    // ---------------------------------------------------------------- 会话共享

    /// <summary>返回所有 Antigravity / Codex 账号的共享状态，供界面标记。</summary>
    private object GetShareState()
    {
        var items = _store.Profiles
            .Where(p => p.App is AppKind.Antigravity or AppKind.Codex)
            .Select(p =>
            {
                var state = InspectShare(p)!;
                return new
                {
                    id = p.Id,
                    name = p.Name,
                    app = AppCatalog.ToKey(p.App),
                    isMain = p.IsMain,
                    status = state.Status,
                    detail = state.Detail,
                    badge = ShareLinks.BadgeText(state),
                    targetPath = state.TargetPath,
                    linked = state.Linked,
                    projectsStatus = state.ProjectsStatus,
                    projectsMirrored = state.ProjectsMirrored,
                };
            })
            .ToList();

        return new
        {
            enabled = _prefs.ShareAntigravitySessions,
            codexEnabled = _prefs.ShareCodexSessions,
            codexHome = CodexShare.MainHome,
            storeRoot = SessionShare.StoreRoot,
            storeExists = SafeExists(SessionShare.StoreRoot),
            sourceProjects = SafeExists(ProjectMirror.SourceRoot),
            items,
        };
    }

    /// <summary>
    /// 打开 / 撤销某个 Antigravity 或 Codex 副账号的会话共享。
    /// 必须先关掉实例：链接切换过程中应用正持有目录句柄，改完它会继续往旧路径写。
    /// </summary>
    private async Task<object?> SetShareAsync(string id, bool enable)
    {
        var profile = FindProfile(id);

        if (profile.App is not (AppKind.Antigravity or AppKind.Codex))
        {
            throw new InvalidOperationException("只有 Antigravity 和 Codex 账号支持会话共享。");
        }

        if (await Task.Run(() => new RuntimeSnapshot().IsRunning(profile)))
        {
            var verb = enable ? "开启" : "撤销";
            throw new InvalidOperationException($"「{profile.Name}」正在运行，请先关闭它再{verb}会话共享。");
        }

        var result = await Task.Run(() => (profile.App, enable) switch
        {
            (AppKind.Codex, true) => CodexShare.Enable(profile),
            (AppKind.Codex, false) => CodexShare.Disable(profile),
            (_, true) => SessionShare.Enable(profile),
            _ => SessionShare.Disable(profile),
        });

        if (profile.App == AppKind.Antigravity)
        {
            _projectWatcher.Refresh();
        }

        return new
        {
            message = result.Message,
            state = new
            {
                status = result.State.Status,
                detail = result.State.Detail,
                badge = ShareLinks.BadgeText(result.State),
                linked = result.State.Linked,
                projectsStatus = result.State.ProjectsStatus,
                projectsMirrored = result.State.ProjectsMirrored,
            },
        };
    }

    // ---------------------------------------------------------------- 点击同步会话

    /// <summary>只读列出 Cursor 来源账号的最近会话，并对照目标账号标出同步状态。</summary>
    private async Task<object?> ListCursorSessionsAsync(JsonElement arg)
    {
        var source = FindProfile(ArgString(arg, "sourceId"));
        var targetId = ArgString(arg, "targetId");
        var target = string.IsNullOrWhiteSpace(targetId) ? null : FindProfile(targetId);

        if (source.App != AppKind.Cursor || (target is not null && target.App != AppKind.Cursor))
        {
            throw new InvalidOperationException("只有 Cursor 账号支持按会话选择同步。");
        }

        var limit = arg.ValueKind == JsonValueKind.Object
                    && arg.TryGetProperty("limit", out var limEl)
                    && limEl.ValueKind == JsonValueKind.Number
                    && limEl.TryGetInt32(out var parsedLimit)
            ? parsedLimit
            : 60;

        return await Task.Run(() =>
        {
            var items = CursorConversationSync.ListConversations(source.DataDir, target?.DataDir, limit);
            var targetRunning = target is not null && new RuntimeSnapshot().IsRunning(target);
            var targetInitialized = target is not null && File.Exists(StateDbReader.GetStateDbPath(target.DataDir));
            return new
            {
                targetRunning,
                targetInitialized,
                items = items.Select(i => new
                {
                    composerId = i.ComposerId,
                    name = i.Name,
                    subtitle = i.Subtitle,
                    workspaceId = i.WorkspaceId,
                    workspaceName = i.WorkspaceName,
                    mode = i.Mode,
                    createdAt = i.CreatedAt,
                    lastUpdatedAt = i.LastUpdatedAt,
                    isArchived = i.IsArchived,
                    syncStatus = i.SyncStatus,
                }).ToList(),
            };
        });
    }

    /// <summary>Cursor 离线冷同步：搬运选定会话及关联 Blob，并可选合并去重白名单 UI 状态。</summary>
    private async Task<object?> SyncCursorSessionsAsync(JsonElement arg)
    {
        var source = FindProfile(ArgString(arg, "sourceId"));
        var target = FindProfile(ArgString(arg, "targetId"));

        if (source.App != AppKind.Cursor || target.App != AppKind.Cursor)
        {
            throw new InvalidOperationException("只能在 Cursor 账号之间同步。");
        }

        if (string.Equals(source.Id, target.Id, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("来源账号和目标账号不能是同一个。");
        }

        var includeUiState = arg.ValueKind == JsonValueKind.Object
                             && arg.TryGetProperty("includeUiState", out var uiEl)
                             && uiEl.ValueKind == JsonValueKind.True;

        var composerIds = new List<string>();
        if (arg.ValueKind == JsonValueKind.Object
            && arg.TryGetProperty("composerIds", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        composerIds.Add(s);
                    }
                }
            }
        }

        if (composerIds.Count == 0 && !includeUiState)
        {
            throw new InvalidOperationException("请至少选择一条会话，或勾选同步界面状态。");
        }

        if (await Task.Run(() => new RuntimeSnapshot().IsRunning(target)))
        {
            throw new InvalidOperationException($"「{target.Name}」正在运行，请先关闭它再同步会话。");
        }

        var res = await Task.Run(() =>
            CursorConversationSync.SyncConversations(source.DataDir, target.DataDir, composerIds, includeUiState));

        return new
        {
            message = CursorConversationSync.FormatSummary(res),
            conversations = res.Conversations,
            subagents = res.Subagents,
            kvRows = res.KvRows,
            blobs = res.Blobs,
            uiKeysUpdated = res.UiKeysUpdated,
        };
    }

    /// <summary>
    /// Antigravity 点击同步：
    /// - 省略 sourceId：立即对账共享项目清单，并补并历史 *.bak-* 备份会话；
    /// - 指定 sourceId：把来源账号中目标没有的 UUID 会话增量复制过来并同步项目清单。
    /// </summary>
    private async Task<object?> SyncAntigravitySessionsAsync(JsonElement arg)
    {
        var sourceId = ArgString(arg, "sourceId");
        var targetId = ArgString(arg, "targetId");
        var target = FindProfile(targetId);

        if (target.App != AppKind.Antigravity)
        {
            throw new InvalidOperationException("只有 Antigravity 账号支持这个操作。");
        }

        AntigravitySessionSync.SyncResult res;
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            var snapshotProfiles = _store.Profiles.ToList();
            res = await Task.Run(() => AntigravitySessionSync.SyncSharedNow(target, snapshotProfiles));
        }
        else
        {
            var source = FindProfile(sourceId);
            res = await Task.Run(() => AntigravitySessionSync.SyncBetween(source, target));
        }

        _projectWatcher.Refresh();

        return new
        {
            message = AntigravitySessionSync.FormatSummary(res),
            changed = res.Changed,
            conversations = res.Conversations,
            projectsAdded = res.ProjectsAdded,
            projectsUploaded = res.ProjectsUploaded,
            projectsRemoved = res.ProjectsRemoved,
        };
    }

    /// <summary>Codex 点击同步：把来源账号的新会话增量并入目标账号，并补充工作区信任。</summary>
    private async Task<object?> SyncCodexSessionsAsync(JsonElement arg)
    {
        var source = FindProfile(ArgString(arg, "sourceId"));
        var target = FindProfile(ArgString(arg, "targetId"));

        if (source.App != AppKind.Codex || target.App != AppKind.Codex)
        {
            throw new InvalidOperationException("只能在 Codex 账号之间同步。");
        }

        if (string.Equals(source.Id, target.Id, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("来源账号和目标账号不能是同一个。");
        }

        if (await Task.Run(() => new RuntimeSnapshot().IsRunning(target)))
        {
            throw new InvalidOperationException($"「{target.Name}」正在运行，请先关闭它再同步会话。");
        }

        var res = await Task.Run(() => CodexShare.SyncBetween(source, target));
        return new
        {
            message = CodexShare.FormatSyncSummary(res),
            threads = res.Threads,
            files = res.Files,
            trusted = res.Trusted,
            alreadyShared = res.AlreadyShared,
        };
    }

    // ---------------------------------------------------------------- 纯离线用量与本地额度

    /// <summary>
    /// 后台异步触发离线采样（不阻塞账号列表渲染，首次冷扫几秒也能秒开界面），扫完后自动推送卡片更新。
    /// </summary>
    private void ScheduleLocalUsageSample(IReadOnlyList<AccountProfile> profiles, RuntimeSnapshot snapshot, bool force)
    {
        var nowTicks = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastUsageSampleTicks);
        if (!force && nowTicks - last < TimeSpan.FromSeconds(25).Ticks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _usageSampling, 1, 0) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _lastUsageSampleTicks, nowTicks);
        var runningIds = CollectRunningUsageIds(profiles, snapshot);

        _ = Task.Run(() =>
        {
            try
            {
                _usageLedger.SampleAll(profiles, runningIds);
            }
            finally
            {
                Interlocked.Exchange(ref _usageSampling, 0);
            }
        }).ContinueWith(t =>
        {
            _ = t;
            try
            {
                _window.Dispatcher.BeginInvoke(() => { _ = PushAsync(); });
            }
            catch
            {
            }
        }, TaskScheduler.Default);
    }

    private void MaybeSampleLocalUsage(IReadOnlyList<AccountProfile> profiles, RuntimeSnapshot snapshot, bool force)
    {
        var nowTicks = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastUsageSampleTicks);
        if (!force && nowTicks - last < TimeSpan.FromSeconds(25).Ticks)
        {
            return;
        }

        Interlocked.Exchange(ref _lastUsageSampleTicks, nowTicks);
        _usageLedger.SampleAll(profiles, CollectRunningUsageIds(profiles, snapshot));
    }

    private static HashSet<string> CollectRunningUsageIds(IReadOnlyList<AccountProfile> profiles, RuntimeSnapshot snapshot)
    {
        var runningIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in profiles)
        {
            if (p.App is AppKind.Codex or AppKind.Antigravity && snapshot.PidsOf(p).Count > 0)
            {
                runningIds.Add(p.Id);
            }
        }

        return runningIds;
    }

    private object? BuildUsageCardDto(AccountProfile profile)
    {
        var summary = _usageLedger.GetSummary(profile);
        if (summary is null)
        {
            return null;
        }

        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var hasQuota = summary.Quota is { Windows.Count: > 0 };
        var hasTokens = summary.TodayTokens > 0 || summary.WeekTokens > 0 || summary.AllTimeTokens > 0;

        return new
        {
            hasData = hasQuota || hasTokens,
            todayTokens = summary.TodayTokens,
            weekTokens = summary.WeekTokens,
            allTimeTokens = summary.AllTimeTokens,
            isShared = summary.IsShared,
            quota = summary.Quota is null ? null : FormatQuotaDto(summary.Quota, nowUnix),
        };
    }

    private static object FormatQuotaDto(LocalQuotaSnapshot q, long nowUnix) => new
    {
        observedAtUnix = q.ObservedAtUnix,
        planType = q.PlanType,
        creditsBalance = q.CreditsBalance,
        unlimited = q.Unlimited,
        windows = q.Windows.Select(w => new
        {
            label = w.Label,
            windowMinutes = w.WindowMinutes,
            remainingPercent = w.RemainingPercent,
            usedPercent = w.UsedPercent,
            resetsAtUnix = w.ResetsAtUnix,
            expired = w.ResetsAtUnix > 0 && nowUnix >= w.ResetsAtUnix,
        }).ToList(),
    };

    private async Task<object?> GetUsageDetailAsync(JsonElement arg)
    {
        var profile = FindProfile(ArgString(arg, "id"));
        if (profile.App == AppKind.Cursor)
        {
            throw new InvalidOperationException("Cursor 未启用离线用量统计。");
        }

        var profiles = _store.Profiles.ToList();
        var summary = await Task.Run(() =>
        {
            MaybeSampleLocalUsage(profiles, new RuntimeSnapshot(), force: true);
            return _usageLedger.GetSummary(profile);
        });

        if (summary is null)
        {
            throw new InvalidOperationException("读取离线用量数据失败。");
        }

        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return new
        {
            id = profile.Id,
            name = profile.Name,
            app = AppCatalog.ToKey(profile.App),
            appLabel = AppCatalog.Label(profile.App),
            isShared = summary.IsShared,
            quotaNote = summary.QuotaNote,
            sourceNote = summary.SourceNote,
            todayTokens = summary.TodayTokens,
            weekTokens = summary.WeekTokens,
            allTimeTokens = summary.AllTimeTokens,
            todayBreakdown = new
            {
                total = summary.TodayBreakdown.Total,
                input = summary.TodayBreakdown.Input,
                cachedInput = summary.TodayBreakdown.CachedInput,
                output = summary.TodayBreakdown.Output,
                reasoning = summary.TodayBreakdown.Reasoning,
            },
            allTimeBreakdown = new
            {
                total = summary.AllTimeBreakdown.Total,
                input = summary.AllTimeBreakdown.Input,
                cachedInput = summary.AllTimeBreakdown.CachedInput,
                output = summary.AllTimeBreakdown.Output,
                reasoning = summary.AllTimeBreakdown.Reasoning,
            },
            quota = summary.Quota is null ? null : FormatQuotaDto(summary.Quota, nowUnix),
            dailyHistory = summary.DailyHistory.Select(d => new
            {
                date = d.Date,
                total = d.Total,
                input = d.Input,
                cachedInput = d.CachedInput,
                output = d.Output,
                reasoning = d.Reasoning,
            }).ToList(),
        };
    }

    // ---------------------------------------------------------------- 登录信息导出 / 还原

    /// <summary>
    /// 导出某个账号的登录信息。只读，运行中也能导（Antigravity 的运行实例可能正在续期 token，
    /// 导出的是当前磁盘上的那一份，必要时重导一次即可）。
    /// </summary>
    private async Task<object?> ExportLoginAsync(JsonElement arg)
    {
        var profile = FindProfile(ArgString(arg, "id"));
        var password = ArgString(arg, "password");

        // 先把登录信息读出来再弹保存框：没登录时不该让用户白选一次路径。
        LoginTransfer.Preview preview;
        try
        {
            preview = await Task.Run(() => LoginTransfer.Capture(profile));
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(ex.Message);
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = $"导出「{profile.Name}」的登录信息",
            FileName = LoginTransfer.SuggestedFileName(profile, preview.Email),
            DefaultExt = ".json",
            Filter = "登录信息 (*.json)|*.json|所有文件 (*.*)|*.*",
            AddExtension = true,
            OverwritePrompt = true,
        };

        if (dialog.ShowDialog(_window) != true)
        {
            return new { message = "" };
        }

        return await Task.Run(() =>
        {
            var header = LoginTransfer.Write(preview, dialog.FileName, password);
            var how = header.Encrypted ? "已加密" : "未加密（注意保管）";
            return (object)new
            {
                message = $"已导出 {header.Email ?? profile.Name} 到 {System.IO.Path.GetFileName(header.Path)}（{how}）",
                path = header.Path,
                encrypted = header.Encrypted,
            };
        });
    }

    /// <summary>选一个导出文件，只读表头用来在界面上确认「这是哪个应用、哪个邮箱」。</summary>
    private object PickLoginFile()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择登录信息文件",
            Filter = "登录信息 (*.json)|*.json|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };

        if (dialog.ShowDialog(_window) != true)
        {
            return new { message = "" };
        }

        var header = LoginTransfer.Inspect(dialog.FileName);
        return new
        {
            path = header.Path,
            fileName = System.IO.Path.GetFileName(header.Path),
            app = header.App,
            appLabel = header.AppLabel,
            name = header.Name,
            email = header.Email,
            plan = header.Plan,
            exportedAt = header.ExportedAt,
            encrypted = header.Encrypted,
        };
    }

    /// <summary>
    /// 还原登录信息。必须先关掉这个账号的实例：Cursor 的 state.vscdb 和 Antigravity 的
    /// token 文件都会被运行中的进程改写，边跑边写等于白写。
    /// </summary>
    private async Task<object?> ImportLoginAsync(JsonElement arg)
    {
        var profile = FindProfile(ArgString(arg, "id"));
        var path = ArgString(arg, "path");
        var password = ArgString(arg, "password");

        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("没有选择文件。");
        }

        if (await Task.Run(() => new RuntimeSnapshot().IsRunning(profile)))
        {
            throw new InvalidOperationException($"「{profile.Name}」正在运行，请先关闭它再还原登录信息。");
        }

        var message = await Task.Run(() => LoginTransfer.Import(profile, path, password));
        _store.Save();
        return new { message };
    }

    /// <summary>
    /// 把这个账号的 token 复制到剪贴板，换机器时直接粘贴即可。
    /// Codex 给 auth.json 原文；Cursor / Antigravity 给导出文件同格式的明文 JSON。
    /// </summary>
    private async Task<object?> CopyLoginAsync(JsonElement arg)
    {
        var profile = FindProfile(ArgString(arg, "id"));

        var (text, email, plan) = await Task.Run(() => LoginTransfer.ClipboardText(profile));

        var who = email ?? profile.Name;
        await _window.Dispatcher.InvokeAsync(() => Clipboard.SetText(text));

        var kind = profile.App == AppKind.Codex ? "auth.json" : "登录信息";
        var planText = string.IsNullOrWhiteSpace(plan) ? "" : $"（{plan!.ToUpperInvariant()}）";
        return new
        {
            message = $"已复制 {who}{planText} 的{kind}，{text.Length} 字符",
            email,
            plan,
            length = text.Length,
            isRawAuthJson = profile.App == AppKind.Codex,
        };
    }

    /// <summary>
    /// 从剪贴板还原登录信息。text 省略时直接读系统剪贴板，
    /// 这样换机器后复制一段 auth.json 就能粘进来，不用先存成文件。
    /// </summary>
    private async Task<object?> ImportLoginTextAsync(JsonElement arg)
    {
        var profile = FindProfile(ArgString(arg, "id"));
        var password = ArgString(arg, "password");
        var text = ArgString(arg, "text");

        if (string.IsNullOrWhiteSpace(text))
        {
            text = await _window.Dispatcher.InvokeAsync(() =>
            {
                try { return Clipboard.ContainsText() ? Clipboard.GetText() : ""; }
                catch { return ""; }
            });
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException("剪贴板里没有文本。");
        }

        if (await Task.Run(() => new RuntimeSnapshot().IsRunning(profile)))
        {
            throw new InvalidOperationException($"「{profile.Name}」正在运行，请先关闭它再还原登录信息。");
        }

        var message = await Task.Run(() => LoginTransfer.ImportText(profile, text, password));
        _store.Save();
        return new { message };
    }

    private static void OpenPath(string path)
    {
        try
        {
            if (!Directory.Exists(path)) Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("打开失败：" + ex.Message);
        }
    }

    // ------------------------------------------------------------------ 安装定位

    private static string DefaultDir(AccountProfile profile) => AppCatalog.DefaultDataDir(profile.App);

    private string RequireExe(AppKind app)
    {
        var install = FindInstall(app);
        if (install is null)
        {
            throw new InvalidOperationException($"没找到 {AppCatalog.Label(app)} 的安装位置。");
        }

        return install.Value.Path;
    }

    private readonly record struct LocatedInstall(string Path, string Version);

    // 安装位置在一台机器上几乎不变，扫注册表和开始菜单要几百毫秒，缓存一会儿。
    private static readonly TimeSpan InstallCacheTtl = TimeSpan.FromMinutes(10);
    private static readonly Dictionary<AppKind, (LocatedInstall? Install, DateTime Expires)> InstallCache = new();
    private static readonly object InstallCacheGate = new();

    private static LocatedInstall? FindInstall(AppKind app)
    {
        lock (InstallCacheGate)
        {
            if (InstallCache.TryGetValue(app, out var cached) && cached.Expires > DateTime.UtcNow)
            {
                return cached.Install;
            }
        }

        var found = LocateInstall(app);

        lock (InstallCacheGate)
        {
            InstallCache[app] = (found, DateTime.UtcNow + InstallCacheTtl);
        }

        return found;
    }

    private static LocatedInstall? LocateInstall(AppKind app)
    {
        switch (app)
        {
            case AppKind.Antigravity:
            {
                var found = AntigravityLocator.FindInstall();
                return found is null ? null : new LocatedInstall(found.ExePath, found.Version);
            }
            case AppKind.Codex:
            {
                var found = CodexLocator.FindInstall();
                return found is null ? null : new LocatedInstall(found.ExePath, found.Version);
            }
            default:
            {
                var cursor = CursorLocator.FindInstall();
                return cursor is null ? null : new LocatedInstall(cursor.ExePath, cursor.Version);
            }
        }
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
}
