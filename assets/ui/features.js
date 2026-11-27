// ---------------------------------------------------------------- 扩展模块
// 负责：置顶/备注/排序、智能切最充裕 Codex、全部关闭、偏好设置弹窗、
// 以及左侧「用量总览」「空间清理」「云端免登」三个工具页。

(() => {
  // ---------------------------------------------------------------- 账号管理动作
  async function togglePin(account) {
    if (!account) return;
    await run('togglePin', async () => {
      const res = await host('togglePin', { id: account.id });
      if (res && res.message) toast(res.message);
      await refresh(false);
    });
  }

  async function setNote(account) {
    if (!account) return;
    const r = await showModal({
      title: `设置「${account.name}」的备注 / 标签`,
      desc: '显示在卡片邮箱下方，也支持在顶部搜索框按备注筛选。留空则清除。',
      value: account.note || '',
      placeholder: '例如：主力 Ultra / 备用号 / 月底重置',
      okText: '保存',
      allowEmpty: true,
    });
    if (!r) return;
    await run('setNote', async () => {
      const res = await host('setNote', { id: account.id, note: r.text });
      if (res && res.message) toast(res.message);
      await refresh(false);
    });
  }

  async function moveAccount(account, dir) {
    if (!account) return;
    await run('moveAccount', async () => {
      const res = await host('moveAccount', { id: account.id, dir });
      if (res && res.message) toast(res.message);
      await refresh(false);
    });
  }

  async function syncToolConfig(account) {
    if (!account) return;
    await run('syncToolConfig', async () => {
      const res = await host('syncToolConfig', { id: account.id });
      if (res && res.message) toast(res.message);
    });
  }

  async function switchBestCodex() {
    const best = accounts.find((a) => a.isBestCodex);
    if (!best) {
      toast('没有找到可切换的空闲已登录 Codex 账号。', true);
      return;
    }
    const r = await showModal({
      title: `自动切换到「${best.name}」？`,
      desc: `按本地离线日志估算，「${best.name}」当前剩余额度最充裕。\n会先关闭其它运行中的 Codex 实例，再启动这个账号。`,
      confirm: true,
      okText: '立即切换',
    });
    if (!r) return;
    await run('switchBestCodex', async () => {
      const res = await host('switchBestCodex');
      if (res && res.message) toast(res.message);
      await refresh(false);
    });
  }

  async function closeAll(appKey) {
    const label = appKey ? (APP_MAP[appKey]?.title || appKey) : '全部应用';
    const runningCount = accounts.filter((a) => a.isRunning && (!appKey || appKeyOf(a) === appKey)).length;
    if (runningCount === 0) {
      toast('当前没有正在运行的实例。');
      return;
    }
    const r = await showModal({
      title: `关闭${label}的 ${runningCount} 个运行实例？`,
      desc: '关闭前会自动补采一次离线 Token 用量；Cursor / Antigravity 会先尝试优雅退出，Codex 直接结束进程树。',
      confirm: true,
      okText: '全部关闭',
      dangerOk: true,
    });
    if (!r) return;
    await run('closeAll', async () => {
      const res = await host('closeAll', { app: appKey || '' });
      if (res && res.message) toast(res.message);
      await refresh(false);
    });
  }

  window.__features = {
    togglePin,
    setNote,
    moveAccount,
    syncToolConfig,
    switchBestCodex,
    closeAll,
  };

  // ---------------------------------------------------------------- 桌面与同步偏好弹窗
  async function openPrefsModal() {
    await loadSettings();
    $('prefMinimizeToTray').checked = !!settings.minimizeToTray;
    $('prefGlobalHotkey').checked = !!settings.globalHotkeyEnabled;
    $('prefAutoStart').checked = !!settings.startWithWindows;
    $('prefSyncToolConfigs').checked = !!settings.syncToolConfigs;
    $('prefHotkeyStatus').textContent = settings.globalHotkeyEnabled
      ? (settings.hotkeyActive ? '已注册全局热键 Ctrl+Alt+Space，随时呼出或隐藏窗口' : '已开启（若被其它软件占用热键可能无法触发）')
      : '已关闭全局热键';
    $('prefsModal').hidden = false;
  }

  $('btnAppPrefs').addEventListener('click', openPrefsModal);
  $('prefsOk').addEventListener('click', () => { $('prefsModal').hidden = true; });
  $('prefsCloseBtn').addEventListener('click', () => { $('prefsModal').hidden = true; });
  $('prefsModal').addEventListener('click', (e) => {
    if (e.target === $('prefsModal')) $('prefsModal').hidden = true;
  });

  $('prefMinimizeToTray').addEventListener('change', async (e) => {
    settings.minimizeToTray = e.target.checked;
    await run('setTray', () => host('setSettings', { minimizeToTray: settings.minimizeToTray }),
      settings.minimizeToTray ? '关闭窗口时将最小化到系统托盘' : '关闭窗口时将直接退出程序');
  });

  $('prefGlobalHotkey').addEventListener('change', async (e) => {
    settings.globalHotkeyEnabled = e.target.checked;
    await run('setHotkey', async () => {
      await host('setSettings', { globalHotkeyEnabled: settings.globalHotkeyEnabled });
      await loadSettings();
      $('prefHotkeyStatus').textContent = settings.globalHotkeyEnabled
        ? (settings.hotkeyActive ? '已注册全局热键 Ctrl+Alt+Space' : '已开启（注意可能与其它热键冲突）')
        : '已关闭全局热键';
    });
  });

  $('prefAutoStart').addEventListener('change', async (e) => {
    const on = e.target.checked;
    try {
      await host('setSettings', { startWithWindows: on });
      settings.startWithWindows = on;
      toast(on ? '已开启随 Windows 开机自启' : '已关闭开机自启');
    } catch (err) {
      e.target.checked = !on;
      toast(String(err.message || err), true);
    }
  });

  $('prefSyncToolConfigs').addEventListener('change', async (e) => {
    settings.syncToolConfigs = e.target.checked;
    await run('setToolSync', () => host('setSettings', { syncToolConfigs: settings.syncToolConfigs }),
      settings.syncToolConfigs ? '启动 Codex / Antigravity 副账号前将同步 MCP 与技能' : '已关闭 Codex / Antigravity 自动配置同步');
  });

  $('prefsExitApp').addEventListener('click', async () => {
    $('prefsModal').hidden = true;
    await host('exitApp');
  });

  // ---------------------------------------------------------------- 工具页总调度
  const toolCache = {
    overview: null,
    storage: null,
    cloudConfig: null,
    vaultProvider: 'folder',
    vaultExportIds: null, // null = 默认全选已登录
    vaultPreview: null,   // { vaultToken, exportedAt, machine, entries, selectedIds }
    storageIncludeBackups: false,
  };

  let lastToolTab = '';

  window.__renderToolTab = function (tab) {
    const switching = lastToolTab !== tab;
    lastToolTab = tab;

    if (tab === 'overview') {
      renderOverviewView();
      if (switching || !toolCache.overview) loadOverviewData();
    } else if (tab === 'storage') {
      renderStorageView();
      if (switching || !toolCache.storage) loadStorageData();
    } else if (tab === 'vault') {
      renderVaultView();
      if (switching || !toolCache.cloudConfig) loadCloudConfigData();
    }
  };

  // ================================================================ 1. 离线用量总览
  async function loadOverviewData() {
    try {
      toolCache.overview = await host('getUsageOverview');
      if (activeTab === 'overview') renderOverviewView();
    } catch (err) {
      toast('读取用量总览失败：' + (err.message || err), true);
    }
  }

  function renderOverviewView() {
    const list = $('list');
    const data = toolCache.overview;
    if (!data) {
      list.innerHTML = '<div class="tool-page"><div class="panel-card"><div class="sync-empty">正在离线汇总本地 Codex 与 Antigravity 用量数据…</div></div></div>';
      return;
    }

    const days = Array.isArray(data.dailyTrend) ? data.dailyTrend : [];
    const maxDay = Math.max(1, ...days.map((d) => Number(d.total || 0)));
    const todayIso = days[0]?.date;

    const trendRows = days.map((d) => {
      const pct = d.total > 0 ? Math.max(2, Math.round((d.total / maxDay) * 100)) : 0;
      const shortDate = String(d.date || '').slice(5);
      const lbl = d.date === todayIso ? `${shortDate} 今天` : shortDate;
      const tip = `Codex ${formatTokens(d.codex)} · Antigravity ${formatTokens(d.antigravity)}`;
      return `
        <div class="usage-day-row" title="${escapeHtml(tip)}">
          <span class="usage-day-lbl">${escapeHtml(lbl)}</span>
          <span class="usage-day-bar"><span class="usage-day-fill" style="width:${pct}%"></span></span>
          <span class="usage-day-val">${escapeHtml(formatTokens(d.total))}</span>
        </div>`;
    }).join('');

    const board = Array.isArray(data.leaderboard) ? data.leaderboard : [];
    const maxBoard = Math.max(1, ...board.map((x) => Number(x.weekTokens || x.allTimeTokens || 0)));

    const leaderRows = board.length
      ? board.map((item) => {
          const valForBar = item.weekTokens > 0 ? item.weekTokens : item.allTimeTokens;
          const pct = valForBar > 0 ? Math.max(2, Math.round((valForBar / maxBoard) * 100)) : 0;
          const qBadge = item.quota && item.quota.windows && item.quota.windows.length
            ? item.quota.windows.map((w) => {
                const tone = quotaTone(w.remainingPercent, !!w.expired);
                return `<span class="usage-pct ${tone}">${escapeHtml(w.label)} ${w.expired ? '已重置' : `剩 ${w.remainingPercent}%`}</span>`;
              }).join(' ')
            : '';
          return `
            <div class="leader-row" data-overview-id="${escapeHtml(item.id)}" title="点击查看该账号完整离线统计明细">
              <div class="leader-name">
                <span class="tag app-chip ${escapeHtml(item.app)}">${escapeHtml(item.appLabel)}</span>
                <span>${escapeHtml(item.name)}</span>
                ${item.note ? `<span class="tag default">${escapeHtml(item.note)}</span>` : ''}
                ${qBadge}
              </div>
              <div class="usage-day-bar"><div class="usage-day-fill" style="width:${pct}%"></div></div>
              <div class="leader-nums">
                <span>今日 <b>${escapeHtml(formatTokens(item.todayTokens))}</b></span>
                <span>7日 <b>${escapeHtml(formatTokens(item.weekTokens))}</b></span>
                <span>累计 <b>${escapeHtml(formatTokens(item.allTimeTokens))}</b></span>
              </div>
            </div>`;
        }).join('')
      : '<div class="sync-empty">暂无 Codex 或 Antigravity 的离线统计记录。</div>';

    list.innerHTML = `
      <div class="tool-page">
        <div class="panel-card">
          <div class="panel-head">
            <div>
              <h3>全账号纯离线汇总</h3>
              <p class="panel-sub">汇总本地 Codex 与 Antigravity 数据（零网络请求、不包含 Cursor）</p>
            </div>
            <div class="panel-tools">
              <button class="btn mini ghost" data-tool-act="overviewRefresh" type="button">重新统计</button>
              <button class="btn mini primary" data-tool-act="overviewCsv" type="button">导出 CSV…</button>
            </div>
          </div>
          <div class="usage-tiles">
            <div class="usage-tile">
              <div class="usage-tile-lbl">今日合计 Token</div>
              <div class="usage-tile-val">${escapeHtml(formatTokens(data.grandToday))}</div>
            </div>
            <div class="usage-tile">
              <div class="usage-tile-lbl">近 7 日合计 Token</div>
              <div class="usage-tile-val">${escapeHtml(formatTokens(data.grandWeek))}</div>
            </div>
            <div class="usage-tile">
              <div class="usage-tile-lbl">历史累计 Token</div>
              <div class="usage-tile-val">${escapeHtml(formatTokens(data.grandAllTime))}</div>
            </div>
          </div>
        </div>

        <div class="panel-card">
          <div class="panel-head"><h3>近 7 日总消耗趋势</h3></div>
          <div class="usage-days">${trendRows}</div>
        </div>

        <div class="panel-card">
          <div class="panel-head"><h3>各账号消耗排行（点击查看明细）</h3></div>
          <div class="leader-list">${leaderRows}</div>
        </div>
      </div>`;
  }

  // ================================================================ 2. 空间占用与安全清理
  async function loadStorageData() {
    try {
      toolCache.storage = await host('analyzeStorage');
      if (activeTab === 'storage') renderStorageView();
    } catch (err) {
      toast('扫描磁盘空间失败：' + (err.message || err), true);
    }
  }

  function renderStorageView() {
    const list = $('list');
    const data = toolCache.storage;
    if (!data) {
      list.innerHTML = '<div class="tool-page"><div class="panel-card"><div class="sync-empty">正在统计各账号目录体积与可安全清理缓存（跳过共享 junction）…</div></div></div>';
      return;
    }

    const rows = (data.items || []).map((item) => {
      const canClean = !item.isRunning && (item.cacheBytes > 0 || (toolCache.storageIncludeBackups && item.backupBytes > 0));
      const cleanLabel = item.isRunning ? '运行中' : (canClean ? '清理缓存' : '无需清理');
      const bakHtml = item.backupCount > 0
        ? `<span>旧备份（${item.backupCount}）<b>${escapeHtml(item.backupText)}</b></span>`
        : '';
      return `
        <div class="storage-row">
          <div class="storage-info">
            <div class="leader-name">
              <span class="tag app-chip ${escapeHtml(item.app)}">${escapeHtml(item.appLabel)}</span>
              <span>${escapeHtml(item.name)}</span>
              ${item.isMain ? '<span class="tag default">默认</span>' : ''}
              ${item.isRunning ? '<span class="group-pill live">运行中</span>' : ''}
            </div>
            <div class="storage-meta">
              <span>总占用 <b>${escapeHtml(item.totalText)}</b></span>
              <span>可清缓存 <b>${escapeHtml(item.cacheText)}</b></span>
              ${bakHtml}
            </div>
          </div>
          <div class="panel-tools">
            <button class="btn mini ghost" data-act="openDir" data-id="${escapeHtml(item.id)}" type="button">目录</button>
            <button class="btn mini ${canClean ? 'primary' : 'ghost'}" data-tool-act="cleanOne" data-id="${escapeHtml(item.id)}" ${canClean ? '' : 'disabled'} type="button">${cleanLabel}</button>
          </div>
        </div>`;
    }).join('');

    list.innerHTML = `
      <div class="tool-page">
        <div class="panel-card">
          <div class="panel-head">
            <div>
              <h3>多账号磁盘占用分析</h3>
              <p class="panel-sub">仅清理可重建的浏览器缓存与日志（Cache / GPUCache / Code Cache / logs），绝不触碰登录态、会话库或跨 junction 的主账号文件。</p>
            </div>
            <div class="panel-tools">
              <button class="btn mini ghost" data-tool-act="storageRefresh" type="button">重新扫描</button>
              <button class="btn mini primary" data-tool-act="cleanAllStopped" type="button">一键清理全部空闲缓存</button>
            </div>
          </div>

          <div class="usage-tiles">
            <div class="usage-tile">
              <div class="usage-tile-lbl">全部账号总占用</div>
              <div class="usage-tile-val">${escapeHtml(data.grandTotalText)}</div>
            </div>
            <div class="usage-tile">
              <div class="usage-tile-lbl">可安全清理缓存</div>
              <div class="usage-tile-val">${escapeHtml(data.grandCacheText)}</div>
            </div>
            <div class="usage-tile">
              <div class="usage-tile-lbl">共享留档 *.bak-* 备份</div>
              <div class="usage-tile-val">${escapeHtml(data.grandBackupText)}</div>
            </div>
          </div>

          <label class="sync-check-row">
            <input type="checkbox" id="storageIncludeBak" ${toolCache.storageIncludeBackups ? 'checked' : ''} />
            <span>清理时一并删除副账号开启共享前留下的 *.bak-* 备份目录（主账号不受影响）</span>
          </label>
        </div>

        <div class="panel-card">
          <div class="panel-head"><h3>各账号占用明细（按总大小排序）</h3></div>
          <div class="storage-list">${rows}</div>
        </div>
      </div>`;
  }

  // ================================================================ 3. 云端加密免登
  async function loadCloudConfigData() {
    try {
      const cfg = await host('getCloudConfig');
      toolCache.cloudConfig = cfg;
      toolCache.vaultProvider = cfg.provider || 'folder';
      if (activeTab === 'vault') renderVaultView();
    } catch (err) {
      toast('读取云同步配置失败：' + (err.message || err), true);
    }
  }

  function loggedInAccounts() {
    return accounts.filter((a) => a.hasLogin);
  }

  function ensureDefaultVaultSelection() {
    const logged = loggedInAccounts();
    if (!toolCache.vaultExportIds) {
      toolCache.vaultExportIds = new Set(logged.map((a) => a.id));
    }
    return logged;
  }

  function renderVaultView() {
    const list = $('list');
    const cfg = toolCache.cloudConfig || {
      provider: 'folder',
      folderPath: '',
      detectedOneDrive: '',
      fileName: 'cas-accounts.casvault.json',
      webDavUrl: '',
      webDavUser: '',
      hasWebDavPassword: false,
      hasGistToken: false,
      gistId: '',
      lastPushAt: null,
      lastPullAt: null,
    };

    const prov = toolCache.vaultProvider || cfg.provider || 'folder';
    const logged = ensureDefaultVaultSelection();

    let cfgFormHtml = '';
    if (prov === 'folder') {
      const oneDriveHint = cfg.detectedOneDrive && cfg.folderPath !== cfg.detectedOneDrive
        ? `<button class="btn mini ghost" data-tool-act="useOneDrive" type="button">用 OneDrive</button>`
        : '';
      cfgFormHtml = `
        <div class="vault-form">
          <label class="vault-field">
            <span>云盘同步文件夹（OneDrive / 坚果云 / Dropbox / NAS）</span>
            <div class="vault-input-row">
              <input id="vcFolder" class="input" type="text" value="${escapeHtml(cfg.folderPath || '')}" placeholder="例如：C:\\Users\\...\\OneDrive\\CursorAccountSwitcher" />
              <button class="btn mini ghost" data-tool-act="pickCloudFolder" type="button">浏览…</button>
              ${oneDriveHint}
            </div>
          </label>
          <label class="vault-field">
            <span>加密包文件名</span>
            <input id="vcFileName" class="input" type="text" value="${escapeHtml(cfg.fileName || 'cas-accounts.casvault.json')}" />
          </label>
        </div>`;
    } else if (prov === 'webdav') {
      cfgFormHtml = `
        <div class="vault-form">
          <label class="vault-field">
            <span>WebDAV 目录或文件 URL（如坚果云 / Alist / Nextcloud）</span>
            <input id="vcWebDavUrl" class="input" type="text" value="${escapeHtml(cfg.webDavUrl || '')}" placeholder="https://dav.jianguoyun.com/dav/CAS/" />
          </label>
          <label class="vault-field">
            <span>WebDAV 用户名</span>
            <input id="vcWebDavUser" class="input" type="text" value="${escapeHtml(cfg.webDavUser || '')}" placeholder="账号邮箱" />
          </label>
          <label class="vault-field">
            <span>应用密码（本机 DPAPI 加密保存）</span>
            <input id="vcWebDavPwd" class="input" type="password" value="" placeholder="${cfg.hasWebDavPassword ? '已加密保存，留空保持不变' : '填写 WebDAV 应用密码'}" />
          </label>
          <label class="vault-field">
            <span>加密包文件名</span>
            <input id="vcFileName" class="input" type="text" value="${escapeHtml(cfg.fileName || 'cas-accounts.casvault.json')}" />
          </label>
        </div>`;
    } else if (prov === 'gist') {
      cfgFormHtml = `
        <div class="vault-form">
          <label class="vault-field">
            <span>GitHub Personal Access Token（仅需勾选 gist 权限）</span>
            <input id="vcGistToken" class="input" type="password" value="" placeholder="${cfg.hasGistToken ? '已加密保存，留空保持不变' : 'ghp_...（本机 DPAPI 加密保存）'}" />
          </label>
          <label class="vault-field">
            <span>私有 Gist ID（留空则首次推送自动创建、二处自动查找）</span>
            <input id="vcGistId" class="input" type="text" value="${escapeHtml(cfg.gistId || '')}" placeholder="留空自动管理" />
          </label>
          <label class="vault-field">
            <span>Gist 密文文件名</span>
            <input id="vcFileName" class="input" type="text" value="${escapeHtml(cfg.fileName || 'cas-accounts.casvault.json')}" />
          </label>
        </div>`;
    }

    const acctRows = logged.length
      ? logged.map((a) => {
          const checked = toolCache.vaultExportIds.has(a.id);
          return `
            <label class="sync-row ${checked ? 'checked' : ''}">
              <input type="checkbox" data-vault-exp="${escapeHtml(a.id)}" ${checked ? 'checked' : ''} />
              <div class="sync-row-main">
                <div class="sync-row-title">${escapeHtml(a.name)} ${a.isMain ? '（默认）' : ''}</div>
                <div class="sync-row-meta">
                  <span class="tag app-chip ${escapeHtml(appKeyOf(a))}">${escapeHtml(APP_MAP[appKeyOf(a)]?.title || a.app)}</span>
                  <span>${escapeHtml(a.displayEmail)}</span>
                </div>
              </div>
            </label>`;
        }).join('')
      : '<div class="sync-empty">当前没有已登录的账号可打包。</div>';

    const preview = toolCache.vaultPreview;
    let previewHtml = '';
    if (preview) {
      const pRows = preview.entries.map((e) => {
        const checked = preview.selectedIds.has(e.entryId);
        const badgeCls = e.targetRunning ? 'updated' : (e.matchAction === 'create' ? 'new' : 'synced');
        const badgeTxt = e.targetRunning ? '运行中将跳过' : (e.matchAction === 'create' ? '自动新建副账号' : `还原到「${e.matchTargetName}」`);
        return `
          <label class="sync-row ${checked ? 'checked' : ''}">
            <input type="checkbox" data-vault-imp="${escapeHtml(e.entryId)}" ${checked ? 'checked' : ''} ${e.targetRunning ? 'disabled' : ''} />
            <div class="sync-row-main">
              <div class="sync-row-title">${escapeHtml(e.name)}${e.plan ? ' · ' + escapeHtml(e.plan.toUpperCase()) : ''}</div>
              <div class="sync-row-meta">
                <span class="tag app-chip ${escapeHtml(e.app)}">${escapeHtml(e.appLabel)}</span>
                <span>${escapeHtml(e.email)}</span>
              </div>
            </div>
            <span class="sync-badge ${badgeCls}">${escapeHtml(badgeTxt)}</span>
          </label>`;
      }).join('');

      previewHtml = `
        <div class="vault-status">已解密来自 <b>${escapeHtml(preview.machine || '未知设备')}</b>（${escapeHtml(preview.exportedAt || '')}）的 ${preview.entries.length} 个账号：</div>
        <div class="vault-acct-list">${pRows}</div>
        <div class="panel-tools">
          <button class="btn primary" data-tool-act="vaultApplyRestore" type="button">一键免登录还原选中账号（${preview.selectedIds.size}）</button>
          <button class="btn ghost" data-tool-act="vaultClearPreview" type="button">取消预览</button>
        </div>`;
    }

    const statusLine = [
      cfg.lastPushAt ? `上次推送：${cfg.lastPushAt}` : '',
      cfg.lastPullAt ? `上次拉取：${cfg.lastPullAt}` : '',
    ].filter(Boolean).join(' · ');

    list.innerHTML = `
      <div class="tool-page">
        <div class="panel-card">
          <div class="panel-head">
            <div>
              <h3>端到端加密云通道</h3>
              <p class="panel-sub">账号登录态在本地用 <b>PBKDF2-SHA256 + AES-256-GCM</b> 加密后再上传，云端与本地文件仅保存密文，不含明文邮箱或 token。</p>
            </div>
            <div class="vault-tabs" role="tablist">
              <button class="vault-tab ${prov === 'folder' ? 'active' : ''}" data-tool-act="vaultProvider" data-prov="folder" type="button">云盘同步目录</button>
              <button class="vault-tab ${prov === 'webdav' ? 'active' : ''}" data-tool-act="vaultProvider" data-prov="webdav" type="button">WebDAV</button>
              <button class="vault-tab ${prov === 'gist' ? 'active' : ''}" data-tool-act="vaultProvider" data-prov="gist" type="button">GitHub 私有 Gist</button>
            </div>
          </div>

          ${cfgFormHtml}

          <div class="panel-head">
            <span class="vault-status">${escapeHtml(statusLine || '提示：在两台设备填入同一云通道和同一个加密口令，即可同步免登录。')}</span>
            <button class="btn mini ghost" data-tool-act="saveCloudCfg" type="button">保存通道配置</button>
          </div>
        </div>

        <div class="vault-split">
          <div class="panel-card">
            <div class="panel-head">
              <h3>1. 打包并加密推送（本机 → 云端/文件）</h3>
              <div class="panel-tools">
                <button class="btn mini ghost" data-tool-act="vaultExpAll" type="button">全选</button>
                <button class="btn mini ghost" data-tool-act="vaultExpNone" type="button">清空</button>
              </div>
            </div>
            <div class="vault-acct-list">${acctRows}</div>
            <div class="vault-pass-row">
              <input id="vaultPushPass" class="input" type="password" placeholder="设置端到端加密口令（至少 4 位，不会存到云端）" autocomplete="off" />
            </div>
            <div class="panel-tools">
              <button class="btn primary" data-tool-act="vaultPushCloud" type="button">加密推送到云端</button>
              <button class="btn ghost" data-tool-act="vaultExportFile" type="button">导出本地加密包…</button>
            </div>
          </div>

          <div class="panel-card">
            <div class="panel-head">
              <h3>2. 二处拉取并免登录还原（云端/文件 → 本机）</h3>
            </div>
            <p class="panel-sub">在第二台设备填入同一加密口令拉取解密；缺失的副账号会自动创建，并用本机密钥重新加密写回，启动即免登录。还原前请先关闭目标账号实例。</p>
            <div class="vault-pass-row">
              <input id="vaultPullPass" class="input" type="password" placeholder="输入加密口令以解密预览" autocomplete="off" />
            </div>
            <div class="panel-tools">
              <button class="btn primary" data-tool-act="vaultPullCloud" type="button">从云端拉取并预览</button>
              <button class="btn ghost" data-tool-act="vaultImportFile" type="button">打开本地加密包…</button>
            </div>
            ${previewHtml}
          </div>
        </div>
      </div>`;
  }

  async function saveCloudCfgFromDom(silent = false) {
    const prov = toolCache.vaultProvider || 'folder';
    const arg = { provider: prov };
    if ($('vcFileName')) arg.fileName = $('vcFileName').value;
    if (prov === 'folder' && $('vcFolder')) arg.folderPath = $('vcFolder').value;
    if (prov === 'webdav') {
      if ($('vcWebDavUrl')) arg.webDavUrl = $('vcWebDavUrl').value;
      if ($('vcWebDavUser')) arg.webDavUser = $('vcWebDavUser').value;
      if ($('vcWebDavPwd') && $('vcWebDavPwd').value) arg.webDavPassword = $('vcWebDavPwd').value;
    }
    if (prov === 'gist') {
      if ($('vcGistToken') && $('vcGistToken').value) arg.gistToken = $('vcGistToken').value;
      if ($('vcGistId')) arg.gistId = $('vcGistId').value;
    }
    const res = await host('saveCloudConfig', arg);
    if (res && res.config) toolCache.cloudConfig = res.config;
    if (!silent && res && res.message) toast(res.message);
    return res;
  }

  function setVaultPreview(res) {
    const entries = Array.isArray(res?.entries) ? res.entries : [];
    const selectedIds = new Set(entries.filter((e) => !e.targetRunning).map((e) => e.entryId));
    toolCache.vaultPreview = {
      vaultToken: res.vaultToken,
      exportedAt: res.exportedAt,
      machine: res.machine,
      entries,
      selectedIds,
    };
    if (res.config) toolCache.cloudConfig = res.config;
    renderVaultView();
  }

  // ---------------------------------------------------------------- 工具页事件代理
  $('list').addEventListener('click', async (e) => {
    const ovRow = e.target.closest('[data-overview-id]');
    if (ovRow) {
      const acc = accounts.find((a) => a.id === ovRow.dataset.overviewId);
      if (acc) await openUsageModal(acc);
      return;
    }

    const btn = e.target.closest('[data-tool-act]');
    if (!btn) return;
    const act = btn.dataset.toolAct;

    switch (act) {
      case 'overviewRefresh':
        toolCache.overview = null;
        renderOverviewView();
        await loadOverviewData();
        toast('离线统计已刷新');
        break;

      case 'overviewCsv':
        await run('exportCsv', async () => {
          const res = await host('exportUsageCsv');
          if (res && res.message) toast(res.message);
        });
        break;

      case 'storageRefresh':
        toolCache.storage = null;
        renderStorageView();
        await loadStorageData();
        toast('磁盘占用已重新扫描');
        break;

      case 'cleanOne': {
        const id = btn.dataset.id;
        const acc = accounts.find((a) => a.id === id);
        const incBak = toolCache.storageIncludeBackups;
        const ok = await showModal({
          title: `清理「${acc ? acc.name : ''}」的缓存？`,
          desc: incBak
            ? '将删除浏览器缓存、日志以及开启共享留下的 *.bak-* 备份目录（不碰登录态与当前会话）。'
            : '只删除可自动重建的浏览器缓存与日志，绝不触碰登录态与会话。',
          confirm: true,
          okText: '立即清理',
          dangerOk: incBak,
        });
        if (!ok) return;
        await run('cleanOne', async () => {
          const res = await host('cleanStorage', { id, includeBackups: incBak });
          if (res && res.message) toast(res.message);
          await loadStorageData();
        });
        break;
      }

      case 'cleanAllStopped': {
        const incBak = toolCache.storageIncludeBackups;
        const ok = await showModal({
          title: '清理全部空闲账号的缓存？',
          desc: incBak
            ? '会跳过所有运行中的账号，清理其余账号的缓存与 *.bak-* 历史备份。'
            : '会跳过所有运行中的账号，只清理其余账号的可重建浏览器缓存与日志。',
          confirm: true,
          okText: '开始清理',
          dangerOk: incBak,
        });
        if (!ok) return;
        await run('cleanAll', async () => {
          const res = await host('cleanStorage', { allStopped: true, includeBackups: incBak });
          if (res && res.message) toast(res.message);
          await loadStorageData();
        });
        break;
      }

      case 'vaultProvider':
        toolCache.vaultProvider = btn.dataset.prov || 'folder';
        renderVaultView();
        break;

      case 'pickCloudFolder':
        await run('pickCloudFolder', async () => {
          const res = await host('pickCloudFolder');
          if (res && res.path && $('vcFolder')) {
            $('vcFolder').value = res.path;
            await saveCloudCfgFromDom(true);
            toast('已选择同步目录');
          }
        });
        break;

      case 'useOneDrive':
        if (toolCache.cloudConfig?.detectedOneDrive && $('vcFolder')) {
          $('vcFolder').value = toolCache.cloudConfig.detectedOneDrive;
          await run('saveOneDrive', () => saveCloudCfgFromDom(false));
          renderVaultView();
        }
        break;

      case 'saveCloudCfg':
        await run('saveCloudCfg', async () => {
          await saveCloudCfgFromDom(false);
          renderVaultView();
        });
        break;

      case 'vaultExpAll':
        toolCache.vaultExportIds = new Set(loggedInAccounts().map((a) => a.id));
        renderVaultView();
        break;

      case 'vaultExpNone':
        toolCache.vaultExportIds = new Set();
        renderVaultView();
        break;

      case 'vaultPushCloud': {
        const password = ($('vaultPushPass')?.value || '').trim();
        if (password.length < 4) {
          toast('请先输入至少 4 位的端到端加密口令。', true);
          $('vaultPushPass')?.focus();
          return;
        }
        const ids = Array.from(toolCache.vaultExportIds || []);
        if (!ids.length) { toast('请至少勾选一个已登录账号。', true); return; }
        btn.disabled = true;
        btn.textContent = '加密推送中…';
        try {
          await saveCloudCfgFromDom(true);
          const res = await host('pushCloudVault', { profileIds: ids, password });
          if (res?.config) toolCache.cloudConfig = res.config;
          if (res?.message) toast(res.message);
          renderVaultView();
        } catch (err) {
          toast(String(err.message || err), true);
        } finally {
          btn.disabled = false;
          btn.textContent = '加密推送到云端';
        }
        break;
      }

      case 'vaultExportFile': {
        const password = ($('vaultPushPass')?.value || '').trim();
        if (password.length < 4) {
          toast('请先输入至少 4 位的端到端加密口令。', true);
          $('vaultPushPass')?.focus();
          return;
        }
        const ids = Array.from(toolCache.vaultExportIds || []);
        if (!ids.length) { toast('请至少勾选一个已登录账号。', true); return; }
        await run('exportVaultFile', async () => {
          const res = await host('exportVaultFile', { profileIds: ids, password });
          if (res && res.message) toast(res.message);
        });
        break;
      }

      case 'vaultPullCloud': {
        const password = ($('vaultPullPass')?.value || '').trim();
        if (!password) {
          toast('请先输入导出时设置的加密口令。', true);
          $('vaultPullPass')?.focus();
          return;
        }
        btn.disabled = true;
        btn.textContent = '拉取解密中…';
        try {
          await saveCloudCfgFromDom(true);
          const res = await host('pullCloudVault', { password });
          setVaultPreview(res);
          toast(`已从云端解密 ${res.accountCount} 个账号，勾选后点击即可免登录还原`);
        } catch (err) {
          toast(String(err.message || err), true);
        } finally {
          btn.disabled = false;
          btn.textContent = '从云端拉取并预览';
        }
        break;
      }

      case 'vaultImportFile': {
        const password = ($('vaultPullPass')?.value || '').trim();
        await run('vaultImportFile', async () => {
          const picked = await host('pickVaultFile');
          if (!picked || !picked.path) return;
          let pwd = password;
          if (!pwd) {
            const ask = await showModal({
              title: `解密「${picked.fileName}」`,
              desc: `包含 ${picked.accountCount} 个加密账号 · 来自 ${picked.machine || '未知设备'}（${picked.exportedAt || ''}）`,
              placeholder: '输入端到端加密口令',
              okText: '解密预览',
              secret: true,
            });
            if (!ask) return;
            pwd = ask.text;
          }
          const res = await host('decryptVaultFile', { path: picked.path, password: pwd });
          setVaultPreview(res);
          toast(`已解密 ${res.accountCount} 个账号，确认后点击即可免登录还原`);
        });
        break;
      }

      case 'vaultApplyRestore': {
        const pv = toolCache.vaultPreview;
        if (!pv || !pv.selectedIds.size) {
          toast('请至少勾选一个要还原的账号。', true);
          return;
        }
        const ok = await showModal({
          title: `免登录还原 ${pv.selectedIds.size} 个账号到本机？`,
          desc: '缺失的副账号会自动创建，并采用本机密钥重新加密写入登录态；已有账号的登录态会被覆盖，正在运行的账号自动跳过。',
          confirm: true,
          okText: '立即还原',
        });
        if (!ok) return;
        await run('restoreVault', async () => {
          const res = await host('restoreVaultEntries', {
            vaultToken: pv.vaultToken,
            entryIds: Array.from(pv.selectedIds),
          });
          toolCache.vaultPreview = null;
          if (res && res.message) toast(res.message);
          await refresh(true);
          renderVaultView();
        });
        break;
      }

      case 'vaultClearPreview':
        toolCache.vaultPreview = null;
        renderVaultView();
        break;
    }
  });

  $('list').addEventListener('change', (e) => {
    if (e.target.id === 'storageIncludeBak') {
      toolCache.storageIncludeBackups = e.target.checked;
      renderStorageView();
      return;
    }

    const expCb = e.target.closest('input[data-vault-exp]');
    if (expCb) {
      ensureDefaultVaultSelection();
      const id = expCb.dataset.vaultExp;
      if (expCb.checked) toolCache.vaultExportIds.add(id);
      else toolCache.vaultExportIds.delete(id);
      expCb.closest('.sync-row')?.classList.toggle('checked', expCb.checked);
      return;
    }

    const impCb = e.target.closest('input[data-vault-imp]');
    if (impCb && toolCache.vaultPreview) {
      const id = impCb.dataset.vaultImp;
      if (impCb.checked) toolCache.vaultPreview.selectedIds.add(id);
      else toolCache.vaultPreview.selectedIds.delete(id);
      impCb.closest('.sync-row')?.classList.toggle('checked', impCb.checked);
      const applyBtn = $('list').querySelector('[data-tool-act="vaultApplyRestore"]');
      if (applyBtn) applyBtn.textContent = `一键免登录还原选中账号（${toolCache.vaultPreview.selectedIds.size}）`;
    }
  });
})();
