using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CursorAccountSwitcher.Models;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// 登录信息的导出 / 还原。
///
/// 三个应用的登录态位置完全不同，而且都带本机绑定，所以不能整目录拷贝：
///   Cursor        state.vscdb 里的 cursorAuth/*，token 用该数据目录自己的
///                 Chromium safe storage 密钥（DPAPI 保护）加密，换机必解不开。
///   Antigravity   主账号在 Windows 凭据管理器 gemini:antigravity；
///                 副账号（SSH_CONNECTION 触发）落成 &lt;home&gt;\.gemini\jetski-standalone-oauth-token。
///   Codex         CODEX_HOME\auth.json，本身就是明文 JSON。
///
/// 因此导出时统一解成明文，再用目标机自己的密钥重新加密。
/// 导出文件是带表头的 JSON；可以设密码（PBKDF2 + AES-GCM），留空则明文。
/// </summary>
public static class LoginTransfer
{
    public const string Format = "cursor-account-switcher/login";
    public const int CurrentVersion = 1;

    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Iterations = 210_000;

    /// <summary>导出文件表头（不含密文内容）。</summary>
    public sealed record Header(
        string App,
        string AppLabel,
        string Name,
        string? Email,
        string? Plan,
        string ExportedAt,
        bool Encrypted,
        string Path);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    public static string DefaultExtension => ".json";

    public static string SuggestedFileName(AccountProfile profile, string? email)
    {
        var app = AppCatalog.ToKey(profile.App);
        var who = string.IsNullOrWhiteSpace(email)
            ? profile.Name
            : profile.Name + "-" + email.Split('@')[0];
        var safe = new string(who.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        return $"{(safe.Length == 0 ? app : safe)}.{app}.login{DefaultExtension}";
    }

    // ------------------------------------------------------------------ 导出

    /// <summary>导出前先取一次数据：没登录时能在弹保存框之前就报错。</summary>
    public sealed record Preview(
        AccountProfile Profile,
        string App,
        string AppLabel,
        string Json,
        string? Email,
        string? Plan,
        string ExportedAt);

    public static Preview Capture(AccountProfile profile)
    {
        var payload = profile.App switch
        {
            AppKind.Antigravity => ExportAntigravity(profile),
            AppKind.Codex => ExportCodex(profile),
            _ => ExportCursor(profile),
        };

        return new Preview(
            profile,
            AppCatalog.ToKey(profile.App),
            AppCatalog.Label(profile.App),
            payload.Json,
            payload.Email,
            payload.Plan,
            DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"));
    }

    /// <summary>把取好的数据写到文件；password 非空则加密。</summary>
    public static Header Write(Preview preview, string path, string? password)
    {
        var (node, header) = Build(preview, path, password);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".");
        File.WriteAllText(path, node.ToJsonString(Json), new UTF8Encoding(false));

        return header;
    }

    /// <summary>导出文件同格式的文本（不加密），用于整段贴到剪贴板 / 聊天窗口。</summary>
    public static string ToText(Preview preview) => Build(preview, "", null).Node.ToJsonString(Json);

    /// <summary>
    /// 「复制登录信息」的内容。Codex 直接给 auth.json 原文：既能手工贴成新机器的
    /// auth.json，也能原样贴回本工具还原。另外两个应用的 token 必须解成明文再重加密，
    /// 所以给导出文件同格式的文本，由 ImportText 走一遍还原流程。
    /// </summary>
    public static (string Text, string? Email, string? Plan) ClipboardText(AccountProfile profile)
    {
        if (profile.App == AppKind.Codex)
        {
            var path = Path.Combine(profile.DataDir, "auth.json");
            if (!File.Exists(path))
            {
                throw new InvalidOperationException("这个账号还没有登录信息（找不到 " + path + "）。");
            }

            var info = CodexLoginReader.Read(profile.DataDir);
            return (ReadAllTextShared(path).Trim(), info.Email, info.Plan);
        }

        var preview = Capture(profile);
        return (ToText(preview), preview.Email, preview.Plan);
    }

    private static (JsonObject Node, Header Header) Build(Preview preview, string path, string? password)
    {
        var payload = preview;
        var encrypted = !string.IsNullOrEmpty(password);

        var header = new JsonObject
        {
            ["format"] = Format,
            ["version"] = CurrentVersion,
            ["app"] = preview.App,
            ["appLabel"] = preview.AppLabel,
            ["name"] = preview.Profile.Name,
            ["email"] = payload.Email,
            ["plan"] = payload.Plan,
            ["exportedAt"] = preview.ExportedAt,
            ["machine"] = Environment.MachineName,
            ["encrypted"] = encrypted,
        };

        if (!encrypted)
        {
            header["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload.Json));
        }
        else
        {
            var salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(SaltSize);
            var nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(NonceSize);
            var key = DeriveKey(password!, salt);
            var plain = Encoding.UTF8.GetBytes(payload.Json);
            var cipher = new byte[plain.Length];
            var tag = new byte[TagSize];
            using (var aes = new System.Security.Cryptography.AesGcm(key, TagSize))
            {
                aes.Encrypt(nonce, plain, cipher, tag);
            }

            var packed = new byte[salt.Length + nonce.Length + cipher.Length + tag.Length];
            salt.CopyTo(packed, 0);
            nonce.CopyTo(packed, salt.Length);
            cipher.CopyTo(packed, salt.Length + nonce.Length);
            tag.CopyTo(packed, salt.Length + nonce.Length + cipher.Length);

            header["kdf"] = "pbkdf2-sha256";
            header["iterations"] = Iterations;
            header["payload"] = Convert.ToBase64String(packed);
        }

        return (header, new Header(preview.App, preview.AppLabel, preview.Profile.Name,
            payload.Email, payload.Plan, preview.ExportedAt, encrypted, path));
    }

    private sealed record Payload(string Json, string? Email, string? Plan);

    private static Payload ExportCursor(AccountProfile profile)
    {
        var raw = CursorAuthStore.Read(profile.DataDir);
        if (raw.Count == 0)
        {
            throw new InvalidOperationException("这个账号还没有登录信息（找不到 state.vscdb 或里面没有 cursorAuth 数据）。");
        }

        var key = CursorSafeStorage.TryReadMasterKey(profile.DataDir);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        string? refresh = null;
        string? access = null;
        var refreshPlain = false;
        var accessPlain = false;

        foreach (var pair in raw)
        {
            if (pair.Key is "cursorAuth/refreshToken" or "cursorAuth/accessToken")
            {
                // 新版存的是 safe storage 密文；更早的版本直接存 JWT 明文。
                var isPlain = pair.Value.StartsWith("eyJ", StringComparison.Ordinal);
                var text = isPlain
                    ? pair.Value
                    : key is null ? null : CursorSafeStorage.TryDecrypt(pair.Value, key);

                if (text is null)
                {
                    throw new InvalidOperationException(
                        $"解不开 {pair.Key}（这份数据由其它 Windows 用户或其它机器创建）。" +
                        "先在本机用这个账号正常登录一次再导出。");
                }

                if (pair.Key == "cursorAuth/refreshToken")
                {
                    refresh = text;
                    refreshPlain = isPlain;
                }
                else
                {
                    access = text;
                    accessPlain = isPlain;
                }

                continue;
            }

            values[pair.Key] = pair.Value;
        }

        // 实测两把 token 是同一条 JWT：只存到一把时按另一把的格式补上，避免还原后缺字段。
        if (refresh is null && access is not null)
        {
            refresh = access;
            refreshPlain = accessPlain;
        }

        if (access is null && refresh is not null)
        {
            access = refresh;
            accessPlain = refreshPlain;
        }

        var payload = new JsonObject
        {
            ["refreshToken"] = refresh,
            ["refreshPlain"] = refreshPlain,
            ["accessToken"] = access,
            ["accessPlain"] = accessPlain,
            ["values"] = JsonSerializer.SerializeToNode(values, Json),
        };

        var email = values.TryGetValue("cursorAuth/cachedEmail", out var e) ? e : null;
        var plan = values.TryGetValue("cursorAuth/stripeMembershipType", out var p) ? p : null;
        return new Payload(payload.ToJsonString(Json), email, plan);
    }

    private static Payload ExportAntigravity(AccountProfile profile)
    {
        var token = ReadAntigravityToken(profile);
        if (token is null)
        {
            throw new InvalidOperationException(profile.IsMain
                ? "没读到 Antigravity 的登录信息（Windows 凭据管理器里没有 gemini:antigravity）。"
                : "没读到这个账号的登录信息（<数据目录>\\home\\.gemini\\jetski-standalone-oauth-token 不存在）。");
        }

        var payload = new JsonObject
        {
            ["tokenJson"] = token.Value.Raw,
            ["lastLoginUsername"] = AntigravityLoginReader.ReadUsername(profile.DataDir) ?? token.Value.Email,
        };

        return new Payload(payload.ToJsonString(Json), token.Value.Email, null);
    }

    private static Payload ExportCodex(AccountProfile profile)
    {
        var path = Path.Combine(profile.DataDir, "auth.json");
        if (!File.Exists(path))
        {
            throw new InvalidOperationException("这个账号还没有登录信息（找不到 " + path + "）。");
        }

        var text = ReadAllTextShared(path);
        var info = CodexLoginReader.Read(profile.DataDir);
        var payload = new JsonObject { ["authJson"] = text };
        return new Payload(payload.ToJsonString(Json), info.Email, info.Plan);
    }

    // ------------------------------------------------------------------ 读取表头 / 还原

    public static Header Inspect(string path)
    {
        if (!File.Exists(path))
        {
            throw new InvalidOperationException("文件不存在：" + path);
        }

        return ReadText(ReadAllTextShared(path), path, null, headerOnly: true).Header;
    }

    public static string Import(AccountProfile profile, string path, string? password)
    {
        if (!File.Exists(path))
        {
            throw new InvalidOperationException("文件不存在：" + path);
        }

        var (header, payloadNode) = ReadText(ReadAllTextShared(path), path, password);
        return ImportPayload(profile, header, payloadNode);
    }

    /// <summary>
    /// 从剪贴板文本还原。两种输入都认：
    ///   1. 导出文件同格式的 JSON（Cursor / Antigravity 的「复制登录信息」给的就是这个）；
    ///   2. Codex 的 auth.json 原文（直接整段贴过来，或者从别处拷来的原始文件内容）。
    /// </summary>
    public static string ImportText(AccountProfile profile, string text, string? password)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException("剪贴板里没有内容。");
        }

        text = text.Trim();

        // Codex 的 auth.json 没有 format 字段，先按原始登录文件处理。
        if (profile.App == AppKind.Codex && !text.Contains($"\"{Format}\"", StringComparison.Ordinal))
        {
            try
            {
                using var _ = JsonDocument.Parse(text);
            }
            catch
            {
                throw new InvalidOperationException("剪贴板内容既不是 auth.json，也不是本工具导出的登录信息。");
            }

            var node = JsonNode.Parse(text) ?? throw new InvalidOperationException("登录数据为空。");
            return ImportCodex(profile, node);
        }

        var (header, payloadNode) = ReadText(text, "剪贴板", password);
        return ImportPayload(profile, header, payloadNode);
    }

    /// <summary>选文件时只需要表头：只读表头用来在界面上确认「这是哪个应用、哪个邮箱」。</summary>
    public static Header InspectText(string text) => ReadText(text, "剪贴板", null, headerOnly: true).Header;

    private static string ImportPayload(AccountProfile profile, Header header, JsonNode payloadNode)
    {
        if (!string.Equals(header.App, AppCatalog.ToKey(profile.App), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"这是 {header.AppLabel} 的登录信息，不能还原到「{profile.Name}」（{AppCatalog.Label(profile.App)}）。");
        }

        return profile.App switch
        {
            AppKind.Antigravity => ImportAntigravity(profile, payloadNode),
            AppKind.Codex => ImportCodex(profile, payloadNode),
            _ => ImportCursor(profile, payloadNode),
        };
    }

    private static (Header Header, JsonNode Payload) ReadText(string text, string label, string? password, bool headerOnly = false)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch
        {
            throw new InvalidOperationException($"{label}的内容不是本工具导出的登录信息（JSON 解析失败）。");
        }

        if (root is not JsonObject obj
            || obj["format"]?.GetValue<string>() != Format)
        {
            throw new InvalidOperationException("这不是本工具导出的登录信息文件。");
        }

        var version = obj["version"]?.GetValue<int>() ?? 0;
        if (version > CurrentVersion)
        {
            throw new InvalidOperationException("这个文件由更新版本的切换器导出，请先升级。");
        }

        var app = obj["app"]?.GetValue<string>() ?? "";
        var encrypted = obj["encrypted"]?.GetValue<bool>() ?? false;
        var header = new Header(
            app,
            obj["appLabel"]?.GetValue<string>() ?? AppCatalog.Label(AppCatalog.Parse(app)),
            obj["name"]?.GetValue<string>() ?? "",
            obj["email"]?.GetValue<string>(),
            obj["plan"]?.GetValue<string>(),
            obj["exportedAt"]?.GetValue<string>() ?? "",
            encrypted,
            label);

        var payloadText = obj["payload"]?.GetValue<string>();
        if (string.IsNullOrEmpty(payloadText))
        {
            throw new InvalidOperationException("文件里没有登录数据。");
        }

        // 选文件时只需要表头，加密文件不该在这里就要求输密码。
        if (headerOnly)
        {
            return (header, new JsonObject());
        }

        var raw = Convert.FromBase64String(payloadText);
        string json;

        if (encrypted)
        {
            if (string.IsNullOrEmpty(password))
            {
                throw new InvalidOperationException("这个文件设了密码，请先输入密码再还原。");
            }

            if (raw.Length < SaltSize + NonceSize + TagSize)
            {
                throw new InvalidOperationException("文件内容不完整。");
            }

            var salt = raw.AsSpan(0, SaltSize).ToArray();
            var nonce = raw.AsSpan(SaltSize, NonceSize).ToArray();
            var tag = raw.AsSpan(raw.Length - TagSize, TagSize).ToArray();
            var cipher = raw.AsSpan(SaltSize + NonceSize, raw.Length - SaltSize - NonceSize - TagSize).ToArray();
            var key = DeriveKey(password, salt);

            var plain = new byte[cipher.Length];
            try
            {
                using var aes = new System.Security.Cryptography.AesGcm(key, TagSize);
                aes.Decrypt(nonce, cipher, tag, plain);
            }
            catch
            {
                throw new InvalidOperationException("密码不对，或文件已损坏。");
            }

            json = Encoding.UTF8.GetString(plain);
        }
        else
        {
            json = Encoding.UTF8.GetString(raw);
        }

        var payload = JsonNode.Parse(json) ?? throw new InvalidOperationException("登录数据为空。");
        return (header, payload);
    }

    private static string ImportCursor(AccountProfile profile, JsonNode payload)
    {
        var refresh = payload["refreshToken"]?.GetValue<string>();
        var access = payload["accessToken"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(refresh) && string.IsNullOrWhiteSpace(access))
        {
            throw new InvalidOperationException("文件里没有 Cursor 的 token。");
        }

        var refreshPlain = payload["refreshPlain"]?.GetValue<bool>() ?? false;
        var accessPlain = payload["accessPlain"]?.GetValue<bool>() ?? false;

        // 只有「需要重加密」时才去碰密钥：目标目录没有就新建一条，
        // 有但解不开（别的 Windows 用户创建的）就直接报错，不覆盖已有数据。
        var key = refreshPlain && accessPlain ? null : CursorSafeStorage.EnsureMasterKey(profile.DataDir);

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (payload["values"] is JsonObject extras)
        {
            foreach (var pair in extras)
            {
                var text = pair.Value?.GetValue<string>();
                if (!string.IsNullOrEmpty(text))
                {
                    values[pair.Key] = text;
                }
            }
        }

        values["cursorAuth/refreshToken"] =
            refreshPlain ? refresh ?? access! : CursorSafeStorage.Encrypt(refresh ?? access!, key!);
        values["cursorAuth/accessToken"] =
            accessPlain ? access ?? refresh! : CursorSafeStorage.Encrypt(access ?? refresh!, key!);

        CursorAuthStore.Write(profile.DataDir, values);

        profile.CachedEmail = values.TryGetValue("cursorAuth/cachedEmail", out var email) ? email : profile.CachedEmail;
        profile.Membership = values.TryGetValue("cursorAuth/stripeMembershipType", out var plan) ? plan : profile.Membership;
        return $"已把 {profile.CachedEmail ?? "登录信息"} 还原到「{profile.Name}」，启动后即可使用。";
    }

    private static string ImportAntigravity(AccountProfile profile, JsonNode payload)
    {
        var tokenJson = payload["tokenJson"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(tokenJson))
        {
            throw new InvalidOperationException("文件里没有 Antigravity 的登录数据。");
        }

        // 先确认是能解析的 JSON，免得写进去一份坏凭据把账号搞成半登录。
        var email = ReadTokenEmail(tokenJson)
            ?? throw new InvalidOperationException("登录数据格式不对（不是 Antigravity 的 token JSON）。");

        if (profile.IsMain)
        {
            WindowsCredential.Write("gemini:antigravity", "antigravity",
                Encoding.UTF8.GetBytes(tokenJson), "Antigravity 登录");
        }
        else
        {
            var path = AntigravityTokenPath(profile)
                ?? throw new InvalidOperationException("这个账号没有配置独立用户目录，无法还原。");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, tokenJson, new UTF8Encoding(false));
        }

        var shown = payload["lastLoginUsername"]?.GetValue<string>() ?? email;
        WriteLastLoginUsername(profile.DataDir, shown);
        profile.CachedEmail = shown;

        return $"已把 {shown} 的登录信息还原到「{profile.Name}」，启动后即可使用。";
    }

    private static string ImportCodex(AccountProfile profile, JsonNode payload)
    {
        var text = payload["authJson"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException("文件里没有 Codex 的登录数据。");
        }

        try
        {
            using var _ = JsonDocument.Parse(text);
        }
        catch
        {
            throw new InvalidOperationException("登录数据格式不对（auth.json 不是有效 JSON）。");
        }

        Directory.CreateDirectory(profile.DataDir);
        File.WriteAllText(Path.Combine(profile.DataDir, "auth.json"), text, new UTF8Encoding(false));

        var info = CodexLoginReader.Read(profile.DataDir);
        profile.CachedEmail = info.Email ?? profile.CachedEmail;
        profile.Membership = info.Plan ?? profile.Membership;
        return $"已把 {profile.CachedEmail ?? "登录信息"} 还原到「{profile.Name}」，启动后即可使用。";
    }

    // ------------------------------------------------------------------ Antigravity 细节

    private static string? AntigravityTokenPath(AccountProfile profile)
    {
        var home = profile.HomeDir;
        if (string.IsNullOrWhiteSpace(home))
        {
            return null;
        }

        return Path.Combine(home, ".gemini", "jetski-standalone-oauth-token");
    }

    private static (string Raw, string? Email)? ReadAntigravityToken(AccountProfile profile)
    {
        if (profile.IsMain)
        {
            var entry = WindowsCredential.Read("gemini:antigravity");
            if (entry is null || entry.Value.Blob.Length == 0)
            {
                return null;
            }

            var text = Encoding.UTF8.GetString(entry.Value.Blob);
            return (text, ReadTokenEmail(text));
        }

        var path = AntigravityTokenPath(profile);
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var text = ReadAllTextShared(path);
            return (text, ReadTokenEmail(text));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 读正在被应用占用的文件。Antigravity 的语言服务和 Codex 都会长期持有这些文件，
    /// 用默认的 FileShare.Read 会直接抛共享冲突。
    /// </summary>
    private static string ReadAllTextShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string? ReadTokenEmail(string tokenJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(tokenJson);
            if (doc.RootElement.TryGetProperty("id_token_email", out var email)
                && email.ValueKind == JsonValueKind.String)
            {
                var text = email.GetString();
                return string.IsNullOrWhiteSpace(text) ? null : text;
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>写 app_storage.json 里的显示名。文件里其它键原样保留。</summary>
    private static void WriteLastLoginUsername(string userDataDir, string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return;
        }

        var path = Path.Combine(userDataDir, "app_storage.json");
        JsonObject root;
        try
        {
            root = File.Exists(path)
                ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject()
                : new JsonObject();
        }
        catch
        {
            // 文件坏了不阻塞还原：卡片上的邮箱下次启动时再刷新，登录本身不受影响。
            return;
        }

        root["agy.onboarding.lastLoginUsername"] = email;
        try
        {
            Directory.CreateDirectory(userDataDir);
            File.WriteAllText(path, root.ToJsonString(Json), new UTF8Encoding(false));
        }
        catch
        {
        }
    }

    private static byte[] DeriveKey(string password, byte[] salt) =>
        System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, Iterations,
            System.Security.Cryptography.HashAlgorithmName.SHA256, KeySize);
}
