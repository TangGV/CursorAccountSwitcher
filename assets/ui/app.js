// ---------------------------------------------------------------- 与 C# 通信
// 通过 WebView2 的 postMessage 走异步请求/响应；C# 侧用 ExecuteScriptAsync 回调。

const pending = new Map();
let seq = 0;

function host(method, arg) {
  return new Promise((resolve, reject) => {
    const id = ++seq;
    pending.set(id, { resolve, reject });
    // app.js 里的 nativeCall 由 C# 注入（AddHostObjectToScript 或 ExecuteScript 回填）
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

// 定时状态推送：C# 每 5 秒推一次，只更新卡片上的状态文字，不重建 DOM。
window.__updateList = function (json) {
  let incoming;
  try { incoming = JSON.parse(json); } catch { return; }
  if (!Array.isArray(incoming) || incoming.length === 0) return;

  // 账号集合变了（增/删）就整体重绘。
  const sameShape =
    incoming.length === accounts.length &&
    incoming.every((a, i) => accounts[i] && accounts[i].id === a.id);

  // 运行 / 后台状态变了，卡片上的按钮组也要跟着变，同样整体重绘。
  // 不重绘的话，进程刚好在两拍之间退出时，卡片会一直挂着「打开 / 重启 / 关闭」。
  // 通知变了也重绘：卡片上会多出一条通知行。
  const sameFlags =
    sameShape &&
    incoming.every((a, i) => {
      const prev = accounts[i];
      return !!a.isRunning === !!prev.isRunning
        && !!a.isHidden === !!prev.isHidden
        && (a.shareBadge || '') === (prev.shareBadge || '')
        && (a.notice ? a.notice.title : '') === (prev.notice ? prev.notice.title : '')
        && (a.notice ? a.notice.at : '') === (prev.notice ? prev.notice.at : '');
    });

  accounts = incoming;

  if (!sameShape || !sameFlags || document.querySelectorAll('#list .card').length !== accounts.length) {
    render();
    return;
  }

  for (const a of accounts) {
    const card = document.querySelector(`.card[data-id="${CSS.escape(a.id)}"]`);
    if (!card) { render(); return; }

    card.classList.toggle('running', !!a.isRunning);
    card.classList.toggle('background', !!a.isHidden);
    card.classList.toggle('unlogged', !!a.isRunning && !a.hasLogin);

    const statusEl = card.querySelector('.status span:last-child');
    if (statusEl && statusEl.textContent !== a.statusText) statusEl.textContent = a.statusText;

    const emailEl = card.querySelector('.email');
    if (emailEl && (emailEl.textContent !== a.displayEmail || emailEl.title !== a.displayEmail)) {
      emailEl.textContent = a.displayEmail;
      emailEl.title = a.displayEmail;
    }

    // 会员标签也可能变（登录后刷新），顺手对齐。
    const planEl = card.querySelector('.tag.plan');
    if (a.membershipText && !planEl) {
      render();
      return;
    }
    if (planEl && planEl.textContent !== a.membershipText) planEl.textContent = a.membershipText;
  }

  renderStats();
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
let prefs = {};
let settings = {
  activeApp: 'cursor',
  useClassicWindow: false,
  syncSettings: true,
  syncSession: true,
  shareAntigravitySessions: false,
  shareCodexSessions: false,
};

const SHARE_APPS = {
  antigravity: {
    label: 'Antigravity',
    key: 'shareAntigravitySessions',
    tip: '让所有副账号与主账号共用同一份会话（conversations / brain / annotations），项目列表双向同步。登录、权限和额度仍然各自独立；同一会话不要两边同时运行。',
  },
  codex: {
    label: 'Codex',
    key: 'shareCodexSessions',
    tip: '让所有副账号与主账号共用同一份会话（sessions / archived_sessions 和会话库），工作区信任同步。登录、额度和 config.toml 仍然各自独立；同一会话不要两边同时运行。',
  },
};

function shareSwitchHtml(app) {
  const spec = SHARE_APPS[app];
  if (!spec) return '';
  return `
        <label class="switch" title="${escapeHtml(spec.tip)}">
          <input type="checkbox" data-share-app="${app}" ${settings[spec.key] ? 'checked' : ''} />
          <span class="track"><span class="knob"></span></span>
          <span class="switch-label">共享会话</span>
        </label>`;
}
let lastMenuAnchor = null;
let menuAccountId = null;

// ---------------------------------------------------------------- 工具
const $ = (id) => document.getElementById(id);

const AVATAR_COLORS = [
  ['#5A8DFF', '#8DB2FF'],
  ['#8B6DF2', '#B09BFF'],
  ['#2FB38A', '#5FD6AE'],
  ['#E08B3C', '#F0AB6A'],
  ['#D45C7A', '#EE8CA4'],
];

function colorFor(name) {
  let h = 0;
  for (const ch of String(name || '')) h = (h * 31 + ch.charCodeAt(0)) & 0x7fffffff;
  return AVATAR_COLORS[h % AVATAR_COLORS.length];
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

// ---------------------------------------------------------------- 渲染
function renderSubtitle() {
  const el = $('subtitle');
  const cursorVer = settings.cursorVersion || settings.installVersion;
  const parts = [
    cursorVer ? `Cursor v${cursorVer}` : '未找到 Cursor',
    settings.antigravityPath ? `Antigravity v${settings.antigravityVersion}` : '未找到 Antigravity',
    settings.codexPath ? `Codex v${settings.codexVersion}` : '未找到 Codex',
  ];
  if (!settings.installPath || !settings.antigravityPath || !settings.codexPath) el.classList.add('warn');
  else el.classList.remove('warn');
  if (settings.otherVersions && settings.otherVersions.length) {
    parts.push(`另检测到 Cursor ${settings.otherVersions.join(' / ')}，已忽略`);
    el.classList.add('warn');
  }
  parts.push(settings.useClassicWindow ? '编辑器模式' : 'Agent 面板模式');
  el.textContent = parts.join('  ·  ');
}

function renderStats() {
  const running = accounts.filter((a) => a.isRunning).length;
  const logged = accounts.filter((a) => a.hasLogin).length;
  const cursorN = accounts.filter((a) => (a.app || 'cursor') === 'cursor').length;
  const agN = accounts.filter((a) => a.app === 'antigravity').length;
  const codexN = accounts.filter((a) => a.app === 'codex').length;
  const parts = [`Cursor ${cursorN}`, `Antigravity ${agN}`, `Codex ${codexN}`, `${logged} 个已登录`];
  if (running) parts.push(`${running} 个实例运行中`);
  $('stats').textContent = parts.join(' · ');
}

function cardHtml(a) {
  const [bg, fg] = colorFor(a.name);

  const planTag = a.membershipText
    ? `<span class="tag plan">${escapeHtml(a.membershipText)}</span>`
    : '';
  const defTag = a.isMain ? '<span class="tag default">默认</span>' : '';
  const shareTag = a.shareBadge
    ? `<span class="tag share" title="${escapeHtml(a.shareDetail || '与主账号共用同一份会话')}">${escapeHtml(a.shareBadge)}</span>`
    : '';

  // 运行中（含窗口已被关到后台）给「打开 / 重启 / 关闭」，未运行时只留「启动」。
  const buttons = a.isRunning
    ? `
        <button class="btn mini ghost" data-act="open" data-id="${escapeHtml(a.id)}" title="把窗口显示出来并切到前台">打开</button>
        <button class="btn mini ghost" data-act="restart" data-id="${escapeHtml(a.id)}" title="关掉这个实例再重新启动">重启</button>
        <button class="btn mini ghost danger" data-act="close" data-id="${escapeHtml(a.id)}" title="结束这个账号的进程">关闭</button>`
    : `
        <button class="btn mini primary btn-launch" data-act="launch" data-id="${escapeHtml(a.id)}">启动</button>`;

  // 最近一条属于这个账号的通知。Windows 自己点 toast 会拉起默认实例，
  // 所以这里直接给一个能跳到正确账号的入口。
  const notice = a.notice
    ? `<button class="notice" data-act="open" data-id="${escapeHtml(a.id)}"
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
    <div class="${cls.join(' ')}" data-id="${escapeHtml(a.id)}">
      <div class="avatar" style="background:${bg}2e;color:${fg}">
        ${escapeHtml(initial(a.name))}
        <span class="ring"></span>
      </div>
      <div class="info">
        <div class="title-row">
          <span class="name" title="${escapeHtml(a.name)}">${escapeHtml(a.name)}</span>
          ${defTag}${planTag}${shareTag}
        </div>
        <div class="email" title="${escapeHtml(a.displayEmail)}">${escapeHtml(a.displayEmail)}</div>
        <div class="status"><span class="dot"></span><span>${escapeHtml(a.statusText)}</span></div>
        ${notice}
      </div>
      <div class="actions">
        ${buttons}
        <button class="btn mini ghost icon" data-act="more" data-id="${escapeHtml(a.id)}" title="更多操作">⋯</button>
      </div>
    </div>`;
}

function groupHtml(app, title, hint) {
  const items = accounts.filter((a) => (a.app || 'cursor') === app);
  const note = items.length <= 1 ? `<div class="group-hint">${escapeHtml(hint)}</div>` : '';
  return `
    <section class="group">
      <div class="group-head">
        <h2>${escapeHtml(title)}</h2>
        <div class="group-tools">${shareSwitchHtml(app)}
          <button class="btn mini ghost" data-act="addApp" data-app="${app}">添加</button>
        </div>
      </div>
      ${items.map(cardHtml).join('')}
      ${note}
    </section>`;
}

function render() {
  const list = $('list');
  const scrollTop = list.scrollTop;
  list.innerHTML = [
    groupHtml('cursor', 'Cursor', '再添加一个账号，就会单独开一个 Cursor 进程。'),
    groupHtml('antigravity', 'Antigravity', '主账号是现在正在用的登录。再添加一个账号，会另开进程，不会顶掉主账号。'),
    groupHtml('codex', 'Codex', '主账号是现在正在用的登录。再添加一个账号会另开窗口，用独立的登录目录，不会顶掉主账号。'),
  ].join('');
  list.scrollTop = scrollTop;
  renderSubtitle();
  renderStats();
}

function renderSkeleton() {
  $('list').innerHTML = '<div class="skeleton"></div><div class="skeleton"></div>';
}

// ---------------------------------------------------------------- 数据
async function refresh(deep = false) {
  accounts = await host('listAccounts', { deep });
  render();
}

async function loadSettings() {
  settings = await host('getSettings');
  $('prefSyncSettings').checked = !!settings.syncSettings;
  $('prefSyncSession').checked = !!settings.syncSession;
  $('prefEditorMode').checked = !!settings.useClassicWindow;
  document.querySelectorAll('[data-share-app]').forEach((el) => {
    el.checked = !!settings[SHARE_APPS[el.dataset.shareApp].key];
  });
  renderSubtitle();
}

// ---------------------------------------------------------------- 菜单
function openMenu(accountId, anchorEl) {
  const menu = $('menu');
  const a = accounts.find((x) => x.id === accountId);
  if (!a) return;

  menuAccountId = accountId;
  lastMenuAnchor = anchorEl;

  // 只显示适用的项
  const states = {
    running: a.isRunning,
    idle: !a.isRunning,
    removable: !a.isMain,
    shareable: !!a.canShare && !a.isRunning,
    shared: a.shareStatus === 'on' || a.shareStatus === 'partial',
    switchable: runningPeers(a).length > 0,
  };
  menu.querySelectorAll('[data-when]').forEach((el) => {
    el.hidden = !states[el.dataset.when];
  });

  menu.hidden = false;
  const r = anchorEl.getBoundingClientRect();
  const mw = menu.offsetWidth || 200;
  const mh = menu.offsetHeight || 260;
  let x = r.right - mw;
  let y = r.bottom + 6;
  if (y + mh > window.innerHeight - 8) y = Math.max(8, r.top - mh - 6);
  if (x < 8) x = 8;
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

function showModal({ title, desc, value, placeholder, okText = '确定', choices, allowEmpty = false, secret = false }) {
  return new Promise((resolve) => {
    modalResolve = resolve;
    modalAllowEmpty = allowEmpty;
    $('modalTitle').textContent = title;

    const descEl = $('modalDesc');
    descEl.hidden = !desc;
    descEl.textContent = desc || '';

    const input = $('modalInput');
    const bodyEl = $('modalBody');
    $('modalOk').textContent = okText;

    if (choices) {
      input.hidden = true;
      bodyEl.hidden = false;
      bodyEl.innerHTML = `<div class="choice">${choices
        .map((c, i) => `<button data-i="${i}" class="${i === 0 ? 'sel' : ''}">${escapeHtml(c.label)}</button>`)
        .join('')}</div>`;
      bodyEl.querySelectorAll('button').forEach((b) => {
        b.addEventListener('click', () => {
          bodyEl.querySelectorAll('button').forEach((x) => x.classList.remove('sel'));
          b.classList.add('sel');
        });
      });
    } else {
      input.hidden = false;
      input.type = secret ? 'password' : 'text';
      bodyEl.hidden = true;
      bodyEl.innerHTML = '';
      input.value = value || '';
      input.placeholder = placeholder || '';
    }

    $('modal').hidden = false;

    if (!choices) {
      setTimeout(() => { input.focus(); input.select(); }, 30);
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

// ---------------------------------------------------------------- 事件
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
  if (e.key === 'Escape') {
    if (!$('modal').hidden) { closeModal(null); return; }
    if (!$('menu').hidden) { closeMenu(); return; }
  }
  if (e.key === 'Enter' && !$('modal').hidden) {
    const input = $('modalInput');
    if (!input.hidden) { $('modalOk').click(); }
  }
});

document.addEventListener('contextmenu', (e) => e.preventDefault());

window.addEventListener('resize', closeMenu);
window.addEventListener('blur', closeMenu);

$('btnRefresh').addEventListener('click', async () => {
  $('btnRefresh').disabled = true;
  try {
    await run('refresh', async () => {
      await loadSettings();
      await refresh(true);
    }, '状态已刷新');
  } finally {
    $('btnRefresh').disabled = false;
  }
});

$('btnAdd').addEventListener('click', () => doAdd());
$('btnPrefs').addEventListener('click', () => run('prefs', () => host('openPrefs'), '已打开设置目录'));

$('prefSyncSettings').addEventListener('change', async (e) => {
  settings.syncSettings = e.target.checked;
  await host('setSettings', { syncSettings: settings.syncSettings, syncSession: settings.syncSession });
});

$('prefSyncSession').addEventListener('change', async (e) => {
  settings.syncSession = e.target.checked;
  await host('setSettings', { syncSettings: settings.syncSettings, syncSession: settings.syncSession });
});

// 会话共享：每个应用一个总开关（在分组标题上），该应用的所有副账号一起生效。
// 逐个账号下发，运行中的跳过并提示；失败不影响其它账号。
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

$('prefEditorMode').addEventListener('change', async (e) => {
  settings.useClassicWindow = e.target.checked;
  await host('setSettings', {
    syncSettings: settings.syncSettings,
    syncSession: settings.syncSession,
    useClassicWindow: settings.useClassicWindow,
  });
  renderSubtitle();
  toast(e.target.checked ? '下次启动用编辑器窗口' : '下次启动用 Agent 面板');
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
    // 稍后刷新，等进程真正起来
    setTimeout(() => refresh(false).catch(() => {}), 2600);
    setTimeout(() => refresh(true).catch(() => {}), 6000);
  } catch (err) {
    toast(String(err.message || err), true);
  }
}

async function doClose(account) {
  if (!account) return;
  // Codex 不响应 WM_CLOSE（实测关窗口只隐藏到托盘），只能结束进程，
  // 所以提示语不能说「有机会保存」。
  const isCodex = account.app === 'codex';
  const r = await showModal({
    title: `关闭「${account.name}」的实例？`,
    desc: isCodex
      ? 'Codex 关窗口只是隐藏到托盘，不会真的退出，所以这里会直接结束它的进程。'
      : '会先请求它自己退出，没保存的内容有机会保存；如果几秒内没退出，就直接结束进程。',
    choices: [{ label: '关闭实例' }, { label: '取消' }],
    okText: '继续',
  });
  if (!r || r.choice !== 0) return;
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
    // 点通知时实例可能已经退出了（Codex 关窗口只是藏起来，但也可能真的被关掉）。
    // 这种情况下直接拉起来，别让用户看到一个「没在运行」的死胡同。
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
    choices: [{ label: '重启' }, { label: '取消' }],
    okText: '继续',
  });
  if (!r || r.choice !== 0) return;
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
      choices: [{ label: 'Cursor' }, { label: 'Antigravity' }, { label: 'Codex' }, { label: '取消' }],
      okText: '继续',
    });
    if (!pick || pick.choice === 3) return;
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
      choices: [{ label: '立即启动' }, { label: '稍后' }],
      okText: '继续',
    });
    if (ask && ask.choice === 0) {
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

// 会话共享：单个账号立即生效。运行中的实例不允许切换目录（它正持有句柄）。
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
        + '项目列表双向同步：主账号的项目会出现在这里，这里新建的项目也会同步回主账号。\n'
        + '窗口、登录、权限和额度仍然各自独立。如果这个账号已经有自己的会话，会改名成 *.bak-时间戳 保留。',
      off: '摘掉指向主账号的链接，这个账号恢复用自己独立的会话目录。\n'
        + '如果之前留下过 *.bak-时间戳 的备份目录，会还原成原目录。',
    };
  const desc = enable ? descs.on : descs.off;

  const r = await showModal({
    title: `${enable ? '开启' : '撤销'}「${account.name}」的会话共享？`,
    desc,
    choices: [{ label: enable ? '开启共享' : '撤销共享' }, { label: '取消' }],
    okText: '继续',
  });
  if (!r || r.choice !== 0) return;

  try {
    const res = await host(enable ? 'enableShare' : 'disableShare', { id: account.id });
    if (res && res.message) toast(res.message);
    await refresh(true);
  } catch (err) {
    toast(String(err.message || err), true);
  }
}

function runningPeers(account) {
  const app = account.app || 'cursor';
  return accounts.filter((o) => (o.app || 'cursor') === app && o.id !== account.id && o.isRunning);
}

// 一键换号：关掉同一应用里其它在跑的账号，再启动 / 叫出这一个。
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
    choices: [{ label: '切换' }, { label: '取消' }],
    okText: '继续',
  });
  if (!r || r.choice !== 0) return;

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
  const choices = hasData
    ? [{ label: '仅从列表移除' }, { label: '同时删除数据目录' }, { label: '取消' }]
    : [{ label: '移除' }, { label: '取消' }];

  const r = await showModal({
    title: `移除「${account.name}」？`,
    desc: hasData
      ? '删除数据目录会连带删掉这个账号的聊天记录和登录状态，无法恢复。'
      : '仅从这个列表里移除。',
    choices,
    okText: '继续',
  });
  if (!r) return;

  const cancelIdx = choices.length - 1;
  if (r.choice === cancelIdx) return;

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

// ---------------------------------------------------------------- 登录信息导出 / 还原

// ---------------------------------------------------------------- 复制 / 粘贴登录信息

// 复制：Codex 直接给 auth.json 原文，别的是导出文件同格式的明文 JSON。
// 换机器时把这段贴成 .codex\auth.json，或用下面的「从剪贴板还原」贴回来。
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

// 还原：从系统剪贴板读（也支持直接传 text），确认后写入。
async function doImportLoginText(account) {
  if (!account) return;

  if (account.isRunning) {
    toast(`「${account.name}」正在运行，先关闭它再还原。`, true);
    return;
  }

  const isCodex = (account.app || 'cursor') === 'codex';
  const ok = await showModal({
    title: `从剪贴板还原到「${account.name}」？`,
    desc: isCodex
      ? '剪贴板里应该是 auth.json 的内容（Codex 的「复制登录信息」给的就是它），或本工具导出的登录信息。'
      : '剪贴板里应该是本工具「复制登录信息」得到的内容。',
    choices: [{ label: '还原' }, { label: '取消' }],
    okText: '继续',
  });
  if (!ok || ok.choice !== 0) return;

  await run('importLoginText', async () => {
    const res = await host('importLoginText', { id: account.id });
    if (res && res.message) toast(res.message);
    await refresh(true);
  });
}

// 导出：先问要不要设密码（留空就是明文），再让用户选保存位置。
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

// 还原：先选文件 → 读表头确认是哪个应用/邮箱 → 需要密码就问 → 写进去。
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

  const appKey = account.app || 'cursor';
  if (picked.app !== appKey) {
    toast(`这是 ${picked.appLabel} 的登录信息，不能还原到 ${appKey} 的账号。`, true);
    return;
  }

  const ok = await showModal({
    title: `还原到「${account.name}」？`,
    desc: `${picked.appLabel} · ${picked.email || '未知邮箱'}${picked.plan ? ' · ' + picked.plan : ''}`
      + `\n导出于 ${picked.exportedAt || '未知时间'}${picked.encrypted ? '（已加密）' : '（未加密）'}`
      + `\n当前这个账号的登录信息会被覆盖。`,
    choices: [{ label: '还原' }, { label: '取消' }],
    okText: '继续',
  });
  if (!ok || ok.choice !== 0) return;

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


// ---------------------------------------------------------------- 启动
renderSkeleton();
(async () => {
  try {
    await loadSettings();
    await refresh(true);
  } catch (err) {
    toast('初始化失败：' + (err.message || err), true);
  }
})();
