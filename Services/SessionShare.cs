using System.IO;
using CursorAccountSwitcher.Models;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// Antigravity 会话共享：副账号的会话目录挂到主账号的同一份目录上。
///
/// 依据（来自 app.asar 的路径函数）：
///   getAppDataDir()      = os.homedir()/.gemini/antigravity          ← 会话数据
///   getAppStoragePath()  = app.getPath('userData')/app_storage.json  ← 窗口状态
/// 两者取路径的来源不同，所以可以只共享会话、不共享身份（token 在 .gemini 根下）。
///
/// 共享之后不用管会话索引：language_server.exe 里有
///   summaries_store: failed to watch conversations dir %s
///   summary store: reconciliation complete, synced %d records
/// 说明 conversation_summaries.db 是盯着 conversations 目录做增量对账的，
/// 各自索引、天然一致。所以这里只搬数据库文件，绝不合并摘要库。
/// </summary>
public static class SessionShare
{
    /// <summary>
    /// 白名单。**不要往这里加 daemon**：
    /// hub_*.json 里带 pid 和 csrfToken，而 --app_data_dir 对所有账号都叫 "antigravity"，
    /// 校验能通过 —— 共享后 B 实例可能连上 A 的语言服务，静默扣错账号的额度。
    /// presence（会话占用锁）、config（权限授予）同理，一律隔离。
    ///
    /// annotations 是会话标题 + 最后查看时间的 pbtxt，跟着共享才能让已读状态跨账号一致。
    /// 它是整文件覆写、没有 journal，两个实例同时写会丢一次更新——代价只是「再点开一次」，
    /// 比已读状态各存各的（共享会话却显示一堆假未读）好得多。
    /// </summary>
    private static readonly string[] SharedNames = { "conversations", "brain", "annotations" };

    private const string BackupPrefix = ".bak-";

    /// <summary>状态：unsupported / off / on / partial / error。</summary>
    public sealed record ShareState(
        string Status,
        string Detail,
        string TargetPath,
        IReadOnlyList<string> Linked,
        string ProjectsStatus = "none",
        int ProjectsMirrored = 0);

    public sealed record ShareResult(bool Ok, string Message, ShareState State);

    public static IReadOnlyList<string> Names => SharedNames;

    /// <summary>
    /// 真正的用户主目录，不读环境变量。
    ///
    /// 为什么不能用 Environment.SpecialFolder.UserProfile：它取的是当前进程的 USERPROFILE，
    /// 而副账号是靠改 USERPROFILE 隔离的。切换器自己虽然不隔离，但只要它的父进程带着
    /// 沙箱环境（比如从隔离实例里拉起的终端），算出来就会是沙箱路径，
    /// 主账号的「事实源」目录直接指错 —— 那是最坏的情况：链接指到一个临时目录。
    ///
    /// 用注册表里的 ProfileList 反查当前用户的真实 profile 路径。
    /// </summary>
    private static string RealUserProfile()
    {
        // 当前用户 SID 对应的 ProfileImagePath 是权威值，不受本进程环境变量影响。
        try
        {
            var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
            if (!string.IsNullOrEmpty(sid))
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid);
                if (key?.GetValue("ProfileImagePath") is string fromRegistry
                    && !string.IsNullOrWhiteSpace(fromRegistry)
                    && Directory.Exists(fromRegistry))
                {
                    return fromRegistry;
                }
            }
        }
        catch
        {
            // 掉到下面的兜底。
        }

        var profile = Environment.GetEnvironmentVariable("USERPROFILE");
        if (!string.IsNullOrWhiteSpace(profile))
        {
            return profile!;
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private static string? _realUserProfile;

    /// <summary>真实用户主目录（缓存一次，路径在一台机器上不会变）。</summary>
    public static string UserProfile => _realUserProfile ??= RealUserProfile();

    /// <summary>主账号（真实用户目录）的 .gemini\antigravity，唯一事实源。</summary>
    public static string StoreRoot => Path.Combine(UserProfile, ".gemini", "antigravity");

    /// <summary>某个档案自己的 .gemini\antigravity。主账号和副账号都适用。</summary>
    public static string? StoreRootFor(AccountProfile profile)
    {
        if (profile.App != AppKind.Antigravity)
        {
            return null;
        }

        var home = profile.IsMain ? UserProfile : profile.HomeDir;

        return string.IsNullOrWhiteSpace(home)
            ? null
            : Path.Combine(Path.GetFullPath(home), ".gemini", "antigravity");
    }

    /// <summary>
    /// 这个账号能不能共享。主账号是事实源，永远不挂；沙箱以外的路径一律不认。
    /// </summary>
    public static bool CanShare(AccountProfile profile, out string reason)
    {
        reason = "";
        if (profile.App != AppKind.Antigravity)
        {
            reason = "只有 Antigravity 账号支持会话共享。";
            return false;
        }

        if (profile.IsMain)
        {
            reason = "主账号是会话的事实源，不需要共享。";
            return false;
        }

        if (AppCatalog.SandboxRoot(profile) is null)
        {
            reason = "这个账号没有配置独立的用户目录，无法共享。";
            return false;
        }

        return true;
    }

    // ------------------------------------------------------------------ 查询

    public static ShareState Inspect(AccountProfile profile)
    {
        if (!CanShare(profile, out var reason))
        {
            return new ShareState("unsupported", reason, StoreRoot, Array.Empty<string>());
        }

        var root = StoreRootFor(profile);
        if (root is null)
        {
            return new ShareState("unsupported", "读不到这个账号的用户目录。", StoreRoot, Array.Empty<string>());
        }

        var linked = new List<string>();
        var problems = new List<string>();

        foreach (var name in SharedNames)
        {
            var link = Path.Combine(root, name);
            if (!ReparsePoint.Exists(link))
            {
                continue;
            }

            if (!ReparsePoint.IsLink(link))
            {
                continue;
            }

            var target = ReparsePoint.GetTarget(link);
            if (target is not null && PathsEqual(target, Path.Combine(StoreRoot, name)))
            {
                linked.Add(name);
            }
            else
            {
                problems.Add($"{name} 指向 {target ?? "未知位置"}");
            }
        }

        var status = problems.Count > 0
            ? "error"
            : linked.Count == 0
                ? "off"
                : linked.Count == SharedNames.Length ? "on" : "partial";

        var detail = status switch
        {
            "on" => "已在用主账号的会话目录。",
            "off" => "使用自己的会话目录。",
            "partial" => "只共享了一部分：" + string.Join("、", linked) + "。",
            _ => "链接指向了别的位置：" + string.Join("；", problems) + "。先撤销共享再重试。",
        };

        // 项目清单是另一棵树：会话共享只挂 conversations / brain / annotations，
        // project_id 跟着会话过来了，项目定义还在主账号自己的 config\projects 下。
        // 不镜像的话副账号就是「侧边栏有分组、项目选择器是空的」。
        var projects = ProjectMirror.Inspect(profile);
        detail += projects.Status switch
        {
            "on" => " 已镜像 " + projects.Mirrored + " 个项目。",
            "partial" => " 项目清单只镜像了 " + projects.Mirrored + "/" + projects.Available + " 个。",
            "off" when projects.Available > 0 => " 项目清单还没镜像（下拉里选不到项目）。",
            _ => "",
        };

        return new ShareState(status, detail, StoreRoot, linked, projects.Status, projects.Mirrored);
    }

    // ------------------------------------------------------------------ 打开 / 撤销

    /// <summary>
    /// 建立共享。幂等：已经挂好的跳过；已有真实目录的改名成 *.bak-时间戳（不删、不合并）。
    /// 调用方负责确认实例没在运行。
    /// </summary>
    public static ShareResult Enable(AccountProfile profile)
    {
        if (!CanShare(profile, out var reason))
        {
            return new ShareResult(false, reason, Inspect(profile));
        }

        var root = StoreRootFor(profile);
        if (root is null)
        {
            return new ShareResult(false, "读不到这个账号的用户目录。", Inspect(profile));
        }

        var changed = 0;
        var notes = new List<string>();

        foreach (var name in SharedNames)
        {
            var target = Path.Combine(StoreRoot, name);
            var link = Path.Combine(root, name);

            try
            {
                Directory.CreateDirectory(target);
                Directory.CreateDirectory(root);

                if (ReparsePoint.Exists(link))
                {
                    if (ReparsePoint.IsLink(link))
                    {
                        var current = ReparsePoint.GetTarget(link);
                        if (current is not null && PathsEqual(current, target))
                        {
                            continue; // 已经挂好
                        }

                        notes.Add($"{name} 已经是指向 {current ?? "未知位置"} 的链接，未覆盖");
                        continue;
                    }

                    // 真实目录：空的直接删掉（非递归，安全）；有内容的改名留档。
                    if (!Directory.EnumerateFileSystemEntries(link).Any())
                    {
                        Directory.Delete(link, recursive: false);
                    }
                    else
                    {
                        // annotations 在留档前先把「主账号还没有的已读记录」补进共享目录，
                        // 否则这些会话（大多在各自 .bak 里，主账号本来就没见过）会重新变成未读。
                        if (name == "annotations")
                        {
                            var merged = MergeAnnotations(link, target);
                            if (merged > 0)
                            {
                                notes.Add($"补进 {merged} 条已读记录");
                            }
                        }

                        var backup = UniqueBackupPath(link);
                        Directory.Move(link, backup);
                        notes.Add($"{name} 原有内容保留在 {Path.GetFileName(backup)}");
                    }
                }

                ReparsePoint.CreateJunction(link, target);
                changed++;
            }
            catch (Exception ex)
            {
                notes.Add($"{name} 共享失败：{ex.Message}");
            }
        }

        var state = Inspect(profile);
        var ok = state.Status == "on";

        // 会话链接建好之后再镜像项目清单：链接失败时不该留下半套项目。
        // 顺序有意为之——项目清单只影响下拉框能不能选，会话才是主体。
        try
        {
            var mirror = ProjectMirror.Enable(profile, notes);
            if (mirror.Added > 0)
            {
                notes.Add($"镜像了 {mirror.Added} 个项目");
            }
        }
        catch (Exception ex)
        {
            notes.Add("项目清单镜像失败：" + ex.Message);
        }

        state = Inspect(profile);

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
    /// 撤销共享：只摘链接（目标目录的内容不动），并把 *.bak 目录还原回原名。
    /// </summary>
    public static ShareResult Disable(AccountProfile profile)
    {
        if (profile.App != AppKind.Antigravity || profile.IsMain)
        {
            return new ShareResult(false, "这个账号不需要撤销共享。", Inspect(profile));
        }

        var root = StoreRootFor(profile);
        if (root is null)
        {
            return new ShareResult(false, "读不到这个账号的用户目录。", Inspect(profile));
        }

        var changed = 0;
        var notes = new List<string>();

        foreach (var name in SharedNames)
        {
            var link = Path.Combine(root, name);

            try
            {
                if (ReparsePoint.IsLink(link) && ReparsePoint.RemoveJunction(link))
                {
                    changed++;
                }

                // 还原最近一次的备份。链接刚摘掉，原名应该不存在。
                var backups = SafeBackups(link);
                if (backups.Count > 0 && !ReparsePoint.Exists(link))
                {
                    Directory.Move(backups[0], link);
                    notes.Add($"{name} 已还原原目录");
                    changed++;
                }
            }
            catch (Exception ex)
            {
                notes.Add($"{name} 撤销失败：{ex.Message}");
            }
        }

        // 项目清单一起收掉：会话已经指回自己的目录，留着主账号的项目只会指向
        // 这个账号看不见的会话。被本账号改过的文件 Disable 会保留。
        try
        {
            var mirror = ProjectMirror.Disable(profile, notes);
            if (mirror.Removed > 0)
            {
                notes.Add($"撤销了 {mirror.Removed} 个项目镜像");
            }
        }
        catch (Exception ex)
        {
            notes.Add("项目清单撤销失败：" + ex.Message);
        }

        var message = changed > 0
            ? "已撤销会话共享，这个账号恢复使用自己的会话目录。"
            : "这个账号本来就没有共享会话。";

        if (notes.Count > 0)
        {
            message += " " + string.Join("；", notes);
        }

        return new ShareResult(true, message, Inspect(profile));
    }

    /// <summary>给界面用的简短标签。</summary>
    public static string BadgeText(ShareState state) => state.Status switch
    {
        "on" => "共享会话",
        "partial" => "共享中（部分）",
        "error" => "共享异常",
        _ => "",
    };

    /// <summary>
    /// 会话已经共享、但项目清单还没镜像时补一次。
    ///
    /// 为什么单独一个入口：<see cref="Enable"/> 只在链接不完整时被调用，
    /// 老账号的链接早就建好了，不会再走一遍 Enable —— 而项目清单是后来才加的功能。
    /// 返回是否真的写了文件。
    /// </summary>
    public static bool EnsureProjects(AccountProfile profile, out string note)
    {
        note = "";
        if (!CanShare(profile, out _))
        {
            return false;
        }

        if (ProjectMirror.Inspect(profile).Status == "on")
        {
            return false;
        }

        var notes = new List<string>();
        try
        {
            var result = ProjectMirror.Enable(profile, notes);
            if (result.Added > 0)
            {
                note = $"镜像了 {result.Added} 个项目";
            }

            return result.Changed;
        }
        catch (Exception ex)
        {
            note = "项目清单镜像失败：" + ex.Message;
            return false;
        }
    }

    // ------------------------------------------------------------------ 内部

    /// <summary>
    /// 把这个账号已有的 annotations 补进共享目录，只补目标里没有的。
    ///
    /// 为什么需要：会话共享之后，副账号原来那些会话（现在躺在 .bak 里）大多不是主账号产生的，
    /// 主账号的 annotations 里根本没有它们。直接挂链接等于把这些「已读」事实丢掉，
    /// 界面上会重新变回未读点——正是用户抱怨的那个现象。
    ///
    /// 只写不覆盖：目标已存在同名文件时一律跳过，主账号自己的已读状态永不被副账号篡改。
    /// </summary>
    private static int MergeAnnotations(string sourceDir, string targetDir)
    {
        var merged = 0;

        if (!Directory.Exists(sourceDir))
        {
            return 0;
        }

        Directory.CreateDirectory(targetDir);

        foreach (var source in Directory.GetFiles(sourceDir, "*.pbtxt"))
        {
            var name = Path.GetFileName(source);
            var dest = Path.Combine(targetDir, name);

            try
            {
                if (File.Exists(dest))
                {
                    continue; // 主账号已有这条记录，保留它的
                }

                // 只认能读出来、且带 last_user_view_time 的：没有这个字段的 pbtxt
                // 等于「从没看过」，搬过去也没有已读语义，反而会覆盖时间。
                var text = File.ReadAllText(source);
                if (!text.Contains("last_user_view_time", StringComparison.Ordinal))
                {
                    continue;
                }

                File.Copy(source, dest, overwrite: false);
                merged++;
            }
            catch
            {
                // 单条失败不影响整体，下次开共享还会再试。
            }
        }

        return merged;
    }

    private static List<string> SafeBackups(string linkPath)
    {
        var parent = Path.GetDirectoryName(linkPath);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
        {
            return new List<string>();
        }

        var name = Path.GetFileName(linkPath);
        try
        {
            return Directory.GetDirectories(parent, name + BackupPrefix + "*")
                .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static string UniqueBackupPath(string linkPath)
    {
        var parent = Path.GetDirectoryName(linkPath) ?? ".";
        var name = Path.GetFileName(linkPath);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");

        var candidate = Path.Combine(parent, name + BackupPrefix + stamp);
        var index = 1;
        while (ReparsePoint.Exists(candidate))
        {
            candidate = Path.Combine(parent, name + BackupPrefix + stamp + "-" + index++);
        }

        return candidate;
    }

    private static bool PathsEqual(string a, string b)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd('\\', '/'),
                Path.GetFullPath(b).TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
