using System.IO;
using CursorAccountSwitcher.Models;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// 多账号磁盘占用分析与安全缓存清理。
///
/// 安全约束：
///   - 遍历体积与清理目录一律跳过 NTFS junction / 符号链接（ReparsePoint.IsLink），
///     绝不跨链接统计或删除主账号的共享会话；
///   - 缓存清理严格白名单（仅 Chromium/Electron 可重建缓存与日志），绝不触碰登录态、state.vscdb、
///     auth.json、sessions、conversations 或 config；
///   - 调用方必须先确认目标账号实例已关闭。
/// </summary>
public static class StorageManager
{
    public sealed record StorageReport(
        string ProfileId,
        string Name,
        string App,
        bool IsMain,
        long TotalBytes,
        long CacheBytes,
        long BackupBytes,
        int BackupCount,
        string BrowsePath);

    public sealed record CleanResult(
        long FreedBytes,
        int DeletedDirs,
        int FailedDirs,
        string Message);

    /// <summary>可安全删除、下次启动会自动重建的缓存与日志子目录（相对 DataDir）。</summary>
    private static readonly string[] SafeCacheRelativePaths =
    {
        "Cache",
        "Code Cache",
        "GPUCache",
        "DawnGraphiteCache",
        "DawnWebGPUCache",
        "ShaderCache",
        "GrShaderCache",
        "CachedData",
        "CachedProfilesData",
        "VideoDecodeStats",
        "Crashpad",
        "logs",
        "cache",
        Path.Combine("Service Worker", "CacheStorage"),
        Path.Combine("Service Worker", "ScriptCache"),
    };

    public static StorageReport Analyze(AccountProfile profile)
    {
        var browsePath = AppCatalog.BrowseDir(profile);
        var totalBytes = ComputeProfileTotalBytes(profile);

        long cacheBytes = 0;
        foreach (var dir in GetCacheDirs(profile))
        {
            cacheBytes += SafeDirectorySize(dir);
        }

        long backupBytes = 0;
        var backups = GetBackupDirs(profile);
        foreach (var dir in backups)
        {
            backupBytes += SafeDirectorySize(dir);
        }

        return new StorageReport(
            profile.Id,
            profile.Name,
            AppCatalog.ToKey(profile.App),
            profile.IsMain,
            totalBytes,
            cacheBytes,
            backupBytes,
            backups.Count,
            browsePath);
    }

    /// <summary>
    /// 清理指定账号的可重建缓存；<paramref name="includeBackups"/> 为 true 时同时清理开启共享留下的 *.bak-* 备份目录。
    /// 调用方负责先确认该账号未在运行。
    /// </summary>
    public static CleanResult Clean(AccountProfile profile, bool includeBackups)
    {
        long freed = 0;
        var deleted = 0;
        var failed = 0;

        foreach (var dir in GetCacheDirs(profile))
        {
            TryDeleteRealDir(dir, ref freed, ref deleted, ref failed);
        }

        if (includeBackups && !profile.IsMain)
        {
            foreach (var dir in GetBackupDirs(profile))
            {
                TryDeleteRealDir(dir, ref freed, ref deleted, ref failed);
            }
        }

        var msg = freed > 0
            ? $"已释放 {FormatBytes(freed)}（清理 {deleted} 个目录）" + (failed > 0 ? $"，{failed} 个目录被占用已跳过" : "")
            : failed > 0
                ? $"有 {failed} 个目录被占用，未能释放空间"
                : "没有可清理的缓存。";

        return new CleanResult(freed, deleted, failed, msg);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        var idx = 0;
        while (v >= 1024 && idx < units.Length - 1)
        {
            v /= 1024;
            idx++;
        }

        return idx == 0 ? $"{bytes} B" : $"{v:0.##} {units[idx]}";
    }

    // ------------------------------------------------------------------ 内部

    private static long ComputeProfileTotalBytes(AccountProfile profile)
    {
        var sandbox = AppCatalog.SandboxRoot(profile);
        if (sandbox is not null)
        {
            return SafeDirectorySize(sandbox);
        }

        // 主账号：统计其 DataDir；Antigravity 主账号额外加上 .gemini\antigravity。
        var total = SafeDirectorySize(profile.DataDir);
        if (profile.App == AppKind.Antigravity && profile.IsMain)
        {
            total += SafeDirectorySize(SessionShare.StoreRoot);
        }

        return total;
    }

    private static List<string> GetCacheDirs(AccountProfile profile)
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(profile.DataDir) && Directory.Exists(profile.DataDir))
        {
            foreach (var rel in SafeCacheRelativePaths)
            {
                var full = Path.GetFullPath(Path.Combine(profile.DataDir, rel));
                if (ReparsePoint.IsRealDirectory(full) && seen.Add(full))
                {
                    dirs.Add(full);
                }
            }
        }

        return dirs;
    }

    private static List<string> GetBackupDirs(AccountProfile profile)
    {
        var dirs = new List<string>();
        if (profile.IsMain)
        {
            return dirs;
        }

        if (profile.App == AppKind.Antigravity && SessionShare.StoreRootFor(profile) is { } agRoot && Directory.Exists(agRoot))
        {
            foreach (var name in SessionShare.Names)
            {
                CollectBackups(agRoot, name, dirs);
            }
        }
        else if (profile.App == AppKind.Codex && Directory.Exists(profile.DataDir))
        {
            foreach (var name in CodexShare.Names)
            {
                CollectBackups(profile.DataDir, name, dirs);
            }
        }

        return dirs;
    }

    private static void CollectBackups(string parent, string baseName, List<string> target)
    {
        try
        {
            foreach (var dir in Directory.GetDirectories(parent, baseName + ".bak-*"))
            {
                if (ReparsePoint.IsRealDirectory(dir))
                {
                    target.Add(dir);
                }
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteRealDir(string dir, ref long freed, ref int deleted, ref int failed)
    {
        // 双重保险：再次确认不是 junction / 符号链接。
        if (!ReparsePoint.IsRealDirectory(dir))
        {
            return;
        }

        var size = SafeDirectorySize(dir);
        try
        {
            Directory.Delete(dir, recursive: true);
            freed += size;
            deleted++;
        }
        catch
        {
            // 部分文件被占用时尽力清理不占用的子文件。
            var after = SafeDirectorySize(dir);
            if (size > after)
            {
                freed += size - after;
            }

            failed++;
        }
    }

    /// <summary>非递归栈遍历统计真实目录字节数，严格跳过 junction / 符号链接。</summary>
    internal static long SafeDirectorySize(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !ReparsePoint.IsRealDirectory(rootPath))
        {
            return 0;
        }

        long total = 0;
        var stack = new Stack<string>();
        stack.Push(rootPath);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(current))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        if ((info.Attributes & FileAttributes.ReparsePoint) == 0)
                        {
                            total += info.Length;
                        }
                    }
                    catch
                    {
                    }
                }

                foreach (var sub in Directory.EnumerateDirectories(current))
                {
                    if (ReparsePoint.IsRealDirectory(sub))
                    {
                        stack.Push(sub);
                    }
                }
            }
            catch
            {
            }
        }

        return total;
    }
}
