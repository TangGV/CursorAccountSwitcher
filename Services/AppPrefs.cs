using System.IO;
using System.Text.Json;

namespace CursorAccountSwitcher.Services;

/// <summary>应用自身的配置目录与持久化偏好。</summary>
public sealed class AppPrefs
{
    /// <summary>配置格式版本。用于把旧版本的默认值迁移到新默认值。</summary>
    private const int CurrentSchema = 5;

    /// <summary>切换器自己的配置根目录。</summary>
    public static string RootDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "CursorAccountSwitcher");

    /// <summary>新建账号档案的默认数据目录。</summary>
    public static string DefaultProfilesDir { get; } = Path.Combine(RootDir, "profiles");

    private static string PrefsFile => Path.Combine(RootDir, "prefs.json");

    /// <summary>配置格式版本；0 表示旧版本文件（旧文件里没有这个字段）。</summary>
    public int SchemaVersion { get; set; }

    /// <summary>启动非主账号前，把主账号的设置/快捷键/代码片段同步过去。</summary>
    public bool SyncSettingsFromMain { get; set; } = true;

    /// <summary>启动前把主账号的最近项目、终端历史等会话类 UI 状态同步过去。</summary>
    public bool SyncSessionFromMain { get; set; } = true;

    /// <summary>启动非主账号前，把主账号的 MCP / Skills / 规则同步到 Codex 与 Antigravity 副账号（哈希保护，不碰授权）。</summary>
    public bool SyncToolConfigsFromMain { get; set; } = true;

    /// <summary>点击关闭按钮时最小化到系统托盘，保持后台项目监听与离线用量记录运行。</summary>
    public bool MinimizeToTray { get; set; } = true;

    /// <summary>注册全局热键 Ctrl+Alt+Space 随时呼出或隐藏切换器。</summary>
    public bool GlobalHotkeyEnabled { get; set; } = true;

    /// <summary>记住窗口尺寸与位置。</summary>
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }

    /// <summary>
    /// Antigravity：让所有副账号与主账号共用同一份会话目录（conversations / brain）。
    ///
    /// 默认关。开启后副账号的会话目录变成 junction，指向主账号的 .gemini\antigravity 下同名目录，
    /// 会话索引由每个实例自己盯目录对账，不需要合并。窗口、登录、权限、额度仍然各自独立。
    /// </summary>
    public bool ShareAntigravitySessions { get; set; }

    /// <summary>
    /// Codex：所有副账号与主账号共用同一份会话（sessions / archived_sessions / 会话库 / 写锁）。
    /// 默认关。登录、config.toml、窗口偏好仍然各自独立，额度跟着登录走。
    /// </summary>
    public bool ShareCodexSessions { get; set; }

    /// <summary>
    /// 用编辑器窗口（--classic）启动，而不是 Agent 面板（--glass）。
    ///
    /// 默认 false：Cursor 3.x 的 Agent 面板是对话优先界面，启动即可开始和 Agent 对话。
    /// 打开这个开关则退回传统 VS Code 编辑器布局。
    /// </summary>
    public bool UseClassicWindow { get; set; }

    /// <summary>启动前自动刷新登录信息。</summary>
    public bool RefreshOnLaunch { get; set; } = true;

    /// <summary>界面当前选中的应用：cursor 或 antigravity。</summary>
    public string ActiveApp { get; set; } = "cursor";

    /// <summary>界面主题：dark（深色）或 light（亮色）。</summary>
    public string Theme { get; set; } = "dark";

    public static AppPrefs Load()
    {
        try
        {
            if (File.Exists(PrefsFile))
            {
                var json = File.ReadAllText(PrefsFile);
                var loaded = JsonSerializer.Deserialize<AppPrefs>(json);
                if (loaded is not null)
                {
                    return Migrate(loaded);
                }
            }
        }
        catch
        {
            // 配置坏了就用默认值，不阻塞启动。
        }

        return new AppPrefs();
    }

    /// <summary>
    /// 旧版本（SchemaVersion 0）把「用编辑器窗口」写成了默认 true，
    /// 那时候是因为 glass 模式在旧版 Cursor 上有卡死问题。
    /// 新版默认改用 Agent 面板，这里把它纠正过来一次。
    ///
    /// Schema 3 新增 Antigravity 会话共享、Schema 4 新增 Codex 会话共享，都默认关，不需要迁移已有数据。
    /// </summary>
    private static AppPrefs Migrate(AppPrefs loaded)
    {
        if (loaded.SchemaVersion < 2)
        {
            loaded.UseClassicWindow = false;
            loaded.Save();
        }

        return loaded;
    }

    public void Save()
    {
        try
        {
            SchemaVersion = CurrentSchema;
            Directory.CreateDirectory(RootDir);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(PrefsFile, json);
        }
        catch
        {
            // 忽略写入失败。
        }
    }
}
