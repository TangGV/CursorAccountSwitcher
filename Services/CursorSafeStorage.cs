using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// Chromium 的 safe storage（Cursor 的 cursorAuth 凭据就是它加密的）。
///
/// 存储值形如 <c>cursor-safe-storage:v1:base64("v10" + nonce(12) + 密文 + tag(16))</c>，
/// 密钥是每个数据目录自己的 <c>Local State</c> 里那条 DPAPI 包过的
/// <c>os_crypt.encrypted_key</c>（去掉 "DPAPI" 前缀再解）。
///
/// 因为密钥是 DPAPI 保护的，换台机器必然解不开，所以跨机搬运必须先解成明文，
/// 在目标机上用目标机自己的密钥重新加密。
/// </summary>
public static class CursorSafeStorage
{
    private const string StoredPrefix = "cursor-safe-storage:v1:";
    private const string DpapiTag = "DPAPI";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;

    public static string LocalStatePath(string dataDir) => Path.Combine(dataDir, "Local State");

    /// <summary>读该数据目录的加密密钥；文件或字段不存在时返回 null。</summary>
    public static byte[]? TryReadMasterKey(string dataDir)
    {
        var path = LocalStatePath(dataDir);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("os_crypt", out var crypt)
                || !crypt.TryGetProperty("encrypted_key", out var keyElement)
                || keyElement.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return DecodeKey(keyElement.GetString());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 取该数据目录的加密密钥，没有就生成一条。
    ///
    /// 只在「密钥字段不存在」时新建；字段存在但解不开说明这份数据是别的 Windows 用户
    /// 或别的机器创建的，这时覆盖会把该目录里所有已加密数据一起废掉，所以直接报错。
    /// </summary>
    public static byte[] EnsureMasterKey(string dataDir)
    {
        var path = LocalStatePath(dataDir);
        Directory.CreateDirectory(dataDir);

        JsonObject root;
        if (File.Exists(path))
        {
            try
            {
                root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject();
            }
            catch
            {
                throw new InvalidOperationException("Local State 读不出来，先启动一次这个账号再还原。");
            }
        }
        else
        {
            root = new JsonObject();
        }

        if (root["os_crypt"] is not JsonObject crypt)
        {
            crypt = new JsonObject();
            root["os_crypt"] = crypt;
        }

        // 和 Cursor 自己写出来的结构对齐，免得它启动时认为这份 Local State 不完整而重建密钥。
        crypt["audit_enabled"] ??= true;

        if (crypt["encrypted_key"] is JsonNode existing)
        {
            var key = DecodeKey(existing.ToString());
            if (key is null)
            {
                throw new InvalidOperationException(
                    "这个数据目录的加密密钥解不开（可能由其它 Windows 用户创建），先启动一次这个账号再还原。");
            }

            return key;
        }

        var fresh = RandomNumberGenerator.GetBytes(KeySize);
        var wrapped = new byte[DpapiTag.Length + 1];
        Encoding.ASCII.GetBytes(DpapiTag).CopyTo(wrapped, 0);
        var protectedKey = Dpapi.Protect(fresh);
        var blob = new byte[wrapped.Length + protectedKey.Length];
        wrapped.CopyTo(blob, 0);
        protectedKey.CopyTo(blob, wrapped.Length);

        crypt["encrypted_key"] = Convert.ToBase64String(blob);
        File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return fresh;
    }

    /// <summary>把存储值解成明文；不是本工具认识的格式或解不开时返回 null。</summary>
    public static string? TryDecrypt(string stored, byte[] masterKey)
    {
        if (string.IsNullOrEmpty(stored) || !stored.StartsWith(StoredPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var raw = Convert.FromBase64String(stored[StoredPrefix.Length..]);
            if (raw.Length < 3 + NonceSize + TagSize || Encoding.ASCII.GetString(raw, 0, 3) != "v10")
            {
                return null;
            }

            var plain = new byte[raw.Length - 3 - NonceSize - TagSize];
            using var aes = new AesGcm(masterKey, TagSize);
            aes.Decrypt(
                raw.AsSpan(3, NonceSize),
                raw.AsSpan(3 + NonceSize, plain.Length),
                raw.AsSpan(3 + NonceSize + plain.Length, TagSize),
                plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>用该数据目录的密钥加密成 Chromium 认识的形式。</summary>
    public static string Encrypt(string plaintext, byte[] masterKey)
    {
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];

        using (var aes = new AesGcm(masterKey, TagSize))
        {
            aes.Encrypt(nonce, plain, cipher, tag);
        }

        var raw = new byte[3 + NonceSize + cipher.Length + TagSize];
        Encoding.ASCII.GetBytes("v10").CopyTo(raw, 0);
        nonce.CopyTo(raw, 3);
        cipher.CopyTo(raw, 3 + NonceSize);
        tag.CopyTo(raw, 3 + NonceSize + cipher.Length);

        return StoredPrefix + Convert.ToBase64String(raw);
    }

    private static byte[]? DecodeKey(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
        {
            return null;
        }

        try
        {
            var raw = Convert.FromBase64String(base64.Trim());
            if (raw.Length <= DpapiTag.Length
                || !raw.AsSpan(0, DpapiTag.Length).SequenceEqual(Encoding.ASCII.GetBytes(DpapiTag)))
            {
                return null;
            }

            var key = Dpapi.Unprotect(raw[DpapiTag.Length..]);
            return key.Length == KeySize ? key : null;
        }
        catch
        {
            return null;
        }
    }
}
