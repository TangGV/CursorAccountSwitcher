using System.Text.Json.Serialization;

namespace CursorAccountSwitcher.Models;

/// <summary>
/// 一个账号档案。Main 使用默认数据目录，其余各自使用独立数据目录。
///
/// 运行状态不放在这里：它由 <c>RuntimeSnapshot</c> 每次查询得到，
/// 界面上要展示的字段统一在 UiBridge 里组装成 DTO。
/// </summary>
public sealed class AccountProfile
{
    /// <summary>稳定的内部标识，用于定位注册表记录与快捷方式。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>显示名，例如「公司号」「个人号」。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>该档案的数据目录绝对路径。Main 为 %APPDATA%\Cursor。</summary>
    public string DataDir { get; set; } = string.Empty;

    /// <summary>是否为主档案（默认安装那一个，数据目录不可更改）。</summary>
    public bool IsMain { get; set; }

    /// <summary>这个档案属于哪个应用。旧数据没有该字段时视为 Cursor。</summary>
    [JsonConverter(typeof(AppKindJsonConverter))]
    public AppKind App { get; set; } = AppKind.Cursor;

    /// <summary>
    /// Antigravity 副账号的独立用户目录。对话和登录文件放在该目录的 .gemini 下。
    /// 主账号和 Cursor 为空，表示沿用真实用户目录。
    /// </summary>
    public string? HomeDir { get; set; }

    /// <summary>上次从该数据目录读到的登录邮箱，仅作展示与判断是否已登录。</summary>
    public string? CachedEmail { get; set; }

    /// <summary>
    /// 上次同步写入该账号设置文件的哈希（文件名 -> SHA256）。
    /// 用于判断用户在另一个账号里有没有自己改过设置，避免被主账号覆盖。
    /// </summary>
    public Dictionary<string, string> SyncedHashes { get; set; } = new();

    /// <summary>订阅类型（free / pro / ultra 等），仅作展示。</summary>
    public string? Membership { get; set; }

    /// <summary>是否置顶到同应用分组前排。</summary>
    public bool Pinned { get; set; }

    /// <summary>用户自定义简短备注/标签（例如「主力 Ultra」「备用号」）。</summary>
    public string? Note { get; set; }

    /// <summary>同应用内的自定义排序号（越小越靠前）。</summary>
    public int SortOrder { get; set; }

    [JsonIgnore]
    public string DisplayEmail => string.IsNullOrWhiteSpace(CachedEmail) ? "尚未登录" : CachedEmail!;

    [JsonIgnore]
    public bool HasLogin => !string.IsNullOrWhiteSpace(CachedEmail);

    [JsonIgnore]
    public string MembershipText =>
        HasLogin && !string.IsNullOrWhiteSpace(Membership) ? Membership!.ToUpperInvariant() : "";
}
