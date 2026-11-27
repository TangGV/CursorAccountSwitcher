using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using CursorAccountSwitcher.Models;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// Antigravity 项目清单镜像：把主账号 .gemini\config\projects 下的项目定义单向复制给副账号。
///
/// 为什么需要：会话共享只挂 conversations / brain / annotations，
/// 而 project_id 是写在会话库里的（conversation_summaries.db、每个会话的 .db 都有），
/// 项目定义却只存在各自 home\.gemini\config\projects 下。于是副账号出现
/// 「侧边栏有分组（名字来自共享的会话索引）、项目选择器却是空的（读的是本账号的
/// config\projects 目录）」这种错位。
///
/// 为什么不能整目录 junction：config\projects\*.json 里带 permissionGrants，
/// 共享出去等于 B 账号继承 A 账号批准过的命令。所以只复制身份字段，剥掉授权。
///
/// 为什么不能双向同步同一个文件：这些文件是整文件覆写、没有 journal，两个实例同时改会丢一次更新。
/// 所以主账号已有的项目只做「主 → 副」复制；副账号自己新建的项目只「新增」到主账号、从不覆盖，
/// 再由主账号分发给别的副账号。副账号这边必须在实例没运行时执行。
/// </summary>
public static class ProjectMirror
{
    /// <summary>镜像账本。放在沙箱根（userdata / home 的父目录），跟着账号一起被删。</summary>
    private const string ManifestName = "projects-mirror.json";

    /// <summary>
    /// 永远不镜像的虚拟项目：没有 projectResources，
    /// 只是「未归属会话」和 CLI 的桶，复制过去不会出现在项目选择器里，只会脏化目录。
    /// </summary>
    private static readonly string[] ExcludedIds = { "outside-of-project", "default-cli-project" };

    private static readonly JsonSerializerOptions OutJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>
    /// 串行化 Sync / Disable：实时监听（ProjectMirrorWatcher）、手动点击同步与启动前同步
    /// 可能在不同线程触发，加锁避免同时读写同一份账本或 .tmp 临时文件。
    /// </summary>
    private static readonly object SyncGate = new();

    /// <summary>
    /// 主账号的项目定义目录，唯一事实源。
    ///
    /// 走 SessionShare.UserProfile 而不是 Environment.SpecialFolder.UserProfile：
    /// 后者取的是本进程的 USERPROFILE，从隔离实例里拉起的切换器会算成沙箱路径。
    /// </summary>
    public static string SourceRoot => Path.Combine(
        SessionShare.UserProfile, ".gemini", "config", "projects");

    /// <summary>某个账号自己的项目定义目录。主账号和 Cursor 账号返回 null。</summary>
    public static string? TargetRootFor(AccountProfile profile)
    {
        if (profile.App != AppKind.Antigravity || profile.IsMain)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(profile.HomeDir))
        {
            return null;
        }

        return Path.Combine(Path.GetFullPath(profile.HomeDir), ".gemini", "config", "projects");
    }

    private static string? ManifestPathFor(AccountProfile profile)
    {
        var root = AppCatalog.SandboxRoot(profile);
        return root is null ? null : Path.Combine(root, ManifestName);
    }

    /// <summary>状态：unsupported / none / off / on / partial。</summary>
    public sealed record MirrorState(string Status, int Mirrored, int Available);

    public sealed record MirrorResult(int Added, int Removed, int Kept, int Uploaded = 0)
    {
        public bool Changed => Added > 0 || Removed > 0 || Uploaded > 0;
    }

    // ------------------------------------------------------------------ 查询

    public static MirrorState Inspect(AccountProfile profile)
    {
        var target = TargetRootFor(profile);
        var manifestPath = ManifestPathFor(profile);
        if (target is null || manifestPath is null)
        {
            return new MirrorState("unsupported", 0, 0);
        }

        var available = CountEligible(SourceRoot, ReadExisting(target).Keys);
        if (available == 0 && !Directory.Exists(SourceRoot))
        {
            return new MirrorState("none", 0, 0);
        }

        var manifest = LoadManifest(manifestPath);
        if (manifest.Files.Count == 0)
        {
            return new MirrorState("off", 0, available);
        }

        var alive = 0;
        foreach (var (name, hash) in manifest.Files)
        {
            var file = Path.Combine(target, name);
            try
            {
                if (File.Exists(file) && string.Equals(Sha256File(file), hash, StringComparison.OrdinalIgnoreCase))
                {
                    alive++;
                }
            }
            catch
            {
                // 读不出来按缺失算，下次 Enable 会重写。
            }
        }

        var status = alive == 0 ? "off" : alive == manifest.Files.Count ? "on" : "partial";
        return new MirrorState(status, alive, available);
    }

    // ------------------------------------------------------------------ 复制 / 清理

    /// <summary>
    /// 同步项目清单，每次启动已共享的副账号前都会跑一遍。幂等。调用方负责确认实例没在运行。
    ///
    /// 两个方向：
    ///   上行：本账号自己新建的项目（不在账本里）剥掉授权后复制给主账号。主账号是集散点，
    ///         别的副账号下次启动时从主账号拿到它——会话是共享的，项目不跟着走的话，
    ///         在 B 账号建的项目里聊的会话，切到 A 账号就没了归属。
    ///   下行：主账号的项目复制给本账号；主账号改过的（改名、换文件夹）跟着更新，
    ///         主账号删掉的跟着删。本账号改过的镜像文件、本账号自己建的同名文件一律不动。
    /// </summary>
    public static MirrorResult Sync(AccountProfile profile, ICollection<string> notes)
    {
        lock (SyncGate)
        {
            return SyncCore(profile, notes);
        }
    }

    private static MirrorResult SyncCore(AccountProfile profile, ICollection<string> notes)
    {
        var target = TargetRootFor(profile);
        var manifestPath = ManifestPathFor(profile);
        if (target is null || manifestPath is null)
        {
            return new MirrorResult(0, 0, 0);
        }

        try
        {
            Directory.CreateDirectory(target);
            Directory.CreateDirectory(SourceRoot);
        }
        catch (Exception ex)
        {
            notes.Add($"创建项目目录失败：{ex.Message}");
            return new MirrorResult(0, 0, 0);
        }

        var manifest = LoadManifest(manifestPath);
        var uploaded = Upload(target, manifest, notes);

        // 本账号已有的项目：id -> 它占用的文件夹。用于「同文件夹不重复建一份」。
        var existing = ReadExisting(target);
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var keys in existing.Values)
        {
            claimed.UnionWith(keys);
        }

        var added = 0;
        var kept = 0;

        foreach (var source in Directory.EnumerateFiles(SourceRoot, "*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(source);
            if (ExcludedIds.Contains(id, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var node = TryRead(source);
            if (node is null)
            {
                continue;
            }

            // sidecar 伪项目：config.json 里按 projectId 绑着，镜像过去会和本账号自己那条打架。
            if (node["sidecar"] is not null)
            {
                continue;
            }

            var keys = FolderUris(node).Select(PathKey).OfType<string>().ToList();
            if (keys.Count == 0)
            {
                continue; // 没有文件夹的项目在选择器里本来就不可选，复制没有意义
            }

            var name = id + ".json";
            var dest = Path.Combine(target, name);
            var payload = Strip(node, id).ToJsonString(OutJson);
            var hash = Sha256(payload);

            try
            {
                if (File.Exists(dest))
                {
                    var recorded = manifest.Files.TryGetValue(name, out var h) ? h : null;
                    if (recorded is null)
                    {
                        // 本账号自己的同名文件：绝不覆盖。
                        kept++;
                        continue;
                    }

                    var current = Sha256File(dest);
                    if (!string.Equals(current, recorded, StringComparison.OrdinalIgnoreCase))
                    {
                        // 上次镜像之后本账号改过它（改名、改文件夹），以本账号为准。
                        notes.Add($"「{id}」在本账号被改过，保留本账号版本");
                        kept++;
                        continue;
                    }

                    if (string.Equals(current, hash, StringComparison.OrdinalIgnoreCase))
                    {
                        manifest.Files[name] = hash;
                        continue; // 已经是最新的
                    }
                }
                else if (keys.Any(claimed.Contains))
                {
                    // 本账号已经有指向同一文件夹的项目，别再塞一个副本。
                    kept++;
                    continue;
                }

                WriteAtomic(dest, payload);
                manifest.Files[name] = hash;
                claimed.UnionWith(keys);
                added++;
            }
            catch (Exception ex)
            {
                notes.Add($"{id} 项目清单写入失败：{ex.Message}");
            }
        }

        var removed = RemoveDeletedUpstream(target, manifest);

        SaveManifest(manifestPath, manifest);
        return new MirrorResult(added, removed, kept, uploaded);
    }

    /// <summary>
    /// 上行：本账号自己建的项目复制给主账号。只新增、不覆盖，主账号已有同 id 或同文件夹的项目就跳过。
    /// 主账号可能正在运行：写的是新文件，原子替换，语言服务读目录时不会读到半个 json。
    /// </summary>
    private static int Upload(string target, Manifest manifest, ICollection<string> notes)
    {
        var mainClaimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var keys in ReadExisting(SourceRoot).Values)
        {
            mainClaimed.UnionWith(keys);
        }

        var uploaded = 0;
        foreach (var file in SafeEnumerateJson(target))
        {
            var name = Path.GetFileName(file);
            var id = Path.GetFileNameWithoutExtension(file);
            if (manifest.Files.ContainsKey(name)
                || ExcludedIds.Contains(id, StringComparer.OrdinalIgnoreCase)
                || File.Exists(Path.Combine(SourceRoot, name)))
            {
                continue;
            }

            var node = TryRead(file);
            if (node is null || node["sidecar"] is not null)
            {
                continue;
            }

            var keys = FolderUris(node).Select(PathKey).OfType<string>().ToList();
            if (keys.Count == 0 || keys.Any(mainClaimed.Contains))
            {
                continue;
            }

            try
            {
                WriteAtomic(Path.Combine(SourceRoot, name), Strip(node, id).ToJsonString(OutJson));
                mainClaimed.UnionWith(keys);
                uploaded++;
            }
            catch (Exception ex)
            {
                notes.Add($"{id} 共享给主账号失败：{ex.Message}");
            }
        }

        return uploaded;
    }

    /// <summary>主账号已经删掉的项目，本账号的镜像副本也删掉（被本账号改过的保留）。</summary>
    private static int RemoveDeletedUpstream(string target, Manifest manifest)
    {
        var removed = 0;
        foreach (var (name, hash) in manifest.Files.ToList())
        {
            if (File.Exists(Path.Combine(SourceRoot, name)))
            {
                continue;
            }

            var file = Path.Combine(target, name);
            try
            {
                if (File.Exists(file) && string.Equals(Sha256File(file), hash, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(file);
                    removed++;
                }

                manifest.Files.Remove(name);
            }
            catch
            {
                // 删不掉就留着账本，下次再试。
            }
        }

        return removed;
    }

    private static IEnumerable<string> SafeEnumerateJson(string directory)
    {
        try
        {
            return Directory.Exists(directory)
                ? Directory.GetFiles(directory, "*.json")
                : Array.Empty<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 撤销镜像：只删内容仍与账本一致的文件；被本账号改过的一律留下并提示。
    /// </summary>
    public static MirrorResult Disable(AccountProfile profile, ICollection<string> notes)
    {
        lock (SyncGate)
        {
            return DisableCore(profile, notes);
        }
    }

    private static MirrorResult DisableCore(AccountProfile profile, ICollection<string> notes)
    {
        var target = TargetRootFor(profile);
        var manifestPath = ManifestPathFor(profile);
        if (target is null || manifestPath is null)
        {
            return new MirrorResult(0, 0, 0);
        }

        var manifest = LoadManifest(manifestPath);
        var removed = 0;
        var kept = 0;

        foreach (var (name, hash) in manifest.Files)
        {
            var file = Path.Combine(target, name);
            try
            {
                if (!File.Exists(file))
                {
                    continue;
                }

                if (!string.Equals(Sha256File(file), hash, StringComparison.OrdinalIgnoreCase))
                {
                    notes.Add($"{Path.GetFileNameWithoutExtension(name)} 已被本账号修改，保留不删");
                    kept++;
                    continue;
                }

                File.Delete(file);
                removed++;
            }
            catch (Exception ex)
            {
                notes.Add($"{name} 清理失败：{ex.Message}");
            }
        }

        try
        {
            if (File.Exists(manifestPath))
            {
                File.Delete(manifestPath);
            }
        }
        catch
        {
            // 账本删不掉不影响下次：Enable 会重新覆盖它。
        }

        return new MirrorResult(0, removed, kept);
    }

    // ------------------------------------------------------------------ 内部

    private sealed class Manifest
    {
        /// <summary>文件名（id.json）-> 写入时的 SHA256。</summary>
        public Dictionary<string, string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>复制来源，只作诊断用。</summary>
        public string Source { get; set; } = "";
    }

    private static Manifest LoadManifest(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(path));
                if (loaded is not null)
                {
                    loaded.Files = new Dictionary<string, string>(
                        loaded.Files ?? new(), StringComparer.OrdinalIgnoreCase);
                    return loaded;
                }
            }
        }
        catch
        {
            // 账本坏了就当没复制过：Enable 会重新写一遍，Disable 不会误删用户文件。
        }

        return new Manifest();
    }

    private static void SaveManifest(string path, Manifest manifest)
    {
        try
        {
            manifest.Source = SourceRoot;
            WriteAtomic(path, JsonSerializer.Serialize(manifest, OutJson));
        }
        catch
        {
            // 账本写不进去只影响下次的增量判断，不影响本次复制。
        }
    }

    /// <summary>
    /// 先写临时文件再替换。实例在跑的时候 projects 目录被 watcher 盯着，
    /// 直接覆盖会让它读到半个 json（解析失败就被当成「项目已损坏」）。
    /// </summary>
    private static void WriteAtomic(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, content, Utf8NoBom);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>目标目录里已有的项目：id -> 占用的规范化文件夹集合。</summary>
    private static Dictionary<string, List<string>> ReadExisting(string target)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(target))
        {
            return result;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(target, "*.json"))
            {
                var node = TryRead(file);
                if (node is null)
                {
                    continue;
                }

                result[Path.GetFileNameWithoutExtension(file)] = FolderUris(node)
                    .Select(PathKey).OfType<string>().ToList();
            }
        }
        catch
        {
            // 目录读不全就按已有的算，最坏是多复制一个项目。
        }

        return result;
    }

    private static int CountEligible(string source, IEnumerable<string> existingIds)
    {
        if (!Directory.Exists(source))
        {
            return 0;
        }

        var skip = new HashSet<string>(existingIds, StringComparer.OrdinalIgnoreCase);
        var count = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(source, "*.json"))
            {
                var id = Path.GetFileNameWithoutExtension(file);
                if (ExcludedIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                var node = TryRead(file);
                if (node is null || node["sidecar"] is not null)
                {
                    continue;
                }

                if (FolderUris(node).Select(PathKey).Any(k => k is not null))
                {
                    count++;
                }
            }
        }
        catch
        {
            // 统计失败就当 0，只影响提示文字。
        }

        return count;
    }

    /// <summary>
    /// 只保留项目身份字段，剥掉 permissionGrants 和 settings：
    /// 前者是「A 账号批准过的命令」，后者是每账号自己的评审/执行偏好，都不该被继承。
    /// </summary>
    private static JsonObject Strip(JsonNode node, string id)
    {
        var result = new JsonObject
        {
            ["id"] = id,
            ["name"] = node["name"]?.GetValue<string>() ?? id,
        };

        if (node["projectResources"] is JsonNode resources)
        {
            result["projectResources"] = resources.DeepClone();
        }

        if (node["isWorkspaceOnly"] is JsonNode workspaceOnly)
        {
            result["isWorkspaceOnly"] = workspaceOnly.DeepClone();
        }

        if (node["updatedAt"] is JsonNode updatedAt)
        {
            result["updatedAt"] = updatedAt.DeepClone();
        }

        return result;
    }

    private static IEnumerable<string> FolderUris(JsonNode node)
    {
        if (node["projectResources"]?["resources"] is not JsonArray resources)
        {
            yield break;
        }

        foreach (var resource in resources)
        {
            if (resource is not JsonObject item)
            {
                continue;
            }

            var direct = ReadString(item["folderUri"]);
            if (direct is not null)
            {
                yield return direct;
                continue;
            }

            var git = ReadString(item["gitFolder"]?["folderUri"]);
            if (git is not null)
            {
                yield return git;
            }
        }
    }

    private static string? ReadString(JsonNode? node)
    {
        try
        {
            var text = node?.GetValue<string>();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>file:///d%3A/foo → d:\foo，用作文件夹身份。<c>%3A</c> 不解码就比对不上。</summary>
    private static string? PathKey(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            return null;
        }

        try
        {
            var text = uri.Trim();
            if (text.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
            {
                text = text[8..];
            }
            else if (text.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                text = text[7..];
            }

            text = Uri.UnescapeDataString(text).Replace('/', '\\').TrimEnd('\\');
            return text.Length == 0 ? null : text;
        }
        catch
        {
            return null;
        }
    }

    private static JsonNode? TryRead(string path)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private static string Sha256(string text) =>
        Convert.ToHexString(SHA256.HashData(Utf8NoBom.GetBytes(text)));

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
