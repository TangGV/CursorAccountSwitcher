using System.IO;

namespace CursorAccountSwitcher.Services;

/// <summary>会话共享状态：unsupported / off / on / partial / error。</summary>
public sealed record ShareState(
    string Status,
    string Detail,
    string TargetPath,
    IReadOnlyList<string> Linked,
    string ProjectsStatus = "none",
    int ProjectsMirrored = 0);

public sealed record ShareResult(bool Ok, string Message, ShareState State);

/// <summary>
/// 把副账号的一组子目录挂成指向主账号同名目录的 junction。
/// Antigravity 和 Codex 的会话共享都走这一套，差别只在挂哪些目录、挂之前要不要先搬数据。
///
/// 已有内容的真实目录一律改名成 *.bak-时间戳 留档，不删、不合并；撤销时再改回来。
/// </summary>
public static class ShareLinks
{
    private const string BackupPrefix = ".bak-";

    public sealed record LinkState(string Status, IReadOnlyList<string> Linked, IReadOnlyList<string> Problems);

    public static LinkState Inspect(string root, string sourceRoot, IReadOnlyList<string> names)
    {
        var linked = new List<string>();
        var problems = new List<string>();

        foreach (var name in names)
        {
            var link = Path.Combine(root, name);
            if (!ReparsePoint.IsLink(link))
            {
                continue;
            }

            var target = ReparsePoint.GetTarget(link);
            if (target is not null && PathsEqual(target, Path.Combine(sourceRoot, name)))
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
                : linked.Count == names.Count ? "on" : "partial";

        return new LinkState(status, linked, problems);
    }

    public static string Describe(LinkState state, string onText, string offText) => state.Status switch
    {
        "on" => onText,
        "off" => offText,
        "partial" => "只共享了一部分：" + string.Join("、", state.Linked) + "。",
        _ => "链接指向了别的位置：" + string.Join("；", state.Problems) + "。先撤销共享再重试。",
    };

    /// <summary>
    /// 建立链接。幂等：已经挂好的跳过。返回新挂上的数量。
    /// <paramref name="beforeBackup"/> 在有内容的真实目录被改名留档之前调用（name, 原目录, 共享目录），
    /// 给调用方一个把「主账号还没有的数据」先补进共享目录的机会。
    /// </summary>
    public static int Link(
        string root,
        string sourceRoot,
        IReadOnlyList<string> names,
        ICollection<string> notes,
        Action<string, string, string>? beforeBackup = null)
    {
        var changed = 0;

        foreach (var name in names)
        {
            var target = Path.Combine(sourceRoot, name);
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
                            continue;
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
                        beforeBackup?.Invoke(name, link, target);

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

        return changed;
    }

    /// <summary>撤销：只摘链接（目标目录的内容不动），并把最近一次的 *.bak 目录还原回原名。</summary>
    public static int Unlink(string root, IReadOnlyList<string> names, ICollection<string> notes)
    {
        var changed = 0;

        foreach (var name in names)
        {
            var link = Path.Combine(root, name);

            try
            {
                if (ReparsePoint.IsLink(link) && ReparsePoint.RemoveJunction(link))
                {
                    changed++;
                }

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

        return changed;
    }

    /// <summary>
    /// 只摘链接、不还原备份。删除账号目录之前必须先调它：
    /// 递归删除一旦顺着 junction 走下去，删掉的就是主账号的会话。
    /// </summary>
    public static void RemoveLinks(string root, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            ReparsePoint.RemoveJunction(Path.Combine(root, name));
        }
    }

    /// <summary>给界面用的简短标签。</summary>
    public static string BadgeText(ShareState state) => state.Status switch
    {
        "on" => "共享会话",
        "partial" => "共享中（部分）",
        "error" => "共享异常",
        _ => "",
    };

    public static bool PathsEqual(string a, string b)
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
}
