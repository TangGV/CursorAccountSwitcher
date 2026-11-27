# Cursor 账号切换器

给 Cursor 每个账号开一个独立实例，同时在线、互不干扰。界面用 WebView2 渲染，启动默认直达 **Agent 面板**。

![界面](assets/icon-preview.png)

## 它解决什么

Cursor 默认只记一个登录态。想同时用「公司号」和「个人号」，切来切去既丢上下文又得反复登录。

这个工具给每个账号分配独立的 `--user-data-dir`，各自保存登录状态、聊天记录、设置；主账号仍然用 Cursor 自带的默认目录，不受影响。

## 功能

| 功能 | 说明 |
|---|---|
| 多实例并行 | 每个账号一个独立数据目录，可同时运行 |
| 状态识别 | 从 `state.vscdb` / `auth.json` 读邮箱与订阅类型，实时显示运行状态 |
| 打开 / 重启 / 关闭 | 账号在跑时卡片上直接给出三个按钮：打开窗口、重启实例、关闭进程 |
| 后台态识别 | 关窗口只是隐藏到托盘时显示「已在后台」，不再误报成运行中 |
| 通知归属 | 系统通知不区分实例，切换器自己判断每条通知属于哪个账号，卡片上直接跳到正确窗口 |
| Agent 面板启动 | 默认 `--glass`，启动即进入对话界面；可切换成编辑器窗口 |
| 设置同步 | 把主账号的 `settings.json` / 快捷键 / 片段复制到其他账号，哈希保护防止覆盖你自己的改动 |
| 会话同步 | Cursor 支持启动前白名单填充，以及离线点击按会话挑选同步（含关联上下文块与界面状态合并去重），**绝不触碰 `cursorAuth/*` 凭证** |
| 版本选择 | 多份 Cursor 安装时自动选版本最高的那份启动 |
| 打开项目 | 指定用某个账号的实例打开某个文件夹 |
| 共享与点击同步 | Antigravity / Codex 支持实时共享会话（Antigravity 项目清单后台实时监听同步），也支持任意账号间点击增量同步会话 |
| 离线用量与限额 | 纯离线解析本地会话数据（零网络请求）：Codex 显示本地限额剩余 % 与 Token 消耗，Antigravity 显示本地 Token 消耗，支持「用量总览」排行与导出 CSV |
| 一键换号与智选 | 卡片菜单「切换到这个账号」及 Codex「切最充裕号」（按离线余量自动挑选），分组与运行中视图支持「全部关闭」 |
| 配置与技能同步 | Cursor 同步 `settings.json` 等，Codex / Antigravity 同步 `AGENTS.md` / `skills/` / `rules/` / MCP 配置（哈希保护，绝不碰授权） |
| 桌面常驻与管理 | 系统托盘常驻、托盘快捷切号、二次启动唤起窗口、全局热键（`Ctrl+Alt+Space`）、开机自启、窗口几何记忆、置顶/备注/排序与安全清缓存 |
| 云端加密免登录 | 支持单账号导出及整包 AES-256-GCM 端到端加密同步（云盘同步目录 / WebDAV / GitHub 私有 Gist / 本地文件），第二台设备一键拉取并自动建档免登录还原 |

## 安装

需要 [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) 和 [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)（Win11 已内置）。

```powershell
git clone <this-repo>
cd CursorAccountSwitcher
dotnet build
dotnet run
```

打包成可直接分发的版本：

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -o dist
```

`dist\CursorAccountSwitcher.exe` 即可运行。

## 使用

1. 打开后会自动列出主账号（Cursor 默认数据目录）
2. 点「添加账号」→ 起个名字 → 立即启动
3. 在新窗口里点右上角头像 → Sign In 登录第二个账号
4. 之后两个账号可以同时开着，卡片上的「打开」把窗口提到前台，「重启」关掉再重新启动，「关闭」结束这个账号的进程

> 关闭窗口不等于退出：Electron 应用（Cursor / Antigravity / Codex）点窗口右上角的关闭通常只是隐藏到托盘，进程会继续活着。所以卡片会显示「已在后台 · 窗口已关闭」，这时用「打开」可以把窗口重新显示出来，用「关闭」才会真正结束进程。

数据目录在 `%APPDATA%\CursorAccountSwitcher\profiles\<id>`，每个账号独立。移除账号时可以选择是否连数据一起删。

## 关于 Agent 面板

Cursor 3.x 有两种窗口形态：

- `--glass` → **Agent 面板**（对话优先，启动直接能和 Agent 说话）
- `--classic` → 传统编辑器窗口（VS Code 布局）

切换器默认用 Agent 面板。底部「编辑器模式」开关可以改回传统布局，改完下次启动生效。

## 数据安全

- 凭证只读不写：`StateDbReader` 用 `SqliteOpenMode.ReadOnly` 打开数据库
- 同步白名单：`SessionSync` 只同步 7 个纯 UI 状态键，另有防御性检查拦截含 `auth0` / `oauth2` / `cursorAuth` 的键
- 设置同步有哈希记录：目标账号里被你自己改过的文件会被跳过，不会被主账号版本覆盖
- 启动参数只有 `--user-data-dir` 和窗口模式标志，没有 `--reset` 之类的破坏性开关

## 已知情况

**机器上装了多份 Cursor 时**，早期版本会按「第一个找到的」选 exe，可能选中迁移到其它盘的旧安装。旧版客户端连 `agentn.api5.cursor.sh` 会持续 `Premature close` / TLS 中断，表现为发消息一直失败。

现在 `CursorLocator` 会收集所有安装、按 `ProductVersion` 取最高，副标题里也会提示「另检测到 X，已忽略」。确认选对了再启动。

## 结构

```
UiBridge.cs / UiBridge.Extras.cs  WebView2 与本地服务之间的 JSON 桥
assets/ui/                  index.html / app.css / app.js / features.js —— 全部界面
Services/
  DesktopIntegration.cs     系统托盘图标、右键快捷菜单与全局热键（Ctrl+Alt+Space）
  SingleInstanceBridge.cs   单实例命名事件唤起（二次启动直接拉起已有窗口）
  AutoStartService.cs       Windows 开机自启（HKCU\...\Run）
  CursorLocator.cs          定位 Cursor 安装，多版本时选最新
  AntigravityLocator.cs     定位 Antigravity 2.x（Antigravity.exe）
  CodexLocator.cs           定位 Codex 桌面版（商店版 ChatGPT.exe）
  CursorProcesses.cs        枚举进程、解析 --user-data-dir、判断归属
  NativeWindows.cs          枚举顶层窗口（隐藏到托盘的也能找到）、显示窗口、WM_CLOSE
  RuntimeSnapshot.cs        一次查完进程表与窗口表，供所有账号复用
  InstanceService.cs        启动实例
  WindowActivator.cs        Win32 窗口前置
  StateDbReader.cs          只读 state.vscdb 取 Cursor 登录信息、按文本反查会话
  CursorAuthStore.cs        读写 state.vscdb 里的 cursorAuth/*（还原登录用）
  CursorSafeStorage.cs      Chromium safe storage：解/装 Cursor 的 token
  Dpapi.cs                  DPAPI 保护 / 解保护（safe storage 密钥与云通道凭据）
  WindowsCredential.cs      Windows 凭据管理器的 Generic 凭据读写
  LoginTransfer.cs          单账号登录信息导出 / 还原
  VaultTransfer.cs          端到端 AES-256-GCM 整包账号加密导出与二处免登录还原
  CloudVaultSync.cs         三通道云端密文同步（云盘同步目录 / WebDAV / GitHub 私有 Gist）
  AntigravityLoginReader.cs 读 app_storage.json 取 Antigravity 登录名
  CodexLoginReader.cs       解析 auth.json 取 Codex 邮箱、套餐与 account_id
  NotificationFeed.cs       读 Windows 通知库，取最近的应用通知
  NotificationAttribution.cs 判断通知属于哪个账号（会话标题 / 活跃时间）
  SettingsSync.cs           Cursor 设置文件同步（哈希保护）
  ToolConfigSync.cs         Codex / Antigravity 的 MCP、Skills 与规则同步（哈希保护）
  SessionSync.cs            Cursor UI 状态同步（白名单 + JSON 列表合并去重）
  CursorConversationSync.cs Cursor 离线按会话冷同步（索引范围扫描 + agentKv Blob DAG 提取）
  ShareLinks.cs             会话共享的公共部分：junction 建 / 拆、备份还原、状态
  SessionShare.cs           Antigravity 会话目录共享（开启前自动并入原有会话）
  AntigravitySessionSync.cs Antigravity 点击增量同步与 *.bak-* 备份合并
  ProjectMirror.cs          Antigravity 项目清单同步（主→副镜像、副→主上传、剥授权）
  ProjectMirrorWatcher.cs   Antigravity 项目清单实时监听（FileSystemWatcher 防抖双向同步）
  CodexShare.cs             Codex 会话共享（sessions junction + CODEX_SQLITE_HOME + 信任同步）
  CodexThreadMerge.cs       Codex 会话增量合并（开启共享前自动合并 + 任意账号点击同步）
  LocalUsageModels.cs       纯离线本地额度与 Token 消耗数据模型
  LocalUsageLedger.cs       纯离线本地分析引擎（Codex rollout/SQLite + Antigravity steps.metadata，零网络请求）
  StorageManager.cs         多账号磁盘体积分析与安全缓存清理（跳过 junction）
  ProfileStore.cs           账号档案 JSON 持久化
  AppPrefs.cs               应用偏好
  AppCatalog.cs             三个应用的路径、进程名与隔离参数
Models/AccountProfile.cs    账号档案模型
Models/AppKind.cs           应用枚举与 JSON 转换
```

## 导出 / 还原登录信息

卡片菜单里的「导出登录信息…」和「还原登录信息…」负责把某个账号的登录态搬到另一台机器。
三个应用的登录位置互不相同，而且都带本机绑定，所以不能整目录拷贝——导出时统一解成明文，
还原时再用目标机的密钥重新加密：

| 应用 | 本机存放 | 跨机处理 |
|---|---|---|
| Cursor | `state.vscdb` 里的 `cursorAuth/*`，token 用该数据目录 `Local State` 的 Chromium safe storage 密钥加密（密钥由 DPAPI 保护） | 导出时解开，还原时用目标账号自己的密钥重新加密；目标目录没有密钥就新建一条 |
| Antigravity | 主账号在 Windows 凭据管理器 `gemini:antigravity`；副账号在 `<沙箱>\home\.gemini\jetski-standalone-oauth-token` | 两边都是 JSON 明文，直接搬运；主账号写回凭据管理器，副账号写回文件 |
| Codex | `CODEX_HOME\auth.json` | 本身就是明文 JSON，直接搬运 |

导出文件是带表头的 JSON（`format` / `app` / `email` / `exportedAt` / `payload`）。
导出时可以设密码，用的是 PBKDF2-SHA256（21 万次）派生 + AES-GCM 加密；留空则明文保存。
还原时先读表头确认是哪个应用、哪个邮箱，应用不匹配会直接拒绝。

几条限制：

- **必须先关掉目标账号的实例**。运行中的进程会改写 `state.vscdb` 和 token 文件，边跑边写等于白写。
- 导出只读，运行中也能导；但运行实例可能正在续期 token，必要时重导一次。
- 同一个 refresh token 两地同时在线时，Google / OpenAI 侧可能因并发刷新互相踢掉，建议原机先退出登录。
- `Local State` 的密钥解不开时（由其它 Windows 用户或其它机器创建）会直接报错，不会覆盖已有数据。

## Antigravity 多账号

副账号启动时同时做三件事：窗口数据用独立的 `--user-data-dir`、用户目录指向该账号的沙箱
（对话和登录落在 `<沙箱>\.gemini`）、进程环境里带 `SSH_CONNECTION`，让语言服务把 token
写成该目录下的文件，而不是机器上共享的那条 `gemini:antigravity` 凭据。主账号不改环境，
继续用现有登录。旧版 VS Code 的「Antigravity IDE」与 2.x 独立版路径不同，本工具只支持后者。

### 同步会话、共享会话、项目镜像

这三个开关常被混为一谈，管的是三份不同的数据：

| 开关 / 动作 | 管什么 | 数据形态 | 适用 |
|---|---|---|---|
| 同步设置 | `settings.json` / `keybindings.json` / `tasks.json` / `argv.json` / `snippets` | 启动前复制，哈希保护（目标被改过就跳过） | Cursor |
| 同步会话（开关） | `state.vscdb` 里 7 个白名单 UI 状态键（最近项目、终端历史、MCP 快照…） | 启动前复制，目标非空则跳过 | Cursor |
| 点击同步会话 | 挑选具体会话（`composerHeaders` + `cursorDiskKV` + 关联 `agentKv:blob`）及白名单 UI 状态合并去重 | 目标实例关闭时按需离线搬运，绝不触碰 `cursorAuth/*` | Cursor |
| 共享会话 | Antigravity 的 `conversations` / `brain` / `annotations` | junction 指向主账号同一份目录，实时双向（开启前先并入原有会话） | Antigravity |
| 项目同步 | Antigravity 的 `.gemini\config\projects\*.json` | 主↔副双向镜像，剥掉授权；支持切换器后台实时监听 + 一键「立即同步」 | Antigravity |
| 点击同步会话 | 未共享账号间按 UUID 增量复制会话并同步项目；已共享账号一键对账项目并补并 `*.bak-*` | 只增不改，SQLite 在线快照 + 原子写 | Antigravity |
| 共享会话 | Codex 的 `sessions` / `archived_sessions` / `thread-writer-locks` + 会话库 | junction + `CODEX_SQLITE_HOME` 指向主账号 | Codex |
| 点击同步会话 | 未共享账号间增量合并 rollout 与 SQLite 线程表 + 补充工作区信任 | 复用 `CodexThreadMerge`，目标关闭时按需合并 | Codex |

**共享会话不共享项目。** 会话数据在 `~/.gemini/antigravity`，项目定义在 `~/.gemini/config/projects`，
是两棵独立的树。只挂 `conversations` 会造成一种错位：侧边栏有项目分组（名字来自共享的会话索引
`conversation_summaries.db` 的 `project` 列），但「No Project」下拉里一个项目都选不到
（它读的是本账号自己的 `config\projects` 目录）。

项目镜像补的就是这个缺口：

- 只复制身份字段 `id` / `name` / `projectResources`，**剥掉 `permissionGrants`** ——
  否则 B 账号会继承 A 账号批准过的命令。
- 跳过 `outside-of-project`、`default-cli-project` 和带 `sidecar` 的伪项目：它们没有文件夹，
  在选择器里本来也不可选。
- 账本 `projects-mirror.json` 记在每个账号的沙箱根下（文件名 → SHA256）。
  目标文件被本账号改过（改名、换文件夹）就保留本账号版本，撤销时也不删。
- 本账号已有指向同一文件夹的项目时不再复制一份。
- 写入走临时文件 + 替换，避免 watcher 读到半个 json。
- 只能在实例没运行时做；`Enable` 建完链接会顺带同步，之后**每次启动前**都会增量同步一次
  （`SessionShare.SyncProjects`）：主账号新增 / 改动的项目补过来，主账号删掉的项目
  （本账号没改过的那份）跟着删。
- 副账号里新建的项目会上传到主账号（同样剥授权），再由主账号分发给其他共享账号；
  主账号已有同 id 或同文件夹的项目时不上传。

**选择器里只看到 3 个项目是正常的。** 「Recent」只列最近活跃的 3 个项目；完整列表在
「This Computer」子菜单里，超过 6 个项目时还会出现搜索框。实测 `ReadProjects` 能返回所有镜像项目，
`permissionGrants.v2Migrated` 缺失也不影响读取。

## Codex 多账号

Codex 桌面版由 Microsoft Store 分发。副账号启动时同时设置 `CODEX_HOME`（登录、会话、配置）
和 `--user-data-dir`（窗口数据），两者都指向该账号自己的目录。主账号继续用 `~\.codex`。

> 早期版本以为商店版忽略 `--user-data-dir`、命令行里不带数据目录，于是靠「启动时记下新出现的
> PID」来猜归属。实测 26.1111+ 的主进程命令行明确带 `--user-data-dir=<CODEX_HOME>`，
> 所以现在和 Cursor / Antigravity 用同一套命令行归属判断，异常退出也不会留下导致卡片卡住的假记录。

**Codex 不响应 WM_CLOSE**。实测隐藏态、显示态、`taskkill` 不带 `/F`、向所有顶层窗口发 WM_CLOSE
都没能让它退出——它把关闭一律当成「隐藏到托盘」。所以「关闭」对 Codex 是结束进程树
（它是对话应用，没有未保存文件，代价可接受），对话框里也会明说。Cursor / Antigravity 是
VS Code，窗口可见时 WM_CLOSE 会正常退出（实测 2 秒内），有未保存内容会弹提示；窗口隐藏时
会先叫出来再关，避免看不到保存提示。

卡片状态按窗口可见性区分：进程在但窗口不可见时显示「已在后台 · 窗口已关闭」，圆点变黄，
这时「打开」能把窗口重新叫出来。

### Codex 共享会话

Codex 的会话分两部分：`CODEX_HOME\sessions` 下的 rollout 文件，和 `state_5.sqlite` 等会话库
（位置由 `CODEX_SQLITE_HOME` / 顶层 `sqlite_home` 决定，默认就是 `CODEX_HOME`）。
只改会话库位置不够——`thread/list` 会过滤掉 rollout 路径不在本账号 `CODEX_HOME\sessions` 下的会话，
列表是空的。所以共享同时做两件事：

- `sessions` / `archived_sessions` / `thread-writer-locks` 建 junction 指向主账号；
- 启动时带 `CODEX_SQLITE_HOME=<主账号会话库目录>`。

`auth.json`、`config.toml`、`.codex-global-state.*` 不共享，登录和额度各自独立。

开启前会把副账号已有的会话并入主账号（`CodexThreadMerge`）：rollout 文件复制过去（同名跳过），
`threads` / `thread_turns` / `thread_items` / `thread_goals` 等表按 id 增量插入，rollout 路径改写到
主账号目录，项目按根目录合并。原目录改名成 `*.bak-时间戳` 保留。撤销共享时还原备份；共享期间新建
的会话留在主账号。

主账号 `config.toml` 里 `trust_level = "trusted"` 的工作区，每次启动副账号前都会补进副账号的
`config.toml`，免得切过去打开同一个会话又要重新确认信任。

## 一键换号

卡片菜单「切换到这个账号」在同一应用有其它账号运行时出现：先关掉那些账号（Codex 结束进程树，
Antigravity 发 WM_CLOSE 等它退出），再启动或叫出这一个。配合共享会话，额度用完时一键换号，
侧边栏还是那批会话，打开就能接着聊。同一个会话不要在两个账号里同时开着。

## 通知与多实例

**系统通知点不进正确的账号**，这是应用本身的限制，不是切换器的 bug：

```
Windows 通知库里的处理器
  handler 174  AUMID = Anysphere.Cursor      ← 所有 Cursor 实例共用同一个
HKCU\Software\Classes\CLSID\{E058B543-…}
  = "Electron Notification Activator"
  LocalServer32 = C:\Program Files\Cursor\Cursor.exe   ← 不带任何参数
```

点击 toast 时 Windows 按 AUMID 找到这个 COM 激活器，用**不带参数**的 exe 去激活，
于是必然打开默认数据目录那个实例（也就是主账号）。AUMID 由应用内部硬编码，外部改不了；
改注册表会劫持 `cursor://` 协议、影响整台机器上所有通知，所以不做。

切换器的做法是自己记归属：读 Windows 通知库里最近 24 小时的通知，判断每条属于哪个账号，
在对应卡片上显示「最近通知」一行。点这一行会跳到正确的窗口，不需要经过系统 toast。

归属判断有两条依据：

| 依据 | 适用 | 说明 |
|---|---|---|
| 会话标题反查 | Cursor | 通知正文第一行是会话名，在哪个账号的 `state.vscdb` 里找得到就属于谁 |
| 活跃时间 | Antigravity / Codex / 标题未落库 | 比较各账号数据目录的最近写入时间与通知到达时间 |

判断不出来时**不显示通知行**，而不是猜一个账号——指错比不指更糟。Antigravity 的会话名
不落盘（正文也只有固定文案），所以它主要靠活跃时间；超过 30 分钟的通知不再按时间判断，
因为那时的活跃状态说明不了现在。

## License

MIT
