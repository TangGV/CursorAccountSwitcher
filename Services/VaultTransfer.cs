using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using CursorAccountSwitcher.Models;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// 端到端加密的多账号整包导出 / 还原引擎（用于换机或在第二处设备一键免登录）。
///
/// 安全设计：
///   - 强制口令加密（PBKDF2-SHA256 210,000 次 + AES-256-GCM），绝不允许明文导出整包或上传云端；
///   - 所有邮箱、备注与登录 token 均放在 AES-GCM 密文内部，外层信封只保留账号个数、机器名与导出时间；
///   - 还原时复用 LoginTransfer.ImportText：用目标设备自己的本机密钥（DPAPI / Chromium safe storage /
///     Windows 凭据管理器 / 沙箱文件）重新落盘，第二台电脑还原后直接启动即免登录。
/// </summary>
public static class VaultTransfer
{
    public const string Format = "cursor-account-switcher/vault";
    public const int CurrentVersion = 1;
    public const string DefaultFileName = "cas-accounts.casvault.json";

    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Iterations = 210_000;

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    public sealed record EnvelopeMeta(
        int AccountCount,
        string ExportedAt,
        string Machine,
        int Version);

    public sealed class VaultEntry
    {
        public string EntryId { get; set; } = "";
        public string App { get; set; } = "";
        public string AppLabel { get; set; } = "";
        public string Name { get; set; } = "";
        public bool IsMain { get; set; }
        public string? Email { get; set; }
        public string? Plan { get; set; }
        public string? Note { get; set; }
        public bool Pinned { get; set; }
        public int SortOrder { get; set; }
        public string LoginJson { get; set; } = "";
    }

    public sealed record DecryptedVault(
        EnvelopeMeta Meta,
        List<VaultEntry> Entries);

    public sealed record ExportResult(
        string VaultJson,
        int ExportedCount,
        IReadOnlyList<string> SkippedReasons);

    public sealed record RestoreResult(
        int Restored,
        int CreatedProfiles,
        int SkippedRunning,
        int Failed,
        IReadOnlyList<string> Details);

    // ------------------------------------------------------------------ 加密打包

    /// <summary>
    /// 打包选定账号的登录态并用口令执行 AES-256-GCM 端到端加密。
    /// </summary>
    public static ExportResult ExportEncrypted(IReadOnlyList<AccountProfile> profiles, string password)
    {
        ValidatePassword(password);

        var entries = new List<VaultEntry>();
        var skipped = new List<string>();

        foreach (var p in profiles)
        {
            try
            {
                var preview = LoginTransfer.Capture(p);
                var singleJson = LoginTransfer.ToText(preview);

                entries.Add(new VaultEntry
                {
                    EntryId = p.Id,
                    App = AppCatalog.ToKey(p.App),
                    AppLabel = AppCatalog.Label(p.App),
                    Name = p.Name,
                    IsMain = p.IsMain,
                    Email = preview.Email ?? p.CachedEmail,
                    Plan = preview.Plan ?? p.Membership,
                    Note = p.Note,
                    Pinned = p.Pinned,
                    SortOrder = p.SortOrder,
                    LoginJson = singleJson,
                });
            }
            catch (Exception ex)
            {
                skipped.Add($"「{p.Name}」({AppCatalog.Label(p.App)})：{ex.Message}");
            }
        }

        if (entries.Count == 0)
        {
            var reason = skipped.Count > 0 ? "：" + skipped[0] : "";
            throw new InvalidOperationException("没有可导出的已登录账号" + reason);
        }

        var innerJson = JsonSerializer.Serialize(entries, JsonOpts);
        var plainBytes = Utf8NoBom.GetBytes(innerJson);

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var key = DeriveKey(password, salt);
        var cipher = new byte[plainBytes.Length];
        var tag = new byte[TagSize];

        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plainBytes, cipher, tag);
        }

        var packed = new byte[SaltSize + NonceSize + cipher.Length + TagSize];
        salt.CopyTo(packed, 0);
        nonce.CopyTo(packed, SaltSize);
        cipher.CopyTo(packed, SaltSize + NonceSize);
        tag.CopyTo(packed, SaltSize + NonceSize + cipher.Length);

        var envelope = new JsonObject
        {
            ["format"] = Format,
            ["version"] = CurrentVersion,
            ["encrypted"] = true,
            ["accountCount"] = entries.Count,
            ["exportedAt"] = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            ["machine"] = Environment.MachineName,
            ["kdf"] = "pbkdf2-sha256",
            ["iterations"] = Iterations,
            ["payload"] = Convert.ToBase64String(packed),
        };

        return new ExportResult(envelope.ToJsonString(JsonOpts), entries.Count, skipped);
    }

    // ------------------------------------------------------------------ 解密预览与二处还原

    public static EnvelopeMeta InspectEnvelope(string vaultJson)
    {
        var obj = ParseEnvelopeObject(vaultJson);
        return new EnvelopeMeta(
            obj["accountCount"]?.GetValue<int>() ?? 0,
            obj["exportedAt"]?.GetValue<string>() ?? "",
            obj["machine"]?.GetValue<string>() ?? "",
            obj["version"]?.GetValue<int>() ?? 1);
    }

    public static DecryptedVault Decrypt(string vaultJson, string password)
    {
        if (string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException("请输入加密口令以解密账号包。");
        }

        var obj = ParseEnvelopeObject(vaultJson);
        var meta = new EnvelopeMeta(
            obj["accountCount"]?.GetValue<int>() ?? 0,
            obj["exportedAt"]?.GetValue<string>() ?? "",
            obj["machine"]?.GetValue<string>() ?? "",
            obj["version"]?.GetValue<int>() ?? 1);

        var payloadB64 = obj["payload"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(payloadB64))
        {
            throw new InvalidOperationException("账号包里没有加密数据。");
        }

        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(payloadB64);
        }
        catch
        {
            throw new InvalidOperationException("账号包密文已损坏（Base64 无效）。");
        }

        if (raw.Length < SaltSize + NonceSize + TagSize)
        {
            throw new InvalidOperationException("账号包内容不完整。");
        }

        var iterations = obj["iterations"]?.GetValue<int>() ?? Iterations;
        if (iterations < 10_000 || iterations > 2_000_000)
        {
            iterations = Iterations;
        }

        var salt = raw.AsSpan(0, SaltSize).ToArray();
        var nonce = raw.AsSpan(SaltSize, NonceSize).ToArray();
        var tag = raw.AsSpan(raw.Length - TagSize, TagSize).ToArray();
        var cipher = raw.AsSpan(SaltSize + NonceSize, raw.Length - SaltSize - NonceSize - TagSize).ToArray();

        var key = DeriveKey(password, salt, iterations);
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipher, tag, plain);
        }
        catch
        {
            throw new InvalidOperationException("口令不对，或账号包已被篡改/损坏。");
        }

        List<VaultEntry>? entries;
        try
        {
            entries = JsonSerializer.Deserialize<List<VaultEntry>>(Utf8NoBom.GetString(plain), JsonOpts);
        }
        catch
        {
            throw new InvalidOperationException("解密成功但内部数据格式无效。");
        }

        if (entries is null || entries.Count == 0)
        {
            throw new InvalidOperationException("这个账号包里没有任何账号记录。");
        }

        return new DecryptedVault(meta, entries);
    }

    /// <summary>
    /// 预览每条云端/包内账号在本机的匹配方式（覆盖已有账号 / 自动新建副账号）。
    /// </summary>
    public static AccountProfile? FindMatchingProfile(ProfileStore store, VaultEntry entry)
    {
        var app = AppCatalog.Parse(entry.App);
        if (entry.IsMain)
        {
            return store.Profiles.FirstOrDefault(p => p.App == app && p.IsMain);
        }

        // 副账号优先按邮箱匹配，其次按名称匹配（都不匹配时还原阶段自动新建副账号）。
        if (!string.IsNullOrWhiteSpace(entry.Email))
        {
            var byEmail = store.Profiles.FirstOrDefault(p =>
                p.App == app && !p.IsMain
                && string.Equals(p.CachedEmail, entry.Email, StringComparison.OrdinalIgnoreCase));
            if (byEmail is not null)
            {
                return byEmail;
            }
        }

        return store.Profiles.FirstOrDefault(p =>
            p.App == app && !p.IsMain
            && string.Equals(p.Name, entry.Name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 把选中的账号条目还原到本机，缺失的副账号自动创建，再用本机密钥重加密写回登录态。
    /// 正在运行的账号自动跳过（绝不覆盖运行中进程持有的数据库或凭据）。
    /// </summary>
    public static RestoreResult RestoreEntries(
        ProfileStore store,
        IReadOnlyList<VaultEntry> entries,
        Func<AccountProfile, bool> isRunning)
    {
        var restored = 0;
        var created = 0;
        var skippedRunning = 0;
        var failed = 0;
        var details = new List<string>();

        foreach (var entry in entries)
        {
            var app = AppCatalog.Parse(entry.App);
            var target = FindMatchingProfile(store, entry);
            var wasCreated = false;

            if (target is null)
            {
                var safeName = string.IsNullOrWhiteSpace(entry.Name) ? "同步账号" : entry.Name.Trim();
                target = store.Add(safeName, app);
                created++;
                wasCreated = true;
            }

            if (!wasCreated && isRunning(target))
            {
                skippedRunning++;
                details.Add($"跳过「{target.Name}」（{AppCatalog.Label(app)} 正在运行，请先关闭再还原）");
                continue;
            }

            try
            {
                LoginTransfer.ImportText(target, entry.LoginJson, password: null);

                if (!string.IsNullOrWhiteSpace(entry.Note))
                {
                    target.Note = entry.Note;
                }

                if (entry.Pinned)
                {
                    target.Pinned = true;
                }

                if (entry.SortOrder > 0 && target.SortOrder == 0)
                {
                    target.SortOrder = entry.SortOrder;
                }

                restored++;
                var tag = wasCreated ? "已新建并免登录还原" : "已免登录还原";
                details.Add($"{tag}「{target.Name}」（{AppCatalog.Label(app)} · {entry.Email ?? "已登录"}）");
            }
            catch (Exception ex)
            {
                failed++;
                details.Add($"「{target.Name}」还原失败：{ex.Message}");
            }
        }

        store.Save();
        return new RestoreResult(restored, created, skippedRunning, failed, details);
    }

    public static string FormatRestoreSummary(RestoreResult r)
    {
        var parts = new List<string>();
        if (r.Restored > 0) parts.Add($"已免登录还原 {r.Restored} 个账号");
        if (r.CreatedProfiles > 0) parts.Add($"自动新建 {r.CreatedProfiles} 个副账号");
        if (r.SkippedRunning > 0) parts.Add($"跳过 {r.SkippedRunning} 个运行中账号");
        if (r.Failed > 0) parts.Add($"{r.Failed} 个失败");
        return parts.Count > 0 ? string.Join("，", parts) : "未还原任何账号。";
    }

    // ------------------------------------------------------------------ 内部

    private static void ValidatePassword(string password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 4)
        {
            throw new InvalidOperationException("请设置至少 4 位的端到端加密口令（整包与云端同步不支持明文）。");
        }
    }

    private static JsonObject ParseEnvelopeObject(string vaultJson)
    {
        if (string.IsNullOrWhiteSpace(vaultJson))
        {
            throw new InvalidOperationException("账号包内容为空。");
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(vaultJson);
        }
        catch
        {
            throw new InvalidOperationException("这不是有效的账号包文件（JSON 解析失败）。");
        }

        if (root is not JsonObject obj || obj["format"]?.GetValue<string>() != Format)
        {
            throw new InvalidOperationException("文件格式不匹配（需要本工具导出的加密账号包）。");
        }

        var version = obj["version"]?.GetValue<int>() ?? 0;
        if (version > CurrentVersion)
        {
            throw new InvalidOperationException("这个账号包由更新版本的切换器导出，请先升级。");
        }

        return obj;
    }

    private static byte[] DeriveKey(string password, byte[] salt, int iterations = Iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(
            Utf8NoBom.GetBytes(password),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            KeySize);
}
