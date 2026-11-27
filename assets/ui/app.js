// ---------------------------------------------------------------- 与 C# 通信
// 通过 WebView2 的 postMessage 走异步请求/响应；C# 侧用 ExecuteScriptAsync 回调。

const pending = new Map();
let seq = 0;

function host(method, arg) {
  return new Promise((resolve, reject) => {
    const id = ++seq;
    pending.set(id, { resolve, reject });
    if (typeof window.__native !== 'function') {
      pending.delete(id);
      reject(new Error('native 桥未就绪'));
      return;
    }
    try {
      window.__native(JSON.stringify({ id, method, arg }));
    } catch (e) {
      pending.delete(id);
      reject(e);
    }
  });
}

function usageSig(u) {
  if (!u || !u.hasData) return '';
  const ws = u.quota && Array.isArray(u.quota.windows)
    ? u.quota.windows.map((w) => `${w.label}:${w.remainingPercent}:${w.expired ? 1 : 0}`).join(',')
    : '';
  return `${ws}|${u.todayTokens || 0}|${u.weekTokens || 0}|${u.allTimeTokens || 0}`;
}

// 定时状态推送：C# 每 5 秒推一次；结构与标志不变时只原地刷新卡片字段，避免抖动。
window.__updateList = function (json) {
  let incoming;
  try { incoming = JSON.parse(json); } catch { return; }
  if (!Array.isArray(incoming) || incoming.length === 0) return;

  const sameShape =
    incoming.length === accounts.length &&
    incoming.every((a, i) => accounts[i] && accounts[i].id === a.id);

  const sameFlags =
    sameShape &&
    incoming.every((a, i) => {
      const prev = accounts[i];
      return !!a.isRunning === !!prev.isRunning
        && !!a.isHidden === !!prev.isHidden
        && !!a.hasLogin === !!prev.hasLogin
        && (a.shareBadge || '') === (prev.shareBadge || '')
        && (a.shareStatus || '') === (prev.shareStatus || '')
        && (a.notice ? a.notice.title : '') === (prev.notice ? prev.notice.title : '')
        && (a.notice ? a.notice.at : '') === (prev.notice ? prev.notice.at : '')
        && !!a.pinned === !!prev.pinned
        && (a.note || '') === (prev.note || '')
        && !!a.isBestCodex === !!prev.isBestCodex
        && usageSig(a.usage) === usageSig(prev.usage);
    });

  accounts = incoming;

  if (activeTab === 'overview' || activeTab === 'storage' || activeTab === 'vault') {
    renderChrome();
    return;
  }

  const expectedVisible = filteredAccounts().length;
  if (!sameShape || !sameFlags || document.querySelectorAll('#list .card').length !== expectedVisible) {
    render();
    return;
  }

  for (const a of accounts) {
    const card = document.querySelector(`.card[data-id="${CSS.escape(a.id)}"]`);
    if (!card) continue;

    card.classList.toggle('running', !!a.isRunning);
    card.classList.toggle('background', !!a.isHidden);
    card.classList.toggle('unlogged', !!a.isRunning && !a.hasLogin);

    const statusEl = card.querySelector('.status-text');
    if (statusEl && statusEl.textContent !== a.statusText) {
      statusEl.textContent = a.statusText;
      statusEl.title = a.statusText;
    }

    const emailEl = card.querySelector('.email');
    if (emailEl && (emailEl.textContent !== a.displayEmail || emailEl.title !== a.displayEmail)) {
      emailEl.textContent = a.displayEmail;
      emailEl.title = a.displayEmail;
      emailEl.classList.toggle('unlogged', !a.hasLogin);
    }

    const planEl = card.querySelector('.tag.plan');
    if ((a.membershipText && !planEl) || (!a.membershipText && planEl)) {
      render();
      return;
    }
    if (planEl && planEl.textContent !== a.membershipText) {
      planEl.textContent = a.membershipText;
      planEl.classList.toggle('ultra', a.membershipText.toUpperCase() === 'ULTRA');
    }
  }

  renderChrome();
};

// C# 调用这个函数把结果回填
window.__resolve = function (payloadJson) {
  let payload;
  try { payload = JSON.parse(payloadJson); } catch { return; }
  const item = pending.get(payload.id);
  if (!item) return;
  pending.delete(payload.id);
  if (payload.ok) item.resolve(payload.data);
  else item.reject(new Error(payload.error || '未知错误'));
};

// ---------------------------------------------------------------- 状态
let accounts = [];
let settings = {
  activeApp: 'cursor',
  useClassicWindow: false,
  syncSettings: true,
  syncSession: true,
  shareAntigravitySessions: false,
  shareCodexSessions: false,
  theme: 'dark',
};

const VALID_TABS = new Set(['all', 'running', 'cursor', 'antigravity', 'codex', 'overview', 'storage', 'vault']);
let activeTab = readStore('cas_tab', 'all');
if (!VALID_TABS.has(activeTab)) activeTab = 'all';

let viewLayout = readStore('cas_layout', 'grid') === 'list' ? 'list' : 'grid';
let currentTheme = readStore('cas_theme', 'dark') === 'light' ? 'light' : 'dark';
let searchQuery = '';

let lastMenuAnchor = null;
let menuAccountId = null;

const APPS = [
  {
    key: 'cursor',
    title: 'Cursor',
    hint: '再添加一个账号，就会单独开一个 Cursor 进程，互相隔离登录与会话。',
    icon: '<svg viewBox="0 0 24 24" width="13" height="13" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M5 3l14 8.5L12 13l-2.5 7.5L5 3z"/></svg>',
  },
  {
    key: 'antigravity',
    title: 'Antigravity',
    hint: '主账号是现在正在用的登录。再添加一个账号会另开进程，不会顶掉主账号。',
    icon: '<svg viewBox="0 0 24 24" width="13" height="13" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3l6.5 16-6.5-3.6L5.5 19 12 3z"/></svg>',
  },
  {
    key: 'codex',
    title: 'Codex',
    hint: '主账号是现在正在用的登录。再添加一个账号会另开窗口，用独立登录目录，不会顶掉主账号。',
    icon: '<svg viewBox="0 0 24 24" width="13" height="13" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polyline points="8 9 11 12 8 15"/><line x1="13" y1="15" x2="16" y2="15"/><rect x="3" y="4" width="18" height="16" rx="3"/></svg>',
  },
];

const APP_MAP = Object.fromEntries(APPS.map((a) => [a.key, a]));

const SHARE_APPS = {
  antigravity: {
    label: 'Antigravity',
    key: 'shareAntigravitySessions',
    tip: '让所有副账号与主账号共用同一份会话（conversations / brain / annotations），切换器运行时后台实时监听并双向同步项目列表。登录、权限和额度仍然各自独立；同一会话不要两边同时运行。',
  },
  codex: {
    label: 'Codex',
    key: 'shareCodexSessions',
    tip: '让所有副账号与主账号共用同一份会话（sessions / archived_sessions 和会话库），工作区信任同步。登录、额度和 config.toml 仍然各自独立；同一会话不要两边同时运行。',
  },
};

// ---------------------------------------------------------------- 工具
const $ = (id) => document.getElementById(id);

function readStore(key, fallback) {
  try { return localStorage.getItem(key) || fallback; } catch { return fallback; }
}

function writeStore(key, val) {
  try { localStorage.setItem(key, val); } catch { /* 忽略隐私模式报错 */ }
}

function applyTheme(theme) {
  currentTheme = theme === 'light' ? 'light' : 'dark';
  if (currentTheme === 'light') {
    document.documentElement.dataset.theme = 'light';
  } else {
    delete document.documentElement.dataset.theme;
  }
  writeStore('cas_theme', currentTheme);
  const btn = $('btnTheme');
  if (btn) {
    btn.title = currentTheme === 'light' ? '切换为深色主题' : '切换为亮色主题';
    btn.setAttribute('aria-label', btn.title);
  }
}

function avatarColorClass(name) {
  let h = 0;
  for (const ch of String(name || '')) h = (h * 31 + ch.charCodeAt(0)) & 0x7fffffff;
  return `c${h % 6}`;
}

function escapeHtml(s) {
  return String(s ?? '').replace(/[&<>"']/g, (c) => ({
    '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;',
  }[c]));
}

function initial(name) {
  const t = String(name || '').trim();
  return t ? t[0].toUpperCase() : '?';
}

function appKeyOf(account) {
  return account.app || 'cursor';
}

function versionFor(app) {
  if (app === 'cursor') {
    const v = settings.cursorVersion || settings.installVersion;
    return v ? { ok: true, text: `v${v}`, full: `v${v}` } : { ok: false, text: '未检测到', full: '未找到 Cursor 安装' };
  }
  if (app === 'antigravity') {
    return settings.antigravityPath
      ? { ok: true, text: `v${settings.antigravityVersion || ''}`, full: `v${settings.antigravityVersion || ''}` }
      : { ok: false, text: '未检测到', full: '未找到 Antigravity 安装' };
  }
  if (app === 'codex') {
    const v = settings.codexVersion || '';
    const shortV = v.split('.').slice(0, 2).join('.');
    return settings.codexPath
      ? { ok: true, text: shortV ? `v${shortV}` : '已安装', full: v ? `v${v}` : '已安装' }
      : { ok: false, text: '未检测到', full: '未找到 Codex 安装' };
  }
  return { ok: true, text: '', full: '' };
}

let toastTimer = null;
function toast(msg, isErr = false) {
  const el = $('toast');
  el.textContent = msg;
  el.classList.toggle('err', isErr);
  el.hidden = false;
  requestAnimationFrame(() => el.classList.add('show'));
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => {
    el.classList.remove('show');
    setTimeout(() => { el.hidden = true; }, 220);
  }, 2600);
}

// ---------------------------------------------------------------- 筛选逻辑
function matchesSearch(a) {
  const q = searchQuery.trim().toLowerCase();
  if (!q) return true;
  const fields = [
    a.name,
    a.note,
    a.displayEmail,
    a.membershipText,
    appKeyOf(a),
    APP_MAP[appKeyOf(a)]?.title,
    a.statusText,
  ];
  return fields.some((f) => String(f || '').toLowerCase().includes(q));
}

function filteredAccounts() {
  return accounts.filter((a) => {
    if (activeTab === 'running' && !a.isRunning) return false;
    if (activeTab !== 'all' && activeTab !== 'running' && appKeyOf(a) !== activeTab) return false;
    return matchesSearch(a);
  });
}

// ---------------------------------------------------------------- 侧边栏与顶栏渲染
function renderChrome() {
  const total = accounts.length;
  const running = accounts.filter((a) => a.isRunning).length;
  const logged = accounts.filter((a) => a.hasLogin).length;

  // 顶部脉搏状态
  const railLive = $('railLive');
  const railLiveText = $('railLiveText');
  railLive.classList.toggle('has-live', running > 0);
  railLiveText.textContent = running > 0
    ? `${running} 个实例运行中`
    : (total > 0 ? `${logged} 个已登录 · 待机` : '暂无账号');

  // 导航计数与运行圆点
  const counts = {
    all: total,
    running,
    cursor: accounts.filter((a) => appKeyOf(a) === 'cursor').length,
    antigravity: accounts.filter((a) => appKeyOf(a) === 'antigravity').length,
    codex: accounts.filter((a) => appKeyOf(a) === 'codex').length,
  };

  document.querySelectorAll('[data-count]').forEach((el) => {
    const key = el.dataset.count;
    el.textContent = counts[key] ?? 0;
    if (key === 'running') {
      el.classList.toggle('has-any', running > 0);
    }
  });

  for (const app of APPS) {
    const hasRunning = accounts.some((a) => appKeyOf(a) === app.key && a.isRunning);
    const dot = document.querySelector(`[data-run-dot="${app.key}"]`);
    if (dot) dot.hidden = !hasRunning;

    const verEl = document.querySelector(`[data-ver="${app.key}"]`);
    if (verEl) {
      const info = versionFor(app.key);
      verEl.textContent = info.text;
      verEl.title = info.full;
      verEl.classList.toggle('missing', !info.ok);
    }
  }

  // 激活导航态
  document.querySelectorAll('.nav-item[data-tab]').forEach((el) => {
    el.classList.toggle('active', el.dataset.tab === activeTab);
  });

  // 视图布局切换按钮态
  document.querySelectorAll('.vt-btn[data-layout]').forEach((el) => {
    el.classList.toggle('active', el.dataset.layout === viewLayout);
  });
  $('list').classList.toggle('view-list', viewLayout === 'list');

  // 环境警告区（多版本 Cursor 或缺失安装）
  const alerts = [];
  if (settings.otherVersions && settings.otherVersions.length) {
    alerts.push(`另检测到 Cursor ${settings.otherVersions.join(' / ')}，已自动忽略并优先使用最新版`);
  }
  const missing = APPS.filter((app) => !versionFor(app.key).ok).map((app) => app.title);
  if (missing.length) {
    alerts.push(`未检测到 ${missing.join('、')}`);
  }
  const alertBox = $('envAlert');
  if (alerts.length) {
    $('envAlertText').textContent = alerts.join('；');
    alertBox.title = alerts.join('\n');
    alertBox.hidden = false;
  } else {
    alertBox.hidden = true;
  }

  // Cursor 启动模式徽章与底部统计
  const modeTag = $('cursorModeTag');
  modeTag.textContent = settings.useClassicWindow ? '编辑器窗口' : 'Agent 面板';
  modeTag.classList.toggle('classic', !!settings.useClassicWindow);
  $('stats').textContent = `${logged}/${total} 已登录`;

  // 右侧工具栏标题与副标题
  const visible = filteredAccounts();
  const titleMap = {
    all: '全部账号',
    running: '运行中',
    cursor: 'Cursor',
    antigravity: 'Antigravity',
    codex: 'Codex',
    overview: '离线用量总览',
    storage: '空间占用与清理',
    vault: '云端加密免登',
  };
  const isToolTab = activeTab === 'overview' || activeTab === 'storage' || activeTab === 'vault';
  $('viewTitle').textContent = titleMap[activeTab] || '全部账号';
  $('viewCount').hidden = isToolTab;
  $('viewCount').textContent = String(visible.length);

  const sub = $('subtitle');
  if (activeTab === 'overview') {
    sub.textContent = '纯离线统计本地 Codex 与 Antigravity 的 Token 消耗与限额（零网络请求）';
    sub.title = sub.textContent;
  } else if (activeTab === 'storage') {
    sub.textContent = '扫描各账号目录体积与可安全清理的浏览器缓存（绝不跨联接或触碰登录/会话）';
    sub.title = sub.textContent;
  } else if (activeTab === 'vault') {
    sub.textContent = 'AES-256-GCM 端到端加密打包全部登录态，在第二台设备拉取还原即可免登录';
    sub.title = sub.textContent;
  } else if (activeTab === 'all') {
    const vers = APPS.map((app) => {
      const v = versionFor(app.key);
      return v.ok ? `${app.title} ${v.full}` : `${app.title} 未安装`;
    });
    sub.textContent = vers.join(' · ');
    sub.title = vers.join(' · ');
  } else if (activeTab === 'running') {
    sub.textContent = running > 0
      ? `当前 ${running} 个实例在线 · 点击「打开」可直达对应窗口`
      : '当前没有正在运行的实例';
    sub.title = sub.textContent;
  } else if (activeTab === 'cursor') {
    const v = versionFor('cursor');
    const mode = settings.useClassicWindow ? '编辑器窗口（--classic）' : 'Agent 面板（--glass）';
    sub.textContent = `${v.ok ? `Cursor ${v.full}` : '未找到 Cursor'} · 当前启动模式：${mode}`;
    sub.title = sub.textContent;
  } else {
    const spec = SHARE_APPS[activeTab];
    const v = versionFor(activeTab);
    const sharedText = spec && settings[spec.key] ? '已开启共享会话' : '各账号独立会话';
    sub.textContent = `${APP_MAP[activeTab].title} ${v.ok ? v.full : '未安装'} · ${sharedText}`;
    sub.title = sub.textContent;
  }
}

// ---------------------------------------------------------------- 卡片与分组渲染
function shareSwitchHtml(app) {
  const spec = SHARE_APPS[app];
  if (!spec) return '';
  return `
    <label class="switch share-pill" title="${escapeHtml(spec.tip)}">
      <input type="checkbox" data-share-app="${app}" ${settings[spec.key] ? 'checked' : ''} />
      <span class="track"><span class="knob"></span></span>
      <span class="switch-label">共享会话</span>
    </label>`;
}

function formatTokens(n) {
  const num = Number(n || 0);
  if (!Number.isFinite(num) || num <= 0) return '0';
  if (num >= 1e9) return `${(num / 1e9).toFixed(num >= 1e10 ? 1 : 2)}B`;
  if (num >= 1e6) return `${(num / 1e6).toFixed(num >= 1e8 ? 0 : 1)}M`;
  if (num >= 1e3) return `${(num / 1e3).toFixed(num >= 1e5 ? 0 : 1)}K`;
  return String(Math.round(num));
}

function quotaTone(rem, expired) {
  if (expired) return 'expired';
  if (rem < 20) return 'low';
  if (rem < 50) return 'mid';
  return '';
}

function usageStripHtml(a) {
  const u = a.usage;
  if (!u || !u.hasData) return '';

  const rows = [];
  if (u.quota && Array.isArray(u.quota.windows) && u.quota.windows.length > 0) {
    for (const w of u.quota.windows) {
      const rem = Math.max(0, Math.min(100, Number(w.remainingPercent || 0)));
      const tone = quotaTone(rem, !!w.expired);
      const fillPct = w.expired ? 100 : rem;
      const pctText = w.expired ? '已过重置' : `剩 ${rem}%`;
      rows.push(`
        <div class="usage-quota-row">
          <span class="usage-w-label">${escapeHtml(w.label || '限额')}</span>
          <span class="usage-bar"><span class="usage-bar-fill ${tone}" style="width:${fillPct}%"></span></span>
          <span class="usage-pct ${tone}">${escapeHtml(pctText)}</span>
        </div>`);
    }
  }

  const tokParts = [];
  if (u.todayTokens > 0) tokParts.push(`今日 <b>${formatTokens(u.todayTokens)}</b>`);
  if (u.weekTokens > 0 && u.weekTokens !== u.todayTokens) tokParts.push(`7日 <b>${formatTokens(u.weekTokens)}</b>`);
  if (u.allTimeTokens > 0) tokParts.push(`累计 <b>${formatTokens(u.allTimeTokens)}</b>`);

  if (tokParts.length > 0) {
    rows.push(`
      <div class="usage-tok-row">
        <span class="usage-tok-vals">${tokParts.join(' · ')} tok</span>
        <span class="usage-tok-more">明细 ›</span>
      </div>`);
  }

  if (!rows.length) return '';
  return `
    <button class="usage-strip" data-act="usageDetail" data-id="${escapeHtml(a.id)}" type="button"
      title="纯离线本地统计 · 点击查看详情与近 7 日消耗">
      ${rows.join('')}
    </button>`;
}

function cardHtml(a, { showAppChip = false } = {}) {
  const avatarCls = avatarColorClass(a.name);
  const appKey = appKeyOf(a);
  const appMeta = APP_MAP[appKey] || APPS[0];

  const appChip = showAppChip
    ? `<span class="tag app-chip ${appKey}">${escapeHtml(appMeta.title)}</span>`
    : '';
  const defTag = a.isMain ? '<span class="tag default">默认</span>' : '';
  const pinTag = a.pinned ? '<span class="tag pin">置顶</span>' : '';
  const bestTag = a.isBestCodex ? '<span class="tag best-codex" title="按本地离线日志估算余量最充裕">余量最足</span>' : '';
  const noteHtml = a.note ? `<div class="card-note" title="${escapeHtml(a.note)}">${escapeHtml(a.note)}</div>` : '';
  const planCls = a.membershipText && a.membershipText.toUpperCase() === 'ULTRA' ? 'tag plan ultra' : 'tag plan';
  const planTag = a.membershipText
    ? `<span class="${planCls}">${escapeHtml(a.membershipText)}</span>`
    : '';
  const shareCls = a.shareStatus === 'partial' ? 'tag share partial' : 'tag share';
  const shareTag = a.shareBadge
    ? `<span class="${shareCls}" title="${escapeHtml(a.shareDetail || '与主账号共用同一份会话')}">${escapeHtml(a.shareBadge)}</span>`
    : '';

  const peers = runningPeers(a);
  const switchBtn = !a.isRunning && peers.length > 0
    ? `<button class="btn mini ghost" data-act="switchTo" data-id="${escapeHtml(a.id)}" type="button" title="关闭同应用其它运行中的账号，切换到这个账号">换号</button>`
    : '';

  const buttons = a.isRunning
    ? `
        <button class="btn mini open-act" data-act="open" data-id="${escapeHtml(a.id)}" type="button" title="把窗口显示出来并切到前台">打开</button>
        <button class="btn mini ghost" data-act="restart" data-id="${escapeHtml(a.id)}" type="button" title="关掉这个实例再重新启动">重启</button>
        <button class="btn mini danger" data-act="close" data-id="${escapeHtml(a.id)}" type="button" title="结束这个账号的进程">关闭</button>`
    : `
        ${switchBtn}
        <button class="btn mini primary btn-launch" data-act="launch" data-id="${escapeHtml(a.id)}" type="button">
          <svg viewBox="0 0 24 24" width="11" height="11" fill="currentColor" aria-hidden="true"><polygon points="6 4 20 12 6 20 6 4"/></svg>
          <span>启动</span>
        </button>`;

  const usageStrip = usageStripHtml(a);

  const notice = a.notice
    ? `<button class="notice" data-act="open" data-id="${escapeHtml(a.id)}" type="button"
         title="${escapeHtml(a.notice.body || a.notice.title)}">
         <span class="notice-dot"></span>
         <span class="notice-title">${escapeHtml(a.notice.title)}</span>
         <span class="notice-at">${escapeHtml(a.notice.at)}</span>
       </button>`
    : '';

  const cls = ['card'];
  if (a.isRunning) cls.push('running');
  if (a.isHidden) cls.push('background');
  if (a.isRunning && !a.hasLogin) cls.push('unlogged');
  if (a.notice) cls.push('has-notice');

  return `
    <article class="${cls.join(' ')}" data-id="${escapeHtml(a.id)}">
      <div class="card-top">
        <div class="avatar ${avatarCls}">
          ${escapeHtml(initial(a.name))}
          <span class="ring"></span>
        </div>
        <div class="info">
          <div class="title-row">
            <span class="name" title="${escapeHtml(a.name)}">${escapeHtml(a.name)}</span>
            ${appChip}${pinTag}${defTag}${planTag}${bestTag}${shareTag}
          </div>
          <div class="email ${a.hasLogin ? '' : 'unlogged'}" title="${escapeHtml(a.displayEmail)}">${escapeHtml(a.displayEmail)}</div>
          ${noteHtml}
        </div>
      </div>

      ${usageStrip}

      ${notice}

      <div class="card-foot">
        <div class="status" title="${escapeHtml(a.statusText)}">
          <span class="dot"></span>
          <span class="status-text">${escapeHtml(a.statusText)}</span>
        </div>
        <div class="actions">
          ${buttons}
        </div>
      </div>

      <button class="btn icon card-more" data-act="more" data-id="${escapeHtml(a.id)}" type="button" title="更多操作" aria-label="更多操作">
        <svg viewBox="0 0 24 24" width="15" height="15" fill="currentColor" aria-hidden="true">
          <circle cx="5" cy="12" r="1.8"/><circle cx="12" cy="12" r="1.8"/><circle cx="19" cy="12" r="1.8"/>
        </svg>
      </button>
    </article>`;
}

function groupSyncBtnHtml(appKey, items) {
  if (items.length < 2) return '';
  if (appKey === 'antigravity') {
    const subs = items.filter((a) => !a.isMain);
    if (subs.length > 0 && subs.every((a) => a.shareStatus === 'on')) {
      return `<button class="btn mini ghost" data-act="syncGroupNow" data-app="antigravity" type="button" title="立即双向同步项目清单并补并历史备份会话（后台实时监听已开启）">立即同步</button>`;
    }
    return `<button class="btn mini ghost" data-act="syncGroup" data-app="antigravity" type="button" title="按需把来源账号的新会话与项目同步到目标账号">同步会话</button>`;
  }
  if (appKey === 'codex') {
    return `<button class="btn mini ghost" data-act="syncGroup" data-app="codex" type="button" title="把来源账号的新会话与信任工作区增量合并到目标账号">同步会话</button>`;
  }
  return `<button class="btn mini ghost" data-act="syncGroup" data-app="cursor" type="button" title="离线挑选会话并合并界面状态到目标账号（绝不触碰登录凭证）">同步会话</button>`;
}

function groupHtml(appMeta, items) {
  const runningCount = items.filter((a) => a.isRunning).length;
  const ver = versionFor(appMeta.key);
  const runningPill = runningCount > 0
    ? `<span class="group-pill live">${runningCount} 运行中</span>`
    : '';
  const verPill = ver.ok
    ? `<span class="group-pill ver" title="${escapeHtml(ver.full)}">${escapeHtml(ver.text)}</span>`
    : '';
  const note = items.length <= 1 && !searchQuery.trim()
    ? `<div class="group-hint">${escapeHtml(appMeta.hint)}</div>`
    : '';

  const bestCodexBtn = appMeta.key === 'codex' && items.some((a) => a.isBestCodex)
    ? `<button class="btn mini open-act" data-act="switchBestCodex" type="button" title="按本地离线限额自动切换到余量最充裕的 Codex 账号">切最充裕号</button>`
    : '';
  const closeAllBtn = runningCount > 0
    ? `<button class="btn mini danger" data-act="closeAll" data-app="${appMeta.key}" type="button" title="关闭该应用所有运行中的实例">全部关闭</button>`
    : '';

  return `
    <section class="group" data-group="${appMeta.key}">
      <div class="group-head">
        <div class="group-title">
          <span class="app-emblem ${appMeta.key}" aria-hidden="true">${appMeta.icon}</span>
          <h2>${escapeHtml(appMeta.title)}</h2>
          <span class="group-pill">${items.length}</span>
          ${runningPill}
          ${verPill}
        </div>
        <div class="group-tools">
          ${shareSwitchHtml(appMeta.key)}
          ${bestCodexBtn}
          ${groupSyncBtnHtml(appMeta.key, items)}
          ${closeAllBtn}
          <button class="btn mini ghost" data-act="addApp" data-app="${appMeta.key}" type="button">+ 添加</button>
        </div>
      </div>
      <div class="cards">
        ${items.map((a) => cardHtml(a)).join('')}
      </div>
      ${note}
    </section>`;
}

function emptyStateHtml({ icon, title, desc, actionLabel, actionAct }) {
  const btn = actionLabel
    ? `<button class="btn ghost mini empty-act" data-act="${actionAct}" type="button">${escapeHtml(actionLabel)}</button>`
    : '';
  return `
    <div class="empty">
      <div class="empty-mark" aria-hidden="true">${icon}</div>
      <p>${escapeHtml(title)}</p>
      <span>${escapeHtml(desc)}</span>
      ${btn}
    </div>`;
}

function render() {
  const list = $('list');
  if (activeTab === 'overview' || activeTab === 'storage' || activeTab === 'vault') {
    if (typeof window.__renderToolTab === 'function') {
      window.__renderToolTab(activeTab);
    }
    renderChrome();
    return;
  }

  const scrollTop = list.scrollTop;
  const q = searchQuery.trim();
  const visible = filteredAccounts();

  if (activeTab === 'running') {
    if (visible.length === 0) {
      list.innerHTML = q
        ? emptyStateHtml({
            icon: '<svg viewBox="0 0 24 24" width="22" height="22" fill="none" stroke="currentColor" stroke-width="1.8"><circle cx="11" cy="11" r="7"/><line x1="20" y1="20" x2="16.65" y2="16.65"/></svg>',
            title: '没有匹配的运行中实例',
            desc: `未找到与「${q}」相关的在线账号`,
            actionLabel: '清除搜索',
            actionAct: 'clearSearch',
          })
        : emptyStateHtml({
            icon: '<svg viewBox="0 0 24 24" width="22" height="22" fill="none" stroke="currentColor" stroke-width="1.8"><circle cx="12" cy="12" r="9"/><polygon points="10,8.5 16,12 10,15.5" fill="currentColor" stroke="none"/></svg>',
            title: '当前没有运行中的实例',
            desc: '在全部账号中点击任意卡片上的「启动」，在线实例会集中显示在这里。',
            actionLabel: '查看全部账号',
            actionAct: 'showAll',
          });
    } else {
      list.innerHTML = `
        <section class="group">
          <div class="group-head">
            <div class="group-title">
              <h2>在线实例</h2>
              <span class="group-pill live">${visible.length} 运行中</span>
            </div>
            <div class="group-tools">
              <button class="btn mini danger" data-act="closeAll" data-app="" type="button" title="关闭全部运行中的应用实例">全部关闭</button>
            </div>
          </div>
          <div class="cards">${visible.map((a) => cardHtml(a, { showAppChip: true })).join('')}</div>
        </section>`;
    }
  } else if (activeTab === 'all') {
    const sections = APPS
      .map((appMeta) => {
        const items = visible.filter((a) => appKeyOf(a) === appMeta.key);
        if (q && items.length === 0) return '';
        return groupHtml(appMeta, items);
      })
      .filter(Boolean);

    if (sections.length === 0) {
      list.innerHTML = emptyStateHtml({
        icon: '<svg viewBox="0 0 24 24" width="22" height="22" fill="none" stroke="currentColor" stroke-width="1.8"><circle cx="11" cy="11" r="7"/><line x1="20" y1="20" x2="16.65" y2="16.65"/></svg>',
        title: '没有找到匹配的账号',
        desc: `尝试换个关键词，或者清除「${q}」重新查看。`,
        actionLabel: '清除搜索',
        actionAct: 'clearSearch',
      });
    } else {
      list.innerHTML = sections.join('');
    }
  } else {
    const appMeta = APP_MAP[activeTab] || APPS[0];
    if (visible.length === 0 && q) {
      list.innerHTML = emptyStateHtml({
        icon: '<svg viewBox="0 0 24 24" width="22" height="22" fill="none" stroke="currentColor" stroke-width="1.8"><circle cx="11" cy="11" r="7"/><line x1="20" y1="20" x2="16.65" y2="16.65"/></svg>',
        title: `${appMeta.title} 中没有匹配的账号`,
        desc: `未找到与「${q}」相关的账号。`,
        actionLabel: '清除搜索',
        actionAct: 'clearSearch',
      });
    } else {
      list.innerHTML = groupHtml(appMeta, visible);
    }
  }

  list.scrollTop = scrollTop;
  renderChrome();
}

function renderSkeleton() {
  $('list').innerHTML = '<div class="skeleton-grid"><div class="skeleton"></div><div class="skeleton"></div><div class="skeleton"></div><div class="skeleton"></div></div>';
}

// ---------------------------------------------------------------- 数据加载
async function refresh(deep = false) {
  accounts = await host('listAccounts', { deep });
  render();
}

async function loadSettings() {
  settings = await host('getSettings');
  $('prefSyncSettings').checked = !!settings.syncSettings;
  $('prefSyncSession').checked = !!settings.syncSession;
  $('prefEditorMode').checked = !!settings.useClassicWindow;
  if (settings.theme === 'light' || settings.theme === 'dark') {
    applyTheme(settings.theme);
  }
  document.querySelectorAll('[data-share-app]').forEach((el) => {
    el.checked = !!settings[SHARE_APPS[el.dataset.shareApp].key];
  });
  renderChrome();
}

// ---------------------------------------------------------------- 更多菜单
function openMenu(accountId, anchorEl) {
  const menu = $('menu');
  const a = accounts.find((x) => x.id === accountId);
  if (!a) return;

  menuAccountId = accountId;
  lastMenuAnchor = anchorEl;

  const peers = sameAppPeers(a);
  const sameBucketPeers = peers.filter((x) => !!x.isMain === !!a.isMain && !!x.pinned === !!a.pinned);
  const states = {
    running: a.isRunning,
    idle: !a.isRunning,
    removable: !a.isMain,
    shareable: !!a.canShare && !a.isRunning,
    shared: a.shareStatus === 'on' || a.shareStatus === 'partial',
    switchable: runningPeers(a).length > 0,
    syncable: peers.length > 0 || (appKeyOf(a) === 'antigravity' && a.shareStatus === 'on'),
    hasUsage: appKeyOf(a) !== 'cursor',
    configSyncable: appKeyOf(a) !== 'cursor' || !a.isMain,
    movable: sameBucketPeers.length > 0,
  };
  states.shareAny = states.shareable || states.shared;
  const syncLabel = $('menuSyncLabel');
  if (syncLabel) {
    if (appKeyOf(a) === 'antigravity' && a.shareStatus === 'on') {
      syncLabel.textContent = '立即同步项目与会话';
    } else if (appKeyOf(a) === 'codex' && a.shareStatus === 'on') {
      syncLabel.textContent = '同步工作区信任…';
    } else {
      syncLabel.textContent = '同步会话…';
    }
  }
  const pinLabel = $('menuPinLabel');
  if (pinLabel) pinLabel.textContent = a.pinned ? '取消置顶' : '置顶这个账号';
  const cfgLabel = $('menuConfigSyncLabel');
  if (cfgLabel) {
    cfgLabel.textContent = appKeyOf(a) === 'cursor'
      ? '同步设置（settings / 快捷键）'
      : a.isMain ? '把 MCP / Skills / 规则同步给副账号' : '同步 MCP / Skills / 规则';
  }
  menu.querySelectorAll('[data-when]').forEach((el) => {
    el.hidden = !states[el.dataset.when];
  });

  menu.hidden = false;
  const r = anchorEl.getBoundingClientRect();
  const mw = menu.offsetWidth || 224;
  const mh = menu.offsetHeight || 280;
  let x = r.right - mw;
  let y = r.bottom + 6;
  if (y + mh > window.innerHeight - 10) y = Math.max(10, r.top - mh - 6);
  if (x < 10) x = 10;
  menu.style.left = `${x}px`;
  menu.style.top = `${y}px`;
}

function closeMenu() {
  $('menu').hidden = true;
  menuAccountId = null;
  lastMenuAnchor = null;
}

// ---------------------------------------------------------------- 弹窗
let modalResolve = null;
let modalAllowEmpty = false;

function showModal({
  title,
  desc,
  value,
  placeholder,
  okText = '确定',
  cancelText = '取消',
  choices,
  confirm = false,
  dangerOk = false,
  allowEmpty = false,
  secret = false,
}) {
  return new Promise((resolve) => {
    modalResolve = resolve;
    modalAllowEmpty = allowEmpty;
    $('modalTitle').textContent = title;

    const descEl = $('modalDesc');
    descEl.hidden = !desc;
    descEl.textContent = desc || '';

    const input = $('modalInput');
    const bodyEl = $('modalBody');
    const okBtn = $('modalOk');
    const cancelBtn = $('modalCancel');
    okBtn.textContent = okText;
    cancelBtn.textContent = cancelText;
    okBtn.classList.toggle('danger-solid', !!dangerOk);

    if (choices) {
      input.hidden = true;
      bodyEl.hidden = false;
      bodyEl.innerHTML = `<div class="choice">${choices
        .map((c, i) => {
          const cls = [i === 0 ? 'sel' : '', c.danger ? 'danger' : ''].filter(Boolean).join(' ');
          return `<button data-i="${i}" class="${cls}" type="button">${escapeHtml(c.label)}</button>`;
        })
        .join('')}</div>`;
      bodyEl.querySelectorAll('button').forEach((b) => {
        b.addEventListener('click', () => {
          bodyEl.querySelectorAll('button').forEach((x) => x.classList.remove('sel'));
          b.classList.add('sel');
          const picked = choices[Number(b.dataset.i)];
          okBtn.classList.toggle('danger-solid', !!(picked && picked.danger));
        });
        b.addEventListener('dblclick', () => {
          closeModal({ choice: Number(b.dataset.i) });
        });
      });
      if (choices[0] && choices[0].danger) okBtn.classList.add('danger-solid');
    } else if (confirm) {
      input.hidden = true;
      bodyEl.hidden = true;
      bodyEl.innerHTML = '';
    } else {
      input.hidden = false;
      input.type = secret ? 'password' : 'text';
      bodyEl.hidden = true;
      bodyEl.innerHTML = '';
      input.value = value || '';
      input.placeholder = placeholder || '';
    }

    $('modal').hidden = false;

    if (!choices && !confirm) {
      setTimeout(() => { input.focus(); input.select(); }, 30);
    } else {
      setTimeout(() => { okBtn.focus(); }, 30);
    }
  });
}

function closeModal(result) {
  $('modal').hidden = true;
  const r = modalResolve;
  modalResolve = null;
  if (r) r(result);
}

function modalChoice() {
  const sel = $('modalBody').querySelector('button.sel');
  return sel ? Number(sel.dataset.i) : 0;
}

// ---------------------------------------------------------------- 导航与搜索事件
document.querySelectorAll('.nav-item[data-tab]').forEach((btn) => {
  btn.addEventListener('click', () => {
    closeMenu();
    activeTab = btn.dataset.tab;
    writeStore('cas_tab', activeTab);
    $('list').scrollTop = 0;
    render();
  });
});

document.querySelectorAll('.vt-btn[data-layout]').forEach((btn) => {
  btn.addEventListener('click', () => {
    closeMenu();
    viewLayout = btn.dataset.layout;
    writeStore('cas_layout', viewLayout);
    renderChrome();
  });
});

$('searchInput').addEventListener('input', (e) => {
  searchQuery = e.target.value;
  $('searchClear').hidden = !searchQuery;
  render();
});

$('searchClear').addEventListener('click', () => {
  searchQuery = '';
  $('searchInput').value = '';
  $('searchClear').hidden = true;
  $('searchInput').focus();
  render();
});

// ---------------------------------------------------------------- 全局点击事件
document.addEventListener('click', async (e) => {
  const t = e.target.closest('[data-act]');
  if (!t) {
    if (!$('menu').contains(e.target)) closeMenu();
    return;
  }

  const act = t.dataset.act;
  const id = t.dataset.id || menuAccountId;
  const account = accounts.find((a) => a.id === id);

  switch (act) {
    case 'clearSearch':
      searchQuery = '';
      $('searchInput').value = '';
      $('searchClear').hidden = true;
      render();
      break;

    case 'showAll':
      activeTab = 'all';
      writeStore('cas_tab', activeTab);
      render();
      break;

    case 'addApp':
      closeMenu();
      await doAdd(t.dataset.app);
      break;

    case 'launch':
      closeMenu();
      await doLaunch(account);
      break;

    case 'more':
      if ($('menu').hidden || menuAccountId !== id) {
        openMenu(id, t);
      } else {
        closeMenu();
      }
      break;

    case 'open':
      closeMenu();
      await doOpen(account);
      break;

    case 'restart':
      closeMenu();
      await doRestart(account);
      break;

    case 'close':
      closeMenu();
      await doClose(account);
      break;

    case 'startLogin':
      closeMenu();
      await doLaunch(account);
      break;

    case 'switchTo':
      closeMenu();
      await doSwitchTo(account);
      break;

    case 'openProject':
      closeMenu();
      await run('openProject', () => host('openProject', { id }), '已发出打开请求');
      break;

    case 'syncSessions':
      closeMenu();
      await doSyncAccount(account);
      break;

    case 'syncGroup':
      closeMenu();
      await doSyncGroup(t.dataset.app);
      break;

    case 'syncGroupNow':
      closeMenu();
      await doSyncAntigravityNow(t.dataset.app);
      break;

    case 'usageDetail':
      closeMenu();
      await openUsageModal(account);
      break;

    case 'togglePin':
      closeMenu();
      if (window.__features) await window.__features.togglePin(account);
      break;

    case 'setNote':
      closeMenu();
      if (window.__features) await window.__features.setNote(account);
      break;

    case 'moveUp':
      closeMenu();
      if (window.__features) await window.__features.moveAccount(account, -1);
      break;

    case 'moveDown':
      closeMenu();
      if (window.__features) await window.__features.moveAccount(account, 1);
      break;

    case 'syncToolConfig':
      closeMenu();
      if (window.__features) await window.__features.syncToolConfig(account);
      break;

    case 'switchBestCodex':
      closeMenu();
      if (window.__features) await window.__features.switchBestCodex();
      break;

    case 'closeAll':
      closeMenu();
      if (window.__features) await window.__features.closeAll(t.dataset.app || '');
      break;

    case 'rename':
      closeMenu();
      await doRename(account);
      break;

    case 'copyLogin':
      closeMenu();
      await doCopyLogin(account);
      break;

    case 'importLoginText':
      closeMenu();
      await doImportLoginText(account);
      break;

    case 'exportLogin':
      closeMenu();
      await doExportLogin(account);
      break;

    case 'importLogin':
      closeMenu();
      await doImportLogin(account);
      break;

    case 'openDir':
      closeMenu();
      await run('openDir', () => host('openDir', { id }), '已打开数据目录');
      break;

    case 'copyDir':
      closeMenu();
      await run('copyDir', () => host('copyDir', { id }), '路径已复制到剪贴板');
      break;

    case 'enableShare':
      closeMenu();
      await doShare(account, true);
      break;

    case 'disableShare':
      closeMenu();
      await doShare(account, false);
      break;

    case 'remove':
      closeMenu();
      await doRemove(account);
      break;
  }
});

document.addEventListener('keydown', (e) => {
  const modalOpen = !$('modal').hidden || !$('syncModal').hidden || !$('usageModal').hidden || !$('prefsModal').hidden;
  if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') {
    e.preventDefault();
    if (!modalOpen) {
      $('searchInput').focus();
      $('searchInput').select();
    }
    return;
  }

  const tag = document.activeElement?.tagName;
  if (e.key === '/' && !modalOpen && tag !== 'INPUT' && tag !== 'TEXTAREA' && tag !== 'SELECT') {
    e.preventDefault();
    $('searchInput').focus();
    return;
  }

  if (e.key === 'Escape') {
    if (!$('modal').hidden) { closeModal(null); return; }
    if (!$('prefsModal').hidden) { $('prefsModal').hidden = true; return; }
    if (!$('usageModal').hidden) { closeUsageModal(); return; }
    if (!$('syncModal').hidden) { closeSyncModal(); return; }
    if (!$('menu').hidden) { closeMenu(); return; }
    if (searchQuery) {
      searchQuery = '';
      $('searchInput').value = '';
      $('searchClear').hidden = true;
      render();
      return;
    }
  }

  if (e.key === 'Enter' && !$('modal').hidden) {
    const input = $('modalInput');
    if (!input.hidden) { $('modalOk').click(); }
  }
});

document.addEventListener('contextmenu', (e) => e.preventDefault());
window.addEventListener('resize', closeMenu);
window.addEventListener('blur', closeMenu);

$('btnTheme').addEventListener('click', async () => {
  const next = currentTheme === 'light' ? 'dark' : 'light';
  applyTheme(next);
  settings.theme = next;
  try {
    await host('setSettings', { theme: next });
  } catch (err) {
    toast(String(err.message || err), true);
  }
});

$('btnRefresh').addEventListener('click', async () => {
  const btn = $('btnRefresh');
  const ico = btn.querySelector('.refresh-ico');
  btn.disabled = true;
  if (ico) ico.classList.add('spinning');
  try {
    await run('refresh', async () => {
      await loadSettings();
      await refresh(true);
    }, '状态已刷新');
  } finally {
    btn.disabled = false;
    if (ico) ico.classList.remove('spinning');
  }
});

$('btnAdd').addEventListener('click', () => {
  const preset = ['cursor', 'antigravity', 'codex'].includes(activeTab) ? activeTab : '';
  doAdd(preset);
});

$('btnPrefs').addEventListener('click', () => run('prefs', () => host('openPrefs'), '已打开设置目录'));

$('prefSyncSettings').addEventListener('change', async (e) => {
  settings.syncSettings = e.target.checked;
  await host('setSettings', { syncSettings: settings.syncSettings, syncSession: settings.syncSession });
});

$('prefSyncSession').addEventListener('change', async (e) => {
  settings.syncSession = e.target.checked;
  await host('setSettings', { syncSettings: settings.syncSettings, syncSession: settings.syncSession });
});

$('prefEditorMode').addEventListener('change', async (e) => {
  settings.useClassicWindow = e.target.checked;
  await host('setSettings', {
    syncSettings: settings.syncSettings,
    syncSession: settings.syncSession,
    useClassicWindow: settings.useClassicWindow,
  });
  renderChrome();
  toast(e.target.checked ? '下次启动用编辑器窗口' : '下次启动用 Agent 面板');
});

// 会话共享：每个应用一个总开关（在分组标题上），该应用的所有副账号一起生效。
document.addEventListener('change', async (e) => {
  const input = e.target.closest('[data-share-app]');
  if (!input) return;

  const app = input.dataset.shareApp;
  const spec = SHARE_APPS[app];
  const on = input.checked;
  settings[spec.key] = on;
  await host('setSettings', { [spec.key]: on });

  const targets = accounts.filter((a) => a.app === app && !a.isMain);
  if (!targets.length) {
    renderChrome();
    toast(on ? `已开启共享，添加 ${spec.label} 副账号后生效` : '已关闭共享');
    return;
  }

  const method = on ? 'enableShare' : 'disableShare';
  const busy = [];
  const failed = [];
  for (const a of targets) {
    if (a.isRunning) { busy.push(a.name); continue; }
    try {
      await host(method, { id: a.id });
    } catch (err) {
      failed.push(`${a.name}：${err.message || err}`);
    }
  }

  await refresh(true);
  if (failed.length) {
    toast(failed[0], true);
  } else if (busy.length) {
    toast(on
      ? `已开启；${busy.join('、')} 正在运行，下次启动时自动接入`
      : `已关闭；${busy.join('、')} 正在运行，关掉后在「⋯」菜单里撤销共享`);
  } else {
    toast(on ? '已开启会话共享，副账号现在能看到的会话和主账号一致' : '已关闭会话共享');
  }
});

$('modalCancel').addEventListener('click', () => closeModal(null));
$('modalOk').addEventListener('click', () => {
  const input = $('modalInput');
  if (input.hidden) { closeModal({ choice: modalChoice() }); return; }
  const v = input.value.trim();
  if (!v && !modalAllowEmpty) { input.focus(); return; }
  closeModal({ text: v });
});
$('modal').addEventListener('click', (e) => {
  if (e.target === $('modal')) closeModal(null);
});

// ---------------------------------------------------------------- 业务动作
async function run(label, fn, okMsg) {
  try {
    await fn();
    if (okMsg) toast(okMsg);
  } catch (err) {
    const msg = String(err.message || err);
    if (msg) toast(msg, true);
  }
}

async function doLaunch(account) {
  if (!account) return;
  try {
    const res = await host('launch', { id: account.id });
    if (res && res.message) toast(res.message);
    else if (!account.isRunning) toast(`正在启动「${account.name}」…`);
    setTimeout(() => refresh(false).catch(() => {}), 2600);
    setTimeout(() => refresh(true).catch(() => {}), 6000);
  } catch (err) {
    toast(String(err.message || err), true);
  }
}

async function doClose(account) {
  if (!account) return;
  const isCodex = account.app === 'codex';
  const r = await showModal({
    title: `关闭「${account.name}」的实例？`,
    desc: isCodex
      ? 'Codex 关窗口只是隐藏到托盘，不会真的退出，所以这里会直接结束它的进程。'
      : '会先请求它自己退出，没保存的内容有机会保存；如果几秒内没退出，就直接结束进程。',
    confirm: true,
    okText: '关闭实例',
    dangerOk: true,
  });
  if (!r) return;
  try {
    const res = await host('close', { id: account.id });
    toast((res && res.message) || `已关闭「${account.name}」`);
    await refresh(false);
  } catch (err) {
    toast(String(err.message || err), true);
  }
}

async function doOpen(account) {
  if (!account) return;
  try {
    const res = await host('open', { id: account.id });
    if (res && res.message) toast(res.message);
  } catch (err) {
    const msg = String(err.message || err);
    if (msg.includes('没有在运行')) {
      await doLaunch(account);
      return;
    }
    toast(msg, true);
  }
}

async function doRestart(account) {
  if (!account) return;
  const isCodex = account.app === 'codex';
  const r = await showModal({
    title: `重启「${account.name}」的实例？`,
    desc: isCodex
      ? '先结束现在的进程，再按当前设置重新启动。'
      : '先关掉现在这个进程（有未保存内容会先提示保存），再按当前设置重新启动。',
    confirm: true,
    okText: '重启',
  });
  if (!r) return;
  try {
    toast(`正在重启「${account.name}」…`);
    await host('restart', { id: account.id });
    await refresh(false);
  } catch (err) {
    toast(String(err.message || err), true);
  }
}

async function doAdd(presetApp) {
  let app = ['antigravity', 'cursor', 'codex'].includes(presetApp) ? presetApp : '';
  if (!app) {
    const pick = await showModal({
      title: '添加到哪个应用？',
      choices: [{ label: 'Cursor' }, { label: 'Antigravity' }, { label: 'Codex' }],
      okText: '下一步',
    });
    if (!pick) return;
    app = pick.choice === 1 ? 'antigravity' : pick.choice === 2 ? 'codex' : 'cursor';
  }
  const r = await showModal({
    title: '给这个账号起个名字',
    value: suggestName(),
    placeholder: '例如：公司号 / 个人号',
    okText: '创建',
  });
  if (!r) return;
  try {
    const created = await host('add', { name: r.text, app });
    await refresh(false);
    const hints = {
      antigravity: '现在启动它并登录另一个 Google 账号吗？\n这是独立进程，登录不会顶掉主账号。',
      codex: '现在启动它并登录另一个账号吗？\n会用独立的登录目录，不会顶掉主账号。',
      cursor: '现在启动它并登录第二个账号吗？\n启动后在 Cursor 里点右上角头像 → Sign In 完成登录。',
    };
    const ask = await showModal({
      title: `已创建「${created.name}」`,
      desc: hints[app],
      confirm: true,
      okText: '立即启动',
      cancelText: '稍后',
    });
    if (ask) {
      const full = accounts.find((a) => a.id === created.id) || created;
      await doLaunch(full);
    }
  } catch (err) {
    toast(String(err.message || err), true);
  }
}

async function doRename(account) {
  if (!account) return;
  const r = await showModal({
    title: '重命名账号',
    value: account.name,
    okText: '保存',
  });
  if (!r) return;
  try {
    await host('rename', { id: account.id, name: r.text });
    await refresh(false);
    toast('已重命名');
  } catch (err) {
    toast(String(err.message || err), true);
  }
}

async function doShare(account, enable) {
  if (!account) return;

  if (account.isRunning) {
    toast(`「${account.name}」正在运行，先关闭它再${enable ? '开启' : '撤销'}共享。`, true);
    return;
  }

  const descs = account.app === 'codex'
    ? {
      on: '这个账号的 sessions、archived_sessions 和会话库会改用主账号的那一份，之后两边看到的是同一批会话，额度用完换个账号接着聊。\n'
        + '登录、额度和 config.toml 仍然各自独立；主账号信任过的工作区会同步过来。\n'
        + '这个账号已有的会话会先并入主账号，原目录改名成 *.bak-时间戳 保留。',
      off: '摘掉指向主账号的链接，这个账号恢复用共享之前的会话。\n'
        + '共享期间新建的会话留在主账号那边，主账号和其他共享账号仍然能看到。',
    }
    : {
      on: '这个账号的 conversations、brain 和 annotations 会指向主账号的那一份，之后两边看到的是同一批会话。\n'
        + '项目列表后台实时双向同步：主账号和副账号新建的项目会自动互相同步（剥离授权）。\n'
        + '这个账号已有的会话会先并入主账号，原目录仍改名成 *.bak-时间戳 保留；窗口、登录、权限和额度各自独立。',
      off: '摘掉指向主账号的链接，这个账号恢复用自己独立的会话目录。\n'
        + '如果之前留下过 *.bak-时间戳 的备份目录，会还原成原目录。',
    };
  const desc = enable ? descs.on : descs.off;

  const r = await showModal({
    title: `${enable ? '开启' : '撤销'}「${account.name}」的会话共享？`,
    desc,
    confirm: true,
    okText: enable ? '开启共享' : '撤销共享',
    dangerOk: !enable,
  });
  if (!r) return;

  try {
    const res = await host(enable ? 'enableShare' : 'disableShare', { id: account.id });
    if (res && res.message) toast(res.message);
    await refresh(true);
  } catch (err) {
    toast(String(err.message || err), true);
  }
}

function sameAppPeers(account) {
  const app = appKeyOf(account);
  return accounts.filter((o) => appKeyOf(o) === app && o.id !== account.id);
}

function runningPeers(account) {
  const app = appKeyOf(account);
  return accounts.filter((o) => appKeyOf(o) === app && o.id !== account.id && o.isRunning);
}

async function doSwitchTo(account) {
  if (!account) return;

  const peers = runningPeers(account);
  const names = peers.map((o) => `「${o.name}」`).join('');
  const shared = account.isMain
    ? peers.every((o) => o.shareStatus === 'on')
    : account.shareStatus === 'on';
  const lines = [`会先关闭 ${names}，再${account.isRunning ? '切到' : '启动'}「${account.name}」。`];
  if (SHARE_APPS[account.app] && !shared) {
    lines.push('提示：这两个账号没有共享会话，切过去后看不到原来那边的会话。可以在分组标题上打开「共享会话」。');
  }

  const r = await showModal({
    title: `切换到「${account.name}」？`,
    desc: lines.join('\n'),
    confirm: true,
    okText: '立即切换',
  });
  if (!r) return;

  try {
    const res = await host('switchTo', { id: account.id });
    toast((res && res.message) || `已切换到「${account.name}」`);
  } catch (err) {
    toast(String(err.message || err), true);
  }
  await refresh();
}

async function doRemove(account) {
  if (!account) return;

  const hasData = account.dataDirExists;
  const r = hasData
    ? await showModal({
        title: `移除「${account.name}」？`,
        desc: '删除数据目录会连带删掉这个账号的聊天记录和登录状态，无法恢复。',
        choices: [{ label: '仅从列表移除' }, { label: '同时删除数据目录', danger: true }],
        okText: '确定移除',
      })
    : await showModal({
        title: `移除「${account.name}」？`,
        desc: '仅从这个列表里移除。',
        confirm: true,
        okText: '移除',
        dangerOk: true,
      });
  if (!r) return;

  const deleteData = hasData && r.choice === 1;
  try {
    await host('remove', { id: account.id, deleteData });
    await refresh(false);
    toast(deleteData ? '已移除账号并删除数据' : '已移除账号');
  } catch (err) {
    toast(String(err.message || err), true);
  }
}

function suggestName() {
  const used = new Set(accounts.map((a) => a.name));
  for (let i = 2; i < 100; i++) {
    const c = `账号 ${i}`;
    if (!used.has(c)) return c;
  }
  return '新账号';
}

// ---------------------------------------------------------------- 登录信息复制 / 导出 / 还原
async function doCopyLogin(account) {
  if (!account) return;
  if (!account.hasLogin) {
    toast(`「${account.name}」还没有登录信息。先启动并登录一次。`, true);
    return;
  }
  await run('copyLogin', async () => {
    const res = await host('copyLogin', { id: account.id });
    toast((res && res.message) || '登录信息已复制到剪贴板');
  });
}

async function doImportLoginText(account) {
  if (!account) return;

  if (account.isRunning) {
    toast(`「${account.name}」正在运行，先关闭它再还原。`, true);
    return;
  }

  const isCodex = appKeyOf(account) === 'codex';
  const ok = await showModal({
    title: `从剪贴板还原到「${account.name}」？`,
    desc: isCodex
      ? '剪贴板里应该是 auth.json 的内容（Codex 的「复制登录信息」给的就是它），或本工具导出的登录信息。'
      : '剪贴板里应该是本工具「复制登录信息」得到的内容。',
    confirm: true,
    okText: '还原',
  });
  if (!ok) return;

  await run('importLoginText', async () => {
    const res = await host('importLoginText', { id: account.id });
    if (res && res.message) toast(res.message);
    await refresh(true);
  });
}

async function doExportLogin(account) {
  if (!account) return;

  const r = await showModal({
    title: `导出「${account.name}」的登录信息`,
    desc: '文件里是明文 token，可以还原到另一台机器上免登录使用。'
      + '\n设一个密码会用 AES-GCM 加密，不设则明文保存——明文文件谁拿到谁就能登录这个账号。',
    placeholder: '密码（留空 = 不加密）',
    okText: '继续导出',
    allowEmpty: true,
    secret: true,
  });
  if (!r) return;

  await run('exportLogin', async () => {
    const res = await host('exportLogin', { id: account.id, password: r.text });
    if (res && res.message) toast(res.message);
  });
}

async function doImportLogin(account) {
  if (!account) return;

  if (account.isRunning) {
    toast(`「${account.name}」正在运行，先关闭它再还原。`, true);
    return;
  }

  let picked;
  try {
    picked = await host('pickLoginFile');
  } catch (err) {
    toast(String(err.message || err), true);
    return;
  }
  if (!picked || !picked.path) return;

  const appKey = appKeyOf(account);
  if (picked.app !== appKey) {
    toast(`这是 ${picked.appLabel} 的登录信息，不能还原到 ${appKey} 的账号。`, true);
    return;
  }

  const ok = await showModal({
    title: `还原到「${account.name}」？`,
    desc: `${picked.appLabel} · ${picked.email || '未知邮箱'}${picked.plan ? ' · ' + picked.plan : ''}`
      + `\n导出于 ${picked.exportedAt || '未知时间'}${picked.encrypted ? '（已加密）' : '（未加密）'}`
      + `\n当前这个账号的登录信息会被覆盖。`,
    confirm: true,
    okText: '覆盖还原',
  });
  if (!ok) return;

  let password = '';
  if (picked.encrypted) {
    const pwd = await showModal({
      title: '输入导出时设置的密码',
      placeholder: '密码',
      okText: '还原',
      secret: true,
    });
    if (!pwd) return;
    password = pwd.text;
  }

  await run('importLogin', async () => {
    const res = await host('importLogin', { id: account.id, path: picked.path, password });
    if (res && res.message) toast(res.message);
    await refresh(true);
  });
}

// ---------------------------------------------------------------- 点击同步会话
const syncState = {
  app: 'cursor',
  sourceId: '',
  targetId: '',
  items: [],
  selected: new Set(),
  filter: '',
  targetRunning: false,
  targetInitialized: true,
  loading: false,
  busy: false,
  loadSeq: 0,
};

async function doSyncAccount(account) {
  if (!account) return;
  const app = appKeyOf(account);
  if (app === 'antigravity' && account.shareStatus === 'on') {
    await run('syncAntigravity', async () => {
      const res = await host('syncAntigravitySessions', { targetId: account.id });
      if (res && res.message) toast(res.message);
      await refresh(true);
    });
    return;
  }
  openSyncModal(app, account.id);
}

async function doSyncGroup(appKey) {
  const list = accounts.filter((a) => appKeyOf(a) === appKey);
  if (list.length < 2) {
    toast('至少需要 2 个账号才能同步会话。', true);
    return;
  }
  const preferredTarget = list.find((a) => !a.isMain) || list[0];
  openSyncModal(appKey, preferredTarget.id);
}

async function doSyncAntigravityNow(appKey) {
  const list = accounts.filter((a) => appKeyOf(a) === (appKey || 'antigravity'));
  const main = list.find((a) => a.isMain) || list[0];
  if (!main) return;
  await run('syncAntigravityNow', async () => {
    const res = await host('syncAntigravitySessions', { targetId: main.id });
    if (res && res.message) toast(res.message);
    await refresh(true);
  });
}

function formatSyncTime(ms) {
  if (!ms || ms <= 0) return '';
  const d = new Date(ms);
  if (Number.isNaN(d.getTime())) return '';
  const pad = (n) => String(n).padStart(2, '0');
  const now = new Date();
  const sameYear = d.getFullYear() === now.getFullYear();
  return sameYear
    ? `${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}`
    : `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
}

function syncStatusLabel(status) {
  if (status === 'new') return '新会话';
  if (status === 'updated') return '有更新';
  return '已同步';
}

function openSyncModal(appKey, preferredTargetId) {
  const list = accounts.filter((a) => appKeyOf(a) === appKey);
  if (list.length < 2) {
    toast('至少需要 2 个同应用账号才能同步会话。', true);
    return;
  }

  const target = list.find((a) => a.id === preferredTargetId) || list.find((a) => !a.isMain) || list[0];
  const source = list.find((a) => a.id !== target.id && a.isMain) || list.find((a) => a.id !== target.id);

  syncState.app = appKey;
  syncState.sourceId = source.id;
  syncState.targetId = target.id;
  syncState.items = [];
  syncState.selected = new Set();
  syncState.filter = '';
  syncState.loading = false;
  syncState.busy = false;
  syncState.targetRunning = !!target.isRunning;
  syncState.targetInitialized = true;

  const appMeta = APP_MAP[appKey] || APPS[0];
  $('syncModalTitle').textContent = `同步 ${appMeta.title} 会话`;
  $('syncModalSub').textContent = appKey === 'cursor'
    ? '从来源账号只读提取选定会话与界面状态到目标账号，绝不触碰登录凭证。'
    : appKey === 'antigravity'
      ? '按会话 UUID 增量复制缺失对话并双向同步项目清单，保留目标已有内容。'
      : '增量合并来源账号的新会话与信任工作区，只增不改，保留目标已有会话。';

  const optHtml = list
    .map((a) => {
      const suffix = a.isMain ? '（默认）' : (a.isRunning ? '（运行中）' : '');
      return `<option value="${escapeHtml(a.id)}">${escapeHtml(a.name + suffix)}</option>`;
    })
    .join('');

  $('syncSourceSelect').innerHTML = optHtml;
  $('syncTargetSelect').innerHTML = optHtml;
  $('syncSourceSelect').value = syncState.sourceId;
  $('syncTargetSelect').value = syncState.targetId;
  $('syncFilterInput').value = '';
  $('syncIncludeUi').checked = true;

  $('syncCursorPanel').hidden = appKey !== 'cursor';
  $('syncSimplePanel').hidden = appKey === 'cursor';
  $('syncModal').hidden = false;

  refreshSyncPairState();
}

function closeSyncModal() {
  if (syncState.busy) return;
  $('syncModal').hidden = true;
}

function refreshSyncPairState() {
  const src = accounts.find((a) => a.id === syncState.sourceId);
  const dst = accounts.find((a) => a.id === syncState.targetId);
  if (!src || !dst) return;

  syncState.targetRunning = !!dst.isRunning;

  if (syncState.app === 'cursor') {
    loadCursorSyncList();
  } else {
    syncState.targetInitialized = true;
    const bothShared = src.shareStatus === 'on' && dst.shareStatus === 'on'
      || (src.isMain && dst.shareStatus === 'on')
      || (dst.isMain && src.shareStatus === 'on');

    if (syncState.app === 'antigravity') {
      $('syncSimpleDesc').textContent = bothShared
        ? `「${src.name}」与「${dst.name}」已开启实时会话共享。点击「开始同步」将立刻双向对账项目清单，并把历史 *.bak-* 备份里遗留的旧会话补进共享目录。`
        : `将把「${src.name}」中「${dst.name}」还没有的会话（conversations / brain / annotations）增量复制过去，并同步项目清单（剥离命令授权）。不会覆盖目标已有会话。`;
    } else {
      $('syncSimpleDesc').textContent = bothShared
        ? `「${src.name}」与「${dst.name}」已开启实时会话共享。点击「开始同步」将补充「${src.name}」信任过的工作区到「${dst.name}」的 config.toml。`
        : `将把「${src.name}」中「${dst.name}」还没有的会话（rollout 文件与 SQLite 线程表）增量合并过去，并补充信任过的工作区。`;
    }
    updateSyncControls();
  }
}

async function loadCursorSyncList() {
  const seq = ++syncState.loadSeq;
  syncState.loading = true;
  syncState.items = [];
  syncState.selected = new Set();
  $('syncConvList').innerHTML = '<div class="sync-empty">正在读取来源账号的会话列表…</div>';
  updateSyncControls();

  try {
    const res = await host('listCursorSessions', {
      sourceId: syncState.sourceId,
      targetId: syncState.targetId,
      limit: 60,
    });
    if (seq !== syncState.loadSeq) return;
    syncState.items = Array.isArray(res?.items) ? res.items : [];
    syncState.targetRunning = !!res?.targetRunning;
    syncState.targetInitialized = res?.targetInitialized !== false;
  } catch (err) {
    if (seq !== syncState.loadSeq) return;
    $('syncConvList').innerHTML = `<div class="sync-empty">读取失败：${escapeHtml(err.message || err)}</div>`;
  } finally {
    if (seq === syncState.loadSeq) {
      syncState.loading = false;
      renderSyncConvList();
      updateSyncControls();
    }
  }
}

function visibleSyncItems() {
  const q = syncState.filter.trim().toLowerCase();
  if (!q) return syncState.items;
  return syncState.items.filter((i) =>
    String(i.name || '').toLowerCase().includes(q)
    || String(i.workspaceName || '').toLowerCase().includes(q)
    || String(i.subtitle || '').toLowerCase().includes(q));
}

function renderSyncConvList() {
  if (syncState.loading) return;
  const listEl = $('syncConvList');
  if (!syncState.items.length) {
    listEl.innerHTML = '<div class="sync-empty">来源账号暂无可同步的会话（仍可仅勾选上方合并界面状态）。</div>';
    updateSyncStats();
    return;
  }

  const visible = visibleSyncItems();
  if (!visible.length) {
    listEl.innerHTML = '<div class="sync-empty">没有匹配筛选条件的会话。</div>';
    updateSyncStats();
    return;
  }

  listEl.innerHTML = visible
    .map((item) => {
      const checked = syncState.selected.has(item.composerId);
      const time = formatSyncTime(item.lastUpdatedAt || item.createdAt);
      const badgeCls = item.syncStatus === 'new' ? 'new' : item.syncStatus === 'updated' ? 'updated' : 'synced';
      return `
        <label class="sync-row ${checked ? 'checked' : ''}" data-cid="${escapeHtml(item.composerId)}">
          <input type="checkbox" ${checked ? 'checked' : ''} data-sync-cid="${escapeHtml(item.composerId)}" />
          <div class="sync-row-main">
            <div class="sync-row-title" title="${escapeHtml(item.name)}">${escapeHtml(item.name)}</div>
            <div class="sync-row-meta">
              <span class="sync-ws" title="${escapeHtml(item.workspaceName)}">${escapeHtml(item.workspaceName)}</span>
              ${time ? `<span>${escapeHtml(time)}</span>` : ''}
            </div>
          </div>
          <span class="sync-badge ${badgeCls}">${syncStatusLabel(item.syncStatus)}</span>
        </label>`;
    })
    .join('');

  updateSyncStats();
}

function updateSyncStats() {
  const unsynced = syncState.items.filter((i) => i.syncStatus !== 'synced').length;
  $('syncConvStats').textContent =
    `共 ${syncState.items.length} 条最近会话（${unsynced} 条未同步/有更新） · 已选 ${syncState.selected.size} 条`;
}

function updateSyncControls() {
  const dst = accounts.find((a) => a.id === syncState.targetId);
  const needStop = syncState.app !== 'antigravity';
  const warnEl = $('syncWarn');
  const warnText = $('syncWarnText');
  const stopBtn = $('syncStopTarget');

  let blocked = false;
  if (needStop && syncState.targetRunning) {
    warnEl.hidden = false;
    warnText.textContent = `目标账号「${dst ? dst.name : ''}」正在运行，必须先关闭它再同步（防止数据库与配置被覆盖）。`;
    stopBtn.hidden = false;
    stopBtn.disabled = syncState.busy;
    blocked = true;
  } else if (syncState.app === 'cursor' && !syncState.targetInitialized) {
    warnEl.hidden = false;
    warnText.textContent = `目标账号「${dst ? dst.name : ''}」尚未初始化，请先启动它一次再同步会话。`;
    stopBtn.hidden = true;
    blocked = true;
  } else {
    warnEl.hidden = true;
    stopBtn.hidden = true;
  }

  const okBtn = $('syncOk');
  const cursorNothingSelected =
    syncState.app === 'cursor' && syncState.selected.size === 0 && !$('syncIncludeUi').checked;
  okBtn.disabled = syncState.busy || syncState.loading || blocked || cursorNothingSelected;
  okBtn.textContent = syncState.busy ? '同步中…' : '开始同步';

  if (syncState.app === 'cursor') {
    updateSyncStats();
  }
}

$('syncSourceSelect').addEventListener('change', (e) => {
  const next = e.target.value;
  if (next === syncState.targetId) {
    syncState.targetId = syncState.sourceId;
    $('syncTargetSelect').value = syncState.targetId;
  }
  syncState.sourceId = next;
  refreshSyncPairState();
});

$('syncTargetSelect').addEventListener('change', (e) => {
  const next = e.target.value;
  if (next === syncState.sourceId) {
    syncState.sourceId = syncState.targetId;
    $('syncSourceSelect').value = syncState.sourceId;
  }
  syncState.targetId = next;
  refreshSyncPairState();
});

$('syncFilterInput').addEventListener('input', (e) => {
  syncState.filter = e.target.value;
  renderSyncConvList();
});

$('syncIncludeUi').addEventListener('change', updateSyncControls);

$('syncConvList').addEventListener('change', (e) => {
  const cb = e.target.closest('input[data-sync-cid]');
  if (!cb) return;
  const cid = cb.dataset.syncCid;
  if (cb.checked) syncState.selected.add(cid);
  else syncState.selected.delete(cid);
  const row = cb.closest('.sync-row');
  if (row) row.classList.toggle('checked', cb.checked);
  updateSyncControls();
});

$('syncPickUnsynced').addEventListener('click', () => {
  for (const item of visibleSyncItems()) {
    if (item.syncStatus !== 'synced') syncState.selected.add(item.composerId);
  }
  renderSyncConvList();
  updateSyncControls();
});

$('syncPickAll').addEventListener('click', () => {
  for (const item of visibleSyncItems()) {
    syncState.selected.add(item.composerId);
  }
  renderSyncConvList();
  updateSyncControls();
});

$('syncPickNone').addEventListener('click', () => {
  syncState.selected.clear();
  renderSyncConvList();
  updateSyncControls();
});

$('syncStopTarget').addEventListener('click', async () => {
  const dst = accounts.find((a) => a.id === syncState.targetId);
  if (!dst) return;
  syncState.busy = true;
  updateSyncControls();
  try {
    await host('close', { id: dst.id });
    await refresh(false);
    syncState.targetRunning = false;
    toast(`已关闭「${dst.name}」，现在可以同步了`);
    refreshSyncPairState();
  } catch (err) {
    toast(String(err.message || err), true);
  } finally {
    syncState.busy = false;
    updateSyncControls();
  }
});

$('syncCancel').addEventListener('click', closeSyncModal);
$('syncCloseBtn').addEventListener('click', closeSyncModal);
$('syncModal').addEventListener('click', (e) => {
  if (e.target === $('syncModal')) closeSyncModal();
});

$('syncOk').addEventListener('click', async () => {
  if (syncState.busy) return;
  syncState.busy = true;
  updateSyncControls();

  try {
    let res;
    if (syncState.app === 'cursor') {
      res = await host('syncCursorSessions', {
        sourceId: syncState.sourceId,
        targetId: syncState.targetId,
        composerIds: Array.from(syncState.selected),
        includeUiState: $('syncIncludeUi').checked,
      });
    } else if (syncState.app === 'antigravity') {
      res = await host('syncAntigravitySessions', {
        sourceId: syncState.sourceId,
        targetId: syncState.targetId,
      });
    } else {
      res = await host('syncCodexSessions', {
        sourceId: syncState.sourceId,
        targetId: syncState.targetId,
      });
    }

    if (res && res.message) toast(res.message);
    syncState.busy = false;
    $('syncModal').hidden = true;
    await refresh(true);
  } catch (err) {
    toast(String(err.message || err), true);
    syncState.busy = false;
    updateSyncControls();
  }
});

// ---------------------------------------------------------------- 纯离线用量详情弹窗
let usageAccountId = null;

function formatResetCountdown(unixSec) {
  if (!unixSec || unixSec <= 0) return '';
  const diffSec = unixSec - Math.floor(Date.now() / 1000);
  const dtStr = formatSyncTime(unixSec * 1000);
  if (diffSec <= 0) {
    return dtStr ? `已于 ${dtStr} 过重置时间（待下次对话更新）` : '已过重置时间';
  }
  const days = Math.floor(diffSec / 86400);
  const hours = Math.floor((diffSec % 86400) / 3600);
  const mins = Math.floor((diffSec % 3600) / 60);
  const rel = days > 0 ? `${days} 天 ${hours} 小时后重置`
    : hours > 0 ? `${hours} 小时 ${mins} 分钟后重置`
      : `${Math.max(1, mins)} 分钟后重置`;
  return dtStr ? `${rel} · ${dtStr}` : rel;
}

function closeUsageModal() {
  $('usageModal').hidden = true;
  usageAccountId = null;
}

async function openUsageModal(account) {
  if (!account || appKeyOf(account) === 'cursor') return;
  usageAccountId = account.id;
  $('usageModalTitle').textContent = `${account.name} · 离线用量`;
  $('usageModalSub').textContent = `${APP_MAP[appKeyOf(account)]?.title || account.app}${account.displayEmail && account.hasLogin ? ' · ' + account.displayEmail : ''}`;
  $('usageModalBody').innerHTML = '<div class="sync-empty">正在离线扫描本地会话日志…</div>';
  $('usageModal').hidden = false;
  await loadUsageDetail(account.id);
}

async function loadUsageDetail(id) {
  const rescanBtn = $('usageRescanBtn');
  rescanBtn.disabled = true;
  try {
    const data = await host('getUsageDetail', { id });
    if (usageAccountId !== id) return;
    renderUsageDetail(data);
    await refresh(false);
  } catch (err) {
    if (usageAccountId !== id) return;
    $('usageModalBody').innerHTML = `<div class="sync-empty">统计失败：${escapeHtml(err.message || err)}</div>`;
  } finally {
    rescanBtn.disabled = false;
  }
}

function renderUsageDetail(d) {
  const parts = [];

  if (d.quota && Array.isArray(d.quota.windows) && d.quota.windows.length > 0) {
    const observed = d.quota.observedAtUnix ? `日志时间 ${formatSyncTime(d.quota.observedAtUnix * 1000)}` : '';
    const winHtml = d.quota.windows.map((w) => {
      const rem = Math.max(0, Math.min(100, Number(w.remainingPercent || 0)));
      const used = Math.max(0, Math.min(100, Number(w.usedPercent || 0)));
      const tone = quotaTone(rem, !!w.expired);
      const fillPct = w.expired ? 100 : rem;
      const pctText = w.expired ? '窗口已重置（待下次对话更新）' : `剩余 ${rem}%（已用 ${used}%）`;
      const resetText = formatResetCountdown(w.resetsAtUnix);
      return `
        <div class="usage-q-item">
          <div class="usage-q-top">
            <span>${escapeHtml(w.label)} 限额窗口</span>
            <span class="usage-pct ${tone}">${escapeHtml(pctText)}</span>
          </div>
          <div class="usage-bar"><div class="usage-bar-fill ${tone}" style="width:${fillPct}%"></div></div>
          ${resetText ? `<div class="usage-q-reset">${escapeHtml(resetText)}</div>` : ''}
        </div>`;
    }).join('');

    const extra = d.quota.unlimited
      ? '<div class="usage-q-reset">Credits：无限制</div>'
      : d.quota.creditsBalance
        ? `<div class="usage-q-reset">Credits 余额：${escapeHtml(d.quota.creditsBalance)}</div>`
        : '';

    parts.push(`
      <section>
        <div class="usage-sec-title">
          <span>本地限额记录</span>
          <span class="usage-sec-sub">${escapeHtml(observed)}</span>
        </div>
        <div class="usage-quota-box">${winHtml}${extra}</div>
      </section>`);
  } else if (d.quotaNote) {
    parts.push(`<p class="usage-note">${escapeHtml(d.quotaNote)}</p>`);
  }

  const tb = d.todayBreakdown || {};
  const ab = d.allTimeBreakdown || {};
  const bk = tb.total > 0 ? tb : ab;
  const bkPrefix = tb.total > 0 ? '今日拆分：' : '累计拆分：';
  const chips = [];
  if (bk.input > 0) chips.push(`输入 ${formatTokens(bk.input)}`);
  if (bk.cachedInput > 0) chips.push(`缓存读 ${formatTokens(bk.cachedInput)}`);
  if (bk.output > 0) chips.push(`输出 ${formatTokens(bk.output)}`);
  if (bk.reasoning > 0) chips.push(`思考 ${formatTokens(bk.reasoning)}`);

  parts.push(`
    <section>
      <div class="usage-sec-title"><span>Token 消耗统计</span></div>
      <div class="usage-tiles">
        <div class="usage-tile">
          <div class="usage-tile-lbl">今日消耗</div>
          <div class="usage-tile-val">${escapeHtml(formatTokens(d.todayTokens))}</div>
        </div>
        <div class="usage-tile">
          <div class="usage-tile-lbl">近 7 天</div>
          <div class="usage-tile-val">${escapeHtml(formatTokens(d.weekTokens))}</div>
        </div>
        <div class="usage-tile">
          <div class="usage-tile-lbl">历史累计</div>
          <div class="usage-tile-val">${escapeHtml(formatTokens(d.allTimeTokens))}</div>
        </div>
      </div>
      ${chips.length ? `<div class="usage-breakdown"><span class="usage-chip">${escapeHtml(bkPrefix + chips.join(' · '))}</span></div>` : ''}
    </section>`);

  const days = Array.isArray(d.dailyHistory) ? d.dailyHistory : [];
  if (days.length > 0) {
    const maxDay = Math.max(1, ...days.map((x) => Number(x.total || 0)));
    const todayIso = days[0]?.date;
    const dayRows = days.map((x) => {
      const pct = x.total > 0 ? Math.max(2, Math.round((x.total / maxDay) * 100)) : 0;
      const shortDate = String(x.date || '').slice(5);
      const label = x.date === todayIso ? `${shortDate} 今天` : shortDate;
      const tipParts = [];
      if (x.input > 0) tipParts.push(`输入 ${formatTokens(x.input)}`);
      if (x.cachedInput > 0) tipParts.push(`缓存读 ${formatTokens(x.cachedInput)}`);
      if (x.output > 0) tipParts.push(`输出 ${formatTokens(x.output)}`);
      if (x.reasoning > 0) tipParts.push(`思考 ${formatTokens(x.reasoning)}`);
      return `
        <div class="usage-day-row" title="${escapeHtml(tipParts.join(' · ') || '无记录')}">
          <span class="usage-day-lbl">${escapeHtml(label)}</span>
          <span class="usage-day-bar"><span class="usage-day-fill" style="width:${pct}%"></span></span>
          <span class="usage-day-val">${escapeHtml(formatTokens(x.total))}</span>
        </div>`;
    }).join('');

    parts.push(`
      <section>
        <div class="usage-sec-title"><span>近 7 日消耗分布</span></div>
        <div class="usage-days">${dayRows}</div>
      </section>`);
  }

  if (d.sourceNote) {
    parts.push(`<p class="usage-note">${escapeHtml(d.sourceNote)}</p>`);
  }

  $('usageModalBody').innerHTML = parts.join('');
}

$('usageOk').addEventListener('click', closeUsageModal);
$('usageCloseBtn').addEventListener('click', closeUsageModal);
$('usageModal').addEventListener('click', (e) => {
  if (e.target === $('usageModal')) closeUsageModal();
});
$('usageRescanBtn').addEventListener('click', () => {
  if (usageAccountId) loadUsageDetail(usageAccountId);
});

// ---------------------------------------------------------------- 启动
applyTheme(currentTheme);
renderSkeleton();
(async () => {
  try {
    await loadSettings();
    await refresh(true);
  } catch (err) {
    toast('初始化失败：' + (err.message || err), true);
  }
})();
