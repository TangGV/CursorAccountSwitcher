using System.IO;
using CursorAccountSwitcher.Models;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// Antigravity 项目清单实时监听同步器。
///
/// 会话目录（conversations / brain / annotations）通过 junction 已经实时共用，
/// 但项目清单（config\projects\*.json）为了剥离 permissionGrants 不能直接建 junction。
/// 这个监听器盯着主账号和所有已共享副账号的 projects 目录，有新增/改动/删除时
/// 防抖触发一次 ProjectMirror.Sync（原子替换写入），做到两边同时在线时项目列表也近实时一致。
/// </summary>
public sealed class ProjectMirrorWatcher : IDisposable
{
    private const int DebounceMs = 800;
    private const int SelfWriteSuppressMs = 1400;

    private readonly Func<IReadOnlyList<AccountProfile>> _getProfiles;
    private readonly Action<int>? _onSynced;
    private readonly object _gate = new();
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly Timer _debounce;

    private DateTime _suppressUntilUtc = DateTime.MinValue;
    private bool _disposed;

    public ProjectMirrorWatcher(
        Func<IReadOnlyList<AccountProfile>> getProfiles,
        Action<int>? onSynced = null)
    {
        _getProfiles = getProfiles;
        _onSynced = onSynced;
        _debounce = new Timer(OnDebounceTick, null, Timeout.Infinite, Timeout.Infinite);
        Refresh();
    }

    /// <summary>按当前已开启会话共享的 Antigravity 账号重建目录监听。</summary>
    public void Refresh()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            ClearWatchersLocked();

            var sharedSubs = SharedAntigravityProfiles();
            if (sharedSubs.Count == 0)
            {
                return;
            }

            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(ProjectMirror.SourceRoot))
            {
                dirs.Add(Path.GetFullPath(ProjectMirror.SourceRoot));
            }

            foreach (var sub in sharedSubs)
            {
                var target = ProjectMirror.TargetRootFor(sub);
                if (target is not null && Directory.Exists(target))
                {
                    dirs.Add(Path.GetFullPath(target));
                }
            }

            foreach (var dir in dirs)
            {
                try
                {
                    var watcher = new FileSystemWatcher(dir, "*.json")
                    {
                        IncludeSubdirectories = false,
                        NotifyFilter = NotifyFilters.FileName
                                       | NotifyFilters.LastWrite
                                       | NotifyFilters.CreationTime
                                       | NotifyFilters.Size,
                    };

                    watcher.Created += OnFileChanged;
                    watcher.Changed += OnFileChanged;
                    watcher.Deleted += OnFileChanged;
                    watcher.Renamed += OnFileRenamed;
                    watcher.EnableRaisingEvents = true;
                    _watchers.Add(watcher);
                }
                catch
                {
                    // 单个目录监听失败不影响其它目录与主功能。
                }
            }
        }
    }

    /// <summary>立即对所有已共享的 Antigravity 副账号跑一轮项目清单双向同步。</summary>
    public int SyncAllNow()
    {
        var sharedSubs = SharedAntigravityProfiles();
        if (sharedSubs.Count == 0)
        {
            return 0;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return 0;
            }

            _suppressUntilUtc = DateTime.UtcNow.AddMilliseconds(SelfWriteSuppressMs);
        }

        var totalChanged = 0;
        try
        {
            // 先跑一轮把所有副账号新建的项目上传到主账号，再分发给所有副账号。
            var notes = new List<string>();
            var anyUploaded = false;

            foreach (var sub in sharedSubs)
            {
                var res = ProjectMirror.Sync(sub, notes);
                totalChanged += res.Added + res.Removed + res.Uploaded;
                if (res.Uploaded > 0)
                {
                    anyUploaded = true;
                }
            }

            // 如果有副账号上传了新项目，再补一轮让排在前面的其他副账号也立刻拿到它。
            if (anyUploaded && sharedSubs.Count > 1)
            {
                foreach (var sub in sharedSubs)
                {
                    var res = ProjectMirror.Sync(sub, notes);
                    totalChanged += res.Added + res.Removed;
                }
            }
        }
        catch
        {
            // 后台监听同步失败静默忽略，下次事件或启动前会重试。
        }
        finally
        {
            lock (_gate)
            {
                if (!_disposed)
                {
                    _suppressUntilUtc = DateTime.UtcNow.AddMilliseconds(SelfWriteSuppressMs);
                }
            }
        }

        if (totalChanged > 0)
        {
            try { _onSynced?.Invoke(totalChanged); } catch { }
        }

        return totalChanged;
    }

    public int WatchedDirectoryCount
    {
        get
        {
            lock (_gate)
            {
                return _watchers.Count;
            }
        }
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        if (ShouldIgnore(e.Name))
        {
            return;
        }

        ScheduleDebounce();
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        if (ShouldIgnore(e.Name) && ShouldIgnore(e.OldName))
        {
            return;
        }

        ScheduleDebounce();
    }

    private static bool ShouldIgnore(string? name) =>
        string.IsNullOrWhiteSpace(name)
        || !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);

    private void ScheduleDebounce()
    {
        lock (_gate)
        {
            if (_disposed || DateTime.UtcNow < _suppressUntilUtc)
            {
                return;
            }

            _debounce.Change(DebounceMs, Timeout.Infinite);
        }
    }

    private void OnDebounceTick(object? state)
    {
        SyncAllNow();
    }

    private List<AccountProfile> SharedAntigravityProfiles()
    {
        try
        {
            return _getProfiles()
                .Where(p => p.App == AppKind.Antigravity && !p.IsMain && SessionShare.Inspect(p).Status == "on")
                .ToList();
        }
        catch
        {
            return new List<AccountProfile>();
        }
    }

    private void ClearWatchersLocked()
    {
        foreach (var watcher in _watchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch
            {
                // 忽略释放异常。
            }
        }

        _watchers.Clear();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ClearWatchersLocked();
            _debounce.Dispose();
        }
    }
}
