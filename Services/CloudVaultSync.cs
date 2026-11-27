using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// 端到端加密云端同步通道（只传输 VaultTransfer 生成的 AES-256-GCM 密文，绝不触碰任何 AI 平台接口）。
///
/// 支持三种常用二处同步方式：
///   1. folder — 本机云盘同步目录（自动探测 OneDrive，或任选坚果云/Dropbox/NAS 同步目录）；
///   2. webdav — 标准 WebDAV（坚果云 / Nextcloud / Alist / 群晖等，密码经本机 DPAPI 加密保存）；
///   3. gist   — GitHub 私有 Gist（仅需 gist 权限 PAT，经本机 DPAPI 加密保存；第二台设备可自动发现同名私有 Gist）。
/// </summary>
public static class CloudVaultSync
{
    private const string ConfigFileName = "cloud-sync.json";
    private const string GistDescription = "CursorAccountSwitcher Encrypted Vault (AES-256-GCM)";

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly HttpClient Http = CreateHttpClient();

    private static string ConfigPath => Path.Combine(AppPrefs.RootDir, ConfigFileName);

    public sealed class CloudConfig
    {
        /// <summary>"folder" | "webdav" | "gist"</summary>
        public string Provider { get; set; } = "folder";
        public string FolderPath { get; set; } = "";
        public string FileName { get; set; } = VaultTransfer.DefaultFileName;
        public string WebDavUrl { get; set; } = "";
        public string WebDavUser { get; set; } = "";
        public string WebDavPasswordProtected { get; set; } = "";
        public string GistTokenProtected { get; set; } = "";
        public string GistId { get; set; } = "";
        public string? LastPushAt { get; set; }
        public string? LastPullAt { get; set; }
    }

    public sealed record CloudConfigView(
        string Provider,
        string FolderPath,
        string DetectedOneDrive,
        string FileName,
        string WebDavUrl,
        string WebDavUser,
        bool HasWebDavPassword,
        bool HasGistToken,
        string GistId,
        string? LastPushAt,
        string? LastPullAt);

    public static CloudConfig LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var cfg = JsonSerializer.Deserialize<CloudConfig>(File.ReadAllText(ConfigPath), JsonOpts);
                if (cfg is not null)
                {
                    if (string.IsNullOrWhiteSpace(cfg.FileName)) cfg.FileName = VaultTransfer.DefaultFileName;
                    return cfg;
                }
            }
        }
        catch
        {
        }

        var detected = DetectCloudSyncFolder();
        return new CloudConfig
        {
            Provider = "folder",
            FolderPath = detected ?? "",
            FileName = VaultTransfer.DefaultFileName,
        };
    }

    public static CloudConfigView ToView(CloudConfig cfg) => new(
        NormalizeProvider(cfg.Provider),
        cfg.FolderPath,
        DetectCloudSyncFolder() ?? "",
        string.IsNullOrWhiteSpace(cfg.FileName) ? VaultTransfer.DefaultFileName : cfg.FileName,
        cfg.WebDavUrl,
        cfg.WebDavUser,
        !string.IsNullOrWhiteSpace(cfg.WebDavPasswordProtected),
        !string.IsNullOrWhiteSpace(cfg.GistTokenProtected),
        cfg.GistId,
        cfg.LastPushAt,
        cfg.LastPullAt);

    public static CloudConfig SaveConfig(
        string provider,
        string? folderPath,
        string? fileName,
        string? webDavUrl,
        string? webDavUser,
        string? webDavPasswordPlain,
        string? gistTokenPlain,
        string? gistId)
    {
        var cfg = LoadConfig();
        cfg.Provider = NormalizeProvider(provider);
        if (folderPath is not null) cfg.FolderPath = folderPath.Trim();
        if (!string.IsNullOrWhiteSpace(fileName)) cfg.FileName = SanitizeFileName(fileName);
        if (webDavUrl is not null) cfg.WebDavUrl = webDavUrl.Trim();
        if (webDavUser is not null) cfg.WebDavUser = webDavUser.Trim();
        if (gistId is not null) cfg.GistId = gistId.Trim();

        // 密码/PAT 传非空字符串时更新密文；留空表示保留原值（防止界面不回显密码时误清空）。
        if (!string.IsNullOrEmpty(webDavPasswordPlain))
        {
            cfg.WebDavPasswordProtected = ProtectString(webDavPasswordPlain);
        }

        if (!string.IsNullOrEmpty(gistTokenPlain))
        {
            cfg.GistTokenProtected = ProtectString(gistTokenPlain);
        }

        WriteConfig(cfg);
        return cfg;
    }

    // ------------------------------------------------------------------ 推送 / 拉取

    public static async Task<string> PushAsync(CloudConfig cfg, string encryptedVaultJson)
    {
        // 防御性校验：确保上传的一定是已加密的账号包，绝不上传明文。
        _ = VaultTransfer.InspectEnvelope(encryptedVaultJson);

        var detail = NormalizeProvider(cfg.Provider) switch
        {
            "webdav" => await PushWebDavAsync(cfg, encryptedVaultJson),
            "gist" => await PushGistAsync(cfg, encryptedVaultJson),
            _ => PushFolder(cfg, encryptedVaultJson),
        };

        cfg.LastPushAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        WriteConfig(cfg);
        return detail;
    }

    public static async Task<string> PullAsync(CloudConfig cfg)
    {
        var vaultJson = NormalizeProvider(cfg.Provider) switch
        {
            "webdav" => await PullWebDavAsync(cfg),
            "gist" => await PullGistAsync(cfg),
            _ => PullFolder(cfg),
        };

        _ = VaultTransfer.InspectEnvelope(vaultJson);
        cfg.LastPullAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        WriteConfig(cfg);
        return vaultJson;
    }

    // ------------------------------------------------------------------ 通道 1：云同步目录

    private static string PushFolder(CloudConfig cfg, string vaultJson)
    {
        var path = ResolveFolderVaultPath(cfg);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, vaultJson, Utf8NoBom);
        File.Move(temp, path, overwrite: true);
        return $"已加密保存到同步目录：{path}";
    }

    private static string PullFolder(CloudConfig cfg)
    {
        var path = ResolveFolderVaultPath(cfg);
        if (!File.Exists(path))
        {
            throw new InvalidOperationException("同步目录里找不到加密账号包：" + path);
        }

        return File.ReadAllText(path, Encoding.UTF8);
    }

    private static string ResolveFolderVaultPath(CloudConfig cfg)
    {
        var folder = cfg.FolderPath?.Trim();
        if (string.IsNullOrWhiteSpace(folder))
        {
            throw new InvalidOperationException("请先选择一个云盘同步目录（如 OneDrive / 坚果云本地目录）。");
        }

        var file = string.IsNullOrWhiteSpace(cfg.FileName) ? VaultTransfer.DefaultFileName : SanitizeFileName(cfg.FileName);
        return Path.Combine(folder, file);
    }

    public static string? DetectCloudSyncFolder()
    {
        foreach (var envName in new[] { "OneDriveCommercial", "OneDriveConsumer", "OneDrive" })
        {
            var dir = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                return Path.Combine(dir, "CursorAccountSwitcher");
            }
        }

        var fallback = Path.Combine(SessionShare.UserProfile, "OneDrive");
        if (Directory.Exists(fallback))
        {
            return Path.Combine(fallback, "CursorAccountSwitcher");
        }

        return null;
    }

    // ------------------------------------------------------------------ 通道 2：WebDAV

    private static async Task<string> PushWebDavAsync(CloudConfig cfg, string vaultJson)
    {
        var url = ResolveWebDavFileUrl(cfg);
        using var req = new HttpRequestMessage(HttpMethod.Put, url);
        ApplyWebDavAuth(req, cfg);
        req.Content = new StringContent(vaultJson, Utf8NoBom, "application/json");

        using var resp = await Http.SendAsync(req);
        if (!resp.IsSuccessStatusCode)
        {
            var body = await ReadShortBodyAsync(resp);
            throw new InvalidOperationException($"WebDAV 上传失败（HTTP {(int)resp.StatusCode}）：{body}");
        }

        return $"已端到端加密上传到 WebDAV（{url}）";
    }

    private static async Task<string> PullWebDavAsync(CloudConfig cfg)
    {
        var url = ResolveWebDavFileUrl(cfg);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyWebDavAuth(req, cfg);

        using var resp = await Http.SendAsync(req);
        if (!resp.IsSuccessStatusCode)
        {
            var body = await ReadShortBodyAsync(resp);
            throw new InvalidOperationException($"WebDAV 下载失败（HTTP {(int)resp.StatusCode}）：{body}");
        }

        return await resp.Content.ReadAsStringAsync();
    }

    private static string ResolveWebDavFileUrl(CloudConfig cfg)
    {
        var url = cfg.WebDavUrl?.Trim() ?? "";
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("请填写有效的 WebDAV 地址（以 https:// 开头）。");
        }

        if (url.EndsWith('/'))
        {
            var file = string.IsNullOrWhiteSpace(cfg.FileName) ? VaultTransfer.DefaultFileName : SanitizeFileName(cfg.FileName);
            url += Uri.EscapeDataString(file);
        }

        return url;
    }

    private static void ApplyWebDavAuth(HttpRequestMessage req, CloudConfig cfg)
    {
        var password = UnprotectString(cfg.WebDavPasswordProtected);
        if (!string.IsNullOrWhiteSpace(cfg.WebDavUser) || !string.IsNullOrWhiteSpace(password))
        {
            var pair = $"{cfg.WebDavUser}:{password}";
            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(pair));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", b64);
        }
    }

    // ------------------------------------------------------------------ 通道 3：GitHub 私有 Gist

    private static async Task<string> PushGistAsync(CloudConfig cfg, string vaultJson)
    {
        var token = RequireGistToken(cfg);
        var fileName = string.IsNullOrWhiteSpace(cfg.FileName) ? VaultTransfer.DefaultFileName : SanitizeFileName(cfg.FileName);

        var gistId = cfg.GistId?.Trim();
        if (string.IsNullOrWhiteSpace(gistId))
        {
            gistId = await DiscoverGistIdAsync(token, fileName);
        }

        var payload = new JsonObject
        {
            ["description"] = GistDescription,
            ["public"] = false,
            ["files"] = new JsonObject
            {
                [fileName] = new JsonObject { ["content"] = vaultJson },
            },
        };

        var method = string.IsNullOrWhiteSpace(gistId) ? HttpMethod.Post : HttpMethod.Patch;
        var endpoint = string.IsNullOrWhiteSpace(gistId)
            ? "https://api.github.com/gists"
            : $"https://api.github.com/gists/{Uri.EscapeDataString(gistId)}";

        using var req = new HttpRequestMessage(method, endpoint);
        ApplyGitHubHeaders(req, token);
        req.Content = new StringContent(payload.ToJsonString(JsonOpts), Utf8NoBom, "application/json");

        using var resp = await Http.SendAsync(req);
        var respText = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub Gist 上传失败（HTTP {(int)resp.StatusCode}）：{TrimSnippet(respText)}");
        }

        try
        {
            var node = JsonNode.Parse(respText);
            var id = node?["id"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(id))
            {
                cfg.GistId = id!;
            }
        }
        catch
        {
        }

        return $"已端到端加密同步到 GitHub 私有 Gist（ID: {cfg.GistId}）";
    }

    private static async Task<string> PullGistAsync(CloudConfig cfg)
    {
        var token = RequireGistToken(cfg);
        var fileName = string.IsNullOrWhiteSpace(cfg.FileName) ? VaultTransfer.DefaultFileName : SanitizeFileName(cfg.FileName);

        var gistId = cfg.GistId?.Trim();
        if (string.IsNullOrWhiteSpace(gistId))
        {
            gistId = await DiscoverGistIdAsync(token, fileName);
            if (string.IsNullOrWhiteSpace(gistId))
            {
                throw new InvalidOperationException($"在你的 GitHub 私有 Gist 里没找到 {fileName}，请先在原设备推送一次，或手动填入 Gist ID。");
            }

            cfg.GistId = gistId!;
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/gists/{Uri.EscapeDataString(gistId!)}");
        ApplyGitHubHeaders(req, token);

        using var resp = await Http.SendAsync(req);
        var respText = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub Gist 拉取失败（HTTP {(int)resp.StatusCode}）：{TrimSnippet(respText)}");
        }

        var root = JsonNode.Parse(respText) as JsonObject
                   ?? throw new InvalidOperationException("Gist 响应解析失败。");
        var files = root["files"] as JsonObject
                    ?? throw new InvalidOperationException("该 Gist 里没有任何文件。");

        JsonObject? fileObj = files[fileName] as JsonObject;
        if (fileObj is null)
        {
            foreach (var kv in files)
            {
                if (kv.Key.EndsWith(".casvault.json", StringComparison.OrdinalIgnoreCase) && kv.Value is JsonObject fo)
                {
                    fileObj = fo;
                    break;
                }
            }
        }

        if (fileObj is null)
        {
            throw new InvalidOperationException($"Gist 中找不到加密账号包文件（{fileName}）。");
        }

        var truncated = fileObj["truncated"]?.GetValue<bool>() ?? false;
        if (truncated && fileObj["raw_url"]?.GetValue<string>() is { Length: > 0 } rawUrl)
        {
            using var rawReq = new HttpRequestMessage(HttpMethod.Get, rawUrl);
            ApplyGitHubHeaders(rawReq, token);
            using var rawResp = await Http.SendAsync(rawReq);
            if (!rawResp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"下载完整 Gist 文件失败（HTTP {(int)rawResp.StatusCode}）。");
            }

            return await rawResp.Content.ReadAsStringAsync();
        }

        var content = fileObj["content"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new InvalidOperationException("Gist 文件内容为空。");
        }

        return content;
    }

    private static async Task<string?> DiscoverGistIdAsync(string token, string fileName)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/gists?per_page=50");
            ApplyGitHubHeaders(req, token);
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;

            var arr = JsonNode.Parse(await resp.Content.ReadAsStringAsync()) as JsonArray;
            if (arr is null) return null;

            foreach (var item in arr)
            {
                if (item is not JsonObject g) continue;
                if (g["files"] is JsonObject files && files[fileName] is not null)
                {
                    return g["id"]?.GetValue<string>();
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static string RequireGistToken(CloudConfig cfg)
    {
        var token = UnprotectString(cfg.GistTokenProtected);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("请先填写 GitHub Personal Access Token（仅需勾选 gist 权限）。");
        }

        return token;
    }

    private static void ApplyGitHubHeaders(HttpRequestMessage req, string token)
    {
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.UserAgent.ParseAdd("CursorAccountSwitcher/1.4");
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    // ------------------------------------------------------------------ 辅助

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler { UseProxy = true };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
    }

    private static string NormalizeProvider(string? p) => p?.Trim().ToLowerInvariant() switch
    {
        "webdav" => "webdav",
        "gist" => "gist",
        _ => "folder",
    };

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        if (string.IsNullOrWhiteSpace(clean)) return VaultTransfer.DefaultFileName;
        if (!clean.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) clean += ".json";
        return clean;
    }

    private static string ProtectString(string plain)
    {
        var bytes = Dpapi.Protect(Utf8NoBom.GetBytes(plain));
        return Convert.ToBase64String(bytes);
    }

    private static string UnprotectString(string? protectedB64)
    {
        if (string.IsNullOrWhiteSpace(protectedB64)) return "";
        try
        {
            var cipher = Convert.FromBase64String(protectedB64);
            var plain = Dpapi.Unprotect(cipher);
            return plain is null ? "" : Utf8NoBom.GetString(plain);
        }
        catch
        {
            return "";
        }
    }

    private static void WriteConfig(CloudConfig cfg)
    {
        Directory.CreateDirectory(AppPrefs.RootDir);
        var temp = ConfigPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(cfg, JsonOpts), Utf8NoBom);
        File.Move(temp, ConfigPath, overwrite: true);
    }

    private static async Task<string> ReadShortBodyAsync(HttpResponseMessage resp)
    {
        try { return TrimSnippet(await resp.Content.ReadAsStringAsync()); }
        catch { return resp.ReasonPhrase ?? ""; }
    }

    private static string TrimSnippet(string text)
    {
        var clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length > 140 ? clean[..140] + "…" : clean;
    }
}
