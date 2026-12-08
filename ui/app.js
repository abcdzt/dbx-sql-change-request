/* 数据库变更 — DBX workbench UI（沙箱 iframe，无外部依赖） */
const $ = (id) => document.getElementById(id);
const esc = (s) => String(s ?? '').replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));

/* 脚本错误可视化必须最先注册，否则模块级异常会让整个脚本静默死掉（早先“一直加载中”就是这类问题） */
function showFatal(msg) {
  try {
    const box = $('bootError');
    if (box) { box.classList.remove('hidden'); box.textContent = '插件脚本错误：' + msg + '（请把这句话发给开发者）'; }
    const s = $('status');
    if (s) { s.textContent = '脚本错误'; s.className = 'status err'; }
  } catch (_) { }
}
window.addEventListener('error', (e) => showFatal((e.message || 'unknown') + ' @ ' + (e.filename || '') + ':' + (e.lineno || 0)));
window.addEventListener('unhandledrejection', (e) => {
  const r = e.reason;
  showFatal('Promise ' + ((r && (r.message || r.toString())) || 'unknown'));
});

/* 沙箱 iframe 里 localStorage 可能直接抛 SecurityError → 整个脚本挂掉且毫无提示。这里包一层。 */
const LS = (() => {
  try {
    const t = '__scr_probe__';
    window.localStorage.setItem(t, '1');
    window.localStorage.removeItem(t);
    return window.localStorage;
  } catch (e) {
    return { getItem: () => null, setItem: () => { }, removeItem: () => { } };
  }
})();
const ROLE_CN = { admin: '管理员', requester: '申请人', approver: '审批人', executor: '执行人' };
const STATUS_CN = {
  draft: '草稿', pending: '待审批', approved: '待执行', running: '执行中',
  executed: '已执行', failed: '执行失败', rejected: '已退回', cancelled: '已废弃',
};
const RISK_CN = { low: '低', medium: '中', high: '高' };
// 角色过滤用（用户管理 与 登录页 共用；图标在 ICON 定义之后才可用，见下方 usersFilterDefs()）
const USER_FILTER_DEFS = [
  { id: '', label: '全部', icon: 'users' },
  { id: 'requester', label: '申请人', icon: 'single' },
  { id: 'approver', label: '审批人', icon: 'approve' },
  { id: 'executor', label: '执行人', icon: 'execute' },
  { id: 'admin', label: '管理员', icon: 'env' },
];
const USER_FILTERS = () => USER_FILTER_DEFS.map((x) => ({ id: x.id, label: x.label, icon: ICON[x.icon] }));
const ROLLOUT_CN = { active: '进行中', completed: '已完成', failed: '有环节失败', cancelled: '已废弃' };
const LEVEL_CN = { dev: '开发', test: '测试', uat: '预生产', prod: '生产' };

const UI_VERSION = '1.6.2';

const state = {
  demo: false, token: '', user: null, status: null, envs: [], allEnvs: [], logPath: '', newEnvIds: [],
  selEnv: '', selDbs: [], envDbs: [], lmEnv: '', userFilter: '', userKw: '', gateUserFilter: '', gateUserKw: '', adminCfgShown: false, editLevel: '', extraLevels: [], levels: [], flows: [], lvManage: false, editFlowId: '',
  sortBy: 'created', sortDir: 'desc',
  chainEnvs: [], chainModule: '', chainDbs: [], adminEnv: '',
  connections: [], tab: 'mine', rows: [], counts: {}, detail: null, keyword: '',
  // 筛选改多选（chip）+ 服务端分页：数据多了必须分页，默认每页 100
  statusSel: [], envSel: [], page: 1, pageSize: 20, total: 0, pages: 1,
  roPage: 1, roPageSize: 50, roTotal: 0, roPages: 1,
  auPage: 1, auPageSize: 50, auTotal: 0, auPages: 1,
  exportDir: LS.getItem('scr.exportDir') || '',
};

/* ---------- 自己的对话框（沙箱里 window.confirm/prompt 可能被忽略） ---------- */
function dialog(opts) {
  return new Promise((resolve) => {
    const wrap = document.createElement('div');
    wrap.className = 'modal';
    const fields = (opts.fields || []).map((f) => f.type === 'checkbox'
      ? `<label class="inline" style="margin:2px 0"><input data-field="${esc(f.name)}" type="checkbox"${f.value !== false ? ' checked' : ''} style="width:auto;margin-right:6px" /> ${esc(f.label)}</label>`
      : (f.multiline
        ? `<label class="field"><span>${esc(f.label)}</span><textarea data-field="${esc(f.name)}" rows="${f.rows || 3}">${esc(f.value || '')}</textarea></label>`
        : `<label class="field"><span>${esc(f.label)}</span><input data-field="${esc(f.name)}" type="text" value="${esc(f.value || '')}" /></label>`)).join('');
    wrap.innerHTML = `<div class="modal-box${opts.wide ? ' wide' : ''}">
        <h3>${esc(opts.title || '')}</h3>
        ${opts.text ? `<div class="modal-body">${opts.text}</div>` : ''}
        ${fields}
        <div class="errbox hidden" id="mdErr"></div>
        <div class="row-actions">
          <button class="btn primary" id="mdOk">${esc(opts.okText || '确定')}</button>
          ${opts.extra ? `<button class="btn" id="mdExtra">${esc(opts.extra.text || '其他')}</button>` : ''}
          ${(opts.extras || []).map((x, i) => `<button class="btn${x.primary ? ' primary' : ''}" data-extra="${i}">${esc(x.text || '操作')}</button>`).join('')}
          ${opts.cancelText === '' ? '' : `<button class="btn" id="mdCancel">${esc(opts.cancelText || '取消')}</button>`}
        </div>
      </div>`;
    document.body.appendChild(wrap);
    const close = (val) => { wrap.remove(); resolve(val); };
    // 点弹窗外面（遮罩）即关闭
    wrap.addEventListener('mousedown', (ev) => { if (ev.target === wrap) close(null); });
    const collect = () => {
      const vals = {};
      wrap.querySelectorAll('[data-field]').forEach((i) => {
        vals[i.getAttribute('data-field')] = i.type === 'checkbox' ? i.checked : i.value.trim();
      });
      return vals;
    };
    (opts.extras || []).forEach((x, i) => {
      const btn = wrap.querySelector(`[data-extra="${i}"]`);
      if (!btn || !x.onClick) return;
      btn.addEventListener('click', async () => {
        let keep;
        try { keep = await x.onClick(collect(), wrap); }
        catch (e) { console.error('[dialog] extra failed:', e); return; }
        if (keep === false) return;
        close(collect());
      });
    });
    if (opts.extra && opts.extra.onClick) {
      wrap.querySelector('#mdExtra').addEventListener('click', async () => {
        let keep;
        try { keep = await opts.extra.onClick(collect(), wrap); }   // 支持 async；返回 false 则保持弹窗打开
        catch (e) { console.error('[dialog] extra failed:', e); return; }
        if (keep === false) return;
        close(collect());
      });
    }
    const ok = () => {
      const vals = collect();
      const err = opts.validate ? opts.validate(vals) : null;
      if (err) {
        const e = wrap.querySelector('#mdErr');
        e.textContent = err; e.classList.remove('hidden');
        return;
      }
      close(vals);
    };
    wrap.querySelector('#mdOk').addEventListener('click', ok);
    const cancelBtn = wrap.querySelector('#mdCancel');
    if (cancelBtn) cancelBtn.addEventListener('click', () => close(null));
    wrap.querySelector('[data-field]')?.focus();
    wrap.addEventListener('keydown', (ev) => { if (ev.key === 'Escape') close(null); });
  });
}

/**
 * 复制文本：① Clipboard API → ② execCommand('copy') → ③ 兜底"自动全选 + 提示按 Ctrl+C"。
 * 插件界面跑在沙箱 iframe 里，剪贴板权限可能被限制，所以必须有第 ③ 步（真机上第 ① 步通常可用）。
 */
async function copyText(text, hint, selectEl) {
  const done = (msg) => { if (hint) hint.textContent = msg; };
  try {
    await navigator.clipboard.writeText(text);
    done('已复制到剪贴板 ✓');
    return true;
  } catch (e) { /* 继续兜底 */ }
  try {
    const ta = document.createElement('textarea');
    ta.value = text;
    ta.style.position = 'fixed'; ta.style.left = '-9999px'; ta.style.top = '0';
    document.body.appendChild(ta);
    ta.focus(); ta.select(); ta.setSelectionRange(0, text.length);
    const ok = document.execCommand('copy');
    document.body.removeChild(ta);
    if (ok) { done('已复制到剪贴板 ✓（兼容模式）'); return true; }
  } catch (e2) { /* 继续兜底 */ }
  if (selectEl && selectEl.select) {
    try { selectEl.focus(); selectEl.select(); } catch (e3) { }
    done('浏览器限制了自动复制：内容已全选，按 Ctrl+C 即可复制');
  } else {
    done('浏览器限制了自动复制：请手动选中内容后按 Ctrl+C');
  }
  return false;
}

/** 导入管理员给的「审核库连接串」：解出地址/端口/账号/库名（可能含密码），写进本机配置。 */
async function importBundle() {
  const v = await dialog({
    title: '导入审核库连接串',
    text: '粘贴管理员下发的整段连接串（以 <b>SCR1:</b> 开头）。导入后本机完成审核库配置。',
    okText: '导入', wide: true,
    fields: [{ name: 'bundle', label: '连接串', multiline: true, rows: 6 }],
    validate: (x) => (x.bundle && x.bundle.trim().startsWith('SCR1:')) ? null : '连接串不对：应以 SCR1: 开头（请确认复制完整）',
  });
  if (!v) return;
  try {
    setStatus('正在导入连接串…');
    const r = await call('store/importBundle', { bundle: v.bundle.trim() }, 60000);
    if ($('provider') && r.provider) { $('provider').value = r.provider; syncProviderBoxes(); }
    const setv = (id, val) => { const el = $(id); if (el) el.value = val == null ? '' : String(val); };
    setv('dbHost', r.host); setv('dbPort', r.port || 3306); setv('dbUser', r.user);
    setv('dbName', r.database); setv('dbPwd', '');
    setStatus(`已导入：${r.host}:${r.port}/${r.database}${r.reachable ? '（试连成功）' : '（试连失败：' + (r.error || '') + '）'}`, r.reachable ? 'ok' : 'err');
    await refreshStatus();          // 立刻刷新门户状态：提示条消失、就绪提示/审批流程出现（不用手动重开）
    await dialog({
      title: '导入完成', wide: true, okText: '知道了',
      text: `审核库：<b>${esc(r.host)}:${r.port} / ${esc(r.database)}</b>（账号 ${esc(r.user)}）<br>`
        + (r.hasPassword ? '连接串里<b>已含密码</b>，本机已保存。' : '连接串里<b>不含密码</b>，请在上面「密码」框里填一次。') + '<br>'
        + (r.reachable ? '<span class="chip ok">试连成功</span>' : '<span class="chip err">试连失败</span> ' + esc(r.error || '')) + '<br>'
        + '<div class="hint">接下来：在门户页 ③ 里填<b>自己的用户名 / 密码</b> →「登录」。</div>',
    });
  } catch (e) {
    setStatus('导入失败：' + e.message, 'err');
  }
}

/** 安全绑定：元素/页面被裁剪或版本错配时不抛异常（比 "Cannot read properties of null (reading 'addEventListener')" 好得多）。 */
function on(target, ev, fn, opts) {
  const el = typeof target === 'string' ? document.getElementById(target) : target;
  if (!el) { console.warn('[ui] 元素不存在，跳过绑定:', target, ev); return null; }
  el.addEventListener(ev, fn, opts);
  return el;
}

/** 带必填原因的输入框（驳回/撤回/跳过）。返回 string 或 null（取消）。 */
async function askReason(title, label, okText) {
  const v = await dialog({ title, okText, fields: [{ name: 'comment', label }], validate: (x) => x.comment ? null : '必须填写内容' });
  return v ? v.comment : null;
}

/* ================= 与宿主的通道 ================= */
async function call(method, params = {}, timeoutMs) {
  if (state.demo) return demoCall(method, params);
  if (!window.dbxPlugin) throw new Error('未检测到 DBX 宿主');
  const budget = timeoutMs || 120000;
  const p = window.dbxPlugin.invoke(method, Object.assign({ token: state.token }, params || {}), { timeoutMs: budget });
  // 宿主在后端没起来时可能永不 resolve，这里自己加一层超时，避免界面无限“加载中”
  const guard = new Promise((_, rej) => setTimeout(
    () => rej(new Error(`后端 ${Math.round(budget / 1000)}s 未响应（sidecar 可能没启动）。可查看 ${state.logPath || '插件数据目录/sidecar.log'} 或重启 DBX`)),
    budget + 5000));
  const res = await Promise.race([p, guard]);
  // 宿主可能回 JSON-RPC 信封（{jsonrpc,result} / {error}），也可能直接回 payload —— 两种都吃。
  // 关键是 result 为空时要报出**可读的原因**：以前返回 null 会被上层读成
  // "Cannot read properties of null (reading 'request')"，真正的错因全被吃掉。
  let out = res;
  if (res && typeof res === 'object' && ('jsonrpc' in res || ('error' in res && 'result' in res))) {
    if (res.error) {
      const e = res.error;
      throw new Error(typeof e === 'string' ? e : (e.message || e.data || JSON.stringify(e)));
    }
    out = res.result;
  }
  if (out === null || out === undefined)
    throw new Error(`后端返回空结果（${method}）：多半是侧车没在运行、或刚被重启（不是这条数据的问题）—— 请完全退出 DBX（含托盘）重新打开再试；日志见 ${state.logPath || '插件数据目录/sidecar.log'}`);
  return out;
}

function setStatus(text, kind) {
  const el = $('status');
  el.textContent = text;
  el.className = 'status' + (kind ? ' ' + kind : '');
}

const hasRole = (r) => !!(state.user && (state.user.roles || []).some((x) => x.toLowerCase() === r));
const isAdmin = () => hasRole('admin');

/* ================= 启动 ================= */
/* 强制更新：本机版本低于 latest.json 的 minVersion 时，直接挡住入口，不给登录 */
function showVersionGate(v) {
  const app = document.getElementById('app');
  if (!app) return;
  app.innerHTML = `<div style="max-width:640px;margin:36px auto">
    <div class="panel">
      <div class="panel-head"><h3 class="pagehead"><span>需要更新后才能使用</span></h3></div>
      <div class="errbox">当前版本 <b>${esc(v.current || '')}</b> 低于最低要求 <b>${esc(v.minVersion || '')}</b>${v.latest && v.latest !== v.minVersion ? '，最新版本 <b>' + esc(v.latest) + '</b>' : ''}。</div>
      <div class="hint">更新后需要重开 DBX（托盘退出再打开）才会生效；旧版本不再允许进入审批/执行。</div>
      ${v.hasUpdate === false && v.latest && v.latest === v.current ? '<div class="warnbox">更新源上的版本与当前相同，但仍低于最低要求 —— 请让管理员检查 latest.json 的 minVersion/version 是否配错。</div>' : ''}
      <div class="row-actions" style="margin-top:10px">
        <button class="btn primary" id="vgUpdate">立即更新到 ${esc(v.latest || v.minVersion || '最新版本')}</button>
        <button class="btn" id="vgRecheck">已更新，重新检查</button>
      </div>
      <div id="vgOut" style="margin-top:8px"></div>
      <div class="hint" style="margin-top:8px">更新源：<span class="mono">${esc(v.source || '（未配置）')}</span></div>
    </div>
  </div>`;
  const out = document.getElementById('vgOut');
  document.getElementById('vgUpdate').addEventListener('click', async () => {
    out.innerHTML = '<div class="muted small">下载并安装中…（包较大时需要一会儿）</div>';
    try {
      const r = await call('update/install', {}, 600000);
      out.innerHTML = `<div class="okbox">已安装 ${esc(r.version || '')}。请退出 DBX（含托盘）再重新打开，本页才会用新版本。</div>`;
    } catch (e) {
      out.innerHTML = `<div class="errbox">更新失败：${esc(e.message)}</div>`;
    }
  });
  document.getElementById('vgRecheck').addEventListener('click', () => location.reload());
}

async function boot() {
  if (window.dbxPlugin) {
    setStatus('已连上 DBX 宿主，等待握手…');
    await window.dbxPlugin.ready;
    setStatus('握手完成，正在读取审核库…');
  } else {
    state.demo = true;
    setStatus('未检测到 DBX 宿主：演示模式（假数据）', 'err');
  }
  wire();
  // 强制更新闸门：低于最低版本直接挡住（拉不到更新源时不拦，避免断网进不去）
  try {
    const v = await call('update/check', {}, 20000);
    if (v && v.belowMin) { showVersionGate(v); return; }
  } catch (e) { /* 演示模式 / 离线 / 未配置更新源：忽略 */ }
  if ($('uiVer')) $('uiVer').textContent = 'UI ' + UI_VERSION;   // 登录页就显示界面版本，便于判断是否加载了最新界面
  const helpBtn = $('btnManual');
  if (helpBtn) helpBtn.addEventListener('click', showManual);
  on('btnImportBundle', 'click', importBundle);
  renderGateFlow();
  try {
    await refreshStatus();
  } catch (e) {
    setStatus('后端未就绪：' + e.message, 'err');
    const box = $('storeInfo');
    if (box) {
      box.innerHTML = `<div class="errbox">未能连上侧车后端：${esc(e.message)}<br>
        排查：<span class="mono">%APPDATA%\\com.dbx.app\\plugin-data\\zhanght.database-change\\sidecar.log</span>
        <br>（有“sidecar start”说明后端被拉起；完全没有该文件说明 DBX 没能启动后端）</div>`;
    }
  }
}

function connForm() {
  const val = (id, def) => { const el = $(id); return el ? el.value : (def || ''); };
  return {
    provider: val('provider', 'mysql'),
    host: val('dbHost').trim(),
    port: val('dbPort').trim() || '3306',
    username: val('dbUser').trim(),
    database: val('dbName').trim(),
    sqlitePath: val('sqlitePath').trim(),
    password: val('dbPwd'),
  };
}

async function refreshStatus() {
  try { const h = await call('health/ping', {}, 15000); state.logPath = h.logPath || ''; } catch (e) { state.logPath = ''; }
  state.status = await call('store/status', {}, 30000);
  const st = state.status;
  const setv = (id, v) => { const el = $(id); if (el) el.value = v; };
  const getv = (id) => { const el = $(id); return el ? el.value : ''; };
  if (st.savedConfig && st.provider) setv('provider', st.provider);
  if (st.host && !getv('dbHost')) setv('dbHost', st.host);
  if (st.port && st.savedConfig) setv('dbPort', String(st.port));
  if (st.username && !getv('dbUser')) setv('dbUser', st.username);
  if (st.database && !getv('dbName')) setv('dbName', st.database);
  if (st.sqlitePath) $('sqlitePath').value = st.sqlitePath;
  $('initBox').classList.toggle('hidden', !!st.initialized);
  // 本机已经配好审核库 → 默认收起「以下为管理员配置」整块（要改的话点小链接展开）
  // 本机已配好审核库 → 管理员配置**整块不显示**（连入口都没有；要改连接去「设置」）
  const configured = !!st.savedConfig;
  const wrap = $('adminWrap'), note = $('adminNote');
  if (wrap) wrap.classList.toggle('hidden', configured);
  if (note) note.classList.toggle('hidden', configured);
  // "尚未配置"提示统一放在 ① 标题下面（不在配置成功时显示）
  const notice = $('gateNotice');
  if (notice) {
    notice.classList.toggle('hidden', !!st.savedConfig);
    notice.innerHTML = st.savedConfig ? '' : '本机尚未配置审核库：<b>普通用户</b>执行「导入审核库连接串」，<b>如果为管理员</b>，请执行管理员配置。';
  }
  // 这里只留"需要用户处理/提示"的内容：连接摘要、配置文件路径、sidecar 日志不再显示
  $('storeInfo').innerHTML = (st.savedConfig
    ? (st.reachable ? '' : `<div class="errbox">审核库不可用：${esc(st.error || '')}</div>`) +
      ((st.missingTables || []).length
        ? `<div class="warnbox">审核库缺少表：${esc(st.missingTables.join('、'))} <button class="btn small" id="btnFixSchema">重建审核表</button></div>`
        : '') +
      (st.initialized
        ? `<div class="okbox">审核库已就绪（${st.userCount} 个业务用户），可以登录。</div>`
        : '<div class="warnbox">审核库还没有用户：请在 ② 里建立（初始管理员固定 admin / admin123）。</div>')
    : '');
  const fix = $('btnFixSchema');
  if (fix) fix.addEventListener('click', doSave);
  syncProviderBoxes();
  await loadConnections();
  await renderGateOverview(st);
}

/** 登录框下方：可选用户（点标签填用户名）+ 已配置的审批流程 */
async function renderGateOverview(st) {
  const box = $('gateOverview');       // ③ 登录卡片里：可选用户标签
  const flowBox = $('gateFlows');      // 变更流程横幅下面：当前审核库已配置的审批流程
  if (box) box.innerHTML = '';
  if (flowBox) flowBox.innerHTML = '';
  if (!st || !st.savedConfig || !st.reachable || !st.initialized) return;
  let ov;
  try { ov = await call('store/overview', {}, 60000); } catch (e) { return; }
  if (!ov || !ov.available) return;
  const users = ov.users || [];
  const flows = ov.flows || [];
  if (flowBox) {
    flowBox.innerHTML = `<div class="flowbar flowsbar">
        <span class="flowhead-inline"><span class="flowtitle">审批流程</span><span class="flowheadnote">当前审核库已配置</span></span>
        <span class="flowchain">${flows.map((f) => `<span class="flowitem plain">
            <span class="chip info">${esc(f.flowNo)}</span>
            <span class="flowt">${esc(f.name)}</span>
            <span class="flowwho">审批人 ${(f.approverNames || []).map(esc).join('、') || '—'}（${f.rule === 'any' ? '任一批准' : '全部批准'} → ${f.requiredVotes} 票）· 执行人 ${(f.executorNames && f.executorNames.length ? f.executorNames : (f.executorName ? [f.executorName] : [])).map(esc).join('、') || '—'}</span>
          </span>`).join('') || '<span class="hint">还没有配置审批流程（环境未关联流程时 = 免审批）</span>'}</span>
      </div>`;
  }
  state.gateOv = ov;                 // 缓存下来，过滤/搜索时不用再请求后端
  renderGateUsers();
}

/** 登录页的「选择用户」区块：角色过滤（同用户管理）+ 搜索 + 点标签填用户名。 */
function renderGateUsers() {
  const box = $('gateOverview');
  if (!box) return;
  const ov = state.gateOv;
  if (!ov || !ov.available) { box.innerHTML = ''; return; }
  const users = ov.users || [];
  const f = state.gateUserFilter || '';
  const kw = (state.gateUserKw || '').trim().toLowerCase();
  const cnt = (r) => users.filter((u) => (u.roles || []).includes(r)).length;
  const list = users.filter((u) => (!f || (u.roles || []).includes(f))
    && (!kw || (u.username + ' ' + (u.displayName || '')).toLowerCase().includes(kw)));
  box.innerHTML = `
    <div class="sect" style="margin-top:10px"><h4>选择用户（点一下填到用户名）</h4>
      <div class="filterbar">
        <span class="hint">按角色过滤：</span>
        ${USER_FILTERS().map((x) => `<button type="button" class="lvtag${f === x.id ? ' on' : ''}" data-gfilter="${esc(x.id)}">
            ${x.icon}<span>${esc(x.label)}</span><span class="lvuse">${x.id ? cnt(x.id) : users.length}</span></button>`).join('')}
        <span class="spacer"></span>
        <input type="text" id="gUserKw" placeholder="搜索 用户名 / 显示名" value="${esc(state.gateUserKw || '')}" style="max-width:180px" spellcheck="false" />
      </div>
      <div class="dbgrid">${list.map((u) => `<button type="button" class="lvtag" data-user="${esc(u.username)}">
        ${esc(u.displayName && u.displayName !== u.username ? u.displayName + '（' + u.username + '）' : u.username)}
        ${(u.roles || []).map((r) => `<span class="chip role-${esc(r)}">${esc(ROLE_CN[r] || r)}</span>`).join('')}</button>`).join('')
        || '<span class="hint">没有符合条件的用户</span>'}</div>
    </div>`;
  box.querySelectorAll('[data-user]').forEach((b) => b.addEventListener('click', () => {
    const el = $('loginUser');
    if (el) el.value = b.getAttribute('data-user');
    const pw = $('loginPwd');
    if (pw) pw.focus();
  }));
  box.querySelectorAll('[data-gfilter]').forEach((b) => b.addEventListener('click', () => {
    const v = b.getAttribute('data-gfilter');
    state.gateUserFilter = state.gateUserFilter === v ? '' : v;
    renderGateUsers();
  }));
  const gkw = $('gUserKw');
  if (gkw) gkw.addEventListener('input', () => {
    state.gateUserKw = gkw.value;
    const pos = gkw.selectionStart;
    renderGateUsers();
    const el2 = $('gUserKw');
    if (el2) { el2.focus(); try { el2.setSelectionRange(pos, pos); } catch (e) { } }
  });
}

function syncProviderBoxes() {
  const sqlite = $('provider').value === 'sqlite';
  $('sqliteField').classList.toggle('hidden', !sqlite);
  ['dbHost', 'dbPort', 'dbUser', 'dbPwd', 'dbName'].forEach((id) => {
    const el = $(id);
    if (el) el.closest('.field').classList.toggle('hidden', sqlite);
  });
  $('btnTest').textContent = sqlite ? '检查本地文件' : '测试连接';
}

async function loadConnections() {
  // 仅用于环境管理里的「执行用 DBX 连接名」候选（审核库连接已改为手工填写）
  try {
    const res = await call('dbx/listConnections', { refresh: true }, 60000);
    state.connections = (res.connections || []).filter((c) => c.supported);
  } catch (e) {
    state.connections = [];
  }
}

async function doTest() {
  try {
    setStatus('测试审核库连接…');
    const r = await call('store/test', connForm(), 60000);
    setStatus(`连接成功：${String(r.version).slice(0, 40)}；库 ${r.databaseExists ? '已存在' : '不存在（保存时会尝试创建）'}；缺表 ${(r.missingTables || []).length}；用户 ${r.userCount}`, 'ok');
  } catch (e) {
    setStatus('连接失败：' + e.message, 'err');
  }
}

async function doSave() {
  try {
    setStatus('保存连接并建表…');
    await call('store/configure', Object.assign(connForm(), { initSchema: true }), 180000);
    $('dbPwd').value = '';
    await refreshStatus();
    setStatus('审核库连接已保存，表已就绪', 'ok');
  } catch (e) {
    setStatus('保存失败：' + e.message, 'err');
  }
}

async function doInit() {
  try {
    setStatus('建立审核库与初始管理员…');
    const r = await call('store/init', { username: $('initUser').value.trim(), password: $('initPwd').value }, 180000);
    await refreshStatus();
    $('loginUser').value = 'admin';
    $('loginPwd').value = 'admin123';
    setStatus(r.adminCreated ? '已建立审核库与初始管理员 admin / admin123，请点「登录」' : '审核库已存在用户，可直接登录', 'ok');
  } catch (e) {
    setStatus('建立失败：' + e.message, 'err');
  }
}

async function doLogin() {
  try {
    setStatus('登录中…');
    const c = connForm();
    const payload = { username: $('loginUser').value.trim(), password: $('loginPwd').value };
    // 填了审核库连接就带上（“输入审核库信息 + 自己的账号密码，直接连接”）；没填则沿用本机已保存的连接
    if (c.provider === 'sqlite' || (c.host && c.username && c.database)) payload.connection = c;
    const r = await call('auth/login', payload, 60000);
    state.token = r.token;
    state.user = r.user;
    setStatus('已登录：' + r.store, 'ok');
    // 首次登录（或管理员重置密码后）必须先改密码
    while (r.mustChangePwd) {
      const v = await dialog({
        title: '首次登录必须修改密码',
        text: `账号 ${r.user.username} 是首次登录（或管理员重置过密码），请先设置新密码，之后才能使用其他功能。`,
        okText: '修改并继续', cancelText: '退出登录',
        fields: [
          { name: 'old', label: '原密码' },
          { name: 'nu', label: '新密码（至少 6 位）' },
          { name: 'nu2', label: '再输一次新密码' },
        ],
        validate: (x) => {
          if (!x.nu || x.nu.length < 6) return '新密码至少 6 位';
          if (x.nu !== x.nu2) return '两次输入的新密码不一致';
          return null;
        },
      });
      if (!v) {
        try { await call('auth/logout', {}, 15000); } catch (e) { }
        state.token = ''; state.user = null;
        setStatus('已退出登录（密码未修改）', 'err');
        return;
      }
      try {
        await call('auth/changePassword', { oldPassword: v.old, newPassword: v.nu }, 30000);
        r.mustChangePwd = false;
        setStatus('密码已修改', 'ok');
      } catch (e) {
        setStatus('修改失败：' + e.message, 'err');
      }
    }
    await afterLogin();
  } catch (e) {
    setStatus('登录失败：' + e.message, 'err');
  }
}

async function afterLogin() {
  $('gate').classList.add('hidden');
  $('main').classList.remove('hidden');
  refreshCounts();
  $('userChip').classList.remove('hidden');

  $('userChip').textContent = (state.user.displayName || state.user.username) + ' · ' +
    (state.user.roles || []).map((r) => ROLE_CN[r] || r).join('/');
  $('btnLogout').classList.remove('hidden');
  $('btnPwd').classList.remove('hidden');
  $('btnReload').classList.remove('hidden');
  await loadEnvs();
  renderTabs();
  openTab(isAdmin() ? 'approve' : 'mine');
}

async function loadEnvs() {
  const res = await call('env/list', { onlyEnabled: !isAdmin() }, 60000);
  state.allEnvs = res.envs || [];
  state.envs = state.allEnvs.filter((e) => e.enabled);
}

/* ================= 标签页 ================= */
function tabDefs() {
  const t = [
    { id: 'mine', label: '我的申请', icon: ICON.mine, show: true },
    { id: 'approve', label: '待我审批', icon: ICON.approve, show: hasRole('approver') || isAdmin() },
    { id: 'execute', label: '待执行', icon: ICON.execute, show: hasRole('executor') || isAdmin() },
    { id: 'exec_issues', label: '执行异常', icon: ICON.alert, show: hasRole('executor') || hasRole('approver') || isAdmin() },
    { id: 'all', label: '全部申请', icon: ICON.all, show: hasRole('approver') || hasRole('executor') || isAdmin() },
    { id: 'pipeline_apply', label: '流程批量申请' , icon: ICON.pipeApply, show: hasRole('requester') || isAdmin() },
    { id: 'rollouts', label: '批量申请', icon: ICON.batch, show: true },
    { id: 'pipelines', label: '流程配置', icon: ICON.pipe, show: isAdmin() },
    { id: 'new', label: '单次申请', icon: ICON.single, show: hasRole('requester') || isAdmin() },
    { id: 'env', label: '环境管理', icon: ICON.env, show: isAdmin() },
    { id: 'modules', label: '模块管理', icon: ICON.modules, show: isAdmin() },
    { id: 'flows', label: '审批流程', icon: ICON.flows, show: isAdmin() },
    { id: 'users', label: '用户管理', icon: ICON.users, show: isAdmin() },
    { id: 'backup', label: '数据备份', icon: ICON.audit, show: isAdmin() },
    { id: 'audit', label: '审计日志', icon: ICON.audit, show: isAdmin() || hasRole('approver') || hasRole('executor') },
    { id: 'local', label: '设置', icon: ICON.local, show: true },
    { id: 'stats', label: '变更分析', icon: ICON.verify, show: hasRole('approver') || hasRole('executor') || isAdmin() },
    { id: 'changelog', label: '变更日志', icon: ICON.book, show: true },
  ];
  return t.filter((x) => x.show);
}

function renderTabs() {
  const nav = $('tabs');
  nav.innerHTML = '';
  tabDefs().forEach((t) => {
    const b = document.createElement('button');
    b.className = 'tab' + (state.tab === t.id ? ' active' : '');
    const n = state.counts[t.id];
    b.innerHTML = (t.icon || '') + `<span class="tablabel">${esc(t.label)}</span>` + (n ? `<span class="n">${n}</span>` : '');
    b.addEventListener('click', () => openTab(t.id));
    nav.appendChild(b);
  });
}

async function openTab(tab) {
  state.tab = tab;
  state.selIds = new Set();
  state.detail = null;
  if (runTicker) { clearInterval(runTicker); runTicker = null; }   // 切页停掉执行中计时器
  if (progPoll) { clearInterval(progPoll); progPoll = null; }
  setStatus('');     // 切页清掉上一页的错误提示，避免红字一直挂着被误读
  renderTabs();
  const view = $('view');
  view.innerHTML = '<div class="muted small">加载中…</div>';
  try {
    if (tab === 'new') return renderNew();
    if (tab === 'local') return await renderLocalSettings();
    if (tab === 'rollouts') return await renderRolloutNew();   // 批量申请：直接进新建页
    if (tab === 'pipelines') return await renderPipelines();
    if (tab === 'pipeline_apply') return await renderPipelineApply();
    if (tab === 'stats') return await renderStats();
    if (tab === 'changelog') return await renderChangeLog();
    if (tab === 'env') return await renderEnvAdmin();
    if (tab === 'modules') return await renderModules();
    if (tab === 'flows') return await renderFlows();
    if (tab === 'users') return await renderUsers();
    if (tab === 'backup') return await renderBackup();
    if (tab === 'audit') return await renderAudit();
    return await loadList(tab);
  } catch (e) {
    const where = e && e.stack ? String(e.stack).split(String.fromCharCode(10)).slice(0, 3).join(' ← ') : '';
    view.innerHTML = `<div class="errbox">加载失败：${esc(e.message)}`
      + `<div class="hint mono" style="margin-top:6px">${esc(where)}<br>UI ${esc(UI_VERSION)}｜若版本不是最新的，请完全关闭 DBX 工作台后重新打开（界面可能被缓存）</div></div>`;
  }
}

/* ================= 申请列表 ================= */
/* 标签页 id 与后端 scope 的对应：approve/execute 会映射成待办查询 */
const SCOPE_BY_TAB = { approve: 'todo_approve', execute: 'todo_execute' };

async function loadList(scope) {
  const params = { scope: SCOPE_BY_TAB[scope] || scope, page: state.page, pageSize: state.pageSize,
                   sortBy: state.sortBy || 'created', sortDir: state.sortDir || 'desc' };
  if (state.keyword) params.keyword = state.keyword;
  if (state.statusSel.length) params.status = state.statusSel.join(',');
  if (state.envSel.length) params.envId = state.envSel.join(',');
  const res = await call('request/list', params, 60000);
  state.rows = res.requests || [];
  state.total = res.total || 0;
  state.page = res.page || 1;
  state.pages = res.pages || 1;
  state.counts[scope] = state.total;      // 徽标显示"符合条件的总数"，不是本页条数
  renderTabs();
  renderList();
}

const scopeOf = () => state.tab;

/* ---------- 多选筛选 chip：点一下切换，支持多选；「全部」= 清空 ---------- */
function filtChips(name, items, sel, allLabel) {
  const all = `<button class="fchip${sel.length ? '' : ' on'}" data-f="${esc(name)}" data-v="">${esc(allLabel)}</button>`;
  const rest = items.map((x) => `<button class="fchip${sel.indexOf(x.v) >= 0 ? ' on' : ''}" data-f="${esc(name)}" data-v="${esc(x.v)}">${esc(x.t)}</button>`).join('');
  return all + rest;
}

/* ---------- 分页条：上一页/下一页/跳页 + 每页条数（服务端分页，别把几万条拉进浏览器） ---------- */
function pagerHtml(kind, page, pages, total, pageSize) {
  const p = Math.max(1, page), ps = Math.max(1, pages);
  const onPage = total ? Math.max(0, Math.min(pageSize, total - (p - 1) * pageSize)) : 0;
  return `<div class="pager">
    <span class="hint">共 <b>${total}</b> 条${total ? `（本页 ${onPage} 条）` : ''}</span>
    <button class="btn small" data-pg="${kind}:prev"${p <= 1 ? ' disabled' : ''}>← 上一页</button>
    <span class="hint">第 ${p} / ${ps} 页</span>
    <button class="btn small" data-pg="${kind}:next"${p >= ps ? ' disabled' : ''}>下一页 →</button>
    <input type="number" id="${kind}Pg" min="1" max="${ps}" value="${p}" title="输入页码后点跳转" />
    <button class="btn small" data-pg="${kind}:go">跳转</button>
    <span class="spacer"></span>
    <span class="hint">每页</span>
    ${[20, 50, 100].map((n) => `<button class="fchip num${pageSize === n ? ' on' : ''}" data-ps="${kind}:${n}">${n}</button>`).join('')}
  </div>`;
}

/** 分页控件每次渲染后都要重新绑（列表是整块重绘的）。 */
function wirePager(kind, reload) {
  const view = $('view');
  // 注意：申请列表的 kind 是 ''（其他分别是 ro/au），直接拼 state['Page'] 是错的（大写 P 读不到）
  const pgKey = kind ? kind + 'Page' : 'page';
  const psKey = kind ? kind + 'PageSize' : 'pageSize';
  view.querySelectorAll(`[data-pg^="${kind}:"]`).forEach((b) => b.addEventListener('click', () => {
    const what = b.getAttribute('data-pg').split(':')[1];
    if (what === 'prev') state[pgKey] = Math.max(1, state[pgKey] - 1);
    else if (what === 'next') state[pgKey] = state[pgKey] + 1;
    else if (what === 'go') {
      const el = $(kind + 'Pg');
      const n = parseInt(el && el.value ? el.value : '1', 10);
      state[pgKey] = isNaN(n) ? 1 : Math.max(1, n);
    }
    reload();
  }));
  view.querySelectorAll(`[data-ps^="${kind}:"]`).forEach((b) => b.addEventListener('click', () => {
    state[psKey] = parseInt(b.getAttribute('data-ps').split(':')[1], 10);
    state[pgKey] = 1;
    reload();
  }));
}

/* 同一批量单用同一个颜色：由 id 稳定算出色相，父单和它的链颜色一致，便于纵向扫读 */
// 分组配色：固定 6 色、色相间隔大；按“出现顺序”分配，保证相邻两张批量单一定不同色
const ROLLOUT_PALETTE = [
  { h: 208, s: 75 },   // 蓝
  { h: 152, s: 55 },   // 青绿
  { h: 28,  s: 85 },   // 橙
  { h: 272, s: 60 },   // 紫
  { h: 340, s: 70 },   // 玫红
  { h: 92,  s: 45 },   // 橄榄
];
const _rolloutIdx = new Map();
let _rolloutNext = 0;
function rolloutHue(id) {
  const key = String(id || '');
  if (!_rolloutIdx.has(key)) _rolloutIdx.set(key, _rolloutNext++ % ROLLOUT_PALETTE.length);
  return ROLLOUT_PALETTE[_rolloutIdx.get(key)];
}
function rolloutTint(id) {
  const p = rolloutHue(id);
  return {
    bar: `border-left:5px solid hsl(${p.h} ${p.s}% 45%)`,
    chip: `background:hsl(${p.h} ${p.s}% 92%);color:hsl(${p.h} ${p.s}% 28%);border-color:hsl(${p.h} ${p.s}% 70%)`,
    bg: `hsl(${p.h} ${Math.min(90, p.s + 10)}% 96%)`,
    bgHead: `hsl(${p.h} ${Math.min(90, p.s + 10)}% 90%)`,
  };
}

function renderList() {
  if (!state.selIds) state.selIds = new Set();
  const view = $('view');
  const rows = state.rows;
  if (!rows.length && !state.total) {
    view.innerHTML = listToolbar() + '<div class="muted small">没有符合条件的申请记录。</div>';
    wireListToolbar();
    return;
  }
  // 我的申请不做批量执行分析（批量分析只对待我审批/待执行开放）
  const canBatch = ['approve', 'execute'].includes(state.tab);
  const selCell = (r) => {
    if (!canBatch) return '';
    const canSel = r.status === 'pending' || r.status === 'failed';
    const tip = canSel ? '勾选后可做批量执行分析'
      : (r.status === 'approved' ? '已审批通过（待执行），为避免重复执行不可批量勾选'
        : r.status === 'executed' ? '已执行完成，不可再勾选'
        : `当前状态「${STATUS_CN[r.status] || r.status}」不可勾选`);
    return `<td style="width:28px"><input type="checkbox" class="selrow" data-selid="${esc(r.id)}" ${canSel ? '' : 'disabled'} title="${esc(tip)}"
      ${canSel && state.selIds && state.selIds.has(r.id) ? 'checked' : ''} /></td>`;
  };
  const body = rows.map((r, i) => {
    // 不同批量申请之间留一条空白行，便于阅读
    const gap = (i > 0 && r.rolloutId && rows[i - 1] && rows[i - 1].rolloutId
      && rows[i - 1].rolloutId !== r.rolloutId)
      ? '<tr class="rollout-gap" aria-hidden="true"><td colspan="${canBatch ? 7 : 6}" style="height:8px;padding:0;border:none"></td></tr>' : '';
    // 批量申请父单（合成行）：一行显示整条链的进度，点开进链路详情
    if (r.isRollout) {
      const tint = rolloutTint(r.id);
      const sep = i > 0 ? '<tr class="rollout-gap" aria-hidden="true"><td colspan="${canBatch ? 7 : 6}" style="height:10px;padding:0;border:none"></td></tr>' : '';
      return sep + `<tr class="clickable rollout-row rbg" data-roll="${esc(r.id)}" style="--rb:${tint.bgHead};${tint.bar}">
        ${canBatch ? '<td style="width:28px"><input type="checkbox" disabled title="批量申请主单不能勾选；请展开链路后按环境子单处理" /></td>' : ''}
        <td class="mono nw">${esc(r.reqNo)}<span class="chip" style="${tint.chip}">批量</span></td>
        <td class="nw"><span class="chip info">${esc(r.requestType || '批量')}</span></td>
        <td>${esc(r.title)}<div class="hint">共 ${r.rolloutChildCount || 0} 个环境子单</div></td>
        <td class="mono">${esc(r.rolloutProgress || '')}</td>
        <td>批量申请 · ${r.rolloutChildCount || 0} 环</td>
        <td class="nw">${esc(r.applicantLabel || r.applicant)}<div class="hint nw">${esc((r.createdAt || '').slice(0, 16))}</div></td>
        <td class="nw"><span class="badge ${esc(r.status)}">${esc(STATUS_CN[r.status] || r.status)}</span><div class="hint">批量申请单</div></td>
      </tr>`;
    }
    const pct = r.status === 'pending' ? ` <span class="hint">(${r.approvals}票)</span>` : '';
    const rt = r.rolloutId ? rolloutTint(r.rolloutId) : null;
    const chain = r.rolloutSeq ? `<span class="chip" style="${rt ? rt.chip : ''}">链 ${r.rolloutSeq}</span>` : '';
    return gap + `<tr class="clickable${rt ? ' rbg' : ''}" data-id="${esc(r.id)}"${rt ? ` style="--rb:${rt.bg};${rt.bar}"` : ''}>
      ${selCell(r)}
      <td class="mono nw">${esc(r.reqNo)}${chain}</td>
      <td class="nw">${r.requestType ? `<span class="chip${r.requestType === '流程批量' ? ' info' : ''}">${esc(r.requestType)}</span>` : ''}</td>
      <td>${esc(r.title)}<div class="hint">${esc(r.reason || '')}</div></td>
      <td class="nw" title="${esc((r.dbNames || []).join('、') || r.dbName)}">${esc(r.envCode)}<span class="hint">${(r.dbNames || []).length > 1 ? ' · ' + r.dbNames.length + ' 库' : ''}</span></td>
      <td class="nw">${esc(r.changeType)} · ${r.statementCount} 条 <span class="badge risk-${esc(r.risk)}">${esc(RISK_CN[r.risk] || r.risk)}</span></td>
      <td class="nw">${esc(r.applicantLabel || r.applicant)}<div class="hint nw">${esc((r.createdAt || '').slice(0, 16))}</div></td>
      <td class="nw"><span class="badge ${esc(r.status)}">${esc(STATUS_CN[r.status] || r.status)}</span>${pct}
        ${r.execBy ? `<div class="hint nw">${esc(r.execByLabel || r.execBy)} ${esc((r.execAt || '').slice(0, 16))}</div>` : ''}</td>
    </tr>`;
  }).join('');
  const selN = state.selIds ? state.selIds.size : 0;
  view.innerHTML = listToolbar() +
    (canBatch ? `<div class="row-actions" style="margin:6px 0"><button class="btn primary small" id="batchGo" ${selN ? '' : 'disabled'}>批量执行分析${selN ? '（' + selN + '）' : ''}</button>
      <button class="btn ghost small" id="batchClear" ${selN ? '' : 'disabled'}>清空选择</button>
      <span class="hint">勾选同一批要审批/执行的单子，按环境汇总后统一做语法检查与预执行</span></div>` : '') +
    `<table class="compact"><thead><tr>${canBatch ? '<th><input type="checkbox" id="selAll" /></th>' : ''}<th class="nw">单号</th><th class="nw">申请类型</th><th>变更任务名称</th><th class="nw">环境 / 库</th><th class="nw">类型 / 风险</th><th class="nw">申请人</th><th class="nw" style="width:92px">状态</th></tr></thead><tbody>${body}</tbody></table>`
    + pagerHtml('', state.page, state.pages, state.total, state.pageSize);
  wireListToolbar();
  view.querySelectorAll('tr[data-roll]').forEach((tr) => tr.addEventListener('click', () => openRollout(tr.getAttribute('data-roll'))));
  view.querySelectorAll('[data-rollopen]').forEach((b) => b.addEventListener('click', (ev) => { ev.stopPropagation(); openRollout(b.getAttribute('data-rollopen')); }));
  view.querySelectorAll('tr[data-id]').forEach((tr) => tr.addEventListener('click', () => openDetail(tr.getAttribute('data-id'))));
  view.querySelectorAll('.selrow').forEach((cb) => {
    cb.addEventListener('click', (ev) => ev.stopPropagation());
    cb.addEventListener('change', () => {
      const id = cb.getAttribute('data-selid');
      if (cb.checked) state.selIds.add(id); else state.selIds.delete(id);
      renderList();
    });
  });
  on('selAll', 'change', (ev) => {
    const on = ev.target.checked;
    view.querySelectorAll('.selrow').forEach((cb) => {
      if (cb.disabled) return;
      if (on) state.selIds.add(cb.getAttribute('data-selid')); else state.selIds.delete(cb.getAttribute('data-selid'));
    });
    renderList();
  });
  on('batchClear', 'click', () => { state.selIds.clear(); renderList(); });
  on('batchGo', 'click', () => openBatchPage([...state.selIds]));
  view.querySelectorAll('[data-open]').forEach((b) => b.addEventListener('click', (ev) => { ev.stopPropagation(); openDetail(b.getAttribute('data-open')); }));
}

/* ================= 版本更新（读 latest.json：git / HTTP / 共享目录） ================= */
async function openUpdateDialog() {
  const wrap = document.createElement('div');
  wrap.className = 'modal';
  wrap.innerHTML = `<div class="modal-box wide">
      <h3>版本更新</h3>
      <div class="modal-body">
        <div class="filtrow"><span class="lab">当前版本</span><span class="chip info mono">${esc(UI_VERSION)}</span>
          <span class="chip ok">任何账号都能安装</span></div>
        <div class="hint">更新只装到<b>本机</b>（DBX 插件目录），<b>不要求登录、不要求管理员</b>：谁用这台机器，谁点一下就能装；装完完全退出 DBX（含托盘）再打开生效。</div>
        <label class="field"><span>更新地址（latest.json；http 地址或共享目录 \\服务器\\共享\\latest.json 都行）</span>
          <input id="updUrl" type="text" spellcheck="false" placeholder="加载中…" /></label>
        <label class="field"><span>只读令牌（可选：私有 GitLab 的 raw 地址需要；read_repository 权限，存本机 DPAPI，不写库）</span>
          <input id="updToken" type="password" spellcheck="false" placeholder="未配置（留空=不改）" /></label>
        <div class="row-actions">
          <button class="btn" id="updSave">保存设置</button>
          <button class="btn" id="updClearToken">清除令牌</button>
          <button class="btn primary" id="updCheck">检查更新</button>
        </div>
        <div id="updOut"></div>
        <div class="hint">latest.json 格式：{"version":"1.0.54","url":"zhanght.database-change-1.0.54-windows-x64.dbxp","sha256":"…","notes":"更新说明","publishedAt":"2026-10-28"}（url 可写相对包名，与 latest.json 同目录）</div>
      </div>
      <div class="row-actions"><span class="spacer"></span><button class="btn" id="updClose">关闭</button></div>
    </div>`;
  document.body.appendChild(wrap);
  const close = () => wrap.remove();
  wrap.querySelector('#updClose').onclick = close;
  wrap.addEventListener('mousedown', (ev) => { if (ev.target === wrap) close(); });

  const urlEl = wrap.querySelector('#updUrl');
  const tokEl = wrap.querySelector('#updToken');
  const out = wrap.querySelector('#updOut');

  // 打开即显示本机当前生效的地址（没配过就是内置默认地址）
  try {
    const info = await call('update/info', {}, 20000);
    if (info) {
      urlEl.value = info.url || '';
      tokEl.placeholder = info.hasToken ? '已保存（留空=不改）' : '未配置（GitLab 公开仓库/共享目录可留空）';
      state.updateUrl = info.url || '';
      if (info.isDefault) urlEl.title = '当前是内置默认地址；改了会存本机';
    }
  } catch (e) { urlEl.placeholder = '读取本机设置失败，可直接填写'; }

  wrap.querySelector('#updSave').onclick = async () => {
    try {
      const r = await call('update/setUrl', { url: urlEl.value.trim(), token: tokEl.value.trim() }, 30000);
      if (r && r.url) { urlEl.value = r.url; state.updateUrl = r.url; }
      if (r && r.hasToken) tokEl.placeholder = '已保存（留空=不改）';
      tokEl.value = '';
      setStatus('更新设置已保存（仅本机）', 'ok');
    } catch (e) { setStatus('保存失败：' + e.message, 'err'); }
  };
  wrap.querySelector('#updClearToken').onclick = async () => {
    const ok = await dialog({ title: '清除令牌', text: '清除后，私有 GitLab 地址将无法下载；共享目录/公开地址不受影响。', okText: '清除' });
    if (!ok) return;
    try {
      await call('update/setUrl', { url: urlEl.value.trim(), clearToken: true }, 30000);
      tokEl.placeholder = '未配置'; setStatus('令牌已清除', 'ok');
    } catch (e) { setStatus('清除失败：' + e.message, 'err'); }
  };

  wrap.querySelector('#updCheck').onclick = async () => {
    out.innerHTML = '<div class="muted small">检查中…</div>';
    try {
      const r = await call('update/check', {}, 60000);
      if (!r.ok) { out.innerHTML = `<div class="errbox">${esc(r.error || '检查失败')}</div>`; return; }
      out.innerHTML = `<div class="filtrow"><span class="lab">最新</span>
          <span class="chip mono">${esc(r.latest || '?')}</span>
          ${r.hasUpdate ? '<span class="chip ok">有新版本</span>' : '<span class="chip">已是最新</span>'}
          <span class="hint">${esc(r.publishedAt || '')}</span></div>
        ${r.notes ? `<pre class="sql">${esc(r.notes)}</pre>` : ''}
        ${r.hasUpdate ? '<div class="row-actions"><button class="btn primary" id="updInstall">下载并安装（本机）</button></div>' : ''}`;
      const btn = out.querySelector('#updInstall');
      if (btn) btn.onclick = async () => {
        const ok = await dialog({ title: '安装更新', text: `将下载并安装 ${r.latest} 到本机。不需要账号权限，装完重启 DBX 生效。`, okText: '安装' });
        if (!ok) return;
        btn.disabled = true; btn.textContent = '下载安装中…（包较大，请稍候）';
        try {
          const ins = await call('update/install', {}, 600000);
          out.innerHTML = `<div class="okbox">已安装 <b>${esc(ins.installed)}</b>（原 ${esc(ins.previous)}）。
            <div class="hint">请完全退出 DBX（含托盘）再打开，新版本才会生效。</div></div>`;
        } catch (e) { out.innerHTML = `<div class="errbox">安装失败：${esc(e.message)}</div>`; }
      };
    } catch (e) { out.innerHTML = `<div class="errbox">检查失败：${esc(e.message)}</div>`; }
  };
}

/** 《使用说明》正文：只讲怎么快速开始 + 三个角色做什么，不展开细节配置。 */
const MANUAL_HTML = `<div class="manual">
<p class="mlead">这个插件用来做数据库变更的<b>申请 → 审批 → 执行</b>：全程留痕、脚本锁定、按环境顺序推进。</p>
<h4>① 快速开始</h4>
<ul class="mlist">
<li><b>普通用户</b>：打开插件 → <b>导入审核库连接串</b> + 导入成功 + 选中或者输入自己账号，输入密码 → 登录。</li>
</ul>
<h4>② 三个角色各做什么</h4>
<div class="mrole"><span class="chip role-requester">申请人</span><ul class="mlist">
<li>单次申请：选环境 → 选目标库 → 写 SQL → 点「检查语法」/「SQL 检核（语法 + 预执行）」→ 提交审批。</li>
<li>批量申请：按执行顺序点选多个环境 → 给每个环境选模块、再勾这次要下发哪几个库 → 写 SQL + 检核 → 提交；每个环境生成独立申请单，逐环境审批、<b>各环境可独立执行</b>。</li>
<li>提交后可看进度；<b>撤回</b>只把待审批的单子收回草稿（可改后再提交），<b>废弃</b>是终态作废，两者不要混用。</li></ul></div>
<div class="mrole"><span class="chip role-approver">审批人</span><ul class="mlist">
<li>在「待我审批」里逐张看单：环境、目标库、SQL、风险提示、谁提交的。</li>
<li>批准前必须先做两件事：点「① 检查语法」和「② SQL 检核（语法 + 预执行）」，两个都点过「批准」才亮；脚本被改过则检核失效，需重做。</li>
<li>不同意就<b>退回</b>并写明原因（申请人可改脚本重提）；不能审自己提交的单子；票数由环境 / 模块库绑定的审批流程决定（全部批准 或 任一批准）。</li></ul></div>
<div class="mrole"><span class="chip role-executor">执行人</span><ul class="mlist">
<li>在「待执行」里执行已批准的单子：先「预演」确认（DML 真跑后回滚，<b>DDL 不真跑、用 PREPARE 校验语法</b>），再「执行」。</li>
<li>批量申请按环境顺序执行；前序环境没成功时后序会被挡住（管理员可跳过某环）。</li>
<li>执行失败会留痕并说明原因，可重试；确定不做可作废；逐条语句、影响行数、耗时都有记录。</li></ul></div>
<div class="mrole"><span class="chip role-admin">管理员</span><ul class="mlist">
<li>维护用户管理 / 环境管理 / 模块字典 / 审批流程，查看审计日志；可代审、代执行、跳过某环。</li></ul></div>
<h4>③ 审核库配置说明</h4>
<ul class="mlist">
<li>审核库存放<b>环境、申请、审批、执行记录</b>（MySQL 共享库，多人协作为准；单机试用可切 SQLite 文件）。</li>
<li><b>只配一次</b>：第一个人配好并建表后，其他人只需填<b>同一个审核库连接</b> + <b>自己的账号密码</b>即可登录（连接信息记在自己机器上）。</li>
<li>库密码只在本机加密保存（Windows DPAPI），不写进库、不写日志。</li>
<li><b>同事最省事的上手方式</b>：管理员在「设置 → 审核库连接串」里生成一段<b>加密连接串</b>发给你，你在门户页点「<b>导入审核库连接串</b>」粘贴进去即可（不用手输地址/密码），再填自己的账号密码登录。</li></ul>
<h4>④ 配好之后基本不用再改（常见疑问）</h4>
<ul class="mlist">
<li><b>日常只登录</b>：审核库、环境、模块库、审批流程配好后，申请 / 审批 / 执行都只是选一下、点几下，不需要再改配置。</li>
<li><b>申请人和审批人可以不管「设置」</b>：那一页是给<b>执行人员</b>用的——把环境下每个<b>数据源（模块库）</b>关联到本机 DBX 连接即可；若管理员已在环境 / 模块库存了密码，则任何机器都能执行，执行人也不用配。</li>
<li><b>审批流程</b>可绑在<b>环境</b>上（默认），也可绑在<b>某个模块</b>上（该模块专用，同一环境下同一模块的各分片共用一个流程）；提交时<b>库的流程优先，没有才用环境的</b>。</li>
<li><b>脚本锁定</b>：提交后脚本按哈希锁定，任何人改动都会导致执行被拒绝；审批前的检核也按当前脚本判定，脚本一改就要重新检核。</li>
<li><b>DDL 不能预演</b>：MySQL 建表 / 改表会隐式提交、回滚不掉，「预执行」只跑增删改查（DML / DQL），DDL 明确跳过——这类改动请在测试环境真实验证。</li></ul>
</div>`;

function showManual() {
  return dialog({ title: '使用说明（快速开始 · 三个角色）', wide: true, text: MANUAL_HTML, okText: '知道了', cancelText: '关闭' });
}

/** 登录页最上面：展示用流程图（不可点） */
function renderGateFlow() {
  const box = $('gateFlow');
  if (!box) return;
  box.innerHTML = flowBanner('static');
  const upd = $('flowUpdateBtn');
  if (upd) upd.addEventListener('click', () => openUpdateDialog());
  const help = $('flowHelpBtn');
  if (help) help.addEventListener('click', showManual);
}

/** 拉一次三个计数，让流程图上的“待批/待执行”一进页面就有数字（3 条 count，走索引，很快） */
async function refreshCounts() {
  try {
    const r = await call('request/counts', {}, 30000);
    state.counts.approve = r.todoApprove || 0;
    state.counts.execute = r.todoExecute || 0;
    state.counts.mine = r.mine || 0;
    state.counts.all = r.all || 0;
    state.counts.exec_issues = r.execIssues || 0;
    renderTabs();
    if (document.querySelector('.flowbar') && ['mine', 'approve', 'execute', 'all'].includes(state.tab)) renderList();
  } catch (e) { /* 计数失败不影响主流程 */ }
}

/**
 * 「申请 → 审批 → 执行」流程图。
 * - 登录页（mode='static'）：纯展示，不可点、不显示待办数字；
 * - 列表页（默认）：当前角色可做的步骤高亮可点，并显示 待批/待执行 数字。
 */
function flowBanner(mode) {
  const isStatic = mode === 'static';
  const my = (state.user && state.user.roles) || [];
  const isAdminUser = my.includes('admin');
  const has = (r) => !isStatic && (isAdminUser || my.includes(r));
  const steps = [
    { n: 1, icon: ICON.single, title: '申请', who: '申请人', desc: '选环境/模块库 · 写 SQL · 语法检核 + 预执行',
      role: 'requester', tab: 'new', badge: '' },
    { n: 2, icon: ICON.approve, title: '审批', who: '审批人', desc: '按审批流程逐单批准（环境 / 模块库绑定的流程）',
      role: 'approver', tab: 'approve', badge: state.counts.approve ? state.counts.approve + ' 待批' : '' },
    { n: 3, icon: ICON.execute, title: '执行', who: '执行人', desc: '按环境顺序执行 · 逐条留痕 · 失败可重试/作废',
      role: 'executor', tab: 'execute', badge: state.counts.execute ? state.counts.execute + ' 待执行' : '' },
  ];
  const arrow = '<div class="flowarrow"><svg viewBox="0 0 44 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"><path d="M4 12h30"/><path d="m28 5 8 7-8 7"/></svg></div>';
  const tag = isStatic ? 'div' : 'button';
  const attrs = (st) => isStatic ? 'class="flowstep staticmode"' : `type="button" class="flowstep${has(st.role) ? ' mine' : ''}" data-goto="${esc(st.tab)}"${has(st.role) ? '' : ' disabled'}`;
  if (isStatic) {
    // 登录页：**一条横条**展示整个流程（不分三块卡片）
    const inlineArrow = '<span class="flowarrow inline"><svg viewBox="0 0 44 24" fill="none" stroke="currentColor" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round"><path d="M5 12h30"/><path d="m28 5 8 7-8 7"/></svg></span>';
    return `<div class="flowbar staticbar oneline">
        <span class="flowhead-inline">
          <span class="flowtitle">变更流程</span>
          <span class="flowheadnote">数据库变更</span>
        </span>
        <span class="flowchain">
          ${steps.map((st, i) => `<span class="flowitem" title="${esc(st.desc)}">
              <span class="flownum">${st.n}</span>
              <span class="flowicon">${st.icon}</span>
              <span class="flowt">${st.title}</span>
              <span class="flowwho">${st.who}</span>
            </span>${i < steps.length - 1 ? inlineArrow : ''}`).join('')}
        </span>
        <span class="flowtail">全程留痕 · 按环境顺序推进</span>
        <button type="button" class="flowhelp" id="flowUpdateBtn" title="检查并安装新版本">
          ${ICON.verify}<span>版本更新</span>
        </button>
        <button type="button" class="flowhelp" id="flowHelpBtn" title="点开看使用说明">
          ${ICON.book}<span>使用说明</span>
        </button>
      </div>`;
  }
  return `<div class="flowbar">
      <div class="flowtitle">数据库变更流程</div>
      <div class="flowsteps">
        ${steps.map((st, i) => `<button type="button" class="flowstep${has(st.role) ? ' mine' : ''}" data-goto="${esc(st.tab)}"${has(st.role) ? '' : ' disabled'}>
            <span class="flownum">${st.n}</span>
            <span class="flowicon">${st.icon}</span>
            <span class="flowtext">
              <span class="flowt">${st.title}</span>
              <span class="flowwho">${st.who}${has(st.role) ? ' · 你可以做' : ''}</span>
              <span class="flowdesc">${st.desc}</span>
            </span>
            ${st.badge ? `<span class="flowbadge">${esc(st.badge)}</span>` : ''}
          </button>${i < steps.length - 1 ? arrow : ''}`).join('')}
      </div>
    </div>`;
}

function listToolbar() {
  const envItems = state.allEnvs.map((e) => ({ v: e.id, t: e.code }));
  const stItems = Object.keys(STATUS_CN).map((k) => ({ v: k, t: STATUS_CN[k] }));
  const cur = tabDefs().find((t) => t.id === state.tab) || {};
  // 链路进度里的符号含义（所有列表页在同一位置显示）
  const LEGEND = '链内状态：… 待审批　⏳ 待执行　▶ 执行中　✔ 已执行　✖ 失败/驳回　⊘ 已跳过　○ 草稿';
  return `<div class="panel-head" style="margin-bottom:8px">
      <h3 class="pagehead">${cur.icon || ''}<span>${esc(cur.label || '申请列表')}</span></h3>
      <span class="hint sm legend">${esc(LEGEND)}</span></div>
    <div class="searchbar">
    <button class="btn small" data-act="reload">刷新</button>
    <input type="text" id="kw" placeholder="搜索 单号/标题/申请人/库" value="${esc(state.keyword)}" />
    <span class="spacer"></span><span class="hint">共 ${state.total} 条</span>
  </div>
  <div class="filtrow"><span class="lab">状态</span>${filtChips('status', stItems, state.statusSel, '全部状态')}</div>
  <div class="filtrow"><span class="lab">环境</span>${filtChips('env', envItems, state.envSel, '全部环境')}</div>
  <div class="filtrow"><span class="lab">排序</span>
    <button class="fchip${state.sortBy === 'created' ? ' on' : ''}" data-sort="created">申请时间</button>
    <button class="fchip${state.sortBy === 'exec' ? ' on' : ''}" data-sort="exec">执行时间</button>
    <button class="btn ghost small" data-dir="1" title="切换升序/降序">${state.sortDir === 'desc' ? '↓ 新→旧' : '↑ 旧→新'}</button>
  </div>`;
}

function wireListToolbar() {
  const kw = $('kw');
  const doKw = () => { state.keyword = kw ? kw.value.trim() : ''; state.page = 1; loadList(scopeOf()); };
  if (kw) kw.addEventListener('change', doKw);
  const rl = document.querySelector('[data-act="reload"]');
  if (rl) rl.addEventListener('click', () => loadList(scopeOf()));
  // 状态/环境多选：点一下切换选中（再点取消），「全部」= 清空该项；条件一变回到第 1 页
  $('view').querySelectorAll('.fchip[data-f]').forEach((b) => b.addEventListener('click', () => {
    const f = b.getAttribute('data-f'), v = b.getAttribute('data-v');
    const sel = f === 'status' ? state.statusSel : state.envSel;
    if (!v) sel.length = 0;
    else { const i = sel.indexOf(v); if (i >= 0) sel.splice(i, 1); else sel.push(v); }
    state.page = 1;
    loadList(scopeOf());
  }));
  wirePager('', () => loadList(scopeOf()));
  // 排序：申请时间 / 执行时间 + 升降序切换（服务端排序，翻页也跟着走）
  $('view').querySelectorAll('[data-sort]').forEach((b) => b.addEventListener('click', () => {
    state.sortBy = b.getAttribute('data-sort'); state.page = 1; loadList(scopeOf());
  }));
  const dirBtn = $('view').querySelector('[data-dir]');
  if (dirBtn) dirBtn.addEventListener('click', () => {
    state.sortDir = state.sortDir === 'desc' ? 'asc' : 'desc'; state.page = 1; loadList(scopeOf());
  });
}

/* ================= 新建申请：① 环境（单选卡片）→ ② 目标库（多选卡片）→ ③ SQL ================= */
/* ---------- 图标（内联 SVG + currentColor，跟随主题；24×24 线性风格统一） ---------- */
const SVG = (d) => '<svg class="ic" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">' + d + '</svg>';
const ICON = {
  // 缺陷（测试域）：虫子 + 腿
  bug: SVG('<circle cx="12" cy="13.2" r="3.9"/><path d="M12 9.3V6.4"/><path d="M9.4 9.5 7 7.2"/><path d="M14.6 9.5 17 7.2"/><path d="M8.1 13.2H5.2"/><path d="M18.8 13.2h-2.9"/><path d="M9.2 16.2 7 18.4"/><path d="M14.8 16.2 17 18.4"/><path d="M12 17.1v2.7"/>'),
  list: SVG('<path d="M8 6h12M8 12h12M8 18h12"/><circle cx="4.2" cy="6" r="1.1" fill="currentColor" stroke="none"/><circle cx="4.2" cy="12" r="1.1" fill="currentColor" stroke="none"/><circle cx="4.2" cy="18" r="1.1" fill="currentColor" stroke="none"/>'),
  chart: SVG('<path d="M4 19.5h16"/><rect x="6" y="11" width="3.2" height="8.5" rx=".8"/><rect x="11.4" y="6.5" width="3.2" height="13" rx=".8"/><rect x="16.8" y="9" width="3.2" height="10.5" rx=".8"/>'),
  cloudUp: SVG('<path d="M12 16.5V6"/><path d="m8 10 4-4 4 4"/><path d="M5.5 15.5v2.4a2 2 0 0 0 2 2h9a2 2 0 0 0 2-2v-2.4"/>'),
  cloudDown: SVG('<path d="M12 5.5V16"/><path d="m8 12 4 4 4-4"/><path d="M5.5 15.5v2.4a2 2 0 0 0 2 2h9a2 2 0 0 0 2-2v-2.4"/>'),
  mine: SVG('<path d="M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8Z"/><path d="M14 3v5h5"/><path d="M9 12h6M9 16h4"/>'),
  approve: SVG('<circle cx="12" cy="12" r="9"/><path d="m8.5 12.4 2.4 2.4 4.6-5"/>'),
  execute: SVG('<circle cx="12" cy="12" r="9"/><path d="M10.2 8.6 15.6 12l-5.4 3.4Z"/>'),
  // 执行异常（执行中/执行失败）：警告三角
  alert: SVG('<path d="M12 4.2 21 19.4H3Z"/><path d="M12 9.6v4.5"/><path d="M12 16.9h.01"/>'),
  // 流程配置：节点串联
  pipe: SVG('<circle cx="5" cy="6" r="2.2"/><circle cx="19" cy="6" r="2.2"/><circle cx="12" cy="18" r="2.2"/><path d="M7.2 6h9.6M6.2 8l4.3 8M17.8 8l-4.3 8"/>'),
  // 按流程申请：文件 + 向右箭头
  pipeApply: SVG('<path d="M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h6"/><path d="M14 3v5h5"/><path d="M13 14h7"/><path d="m17.5 11.5 2.5 2.5-2.5 2.5"/>'),
  all: SVG('<path d="M8 6h12M8 12h12M8 18h12"/><circle cx="4.2" cy="6" r="1.1" fill="currentColor" stroke="none"/><circle cx="4.2" cy="12" r="1.1" fill="currentColor" stroke="none"/><circle cx="4.2" cy="18" r="1.1" fill="currentColor" stroke="none"/>'),
  // 单次申请：一张单据 + 笔
  single: SVG('<path d="M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h7"/><path d="M14 3v5h5"/><path d="M20.5 12.5 12 21l-3 .6.6-3 8.5-8.5a1.7 1.7 0 0 1 2.4 2.4Z"/>'),
  // 批量申请：多张单据 + 向右箭头（成批依次下发）
  batch: SVG('<path d="M8 4h6l4 4v5"/><path d="M14 4v5h5"/><path d="M5 12v6a2 2 0 0 0 2 2h4"/><path d="M16 15h5"/><path d="m18.5 12.5 3 2.5-3 2.5"/><path d="M5 8v3"/>'),
  env: SVG('<rect x="3" y="4" width="18" height="7" rx="2"/><rect x="3" y="13" width="18" height="7" rx="2"/><path d="M7 7.5h.01M7 16.5h.01"/>'),
  modules: SVG('<rect x="3" y="3" width="7.5" height="7.5" rx="1.5"/><rect x="13.5" y="3" width="7.5" height="7.5" rx="1.5"/><rect x="3" y="13.5" width="7.5" height="7.5" rx="1.5"/><rect x="13.5" y="13.5" width="7.5" height="7.5" rx="1.5"/>'),
  flows: SVG('<circle cx="6" cy="6.5" r="2.5"/><circle cx="18" cy="6.5" r="2.5"/><circle cx="12" cy="17.5" r="2.5"/><path d="M6 9v2.5a2 2 0 0 0 2 2h8a2 2 0 0 0 2-2V9"/><path d="M12 13.5v1.5"/>'),
  users: SVG('<circle cx="9.5" cy="8.5" r="3.2"/><path d="M4 19.5a5.6 5.6 0 0 1 11.2 0"/><path d="M16.2 6a3 3 0 0 1 0 5.6"/><path d="M17.6 19.5a5.6 5.6 0 0 0-1.8-4.1"/>'),
  audit: SVG('<rect x="5.5" y="4" width="13" height="17" rx="2"/><path d="M9.5 4V2.8h5V4"/><path d="M9 9.5h6M9 13h6M9 16.5h3.5"/>'),
  local: SVG('<path d="M10.2 13.8 13.8 10.2"/><path d="M8.4 8.4 6 10.8a3.4 3.4 0 0 0 4.8 4.8l2.4-2.4"/><path d="M15.6 15.6 18 13.2a3.4 3.4 0 0 0-4.8-4.8l-2.4 2.4"/>'),
  check: SVG('<circle cx="11" cy="11" r="6.2"/><path d="m15.6 15.6 4.4 4.4"/>'),
  verify: SVG('<path d="M12 3l7 3v5.6c0 4-3 7-7 9.4-4-2.4-7-5.4-7-9.4V6Z"/><path d="m9 12 2.2 2.2 4-4.2"/>'),
  send: SVG('<path d="m5 12.6 4 4L19 6.6"/>'),
  book: SVG('<path d="M4 5.5A2 2 0 0 1 6 3.5h6.5v17H6a2 2 0 0 0-2 2Z"/><path d="M20 5.5a2 2 0 0 0-2-2h-6.5v17H18a2 2 0 0 1 2 2Z"/>'),
};

/* ---------- SQL 检核结果（MySQL 基本语法 + 预执行） ---------- */
function checkResultHtml(r, opts) {
  const o = opts || {};
  const issues = r.issues || [];
  const errs = issues.filter((i) => i.level === 'error');
  const warns = issues.filter((i) => i.level === 'warn');
  let html = `<div class="split">
      ${o.label ? `<span class="chip info">${esc(o.label)}</span>` : ''}
      <span class="chip">${r.statementCount} 条语句</span>
      <span class="chip info">类型 ${esc(r.changeType)}</span>
      <span class="chip ${r.risk === 'high' ? 'err' : r.risk === 'medium' ? '' : 'ok'}">风险 ${esc(RISK_CN[r.risk] || r.risk)}</span>
      <span class="chip ${errs.length ? 'err' : 'ok'}">语法错误 ${errs.length}</span>
      <span class="chip">警告 ${warns.length}</span>
      ${(o.dbs && o.dbs.length) ? `<span class="chip">目标库 ${o.dbs.length} 个</span>` : ''}
    </div>`;
  if (errs.length) html += `<div class="errbox"><b>语法错误（必须改，否则不能提交）：</b><br>${errs.map((e) => esc(e.message)).join('<br>')}</div>`;
  if (warns.length) html += `<div class="warnbox"><b>风险提示（不影响提交，确认无误即可）：</b><br>${warns.map((e) => esc(e.message)).join('<br>')}</div>`;
  if ((r.blocked || []).length) html += `<div class="errbox"><b>以下原因会阻止提交 / 审批：</b><br>${r.blocked.map(esc).join('<br>')}</div>`;
  if ((r.warnings || []).length) html += `<div class="hint">${r.warnings.map(esc).join('<br>')}</div>`;
  if (r.dryRun && r.dryRun.length) {
    html += `<div class="sect" style="margin-top:8px"><h4>预执行结果（DML 真跑后回滚；DDL/DCL 不真跑，但已用 PREPARE 让 MySQL 校验语法）</h4>
      <table class="compact"><thead><tr><th>库</th><th>结果</th><th>跑了/跳过</th><th>连接</th><th>耗时</th><th>说明</th></tr></thead><tbody>` +
      r.dryRun.map((d) => `<tr>
        <td class="mono">${esc(d.db)}</td>
        <td>${d.status === 'ok' ? '<span class="chip ok">可以执行</span>' : '<span class="chip err">会失败</span>'}</td>
        <td>${d.ran} / ${d.skipped}</td><td>${connCell(d.connectMs)}</td><td>${d.ms} ms</td>
        <td class="hint">${esc(d.error || (d.skipped ? '有 ' + d.skipped + ' 条 DDL/DCL 未真执行（已用 PREPARE 校验语法；真实效果请到测试环境验证）' : '全部语句预演通过'))}</td></tr>`).join('') +
      '</tbody></table></div>';
  }
  return html;
}

async function renderNew() {
  state.selEnv = '';
  state.selDbs = [];
  state.envDbs = [];
  $('view').innerHTML = `<div class="panel">
    <div class="panel-head">
      <h3 class="pagehead">${ICON.single}<span>单次申请</span></h3>
      <span class="hint">① 点选环境 → ② 点选目标库（可分片多选）→ ③ 贴脚本 + SQL 检核</span>
    </div>

    <label class="field"><span>① 目标环境（单选）</span></label>
    <div class="envgrid" id="envGrid"></div>
    <div class="chainline" id="envHint">请选择环境</div>

    <div id="dbBox" class="hidden">
      <label class="field"><span>② 目标库（可多选；同一模块的分片结构一致，可点模块标题一次选全）</span></label>
      <div id="dbGroups"></div>
      <div class="chainline" id="dbHint"></div>
    </div>

    <div class="grid2">
      <label class="field"><span>变更任务名称（必填：写清因为什么原因要改库）</span><input id="nTitle" type="text" required placeholder="例如：R-2026-118 新增备注字段（需求：对公客户需记录备注）" /></label>
      <label class="field"><span>模块（按所选库自动带出）</span><input id="nModule" type="text" readonly /></label>
    </div>
    <div class="chainline" id="flowHint"></div>

    <label class="field"><span>③ SQL 脚本（多条用 ; 分隔；DDL/DML 皆可）</span>
      <textarea id="nSql" rows="10" spellcheck="false"></textarea>
    </label>

    <div class="grid2">
      <label class="field"><span>回滚脚本 / 应对措施（可空）</span><textarea id="nRollback" rows="3" spellcheck="false"></textarea></label>
      <label class="field"><span>变更原因 / 影响说明</span><textarea id="nReason" rows="3" spellcheck="false"></textarea></label>
    </div>

    <div class="row-actions">
      <button class="btn" id="btnCheckSql">${ICON.check}<span>检查语法</span></button>
      <button class="btn" id="btnCheckRun">${ICON.verify}<span>SQL 检核（语法 + 预执行）</span></button>
      <button class="btn primary" id="btnSubmitReq">${ICON.send}<span>提交审批</span></button>
      <span class="spacer"></span>
      ${parSelHtml('parSel')}
      <span class="hint" id="sqlHint">0 条语句</span>
    </div>
    <div class="hint">检核按 MySQL 语法做基本检查（关键字/引号/括号/必要子句/全角标点…）；预执行会在目标库里开事务跑一遍 DML/DQL 再回滚，<b>DDL/DCL 无法预演会跳过</b>（MySQL 的 DDL 隐式提交）。提交后脚本被哈希锁定。</div>
    <div id="checkOut"></div>
  </div>`;

  $('view').querySelectorAll('.envcard').forEach((c) => c.remove());
  renderEnvCards();
  on('nSql', 'input', updateSqlHint);
  on('btnCheckSql', 'click', () => checkSql(false));
  on('btnCheckRun', 'click', () => checkSql(true));
  on('btnSubmitReq', 'click', () => submitNew(true));
  await applyPrefill();
}

/** 「复制为新申请」带过来的内容：自动选好环境/库并把 SQL、原因填回去。 */
async function applyPrefill() {
  const p = state.prefill;
  state.prefill = null;
  if (!p) return;
  if (p.envId && state.envs.some((e) => e.id === p.envId)) {
    state.selEnv = p.envId;
    renderEnvCards();
    await loadEnvDbsForNew();
    state.selDbs = (p.dbNames || []).filter((d) => state.envDbs.some((x) => x.dbName === d));
    renderDbGroups();
    await afterDbChange();
  }
  if ($('nTitle')) $('nTitle').value = p.title || '';
  if ($('nSql')) $('nSql').value = p.sql || '';
  if ($('nRollback')) $('nRollback').value = p.rollback || '';
  if ($('nReason')) $('nReason').value = p.reason || '';
  updateSqlHint();
}

/* 级别标签：可选、可新增、可重命名/删除（存审核库，全环境共享） */
async function loadLevels() {
  try {
    const r = await call('level/list', {}, 60000);
    state.levels = r.levels || [];
  } catch (e) { state.levels = []; }
}

function renderLevelTags(selected) {
  const box = $('eLevelTags');
  if (!box) return;
  const list = state.levels || [];
  const manage = !!state.lvManage;
  const tags = list.map((lv) => {
    const on = lv.code === selected;
    if (!manage) return `<button type="button" class="lvtag${on ? ' on' : ''}" data-lv="${esc(lv.code)}">${esc(lv.code)}${lv.usedCount ? ` <span class="lvuse">${lv.usedCount}</span>` : ''}</button>`;
    const mini = lv.id
      ? `<button type="button" class="lvmini" data-lvedit="${esc(lv.id)}" data-lvcode="${esc(lv.code)}" title="重命名">✎</button>
      <button type="button" class="lvmini danger" data-lvdel="${esc(lv.id)}" data-lvcode="${esc(lv.code)}" title="删除">✕</button>`
      : '<span class="hint" title="这个级别还没有落库，刷新页面后再试">（未落库）</span>';
    return `<span class="lvwrap"><button type="button" class="lvtag${on ? ' on' : ''}" data-lv="${esc(lv.code)}">${esc(lv.code)}${lv.usedCount ? ` <span class="lvuse">${lv.usedCount}</span>` : ''}</button>${mini}</span>`;
  }).join('');
  box.innerHTML = tags +
    `<span class="lvadd"><input id="lvNew" type="text" placeholder="＋ 新增级别" spellcheck="false" /><button type="button" class="btn small" id="lvAddBtn">添加</button>
      <button type="button" class="btn small" id="lvManageBtn">${manage ? '完成管理' : '管理级别'}</button></span>` +
    (manage ? '<div class="hint" style="margin-top:4px">管理级别：点 <b>✎</b> 改名（会同步更新用到它的环境）、<b>✕</b> 删除（还有环境在用会被拒绝）；标签后面的小数字是「多少环境在用」。</div>' : '');
  box.querySelectorAll('[data-lv]').forEach((b) => b.addEventListener('click', () => {
    state.editLevel = b.getAttribute('data-lv');
    renderLevelTags(state.editLevel);
    renderFlowTags(state.editFlowId);
  }));
  on('lvAddBtn', 'click', async () => {
    const v = $('lvNew').value.trim();
    if (!v) return;
    try {
      await call('level/save', { id: '', code: v, sortNo: 100 }, 30000);
      await loadLevels();
      state.editLevel = v;
      renderLevelTags(v);
      setStatus(`已新增级别 ${v}`, 'ok');
    } catch (e) { setStatus('新增级别失败：' + e.message, 'err'); }
  });
  on('lvNew', 'keydown', (ev) => { if (ev.key === 'Enter') { ev.preventDefault(); $('lvAddBtn').click(); } });
  on('lvManageBtn', 'click', () => { state.lvManage = !state.lvManage; renderLevelTags(state.editLevel); });
  box.querySelectorAll('[data-lvedit]').forEach((b) => b.addEventListener('click', async () => {
    const oldCode = b.getAttribute('data-lvcode');
    const v = await dialog({ title: `重命名级别 ${oldCode}`, okText: '保存', fields: [{ name: 'code', label: '新级别名称', value: oldCode }], validate: (x) => x.code ? null : '不能为空' });
    if (!v) return;
    try {
      const r = await call('level/save', { id: b.getAttribute('data-lvedit'), code: v.code, sortNo: 100 }, 30000);
      await loadLevels();
      if (state.editLevel === oldCode) state.editLevel = v.code;
      renderLevelTags(state.editLevel);
      setStatus(`已重命名为 ${v.code}` + (r.renamedEnvs ? `（同步更新 ${r.renamedEnvs} 个环境）` : ''), 'ok');
    } catch (e) { setStatus('重命名失败：' + e.message, 'err'); }
  }));
  box.querySelectorAll('[data-lvdel]').forEach((b) => b.addEventListener('click', async () => {
    const code = b.getAttribute('data-lvcode');
    const ok = await dialog({ title: `删除级别 ${code}`, text: '如果还有环境在用这个级别，会提示先改掉那些环境。', okText: '确认删除' });
    if (!ok) return;
    try {
      await call('level/delete', { id: b.getAttribute('data-lvdel'), code }, 30000);
      await loadLevels();
      if (state.editLevel === code) state.editLevel = '';
      renderLevelTags(state.editLevel);
      setStatus(`已删除级别 ${code}`, 'ok');
    } catch (e) { setStatus('删除失败：' + e.message, 'err'); }
  }));
}

/* 审批流程标签：选环境用哪条流程（不选=免审批） */
function renderFlowTags(selected) {
  const box = $('eFlowTags');
  if (!box) return;
  const flows = (state.flows || []).filter((f) => f.enabled || f.id === selected);
  box.innerHTML = `<button type="button" class="lvtag${!selected ? ' on' : ''}" data-flow="">免审批</button>` +
    flows.map((f) => `<button type="button" class="lvtag${f.id === selected ? ' on' : ''}" data-flow="${esc(f.id)}">${esc(f.name)}<span class="lvuse">${f.requiredVotes}票</span></button>`).join('');
  box.querySelectorAll('[data-flow]').forEach((b) => b.addEventListener('click', () => {
    state.editFlowId = b.getAttribute('data-flow');
    renderFlowTags(state.editFlowId);
  }));
  const f = flows.find((x) => x.id === selected);
  const hint = $('eFlowHint');
  if (hint) {
    hint.innerHTML = f
      ? `流程 <b>${esc(f.flowNo)} · ${esc(f.name)}</b>：审批人 ${f.approverNames.map(esc).join('、') || '（未设置）'}（${f.rule === 'any' ? '任一批准即通过' : '全部批准才通过'} → 需 ${f.requiredVotes} 票）；执行人 <b>${(f.executorNames && f.executorNames.length ? f.executorNames : (f.executorName ? [f.executorName] : [])).map(esc).join('、') || '（未设置，按环境规则）'}</b>`
      : '未关联流程 = <b>免审批</b>：提交即通过，申请人/执行人可直接执行。';
  }
}

function renderEnvCards() {
  const box = $('envGrid');
  if (!box) return;
  box.innerHTML = state.envs.map((e) => `
    <button type="button" class="envcard${state.selEnv === e.id ? ' on' : ''}" data-env="${esc(e.id)}">
      <span class="code">${esc(e.code)}</span>
      <span class="nm">${esc(e.name || '')}</span>
      <span class="meta">${esc(e.level || '')} · 审批 ${e.requiredApprovals} 人 · ${e.executorRequired ? '执行人执行' : '申请人可执行'} · ${e.dbCount || 0} 个库</span>
      <span class="meta">${esc(e.modules || '未配置库')}</span>
    </button>`).join('') || '<span class="hint">还没有环境：请管理员先到「环境管理」里建环境与库</span>';
  box.querySelectorAll('.envcard').forEach((btn) => btn.addEventListener('click', () => {
    const id = btn.getAttribute('data-env');
    state.selEnv = state.selEnv === id ? '' : id;
    state.selDbs = [];
    renderEnvCards();
    loadEnvDbsForNew();
  }));
  const env = state.envs.find((e) => e.id === state.selEnv);
  if ($('envHint')) {
    $('envHint').innerHTML = env
      ? `已选环境：<b>${esc(env.code)}</b>（${esc(env.name || '')}）　审批 ${env.requiredApprovals} 人；${env.executorRequired ? '需执行人执行' : '申请人可执行'}`
      : '请选择环境（单选）';
  }
  $('dbBox')?.classList.toggle('hidden', !env);
}

async function loadEnvDbsForNew() {
  if (!state.selEnv) { state.envDbs = []; $('dbGroups').innerHTML = ''; return; }
  $('dbGroups').innerHTML = '<div class="muted small">读取库清单…</div>';
  try {
    const res = await call('env/dbs', { envId: state.selEnv, onlyEnabled: true }, 60000);
    state.envDbs = res.dbs || [];
  } catch (e) {
    $('dbGroups').innerHTML = `<div class="errbox">读取库清单失败：${esc(e.message)}</div>`;
    return;
  }
  renderDbGroups();
}

function renderDbGroups() {
  const box = $('dbGroups');
  if (!box) return;
  if (!state.envDbs.length) {
    box.innerHTML = '<div class="warnbox">该环境还没有配置库：请管理员到「环境管理」里为它添加模块与库（可一键从连接批量导入）</div>';
    return;
  }
  const mods = [...new Set(state.envDbs.map((d) => d.moduleCode))];
  box.innerHTML = mods.map((m) => {
    const list = state.envDbs.filter((d) => d.moduleCode === m);
    const name = list[0].moduleName || '';
    const allOn = list.every((d) => state.selDbs.includes(d.dbName));
    const cards = list.map((d) => `
      <button type="button" class="envcard${state.selDbs.includes(d.dbName) ? ' on' : ''}" data-db="${esc(d.dbName)}">
        <span class="code">${esc(d.dbName)}</span>
        <span class="meta">分片 ${d.shard || '-'} · 连接 ${esc(d.connName || '(继承环境)')}</span>
      </button>`).join('');
    return `<div style="margin-bottom:8px">
      <div class="split"><span class="chip info">模块 ${esc(m)}${name ? '（' + esc(name) + '）' : ''}</span>
        <button class="btn small" data-mod="${esc(m)}">${allOn ? '取消该模块' : '选中该模块全部 ' + list.length + ' 个库'}</button></div>
      <div class="envgrid" style="margin-top:6px">${cards}</div>
    </div>`;
  }).join('');
  box.querySelectorAll('[data-db]').forEach((btn) => btn.addEventListener('click', () => {
    const db = btn.getAttribute('data-db');
    const i = state.selDbs.indexOf(db);
    if (i >= 0) state.selDbs.splice(i, 1); else state.selDbs.push(db);
    renderDbGroups();
    afterDbChange();
  }));
  box.querySelectorAll('[data-mod]').forEach((btn) => btn.addEventListener('click', () => {
    const m = btn.getAttribute('data-mod');
    const dbs = state.envDbs.filter((d) => d.moduleCode === m).map((d) => d.dbName);
    const allOn = dbs.every((d) => state.selDbs.includes(d));
    if (allOn) state.selDbs = state.selDbs.filter((x) => !dbs.includes(x));
    else dbs.forEach((d) => { if (!state.selDbs.includes(d)) state.selDbs.push(d); });
    renderDbGroups();
    afterDbChange();
  }));
  $('dbHint').innerHTML = state.selDbs.length
    ? `已选 ${state.selDbs.length} 个库：${state.selDbs.map(esc).join('、')}（同一脚本会对每个库各执行一遍）`
    : '请勾选目标库';
}

async function afterDbChange() {
  const mods = [...new Set(state.selDbs.map((db) => (state.envDbs.find((d) => d.dbName === db) || {}).moduleCode).filter(Boolean))];
  // 值必须是英文逗号（后端按 , 拆分）；界面上仍用「、」显示不直观，统一用逗号
  if ($('nModule')) $('nModule').value = mods.length ? mods.join(',') : '';
  updateSqlHint();
  renderEffectiveFlowHint();
}

/** 提示这次提交会用哪条审批流程：**模块库绑定的优先**，没绑才用环境的。 */
function renderEffectiveFlowHint() {
  const el = $('flowHint');
  if (!el) return;
  const env = state.envs.find((e) => e.id === state.selEnv) || {};
  const picked = state.selDbs.map((db) => state.envDbs.find((d) => d.dbName === db) || {});
  const modFlows = [...new Set(picked.map((d) => d.flowName).filter(Boolean))];
  const modCodes = [...new Set(picked.map((d) => d.moduleCode).filter(Boolean))];
  if (!state.selDbs.length) { el.innerHTML = '③ 提交后会按所选库决定审批流程（模块库绑定优先 → 环境默认）'; return; }
  if (modFlows.length > 1) {
    el.innerHTML = `<span class="chip err">所选的库绑定了不同流程</span> ${modFlows.map(esc).join('、')} —— 同一模块的分片必须共用一个流程，请分两次提交`;
    return;
  }
  if (modFlows.length === 1) {
    const boundMods = [...new Set(picked.filter((d) => d.flowName).map((d) => d.moduleCode))];
    const inherited = modCodes.filter((m) => !boundMods.includes(m));
    el.innerHTML = `③ 本次审批流程：<b>${esc(modFlows[0])}</b> <span class="chip info">模块库绑定</span>` +
      `<span class="hint">（模块 ${esc(boundMods.join('、'))} 绑定了流程，优先于环境的${inherited.length ? '；' + esc(inherited.join('、')) + ' 没绑，用环境的' : ''}）</span>`;
    return;
  }
  el.innerHTML = env.flowName
    ? `③ 本次审批流程：<b>${esc(env.flowName)}</b> <span class="chip">继承环境</span><span class="hint">（所选的库没有单独绑定流程）</span>`
    : '③ 本次审批流程：<span class="chip">免审批</span><span class="hint">（模块库和环境都没绑流程，提交即通过）</span>';
}

function updateSqlHint() {
  const v = ($('nSql') || {}).value || '';
  const flat = v.split('\n').map((l) => l.trim()).filter((l) => l && !l.startsWith('--')).join(' ');
  const n = flat.split(';').filter((x) => x.trim()).length;
  const el = $('sqlHint');
  if (el) el.textContent = `${n} 条语句 · ${v.length} 字符`;
}

/* ---------- 多库并发（1 = 串行；库内语句永远按顺序） ---------- */
const PAR_KEY = 'scr.parallel';
function curParallel() {
  const el = document.getElementById('parSel');
  let v = el ? parseInt(el.value, 10) : NaN;
  if (!isFinite(v) || v <= 0) v = parseInt(LS.getItem(PAR_KEY) || '4', 10) || 4;   // LS：沙箱 iframe 里可能是空实现
  LS.setItem(PAR_KEY, String(v));
  return v;
}
function parSelHtml(id) {
  const cur = parseInt(LS.getItem(PAR_KEY) || '4', 10) || 4;
  const opts = [1, 2, 4, 8, 16];
  return '<label class="field inline" title="多库执行时同时跑几个库；库内语句始终按顺序执行。库在同一实例上时并发受该实例限制。">'
    + '<span>多库并发</span><select id="' + (id || 'parSel') + '">'
    + opts.map((v) => '<option value="' + v + '"' + (v === cur ? ' selected' : '') + '>'
      + (v === 1 ? '串行（1 个库）' : v + ' 个库同时') + '</option>').join('')
    + '</select></label>';
}

async function checkSql(dryRun) {
  const out = $('checkOut');
  const sql = $('nSql').value;
  if (!state.selEnv) { out.innerHTML = '<div class="errbox">请先选择目标环境</div>'; return; }
  if (!state.selDbs.length) { out.innerHTML = '<div class="errbox">请先勾选目标库</div>'; return; }
  try {
    out.innerHTML = `<div class="muted small">${dryRun ? '语法检查 + 预执行（会在目标库开事务跑一遍再回滚）…' : '语法检查中…'}</div>`;
    const r = await call('request/check', { envId: state.selEnv, sql, dbNames: state.selDbs, dryRun: !!dryRun, parallel: curParallel() }, 300000);
    const envCode = (state.envs.find((e) => e.id === state.selEnv) || {}).code || '';
    out.innerHTML = checkResultHtml(r, { label: `环境 ${envCode}`, dbs: r.targetDbs });
  } catch (e) {
    out.innerHTML = `<div class="errbox">检核失败：${esc(e.message)}</div>`;
  }
}

async function submitNew(submit) {
  const sql = $('nSql').value;
  const nTitle = (($('nTitle') || {}).value || '').trim();
  if (!nTitle) return setStatus('请填写变更任务名称：写清因为什么原因要改库（需求号/缺陷号 + 一句话原因）', 'err');
  if (!sql.trim()) return setStatus('请填写 SQL 脚本', 'err');
  if (!state.selEnv) return setStatus('请选择目标环境', 'err');
  if (!state.selDbs.length) return setStatus('请勾选目标库', 'err');
  if (submit) {
    const ok = await dialog({
      title: '提交变更申请',
      text: `环境：${(state.envs.find((e) => e.id === state.selEnv) || {}).code}\n目标库（${state.selDbs.length}）：${state.selDbs.join('、')}\n\n提交后脚本内容将被哈希锁定，任何人修改都会导致执行被拒绝。`,
      okText: '确认提交',
    });
    if (!ok) return;
  }
  const modsSel = [...new Set(state.selDbs.map((db) => (state.envDbs.find((d) => d.dbName === db) || {}).moduleCode).filter(Boolean))];
  try {
    setStatus('提交申请…');
    if (modsSel.length > 1) {
      // 跨模块：1 张主单 + 每模块 1 张子单，各自审批、各自执行，主单只做进度汇总
      const ro = await call('rollout/create', {
        title: nTitle, envIds: [state.selEnv], moduleCode: modsSel.join(','),
        tables: [], sql, rollbackSql: $('nRollback').value, reason: $('nReason').value,
        submit, source: 'single', splitByModule: true,
        envModules: [{ envId: state.selEnv, moduleCode: modsSel.join(','), dbNames: state.selDbs }],
      }, 300000);
      setStatus(`已按模块拆单：${ro.rolloutNo}（${ro.childCount} 张子单：${modsSel.join('、')}），各自审批、各自执行`, 'ok');
      await openRollout(ro.id);
      refreshCounts();
      return;
    }
    const r = await call('request/create', {
      title: nTitle, envId: state.selEnv, dbNames: state.selDbs,
      moduleCode: $('nModule').value, sql,
      rollbackSql: $('nRollback').value, reason: $('nReason').value, submit,
    }, 180000);
    setStatus(`${submit ? '已提交' : '已保存草稿'}：${r.reqNo}（${STATUS_CN[r.status] || r.status}）`, 'ok');
    state.tab = 'mine';
    await loadList('mine');
    refreshCounts();
  } catch (e) {
    setStatus('提交失败：' + e.message, 'err');
    $('checkOut').innerHTML = `<div class="errbox">${esc(e.message)}</div>`;
  }
}

/* ================= 申请详情 ================= */
/* 执行中：把"最后活动多久之前"做成会跳的，避免用户盯着一个不动的「执行中」干等 */
let runTicker = null;
let progPoll = null;
function startRunTicker(baseAt) {
  if (runTicker) { clearInterval(runTicker); runTicker = null; }
  if (!$('runIdle')) return;
  const base = Date.parse(String(baseAt || '').replace(' ', 'T'));
  const paint = () => {
    const el = $('runIdle');
    if (!el) { if (runTicker) { clearInterval(runTicker); runTicker = null; } return; }
    if (!base || isNaN(base)) { el.textContent = '未知'; return; }
    const sec = Math.max(0, Math.round((Date.now() - base) / 1000));
    el.textContent = sec < 60 ? sec + ' 秒前' : (Math.floor(sec / 60) + ' 分 ' + (sec % 60) + ' 秒前');
    const w = $('runWatch');
    if (w) { if (sec > 120) w.classList.add('errbox'); else w.classList.remove('errbox'); }
  };
  paint();
  runTicker = setInterval(paint, 5000);
}

/* 详情页的“执行进度 / 上次断在哪”：执行中每 3 秒原地刷新一行，不整页重绘 */
function fmtDur(sec) {
  const s = Math.max(0, Number(sec) || 0);
  return s < 60 ? s + ' 秒' : Math.floor(s / 60) + ' 分 ' + (s % 60) + ' 秒';
}
function lastProgText(p) {
  return `<b>上次执行停在哪</b>：${esc(p.db || '（还没开始任何库）')}`
    + (p.dbTotal ? `（第 ${p.dbIndex}/${p.dbTotal} 个库）` : '')
    + (p.stmtTotal ? ` · 第 ${p.seq}/${p.stmtTotal} 条` : '')
    + ` · 已跑 ${fmtDur(p.elapsedSec)} · 更新于 ${esc(p.at)}（${esc(p.host)}）`;
}
function paintProg(st) {
  const el = $('lastProg');
  if (!el || !st) return;
  el.innerHTML = `<b>执行进度</b>：${st.db ? esc(st.db) : '准备中'}`
    + (st.dbTotal ? `（第 ${st.dbIndex || 0}/${st.dbTotal} 个库）` : '')
    + (st.stmtTotal ? ` · 第 ${st.seq || 0}/${st.stmtTotal} 条` : '')
    + (st.elapsedSec != null ? ` · 已跑 ${fmtDur(st.elapsedSec)}` : '')
    + (st.last ? ` · 最近：${esc(st.last)}` : '');
}
async function startProgPoll(id) {
  if (progPoll) { clearInterval(progPoll); progPoll = null; }
  if (!$('lastProg')) return;
  const tick = async () => {
    if (!$('lastProg')) { if (progPoll) { clearInterval(progPoll); progPoll = null; } return; }
    try {
      const st = await call('request/progress', { id }, 20000);
      const el = $('lastProg');
      if (!el) return;
      if (st && st.running) {
        // 本机在跑 → 用内存进度（秒级）；别处/重启后 → 用落库进度（10 秒一次）
        if (st.live && st.db) paintProg(st);
        else if (st.progress) el.innerHTML = lastProgText(st.progress);
        else el.innerHTML = '执行进度：等待后端上报（每 10 秒一次）…';
        return;
      }
      // 跑完了：收尾一次再停（成功的单子进度行会被清掉，这里就把整行收起来）
      if (progPoll) { clearInterval(progPoll); progPoll = null; }
      el.innerHTML = st && st.progress ? lastProgText(st.progress) : '';
      // 状态已经不是执行中：整页刷一次，把执行结果/按钮切过来（只发生一次）
      if (st && st.status && st.status !== 'running') { await openDetail(id); return; }
    } catch (e) { /* 侧车重启/会话失效：保留上一次显示，不清空 */ }
  };
  tick();
  progPoll = setInterval(tick, 3000);
}

/* 执行/预演：后台任务 + 每 1.5 秒查一次进度（长脚本、多库能看见跑到第几个库第几条） */
async function execWithProgress(id, dryRun, label) {
  const t0 = Date.now();
  try { await call('request/executeStart', { id, dryRun, stopOnError: true, parallel: curParallel() }, 60000); }
  catch (e) {
    // 老版本 sidecar 没有 executeStart：退回同步执行（没有进度，但不会直接失败）
    if (/未知方法|Unknown method|not found/i.test(String(e.message))) {
      setStatus((label || '执行') + '中（当前后端不支持进度，请稍候）…');
      try { await call('request/execute', { id, dryRun, stopOnError: true, parallel: curParallel() }, 1800000); }
      catch (e2) { setStatus((label || '执行') + '失败：' + e2.message, 'err'); }
      await openDetail(id);
      return;
    }
    return setStatus((label || '执行') + '启动失败：' + e.message, 'err');
  }
  let st = null, miss = 0;
  for (let n = 0; n < 2400; n++) {
    await new Promise((r) => setTimeout(r, 1500));
    try {
      st = await call('request/executeStatus', { id }, 30000);
      if (!st) throw new Error('空结果');
      miss = 0;
    } catch (e) {
      // 侧车重启/任务丢失时进度会读不到：连续 3 次就停止轮询并刷新单据，不报红字
      if (++miss >= 3) {
        setStatus((label || '执行') + '：进度读取中断（后端可能重启），已刷新单据状态', '');
        await openDetail(id);
        return;
      }
      continue;
    }
    if (!st.running) break;
    const sec = Math.floor((Date.now() - t0) / 1000);
    setStatus(`${label || '执行'}中：库 ${st.dbIndex || '-'}/${st.dbTotal || '-'}`
      + (st.db ? `（${st.db}）` : '') + ` · 第 ${st.seq || 0}/${st.stmtTotal || 0} 条`
      + (st.last ? `（${st.last}）` : '') + ` · 已 ${sec}s`);
    paintProg(st);   // 详情页那一行也实时跳，不用等整页刷新
  }
  if (st && st.state === 'error') setStatus((label || '执行') + '失败：' + st.error, 'err');
  else setStatus((label || '执行') + '完成', 'ok');
  await openDetail(id);
}

async function openDetail(id, opts) {
  // 记住"从哪来"：列表页 → 返回列表；从链路详情点进来的 → 返回那条链路
  if (opts && opts.fromRollout) state.detailFromRollout = opts.fromRollout;
  else { state.detailFromRollout = ''; state.detailFromTab = state.tab; }
  $('view').innerHTML = '<div class="muted small">加载中…</div>';
  try {
    const d = await call('request/get', { id }, 60000);
    if (!d || !d.request) {
      $('view').innerHTML = `<div class="errbox">加载失败：后端没有返回单据 ${esc(id)}（可能审核库连接异常，或该单已被删除）。</div>`;
      return;
    }
    state.detail = d;
    state.lastRequestId = id;          // 记住单号：执行耗时久，用户可能切走标签页
    renderDetail();
    if (d.request && d.request.status === 'running')
      startRunTicker(d.request.updatedAt || d.request.execAt);
    if (d.request && d.request.status === 'running')
      startProgPoll(id);
  } catch (e) {
    $('view').innerHTML = `<div class="errbox">加载失败：${esc(e.message)}</div>`;
  }
}

// 连接列：>0 = 本次真实建连耗时；-1 = 复用了同实例已有连接；0 = 老记录/未记录
function connCell(ms) {
  const v = Number(ms || 0);
  if (v > 0) return `${v} ms`;
  if (v < 0) return '<span class="hint" title="同一实例上的其它库已建过连接，本库直接复用">复用</span>';
  return '<span class="hint">—</span>';
}
// 纯文本版（导出 Markdown 用）
function connMs(ms) {
  const v = Number(ms || 0);
  return v > 0 ? `${v}ms` : v < 0 ? '复用连接' : '未记录';
}

/** 流转记录行（详情页与"检核后就地刷新"共用一份，避免两处渲染不一致）。 */
const ACTION_CN = {
  draft: '保存草稿', submit: '提交审批', check: '脚本检核', approve: '审批通过', reject: '退回',
  withdraw: '撤回', cancel: '废弃', execute: '执行', execute_error: '执行异常', execute_failed: '执行失败',
  rollback: '作废回退', skip: '管理员跳过', reset: '重置卡住',
};
function actionRowsHtml(acts) {
  const rows = (acts || []).map((a) =>
    `<tr><td class="hint nw">${esc((a.at || '').slice(0, 16))}</td><td class="nw">${esc(a.actorLabel || a.actor)}</td><td class="nw"><span class="chip">${esc(ACTION_CN[a.action] || a.action)}</span></td><td>${esc(a.comment)}</td></tr>`).join('');
  return rows || '<tr><td colspan="4" class="hint">无</td></tr>';
}

function renderDetail() {
  const d = state.detail;
  if (!d || !d.request) return;      // 详情没加载完（例如执行中被切走标签页）：不再抛 TypeError
  const r = d.request, env = d.env || {};
  const statements = (d.analysis.statements || []).map((s) =>
    `<tr><td class="mono">${s.seq}</td><td>${esc(s.type)}</td><td class="mono">${esc(s.target)}</td>
      <td>${(s.flags || []).map((f) => `<span class="chip err">${esc(f)}</span>`).join(' ') || '<span class="hint">—</span>'}</td>
      <td class="mono small">${esc(s.preview)}</td></tr>`).join('');
  // 流转记录用共享渲染函数：检核完成后要就地刷新这段（用户最直接的反馈就是“做了检核但流转里看不到”）
  const actions = actionRowsHtml(d.actions);
  const logs = (d.execLogs || []).map((l) =>
    `<tr><td class="mono nw">${esc(l.dbName || '')}</td><td class="mono nw">${l.seqNo}</td><td class="nw">${esc(l.stmtType)}</td>
      <td class="nw"><span class="badge ${l.status === 'ok' ? 'executed' : l.status === 'error' ? 'failed' : 'draft'}">${esc(l.status)}</span></td>
      <td class="nw">${l.affected}</td><td class="nw">${connCell(l.connectMs)}</td><td class="nw">${l.durationMs} ms</td><td class="hint">${esc(l.error)}</td>
      <td class="mono small">${esc(l.statementText)}</td></tr>`).join('');

  const btns = [];
  const mc = d.myChecks || { syntax: false, dryRun: false, required: true, syntaxError: false };
  const checkReady = (!mc.required) || (mc.syntax && mc.dryRun);
  // 审批前必须先做脚本检核：这两个按钮高亮、放最前面
  const canInspect0 = d.canApprove || d.canExecute || d.isAdmin
    || (state.user && (state.user.roles || []).some((x) => x === 'approver' || x === 'executor'));
  if (canInspect0) {
    btns.push('<button class="btn checkbtn' + (mc.syntax ? ' done' : '') + '" id="dCheckSql">' + ICON.check
      + '<span>' + (mc.syntax ? '① 检查语法 ✓' : '① 检查语法') + '</span></button>');
    btns.push('<button class="btn checkbtn' + (mc.dryRun ? ' done' : '') + '" id="dCheckRun">' + ICON.verify
      + '<span>' + (mc.dryRun ? '② SQL 检核（预执行）✓' : '② SQL 检核（语法 + 预执行）') + '</span></button>');
  }
  if (r.status === 'pending' && d.canApprove) {
    if (checkReady) {
      btns.push('<button class="btn primary" id="dApprove">批准</button>');
    } else {
      btns.push('<button class="btn primary" id="dApprove" disabled title="请先完成 ① 检查语法 和 ② SQL 检核（语法 + 预执行），才能批准">'
        + '批准（请先完成检核）</button>');
    }
    btns.push('<button class="btn danger" id="dReject">退回</button>');
  }
  if ((r.status === 'approved' || r.status === 'failed') && d.canExecute && !d.execBlock) {
    btns.push('<button class="btn" id="dDry">预演 DML（DDL 会跳过）</button>');
    btns.push('<button class="btn primary" id="dExec">' + (r.status === 'failed' ? '重试执行' : '执行') + '到 ' + esc(env.code) + '（' + (r.dbNames || []).length + ' 个库）</button>');
    if ((r.dbNames || []).length > 1) btns.push(parSelHtml('parSel'));
  }
  if ((r.status === 'approved' || r.status === 'failed') && d.canExecute && d.execBlock) {
    btns.push('<button class="btn" id="dDry">预演 DML（DDL 会跳过）</button>');
    btns.push('<button class="btn" disabled title="' + esc(d.execBlock) + '">等待前序环境</button>');
  }
  if (d.isAdmin && d.rollout && r.status !== 'executed' && r.status !== 'cancelled') {
    btns.push('<button class="btn ghost small danger" id="dSkip">管理员跳过该环节</button>');
  }
  if (r.status === 'running' && d.isAdmin) btns.push('<button class="btn danger" id="dReset">重置为待执行（执行被中断）</button>');
  // 撤回 = 收回自己待审批的单子回到草稿（可改再提交）；和"废弃"是两回事
  if (d.canWithdraw) btns.push('<button class="btn" id="dWithdraw">撤回（回到草稿，可修改后重新提交）</button>');
  if (r.status === 'draft') btns.push('<button class="btn primary" id="dSubmit">提交审批</button>');
  if (d.canCancel) btns.push('<button class="btn danger" id="dCancel">废弃（不再使用，不可恢复）</button>');
  if (d.canEdit) btns.push('<button class="btn" id="dEditResubmit">修改后重新提交</button>');
  btns.push('<button class="btn ghost small" id="dCopyNew">复制为新申请</button>');
  btns.push('<button class="btn ghost small" id="dCopy">复制 SQL</button>');
  btns.push('<button class="btn ghost small" id="dExport">导出申请单</button>');

  $('view').innerHTML = `
    <div class="panel">
      <div class="split">
        <button class="btn small" id="dBack">← 返回</button>
        <span class="spacer"></span>
        <span class="badge ${esc(r.status)}">${esc(STATUS_CN[r.status] || r.status)}</span>
        <span class="badge risk-${esc(r.risk)}">风险 ${esc(RISK_CN[r.risk] || r.risk)}</span>
      </div>
      <div class="detail-hero" style="margin-top:10px">
        <div class="dh-title">${esc(r.title)}</div>
        <div class="dh-meta">
          <b class="mono">${esc(r.reqNo)}</b>
          <span class="chip applicant" title="申请人">${esc(d.applicantLabel || r.applicantLabel || r.applicant)}</span>
          <span class="chip">${esc(r.changeType)} · ${r.statementCount} 条</span>
          ${d.rollout ? `<span class="chip info">批量申请 ${esc(d.rollout.rolloutNo)} 第 ${esc(d.rollout.seq)}/${esc(d.rollout.total)} 环</span>` : ''}
        </div>
        <div class="kv-strip">
          <div><div class="k">环境 / 模块</div><div class="v">${esc((d.env && d.env.name) ? d.env.name + '（' + r.envCode + '）' : r.envCode)} / ${esc((d.moduleLabels && d.moduleLabels.length) ? d.moduleLabels.join('、') : (r.moduleCode || '—'))}</div></div>
          <div><div class="k">目标库（${(r.dbNames || []).length} 个）</div><div class="v mono small">${(r.dbNames || []).map(esc).join('、') || esc(r.dbName)}</div></div>
          <div><div class="k">审批进度</div><div class="v">${d.approvers.length}/${d.requiredApprovals}${d.approvers.length ? '（' + esc(d.approvers.join('、')) + '）' : ''}</div></div>
          ${d.rollout ? `<div><div class="k">链路进度</div><div class="v">${esc(d.rollout.progress)}</div></div>` : ''}
        </div>
        ${r.reason ? `<div class="hint" style="margin-top:8px">变更原因：${esc(r.reason)}</div>` : ''}
      </div>
      ${d.execBlock ? `<div class="warnbox">⚠ ${esc(d.execBlock)}</div>` : ''}
      ${r.status === 'running' ? `<div class="warnbox" id="runWatch">⏳ <b>执行中</b>：最后活动 <b id="runIdle">计算中…</b>（执行期间每 10 秒刷一次心跳）
        <div class="hint">超过 ${esc(String((state.execTimeoutMin || 10)))} 分钟没有任何进展，后端会自动 KILL 服务端语句并把单据标记为「执行失败」；<b>含 DDL 的脚本按 30 分钟</b>（重建大表本就慢，别当成卡死）。也可点下面的「重置为待执行」。</div></div>` : ''}
      ${d.flow ? `<div class="chip info">流程 ${esc(d.flow.flowNo)} · ${esc(d.flow.name)}</div>
        <div class="hint">${d.flowSnapshot ? '规则已冻结 · ' + esc(({envModule:'环境内模块专用',moduleDefault:'模块默认',envDefault:'环境默认'})[d.flowSource] || d.flowSource || '') : '旧单：沿用原流程规则'}</div>
        <div class="hint">审批人：${(d.flow.approverNames || []).map(esc).join('、') || '—'}（${d.flow.rule === 'any' ? '任一批准' : '全部批准'} → ${d.flow.requiredVotes} 票）</div>
        <div class="hint">执行人：${(d.flow.executorNames && d.flow.executorNames.length ? d.flow.executorNames : (d.flow.executorName ? [d.flow.executorName] : [])).map(esc).join('、') || '按环境规则'}</div>` : '<div class="hint">未关联审批流程（免审批）</div>'}
      ${r.status === 'executed' || r.status === 'failed' ? `<div class="${r.status === 'executed' ? 'okbox' : 'errbox'}">执行结果（${esc(d.execByLabel || r.execBy)} ${esc(r.execAt)}）：${esc(d.execResult)}</div>` : ''}
      ${r.status !== 'executed' && r.status !== 'failed' && d.execResult ? `<div class="warnbox">上次执行尝试（${esc(d.execByLabel || r.execBy)} ${esc(r.execAt)}）：${esc(d.execResult)}
        <div class="hint">脚本未改动，可直接重试；若提示找不到本机连接，去「设置 → 本机连接映射」指定即可。</div></div>` : ''}
      ${(r.status === 'running' || r.status === 'failed') ? `<div class="hint" id="lastProg">${d.lastProgress ? lastProgText(d.lastProgress) : (r.status === 'running' ? '执行进度：等待后端上报（每 10 秒一次）…' : '')}</div>` : ''}
      ${canInspect0 && mc.required && r.status === 'pending' && !checkReady
        ? `<div class="warnbox" id="checkGate">审批前必须先完成脚本检核：<b>① 检查语法</b>${mc.syntax ? ' ✓' : ''}　<b>② SQL 检核（语法 + 预执行）</b>${mc.dryRun ? ' ✓' : ''}
            —— 两个按钮点完，「批准」才可点。${mc.hashMismatch ? `<br>⚠ 本单在 ${esc(mc.lastCheckAt || '')}${mc.lastCheckBy ? '（' + esc(mc.lastCheckBy) + '）' : ''}检核过，但之后<b>脚本被改动</b>，旧检核已失效，请对当前脚本重新检核。` : ''}${mc.byOther ? '<br>（本单已由其他人检核过，同一份脚本的检核通用）' : ''}${mc.syntaxError ? '<br>⚠ 上次语法检查有错误：' + esc(mc.syntaxMsg || '') : ''}</div>`
        : (canInspect0 && checkReady ? `<div class="okbox">已完成本单脚本检核：${esc(mc.syntaxMsg || '检查语法')}；${esc(mc.dryMsg || 'SQL 检核（预执行）')}</div>` : '')}
      <div><b>SQL 脚本</b><span class="hint">（sha256 ${esc((d.sqlHash || '').slice(0, 12))}…）</span></div>
      <pre class="sql">${esc(d.sqlText)}</pre>
      ${canInspect0 ? '<div id="dCheckOut"></div>' : ''}
      ${d.rollbackSql ? `<div><b>回滚 / 应对</b></div><pre class="sql">${esc(d.rollbackSql)}</pre>` : ''}
      ${(d.analysis.warnings || []).length ? `<div class="warnbox">${d.analysis.warnings.map(esc).join('<br>')}</div>` : ''}
      <div class="table-scroll"><table><thead><tr><th>#</th><th>类型</th><th>对象</th><th>风险点</th><th>语句</th></tr></thead><tbody>${statements}</tbody></table></div>
      <label class="field"><span>审批意见 / 执行备注</span><input id="dComment" type="text" /></label>
      <div class="row-actions">${btns.join('')}
        <span class="spacer"></span>
        <input id="dDir" type="text" placeholder="导出目录（绝对路径）" value="${esc(state.exportDir)}" style="max-width:280px" />
      </div>
    </div>
    <div class="panel" style="margin-top:12px">
      <h3>流转记录</h3>
      <table><thead><tr><th>时间</th><th>操作人</th><th>动作</th><th>说明</th></tr></thead><tbody id="dActions">${actions}</tbody></table>
    </div>
    <div id="dSchemaChange"></div>
    ${logs ? `<div class="panel" style="margin-top:12px"><h3>执行明细（按库分组：${(r.dbNames || []).map(esc).join('、')}）</h3>
      <div class="table-scroll"><table class="compact"><thead><tr><th>库</th><th>#</th><th>类型</th><th>结果</th><th>影响行</th><th>连接</th><th>耗时</th><th>错误/备注</th><th>语句</th></tr></thead><tbody>${logs}</tbody></table></div></div>` : ''}
    ${state.lastRun && state.lastRun.requestId === r.id ? `<div class="panel" style="margin-top:12px"><h3>本次预演结果（未写入执行明细，未生效）</h3>
      <div class="hint">${esc(state.lastRun.summary)}</div>
      <div class="table-scroll"><table><thead><tr><th>库</th><th>#</th><th>类型</th><th>结果</th><th>影响行</th><th>连接</th><th>耗时</th><th>说明</th><th>语句</th></tr></thead><tbody>
      ${(state.lastRun.results || []).map((x) => `<tr><td class="mono nw">${esc(x.db || '')}</td><td class="mono nw">${x.seq}</td><td class="nw">${esc(x.type)}</td>
        <td class="nw"><span class="badge ${x.status === 'ok' ? 'executed' : x.status === 'error' ? 'failed' : 'draft'}">${esc(x.status)}</span></td>
        <td class="nw">${x.affected}</td><td class="nw">${connCell(x.connectMs)}</td><td class="nw">${x.durationMs} ms</td><td class="hint">${esc(x.error || '')}</td><td class="mono small">${esc(x.preview)}</td></tr>`).join('')}
      </tbody></table></div>` : ''}`;

  on('dBack', 'click', () => {
    if (state.detailFromRollout) return openRollout(state.detailFromRollout);
    openTab(state.detailFromTab || 'mine');
  });
  const c = () => $('dComment').value.trim();
  const bind = (id, fn) => { const el = $(id); if (el) el.addEventListener('click', fn); };
  bind('dApprove', () => {
    // 检核状态必须读 state.detail（就地刷新过的那份）；这里的 d 是渲染时捕获的旧对象，
    // 用它判断会一直以为“还没检核”，点了批准只弹一句“请先完成检核”，后端根本没被调用。
    const mc0 = (state.detail && state.detail.myChecks) || d.myChecks || {};
    if (!mc0.required || (mc0.syntax && mc0.dryRun))
      return act(() => call('request/approve', { id: r.id, comment: c() }, 60000), '审批通过');
    const miss = [!mc0.syntax ? '① 检查语法' : '', !mc0.dryRun ? '② SQL 检核（语法 + 预执行）' : ''].filter(Boolean).join(' 和 ');
    return setStatus('请先完成 ' + miss + '，再批准', 'err');
  });
  bind('dReject', () => { if (!c()) return setStatus('退回必须填写原因', 'err'); act(() => call('request/reject', { id: r.id, comment: c() }, 60000), '已退回给申请人'); });
  bind('dSubmit', () => act(() => call('request/submit', { id: r.id }, 60000), '已提交'));
  bind('dCancel', () => act(() => call('request/cancel', { id: r.id, comment: c() }, 60000), '已废弃'));
  bind('dWithdraw', () => act(() => call('request/withdraw', { id: r.id, comment: c() }, 60000), '已撤回，单据回到草稿'));
  // 退回后改脚本再提交：带原 SQL/环境/库进单次申请表单（新单，原单留痕"已退回"）
  bind('dEditResubmit', () => {
    const pre = { envId: r.envId, dbNames: r.dbNames || [], sql: d.sqlText || '', rollbackSql: d.rollbackSql || '', reason: r.reason || '' };
    state.copyFrom = pre;
    openTab('new');
  });
  // 侧车被关掉/机器重启会让单据永远停在「执行中」，后序环境一直被挡住 —— 管理员一键放回待执行
  bind('dReset', () => act(() => call('request/resetStuck', {}, 60000), '已重置卡住的执行'));
  bind('dDry', () => runExec(true));
  bind('dSkip', async () => {
    const c = await askReason('管理员跳过该环节', '跳过原因（必填，会记入流转与审计）', '跳过');
    if (c === null) return;
    await act(() => call('rollout/skip', { requestId: r.id, comment: c }, 60000), '已跳过该环节');
  });
  bind('dCopyNew', () => {
    state.prefill = {
      envId: r.envId, dbNames: r.dbNames || [], moduleCode: r.moduleCode || '',
      sql: d.sqlText, rollback: d.rollbackSql || '', reason: r.reason || '', title: (r.title || '') + '（重提）',
    };
    state.tab = 'new';
    setStatus('已把该申请的内容带到提交页，改完可直接提交', 'ok');
    openTab('new');
  });
  bind('dExec', async () => {
    const typed = await promptExecute(r);
    if (!typed) return;
    execWithProgress(r.id, false, '执行');
  });
  bind('dCheckSql', () => checkDetailSql(false));
  bind('dCheckRun', () => checkDetailSql(true));
  bind('dCopy', async () => {
    try { await navigator.clipboard.writeText(d.sqlText); setStatus('SQL 已复制', 'ok'); }
    catch { setStatus('复制失败，请手工选择', 'err'); }
  });
  bind('dExport', () => exportRequest(d));
  const dir = $('dDir');
  if (dir) dir.addEventListener('change', () => { state.exportDir = dir.value.trim(); LS.setItem('scr.exportDir', state.exportDir); });
  loadTableChanges(r.id);
}

/** 表结构变更详情文本（DDL + 执行前/后列结构）。 */
function tcTextOf(x) {
  const NL = String.fromCharCode(10);
  return 'DDL：' + (x.ddl || '') + NL + NL + '执行前：' + NL + (x.before || '') + NL + NL + '执行后：' + NL + (x.after || '');
}

/** 表结构变更日志（原型）：只在这张单子真的改过表结构时显示。 */
async function loadTableChanges(requestId) {
  const box = $('dSchemaChange');
  if (!box || !requestId) return;
  try {
    const res = await call('schemaChange/list', { requestId: requestId, page: 1, pageSize: 50 }, 60000);
    const items = res.items || [];
    if (!items.length) { box.innerHTML = ''; return; }
    box.innerHTML = `<div class="panel" style="margin-top:12px">
      <div class="panel-head"><h3>表结构变更（${res.total}）</h3>
        <span class="hint">执行 DDL 时自动记录：前后列对比由目标库 information_schema / pragma 拍摄</span></div>
      <div class="table-scroll"><table class="compact"><thead><tr>
        <th>时间</th><th>环境/库</th><th>表</th><th>操作</th><th>结构变化</th><th>执行人</th></tr></thead>
        <tbody>${items.map((x) => `<tr>
          <td class="hint nw">${esc((x.execAt || '').slice(0, 16))}</td>
          <td class="mono small">${esc(x.envCode)} / ${esc(x.dbName)}</td>
          <td class="mono">${esc(x.tableName)}</td>
          <td><span class="chip">${esc(x.op || 'DDL')}</span></td>
          <td class="small">${esc(x.diff || '—')}<details><summary class="hint">看前后结构</summary>
            <pre class="sql" style="max-height:220px">${esc(tcTextOf(x))}</pre></details></td>
          <td class="nw">${esc(x.execByLabel || x.execBy)}</td></tr>`).join('')}</tbody></table></div></div>`;
  } catch (e) { box.innerHTML = ''; }
}

async function promptExecute(r) {
  return await dialog({
    title: `执行到 ${r.envCode} / ${r.dbName}`,
    text: `即将执行 ${r.statementCount} 条语句。\n风险等级：${RISK_CN[r.risk] || r.risk}\n\n请输入单号 ${r.reqNo} 以确认：`,
    okText: '执行',
    fields: [{ name: 'confirm', label: '确认单号' }],
    validate: (x) => x.confirm === r.reqNo ? null : `确认串不匹配（需完整输入 ${r.reqNo}）`,
  });
}

/** 审批人/执行人对当前单据做 SQL 检核：语法（离线）+ 可选预执行（在该单的目标库上跑一遍并回滚）。 */
async function checkDetailSql(dryRun) {
  const d = state.detail;
  const out = $('dCheckOut');
  if (!d || !out) return;
  const r = d.request;
  out.innerHTML = `<div class="muted small">${dryRun ? '语法检查 + 预执行（在这张单子的目标库上开事务跑一遍再回滚）…' : '语法检查中…'}</div>`;
  try {
    const res = await call('request/check', {
      envId: r.envId, moduleCode: r.moduleCode || '', dbNames: r.dbNames || [], sql: d.sqlText, dryRun: !!dryRun,
      requestId: r.id, parallel: curParallel(),   // 记录到这张单子的流转里（审批前置条件就是查这个）
    }, 300000);
    out.innerHTML = checkResultHtml(res, { label: `本单：${r.envCode} / ${r.moduleCode || ''}`, dbs: res.targetDbs })
      + (res.recorded ? `<div class="hint">已记入本单流转：${esc(res.recordNote || '')}</div>` : '')
      + (d.sqlChanged ? '<div class="warnbox">注意：脚本与提交时的哈希不一致（已被改动），执行时会被拒绝 —— 检核结果只反映当前脚本。</div>' : '');
    // 只做"局部更新"：不再整页 openDetail（那样页面会像刷新一样、滚动位置也丢）
    try {
      state.detail = await call('request/get', { id: r.id }, 60000);
      const mc2 = (state.detail && state.detail.myChecks) || {};
      if (!dryRun && $('dCheckSql')) $('dCheckSql').classList.add('done');
      if (dryRun && $('dCheckRun')) $('dCheckRun').classList.add('done');
      if (mc2.syntax && $('dCheckSql')) $('dCheckSql').querySelector('span').textContent = '① 检查语法 ✓';
      if (mc2.dryRun && $('dCheckRun')) $('dCheckRun').querySelector('span').textContent = '② SQL 检核（预执行）✓';
      // 流转记录就地补上这次检核：不刷新这段，用户会以为"检核没记上"，反复点两个按钮还是个死循环
      const tb = $('dActions');
      if (tb) tb.innerHTML = actionRowsHtml(state.detail.actions);
      const ready = (!mc2.required) || (mc2.syntax && mc2.dryRun);
      const ap = $('dApprove');
      if (ap) {
        ap.disabled = !ready;
        ap.textContent = ready ? '批准' : '批准（请先完成检核）';
        ap.title = ready ? '' : '请先完成 ① 检查语法 和 ② SQL 检核（语法 + 预执行），才能批准';
      }
      const gate = $('checkGate');
      if (gate) {
        if (mc2.syntax && mc2.dryRun) {
          gate.className = 'okbox';
          gate.innerHTML = `已完成本单脚本检核：${esc(mc2.syntaxMsg || '检查语法')}；${esc(mc2.dryMsg || 'SQL 检核（预执行）')}`;
        } else {
          gate.className = 'warnbox';
          gate.innerHTML = `审批前必须先完成脚本检核：<b>① 检查语法</b>${mc2.syntax ? ' ✓' : ''}　<b>② SQL 检核（语法 + 预执行）</b>${mc2.dryRun ? ' ✓' : ''}`
            + ` —— 两个按钮点完，「批准」才可点。${mc2.hashMismatch ? `<br>⚠ 本单在 ${esc(mc2.lastCheckAt || '')}${mc2.lastCheckBy ? '（' + esc(mc2.lastCheckBy) + '）' : ''}检核过，但之后<b>脚本被改动</b>，旧检核已失效，请对当前脚本重新检核。` : ''}`;
        }
      }
    } catch (e) { /* 状态刷新失败不影响检核结果本身 */ }
  } catch (e) {
    out.innerHTML = `<div class="errbox">检核失败：${esc(e.message)}</div>`;
  }
}

async function runExec(dryRun) {
  const r = (state.detail && state.detail.request) || {};
  if (!r.id) return setStatus('请先打开单据再执行', 'err');
  state.lastRequestId = r.id;
  try {
    setStatus(dryRun ? '预演中（事务内执行 DML 后回滚）…' : '执行中…');
    await execWithProgress(r.id, dryRun, dryRun ? '预演' : '执行');
    return;
    state.lastRun = Object.assign({ requestId: r.id }, res);
    setStatus(`${dryRun ? '预演' : '执行'}完成：${res.summary}`, res.ok ? 'ok' : 'err');
    await openDetail(r.id);
  } catch (e) {
    setStatus('执行失败：' + e.message, 'err');
    try { await openDetail(r.id); } catch (e2) { }   // 刷新视图，别让"执行中"留在屏幕上
  }
}

async function act(fn, label) {
  // 先记住单号再 await：执行/审批可能跑很久，期间用户切走标签页会把 state.detail 清空，
  // 回来再读 state.detail.request 就抛 "Cannot read properties of null (reading 'request')" ——
  // 而 SQL 其实已经执行成功了（用户看到的"报错但执行成功"就是这个）。
  const id0 = (state.detail && state.detail.request && state.detail.request.id) || state.lastRequestId || '';
  const refresh = async () => {
    try { if (id0) await openDetail(id0); else await openTab(state.tab); } catch (e2) { }
  };
  try {
    setStatus('处理中…');
    await fn();
    setStatus(label, 'ok');
    await refresh();
  } catch (e) {
    setStatus('操作失败：' + e.message, 'err');
    await refresh();   // 失败也要刷新：否则界面停在"执行中/处理中"，看着像卡死
  }
}

function exportRequest(d) {
  const dir = state.exportDir;
  if (!dir) return setStatus('请先填写导出目录（绝对路径）', 'err');
  const r = d.request;
  const lines = [
    `# 数据库变更单 ${r.reqNo}`, '',
    `- 标题：${r.title}`,
    `- 环境：${r.envCode} / ${r.dbName}`,
    `- 类型：${r.changeType}　风险：${RISK_CN[r.risk] || r.risk}`,
    `- 申请人：${r.applicantLabel || r.applicant}　创建时间：${r.createdAt}`,
    `- 状态：${STATUS_CN[r.status] || r.status}（审批 ${d.approvers.length}/${d.requiredApprovals}）`,
    `- 脚本哈希：${d.sqlHash}`, '',
    '## 变更原因', r.reason || '(未填写)', '',
    '## SQL 脚本', '```sql', d.sqlText, '```', '',
    '## 回滚 / 应对措施', '```sql', d.rollbackSql || '(未填写)', '```', '',
    '## 流转记录', ...(d.actions || []).map((a) => `- ${a.at} ${a.actor} ${a.action} ${a.comment || ''}`), '',
    '## 执行明细', ...(d.execLogs || []).map((l) => `- ${l.dbName || ''} #${l.seqNo} [${l.status}] affected=${l.affected} 连接=${connMs(l.connectMs)} 语句=${l.durationMs}ms ${l.error || ''}`), '',
    `> 由 DBX 插件「数据库变更」导出`,
  ];
  const path = dir.replace(/[\\/]+$/, '') + '\\' + r.reqNo + '.md';
  call('file/export', { files: [{ path, content: lines.join('\n') }] }, 60000)
    .then((res) => setStatus('已导出 ' + (res.written || []).join(' , '), 'ok'))
    .catch((e) => setStatus('导出失败：' + e.message, 'err'));
}

/* ================= 批量申请（环境链：每个环境各选自己的模块 → 该模块的库） ================= */
async function loadRollouts(showNew) {
  const res = await call('rollout/list', { scope: 'all', keyword: state.keyword, page: state.roPage, pageSize: state.roPageSize }, 60000);
  state.rollouts = res.rollouts || [];
  state.roTotal = res.total || 0;
  state.roPage = res.page || 1;
  state.roPages = res.pages || 1;
  state.counts.rollouts = state.roTotal;
  renderTabs();
  if (showNew) return renderRolloutNew();
  renderRolloutList();
}

async function renderRolloutNew(preset) {
  state.chainEnvs = []; state.chainModules = {}; state.chainDbs = {};
  // preset：按流程申请时把"环境顺序 + 模块"直接铺好（流程配置里定死的，不许改顺序）
  state.chainPreset = preset || null;
  if (preset) state.chainEnvs = (preset.envIds || []).slice();
  $('view').innerHTML = `<div class="panel">
    <div class="panel-head"><h3 class="pagehead">${ICON.batch}<span>新建批量申请（按环境顺序推进，每个环境可选自己的模块）</span></h3>
      <button class="btn small" id="chBack">查看历史批量申请</button></div>
    <label class="field"><span>① 按执行顺序点选环境（点一下选中并编号，再点取消）</span></label>
    <div class="envgrid" id="chEnvGrid"></div>
    <div class="chainline" id="chEnvHint">请按顺序点选环境，例如 dev → sit → psit → uat</div>

    <div id="chModBox" class="hidden">
      <label class="field"><span>② 逐个环境选择模块（一个环境可能有多个数据源，模块决定这次打哪个库）</span></label>
      <div id="chModList"></div>
      <div class="chainline" id="chDbHint"></div>
    </div>

    <div class="grid2">
      <label class="field"><span>变更任务名称（必填：写清因为什么原因要改库）</span><input id="chTitle" type="text" required placeholder="例如：R-2026-118 新增备注字段（需求：对公客户需记录备注）" /></label>
      <label class="field"><span>各环境模块</span><input id="chModule" type="text" readonly /></label>
    </div>
    <label class="field"><span>③ SQL 脚本（同一份脚本按环境顺序下发；各环境子单共用同一哈希）</span>
      <textarea id="chSql" rows="10" spellcheck="false"></textarea></label>
    <div class="grid2">
      <label class="field"><span>回滚 / 应对措施</span><textarea id="chRollback" rows="3" spellcheck="false"></textarea></label>
      <label class="field"><span>变更原因 / 影响说明</span><textarea id="chReason" rows="3" spellcheck="false"></textarea></label>
    </div>
    <div class="row-actions">
      <button class="btn" id="chCheckSql">${ICON.check}<span>检查语法</span></button>
      <button class="btn" id="chCheckRun">${ICON.verify}<span>SQL 检核（逐环境语法 + 预执行）</span></button>
      <button class="btn primary" id="chSubmit">${ICON.send}<span>提交批量申请</span></button>
      <span class="hint">各环境独立审批、独立执行；后序环境必须等前序环境执行成功（管理员可跳过某环）</span>
    </div>
    <div id="chOut"></div>
  </div>`;
  on('chBack', 'click', () => { if (state.chainPreset) return openTab('pipeline_apply'); loadRollouts(false); });
  renderChainEnvCards();
  if (state.chainPreset) {
    // 顺序/模块由流程定死：**照常显示**环境卡片和每个环境的库，只是置灰、点不动
    if ($('chEnvGrid')) $('chEnvGrid').classList.add('locked');
    if ($('chModBox')) $('chModBox').classList.add('locked');
    const names = state.chainEnvs.map((id) => ((state.envs.find((e) => e.id === id) || {}).code || '?'));
    if ($('chEnvHint')) $('chEnvHint').innerHTML = `<b>按流程：${esc(state.chainPreset.name)}</b>　执行顺序固定：${names.map(esc).join(' → ')}（不可改）`
      + (state.chainPreset.moduleCodes && state.chainPreset.moduleCodes.length
          ? `　模块：${state.chainPreset.moduleCodes.map(esc).join('、')}（多模块，库取并集）`
          : (state.chainPreset.moduleCode ? `　模块：${esc(state.chainPreset.moduleName || state.chainPreset.moduleCode)}` : ''));
    if ($('chTitle') && !$('chTitle').value) $('chTitle').value = state.chainPreset.name;
    // 载入各环境模块后，按流程指定的模块自动选中（并默认全选该模块的库）
    (async () => {
      await loadChainModules();
      const p = state.chainPreset;
      const mods = (p && (p.moduleCodes && p.moduleCodes.length ? p.moduleCodes : [p.moduleCode]) || []).filter((x) => x);
      if (!mods.length) return;
      state.chainEnvs.forEach((id) => {
        const dbs = (state.chainEnvDbs || {})[id] || [];
        const hit = dbs.filter((d) => mods.indexOf(d.moduleCode) >= 0);
        if (hit.length) {
          state.chainModules[id] = mods.filter((m) => hit.some((d) => d.moduleCode === m)).join(',');   // 多个模块 → "dept,card"
          state.chainDbs[id] = hit.map((d) => d.dbName);
        }
      });
      await loadChainModules();     // 带着选中态重绘
      if (typeof renderChainHint === 'function') renderChainHint();
    })();
  }
  on('chSql', 'input', updateChainSqlHint);
  on('chCheckSql', 'click', () => checkChain(false));
  on('chCheckRun', 'click', () => checkChain(true));
  on('chSubmit', 'click', submitChain);
}

function updateChainSqlHint() {
  const v = ($('chSql') || {}).value || '';
  const n = v.split('\n').map((l) => l.trim()).filter((l) => l && !l.startsWith('--')).join(' ').split(';').filter((x) => x.trim()).length;
  const el = $('chOut');
  if (el) el.innerHTML = `<div class="hint">${n} 条语句 · ${v.length} 字符</div>`;
}

function renderChainEnvCards() {
  const box = $('chEnvGrid');
  if (!box) return;
  box.innerHTML = state.envs.map((e) => {
    const pos = state.chainEnvs.indexOf(e.id);
    return `<button type="button" class="envcard${pos >= 0 ? ' on' : ''}${state.chainPreset ? ' locked' : ''}" data-env="${esc(e.id)}"${state.chainPreset ? ' disabled' : ''}>
      <span class="code">${pos >= 0 ? `<span class="ord">${pos + 1}</span>` : ''}${esc(e.code)}</span>
      <span class="nm">${esc(e.name || '')}</span>
      <span class="meta">审批 ${e.requiredApprovals} 人 · ${e.dbCount || 0} 个库</span>
      <span class="meta">${esc(e.modules || '未配置库')}</span>
    </button>`;
  }).join('');
  if (!state.chainPreset) box.querySelectorAll('.envcard').forEach((btn) => btn.addEventListener('click', async () => {
    const id = btn.getAttribute('data-env');
    const i = state.chainEnvs.indexOf(id);
    if (i >= 0) { state.chainEnvs.splice(i, 1); delete state.chainModules[id]; }
    else state.chainEnvs.push(id);
    renderChainEnvCards();
    await loadChainModules();
  }));
  if ($('chEnvHint')) {
    const names = state.chainEnvs.map((id) => (state.envs.find((e) => e.id === id) || {}).code);
    $('chEnvHint').innerHTML = state.chainPreset
      ? `<b>按流程：${esc(state.chainPreset.name)}</b>　执行顺序（固定）：<b>${names.map(esc).join(' → ')}</b>`
      : (names.length ? `申请（执行）顺序：<b>${names.map(esc).join(' → ')}</b>` : '请按顺序点选环境');
  }
  $('chModBox')?.classList.toggle('hidden', state.chainEnvs.length === 0);
}

/** ② 逐个环境选模块：每个环境一行，点标签选它这次要打的模块。 */
async function loadChainModules() {
  const box = $('chModList');
  if (!box) return;
  if (!state.chainEnvs.length) { box.innerHTML = ''; return; }
  box.innerHTML = '<span class="muted small">读取各环境的模块…</span>';
  try {
    const results = await Promise.all(state.chainEnvs.map((id) => call('env/dbs', { envId: id, onlyEnabled: true }, 60000)));
    state.chainEnvDbs = {};
    state.chainEnvs.forEach((id, i) => { state.chainEnvDbs[id] = results[i].dbs || []; });
  } catch (e) {
    box.innerHTML = `<div class="errbox">读取失败：${esc(e.message)}</div>`;
    return;
  }
  box.innerHTML = state.chainEnvs.map((id, idx) => {
    const env = state.envs.find((e) => e.id === id) || {};
    const dbs = state.chainEnvDbs[id] || [];
    const mods = [...new Set(dbs.map((d) => d.moduleCode))];
    const cur = state.chainModules[id] || '';
    // 模块可能多选（"aggr,dept"）：拆成列表比较，否则模块不高亮、库也被算成 0 个
    const curList = String(cur).split(',').map((x) => x.trim()).filter((x) => x);
    const modDbs = dbs.filter((d) => curList.indexOf(d.moduleCode) >= 0);
    const picked = state.chainDbs[id] || [];
    const mf = (modDbs[0] || {}).flowName;
    const flowTxt = !cur ? '' : (mf ? ' ｜ 审批流程：' + esc(mf) + '（模块库绑定）'
      : (env.flowName ? ' ｜ 审批流程：' + esc(env.flowName) + '（继承环境）' : ' ｜ 免审批'));
    return `<div class="sect" style="margin-top:8px">
      <div class="split"><span class="chip info">${idx + 1}. ${esc(env.code)}</span>
        <span class="hint">${cur
      ? `模块 <b>${esc(cur)}</b>${modDbs[0] && modDbs[0].moduleName ? '（' + esc(modDbs[0].moduleName) + '）' : ''}：共 ${modDbs.length} 个库，已选 <b>${picked.length}</b> 个${state.chainPreset ? '（按流程配置，不可修改）' : ''}${flowTxt}`
      : '请选模块'}</span></div>
      <div class="dbgrid">${mods.map((m) => {
      const list = dbs.filter((d) => d.moduleCode === m);
      return state.chainPreset
        ? `<span class="lvtag${curList.indexOf(m) >= 0 ? ' on' : ''}">${esc(m)}${list[0].moduleName ? ' ' + esc(list[0].moduleName) : ''}<span class="lvuse">${list.length} 库</span></span>`
        : `<button type="button" class="lvtag${curList.indexOf(m) >= 0 ? ' on' : ''}" data-cmod="${esc(id)}|${esc(m)}">${esc(m)}${list[0].moduleName ? ' ' + esc(list[0].moduleName) : ''}<span class="lvuse">${list.length} 库</span></button>`;
    }).join('') || '<span class="hint">该环境没有配置模块/库</span>'}</div>
      ${cur && modDbs.length ? `<div class="dbpickwrap">
        <div class="split" style="margin:6px 0 4px"><span class="hint">${state.chainPreset ? '本次下发这些库（由流程配置决定）' : '勾选这次要下发的库（<b>可以按库单独提交</b>；默认全选）'}</span>
          ${state.chainPreset ? '' : `<button class="btn small" data-cdbpickall="${esc(id)}">${picked.length === modDbs.length ? '取消全选' : '全选 ' + modDbs.length + ' 个库'}</button>`}</div>
        <div class="dbgrid">${modDbs.map((d) => state.chainPreset
          ? `<span class="lvtag${picked.includes(d.dbName) ? ' on' : ''}">${esc(d.dbName)}<span class="lvuse">${d.shard ? '分片 ' + d.shard : ''}</span></span>`
          : `<button type="button" class="lvtag${picked.includes(d.dbName) ? ' on' : ''}" data-cdb="${esc(id)}|${esc(d.dbName)}">
            ${esc(d.dbName)}<span class="lvuse">${d.shard ? '分片 ' + d.shard : ''}</span></button>`).join('')}</div>
      </div>` : ''}
    </div>`;
  }).join('');
  box.querySelectorAll('[data-cmod]').forEach((b) => b.addEventListener('click', async () => {
    const [id, m] = b.getAttribute('data-cmod').split('|');
    state.chainModules[id] = m;
    state.chainDbs[id] = (state.chainEnvDbs[id] || []).filter((d) => d.moduleCode === m).map((d) => d.dbName);   // 换模块 → 该模块的库默认全选
    await loadChainModules();
  }));
  box.querySelectorAll('[data-cdb]').forEach((b) => b.addEventListener('click', async () => {
    const [id, db] = b.getAttribute('data-cdb').split('|');
    const cur2 = state.chainDbs[id] || [];
    const i = cur2.indexOf(db);
    if (i >= 0) cur2.splice(i, 1); else cur2.push(db);
    state.chainDbs[id] = cur2;
    await loadChainModules();
  }));
  box.querySelectorAll('[data-cdbpickall]').forEach((b) => b.addEventListener('click', async () => {
    const id = b.getAttribute('data-cdbpickall');
    const modDbs = (state.chainEnvDbs[id] || []).filter((d) => d.moduleCode === state.chainModules[id]);
    const picked2 = state.chainDbs[id] || [];
    state.chainDbs[id] = picked2.length === modDbs.length ? [] : modDbs.map((d) => d.dbName);
    await loadChainModules();
  }));
  if ($('chModule')) {
    const line = state.chainEnvs.map((id) => {
      const cnt = (state.chainDbs[id] || []).length;
      return `${(state.envs.find((e) => e.id === id) || {}).code}=${state.chainModules[id] || '?'}${cnt ? '（' + cnt + ' 库）' : ''}`;
    }).join('，');
    $('chModule').value = line;
  }
  const missing = state.chainEnvs.filter((id) => !state.chainModules[id]);
  if ($('chDbHint')) {
    $('chDbHint').textContent = missing.length
      ? `还有 ${missing.map((id) => (state.envs.find((e) => e.id === id) || {}).code).join('、')} 没选模块`
      : (state.chainEnvs.length ? '每个环境都选好模块了，可以继续 ③ SQL 脚本' : '');
  }
}

/** SQL 检核：语法（离线）+ 可选逐环境预执行。 */
async function checkChain(dryRun) {
  const out = $('chOut');
  const sql = $('chSql').value;
  if (!state.chainEnvs.length) { out.innerHTML = '<div class="errbox">请先按顺序点选环境</div>'; return; }
  if (state.chainEnvs.some((id) => !state.chainModules[id])) { out.innerHTML = '<div class="errbox">请为每个环境选模块</div>'; return; }
  if (!sql.trim()) { out.innerHTML = '<div class="errbox">请填写 SQL 脚本</div>'; return; }
  out.innerHTML = `<div class="muted small">${dryRun ? '逐环境语法检查 + 预执行…' : '语法检查中…'}</div>`;
  let html = '';
  try {
    const envModules = state.chainEnvs.map((id) => ({ envId: id, moduleCode: state.chainModules[id], dbNames: state.chainDbs[id] || [] }));
    const cr = await call('rollout/check', { envIds: state.chainEnvs, envModules, sql }, 120000);
    const errs = (cr.issues || []).filter((i) => i.level === 'error');
    html += `<div class="split"><span class="chip info">整单检核</span>
        <span class="chip">${cr.statementCount} 条语句</span>
        <span class="chip ${errs.length ? 'err' : 'ok'}">语法错误 ${errs.length}</span>
        <span class="chip ${cr.risk === 'high' ? 'err' : cr.risk === 'medium' ? '' : 'ok'}">风险 ${esc(RISK_CN[cr.risk] || cr.risk)}</span></div>`;
    if (errs.length) html += `<div class="errbox"><b>语法错误（必须改，否则不能提交）：</b><br>${errs.map((e) => esc(e.message)).join('<br>')}</div>`;
    const skipped = (cr.envs || []).filter((x) => x.skipped);
    if (skipped.length) html += `<div class="warnbox">以下环境没有该模块的库，提交时会<b>自动跳过</b>（不影响其它环境）：`
      + skipped.map((x) => `<b>${esc(x.code)}</b>（${esc(x.skipReason || '')}）`).join('、') + '</div>';
    const blocked = (cr.envs || []).filter((x) => (x.blocked || []).length);
    if (blocked.length) html += `<div class="errbox">${blocked.map((x) => `<b>${esc(x.code)}</b>：${x.blocked.map(esc).join('；')}`).join('<br>')}</div>`;
    html += `<table class="compact"><thead><tr><th>顺序</th><th>环境</th><th>模块</th><th>目标库</th><th>审批流程</th><th>结果</th></tr></thead><tbody>` +
      (cr.envs || []).map((x, i) => `<tr><td>${i + 1}</td><td class="mono">${esc(x.code)}</td><td class="mono">${esc(x.moduleCode || '-')}</td>
        <td class="mono">${(x.databases || []).map(esc).join('<br>')}</td>
        <td>${x.flowName ? `<span class="chip info">${esc(x.flowName)}</span><div class="hint">${esc(x.flowFrom || '')}</div>` : '<span class="chip">免审批</span>'}</td>
        <td>${x.skipped ? '<span class="chip">跳过（无此模块）</span>'
          : ((x.blocked || []).length ? '<span class="chip err">不通过</span>' : '<span class="chip ok">通过</span>')}</td></tr>`).join('') +
      '</tbody></table>';
    out.innerHTML = html;
    if (dryRun && !errs.length) {
      for (const id of state.chainEnvs) {
        const env = state.envs.find((e) => e.id === id) || {};
        const tmp = document.createElement('div');
        tmp.innerHTML = `<div class="muted small">预执行 ${esc(env.code)} …</div>`;
        out.appendChild(tmp);
        try {
          const r = await call('request/check', { envId: id, moduleCode: state.chainModules[id], sql, dryRun: true, parallel: curParallel() }, 300000);
          tmp.innerHTML = checkResultHtml(r, { label: `预执行 ${env.code} / ${state.chainModules[id]}`, dbs: r.targetDbs });
        } catch (e) {
          tmp.innerHTML = `<div class="errbox">${esc(env.code)} 预执行失败：${esc(e.message)}</div>`;
        }
      }
    }
  } catch (e) {
    out.innerHTML = html + `<div class="errbox">检核失败：${esc(e.message)}</div>`;
  }
}

async function submitChain() {
  const sql = $('chSql').value;
  if (!state.chainEnvs.length) return setStatus('请按顺序点选环境', 'err');
  const missing = state.chainEnvs.filter((id) => !state.chainModules[id]);
  if (missing.length) return setStatus('还有环境没选模块：' + missing.map((id) => (state.envs.find((e) => e.id === id) || {}).code).join('、'), 'err');
  const noDb = state.chainEnvs.filter((id) => !(state.chainDbs[id] || []).length);
  if (noDb.length) return setStatus('这些环境一个库都没勾：' + noDb.map((id) => (state.envs.find((e) => e.id === id) || {}).code).join('、') + '（至少勾一个库）', 'err');
  if (!sql.trim()) return setStatus('请填写 SQL 脚本', 'err');
  const order = state.chainEnvs.map((id) => (state.envs.find((e) => e.id === id) || {}).code).join(' → ');
  const modLine = state.chainEnvs.map((id) => `${(state.envs.find((e) => e.id === id) || {}).code}=${state.chainModules[id]}`).join('，');
  const ok = await dialog({
    title: '提交批量申请',
    text: `顺序：${order}\n各环境模块：${modLine}\n\n会为每个环境生成独立申请单，逐环境审批 + 执行。`,
    okText: '确认提交',
  });
  if (!ok) return;
  try {
    setStatus('提交批量申请…');
    const chTitle = (($('chTitle') || {}).value || '').trim();
    if (!chTitle) { setStatus('请填写变更任务名称：写清因为什么原因要改库（需求号/缺陷号 + 一句话原因）', 'err'); $('chTitle').focus(); return; }
    const r = await call('rollout/create', {
      title: chTitle, envIds: state.chainEnvs, source: state.chainPreset ? 'pipeline' : 'batch',
      envModules: state.chainEnvs.map((id) => ({ envId: id, moduleCode: state.chainModules[id], dbNames: state.chainDbs[id] || [] })),
      sql, rollbackSql: $('chRollback').value, reason: $('chReason').value, submit: true,
    }, 300000);
    setStatus(`已提交批量申请：${r.rolloutNo}（${r.childCount} 个环境）`
      + (r.skippedCount ? `，跳过 ${r.skippedCount} 个环境（无该模块）：` + (r.skippedEnvs || []).map((x) => x.code).join('、') : ''), 'ok');
    await openTab('rollouts');
  } catch (e) {
    setStatus('提交失败：' + e.message, 'err');
    $('chOut').innerHTML = `<div class="errbox">${esc(e.message)}</div>`;
  }
}

function rolloutBadge(status) {
  const cls = status === 'completed' ? 'executed' : status === 'failed' ? 'failed' : status === 'cancelled' ? 'cancelled' : 'pending';
  return `<span class="badge ${cls}">${esc(ROLLOUT_CN[status] || status)}</span>`;
}

function renderRolloutList() {
  const rows = (state.rollouts || []).map((r) => `<tr class="clickable" data-id="${esc(r.id)}">
      <td class="mono">${esc(r.rolloutNo)}</td>
      <td>${esc(r.title)}</td>
      <td>${esc(r.applicantLabel || r.applicant)}</td>
      <td class="mono">${esc(r.progress)}</td>
      <td>${rolloutBadge(r.status)}</td>
      <td class="hint">${esc(r.createdAt)}${r.abortedAt ? '<br>撤回 ' + esc(r.abortedAt) : ''}</td>
    </tr>`).join('');
  $('view').innerHTML = `<div class="searchbar">
      <button class="btn primary small" id="roNew">${ICON.batch}<span>新建批量申请</span></button>
      <button class="btn small" id="roReload">刷新</button>
      <input type="text" id="roKw" placeholder="搜索 单号/标题/申请人" value="${esc(state.keyword)}" />
      <span class="spacer"></span><span class="hint">共 ${state.roTotal} 条</span>
    </div>
    ${pagerHtml('ro', state.roPage, state.roPages, state.roTotal, state.roPageSize)}
    <div class="panel"><h3 class="pagehead">${ICON.batch}<span>批量申请单（同一脚本按环境顺序逐环境审批 + 执行，各环境可各自选模块）</span></h3>
      <table><thead><tr><th>单号</th><th>变更任务名称</th><th>申请人</th><th>链路进度</th><th>状态</th><th>创建时间</th></tr></thead>
      <tbody>${rows || '<tr><td colspan="6" class="hint">还没有批量申请单：点上面的「＋ 新建批量申请」，按顺序点选环境并给每个环境选模块即可。</td></tr>'}</tbody></table>
    </div>`;
  on('roNew', 'click', () => renderRolloutNew());
  on('roReload', 'click', () => { state.keyword = $('roKw').value.trim(); loadRollouts(); });
  on('roKw', 'change', () => { state.keyword = $('roKw').value.trim(); state.roPage = 1; loadRollouts(); });
  wirePager('ro', () => loadRollouts());
  $('view').querySelectorAll('tr.clickable').forEach((tr) => tr.addEventListener('click', () => openRollout(tr.getAttribute('data-id'))));
}

/* ================= 变更分析（按天/3天/7天：环境 / 模块 / 库 / 人） ================= */
let statsDays = 1;
function statsBar(v, max) {
  const pct = max > 0 ? Math.round(v * 100 / max) : 0;
  return `<div class="statbar"><div style="width:${pct}%"></div></div>`;
}
/* ================= 变更日志（表结构变更 · 环境/模块 → 库 → 时间区间，所有人可见） ================= */
function clToday(offsetDays) {
  const t = new Date(Date.now() - offsetDays * 86400000);
  return t.getFullYear() + '-' + String(t.getMonth() + 1).padStart(2, '0') + '-' + String(t.getDate()).padStart(2, '0');
}
function clInit() {
  if (!state.clFrom) { state.clFrom = clToday(29); state.clTo = clToday(0); }
  if (!state.clEnvSel) state.clEnvSel = [];
  if (!state.clModSel) state.clModSel = [];
  if (!state.clDbs) state.clDbs = [];
  if (!state.clPage) state.clPage = 1;
  if (!state.clPageSize) state.clPageSize = 100;
  if (state.clTable == null) state.clTable = '';
  if (state.clColumn == null) state.clColumn = '';
  if (state.clApplicant == null) state.clApplicant = '';
  if (state.clFirstShard == null) state.clFirstShard = true;
}

async function renderChangeLog() {
  clInit();
  const view = $('view');
  view.innerHTML = `<div class="panel-head"><h3 class="pagehead">${ICON.book}<span>变更日志</span></h3>
      <span class="hint">表结构变更台账：选环境 → 选模块（可多选）→ 自动带出这些模块的库 → 按时间区间列出每条 DDL</span></div>
    <div class="panel" style="margin-top:10px">
      <label class="field"><span>① 选择环境（可多选；不选=全部环境）</span></label>
      <div class="envgrid" id="clEnvCards"><span class="hint">加载中…</span></div>
      <label class="field" style="margin-top:8px"><span>② 选择模块（可多选；自动选中这些模块下的全部库）</span></label>
      <div class="row-actions" id="clModChips" style="gap:6px"><span class="hint">先选环境</span></div>
      <label class="field" style="margin-top:8px"><span>③ 目标库（跟随模块自动选中，可单个取消）</span></label>
      <div class="row-actions" id="clDbChips" style="gap:6px"><span class="hint">先选模块</span></div>
      <div class="filtrow" style="margin-top:10px"><span class="lab">时间区间</span>
        <input type="date" id="clFrom" value="${esc(state.clFrom)}" />
        <span class="hint">至</span>
        <input type="date" id="clTo" value="${esc(state.clTo)}" />
        ${[[0, '今天'], [6, '近 7 天'], [29, '近 30 天'], [89, '近 90 天']].map((x) =>
          `<button class="fchip" data-clr="${x[0]}">${x[1]}</button>`).join('')}
        <span class="spacer"></span>
        <button class="btn primary small" id="clGo">查询</button>
      </div>
      <div class="filtrow" style="margin-top:8px">
        <span class="lab">表名</span>
        <input id="clTable" placeholder="模糊匹配，如 kdpa_" value="${esc(state.clTable)}" style="max-width:170px" />
        <span class="lab">字段名</span>
        <input id="clColumn" placeholder="模糊匹配，如 acct_num" value="${esc(state.clColumn)}" style="max-width:170px" />
        <span class="lab">申请人</span>
        <input id="clApplicant" placeholder="显示名或登录名" value="${esc(state.clApplicant)}" style="max-width:150px" />
        <label class="hint" style="display:flex;align-items:center;gap:4px" title="dept 4 个分片、cfct 16 个分片里是同一份 DDL，勾上只显示第一片的记录">
          <input type="checkbox" id="clFirstShard" ${state.clFirstShard ? 'checked' : ''} />多分片只取首片
        </label>
        <span class="spacer"></span>
        <button class="btn ghost small" id="clExport">导出 CSV</button>
      </div>
    </div>
    <div id="clBody"><div class="muted small">加载中…</div></div>`;
  on('clGo', 'click', () => { clReadFilters(); state.clPage = 1; loadChangeLog(); });
  ['clTable', 'clColumn', 'clApplicant'].forEach((id) => {
    const el = $(id);
    if (el) el.addEventListener('keydown', (e) => { if (e.key === 'Enter') { clReadFilters(); state.clPage = 1; loadChangeLog(); } });
  });
  $('clFirstShard')?.addEventListener('change', async () => {
    clReadFilters();
    const keep = state.clDbs.slice();
    state.clDbs = clDefaultDbs();
    if (!state.clFirstShard) state.clDbs = Array.from(new Set(keep.concat(state.clDbs)));
    state.clPage = 1;
    await renderClFilters();
    loadChangeLog();
  });
  on('clExport', 'click', clExportCsv);
  view.querySelectorAll('[data-clr]').forEach((b) => b.addEventListener('click', () => {
    const back = parseInt(b.getAttribute('data-clr'), 10) || 0;
    state.clTo = clToday(0); state.clFrom = clToday(back);
    state.clPage = 1;
    renderChangeLog();
  }));
  await renderClFilters();
  await loadChangeLog();
}

/** 环境卡片 + 模块 chips + 库 chips（模块决定库）。 */
/** 默认勾选：选了“只取首片”时，每个模块只勾 shard 最小的那个库。 */
function clDefaultDbs() {
  const pool = (state.clAllDbs || []).filter((d) => !state.clModSel.length || state.clModSel.indexOf(d.moduleCode) >= 0);
  if (!state.clFirstShard) return Array.from(new Set(pool.map((d) => d.dbName)));
  const best = {};
  pool.forEach((d) => {
    const k = (d.envCode || '') + '|' + (d.moduleCode || '');
    const sh = (d.shard == null ? 1 : d.shard);
    if (!best[k] || sh < best[k].shard) best[k] = { shard: sh, dbName: d.dbName };
  });
  return Array.from(new Set(Object.keys(best).map((k) => best[k].dbName)));
}

function clReadFilters() {
  state.clFrom = ($('clFrom') || {}).value || state.clFrom;
  state.clTo = ($('clTo') || {}).value || state.clTo;
  if ($('clTable')) state.clTable = $('clTable').value.trim();
  if ($('clColumn')) state.clColumn = $('clColumn').value.trim();
  if ($('clApplicant')) state.clApplicant = $('clApplicant').value.trim();
  if ($('clFirstShard')) state.clFirstShard = !!$('clFirstShard').checked;
}

function clParams() {
  return {
    envCodes: state.clEnvSel || [], modules: state.clModSel || [], dbNames: state.clDbs || [],
    from: state.clFrom, to: state.clTo,
    table: state.clTable || '', column: state.clColumn || '', applicant: state.clApplicant || '',
    firstShard: state.clFirstShard !== false,
  };
}

async function clExportCsv() {
  clReadFilters();
  if (!(state.clEnvSel || []).length) {
    return dialog({ title: '先选环境', cancelText: '知道了', text: '<div class="muted">导出范围要明确：先选环境（和模块），再导出，避免把整个审核库都导出去。</div>' });
  }
  const v = await dialog({
    title: '导出变更日志 CSV', okText: '导出', cancelText: '取消',
    text: `<div class="muted small">范围：${esc((state.clEnvSel || []).join('、'))}${(state.clModSel || []).length ? ' / ' + esc(state.clModSel.join('、')) : ''}，${esc(state.clFrom)} ~ ${esc(state.clTo)}${state.clTable ? '，表名含「' + esc(state.clTable) + '」' : ''}${state.clColumn ? '，字段名含「' + esc(state.clColumn) + '」' : ''}${state.clApplicant ? '，申请人含「' + esc(state.clApplicant) + '」' : ''}。</div>
      <div class="muted small">保存位置留空＝插件数据目录 exports/；也可以填目录或 .csv 绝对路径。导出不分页，表/字段中文名用 DDL 里的 COMMENT 兜底。</div>`,
    fields: [{ name: 'path', label: '保存到（目录或文件，可留空）' }],
  });
  if (!v) return;
  try {
    const r = await call('schemaChange/detailCsv', Object.assign(clParams(), { path: v.path || '' }), 300000);
    dialog({
      title: 'CSV 已生成', cancelText: '关闭',
      text: `<div>共 <b>${r.rows}</b> 行，${Math.round((r.bytes || 0) / 1024)} KB</div>
        <div style="margin-top:6px">落盘位置：<code style="word-break:break-all">${esc(r.path)}</code></div>
        <div class="muted small" style="margin-top:6px">UTF-8 带 BOM，Excel 双击打开不乱码；列：序号/表名/表中文名/字段名/字段中文名/修订内容/修改日期/申请人/环境/库。</div>`,
    });
  } catch (e) {
    dialog({ title: '导出失败', cancelText: '关闭', text: `<div>${esc(e.message)}</div>` });
  }
}

async function renderClFilters() {
  const box = $('clEnvCards');
  if (!box) return;
  let envs = state.clEnvs;
  if (!envs) {
    try { envs = (await call('env/list', {}, 60000)).envs || []; } catch (e) { envs = []; }
    state.clEnvs = envs;
  }
  box.innerHTML = envs.map((e) => `<button type="button" class="envcard${state.clEnvSel.indexOf(e.code) >= 0 ? ' on' : ''}" data-cenv="${esc(e.code)}">
      <span class="code">${esc(e.code)}</span><span class="nm">${esc(e.name || '')}</span>
      <span class="meta">${esc(e.level || '')} · ${e.dbCount || 0} 个库</span></button>`).join('')
    || '<span class="hint">没有环境：请管理员先到「环境管理」里建环境与库</span>';
  box.querySelectorAll('[data-cenv]').forEach((btn) => btn.addEventListener('click', async () => {
    const code = btn.getAttribute('data-cenv');
    const i = state.clEnvSel.indexOf(code);
    if (i >= 0) state.clEnvSel.splice(i, 1); else state.clEnvSel.push(code);
    state.clModSel = []; state.clDbs = []; state.clPage = 1;
    await renderClFilters();
    loadChangeLog();
  }));

  // 拉取所选环境的库清单（模块 + 库）
  const allDbs = [];
  for (const code of state.clEnvSel) {
    const env = (state.clEnvs || []).find((e) => e.code === code);
    if (!env) continue;
    try {
      const r = await call('env/dbs', { envId: env.id }, 60000);
      (r.dbs || []).forEach((d) => { if (d && d.dbName) allDbs.push(Object.assign({ envCode: code }, d)); });
    } catch (e) { }
  }
  state.clAllDbs = allDbs;

  const modBox = $('clModChips');
  if (modBox) {
    const mods = [];
    allDbs.forEach((d) => {
      const code = d.moduleCode || '';
      if (!code) return;
      if (mods.some((m) => m.code === code)) return;
      mods.push({ code, name: d.moduleName || code });
    });
    modBox.innerHTML = state.clEnvSel.length
      ? (mods.length ? '<button class="fchip' + (state.clModSel.length ? '' : ' on') + '" data-cmod="__all">全部模块</button>' +
          mods.map((m) => `<button class="fchip${state.clModSel.indexOf(m.code) >= 0 ? ' on' : ''}" data-cmod="${esc(m.code)}" title="${esc(m.name)}">${esc(m.name)}</button>`).join('')
        : '<span class="hint">这些环境还没配置模块库</span>')
      : '<span class="hint">先选环境</span>';
    modBox.querySelectorAll('[data-cmod]').forEach((b) => b.addEventListener('click', async () => {
      const v = b.getAttribute('data-cmod');
      if (v === '__all') state.clModSel = [];
      else {
        const i = state.clModSel.indexOf(v);
        if (i >= 0) state.clModSel.splice(i, 1); else state.clModSel.push(v);
      }
      // 模块变了 → 重算“自动选中的库”（多分片默认只勾首片）
      state.clDbs = clDefaultDbs();
      state.clPage = 1;
      await renderClFilters();
      loadChangeLog();
    }));
  }

  const dbBox = $('clDbChips');
  if (dbBox) {
    const pool = state.clAllDbs.filter((d) => state.clModSel.length === 0 || state.clModSel.indexOf(d.moduleCode) >= 0);
    const names = Array.from(new Set(pool.map((d) => d.dbName)));
    if (!state.clDbs.length && names.length) state.clDbs = clDefaultDbs();
    if (!state.clEnvSel.length) dbBox.innerHTML = '<span class="hint">先选环境</span>';
    else if (!names.length) dbBox.innerHTML = '<span class="hint">所选模块下没有库</span>';
    else dbBox.innerHTML = names.map((n) => `<button class="fchip${state.clDbs.indexOf(n) >= 0 ? ' on' : ''}" data-cdb="${esc(n)}" title="${esc(n)}">${esc(n)}</button>`).join('');
    dbBox.querySelectorAll('[data-cdb]').forEach((b) => b.addEventListener('click', () => {
      const v = b.getAttribute('data-cdb');
      const i = state.clDbs.indexOf(v);
      if (i >= 0) state.clDbs.splice(i, 1); else state.clDbs.push(v);
      state.clPage = 1;
      renderClFilters();
      loadChangeLog();
    }));
  }
}

async function loadChangeLog() {
  const box = $('clBody');
  if (!box) return;
  let res;
  try {
    res = await call('schemaChange/detail', Object.assign(clParams(), {
      page: state.clPage || 1, pageSize: state.clPageSize || 100,
    }), 180000);
  } catch (e) {
    box.innerHTML = `<div class="errbox">查询失败：${esc(e.message)}</div>`;
    return;
  }
  const rows = res.rows || [];
  box.innerHTML = `
    <div class="grid2" style="margin-top:10px;grid-template-columns:repeat(4,1fr)">
      <div class="panel"><div class="hint">变更记录</div><div style="font-size:22px;font-weight:700">${res.total}</div></div>
      <div class="panel"><div class="hint">库里命中的库</div><div style="font-size:22px;font-weight:700">${(res.dbs || []).length}</div></div>
      <div class="panel"><div class="hint">环境</div><div style="font-size:22px;font-weight:700">${(res.envs || []).length}</div></div>
      <div class="panel"><div class="hint">区间</div><div class="small" style="margin-top:6px">${esc(res.from)} ~ ${esc(res.to)}</div></div>
    </div>
    <div class="panel" style="margin-top:10px">
      <div class="panel-head"><h3>DDL 变更明细（${res.total}）</h3>
        <span class="hint">表中文名/字段中文名取自目标库 information_schema 的注释，取不到就留空</span></div>
      ${rows.length ? `<div class="table-scroll"><table class="compact"><thead><tr>
        <th style="width:50px">序号</th><th>表名</th><th>表中文名</th><th>字段名</th><th>字段中文名</th>
        <th style="min-width:320px">修订内容</th><th style="width:100px">修改日期</th><th style="width:130px">申请人</th></tr></thead>
        <tbody>${rows.map((x) => `<tr>
          <td class="hint">${x.no}</td>
          <td class="mono">${esc(x.tableName)}</td>
          <td>${esc(x.tableCn || '')}</td>
          <td class="mono">${esc(x.column || '')}</td>
          <td>${esc(x.columnCn || '')}</td>
          <td class="mono small" style="white-space:pre-wrap">${esc(x.content || '')}</td>
          <td class="hint">${esc(x.changeDate || '')}</td>
          <td>${esc(x.applicant || '')}</td></tr>`).join('')}</tbody></table></div>
        ${pagerHtml('cl', res.page, res.pages, res.total, res.pageSize)}`
        : '<div class="hint">这个区间/范围内没有结构变更记录。历史单子如果还没补录，管理员可在「变更分析」页点一次「历史回填」。</div>'}
    </div>`;
  wirePager('cl', () => { state.clPage = state.clPage; loadChangeLog(); });
}

async function renderStats() {
  const view = $('view');
  view.innerHTML = `<div class="panel-head"><h3 class="pagehead">${ICON.verify}<span>变更分析</span></h3>
      <span class="hint">看谁在改、改在哪些环境/模块/库上</span></div>
    <div class="filtrow"><span class="lab">周期</span>
      ${[1, 3, 7].map((d) => `<button class="fchip${statsDays === d && !state.statsCustom ? ' on' : ''}" data-sdays="${d}">${d === 1 ? '今天' : '近 ' + d + ' 天'}</button>`).join('')}
      <span class="lab" style="margin-left:8px">自定义</span>
      <input type="date" id="statsFrom" value="${esc(state.statsFrom || '')}" />
      <input type="date" id="statsTo" value="${esc(state.statsTo || '')}" />
      <button class="btn small" id="statsGo">查询</button>
      <span class="spacer"></span><span class="hint" id="statsHint">加载中…</span></div>
    <div id="statsBox"><div class="muted small">加载中…</div></div>
    ${isAdmin() ? `<div class="panel" style="margin-top:12px">
      <div class="panel-head"><h3>表结构变更 · 历史回填</h3>
        <span class="hint">把历史单子 SQL 里的 DDL 解析进 scr_table_change（只记语句，没有前后结构快照）</span></div>
      <div class="row-actions" style="gap:8px;align-items:flex-end">
        <span class="hint">近</span><input id="tcDays" type="number" min="1" max="3650" value="60" style="max-width:90px" /><span class="hint">天</span>
        <button class="btn" id="tcBackfill">开始回填</button>
        <span class="hint" id="tcOut"></span>
      </div></div>` : ''}`;
  view.querySelectorAll('[data-sdays]').forEach((b) => b.addEventListener('click', () => {
    statsDays = parseInt(b.getAttribute('data-sdays'), 10) || 1;
    state.statsCustom = false;
    renderStats();
  }));
  on('statsFrom', 'change', () => { state.statsFrom = ($('statsFrom') || {}).value || ''; });
  on('statsTo', 'change', () => { state.statsTo = ($('statsTo') || {}).value || ''; });
  on('tcBackfill', 'click', async () => {
    const days = parseInt(($('tcDays') || {}).value, 10) || 60;
    if ($('tcOut')) $('tcOut').textContent = '回填中…（单子多时要十几秒）';
    try {
      const r = await call('schemaChange/backfill', { days: days }, 300000);
      if ($('tcOut')) $('tcOut').textContent = `完成：单子 ${r.orders} 张，新增 ${r.added} 条，已存在跳过 ${r.skipped} 条`;
      setStatus('表结构变更已回填', 'ok');
    } catch (e) {
      if ($('tcOut')) $('tcOut').textContent = '失败：' + e.message;
      setStatus('回填失败：' + e.message, 'err');
    }
  });
  on('statsGo', 'click', () => {
    if (!state.statsFrom) return setStatus('请选择起始日期', 'err');
    state.statsCustom = true; renderStats();
  });
  let r;
  try {
    r = await call('stats/change', state.statsCustom && state.statsFrom
      ? { days: statsDays, from: state.statsFrom, to: state.statsTo || state.statsFrom }
      : { days: statsDays }, 120000);
  }
  catch (e) { $('statsBox').innerHTML = `<div class="errbox">加载失败：${esc(e.message)}</div>`; return; }
  const t = r.totals || {};
  const hint = $('statsHint');
  if (hint) hint.textContent = `${r.from} ~ ${r.to}`;
  const card = (k, v, s) => `<div class="statcard"><div class="sv">${v}</div><div class="sk">${k}</div><div class="hint">${s || ''}</div></div>`;
  const maxOf = (arr, key) => Math.max(1, ...arr.map((x) => x[key] || 0));
  const table = (rows, cols, maxKey) => {
    if (!rows || !rows.length) return '<div class="hint">这段时间没有数据</div>';
    const mx = maxOf(rows, maxKey);
    return `<table class="compact"><thead><tr>${cols.map((c) => `<th>${esc(c.t)}</th>`).join('')}</tr></thead><tbody>
      ${rows.map((x) => `<tr>${cols.map((c) => c.bar
        ? `<td style="min-width:140px">${statsBar(x[c.k] || 0, mx)}<span class="hint">${x[c.k] || 0}</span></td>`
        : `<td${c.mono ? ' class="mono"' : ''}>${esc(c.f ? c.f(x) : String(x[c.k] ?? ''))}</td>`).join('')}</tr>`).join('')}
      </tbody></table>`;
  };
  const bytes = (n) => n > 1048576 ? (n / 1048576).toFixed(1) + ' MB' : n > 1024 ? (n / 1024).toFixed(1) + ' KB' : n + ' B';
  $('statsBox').innerHTML = `
    <div class="statgrid">
      ${card('提交单数', t.requests || 0, '不含草稿')}
      ${card('SQL 条数', (t.statements || 0).toLocaleString(), '粗略反映工作量')}
      ${card('SQL 体积', bytes(t.bytes || 0), '')}
      ${card('涉及人数', t.users || 0, '')}
      ${card('环境 / 模块 / 库', `${t.envs || 0} / ${t.modules || 0} / ${t.dbs || 0}`, '')}
    </div>
    <div class="panel" style="margin-top:10px"><h3 class="pagehead">${ICON.mine}<span>按天</span></h3>
      ${table(r.byDay, [{ t: '日期', k: 'date', mono: true }, { t: '单数', k: 'requests' }, { t: '条数', k: 'statements' }], 'statements')}</div>
    <div class="grid2" style="align-items:start;margin-top:10px">
      <div class="panel"><h3 class="pagehead">${ICON.env}<span>按环境</span></h3>
        ${table(r.byEnv, [{ t: '环境', k: 'code', mono: true }, { t: '单数', k: 'requests' },
          { t: '条数（占比）', k: 'statements', bar: true }, { t: '体积', k: 'bytes', f: (x) => bytes(x.bytes || 0) }], 'statements')}</div>
      <div class="panel"><h3 class="pagehead">${ICON.modules}<span>按模块</span></h3>
        ${table(r.byModule, [{ t: '模块', k: 'module', mono: true }, { t: '单数', k: 'requests' },
          { t: '条数（占比）', k: 'statements', bar: true }], 'statements')}</div>
    </div>
    <div class="panel" style="margin-top:10px"><h3 class="pagehead">${ICON.local}<span>按库（Top 30）</span></h3>
      ${table(r.byDb, [{ t: '库', k: 'db', mono: true }, { t: '单数', k: 'requests' },
        { t: '条数（占比）', k: 'statements', bar: true }], 'statements')}</div>
    <div class="panel" style="margin-top:10px"><h3 class="pagehead">${ICON.users}<span>按人（谁提交最多）</span></h3>
      ${table(r.byUser, [{ t: '申请人', k: 'user', f: (x) => x.label || x.user }, { t: '单数', k: 'requests' },
        { t: '条数（占比）', k: 'statements', bar: true }, { t: '体积', k: 'bytes', f: (x) => bytes(x.bytes || 0) }], 'statements')}</div>`;
}

/* ================= 工具（GLS 法人/分片查询） ================= */
/* 工具集合：以后加工具只在这里加一条，再写一个 renderToolXxx 渲染函数即可 */
const TOOLS = [
  { id: 'route', name: '路由查询', desc: '按客户号查 gls 库：法人、分片、路由类型' },
  { id: 'agg', name: '聚合查询', desc: '选环境 → 选模块下的库 → 写 SQL 执行，结果以表格显示' },
  { id: 'panorama', name: '账户全景查询',  desc: '按客户号/账号展开账户相关全部数据（账户主档/明细/签约等）' },
  { id: 'trace', name: '交易trace 查询', desc: '按流水号还原一笔联机交易的运行过程（接入日志→步骤链→配置→代码→落账）' },
  // { id: 'voucher', name: '可用凭证查询', desc: '……（后续增加）' },
];

async function renderTools() {
  const cur = TOOLS.some((t) => t.id === state.toolId) ? state.toolId : TOOLS[0].id;
  state.toolId = cur;
  $('view').innerHTML = `
    <div class="panel-head"><h3 class="pagehead">${ICON.modules}<span>工具</span></h3>
      <span class="hint">常用排障小工具，后续会陆续增加</span></div>
    <div class="toolwrap">
      <div class="toolnav">
        ${TOOLS.map((t) => `<button type="button" class="toolcard${t.id === cur ? ' on' : ''}" data-tool="${esc(t.id)}">
          <span class="tname">${esc(t.name)}</span><span class="hint">${esc(t.desc)}</span></button>`).join('')}
      </div>
      <div class="toolbody" id="toolBody"><div class="muted small">加载中…</div></div>
    </div>`;
  $('view').querySelectorAll('[data-tool]').forEach((b) => b.addEventListener('click', () => {
    state.toolId = b.getAttribute('data-tool');
    renderTools();
  }));
  if (cur === 'agg') await renderToolAgg();
  else if (cur === 'route') await renderToolRoute();
  else if (cur === 'panorama') await renderToolPanorama();
  else if (cur === 'trace') await renderToolTrace();
  else if (cur === 'account') await renderToolAccount();   // 旧版简版账户查询：已不在工具清单里，保留代码备查
}

/* ---------- 工具①：路由查询（GLS 法人/分片） ---------- */
async function renderToolRoute() {
  const box = $('toolBody');
  if (!box) return;
  const envs = state.envs || [];
  const cur = state.toolEnv || (envs[0] || {}).id || '';
  state.toolEnv = cur;
  const cards = envs.map((e) => `<button type="button" class="envcard${cur === e.id ? ' on' : ''}" data-tenv="${esc(e.id)}">
      <span class="code">${esc(e.code)}</span><span class="name">${esc(e.name || '')}</span>
      <span class="meta">${e.dbCount || 0} 个库</span></button>`).join('');
  box.innerHTML = `
    <h3 class="pagehead">${ICON.verify}<span>路由查询工具</span>
      <span class="hint">选环境 → 输客户号 → 在该环境配置的 gls 库里查 tp_gls_mapping_info（法人 / 分片 / 路由类型）</span></h3>
    <label class="field"><span>① 环境</span></label>
    <div class="envgrid" id="toolEnvGrid">${cards || '<span class="hint">还没有环境，请先在「环境管理」里配置</span>'}</div>
    <div class="searchbar" style="margin-top:10px">
      <input id="toolCust" type="text" placeholder="客户号 / route_elements_value，例如 010000000035" value="${esc(state.toolValue || '')}" style="min-width:300px" />
      <button class="btn primary" id="toolGo">查询</button>
      <span class="hint">最多 100 行，按 data_group_id、route_elements_type 排序</span>
    </div>
    <div id="toolOut"></div>`;
  box.querySelectorAll('[data-tenv]').forEach((b) => b.addEventListener('click', () => {
    state.toolEnv = b.getAttribute('data-tenv');
    renderToolRoute();
  }));
  on('toolCust', 'change', () => { state.toolValue = ($('toolCust') || {}).value.trim(); });
  on('toolGo', 'click', async () => {
    const val = (($('toolCust') || {}).value || '').trim();
    if (!val) return setStatus('请输入客户号', 'err');
    state.toolValue = val;
    const out = $('toolOut');
    out.innerHTML = '<div class="muted small">查询中…</div>';
    try {
      const r = await call('tool/glsQuery', { envId: state.toolEnv, value: val }, 120000);
      if (!r.ok) {
        out.innerHTML = `<div class="errbox">${esc(r.error || '查询失败')}`
          + ((r.candidates || []).length ? `<div class="hint">该环境已配置的库：${r.candidates.map((x) => esc(x.db) + (x.module ? '（' + esc(x.module) + '）' : '')).join('、')}</div>` : '')
          + '<div class="hint">命名约定：库名或模块名里带 <b>gls</b> 的会被当作 gls 库。</div></div>';
        return;
      }
      const rows = r.rows || [], cols = r.columns || [];
      if (!rows.length) {
        out.innerHTML = `<div class="warnbox">在 ${esc(r.target.db)} 里没查到 route_elements_value = <b>${esc(val)}</b> 的记录。</div>`;
        return;
      }
      const pick = (re) => cols.find((c) => re.test(c)) || '';
      const cGroup = pick(/data_group_id/i), cType = pick(/route_elements_type/i);
      const cLegal = pick(/legal|corp|fr_|entity|org/i), cShard = pick(/shard|分片|db_?name|table_?name/i);
      const keyOf = (x) => [x[cGroup] ?? '', x[cType] ?? '', x[cLegal] ?? '', x[cShard] ?? ''].join('|');
      const uniq = [...new Set(rows.map(keyOf))];
      const sum = `<div class="panel" style="margin:10px 0"><h3 class="pagehead">${ICON.verify}<span>结论（共 ${rows.length} 行，${uniq.length} 组）</span></h3>
        <div class="filtrow"><span class="lab">目标库</span><span class="chip info mono">${esc(r.target.host)}:${esc(String(r.target.port))} / ${esc(r.target.db)}</span>
          ${r.target.module ? `<span class="chip">模块 ${esc(r.target.module)}</span>` : ''}<span class="chip">${esc(val)}</span></div>
        <table class="compact"><thead><tr><th>data_group_id</th><th>route_elements_type</th><th>法人</th><th>分片 / 库表</th></tr></thead><tbody>
        ${uniq.map((k) => { const p = k.split('|'); return `<tr><td class="mono">${esc(p[0])}</td><td>${esc(p[1])}</td><td>${esc(p[2])}</td><td class="mono">${esc(p[3])}</td></tr>`; }).join('')}
        </tbody></table></div>`;
      const table = `<div class="panel"><h3 class="pagehead">${ICON.mine}<span>原始数据（${rows.length} 行 / ${cols.length} 列）</span></h3>
        <div style="overflow:auto;max-height:50vh"><table class="compact"><thead><tr>${cols.map((c) => `<th>${esc(c)}</th>`).join('')}</tr></thead>
        <tbody>${rows.map((x) => `<tr>${cols.map((c) => `<td class="mono">${esc(x[c] === null || x[c] === undefined ? '' : String(x[c]))}</td>`).join('')}</tr>`).join('')}</tbody>
        </table></div></div>`;
      out.innerHTML = sum + table;
    } catch (e) { out.innerHTML = `<div class="errbox">查询失败：${esc(e.message)}</div>`; }
  });
}

/* 没写 limit 的 SQL 自动补上限（只对 select/with/table/values 有效；show/desc/explain 不能加） */
function ensureLimit(sql, limit) {
  const text = String(sql || '').trim().replace(/;\s*$/, '');
  const n = Math.max(1, Math.min(500, parseInt(limit, 10) || 10));
  const kwm = text.replace(/^(\s|--[^\n]*\n|\/\*[\s\S]*?\*\/)*/i, '').match(/^[a-z]+/i);
  const kw = (kwm ? kwm[0] : '').toLowerCase();
  if (['select', 'with', 'table', 'values'].indexOf(kw) < 0) return { sql: text, added: false, limit: n };
  if (/\blimit\s+\d+/i.test(text)) return { sql: text, added: false, limit: n };
  return { sql: text + '\nlimit ' + n, added: true, limit: n };
}

/* 列注释太长（枚举说明）时只取前半句：去掉中/英文括号及其后内容，再按长度截断 */
function shortCmt(c, n) {
  let s = String(c || '').trim();
  if (!s) return '';
  s = s.replace(/[（(].*$/, '').trim();
  const max = n || 14;
  if (s.length > max) s = s.slice(0, max) + '…';
  return s;
}

/* ---------- 工具③：聚合查询（选环境 → 选库 → 执行只读 SQL） ---------- */
async function renderToolAgg() {
  const box = $('toolBody');
  if (!box) return;
  const envs = state.envs || [];
  const cur = state.aggEnv || (envs[0] || {}).id || '';
  state.aggEnv = cur;
  box.innerHTML = `
    <h3 class="pagehead">${ICON.verify}<span>聚合查询</span>
      <span class="hint">选环境 → 选模块（该模块下所有库默认全选）→ 写只读 SQL，在选中的库里逐个执行，按库分别展示结果</span></h3>
    <label class="field"><span>① 环境</span></label>
    <div class="envgrid" id="aggEnvGrid"></div>
    <label class="field" style="margin-top:10px"><span>② 模块（该模块下的库默认全选，可取消）</span></label>
    <div class="filtrow" id="aggModRow"><span class="hint">选环境后加载…</span></div>
    <div id="aggDbBox"></div>
    <div class="filtrow" style="margin-top:10px"><span class="lab">默认 limit</span>
      <input id="aggLimit" type="number" min="1" max="500" step="10" style="width:90px" value="${esc(String(state.aggLimit || 10))}" />
      <label class="fchip${state.aggAutoLimit === false ? '' : ' on'}" id="aggAuto" title="关掉后原样执行（有些语句不支持 limit）">
        ${state.aggAutoLimit === false ? '不自动补 limit' : '自动补 limit'}</label>
      <span class="hint">默认自动补；某些语句不支持 limit 时可点左边的开关关掉（关掉后最多仍只取 500 行）</span></div>
    <label class="field"><span>③ SQL（一次一条）</span>
      <textarea id="aggSql" rows="8" spellcheck="false" placeholder="select count(*) from kdpa_acct_info">${esc(state.aggSql || '')}</textarea></label>
    <div class="row-actions"><button class="btn primary" id="aggGo">在选中的库里执行</button>
      <span class="hint" id="aggHint">只读：仅支持 select 查询（可用 with … select）</span></div>
    <div id="aggOut"></div>`;
  const cards = envs.map((e) => `<button type="button" class="envcard${cur === e.id ? ' on' : ''}" data-aenv="${esc(e.id)}">
      <span class="code">${esc(e.code)}</span><span class="name">${esc(e.name || '')}</span>
      <span class="meta">${e.dbCount || 0} 个库</span></button>`).join('');
  if ($('aggEnvGrid')) $('aggEnvGrid').innerHTML = cards || '<span class="hint">还没有环境</span>';
  box.querySelectorAll('[data-aenv]').forEach((b) => b.addEventListener('click', () => {
    state.aggEnv = b.getAttribute('data-aenv'); state.aggModule = ''; state.aggDbs = [];
    renderToolAgg();
  }));
  if (!cur) return;
  let dbs = [];
  try { dbs = ((await call('env/dbs', { envId: cur, onlyEnabled: true }, 60000)).dbs) || []; }
  catch (e) { if ($('aggDbBox')) $('aggDbBox').innerHTML = `<div class="errbox">加载库失败：${esc(e.message)}</div>`; return; }
  const mods = [...new Set(dbs.map((d) => d.moduleCode || ''))];
  const curMod = mods.includes(state.aggModule) ? state.aggModule : (mods.length === 1 ? mods[0] : '');
  state.aggModule = curMod;
  if ($('aggModRow')) {
    $('aggModRow').innerHTML = mods.length
      ? `<span class="lab">模块</span>` + mods.map((m) => {
          const list = dbs.filter((d) => (d.moduleCode || '') === m);
          const mn = (list[0] || {}).moduleName || m;
          return `<button type="button" class="fchip${curMod === m ? ' on' : ''}" data-aggmod="${esc(m)}">${esc(m || '未分组')}${mn && mn !== m ? '（' + esc(mn) + '）' : ''}<span class="lvuse">${list.length} 库</span></button>`;
        }).join('')
      : '<span class="hint">该环境没有配置库</span>';
    box.querySelectorAll('[data-aggmod]').forEach((b) => b.addEventListener('click', () => {
      state.aggModule = b.getAttribute('data-aggmod');
      state.aggDbs = dbs.filter((d) => (d.moduleCode || '') === state.aggModule).map((d) => d.dbName);   // 默认全选
      renderToolAgg();
    }));
  }
  const modDbs = dbs.filter((d) => (d.moduleCode || '') === curMod);
  if (!state.aggDbs || !state.aggDbs.length) state.aggDbs = modDbs.map((d) => d.dbName);
  if ($('aggDbBox')) {
    $('aggDbBox').innerHTML = modDbs.length
      ? `<div class="filtrow"><span class="lab">库</span>${modDbs.map((d) => `<button type="button" class="fchip${state.aggDbs.indexOf(d.dbName) >= 0 ? ' on' : ''}" data-aggdb="${esc(d.dbName)}">${esc(d.dbName)}${d.shard ? ' · 分片' + d.shard : ''}</button>`).join('')}
          <button class="btn small" id="aggAll">${state.aggDbs.length === modDbs.length ? '全不选' : '全选 ' + modDbs.length + ' 个库'}</button></div>`
      : '';
    box.querySelectorAll('[data-aggdb]').forEach((b) => b.addEventListener('click', () => {
      const dn = b.getAttribute('data-aggdb');
      const i2 = state.aggDbs.indexOf(dn);
      if (i2 >= 0) state.aggDbs.splice(i2, 1); else state.aggDbs.push(dn);
      renderToolAgg();
    }));
    on('aggAll', 'click', () => {
      state.aggDbs = state.aggDbs.length === modDbs.length ? [] : modDbs.map((d) => d.dbName);
      renderToolAgg();
    });
  }
  if ($('aggHint') && state.aggDbs.length) $('aggHint').textContent = `将执行于 ${state.aggDbs.length} 个库：` + state.aggDbs.join('、');
  on('aggAuto', 'click', () => {
    state.aggAutoLimit = state.aggAutoLimit === false ? true : false;
    renderToolAgg();
  });
  on('aggSql', 'change', () => { state.aggSql = ($('aggSql') || {}).value || ''; });
  on('aggGo', 'click', async () => {
    let sql = (($('aggSql') || {}).value || '').trim();
    const list = (state.aggDbs || []).slice();
    if (!list.length) return setStatus('请至少选一个库', 'err');
    if (!sql) return setStatus('请输入 SQL', 'err');
    // 没写 limit 就补上，并把补全后的 SQL 回填到输入框（让人看到实际执行的是什么）
    const lim = parseInt((($('aggLimit') || {}).value) || String(state.aggLimit || 10), 10);
    state.aggLimit = isNaN(lim) ? 10 : lim;
    // 开关：默认自动补；关掉后原样执行（给不支持 limit 的语句用）
    if (state.aggAutoLimit === false) {
      if ($('aggHint')) $('aggHint').textContent = '已关闭自动补 limit，原样执行';
    } else {
    const fixed = ensureLimit(sql, state.aggLimit);
    if (fixed.added) {
      sql = fixed.sql;
      if ($('aggSql')) $('aggSql').value = sql;
      state.aggSql = sql;
      if ($('aggHint')) $('aggHint').textContent = '已自动补 limit ' + fixed.limit;
    }
    }
    const out = $('aggOut');
    out.innerHTML = `<div class="muted small">正在 ${list.length} 个库上执行…</div>`;
    try {
      // 并发 4，逐个库调用（后端单库接口，失败只影响该库）
      const results = [];
      for (let i3 = 0; i3 < list.length; i3 += 4) {
        const chunk = list.slice(i3, i3 + 4);
        const got = await Promise.all(chunk.map((dn) => call('tool/query', { envId: state.aggEnv, dbName: dn, sql }, 300000)
          .then((r) => ({ db: dn, r })).catch((e) => ({ db: dn, r: { ok: false, error: e.message } }))));
        results.push(...got);
      }
      const okN = results.filter((x) => x.r.ok).length;
      const head = `<div class="filtrow"><span class="lab">汇总</span>
        <span class="chip info">${esc((results[0] || {}).r?.target?.env || '')}</span>
        <span class="chip">${okN}/${results.length} 个库执行成功</span></div>`;
      const cardsHtml = results.map(({ db, r }) => {
        if (!r.ok) return `<div class="panel" style="margin:8px 0"><div class="split"><b class="mono">${esc(db)}</b><span class="chip">失败</span></div>
          <div class="errbox">${esc(r.error || '')}</div></div>`;
        const t = r.target || {}, cols = r.columns || [], rows = r.rows || [];
        return `<div class="panel" style="margin:8px 0">
          <div class="split"><b class="mono">${esc(t.db || db)}</b>
            <span class="hint">${esc(t.env || '')}${t.shard ? ' · 分片 ' + t.shard : ''}${t.module ? ' · ' + esc(t.module) : ''}｜${esc(t.host || '')}:${esc(String(t.port || ''))}｜${r.rowCount} 行${r.truncated ? '（截断）' : ''}｜${r.elapsedMs}ms</span></div>
          <div class="aggwrap" style="overflow:auto;max-height:36vh"><table class="compact"><thead><tr>${cols.map((c) => {
            const full = (r.comments || {})[c] || '';
            const short = shortCmt(full);
            return `<th${full ? ` title="${esc(full)}"` : ''}><span class="colname">${esc(c)}</span>${short ? `<span class="colcmt">${esc(short)}</span>` : ''}</th>`;
          }).join('')}</tr></thead>
          <tbody>${rows.length ? rows.map((x) => `<tr>${cols.map((c) => `<td class="mono">${esc(x[c] === null || x[c] === undefined ? '' : String(x[c]))}</td>`).join('')}</tr>`).join('')
            : `<tr><td colspan="${cols.length || 1}" class="hint">无数据</td></tr>`}</tbody></table></div></div>`;
      }).join('');
      out.innerHTML = head + cardsHtml;
    } catch (e) { out.innerHTML = `<div class="errbox">执行失败：${esc(e.message)}</div>`; }
  });
}

/* ---------- 工具②：账户信息查询（该环境所有 dept 库） ---------- */
async function renderToolAccount() {
  const box = $('toolBody');
  if (!box) return;
  const envs = state.envs || [];
  const cur = state.accEnv || (envs[0] || {}).id || '';
  state.accEnv = cur;
  const cards = envs.map((e) => `<button type="button" class="envcard${cur === e.id ? ' on' : ''}" data-aenv="${esc(e.id)}">
      <span class="code">${esc(e.code)}</span><span class="name">${esc(e.name || '')}</span>
      <span class="meta">${e.dbCount || 0} 个库</span></button>`).join('');
  box.innerHTML = `
    <h3 class="pagehead">${ICON.verify}<span>账户信息查询</span>
      <span class="hint">选环境 → 输客户号/账号 → 自动遍历该环境<b>所有 dept 库</b>（含各分片）查 kdpa_acct_info</span></h3>
    <label class="field"><span>① 环境</span></label>
    <div class="envgrid" id="accEnvGrid">${cards || '<span class="hint">还没有环境，请先到「环境管理」配置</span>'}</div>
    <div class="searchbar" style="margin-top:10px">
      <input id="accKw" type="text" placeholder="客户号 / 账号（cust_num、cust_acct_num、lblty_acct_num 都会匹配）"
             value="${esc(state.accKeyword || '')}" style="min-width:340px" />
      <button class="btn primary" id="accGo">查询</button>
      <span class="hint">每个库最多 50 行；某库连不上只影响该库</span>
    </div>
    <div id="accOut"></div>`;
  box.querySelectorAll('[data-aenv]').forEach((b) => b.addEventListener('click', () => {
    state.accEnv = b.getAttribute('data-aenv');
    renderToolAccount();
  }));
  on('accKw', 'change', () => { state.accKeyword = ($('accKw') || {}).value.trim(); });
  on('accGo', 'click', async () => {
    const kw = (($('accKw') || {}).value || '').trim();
    if (!kw) return setStatus('请输入客户号或账号', 'err');
    state.accKeyword = kw;
    const out = $('accOut');
    out.innerHTML = '<div class="muted small">按 dept 库逐个查询中…（并发 6）</div>';
    try {
      const r = await call('tool/accountQuery', { envId: state.accEnv, keyword: kw }, 180000);
      if (!r.ok) { out.innerHTML = `<div class="errbox">${esc(r.error || '查询失败')}</div>`; return; }
      const res = (r.results || []).slice().sort((x, y) => (y.count || 0) - (x.count || 0));
      const hit = res.filter((x) => (x.count || 0) > 0);
      const miss = res.filter((x) => !(x.count || 0) > 0);
      const head = `<div class="filtrow"><span class="lab">结果</span>
        <span class="chip info">${esc(r.envCode)}</span>
        <span class="chip">${esc(r.keyword)}</span>
        <span class="chip">命中 ${r.hitDbs}/${r.dbCount} 个库</span>
        <span class="chip">${r.elapsedMs} ms</span></div>`;
      const cardsHtml = hit.map((x) => `
        <div class="panel" style="margin:10px 0">
          <div class="split"><b class="mono">${esc(x.db)}</b>
            <span class="hint">${esc(x.host)}:${esc(String(x.port))}${x.shard ? ' · 分片 ' + x.shard : ''}${x.module ? ' · 模块 ' + esc(x.module) : ''}｜${x.count} 条</span></div>
          <div style="overflow:auto;max-height:38vh"><table class="compact"><thead><tr>${(x.columns || []).map((c) => `<th>${esc(c)}</th>`).join('')}</tr></thead>
          <tbody>${(x.rows || []).map((row) => `<tr>${(x.columns || []).map((c) => `<td class="mono">${esc(row[c] === null || row[c] === undefined ? '' : String(row[c]))}</td>`).join('')}</tr>`).join('')}</tbody></table></div>
        </div>`).join('');
      const missHtml = miss.length
        ? `<div class="hint" style="margin-top:8px">未命中 ${miss.length} 个库：`
          + miss.map((x) => esc(x.db) + (x.error ? '（' + esc(x.error) + '）' : '')).join('、') + '</div>'
        : '';
      out.innerHTML = head + (hit.length ? cardsHtml : '<div class="warnbox">所有 dept 库都没有匹配记录。</div>') + missHtml;
    } catch (e) { out.innerHTML = `<div class="errbox">查询失败：${esc(e.message)}</div>`; }
  });
}

/* ---------- 工具②：账户全景查询（原「账户全景查询」插件的整套结果渲染搬过来） ---------- */
/* 页面：① 选环境 → ② 输客户号/账号 → ③ 结果（每个目标一块：键解析/客户与账户/对公/各层命中表）。
   后端：tool/panorama（= 原 query/panorama，结构完全一致）、tool/panoramaTable（= 原 query/table）。
   渲染与样式沿用原插件，样式统一挂在 .pano 作用域下，避免影响 sqlcr 其他界面。 */
const renderToolPanorama = (function () {
  const P = { envId: '', key: '', keyType: 'auto', selAcct: 0, panels: [], busy: false, layers: ['main', 'cust', 'corp', 'state', 'detl'] };

  const esc = (s) => String(s == null ? '' : s).replace(/[&<>"']/g, (m) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  const el = (t, cls, html) => { const e = document.createElement(t); if (cls) e.className = cls; if (html !== undefined) e.innerHTML = html; return e; };
  const fmtAmt = (v) => {
    const n = Number(v);
    return isFinite(n) && String(v).trim() !== '' ? n.toLocaleString('zh-CN', { minimumFractionDigits: 2, maximumFractionDigits: 2 }) : (v == null ? '' : v);
  };
  const fmtDt = (d) => (!d ? '' : (d === '29991231' ? '长期' : String(d).replace(/^(\d{4})(\d{2})(\d{2})$/, '$1-$2-$3')));

  /* ---------- 渲染：一个目标的结果 ---------- */
  function renderResult(r, mount, conn) {
    const w = mount;
    const connTitle = conn ? ('<span class="chip gray">' + esc(conn.groupName || conn.name) + '</span> <span class="dim" style="font-size:11.5px">' + esc(conn.host + ':' + conn.port) + '</span>') : '';
    if (!r || r.ok === false) {
      w.innerHTML = '<div class="sect"><h3>③ 查询结果 ' + connTitle + '</h3></div><div class="warnbox">没有查到数据：' +
        esc((r && (r.message || (r.resolved && (r.resolved.notes || []).join('；')))) || '未返回结果') + '</div>';
      return;
    }
    r.__cid = conn ? conn.id : '';
    const k = r.resolved || {};
    const t = r.totals || {};
    const corpChip = r.isCorp ? '<span class="chip blue">对公客户</span>' : (k.custTpText ? '<span class="chip gray">' + esc(k.custTpText) + '</span>' : '');
    const bal = (r.accounts || []).reduce((s, a) => s + Number(String(a.balText || '0').replace(/,/g, '') || 0), 0);
    const closed = (r.accounts || []).filter((a) => a.steText === '销户').length;

    w.innerHTML = `
    <div class="sect"><h3>③ 查询结果 ${corpChip} ${connTitle}</h3>
      <p>键解析：${esc(k.input || r.input)} → 客户号 <b class="mono">${esc(k.custNum)}</b> → 客户账号 ${k.custAccts && k.custAccts.length ? esc(k.custAccts[0]) + (k.custAccts.length > 1 ? '（共 ' + k.custAccts.length + ' 个）' : '') : '-'}
       → 负债账号 ${k.lbltyAccts && k.lbltyAccts.length ? esc(k.lbltyAccts[0]) + (k.lbltyAccts.length > 1 ? '（共 ' + k.lbltyAccts.length + ' 个）' : '') : '-'}</p></div>
    <div class="grid hero">
      <div class="h"><div class="k">客户</div><div class="v">${esc(k.custName || '(未取到客户名)')}</div>
        <div class="s"><span class="mono">${esc(k.custNum)}</span>${k.custTp ? ' · 客户类型 ' + esc(k.custTpText || k.custTp) : ''}${r.isCorp ? ' · <b>对公</b>' : ''}</div></div>
      <div class="h"><div class="k">账户</div><div class="v">${(r.accounts || []).length} 户</div>
        <div class="s">正常 ${(r.accounts || []).length - closed} 户${closed ? ' · <span style="color:#dc2626">销户 ' + closed + ' 户</span>' : ''}</div></div>
      <div class="h"><div class="k">命中</div><div class="v">${t.hitTables || 0} 张表 · ${t.rows || 0} 行</div>
        <div class="s">候选表 ${t.tables || 0} 张 · 分片 ${(t.shards || []).join('、')}</div></div>
      <div class="h ${closed ? 'warn' : ''}"><div class="k">账户余额合计（当前）</div><div class="v">${fmtAmt(bal)}</div>
        <div class="s">单位：元 · 查询耗时 ${((r.timings || {}).totalMs || 0)}ms（元数据 ${((r.timings || {}).metaMs || 0)}ms）</div></div>
    </div>
    ${r.isCorp ? renderCorp(r) : ''}
    <div class="sect"><h3>④ 账户主档 <span class="chip green">重要</span></h3>
      <p>点卡片选中账户；下方登记簿/明细按账户展开</p></div>
    <div class="grid acctgrid" data-role="accts"></div>
    <div class="sect"><h3>⑤ 各层命中与明细 <span class="chip gray">点表名看明细</span></h3>
      <p>按重要程度分层：主档/客户/对公 → 每次必看；状态、明细、合约、日志 → 命中才展开</p></div>
    <div data-role="groups"></div>
    <div class="foot">数据源 ${(t.probedDbs || []).join('、')} · 命中统计只做 COUNT，明细按需拉取 · 若某张表「本地无此表」，说明该分片里没有这张表（换分片或确认环境）</div>`;

    renderAccounts(r, w);
    renderGroups(r, w);
  }

  function renderCorp(r) {
    const c = r.corp;
    if (!c || !c.found) return '<div class="sect"><h3>④ 对公客户信息 <span class="chip amber">未取到</span></h3></div><div class="warnbox">按客户号在 kcfb_corp_info 里没有取到对公客户信息（分片里可能没有这张表，或该客户不是对公客户）</div>';
    const cols = c.cols || [], row = (c.rows && c.rows[0]) || [];
    return `<div class="sect"><h3>④ 对公客户信息 <span class="chip blue">对公</span> <span class="chip green">重要</span></h3>
      <p>kcfb_corp_info · 分片 ${esc(c.db)}</p></div>
     <div class="panel"><div class="kv" style="grid-template-columns:repeat(auto-fit,minmax(220px,1fr))">
       ${cols.map((col, i) => `<div><div class="l" title="${esc(col.cn || col.name)}">${esc(col.short || col.cn || col.name)} <span class="dim mono">${esc(col.name)}</span></div>
         <div class="x ${/num|amt|bal/.test(col.name) ? 'mono' : ''}">${esc(row[i] == null ? '' : row[i]) || '<span class="dim">-</span>'}</div></div>`).join('')}
     </div></div>`;
  }

  function renderAccounts(r, mount) {
    const w = (mount || document).querySelector('[data-role=accts]'); if (!w) return;
    w.innerHTML = '';
    const list = r.accounts || [];
    if (list.length === 0) { w.innerHTML = '<div class="warnbox">该客户号下没有查到账户（kdpa_acct_info 无记录）</div>'; return; }
    const steChip = (t) => t === '正常' ? 'green' : (t === '销户' ? 'gray' : (t === '异常' ? 'red' : ''));
    list.forEach((a, i) => {
      const key = a.key || [];
      const virt = (key.find((x) => x.label === '虚实账户') || {}).value === '虚拟账户' ||
                   (key.find((x) => x.label === '虚实账户') || {}).value === '虚账户';
      const c = el('div', 'acct' + (i === P.selAcct ? ' on' : ''));
      c.innerHTML = `
      <div class="ah">
        <span class="num">${esc(a.lbltyAcctNum)}</span>
        <span class="chip ${steChip(a.steText)}">${esc(a.steText || '-')}</span>
        ${a.prodNm ? '<span class="chip">' + esc(a.prodNm) + '</span>' : (a.typeText && !/^\d+$/.test(a.typeText) ? '<span class="chip">' + esc(a.typeText) + '</span>' : '')}
        <span class="chip">${esc(a.ccyText || '')}</span>
        ${a.isCorpText === '对公' ? '<span class="chip blue">对公</span>' : ''}
        ${virt ? '<span class="chip amber">虚账户</span>' : ''}</div>
      <div class="bal">${fmtAmt(a.balText)}<small>${esc(a.ccyText || '')}</small></div>
      <div class="bals">
        <span>可用/事务 <b class="mono">${fmtAmt(a.avlText)}</b></span>
        <span>上日余额 <b class="mono">${fmtAmt(a.lastDyBalText)}</b></span>
        <span class="${Number(String(a.frzText || 0).replace(/,/g, '')) > 0 ? 'hi' : ''}">累计冻结 <b class="mono">${fmtAmt(a.frzText)}</b></span>
        <span>控制金额 <b class="mono">${fmtAmt(a.ctrlText)}</b></span>
        <span>待支取利息 <b class="mono">${fmtAmt(a.waitIntText)}</b></span>
      </div>
      <div class="kv kv-a">
        ${key.map((x) => `<div><div class="l">${esc(x.label)}</div>
          <div class="x ${x.kind === 'mono' ? 'mono' : ''}" title="${esc(x.value + (x.code ? ' (' + x.code + ')' : ''))}">${esc(x.kind === 'date' ? fmtDt(x.value) : x.value)}${x.code ? ' <span class="dim mono" style="font-size:11px">' + esc(x.code) + '</span>' : ''}</div></div>`).join('')}
      </div>
      <div class="acard"><button type="button" class="tiny" data-main="${esc(a.lbltyAcctNum)}">主档全字段</button>
        <span class="dim" style="font-size:11.5px">产品代码 ${esc(a.prodCode)}${a.typeText ? ' · 存款种类 ' + esc(a.typeText) : ''}</span></div>`;
      c.onclick = (ev) => {
        if (ev.target && ev.target.dataset && ev.target.dataset.main) { openDetail('kdpa_acct_info', r.__cid); return; }
        P.selAcct = i; renderAccounts(r, mount);
      };
      w.append(c);
    });
  }

  function renderGroups(r, mount) {
    const w = (mount || document).querySelector('[data-role=groups]'); if (!w) return;
    w.innerHTML = '';
    (r.groups || []).forEach((g) => {
      if (!g.tables || g.tables.length === 0) return;      // 空层不显示（避免"0 张表"占位）
      const rowsAll = g.tables.reduce((s, t) => s + (t.rows || 0), 0);
      const box = el('div', 'fold' + (g.code === 'main' || g.code === 'cust' || g.code === 'corp' ? ' open' : ''));
      box.innerHTML = `<div class="fh"><span class="nm" style="font-weight:600">${esc(g.name)}</span>
          <span class="chip gray">${g.tables.length} 张表</span>
          <span class="chip ${rowsAll ? 'green' : 'gray'}">命中 ${rowsAll} 行</span>
          <span class="arw">▸</span></div><div class="fb"></div>`;
      const fb = box.querySelector('.fb');
      fb.innerHTML = `<table><thead><tr><th>表名</th><th>中文名</th><th class="r">命中行数</th><th>所在分片</th><th>操作</th></tr></thead><tbody>
        ${g.tables.map((t) => `<tr>
          <td class="mono" title="${esc(t.t)}">${esc(t.t)}</td><td title="${esc(t.cn || '')}">${esc(t.cn || '')}</td>
          <td class="r">${t.rows || 0}</td>
          <td class="dim">${(t.dbs || []).map((x) => esc(x.replace(/^apsbattest_/, ''))).join('、') || '-'}</td>
          <td>${t.rows > 0 ? '<button type="button" class="tiny" data-t="' + esc(t.t) + '">查看明细</button>' : '<span class="dim">无数据</span>'}</td></tr>`).join('')}
        </tbody></table>`;
      box.querySelector('.fh').onclick = () => box.classList.toggle('open');
      fb.querySelectorAll('button[data-t]').forEach((b) => { b.onclick = (e) => { e.stopPropagation(); openDetail(b.getAttribute('data-t'), r.__cid); }; });
      w.append(box);
    });
  }

  /* ---------- 明细弹窗 ---------- */
  const BIG = ['draw_deal_adtnl_info', 'busi_data', 'svc_data', 'ctrct_data', 'additional_data', 'busi_additional_data', 'route_mapping_element_info'];
  const NUMRE = /amt|bal|rate|acrl|^int$|_int$|int_pymt/;

  function openDetail(table, cid) {
    const panel = (P.panels || []).find((p) => p.cid === (cid || '')) || (P.panels || [])[0];
    const r = panel ? panel.result : null;
    if (!panel || !r) return;
    const p = {
      envId: P.envId, table: table,
      key: (r.resolved || {}).input || r.input, keyType: 'auto',
      dbs: panel.dbs || [], limit: 50,
    };
    openModal(table + ' · 明细', (panel.label || '') + ' · 加载中…', '<div class="dim">正在读取 ' + esc(table) + ' …</div>', []);
    call('tool/panoramaTable', p, 120000).then((d) => {
      if (!d.rows || d.rows.length === 0) {
        $('panoMb').innerHTML = '<div class="warnbox">没有取到明细：' + esc(d.note || '该表在所选分片里没有命中行数，或没有可用关联键') + '</div>';
        $('panoMs').textContent = '0 行';
        setModalFooter([]);
        return;
      }
      $('panoMb').__data = d;
      renderDetail(table, d, false);
    }).catch((e) => {
      $('panoMb').innerHTML = '<div class="warnbox">读取失败：' + esc(e.message) + '</div>';
    });
  }

  /** 明细表格：默认只显示前 8 列；列宽按表头需要给 min-width，放不下由弹窗内部横向滚动。 */
  function renderDetail(table, d, all) {
    const colsAll = d.cols || [];
    const DEF = 8;
    const cols = all ? colsAll : colsAll.slice(0, DEF);
    const textW = (str, cjkPx, asciiPx) => { let n = 0; for (const ch of String(str || '')) n += ch.charCodeAt(0) > 127 ? cjkPx : asciiPx; return n; };
    const needPx = (c) => Math.ceil(Math.max(textW(c.short || c.cn || c.name, 11.5, 6.6), textW(c.name, 6.3, 6.3)) + 16);
    const head = '<tr><th style="min-width:34px">#</th>' + cols.map((c) =>
      '<th style="min-width:' + needPx(c) + 'px" title="' + esc((c.short || c.cn || c.name) + '  [' + c.name + ']\n' + (c.cn || '')) + '">' +
      '<span class="cn">' + esc(c.short || c.cn || c.name) + '</span>' +
      '<span class="colen">' + esc(c.name) + '</span></th>').join('') + '</tr>';
    const body = d.rows.map((row, ri) => '<tr>' + ['<td class="dim">' + (ri + 1) + '</td>'].concat(cols.map((c) => {
      const v = row[colsAll.indexOf(c)] == null ? '' : row[colsAll.indexOf(c)];
      if (BIG.indexOf(c.name) >= 0 || String(v).length > 300)
        return '<td title="' + esc(String(v).slice(0, 300)) + '"><button type="button" class="tiny" data-big="' + esc(c.name) + '|' + ri + '">详情(' + String(v).length + ')</button></td>';
      const s = String(v);
      const inner = s.length > 24 ? '<span class="v">' + esc(s) + '</span>' : esc(s);
      return '<td class="' + (NUMRE.test(c.name) ? 'r' : '') + '" title="' + esc(s) + '">' + inner + '</td>';
    })).join('') + '</tr>').join('');
    $('panoMt').textContent = table + ' · 明细';
    $('panoMs').textContent = d.rows.length + ' 行 · ' + (d.db || '') + (d.truncated ? ' · 有字段被截断' : '')
      + (colsAll.length > DEF ? ' · 显示 ' + cols.length + '/' + colsAll.length + ' 列' : '');
    $('panoMb').innerHTML = '<table><thead>' + head + '</thead><tbody>' + body + '</tbody></table>' +
      (d.note ? '<div class="warnbox">' + esc(d.note) + '</div>' : '');
    const extras = [];
    if (colsAll.length > DEF)
      extras.push({ text: all ? '只显示前 ' + DEF + ' 列' : '显示全部 ' + colsAll.length + ' 列', primary: false, onClick: () => { renderDetail(table, d, !all); return false; } });
    setModalFooter(extras);
  }

  function showBig(colName, ri) {
    const d = $('panoMb').__data; if (!d) return;
    const i = (d.cols || []).findIndex((c) => c.name === colName);
    const v = (d.rows[ri] || [])[i] || '';
    let pretty = v;
    try { pretty = JSON.stringify(JSON.parse(v), null, 2); } catch (e) { pretty = v + '\n\n（不是合法 JSON 或已被截断，按原文显示）'; }
    openModal(colName, v.length + ' 字符', '<pre>' + esc(pretty) + '</pre>', [{ text: '复制内容', primary: false, onClick: () => copyText(pretty) }]);
  }

  function openModal(title, sub, html, extras) {
    if (!$('panoMask')) return;
    $('panoMt').textContent = title; $('panoMs').textContent = sub || ''; $('panoMb').innerHTML = html;
    setModalFooter(extras || []);
    $('panoMask').classList.add('on');
  }

  function setModalFooter(extras) {
    const f = $('panoMf'); if (!f) return; f.innerHTML = '';
    (extras || []).forEach((x) => {
      const b = el('button', 'btn', esc(x.text));
      b.onclick = async () => { await x.onClick(b); };
      f.append(b);
    });
    const c = el('button', 'btn', '关闭');
    c.onclick = () => $('panoMask').classList.remove('on');
    f.append(c);
  }

  function copyText(txt) {
    try { navigator.clipboard.writeText(txt); } catch (e) { /* 沙箱里可能不允许，忽略 */ }
  }

  /* ---------- 查询 ---------- */
  async function run() {
    if (P.busy) return;
    const key = (($('panoKey') || {}).value || '').trim();
    const qm = $('panoQmsg');
    if (!qm) return;
    if (!key) { qm.innerHTML = '<div class="warnbox">请输入客户号或账号</div>'; return; }
    if (!P.envId) { qm.innerHTML = '<div class="warnbox">请先选一个环境</div>'; return; }
    P.busy = true; P.key = key;
    const btn = $('panoGo'); if (btn) { btn.disabled = true; btn.textContent = '查询中…'; }
    const env = (state.envs || []).find((e) => e.id === P.envId) || {};
    const out = $('panoOut');
    if (out) out.innerHTML = '';
    P.panels = []; P.selAcct = 0;
    qm.innerHTML = '<div class="note">环境 <b>' + esc(env.code || '') + '</b> · 正在解析三键并统计命中（首次要扫元数据，约 10~40 秒）…</div>';
    const sum = { tables: 0, rows: 0, accounts: 0, fail: 0 };
    try {
      const r = await call('tool/panorama', {
        envId: P.envId, key, keyType: P.keyType, layers: P.layers,
        corp: true, maxRows: 50, includeEmpty: false,
      }, 240000);
      const blocks = r.blocks || [];
      blocks.forEach((b) => {
        const mount = el('div', 'respane');
        if (out) out.append(mount);
        const pseudo = { id: b.id, name: env.code || '', groupName: env.code || '', host: b.host, port: b.port };
        if (b.ok && b.result) {
          renderResult(b.result, mount, pseudo);
          P.panels.push({ cid: b.id, label: b.label, dbs: b.dbs || [], result: b.result });
          const t = b.result.totals || {};
          if (b.result.ok !== false) {
            sum.tables += t.hitTables || 0; sum.rows += t.rows || 0; sum.accounts += (b.result.accounts || []).length;
          } else sum.fail++;
        } else {
          sum.fail++;
          mount.innerHTML = '<div class="sect"><h3>③ 查询结果 <span class="chip gray">' + esc(b.label || '') + '</span></h3></div>'
            + '<div class="warnbox">' + esc(b.error || '该目标查询失败')
            + '<br>自查：① 该地址/账号是否可达（环境测试）② 环境里是否存了口令 ③ 库名是否存在于该实例</div>';
        }
      });
      qm.innerHTML = blocks.length
        ? '<div class="note">完成：环境 <b>' + esc(env.code || '') + '</b> · ' + blocks.length + ' 个目标 · 命中合计 <b>' + sum.tables
          + '</b> 张表 / <b>' + sum.rows + '</b> 行 · 账户 <b>' + sum.accounts + '</b> 户'
          + (sum.fail ? ' · <span style="color:#dc2626">' + sum.fail + ' 个目标无结果</span>' : '') + '</div>'
        : '<div class="warnbox">该环境下没有可查询的库</div>';
    } catch (e) {
      if (out) out.innerHTML = `<div class="errbox">查询失败：${esc(e.message)}</div>`;
      qm.innerHTML = '';
    } finally {
      P.busy = false;
      const b2 = $('panoGo'); if (b2) { b2.disabled = false; b2.textContent = '查询'; }
    }
  }

  /* ---------- 页面 ---------- */
  return async function renderToolPanorama() {
    const box = $('toolBody');
    if (!box) return;
    const envs = state.envs || [];
    const cur = envs.some((e) => e.id === P.envId) ? P.envId : ((envs[0] || {}).id || '');
    if (cur !== P.envId) { P.envId = cur; P.panels = []; P.selAcct = 0; }
    const cards = envs.map((e) => `<button type="button" class="envcard${cur === e.id ? ' on' : ''}" data-penv="${esc(e.id)}">
        <span class="code">${esc(e.code)}</span><span class="name">${esc(e.name || '')}</span>
        <span class="meta">${e.dbCount || 0} 个库</span></button>`).join('');
    const kts = [['auto', '自动识别'], ['cust', '客户号'], ['acct', '客户账号'], ['lblty', '负债账号']];
    box.innerHTML = `
      <div class="pano" id="panoRoot">
        <h3 class="pagehead">${ICON.verify}<span>账户全景查询</span>
          <span class="hint">选环境 → 输客户号/账号 → 按客户把账户主档、客户与账号、对公专区、登记簿、明细、合约等 23 类表一次铺开</span></h3>
        <label class="field"><span>① 环境</span></label>
        <div class="envgrid" id="panoEnvGrid">${cards || '<span class="hint">还没有环境，请先到「环境管理」配置</span>'}</div>
        <div class="searchbar" style="margin-top:10px">
          <input id="panoKey" type="text" placeholder="客户号 / 客户账号 / 负债账号" value="${esc(P.key)}" style="min-width:300px;max-width:none" />
          ${kts.map((x) => `<button type="button" class="fchip${P.keyType === x[0] ? ' on' : ''}" data-pkey="${x[0]}">${x[1]}</button>`).join('')}
          <button class="btn primary" id="panoGo">查询</button>
          <span class="hint">按该环境下所有 dept 库（无 dept 库则全部库）逐目标查询；查不到的客户号返回空结果，不报错</span>
        </div>
        <div id="panoQmsg"></div>
        <div id="panoOut"></div>
        <div class="mask" id="panoMask">
          <div class="box">
            <div class="bh"><span class="t" id="panoMt"></span><span class="hint" id="panoMs"></span>
              <span style="flex:1"></span><button type="button" class="btn" id="panoMx">关闭</button></div>
            <div class="bb" id="panoMb"></div>
            <div class="bf" id="panoMf"></div>
          </div>
        </div>
      </div>`;
    box.querySelectorAll('[data-penv]').forEach((b) => b.addEventListener('click', () => {
      P.envId = b.getAttribute('data-penv');
      P.panels = []; P.selAcct = 0;
      renderToolPanorama();
    }));
    box.querySelectorAll('[data-pkey]').forEach((b) => b.addEventListener('click', () => {
      P.keyType = b.getAttribute('data-pkey');
      box.querySelectorAll('[data-pkey]').forEach((x) => x.classList.toggle('on', x === b));
    }));
    on('panoKey', 'change', () => { P.key = (($('panoKey') || {}).value || '').trim(); });
    on('panoKey', 'keydown', (ev) => { if (ev.key === 'Enter') run(); });
    on('panoGo', 'click', run);
    on('panoMx', 'click', () => { const m = $('panoMask'); if (m) m.classList.remove('on'); });
    on('panoMask', 'mousedown', (ev) => { if (ev.target === $('panoMask')) $('panoMask').classList.remove('on'); });
    const mb = $('panoMb');
    if (mb) mb.addEventListener('click', (ev) => {
      const b = ev.target.closest('[data-big]');
      if (!b) return;
      const parts = b.getAttribute('data-big').split('|');
      showBig(parts[0], Number(parts[1]));
    });
  };
})();

/* ---------- 工具④：交易 trace 查询（原「txn-trace」插件：交易流水分析） ---------- */
/* 一笔联机交易的运行过程：接入日志 → 步骤链 → 路由/配置 → 实现类源码 → 业务落账。
   后端：tool/trace（分析；库范围＝所选模块下的全部库，sourceRoots＝下面那一个「源码根目录」）/ tool/traceCfgGet·traceCfgSave
   （只用来存这一个目录）/ tool/traceReport（导出 HTML）。界面没有「配置」页签，也不再展示配置文件路径。
   环境、库、地址与口令全部来自 sqlcr「环境管理」，本工具不再有自己的连接配置。 */
const renderToolTrace = (function () {
  const P = {
    envId: '', moduleCode: '', key: '', keyType: 'auto', traceCode: true, envDbs: [],
    busy: false, a: null, res: null, tab: 'sum', cfg: null, cfgLoaded: false, sourceRoot: '',
  };
  const ROLE_CN = {
    'in-log': '接入层交易日志', 'run-log': '执行层步骤日志', 'in-sub': '接入层报文子表', 'run-sub': '执行层报文子表',
    'service-in': '服务接入配置', 'invoke-def': '服务调用配置', 'sw-route': '切换过渡路由配置', 'biz-log': '业务层落账日志',
  };
  const KTS = [['auto', '自动识别'], ['ttn', '交易跟踪号'], ['gbtn', '业务流水号']];
  const TABS = [['sum', '概要'], ['find', '结论'], ['tl', '时间线'], ['steps', '步骤链'], ['flow', '流程节点'],
                ['code', '代码'], ['biz', '落账'], ['cols', '记录列'], ['sql', 'SQL 证据']];

  const esc = (s) => String(s == null ? '' : s).replace(/[&<>"']/g, (m) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  const kv = (k, v, cls) => `<tr><th>${esc(k)}</th><td class="${cls || ''}">${v}</td></tr>`;
  const humanSize = (n) => (n >= 1024 ? (n / 1024).toFixed(1) + ' KB' : n + ' 字符');

  /* ---- 大字段（报文 JSON）：表格里只截一段，全文进弹窗 ---- */
  let blobs = [];
  function isLongVal(v) {
    if (v == null) return false;
    const s = String(v);
    return s.length > 100 || /[\n\r]/.test(s) || /^[[{]/.test(s.trim());
  }
  function valCell(v, name) {
    if (v == null || v === '') return '<span class="muted">—</span>';
    const s = String(v);
    if (!isLongVal(s)) return esc(s);
    let i = blobs.findIndex((b) => b.v === s);
    if (i < 0) i = blobs.push({ n: name || '', v: s }) - 1;
    return `<span class="clip" title="${esc(s.slice(0, 300))}">${esc(s.slice(0, 120))}…</span>
      <button type="button" class="btn tiny jt" data-tb="${i}">查看全文</button> <span class="muted small">${humanSize(s.length)}</span>`;
  }
  function prettyJson(s) {
    const t = String(s == null ? '' : s).trim();
    try { return JSON.stringify(JSON.parse(t), null, 2); } catch (e) { /* 不合法继续按结构整理 */ }
    let out = '', ind = 0, inStr = false, bs = false;
    for (const ch of t) {
      if (inStr) { out += ch; if (bs) bs = false; else if (ch === '\\') bs = true; else if (ch === '"') inStr = false; continue; }
      if (ch === '"') { inStr = true; out += ch; continue; }
      if (ch === '{' || ch === '[') { ind++; out += ch + '\n' + '  '.repeat(ind); continue; }
      if (ch === '}' || ch === ']') { ind = Math.max(0, ind - 1); out += '\n' + '  '.repeat(ind) + ch; continue; }
      if (ch === ',') { out += ',\n' + '  '.repeat(ind); continue; }
      if (ch === ':') { out += ': '; continue; }
      out += ch;
    }
    return out;
  }
  function parseTime(s) {
    if (!s) return 0;
    const m = String(s).match(/^(\d{14})/);
    if (m) return Number(m[1].slice(0, 8)) * 86400000 + Number(m[1].slice(8, 10)) * 3600000
      + Number(m[1].slice(10, 12)) * 60000 + Number(m[1].slice(12, 14)) * 1000;
    return 0;
  }

  /* ---------------- 报告各页（与原插件同一套口径） ---------------- */

  function secSummary(a) {
    const t = a.txn || {};
    const ok = !!t.succeeded;
    const failed = (a.steps || []).filter((s) => s.failed).length;
    const hero = `<div class="hero ${ok ? 'ok' : 'bad'}">
      <div><div class="lab">最终状态</div>
        <div class="st">status=${esc(t.status || '')} ${esc(t.statusText || '')}</div>
        <div class="sub2">global_txn_status=${esc(t.globalTxnStatus || '')} ${esc(t.globalTxnStatusText || '')}　·　${(a.steps || []).length} 步${failed ? `，<b>失败 ${failed} 步</b>` : ''}</div></div>
      <div class="sep"></div>
      <div><div class="lab">响应</div>
        <div class="resp">${esc(t.responseCode || '')} ${esc(t.responseInfo || '')}</div>
        <div class="sub2">${t.breakStep ? '首断点：' + esc(t.breakStep) : '无失败步骤'}</div></div>
      <div class="sep"></div>
      <div><div class="lab">核心业务留痕</div>
        <div class="st">${t.kapbRows > 0 ? esc(String(t.kapbRows)) + ' 行' : '0 行'}</div>
        <div class="sub2">${t.kapbRows > 0 ? '业务侧已落账' : (ok ? 'status=01 却无留痕 → 落账异常，要跟' : '交易已回滚，业务层不落账属预期')}</div></div>
    </div>`;
    return hero + `<div class="box"><table class="kv">
        ${kv('结论', `<span class="chip ${ok ? 'ok' : 'bad'}">${ok ? '正常结束' : '非正常结束'}</span> ${esc(t.verdict || '')}`)}
        ${kv('交易流水号', `<code>${esc(t.transTrackNo || '')}</code>`)}
        ${kv('业务流水号', `<code>${esc(t.globalBusinessTrackNo || '')}</code>`)}
        ${kv('交易码 / 服务', `${esc(t.transCode || '')}　<span class="muted">外部 ${esc(t.externalServiceCode || '')}｜内部 ${esc(t.internalServiceCode || '')}</span>`)}
        ${kv('系统 / 应用', `${esc(t.systemId || '')} / ${esc(t.applicationName || '')}`)}
        ${kv('实例', esc(t.instanceId || ''))}
        ${kv('分区 / 接收时间', `${esc(t.partitionDate || '')} / ${esc(t.transReceptionTime || '')}`)}
        ${kv('交易发生时间', `<code>${esc(t.txnTime || '')}</code> → <code>${esc(t.txnEndTime || '')}</code>　<span class="muted">该笔交易自己的时间，不是分析时间</span>`)}
        ${kv('交易名称 / 类型', `${esc(t.txnName || '')}　<span class="muted">核心 txn_code=${esc(t.txnCodeCore || '')}｜渠道 ${esc(t.thirdPartyTxnCode || '')}｜类别 ${esc(t.serviceCategory || '')}</span>`)}
        ${kv('事务模式', `${esc(t.txnMode || '')} ${esc(t.txnModeText || '')}　<span class="muted">失败策略 ${esc(t.confirmFailStrategy || '')}｜登记库 ${esc(t.registryDb || '')} id=${esc(t.registryId || '')}</span>`)}
        ${kv('耗时', (t.elapsedMs == null ? '-' : t.elapsedMs + ' ms') + `　<span class="muted">分析耗时 ${a.elapsedMs} ms</span>`)}
        ${kv('步骤', `${(a.steps || []).length} 步（失败 ${failed} 步）`)}
        ${kv('首断点', t.breakStep ? `<span class="bad">${esc(t.breakStep)}</span>` : '<span class="ok">无（步骤全部成功）</span>')}
        ${kv('核心业务留痕', t.kapbRows > 0 ? `<span class="ok">kapb_txn_log ${t.kapbRows} 行</span>`
          : `<span class="${t.succeeded ? 'bad' : 'muted'}">kapb_txn_log 0 行${t.succeeded ? '（status=01 却没留痕，需跟落账）' : '（已回滚，业务层不落账属预期）'}</span>`)}
        ${kv('目标', `${esc(a.connectionName || '')}　<span class="muted">${esc(a.target || '')}</span>`)}
        ${kv('扫描库', esc((a.databasesScanned || []).join('、')))}
      </table></div>
      ${a.warnings && a.warnings.length ? `<div class="errbox warn">${a.warnings.map(esc).join('<br/>')}</div>` : ''}`;
  }

  function secFindings(a) {
    if (!(a.findings || []).length) return '<div class="box muted">没有生成结论。</div>';
    return a.findings.map((f) => `<div class="f ${esc(f.level)}"><div class="t">${esc(f.title)}</div><div class="d">${esc(f.detail)}</div>
      ${(f.evidence || []).length ? `<ul>${f.evidence.map((e) => `<li>${esc(e)}</li>`).join('')}</ul>` : ''}</div>`).join('');
  }

  function secTimeline(a) {
    if (!(a.steps || []).length) return '<div class="box muted">没有步骤日志。</div>';
    const steps = a.steps;
    const times = steps.map((s) => parseTime(s.serviceAccessStartTime)).filter((x) => x > 0);
    const base = times.length ? Math.min.apply(null, times) : 0;
    const max = Math.max(1, Math.max.apply(null, steps.map((s) => s.elapsedMs || 0)));
    const rows = steps.map((s) => {
      const t = parseTime(s.serviceAccessStartTime);
      const off = t > 0 && base > 0 ? t - base : 0;
      const w = Math.round(((s.elapsedMs || 0) / max) * 250) + 3;
      return `<div class="row">
        <div class="no">${s.stepNo}</div><div class="off">+${off} ms</div>
        <div class="bar ${s.failed ? 'bad' : ''}" style="width:${w}px"></div>
        <div class="svc">${esc(s.serviceCode)} <span class="muted">→ ${esc(s.targetSystemId)}${s.targetApplication ? '/' + esc(s.targetApplication) : ''}${s.elapsedMs != null ? '　' + s.elapsedMs + ' ms' : ''}${s.failed ? `　<span class="bad">失败 ${esc(s.responseCode)} ${esc(s.responseInfo)}</span>` : ''}</span></div>
      </div>`;
    }).join('');
    return `<div class="box tl">${rows}</div><div class="muted small">条长按该步耗时等比缩放；+N ms 为相对本笔第一步的时间偏移（service_access_start_time）。</div>`;
  }

  function secSteps(a) {
    const rows = (a.steps || []).map((s) => `<tr data-step="${s.stepNo}" style="cursor:pointer">
      <td>${s.stepNo}</td>
      <td>${esc(s.serviceCode)}${s.config && s.config.functionDesc ? `<div class="muted small">${esc(s.config.functionDesc)}</div>` : ''}${s.routeCheck ? `<div class="warn small">${esc(s.routeCheck)}</div>` : ''}</td>
      <td>${esc(s.implId || '-')}${s.config ? `<div class="muted small">${esc(s.config.db)}</div>` : '<div class="muted small">本库无登记</div>'}</td>
      <td>${esc(s.config ? s.config.txnMode : '-')}<div class="muted small">${esc(s.config ? s.config.registerComLogMode : '-')}</div></td>
      <td>${esc(s.targetSystemId)}<div class="muted small">${esc(s.targetApplication || '')}</div></td>
      <td>${s.outbound == null ? '-' : (s.outbound ? '是' : '否')} / ${s.localInvokeFlag == null ? '-' : (s.localInvokeFlag ? '本地' : '远程')}</td>
      <td>${esc(s.branchTxnStatusText)}</td>
      <td>${s.elapsedMs == null ? '-' : s.elapsedMs}</td>
      <td class="${s.failed ? 'bad' : 'ok'}">${esc(s.responseCode)}<div class="muted small">${esc(s.responseInfo)}</div></td>
      <td>${valCell(s.busiAdditionalData || s.additionalData, 'busi_additional_data')}</td>
    </tr>`).join('');
    return `<div class="tablewrap"><table><thead><tr>
      <th>步骤</th><th>内部服务码</th><th>实现标识</th><th>事务/登记</th><th>目标系统</th><th>outbound/本地</th><th>分支事务</th><th>耗时</th><th>响应</th><th>附加信息</th>
      </tr></thead><tbody>${rows}</tbody></table></div>
      <div class="muted small">点任意一行看这一步的完整路由要素与配置。step_no 跳号属正常：method / case 节点不产生 run_log。<br>
      「附加信息」列是大字段（busi_additional_data / additional_data）—— 只显示开头一段，点「查看全文」看格式化后的全文。</div>`;
  }

  function secFlow(a) {
    const f = a.flow || {};
    if (!a.codeTrace) return `<div class="box muted">这次只查了数据，没解析代码流程。<div class="muted small">勾上「解析代码流程」再分析一次，就能看到 flowtrans 节点、实现类与源码行号。</div></div>`;
    if (!(f.nodes || []).length) return `<div class="box muted">未解析到流程文件：${esc(f.note || '（源码根目录里没有该交易码的 flowtrans.xml）')}</div>`;
    const nodes = f.nodes.map((n) => {
      const cls = n.status === 'executed-fail' ? 'fail' : n.status === 'executed-ok' ? 'ok' : 'mut';
      const title = n.kind === 'service' ? n.serviceName : (n.method || n.id);
      return `<div class="node ${cls}">
        <div class="k">#${n.seq} ${esc(n.kind)}${n.stepNo != null ? ' · step ' + esc(n.stepNos || n.stepNo) : ''}</div>
        <div class="id">${esc(n.id || title)}</div>
        <div>${esc(n.name || '')}</div>
        ${n.kind === 'service' ? `<div class="k">${esc(n.serviceName)}</div>` : ''}
        <div class="${n.status === 'executed-fail' ? 'bad' : n.status.indexOf('executed') === 0 ? 'ok' : 'muted'} small">${esc(n.statusText)}${n.responseCode ? ' · ' + esc(n.responseCode) + ' ' + esc(n.responseInfo) : ''}</div>
        ${n.condition ? `<div class="cond">条件：${esc(n.condition)}</div>` : ''}
      </div>`;
    }).join('');
    return `<div class="muted small" style="margin-bottom:6px">${esc(f.how || '')}　·　流程编号 <code>${esc(f.code || '')}</code>　·　<code>${esc(f.file || '')}</code>　·　${esc(f.note || '')}</div>
      <div class="flow">${nodes}</div>
      ${(f.candidates || []).length ? `<details><summary>同名的其它流程文件（${f.candidates.length}）</summary><ul>${f.candidates.map((c) => `<li><code>${esc(c)}</code></li>`).join('')}</ul></details>` : ''}`;
  }

  function secCode(a) {
    if (!a.codeTrace) return `<div class="box muted">这次只查了数据，没解析代码流程。<div class="muted small">勾上「解析代码流程」再分析一次，就能看到实现类、源码路径与行号。</div></div>`;
    if (!(a.code || []).length) return `<div class="box muted">没有定位到源码。${esc(a.sourceNote || '')}<div class="muted small">检查输入框里的「源码根目录」是否指到本机实际路径（Java 与 flowtrans.xml 都在它下面）。</div></div>`;
    const stepOf = {};
    (a.steps || []).forEach((s) => { stepOf[s.serviceCode] = s.stepNo; });
    const rows = a.code.map((c) => `<tr>
      <td>${stepOf[c.forService] == null ? '-' : stepOf[c.forService]}</td>
      <td>${esc(c.forService)}</td>
      <td>${esc(c.class)}${c.note ? `<div class="muted small">${esc(c.note)}</div>` : ''}</td>
      <td>${esc(c.kind)}</td>
      <td><code>${esc(c.path)}</code></td>
      <td>${c.line || '-'}</td>
      <td>${c.methodLine ? c.methodLine : '-'}<div class="muted small">${esc(c.methodNote || '')}</div></td>
    </tr>`).join('');
    return `<div class="muted small">${esc(a.sourceNote || '')}</div>
      <div class="tablewrap"><table><thead><tr><th>步骤</th><th>服务</th><th>实现类/接口</th><th>类型</th><th>文件</th><th>类定义行</th><th>服务方法行</th></tr></thead><tbody>${rows}</tbody></table></div>`;
  }

  function secBiz(a) {
    const t = a.txn || {};
    const m = a.bizMatch || {};
    const ok = !!t.succeeded;
    const rows = a.bizRows || [];
    const gbtn = t.globalBusinessTrackNo || '';
    let head;
    if (rows.length > 0)
      head = `<div class="notice ok"><div class="h">已落账：核心业务日志 ${rows.length} 行</div>
        <div class="kv2">业务层的“入账凭据”能查到这笔交易 —— 业务确实执行并提交了。</div></div>`;
    else if (ok)
      head = `<div class="notice bad"><div class="h">status=01（正常结束）却查不到核心业务日志 → 这才是要跟的落账异常</div>
        <div class="kv2">接入日志显示交易成功，但业务层没有留痕。先按下面「同一批交易的对照」核对“同交易码成功笔是否都不留痕”，再查业务组件是否真的调到了本模块的核心服务。</div></div>`;
    else
      head = `<div class="notice warn"><div class="h">查不到核心业务日志 —— 本笔已失败/回滚，业务层不留痕属预期</div>
        <div class="kv2">失败交易整体回滚，不会在 kapb_txn_log 留痕。<b>只查业务日志会“查不到这笔交易”</b>，排查必须回到 APS 的 <code>tb_online_in_log</code>（本次已查，见「步骤链」）。</div></div>`;

    const how = `<div class="box"><b>这张表是什么、怎么跟 APS 日志对齐</b>
      <div class="small" style="margin-top:4px">核心业务交易日志（<code>kapb_txn_log</code>）是<b>业务侧（核心）自己记的账</b>：一笔<b>已提交</b>的核心业务流水一行，主键 <code>lgl_pern_code + core_dt + core_rung_num</code>。APS 的联机日志（接入/步骤）与它靠<b>业务流水号</b>对齐：</div>
      <pre>tb_online_in_log.global_business_track_no = kapb_txn_log.rqst_rung_num（请求流水）
                                            = kapb_txn_log.glbl_rung_num（全局流水）
本笔业务流水号: ${esc(gbtn)}
交易码映射: APS ${esc(t.externalServiceCode || '')} ↔ 核心 txn_code ${esc(t.txnCodeCore || '')} ↔ 渠道 ${esc(t.thirdPartyTxnCode || '')}</pre>
      <div class="small muted">核心业务日志按模块库分片存放，所以查全业务要跨库；查询范围是所选模块下的全部库。</div></div>`;

    const detail = rows.length
      ? `<div class="box"><b>本笔留痕明细</b><div class="tablewrap"><table><thead><tr>
          <th>库</th><th>核心流水号<br><span class="muted small">core_rung_num</span></th><th>交易码<br><span class="muted small">txn_code</span></th><th>渠道</th><th>柜员 / 机构</th>
          <th>请求流水 / 全局流水<span class="muted small">（＝业务流水号）</span></th><th>账务标志</th><th>事务状态</th><th>金额</th></tr></thead><tbody>`
        + rows.slice(0, 20).map((b) => {
          const v = b.v || {};
          return `<tr class="ok"><td>${esc(b.db)}</td><td><code>${esc(v.core_rung_num || '')}</code></td><td>${esc(v.txn_code || '')}</td><td>${esc(v.chnl_code || '')}</td>
            <td>${esc(v.txn_tlr || '')} / ${esc(v.txn_org || '')}</td>
            <td><code>${esc(v.rqst_rung_num || '')}</code>${v.rqst_rung_num && v.rqst_rung_num !== gbtn ? ' <span class="warn small">与接入日志不一致</span>' : ''}
              <div class="muted small">${esc(v.glbl_rung_num || '')}</div></td>
            <td>${esc(v.acctg_class_flg || '')}</td><td>${esc(v.affr_ste || '')}</td><td>${esc(v.txn_amt || '')} ${esc(v.txn_ccy || '')}</td></tr>`;
        }).join('')
        + `</tbody></table></div></div>`
      : '';

    let stat = '';
    if (m.total > 0) {
      const rate = (n, d) => (d > 0 ? Math.round((n * 100) / d) + '%' : '-');
      stat = `<div class="box"><b>同一批交易的对照（验证“只有成功的交易才留痕”）</b>
        <div class="small">范围：分区 <code>${esc(m.partition || '')}</code>、交易码 <code>${esc(m.txnCode || '')}</code>，共 ${m.total} 笔 APS 接入记录，按业务流水号去核心业务日志里找留痕。</div>
        <div class="tablewrap"><table><thead><tr><th>APS 最终状态</th><th>APS 笔数</th><th>核心业务日志命中</th><th>命中率</th><th>说明</th></tr></thead><tbody>
        <tr><td class="bad">失败 / 已回滚</td><td>${m.fail}</td><td>${m.failMatched}</td><td>${rate(m.failMatched, m.fail)}</td>
          <td class="muted">${m.fail > 0 && m.failMatched === 0 ? '一笔不留痕 —— 回滚交易的预期表现' : (m.failMatched > 0 ? '有失败笔却留了痕，需要单独看这几笔' : '-')}</td></tr>
        <tr class="ok"><td>01 正常结束</td><td>${m.ok}</td><td>${m.okMatched}</td><td>${rate(m.okMatched, m.ok)}</td>
          <td class="muted">${m.ok > 0 && m.okMatched === m.ok ? '成功笔全部留痕，业务落账链路正常' : (m.okMatched === 0 && m.ok > 0 ? '成功笔也没有留痕 → 该交易码的业务组件可能根本没接核心落账服务' : '')}</td></tr>
        </tbody></table></div>
        <div class="small" style="margin-top:6px">${esc(m.note || '')}</div>
        <div class="small muted">结论口径：<b>成功 ⇒ 有留痕</b>；<b>失败/回滚 ⇒ 无留痕属正常</b>；成功却无留痕 = 落账异常；失败却有留痕 = 回滚不干净或补记。</div></div>`;
    }

    let sample = '';
    if (m.diff && m.diff.length) {
      sample = `<div class="box"><b>失败笔 vs 成功笔 逐项对照</b>
        <div class="small">对照笔（${esc(m.sampleKind === 'success' ? '成功笔' : '失败笔')}）<code>${esc(m.sampleTtn || '')}</code>　${esc(m.sampleTime || '')}${m.sampleElapsed ? '　耗时 ' + esc(m.sampleElapsed) : ''}${m.sampleSteps ? '　步骤 ' + m.sampleSteps + ' 个' : '　无步骤日志'}　核心留痕 ${m.sampleBiz ? '有' : '无'}</div>
        <div class="tablewrap"><table><thead><tr><th>对照项</th><th>失败笔</th><th>成功笔</th></tr></thead><tbody>`
        + m.diff.map((d) => `<tr class="${d.fail === d.ok ? '' : 'hl'}"><td>${esc(d.item)}</td><td class="${d.fail === d.ok ? '' : 'bad'}">${esc(d.fail)}</td><td class="${d.fail === d.ok ? '' : 'ok'}">${esc(d.ok)}</td></tr>`).join('')
        + `</tbody></table></div><div class="small muted">对照口径：${esc(m.outcomeNote || '')}。红色行＝两边不一致，差异就在这里。</div></div>`;
    }

    const sub = (a.subProbes || []).length
      ? `<div class="box"><b>报文子表登记情况</b>${(a.subProbes || []).map((p) => `<div class="small">${esc(p.db)}.${esc(p.table)}：${p.rows === 0 ? '<span class="muted">0 行（该服务的登记模式为 0/1，不记报文）</span>' : p.rows + ' 行'}</div>`).join('')}
        <div class="small muted">看不到报文时，只能靠步骤链 + 路由原文 + 服务登记推断根因。</div></div>`
      : '';

    return head + how + detail + stat + sample + sub;
  }

  function secCols(a) {
    if (!(a.tables || []).length) return '<div class="box muted">没有取到表定义。</div>';
    return a.tables.map((t) => `<details><summary>${esc(ROLE_CN[t.role] || t.role)} — <code>${esc(t.db)}.${esc(t.table)}</code>（${t.columns.length} 列）</summary>
      <div class="tablewrap"><table><thead><tr><th>列名</th><th>类型</th><th>含义</th><th>本交易取值</th></tr></thead><tbody>`
      + t.columns.map((c) => `<tr><td><code>${esc(c.name)}</code></td><td class="muted">${esc(c.type)}</td><td>${esc(c.comment)}</td><td>${valCell(c.value, c.name)}</td></tr>`).join('')
      + `</tbody></table></div></details>`).join('');
  }

  function secSql(a) {
    return `<div class="muted small">全部为参数化查询，SQL 文本里不含任何口令或个人数据值（共 ${(a.queries || []).length} 条）。</div>
      <div class="tablewrap"><table><thead><tr><th>库</th><th>行数</th><th>耗时</th><th>SQL</th></tr></thead><tbody>`
      + (a.queries || []).map((q) => `<tr><td>${esc(q.db)}</td><td>${q.rows}</td><td>${q.ms} ms</td><td><code>${esc(q.sql)}</code>${q.error ? `<div class="bad small">${esc(q.error)}</div>` : ''}</td></tr>`).join('')
      + `</tbody></table></div>`;
  }

  const SECTIONS = { sum: secSummary, find: secFindings, tl: secTimeline, steps: secSteps, flow: secFlow,
                     code: secCode, biz: secBiz, cols: secCols, sql: secSql };

  /* ---------------- 弹窗：大字段全文 / 单步详情 ---------------- */
  function showBlob(i) {
    const b = blobs[i];
    if (!b) return;
    const txt = prettyJson(b.v);
    let okJson = false;
    try { JSON.parse(String(b.v).trim()); okJson = true; } catch (e) { okJson = false; }
    dialog({
      title: (b.n ? b.n + ' — ' : '') + '完整内容', wide: true, cancelText: '关闭',
      text: `<div class="trace"><div class="muted small">共 ${String(b.v).length} 字符 · ${okJson ? '已按 JSON 格式化' : '不是完整 JSON（可能被截断），已按结构换行整理'}</div><pre>${esc(txt)}</pre></div>`,
    });
  }

  function showStep(no) {
    const a = P.a;
    if (!a) return;
    const s = (a.steps || []).find((x) => x.stepNo === no);
    if (!s) return;
    const code = (s.code || []).map((c) => `<li><code>${esc(c.path)}:${c.methodLine || c.line}</code>${c.methodNote ? '　' + esc(c.methodNote) : ''}</li>`).join('');
    const cfg = s.config ? `<table class="kv">
        ${kv('库 / 系统', esc(s.config.db) + ' / ' + esc(s.config.systemId))}
        ${kv('应用', esc(s.config.applicationName))}
        ${kv('实现标识', esc(s.config.implId))}
        ${kv('服务类别', esc(s.config.serviceCategory))}
        ${kv('业务类型', esc(s.config.businessServiceType))}
        ${kv('事务模式', esc(s.config.txnMode))}
        ${kv('登记模式', esc(s.config.registerComLogMode))}
        ${kv('超时', esc(s.config.timeout))}
        ${kv('说明', esc(s.config.functionDesc))}
      </table>` : '<div class="muted small">本步骤在扫描范围内没有服务登记行（多为业务组件注入的服务）。</div>';
    dialog({
      title: `第 ${s.stepNo} 步 · ${s.serviceCode}`, wide: true, cancelText: '关闭',
      text: `<div class="trace"><table class="kv">
        ${kv('目标系统 / 应用', esc(s.targetSystemId) + ' / ' + esc(s.targetApplication))}
        ${kv('分支事务', esc(s.branchTxnStatusText))}
        ${kv('响应', `${esc(s.responseCode)} ${esc(s.responseInfo)}`)}
        ${kv('耗时 / 起始', (s.elapsedMs == null ? '-' : s.elapsedMs + ' ms') + ' / ' + esc(s.serviceAccessStartTime))}
        ${kv('outbound / 本地', `${s.outbound} / ${s.localInvokeFlag}`)}
        ${kv('路由要素键', esc(s.routeKey))}
        ${kv('分片 / 客户号', esc(s.shardId || '-') + ' / ' + esc(s.custNo || '-'))}
        ${kv('服务调用序号', esc(s.serviceCallSeqNo))}
        ${kv('路由核对', s.routeCheck ? `<span class="warn">${esc(s.routeCheck)}</span>` : '—')}
      </table>
      <h5>服务登记</h5>${cfg}
      ${code ? `<h5>代码位置</h5><ul style="margin:0 0 0 17px">${code}</ul>` : ''}
      ${s.busiAdditionalData ? `<h5>busi_additional_data</h5><pre>${esc(prettyJson(s.busiAdditionalData))}</pre>` : ''}
      ${s.routeRaw ? `<h5>route_mapping_element_info</h5><pre>${esc(prettyJson(s.routeRaw))}</pre>` : ''}
      ${s.additionalData ? `<h5>additional_data</h5><pre>${esc(prettyJson(s.additionalData))}</pre>` : ''}</div>`,
    });
  }

  /* ---------------- 结果区 ---------------- */
  function notice(a, r) {
    const t = (a && a.txn) || {};
    const found = !!(a && a.found);
    const dbs = (a && a.databasesScanned) || r.databases || [];
    const failed = ((a && a.steps) || []).filter((s) => s.failed).length;
    const errs = r.errors || [];
    if (found) {
      const ok = !!t.succeeded;
      return `<div class="notice ${ok ? 'ok' : 'warn'}">
        <div class="h">${ok ? '✅ 已定位到这笔交易' : '⚠️ 已定位到这笔交易（非正常结束）'}</div>
        <div class="kv2">流水号 <code>${esc(a.transTrackNo || P.key)}</code>　交易 <code>${esc(t.txnCodeCore || t.transCode || '')}</code> ${esc(t.txnName || '')}　发生时间 <code>${esc(t.txnTime || '')}</code></div>
        <div class="kv2">最终状态 <b class="${ok ? 'ok' : 'bad'}">status=${esc(t.status || '')} ${esc(t.statusText || '')}</b>　全局 <b class="${ok ? 'ok' : 'bad'}">${esc(t.globalTxnStatusText || t.globalTxnStatus || '')}</b>　响应 <b class="${ok ? 'ok' : 'bad'}">${esc(t.responseCode || '')} ${esc(t.responseInfo || '')}</b></div>
        <div class="kv2">步骤 <b>${(a.steps || []).length}</b> 步${failed ? `（<b class="bad">失败 ${failed} 步</b>）` : ''}${t.breakStep ? `　首断点 <b class="bad">${esc(t.breakStep)}</b>` : ''}　核心业务留痕 ${t.kapbRows > 0 ? `<b class="ok">${t.kapbRows} 行</b>` : '<b class="muted">0 行</b>'}</div>
        <div class="kv2 muted small">查了 <b>${dbs.length}</b> 个库、${(a.queries || []).length} 次查询${r.elapsedMs != null ? `，耗时 ${r.elapsedMs} ms` : ''}：${esc(dbs.join('、'))}</div>
      </div>`;
    }
    if (!a) {
      return `<div class="notice bad">
        <div class="h">❌ 没能查成：<code>${esc(P.key)}</code></div>
        ${errs.length ? `<div class="kv2">${errs.map(esc).join('<br/>')}</div>` : `<div class="kv2">${esc(r.message || '该环境下没有可查询的目标')}</div>`}
        <div class="kv2"><b>按这个顺序排查：</b></div>
        <ul>
          <li>① <b>环境/目标</b>：这个环境的库是否都配了地址 + 账号 + 口令（「环境管理 → 库信息」）。</li>
          <li>② <b>网络</b>：本机的 DBX 能否连上该地址（环境测试 / 路由查询先试一条）。</li>
          <li>③ <b>模块</b>：本工具只查所选模块下的库；这笔交易可能落在别的模块，换个模块再试。</li>
        </ul>
      </div>`;
    }
    return `<div class="notice bad">
      <div class="h">❌ 没找到这笔交易：<code>${esc(P.key)}</code></div>
      <div class="kv2">已经用三种查法都试过：① 按交易跟踪号 <code>trans_track_no</code>　② 按业务流水号 <code>global_business_track_no</code>　③ 按后缀模糊匹配 <code>%${esc(P.key)}</code>。</div>
      <div class="kv2">查询范围：<b>${dbs.length} 个库</b>（${esc(dbs.join('、') || '无')}），共 ${(a.queries || []).length} 次查询；这些库里都没这笔流水号。</div>
      <div class="kv2"><b>按这个顺序排查：</b></div>
      <ul>
        <li>① <b>模块</b>（最常见）：只查了「${esc(P.moduleCode || '未选模块')}」模块下的这几个库。这笔交易可能落在别的模块 —— 换一个模块再试。</li>
        <li>② <b>环境</b>：当前是 <code>${esc((r.env || {}).code || '')}</code>。确认这笔是哪个环境的交易 —— 连错环境一定查不到。</li>
        <li>③ <b>流水号</b>：确认复制完整、没带空格和引号。交易跟踪号形如 <code>HEXIN20260805dept202504381786174603</code>；业务流水号形如 <code>dept202504381786174603</code>（两者都能查）。</li>
        <li>④ <b>时间/分区</b>：不按时间过滤，但环境做过分区清理的话库里可能已经没有这条记录。</li>
      </ul>
    </div>`;
  }

  function renderOut() {
    const out = $('traceOut');
    if (!out) return;
    const r = P.res || {};
    const a = P.a;
    const tabs = a ? `<div class="chiptabs">${TABS.map((x) => `<button type="button" data-ttab="${x[0]}" class="${P.tab === x[0] ? 'on' : ''}">${x[1]}</button>`).join('')}
        <span style="flex:1"></span>
        <button type="button" class="btn" id="traceExport">导出 HTML 报告</button></div>` : '';
    blobs = [];
    const fn = SECTIONS[P.tab] || secSummary;
    out.innerHTML = notice(a, r) + tabs + (a ? `<div id="traceBody">${fn(a)}</div>` : '');
    out.querySelectorAll('[data-ttab]').forEach((b) => b.addEventListener('click', () => {
      P.tab = b.getAttribute('data-ttab');
      renderOut();
    }));
    const body = $('traceBody');
    if (body) body.addEventListener('click', (ev) => {
      const jb = ev.target.closest('[data-tb]');
      if (jb) { showBlob(Number(jb.getAttribute('data-tb'))); return; }
      const tr = ev.target.closest('tr[data-step]');
      if (tr) showStep(Number(tr.getAttribute('data-step')));
    });
    const eb = $('traceExport');
    if (eb) eb.onclick = exportReport;
  }

  /* ---------------- 分析 / 导出 ---------------- */
  async function run() {
    if (P.busy) return;
    const om = $('traceMsg');
    const inp = $('traceKey');
    const key = ((inp && inp.value) || '').trim();
    if (!P.envId) { if (om) om.innerHTML = '<div class="warnbox">请先选一个环境</div>'; return; }
    if (!P.moduleCode) { if (om) om.innerHTML = '<div class="warnbox">请先选一个模块（库范围＝该模块下的全部库）</div>'; return; }
    if (!key) { if (om) om.innerHTML = '<div class="warnbox">请输入交易流水号（交易跟踪号或业务流水号）</div>'; return; }
    const dbs = modDbNames(P.moduleCode);
    if (!dbs.length) { if (om) om.innerHTML = '<div class="warnbox">该模块下没有启用中的库</div>'; return; }
    const srcEl = $('traceSrc');
    P.sourceRoot = ((srcEl && srcEl.value) || P.sourceRoot || '').trim();
    const chk = $('traceCodeChk');
    P.traceCode = chk ? !!chk.checked : P.traceCode;
    P.busy = true; P.key = key; P.a = null; P.res = null; P.tab = 'sum';
    const btn = $('traceGo');
    if (btn) { btn.disabled = true; btn.textContent = '分析中…'; }
    const out = $('traceOut');
    if (out) out.innerHTML = '';
    const env = (state.envs || []).find((e) => e.id === P.envId) || {};
    if (om) om.innerHTML = `<div class="note">环境 <b>${esc(env.code || '')}</b> · 正在按流水号还原这笔交易（接入日志 → 步骤链 → 配置 → 落账）…${P.traceCode ? '　首次解析代码要建源码索引，会慢一些' : ''}</div>`;
    try {
      const r = await call('tool/trace', {
        envId: P.envId, key, keyType: P.keyType, includeReport: false,
        dbs, traceCode: P.traceCode, sourceRoots: P.sourceRoot ? [P.sourceRoot] : [],
      }, 600000);
      P.res = r || {};
      P.a = (r && r.analysis) || null;
      if (om) {
        om.innerHTML = P.a
          ? `<div class="note">环境 <b>${esc((r.env || {}).code || env.code || '')}</b> · ${P.a.found ? '已定位到这笔交易' : '没找到这笔流水号'} · 查了 <b>${(r.targetsTried || []).length}</b> 个目标 · 耗时 <b>${r.elapsedMs || 0}</b> ms</div>`
          : '';
      }
      renderOut();
    } catch (e) {
      if (out) out.innerHTML = `<div class="errbox">分析失败：${esc(e.message)}</div>`;
      if (om) om.innerHTML = '';
    } finally {
      P.busy = false;
      const b2 = $('traceGo');
      if (b2) { b2.disabled = false; b2.textContent = '分析'; }
    }
  }

  async function exportReport() {
    const a = P.a;
    if (!a) return;
    const v = await dialog({
      title: '导出 HTML 报告', okText: '导出', cancelText: '取消',
      text: '<div class="muted small">留空＝保存到插件数据目录的 trace-reports/；也可以填绝对路径（.html）。导出的 HTML 能单独打开/转发/打印，不依赖插件。</div>',
      fields: [{ name: 'path', label: '保存到（可留空）' }],
    });
    if (!v) return;
    try {
      const r = await call('tool/traceReport', { analysis: a, path: v.path || '', withHtml: false }, 120000);
      dialog({
        title: '报告已生成', cancelText: '关闭',
        text: `<div>落盘位置：<code>${esc(r.written)}</code>（${Math.round((r.length || 0) / 1024)} KB）</div>
          <div class="muted small">双击这个 html 就能看，也能直接转发/打印。</div>`,
      });
    } catch (e) {
      dialog({ title: '导出失败', cancelText: '关闭', text: `<div>${esc(e.message)}</div>` });
    }
  }

  /* ---------------- 环境 → 模块 → 库（该模块下的库全部查，界面只读展示） ---------------- */
  function modCodes() {
    return [...new Set((P.envDbs || []).map((d) => d.moduleCode || ''))];
  }
  function modDbs(m) {
    return (P.envDbs || []).filter((d) => (d.moduleCode || '') === (m == null ? P.moduleCode : m));
  }
  function modDbNames(m) {
    return modDbs(m).map((d) => d.dbName);
  }
  async function loadEnvDbs() {
    P.envDbs = [];
    if (!P.envId) { P.moduleCode = ''; return; }
    try {
      const r = await call('env/dbs', { envId: P.envId, onlyEnabled: true }, 60000);
      P.envDbs = (r.dbs || []).filter((d) => d.enabled !== false);
    } catch (e) { P.envDbs = []; }
    const mods = modCodes();
    if (mods.indexOf(P.moduleCode) < 0) P.moduleCode = mods.length === 1 ? mods[0] : (mods[0] || '');
  }

  /* 源码根目录：界面上只有这一个输入框；存/查都以 sourceRoots:[该目录] 传给后端（不再展示配置文件路径） */
  async function loadSourceRoot() {
    if (P.cfgLoaded) return;
    P.cfgLoaded = true;
    try {
      const r = await call('tool/traceCfgGet', {}, 60000);
      P.cfg = r.settings || {};
      P.sourceRoot = ((P.cfg.sourceRoots || [])[0] || '');
    } catch (e) { P.cfg = P.cfg || {}; }
  }
  async function saveSourceRoot() {
    const el = $('traceSrc');
    const dir = ((el && el.value) || '').trim();
    P.sourceRoot = dir;
    const note = $('traceSrcNote');
    if (note) note.innerHTML = '<span class="muted">保存中…</span>';
    try {
      const settings = Object.assign({}, P.cfg || {}, { sourceRoots: dir ? [dir] : [] });
      const r = await call('tool/traceCfgSave', { json: JSON.stringify(settings) }, 60000);
      P.cfg = r.settings || settings;
      P.sourceRoot = ((P.cfg.sourceRoots || [])[0] || '');
      if (note) note.innerHTML = '<span class="ok">已保存</span>';
    } catch (e) {
      if (note) note.innerHTML = `<span class="bad">保存失败：${esc(e.message)}</span>`;
    }
  }

  /* ---------------- 页面 ---------------- */
  return async function renderToolTrace() {
    const box = $('toolBody');
    if (!box) return;
    const envs = state.envs || [];
    const cur = envs.some((e) => e.id === P.envId) ? P.envId : ((envs[0] || {}).id || '');
    if (cur !== P.envId) { P.envId = cur; P.a = null; P.res = null; P.envDbs = []; P.moduleCode = ''; }
    await loadSourceRoot();
    if (P.envId && !P.envDbs.length) await loadEnvDbs();

    const cards = envs.map((e) => `<button type="button" class="envcard${cur === e.id ? ' on' : ''}" data-tenv="${esc(e.id)}">
        <span class="code">${esc(e.code)}</span><span class="name">${esc(e.name || '')}</span>
        <span class="meta">${e.dbCount || 0} 个库</span></button>`).join('');
    const mods = modCodes();
    const modChips = mods.length
      ? mods.map((m) => {
          const list = modDbs(m);
          const mn = (list[0] || {}).moduleName || m;
          return `<button type="button" class="fchip${P.moduleCode === m ? ' on' : ''}" data-tmod="${esc(m)}">${esc(m || '未分组')}${mn && mn !== m ? '（' + esc(mn) + '）' : ''}<span class="lvuse">${list.length} 库</span></button>`;
        }).join('')
      : '<span class="hint">该环境没有启用中的库，请先到「环境管理 → 库信息」配置</span>';
    const mDbs = modDbs(P.moduleCode);
    const dbChips = mDbs.length
      ? mDbs.map((d) => `<span class="fchip on" style="cursor:default" title="该模块下的库，自动全部查询">${esc(d.dbName)}${d.shard ? ' · 分片' + esc(String(d.shard)) : ''}</span>`).join('')
      : `<span class="hint">${P.moduleCode ? '该模块下没有库' : '选上面一个模块，这里会列出它下面的全部库（只读）'}</span>`;
    box.innerHTML = `
      <div class="trace" id="traceRoot">
        <h3 class="pagehead">${ICON.modules}<span>交易trace 查询</span>
          <span class="hint">按流水号还原一笔联机交易的运行过程：接入日志 → 步骤链 → 服务配置 → 代码 → 落账</span></h3>
        <label class="field"><span>① 环境（目标地址/账号/口令取自「环境管理」）</span></label>
        <div class="envgrid" id="traceEnvGrid">${cards || '<span class="hint">还没有环境，请先到「环境管理」配置</span>'}</div>
        <label class="field" style="margin-top:10px"><span>② 模块（该模块下的库全部查询，不用逐个勾）</span></label>
        <div class="filtrow" id="traceModRow">${modChips}</div>
        <div class="filtrow" id="traceDbRow"><span class="lab">库</span>${dbChips}</div>
        <div class="searchbar" style="margin-top:10px">
          <input id="traceKey" type="text" placeholder="交易流水号：交易跟踪号 或 业务流水号" value="${esc(P.key)}" style="min-width:320px;max-width:none" />
          ${KTS.map((x) => `<button type="button" class="fchip${P.keyType === x[0] ? ' on' : ''}" data-tkt="${x[0]}">${x[1]}</button>`).join('')}
          <label class="inline"><input type="checkbox" id="traceCodeChk"${P.traceCode ? ' checked' : ''} style="width:auto" /> 解析代码流程</label>
          <button class="btn primary" id="traceGo">分析</button>
        </div>
        <div class="filtrow" style="margin-top:8px">
          <span class="lab">源码根目录</span>
          <input id="traceSrc" type="text" value="${esc(P.sourceRoot || '')}" placeholder="留空＝只查数据，不解析代码（例：D:/600-code/demo_niss）" style="min-width:340px;max-width:none" />
          <button type="button" class="btn small" id="traceSrcSave">保存</button>
          <span class="hint" id="traceSrcNote">代码/流程解析用（Java 与 flowtrans.xml）</span>
        </div>
        <div class="hint">一笔交易通常只落在一个分片里；多个分片会逐个查、找到即停。查不到的流水号返回空结果，不报错。</div>
        <div id="traceMsg"></div>
        <div id="traceOut"></div>
      </div>`;

    box.querySelectorAll('[data-tenv]').forEach((b) => b.addEventListener('click', async () => {
      P.envId = b.getAttribute('data-tenv');
      P.a = null; P.res = null; P.envDbs = []; P.moduleCode = '';
      await renderToolTrace();
    }));
    box.querySelectorAll('[data-tmod]').forEach((b) => b.addEventListener('click', () => {
      P.moduleCode = b.getAttribute('data-tmod');
      P.a = null; P.res = null;
      renderToolTrace();
    }));
    box.querySelectorAll('[data-tkt]').forEach((b) => b.addEventListener('click', () => {
      P.keyType = b.getAttribute('data-tkt');
      box.querySelectorAll('[data-tkt]').forEach((x) => x.classList.toggle('on', x === b));
    }));
    on('traceKey', 'change', () => { const el = $('traceKey'); if (el) P.key = (el.value || '').trim(); });
    on('traceKey', 'keydown', (ev) => { if (ev.key === 'Enter') run(); });
    on('traceSrc', 'change', () => { const el = $('traceSrc'); if (el) P.sourceRoot = (el.value || '').trim(); });
    on('traceGo', 'click', run);
    on('traceSrcSave', 'click', saveSourceRoot);
    if (P.a) renderOut();
  };
})();

/* ================= 流程申请配置（管理员） ================= */
/* 一条流程 = 名称 + 对应模块 + 有执行顺序的环境清单；按流程申请时直接铺成一条链路。 */
async function renderPipelines(editId) {
  const res = await call('pipeline/list', { all: true }, 60000);
  state.pipes = res.pipelines || [];
  const cur = state.pipes.find((p) => p.id === editId) || null;
  const plEnv = state.plEnv || '';            // 基准环境（用于取模块）
  const chain = state.plEnvIds || (cur ? cur.envIds.slice() : []);
  state.plEnvIds = chain;
  const envCards = state.envs.map((e) => `<button type="button" class="envcard${plEnv === e.id ? ' on' : ''}" data-plenv="${esc(e.id)}">
      <span class="code">${esc(e.code)}</span><span class="name">${esc(e.name || '')}</span></button>`).join('');
  const chainCards = state.envs.map((e) => {
    const pos = chain.indexOf(e.id);
    return `<button type="button" class="envcard${pos >= 0 ? ' on' : ''}" data-plchain="${esc(e.id)}">
      <span class="code">${pos >= 0 ? `<span class="ord">${pos + 1}</span>` : ''}${esc(e.code)}</span><span class="name">${esc(e.name || '')}</span></button>`;
  }).join('');
  const modules = (state.plEnvDbs || []);
  const plMods = state.plModules || (state.plModule ? [state.plModule] : []);
  const modChips = [...new Set(modules.map((d) => d.moduleCode))].map((mc) => {
    const mn = (modules.find((d) => d.moduleCode === mc) || {}).moduleName || mc;
    return `<button type="button" class="fchip${plMods.indexOf(mc) >= 0 ? ' on' : ''}" data-plmod="${esc(mc)}" data-plmodname="${esc(mn)}">${esc(mc)}${mn && mn !== mc ? '（' + esc(mn) + '）' : ''}</button>`;
  }).join('') || '<span class="hint">先选上面的基准环境</span>';
  $('view').innerHTML = `
    <div class="panel-head"><h3 class="pagehead">${ICON.pipe}<span>流程申请配置</span></h3>
      <span class="hint">一条流程 = 名称 + 对应模块 + 有执行顺序的环境清单；申请人按流程提交时不用再逐个点环境</span></div>
    <div class="panel">
      <div class="grid2">
        <label class="field"><span>流程名称</span><input id="plName" type="text" value="${esc(cur ? cur.name : '')}" placeholder="例如：存款模块 标准上线流程" /></label>
        <label class="field"><span>备注（可空）</span><input id="plRemark" type="text" value="${esc(cur ? cur.remark || '' : '')}" /></label>
      </div>
      <div class="grid2">
        <label class="field"><span>排序（小的在前；「流程批量申请」按它排）</span>
          <input id="plSort" type="number" min="0" step="10" value="${esc(String(cur ? (cur.sortNo ?? 100) : 100))}" /></label>
        <div></div>
      </div>
      <label class="field"><span>① 基准环境（用它下面的模块清单）</span></label>
      <div class="envgrid" id="plEnvGrid">${envCards}</div>
      <label class="field"><span>② 流程对应的模块</span></label>
      <div class="filtrow" id="plModRow">${modChips}</div>
      <label class="field"><span>③ 执行环境顺序（按顺序点选；点第 N 下加入第 N 步，再点取消）</span></label>
      <div class="envgrid" id="plChainGrid">${chainCards}</div>
      <div class="chainline" id="plChainHint">${chain.length ? chain.map((id) => ((state.envs.find((e) => e.id === id) || {}).code || '?')).map(esc).join(' → ') : '还没有选执行环境'}</div>
      <div class="row-actions">
        <button class="btn primary" id="plSave">保存流程</button>
        <button class="btn" id="plReset">清空重填</button>
        ${cur ? `<button class="btn danger" id="plDel">删除该流程</button>` : ''}
        <span class="hint">保存后，申请人在「按流程申请」里选这条流程即可</span>
      </div>
      <div id="plOut"></div>
    </div>
    <div class="panel"><h3 class="pagehead">${ICON.pipe}<span>已配置的流程（${state.pipes.length}）</span></h3>
      <table class="compact"><thead><tr><th>排序</th><th>名称</th><th>模块</th><th>执行环境顺序</th><th>创建时间</th><th></th></tr></thead><tbody>
      ${state.pipes.map((p) => `<tr class="clickable" data-pid="${esc(p.id)}">
        <td class="mono">${esc(String(p.sortNo ?? 100))}</td>
        <td>${esc(p.name)}${p.enabled ? '' : ' <span class="badge cancelled">停用</span>'}${p.remark ? `<div class="hint">${esc(p.remark)}</div>` : ''}</td>
        <td class="mono">${esc(p.moduleCode)}${p.moduleName ? `<div class="hint">${esc(p.moduleName)}</div>` : ''}</td>
        <td class="mono">${esc((p.envChain || []).join(' → '))}</td>
        <td class="hint">${esc(p.createdAt)}</td>
        <td class="actions-cell"><button class="btn ghost small" data-pedit="${esc(p.id)}">编辑</button></td></tr>`).join('')
        || '<tr><td colspan="6" class="hint">还没有流程配置：填名称 → 选基准环境和模块 → 按顺序点环境 → 保存</td></tr>'}
      </tbody></table></div>`;
  const loadPlDbs = async (envId) => {
    if (!envId) { state.plEnvDbs = []; return; }
    try { state.plEnvDbs = (await call('env/dbs', { envId, onlyEnabled: true }, 60000)).dbs || []; }
    catch (e) { state.plEnvDbs = []; setStatus('读取模块失败：' + e.message, 'err'); }
  };
  $('view').querySelectorAll('[data-plenv]').forEach((b) => b.addEventListener('click', async () => {
    state.plEnv = b.getAttribute('data-plenv'); state.plModule = '';
    await loadPlDbs(state.plEnv); renderPipelines(editId);
  }));
  $('view').querySelectorAll('[data-plmod]').forEach((b) => b.addEventListener('click', () => {
    const mc = b.getAttribute('data-plmod');
    state.plModules = state.plModules || [];
    const k = state.plModules.indexOf(mc);
    if (k >= 0) state.plModules.splice(k, 1); else state.plModules.push(mc);
    state.plModule = state.plModules[0] || '';
    state.plModuleName = b.getAttribute('data-plmodname') || mc;
    renderPipelines(editId);
  }));
  $('view').querySelectorAll('[data-plchain]').forEach((b) => b.addEventListener('click', () => {
    const id = b.getAttribute('data-plchain'); const i = state.plEnvIds.indexOf(id);
    if (i >= 0) state.plEnvIds.splice(i, 1); else state.plEnvIds.push(id);
    renderPipelines(editId);
  }));
  on('plReset', 'click', () => { state.plEnv = ''; state.plModule = ''; state.plEnvIds = []; state.plEnvDbs = []; renderPipelines(); });
  on('plSave', 'click', async () => {
    const name = ($('plName') || {}).value || '';
    if (!name.trim()) return setStatus('流程名称不能为空', 'err');
    if (!(state.plModules || []).length) return setStatus('请选择流程对应的模块（可多选）', 'err');
    if (!state.plEnvIds.length) return setStatus('请按执行顺序选择环境', 'err');
    try {
      setStatus('保存中…');
      const sortNo = parseInt((($('plSort') || {}).value) || '100', 10);
      await call('pipeline/save', { id: cur ? cur.id : '', name: name.trim(), moduleCode: state.plModules[0],
        moduleCodes: state.plModules, moduleName: state.plModuleName || '', envIds: state.plEnvIds, enabled: true,
        sortNo: isNaN(sortNo) ? 100 : sortNo,
        remark: ($('plRemark') || {}).value || '' }, 60000);
      setStatus('已保存流程：' + name.trim(), 'ok');
      state.plEnvIds = []; state.plModule = '';
      await renderPipelines();
    } catch (e) { setStatus('保存失败：' + e.message, 'err'); }
  });
  on('plDel', 'click', async () => {
    if (!cur) return;
    if (!(await askReason('删除流程', '删除后不影响已经提交的单据；确认删除「' + cur.name + '」？', '删除'))) return;
    try { await call('pipeline/delete', { id: cur.id }, 60000); setStatus('已删除', 'ok'); state.plEnvIds = []; await renderPipelines(); }
    catch (e) { setStatus('删除失败：' + e.message, 'err'); }
  });
  $('view').querySelectorAll('[data-pedit]').forEach((b) => b.addEventListener('click', (ev) => {
    ev.stopPropagation();
    const p = state.pipes.find((x) => x.id === b.getAttribute('data-pedit'));
    state.plEnvIds = (p.envIds || []).slice(); state.plModules = (p.moduleCodes || [p.moduleCode]).slice();
    state.plModule = state.plModules[0] || ''; state.plModuleName = p.moduleName;
    const first = (p.envIds || [])[0] || '';
    state.plEnv = first;
    (async () => { await loadPlDbs(first); await renderPipelines(p.id); })();
  }));
  $('view').querySelectorAll('tr[data-pid]').forEach((tr) => tr.addEventListener('click', () => {
    const p = state.pipes.find((x) => x.id === tr.getAttribute('data-pid'));
    state.plEnvIds = (p.envIds || []).slice(); state.plModule = p.moduleCode; state.plModuleName = p.moduleName;
    const first = (p.envIds || [])[0] || ''; state.plEnv = first;
    (async () => { await loadPlDbs(first); await renderPipelines(p.id); })();
  }));
}

/* ================= 按流程申请（申请人） ================= */
async function renderPipelineApply() {
  const res = await call('pipeline/list', {}, 60000);
  const list = res.pipelines || [];
  $('view').innerHTML = `
    <div class="panel-head"><h3 class="pagehead">${ICON.pipeApply}<span>流程批量申请</span></h3>
      <span class="hint">选一条流程 → 环境顺序和模块都由流程定死（不能改）→ 只写 SQL + 检核 + 提交</span></div>
    ${list.length ? '' : `<div class="warnbox">还没有可用的流程，请管理员先在「流程配置」里建一条。</div>`}
    <div class="envgrid" id="paGrid">${list.map((p) => `
      <button type="button" class="envcard" data-pa="${esc(p.id)}">
        <span class="code">${esc(p.name)}</span>
        <span class="name">模块 ${esc(p.moduleCode)}${p.moduleName ? '（' + esc(p.moduleName) + '）' : ''}</span>
        <span class="name mono">${esc((p.envChain || []).join(' → '))}</span>
      </button>`).join('')}</div>`;
  $('view').querySelectorAll('[data-pa]').forEach((b) => b.addEventListener('click', () => {
    const p = list.find((x) => x.id === b.getAttribute('data-pa'));
    if (!p) return;
    renderRolloutNew({ name: p.name, envIds: (p.envIds || []).slice(), moduleCode: p.moduleCode,
                       moduleName: p.moduleName, moduleCodes: (p.moduleCodes || [p.moduleCode]).filter((x) => x) });
  }));
}

async function openRollout(id) {
  state.detailFromTab = state.tab;
  state.detailFromRollout = '';
  $('view').innerHTML = '<div class="muted small">加载中…</div>';
  try {
    state.rolloutDetail = await call('rollout/get', { id }, 60000);
    renderRolloutDetail();
  } catch (e) {
    $('view').innerHTML = `<div class="errbox">加载失败：${esc(e.message)}</div>`;
  }
}

function renderRolloutDetail() {
  const d = state.rolloutDetail;
  const ro = d.rollout;
  const rows = (d.children || []).map((c) => {
    const r = c.r;
    return `<tr>
      <td class="mono nw">${r.rolloutSeq}</td>
      <td class="nw">${esc(r.envCode)}${r.moduleCode ? '<div class="hint">' + esc(r.moduleCode) + '</div>' : ''}</td>
      <td class="mono nw" title="${esc(r.dbName)}">${esc(r.dbName)}</td>
      <td class="mono nw">${esc(r.reqNo)}</td>
      <td class="nw"><span class="badge ${esc(r.status)}">${esc(STATUS_CN[r.status] || r.status)}</span> <span class="hint">${r.approvals}/${c.requiredApprovals} 票</span></td>
      <td class="hint">${esc(c.blockedBy || '')}</td>
      <td class="hint nw">${esc(c.execByLabel || c.execBy || '')}${c.execAt ? ' ' + esc((c.execAt || '').slice(0, 16)) : ''}${c.execResult ? '<div class="small" style="white-space:normal">' + esc(c.execResult) + '</div>' : ''}</td>
      <td class="nw"><button class="btn pill small" data-child="${esc(r.id)}">打开申请单</button>
          ${d.isAdmin && r.status !== 'executed' && r.status !== 'cancelled' ? `<button class="btn pill small danger" data-skip="${esc(r.id)}">跳过本环</button>` : ''}</td>
    </tr>`;
  }).join('');
  $('view').innerHTML = `
    <div class="panel">
      <div class="split">
        <button class="btn small" id="roBack">← 返回</button>
        <b class="mono">${esc(ro.rolloutNo)}</b>
        ${rolloutBadge(ro.status)}
        <span class="chip info">${esc(d.analysis.changeType)} / 风险 ${esc(RISK_CN[d.analysis.risk] || d.analysis.risk)}</span>
        <span class="chip">${d.analysis.statementCount} 条语句 × ${ro.childCount} 环境</span>
        <span class="chip">申请人 ${esc(ro.applicantLabel || ro.applicant)}</span>
        <span class="spacer"></span>
        ${d.canAbort ? '<button class="btn danger small" id="roAbort">撤回整条链</button>' : ''}
      </div>
      <div><b>${esc(ro.title)}</b></div>
      <div class="hint">链路进度：${esc(ro.progress)}　·　后序环境必须等前序环境执行成功；某环若已人工验证，管理员可「跳过本环」。</div>
      <div class="hint">SQL 脚本（sha256 ${esc((d.sqlHash || '').slice(0, 12))}…，各环境子单共用同一份，内容被哈希锁定）</div>
      <pre class="sql">${esc(d.sqlText)}</pre>
      ${d.rollbackSql ? `<div><b>回滚 / 应对</b></div><pre class="sql">${esc(d.rollbackSql)}</pre>` : ''}
    </div>
    <div class="panel" style="margin-top:12px"><h3>各环境环节</h3>
      <table><thead><tr><th>环</th><th>环境 / 模块</th><th>目标库</th><th>申请单</th><th>状态</th><th>阻塞/说明</th><th>执行</th><th>操作</th></tr></thead>
      <tbody>${rows || '<tr><td colspan="8" class="hint">无子单</td></tr>'}</tbody></table>
    </div>
    <div class="panel" style="margin-top:12px"><h3>流转记录</h3>
      <table><thead><tr><th>时间</th><th>操作人</th><th>动作</th><th>说明</th></tr></thead><tbody>
      ${actionRowsHtml(d.actions)}
      </tbody></table>
    </div>`;
  on('roBack', 'click', () => openTab(state.detailFromTab || 'rollouts'));
  const ab = $('roAbort');
  if (ab) ab.addEventListener('click', async () => {
    const c = await askReason('撤回整条链', '撤回原因（未完成的环节会被取消，已执行的不动）', '撤回');
    if (c === null) return;
    try {
      setStatus('撤回批量申请…');
      await call('rollout/abort', { id: ro.id, comment: c }, 120000);
      setStatus('已撤回整条链', 'ok');
      await openRollout(ro.id);
    } catch (e) { setStatus('撤回失败：' + e.message, 'err'); }
  });
  $('view').querySelectorAll('[data-child]').forEach((b) => b.addEventListener('click', () => {
    // 这里在 renderRolloutDetail() 里，函数没有 id 参数 —— 原来写 id 会 ReferenceError
    const rid = (state.rolloutDetail && state.rolloutDetail.rollout && state.rolloutDetail.rollout.id) || '';
    openDetail(b.getAttribute('data-child'), { fromRollout: rid });   // 返回时回到这条链路
  }));
  $('view').querySelectorAll('[data-skip]').forEach((b) => b.addEventListener('click', async () => {
    const c = await askReason('管理员跳过该环节', '跳过原因（必填，会记入流转与审计）', '跳过');
    if (c === null) return;
    try {
      setStatus('跳过该环节…');
      await call('rollout/skip', { requestId: b.getAttribute('data-skip'), comment: c }, 60000);
      setStatus('已跳过该环节', 'ok');
      await openRollout(ro.id);
    } catch (e) { setStatus('跳过失败：' + e.message, 'err'); }
  }));
}

/* ================= 环境管理 ================= */
async function renderEnvAdmin() {
  await loadEnvs();
  await loadConnections();
  // 选中项必须真实存在（新增/删除环境后 state.adminEnv 可能指向已删的环境，导致高亮和 ③ 对不上）
  if (!state.allEnvs.some((e) => e.id === state.adminEnv)) state.adminEnv = state.allEnvs[0] ? state.allEnvs[0].id : '';
  const rows = state.allEnvs.map((e) => `<tr class="clickable${state.adminEnv === e.id ? ' sel' : ''}" data-pick="${esc(e.id)}">
      <td class="mono">${esc(e.code)}</td><td>${esc(e.name)}</td><td>${esc(e.level || '')}</td>
      <td>${e.connHost ? esc(e.connHost) + ':' + (e.connPort || 3306) + '<div class="hint">' + esc(e.connUser || '') + (e.connName ? ' · 旧连接名 ' + esc(e.connName) : '') + '</div>'
        : '<span class="chip">各模块库单独配置</span><div class="hint">环境不设默认目标</div>'}</td>
      <td>${e.flowName ? esc(e.flowName) : '<span class="chip">免审批</span>'}<div class="hint">${e.flowName ? e.requiredApprovals + ' 票' : '提交即通过'}</div></td>
      <td>${e.executorRequired ? '必须' : '可选'}</td>
      <td>${e.allowDdl ? 'DDL' : '-'} / ${e.allowDml ? 'DML' : '-'}</td>
      <td>${e.dbCount || 0} 个<div class="hint">${esc(e.modules || '')}</div></td>
      <td>${e.hasConnPwd ? '<span class="chip ok">已存·跨机可执行</span>' : '<span class="chip">本机解析</span>'}</td>
      <td>${e.enabled ? '<span class="chip ok">启用</span>' : '<span class="chip">停用</span>'}</td>
      <td class="actions-cell"><button class="btn ghost small" data-edit="${esc(e.id)}">编辑</button>
          <button class="btn ghost small" data-copy="${esc(e.id)}">复制</button>
          <button class="btn ghost small" data-dbs="${esc(e.id)}">管库</button>
          <button class="btn ghost small" data-test="${esc(e.code)}">测试</button>
          <button class="btn ghost small danger" data-del="${esc(e.id)}">删除/停用</button></td>
    </tr>`).join('');
  const connOpts = state.connections.map((c) => `<option value="${esc(c.name)}">`).join('');
  const picked = state.allEnvs.find((e) => e.id === state.adminEnv) || state.allEnvs[0];
  $('view').innerHTML = `
    <div class="panel-head" style="margin-bottom:8px">
      <h3 class="pagehead">${ICON.env}<span>环境管理</span></h3>
      <span class="hint">环境 = 审批与安全策略 + 可选默认目标；一个环境可以有多个数据源（模块库），库在 ③ 维护。点「复制」可照搬一套环境</span></div>
    <div class="panel">
      <div class="panel-head"><h3>① 环境信息</h3>
        <span class="hint">点 ② 某一行 = 选中它，③ 就显示它的数据源；点「编辑」把记录填到本表单</span></div>

      <div class="sect"><h4>基本信息</h4>
        <div class="grid3">
          <label class="field"><span>环境编号</span><input id="eCode" type="text" spellcheck="false" /></label>
          <label class="field"><span>环境名称</span><input id="eName" type="text" placeholder="开发环境" /></label>
          <label class="field"><span>排序</span><input id="eSort" type="number" value="100" /></label>
        </div>
        <div class="field"><span>级别（点标签选择）</span>
          <div class="dbgrid" id="eLevelTags"></div>
        </div>
        <div class="field"><span>备注</span><input id="eRemark" type="text" /></div>
      </div>

      <div class="sect"><h4>执行目标（环境默认，可空）</h4>
        <div class="hint" style="margin-bottom:6px">填写没单独配的库会用继承。</div>
        <div class="grid2">
          <label class="field"><span>数据库地址（可空）</span><input id="eHost" type="text" spellcheck="false" /></label>
          <label class="field"><span>端口</span><input id="ePort" type="text" value="3306" spellcheck="false" /></label>
          <label class="field"><span>账号（可空）</span><input id="eUser" type="text" spellcheck="false" /></label>
          <label class="field"><span>密码（加密存储，可空）</span>
            <input id="ePwd" type="password" spellcheck="false" /></label>
          <label class="field"><span>旧配置连接名（仅兜底，可空）</span><input id="eConn" type="text" spellcheck="false" /></label>
        </div>
      </div>

      <div class="sect"><h4>审批与安全策略</h4>
        <div class="field"><span>审批流程（决定「谁审批、谁执行、几票通过」；不选=免审批）</span>
          <div class="dbgrid" id="eFlowTags"></div>
          <div class="hint" id="eFlowHint"></div>
        </div>
        <div class="grid2">
          <label class="field"><span>禁止关键字（分号分隔，命中即拒绝）</span><input id="eForbid" type="text" spellcheck="false" /></label>
          <div class="field"><span>开关</span>
            <div class="split">
              <label class="inline"><input type="checkbox" id="eExecReq" checked /> 必须由「执行人」执行</label>
              <label class="inline"><input type="checkbox" id="eDdl" checked /> 允许 DDL</label>
              <label class="inline"><input type="checkbox" id="eDml" checked /> 允许 DML</label>
              <label class="inline"><input type="checkbox" id="eEn" checked /> 启用</label>
            </div>
          </div>
        </div>
      </div>

      <div class="row-actions">
        <button class="btn primary" id="eSave">保存环境信息</button>
        <span class="hint" id="eHint">点 ② 列表里的「编辑」可修改已有环境。</span>
      </div>
    </div>

    <div class="panel" style="margin-top:12px">
      <div class="panel-head"><h3>② 环境列表</h3><span class="hint">点一行 = 选中，下面 ③ 就显示它的数据库</span></div>
      <table class="compact"><thead><tr><th>code</th><th>名称</th><th>级别</th><th>执行目标</th><th>审批流程</th><th>执行人</th><th>策略</th><th>库/模块</th><th>密码</th><th>状态</th><th>操作</th></tr></thead>
      <tbody>${rows || '<tr><td colspan="11" class="hint">还没有环境：请先在上面新增（dev / sit / psit / uat / 迁移 等）</td></tr>'}</tbody></table>
    </div>

    <div class="panel" style="margin-top:12px">
      <div class="panel-head"><h3>③ 数据库信息（模块 × 分片）</h3>
        <span class="hint" id="dbPanelHead">${picked ? '当前环境：<b>' + esc(picked.code) + '（' + esc(picked.name || '') + '）</b>' : '请先在 ② 里选一个环境'}</span></div>
      <div id="dbAdminBox"></div>
    </div>`;

  let editing = '';
  state.editLevel = '';
  state.editFlowId = '';
  await loadLevels();
  await loadFlows();
  await loadModules();
  renderLevelTags('');
  renderFlowTags('');
  const fill = (e) => {
    editing = e ? e.id : '';
    $('eCode').value = e ? e.code : '';
    $('eName').value = e ? e.name : '';
    state.editLevel = e ? e.level : '';
    renderLevelTags(state.editLevel);
    state.editFlowId = e ? (e.flowId || '') : '';
    renderFlowTags(state.editFlowId);
    $('eConn').value = e ? e.connName : '';
    $('eHost').value = e ? (e.connHost || '') : '';
    $('ePort').value = e ? (e.connPort || 3306) : 3306;
    $('eUser').value = e ? (e.connUser || '') : '';
    $('eSort').value = e ? e.sortNo : 100;
    $('eForbid').value = e ? e.forbidPatterns : '';
    $('eExecReq').checked = e ? e.executorRequired === 1 : true;
    $('eDdl').checked = e ? e.allowDdl : true;
    $('eDml').checked = e ? e.allowDml : true;
    $('eEn').checked = e ? e.enabled : true;
    $('eRemark').value = e ? e.remark : '';
    $('eSave').textContent = e ? '保存环境信息' : '保存环境信息';
    $('eHint').textContent = e ? `正在编辑：${e.code}（保存后覆盖）` : '填好后点「保存环境信息」新增。';
  };
  $('view').querySelectorAll('[data-pick]').forEach((tr) => tr.addEventListener('click', () => {
    state.adminEnv = tr.getAttribute('data-pick');
    const pickedEnv = state.allEnvs.find((x) => x.id === state.adminEnv);
    state.editFlowId = pickedEnv ? (pickedEnv.flowId || '') : '';
    renderFlowTags(state.editFlowId);
    // 高亮 + 标题立即生效，不用等整页刷新
    $('view').querySelectorAll('[data-pick]').forEach((x) =>
      x.classList.toggle('sel', x.getAttribute('data-pick') === state.adminEnv));
    const head = $('dbPanelHead');
    if (head && pickedEnv) head.innerHTML = '当前环境：<b>' + esc(pickedEnv.code) + '（' + esc(pickedEnv.name || '') + '）</b>';
    renderDbAdmin();
  }));
  $('view').querySelectorAll('[data-copy]').forEach((b) => b.addEventListener('click', async (ev) => {
    ev.stopPropagation();
    const src = state.allEnvs.find((x) => x.id === b.getAttribute('data-copy'));
    if (!src) return;
    const v = await dialog({
      title: `复制环境 ${src.code}`,
      text: '策略、关联流程、默认执行目标（含已存密码）照搬；库清单可选一起复制。',
      okText: '复制',
      fields: [
        { name: 'code', label: '新环境编号', value: src.code + '-copy' },
        { name: 'name', label: '环境名称', value: (src.name || src.code) + '-副本' },
        { name: 'dbs', label: `同时复制它的 ${src.dbCount || 0} 个模块库（含地址/账号/已存密码）`, type: 'checkbox', value: true },
      ],
      validate: (x) => (x.code && x.code.trim() ? null : '新环境 code 不能为空'),
    });
    if (!v) return;
    try {
      setStatus('复制环境…');
      const r = await call('env/copy', { id: src.id, code: v.code.trim(), name: v.name.trim(), copyDbs: v.dbs !== false }, 120000);
      state.adminEnv = r.id;
      setStatus(`已复制为 ${r.code}${v.dbs !== false ? `（含 ${r.copiedDbs} 个模块库）` : '（未复制库）'}`, 'ok');
      await renderEnvAdmin();
    } catch (e) { setStatus('复制失败：' + e.message, 'err'); }
  }));
  $('view').querySelectorAll('[data-dbs]').forEach((b) => b.addEventListener('click', (ev) => {
    ev.stopPropagation();
    state.adminEnv = b.getAttribute('data-dbs');
    renderDbAdmin();
  }));
  on('eSave', 'click', async () => {
    const env = {
      id: editing, code: $('eCode').value.trim(), name: $('eName').value.trim(), level: (state.editLevel || '').trim(),
      connName: $('eConn').value.trim(), connHost: $('eHost').value.trim(), connPort: Number($('ePort').value || 3306),
      connUser: $('eUser').value.trim(), dbName: '', flowId: state.editFlowId || '',
      requiredApprovals: 0,
      executorRequired: $('eExecReq').checked ? 1 : 0, allowDdl: $('eDdl').checked, allowDml: $('eDml').checked,
      forbidPatterns: $('eForbid').value.trim(), enabled: $('eEn').checked, sortNo: Number($('eSort').value || 100),
      remark: $('eRemark').value.trim(),
    };
    if (env.connHost && !env.connUser) return setStatus('填了数据库地址就要填账号（密码由各人本机提供）', 'err');
    if (!env.connHost && env.connUser) return setStatus('填了账号就要填数据库地址', 'err');
    try {
      setStatus('保存环境…');
      const r = await call('env/save', { env, password: $('ePwd').value, clearPwd: false }, 60000);
      $('ePwd').value = '';
      if (!editing) state.adminEnv = r.id;
      setStatus('环境已保存', 'ok');
      await renderEnvAdmin();
    } catch (e) { setStatus('保存失败：' + e.message, 'err'); }
  });
  $('view').querySelectorAll('[data-edit]').forEach((b) => b.addEventListener('click', () => {
    fill(state.allEnvs.find((x) => x.id === b.getAttribute('data-edit')));
  }));
  $('view').querySelectorAll('[data-del]').forEach((b) => b.addEventListener('click', async () => {
    const ok = await dialog({ title: '删除/停用环境', text: '存在历史申请时会自动改为停用（保证审计链完整）。', okText: '确认' });
    if (!ok) return;
    try { await call('env/delete', { id: b.getAttribute('data-del') }, 60000); setStatus('已处理', 'ok'); await renderEnvAdmin(); }
    catch (e) { setStatus('操作失败：' + e.message, 'err'); }
  }));
  $('view').querySelectorAll('[data-test]').forEach((b) => b.addEventListener('click', async () => {
    const code = b.getAttribute('data-test');
    const env = state.allEnvs.find((x) => x.code === code);
    try {
      setStatus('测试执行目标 ' + (env.connHost || env.connName) + ' …');
      const r = await call('env/test', { envId: env.id, host: env.connHost, port: env.connPort || 3306, user: env.connUser, connName: env.connName }, 120000);
      setStatus(`连接成功：${r.host} / ${r.user} / ${String(r.version).slice(0, 40)}（${r.resolvedBy}）`, 'ok');
    } catch (e) { setStatus('连接失败：' + e.message, 'err'); }
  }));
  await renderDbAdmin();
  await renderLocalMap();
}

/* ================= 数据备份（管理员）：导入导出 / 数据清理 / 索引维护 ================= */
let auditExpScope = 'config', auditImpMode = 'merge';
let bkMonths = 12;
const bkSel = {};              // 清理表的勾选状态

async function renderBackup() {
  $('view').innerHTML = `
    ${(state.user && (state.user.roles || []).includes('admin')) ? `
    <div class="panel" style="margin-top:12px">
      <h3 class="pagehead">${ICON.audit}<span>审核库导入 / 导出</span></h3>
      <div class="hint">换机器、换审核库、做备份时用。<b>不包含审核库自己的连接口令</b>；环境/库口令若是本机 DPAPI 密文会导出为空，导入后需要重录。</div>
      <div class="filtrow"><span class="lab">导出范围</span>
        <button class="fchip on" data-exp="config">仅配置（环境/模块/流程/用户）</button>
        <button class="fchip" data-exp="bills">配置 + 单据</button>
        <button class="fchip" data-exp="full">全量（含审计日志）</button>
      </div>
      <div class="row-actions">
        <input id="auditExpDir" type="text" placeholder="导出目录（绝对路径）" value="${esc(state.exportDir)}" style="max-width:300px" />
        <button class="btn primary" id="auditExpBtn">导出到该目录</button>
        <span class="hint" id="auditExpHint"></span>
      </div>
      <hr />
      <div class="filtrow"><span class="lab">导入方式</span>
        <button class="fchip on" data-imp="merge">合并（按 id 覆盖同一条，其余保留）</button>
        <button class="fchip" data-imp="replace">覆盖（先清空同范围的表，危险）</button>
      </div>
      <div class="row-actions">
        <input type="file" id="auditImpFile" accept=".json,application/json" />
        <span class="hint" id="auditImpHint">先选文件；导入前会显示文件里的范围与条数</span>
      </div>
      <div class="row-actions">
        <input id="auditImpPath" type="text" style="min-width:420px" placeholder="备份文件完整路径（大文件必须走这里，例如 C:\\Users\\你\\Desktop\\scr-audit-backup-xxxx.json）" value="${esc(state.auditImpPath || '')}" />
        <button class="btn primary" id="auditImpBtn">导入</button>
      </div>
      <div class="hint">文件较大时插件桥会拒收（<span class="mono">Plugin bridge request is too large</span>）：导入一律由后端按这个绝对路径读文件，内容不经过界面。</div>
    </div>` : ''}
    <div class="panel" style="margin-top:12px">
      <div class="panel-head"><h3 class="pagehead">${ICON.verify}<span>数据清理（按保留月数备份后删除）</span></h3>
        <button class="btn small" id="bkReload">刷新</button></div>
      <div class="hint">对每张表先 <span class="mono">create table 备份表 as select … where 时间列 &lt; cutoff</span>，确认备份表建好后再 <span class="mono">delete</span> 原表里这些行。
        备份表名形如 <span class="mono">scr_exec_log_20261024_20261024</span>，写在同一个审核库里，随时可以在 DBX 里查。
        <b>动手前先点「预览影响行数」</b>，看清会删多少。</div>
      <div class="searchbar" style="margin-top:8px">
        <span class="lab">保留月数</span>
        <input id="bkMonths" data-months type="number" min="1" max="600" value="${bkMonths}" style="max-width:90px" />
        <span class="hint">只保留最近 N 个月：早于 <span class="mono">今天 − N 个月</span> 的行会被备份后删除</span>
      </div>
      <div id="bkTables"><div class="muted small">加载中…</div></div>
      <div class="row-actions" style="margin-top:8px">
        <button class="btn" id="bkDry">预览影响行数（dryRun）</button>
        <button class="btn primary" id="bkPurge">备份并清理</button>
        <span class="hint" id="bkHint"></span>
      </div>
      <div id="bkResult"></div>
    </div>
    <div class="panel" style="margin-top:12px">
      <div class="panel-head"><h3 class="pagehead">${ICON.check}<span>索引检查与重建</span></h3>
        <button class="btn small" id="idxCheck">检查索引</button>
        <button class="btn small primary" id="idxOpt">重建 / 优化索引</button></div>
      <div class="hint">检查：结构自检里<b>缺失或列不一致</b>的索引，以及每张 <span class="mono">scr_*</span> 表实际建了哪些索引。
        重建：MySQL 逐表 <span class="mono">optimize table</span>，SQLite 执行 <span class="mono">reindex</span>；只整理索引，不动数据。</div>
      <div id="idxOut"></div>
    </div>`;
  // ---- 审核库导入 / 导出（原「设置」页那块，原样搬过来） ----
  // ---- 审核库导出 ----
  document.querySelectorAll('[data-exp]').forEach((b) => b.addEventListener('click', () => {
    auditExpScope = b.getAttribute('data-exp');
    document.querySelectorAll('[data-exp]').forEach((x) => x.classList.toggle('on', x === b));
  }));
  on('auditExpBtn', 'click', async () => {
    const dir = ($('auditExpDir') || {}).value || '';
    if (!dir.trim()) return setStatus('请填写导出目录（绝对路径）', 'err');
    state.exportDir = dir.trim(); LS.setItem('scr.exportDir', state.exportDir);
    try {
      setStatus('正在导出审核库…');
      const wantBills = auditExpScope !== 'config', wantAudit = auditExpScope === 'full';
      // 全量备份可能几 MB：交给后端直接落盘（塞进 RPC 单行会 output line is too large）
      const r = await call('audit/export', { includeBills: wantBills, includeAudit: wantAudit, dir: state.exportDir }, 300000);
      const path = r.path || (state.exportDir.replace(/[\\/]+$/, '') + '\\' + r.fileName);
      const sum = Object.keys(r.counts).map((k) => k + ' ' + r.counts[k]).join('、');
      if ($('auditExpHint')) $('auditExpHint').textContent = '已导出 ' + (r.bytes / 1024).toFixed(1) + ' KB：' + path;
      setStatus('已导出审核库：' + path, 'ok');
      if ($('auditExpHint')) $('auditExpHint').title = sum + (r.warnings.length ? '｜' + r.warnings.join('；') : '');
    } catch (e) { setStatus('导出失败：' + e.message, 'err'); }
  });
  // ---- 审核库导入 ----
  document.querySelectorAll('[data-imp]').forEach((b) => b.addEventListener('click', () => {
    auditImpMode = b.getAttribute('data-imp');
    document.querySelectorAll('[data-imp]').forEach((x) => x.classList.toggle('on', x === b));
  }));
  on('auditImpPath', 'change', () => { state.auditImpPath = ($('auditImpPath') || {}).value.trim(); });
  on('auditImpFile', 'change', async () => {
    const f = ($('auditImpFile') || {}).files && $('auditImpFile').files[0];
    if (!f) return;
    try {
      const txt = await f.text();
      const j = JSON.parse(txt);
      const counts = j.counts || {};
      const sum = Object.keys(counts).map((k) => k + ' ' + counts[k]).join('、');
      if ($('auditImpHint')) $('auditImpHint').textContent = `${f.name}｜范围 ${j.scope || '?'}｜导出于 ${j.exportedAt || '?'}｜${sum}`
        + (f.size > 200 * 1024 ? '｜文件较大：请把它的完整路径填到下面再导入' : '');
      state.auditImpText = txt;
      if (f.size <= 200 * 1024) state.auditImpPath = state.auditImpPath || '';
      else state.auditImpText = '';   // 大文件不走桥
    } catch (e) {
      state.auditImpText = '';
      if ($('auditImpHint')) $('auditImpHint').textContent = '这个文件不是本插件导出的 JSON 备份';
    }
  });
  on('auditImpBtn', 'click', async () => {
    const path = ($('auditImpPath') || {}).value.trim() || state.auditImpPath || '';
    if (!path && !state.auditImpText) return setStatus('请填写备份文件的完整路径（大文件必须用路径，内容不经过界面）', 'err');
    const replace = auditImpMode === 'replace';
    if (replace) {
      const sure = await askReason('覆盖导入', '会先清空同范围的表（环境/模块/流程/用户/单据…）再写入。请输入「覆盖」两个字确认', '继续导入');
      if (sure === null) return;
      if (sure.trim() !== '覆盖') return setStatus('未输入「覆盖」，已取消', 'err');
    }
    try {
      setStatus('正在导入（后台任务，可以停在这个页面等）…');
      // 桥对单次 RPC 有 120 秒上限：大数据量必须走后台任务 + 轮询进度
      const job = await call('audit/importStart', path ? { path, replace } : { text: state.auditImpText, replace }, 120000);
      let st = null;
      for (let n = 0; n < 1800; n++) {                    // 最多等 60 分钟
        await new Promise((r2) => setTimeout(r2, 2000));
        st = await call('audit/importStatus', { jobId: job.jobId }, 60000);
        const pct = st.total ? Math.floor(st.done * 100 / st.total) : 0;
        // 速度 + 预计剩余：大数据量导入时用户最想知道“还要多久”，
        // 也算一道自检——行/秒掉到个位数说明又在逐行往返了。
        const rate = (st.elapsedSec >= 3 && st.done > 0) ? st.done / st.elapsedSec : 0;
        const left = rate > 0 && st.total ? Math.max(0, Math.round((st.total - st.done) / rate)) : 0;
        const mm = (s2) => s2 >= 60 ? `${Math.floor(s2 / 60)}m${String(s2 % 60).padStart(2, '0')}s` : `${s2}s`;
        const tail = rate > 0 ? `｜${rate.toFixed(1)} 行/秒${left > 0 ? '，预计剩余 ' + mm(left) : ''}` : '';
        const line = st.state === 'running'
          ? `正在导入 ${st.table || ''}：${st.done || 0} / ${st.total || 0}（${pct}%，已 ${mm(st.elapsedSec)}${tail}）`
          : (st.state === 'done' ? '导入完成' : '导入失败：' + st.message);
        if ($('auditImpHint')) $('auditImpHint').textContent = line;
        setStatus(line, st.state === 'error' ? 'err' : '');
        if (st.state !== 'running') break;
      }
      if (!st || st.state !== 'done') { if (st && st.state === 'error') setStatus('导入失败：' + st.message, 'err'); return; }
      const r = st.result || { inserted: {}, updated: {}, warnings: [] };
      const ins = Object.values(r.inserted || {}).reduce((x, y) => x + y, 0);
      const upd = Object.values(r.updated || {}).reduce((x, y) => x + y, 0);
      setStatus(`导入完成：新增 ${ins} 行、更新 ${upd} 行` + (r.warnings.length ? '｜' + r.warnings.join('；') : ''), 'ok');
      if ($('auditImpHint')) $('auditImpHint').textContent = '完成：新增 ' + ins + ' 行、更新 ' + upd + ' 行' + (r.warnings.length ? '；' + r.warnings.join('；') : '');
    } catch (e) { setStatus('导入失败：' + e.message, 'err'); }
  });
  // ---- 数据清理 ----
  on('bkReload', 'click', () => loadBackupTables());
  on('bkMonths', 'change', () => {
    bkMonths = Math.max(1, parseInt((($('bkMonths') || {}).value), 10) || 12);
  });
  on('bkDry', 'click', () => runPurge(true));
  on('bkPurge', 'click', () => runPurge(false));
  // ---- 索引 ----
  on('idxCheck', 'click', () => idxCheck());
  on('idxOpt', 'click', () => idxOptimize());
  await loadBackupTables();
}

const numText = (n) => (n === null || n === undefined || n === -1 ? '—' : Number(n).toLocaleString());

/** 可清理表清单：条数 / 最早时间 / 勾选状态 + 已存在的备份表。 */
async function loadBackupTables() {
  const box = $('bkTables');
  if (box) box.innerHTML = '<div class="muted small">加载中…</div>';
  try {
    const r = await call('backup/tables', {}, 120000);
    const list = r.tables || [];
    if (!Object.keys(bkSel).length) ['scr_exec_log', 'scr_action', 'scr_audit'].forEach((t) => { bkSel[t] = true; });
    const rows = list.map((t) => `<tr>
        <td class="mono">${esc(t.table)}${t.error ? ` <span class="chip err" title="${esc(t.error)}">读取失败</span>` : ''}</td>
        <td>${numText(t.rows)}</td>
        <td class="hint mono">${esc(t.oldest || '—')}<span class="hint">（按 ${esc(t.dateColumn)}）</span></td>
        <td><input type="checkbox" data-purge="${esc(t.table)}" ${bkSel[t.table] ? 'checked' : ''} style="width:auto" /></td>
      </tr>`).join('');
    const baks = (r.backups || []).map((b) => `<span class="chip" title="${esc(String(b.rows))} 行">${esc(b.table)}</span>`).join(' ');
    if (box) box.innerHTML = `<table class="compact"><thead><tr><th>表名</th><th>当前条数</th><th>最早时间</th><th>清理</th></tr></thead>
        <tbody>${rows || '<tr><td colspan="4" class="hint">没有可清理的表</td></tr>'}</tbody></table>
      <div class="split" style="margin-top:8px"><span class="lab">已有备份表</span>
        <div class="split">${baks || '<span class="hint">暂无（第一次清理后会出现）</span>'}</div></div>`;
    document.querySelectorAll('[data-purge]').forEach((cb) => cb.addEventListener('change', () => {
      bkSel[cb.getAttribute('data-purge')] = cb.checked;
    }));
  } catch (e) {
    if (box) box.innerHTML = `<div class="errbox">读取审核库表信息失败：${esc(e.message)}</div>`;
  }
}

/** dryRun=true 只统计；false 备份后删除（后台任务 + 2 秒轮询进度）。 */
async function runPurge(dryRun) {
  const months = Math.max(1, parseInt((($('bkMonths') || {}).value), 10) || bkMonths || 12);
  bkMonths = months;
  const tables = Object.keys(bkSel).filter((k) => bkSel[k]);
  if (!tables.length) return setStatus('请先勾选要清理的表', 'err');
  if (!dryRun) {
    const sure = await askReason('备份并清理',
      `会把 ${tables.join('、')} 里早于 ${months} 个月前的行先备份到新表，再从原表删除。请输入「清理」两个字确认`, '备份并清理');
    if (sure === null) return;
    if (sure.trim() !== '清理') return setStatus('未输入「清理」，已取消', 'err');
  }
  const hint = (t) => { if ($('bkHint')) $('bkHint').textContent = t; };
  try {
    hint(dryRun ? '正在统计影响行数…' : '正在备份并清理（后台任务，可以停在这个页面等）…');
    setStatus(dryRun ? '正在统计影响行数…' : '正在备份并清理…');
    const job = await call('backup/purgeStart', { tables, months, dryRun }, 120000);
    let st = null;
    for (let n = 0; n < 1800; n++) {                 // 最多等 60 分钟
      await new Promise((r2) => setTimeout(r2, 2000));
      st = await call('backup/purgeStatus', { jobId: job.jobId }, 60000);
      const line = st.state === 'running'
        ? `${st.message || '处理中'}｜${st.table || ''} ${st.done || 0}/${st.total || 0}（已 ${st.elapsedSec}s）`
        : (st.state === 'done' ? (st.message || '完成') : '失败：' + (st.message || ''));
      hint(line);
      setStatus(line, st.state === 'error' ? 'err' : '');
      if (st.state !== 'running') break;
    }
    if (!st || st.state !== 'done') {
      if (st && st.state === 'error') setStatus((dryRun ? '预览' : '清理') + '失败：' + st.message, 'err');
      return;
    }
    renderPurgeResult(st.result || {}, dryRun);
    await loadBackupTables();          // 条数变了，刷新一下
  } catch (e) {
    setStatus((dryRun ? '预览' : '清理') + '失败：' + e.message, 'err');
  }
}

function renderPurgeResult(r, dryRun) {
  const box = $('bkResult');
  if (!box) return;
  const rows = (r.tables || []).map((t) => `<tr>
      <td class="mono">${esc(t.table)}</td>
      <td>${numText(t.rows)}</td>
      <td class="mono small">${esc(t.backupTable || '—')}</td>
      <td class="hint">${esc(t.error || '')}</td>
    </tr>`).join('');
  box.innerHTML = `<div class="split" style="margin-top:10px">
      <span class="chip ${dryRun ? 'info' : 'ok'}">${dryRun ? '预览（未写库）' : '已执行'}</span>
      <span class="hint">保留 ${esc(String(r.months || bkMonths))} 个月，cutoff ${esc(r.cutoff || '')}</span></div>
    <table class="compact"><thead><tr><th>表名</th><th>${dryRun ? '将删除行数' : '已删除行数'}</th><th>备份表</th><th>说明</th></tr></thead>
      <tbody>${rows || '<tr><td colspan="4" class="hint">—</td></tr>'}</tbody></table>`;
}

/** 索引检查：indexIssuesDetail + 每表索引清单。 */
async function idxCheck() {
  const box = $('idxOut');
  if (box) box.innerHTML = '<div class="muted small">检查中…</div>';
  try {
    const r = await call('index/check', {}, 180000);
    const issues = r.indexIssuesDetail || [];
    const iss = issues.length
      ? `<table class="compact"><thead><tr><th>索引名</th><th>表</th><th>期望列</th><th>实际列</th></tr></thead><tbody>`
        + issues.map((x) => `<tr><td class="mono">${esc(x.name)}</td><td class="mono">${esc(x.table)}</td>
            <td class="mono small">${esc(x.expected || '')}</td>
            <td class="mono small">${x.actual ? esc(x.actual) : '<span class="chip err">缺失</span>'}</td></tr>`).join('')
        + '</tbody></table>'
      : '<div class="hint">✔ 没有缺失或列不一致的索引。若要整表整理索引，点右上「重建 / 优化索引」。</div>';
    const tabs = (r.tables || []).map((t) => `<tr><td class="mono">${esc(t.table)}</td><td>${t.indexCount || 0}</td>
        <td class="mono small">${(t.indexes || []).map((i) => esc(i.name) + '(' + esc(i.columns || '') + ')').join('、') || '<span class="hint">无</span>'}</td></tr>`).join('');
    if (box) box.innerHTML = `<div class="split" style="margin-top:8px">
        <span class="chip ${issues.length ? 'err' : 'ok'}">索引问题 ${r.indexIssues || 0} 项</span>
        <span class="chip">${esc(r.provider || '')} / ${esc(r.database || '')}</span></div>
      ${iss}
      <div class="hint" style="margin-top:10px">每张表的索引清单（${(r.tables || []).length} 张）</div>
      <table class="compact"><thead><tr><th>表</th><th>索引数</th><th>索引（列）</th></tr></thead>
        <tbody>${tabs || '<tr><td colspan="3" class="hint">—</td></tr>'}</tbody></table>`;
    setStatus(`索引检查完成：${issues.length} 项待处理`, issues.length ? 'err' : 'ok');
  } catch (e) {
    if (box) box.innerHTML = `<div class="errbox">索引检查失败：${esc(e.message)}</div>`;
    setStatus('索引检查失败：' + e.message, 'err');
  }
}

/** 重建 / 优化索引（不动数据，只整理索引）。 */
async function idxOptimize() {
  const sure = await askReason('重建 / 优化索引',
    '将对审核库全部 scr_* 表做索引优化（MySQL：optimize table；SQLite：reindex）。不改数据，但大表可能锁一会儿。请输入「优化」确认', '开始优化');
  if (sure === null) return;
  if (sure.trim() !== '优化') return setStatus('未输入「优化」，已取消', 'err');
  const box = $('idxOut');
  if (box) box.innerHTML = '<div class="muted small">优化中…</div>';
  try {
    setStatus('正在优化索引…');
    const r = await call('index/optimize', { dryRun: false }, 600000);
    const rows = (r.applied || []).map((a) => `<tr><td class="mono small">${esc(a.sql)}</td>
        <td><span class="chip ${a.ok ? 'ok' : 'err'}">${a.ok ? '成功' : '失败'}</span></td>
        <td class="hint small">${esc(a.error || a.note || '')}</td></tr>`).join('');
    if (box) box.innerHTML = `<table class="compact" style="margin-top:8px"><thead><tr><th>执行的 SQL</th><th>结果</th><th>说明</th></tr></thead>
        <tbody>${rows || '<tr><td colspan="3" class="hint">没有执行任何语句</td></tr>'}</tbody></table>`;
    const okN = (r.applied || []).filter((a) => a.ok).length;
    setStatus(`索引优化完成：${okN}/${(r.statements || []).length} 条成功`, okN === (r.statements || []).length ? 'ok' : 'err');
  } catch (e) {
    if (box) box.innerHTML = `<div class="errbox">索引优化失败：${esc(e.message)}</div>`;
    setStatus('索引优化失败：' + e.message, 'err');
  }
}

/* ---------- 设置：任何账号都能进来配置自己机器上的连接映射 ---------- */
async function renderLocalSettings() {
  $('view').innerHTML = `
    <div class="panel">
      <div class="panel-head"><h3 class="pagehead">${ICON.verify}<span>插件版本</span></h3>
        <button class="btn small" id="btnUpdate">版本更新</button></div>
      <div class="hint">当前 <b class="mono">${esc(UI_VERSION)}</b>｜更新只装到<b>本机</b>，<b>任何账号（含未登录）都能安装</b>，不需要管理员；装完完全退出 DBX（含托盘）再打开生效。</div>
    </div>
    <div class="panel" style="margin-top:12px">
      <div class="panel-head"><h3 class="pagehead">${ICON.local}<span>本机连接映射</span></h3>
        <button class="btn small" id="lmReload">刷新</button></div>
      <div class="hint"><b>申请、审批人员可以不用设置</b>；这个页面主要给「数据库变更<b>执行人员</b>」用。<br>
        按 <b>环境 → 模块库</b> 逐个列出所有数据源，每个数据源都可以和本机 DBX 里的连接<b>关联</b>（先看你在这里指定的映射，其次自动匹配同地址的连接，都不行会报错并列出本机连接）。
        别人机器上叫什么名字都无所谓，执行人员只需保证 <b>本机</b> 有指向该地址的连接即可。</div>
      <div id="localMapBox"></div>
    </div>
    ${(state.user && (state.user.roles || []).includes('admin')) ? `
    <div class="panel" style="margin-top:12px">
      <h3 class="pagehead">${ICON.verify}<span>库结构自检与升级</span></h3>
      <div class="hint">插件升级后如果审核库表结构有变化（新增表 / 新增列 / 索引调整），在这里检查并一键升级。
        <b>只做增量</b>：只会建表、加列、建索引、重建索引，<b>不会删列删表，数据不会丢</b>；列类型不一致只提示、不自动改。</div>
      <div class="row-actions" style="margin-top:8px">
        <button class="btn" id="btnSchemaCheck">检查结构</button>
        <button class="btn primary" id="btnSchemaUpgrade">不一致就升级</button>
        <span class="hint">建议每次插件升级后点一次「检查结构」。</span>
      </div>
      <div id="schemaOut"></div>
    </div>` : ''}
    ${(state.user && (state.user.roles || []).includes('admin')) ? `
    <div class="panel" style="margin-top:12px">
      <h3 class="pagehead">${ICON.book}<span>库连接串（给同事导入用）</span></h3>
      <div class="hint">同事不用再手输库地址和密码：你在这里生成一段加密连接串发给他们，他们在门户页点「导入审核库连接串」粘贴即可，之后填自己的账号密码登录。</div>
      <div class="warnbox" style="margin-top:8px">⚠ <b>安全提醒</b>：<b>含密码</b>的连接串用的是跨机器固定的密钥（AES-GCM 混淆，不是密钥隔离）——
        谁拿到这段串、又装了本插件，就能解出里面的审核库密码。<b>建议</b>：给审核库用一个<b>只对 scr_* 表有增删改查权限的专用账号</b>（不要用 root / DBA 账号），
        只发给需要的人；串一旦外泄就等于该账号密码外泄，请改密码后重新导出。</div>
      <div class="split" style="margin-top:8px">
        <label class="inline"><input type="checkbox" id="bundlePwd" checked style="width:auto;margin-right:6px" /> 连接串里包含密码（推荐：同事导入即用；不勾则同事需自己填密码）</label>
      </div>
      <div class="row-actions" style="margin-top:8px">
        <button class="btn primary" id="btnExportBundle">生成连接串</button>
        <button class="btn" id="btnEditStore">修改库连接</button>
        <span class="hint">生成的串只显示在弹窗里，不会存进审核库。</span>
      </div>
      <div id="bundleOut"></div>
    </div>` : ''}
    <div class="panel" style="margin-top:12px">
      <h3>执行人员常见问题（执行失败原因）</h3>
      <div class="hint">① 本机没有指向该地址的 DBX 连接 → 在 DBX 里新建（用环境里的账号），或在上面的映射里指定；<br>
        ② 有连接但<b>没保存密码</b> → 在 DBX 里打开该连接重新保存一次密码；<br>
        ③ 账号不一致（环境要求 A，本机连接是 B）→ 用映射把目标指到你要用的连接，或让管理员修正环境账号。</div>
    </div>`;
  on('lmReload', 'click', () => renderLocalMap());
  on('btnUpdate', 'click', openUpdateDialog);
  on('btnExportBundle', 'click', exportBundle);
  on('btnEditStore', 'click', editStoreConnection);
  on('btnSchemaCheck', 'click', schemaCheck);
  on('btnSchemaUpgrade', 'click', schemaUpgrade);
  await renderLocalMap();
}

/** 渲染结构自检结果。 */
function schemaHtml(r) {
  const missing = (r.tables || []).filter((t) => !t.exists);
  const cols = (r.tables || []).flatMap((t) => (t.missingColumns || []).map((c) => `${t.name}.${c.name}`));
  const types = (r.tables || []).flatMap((t) => (t.typeDiff || []).map((c) => `${t.name}.${c.name}（库 ${c.actual} / 期望 ${c.expected}）`));
  const extras = (r.tables || []).flatMap((t) => (t.extraColumns || []).map((c) => `${t.name}.${c}`));
  return `<div class="split" style="margin-top:8px">
      <span class="chip">插件 ${esc(r.pluginVersion)}</span>
      <span class="chip ${r.versionSame ? 'ok' : 'err'}">库结构版本 ${esc(r.dbSchemaVersion || '未记录')}（本版要求 ${esc(r.schemaVersion || '-')}）</span>
      <span class="chip ${r.needsUpgrade ? 'err' : 'ok'}">${r.needsUpgrade ? '需要升级' : '结构一致 ✓'}</span>
      <span class="chip">待执行 DDL ${(r.plan || []).length} 条</span>
    </div>`
    + `<table class="compact" style="margin-top:6px"><thead><tr><th>差异项</th><th>数量</th><th>明细</th></tr></thead><tbody>
      <tr><td>缺失表</td><td>${missing.length}</td><td class="mono small">${missing.map((t) => esc(t.name)).join('、') || '—'}</td></tr>
      <tr><td>缺失列</td><td>${cols.length}</td><td class="mono small">${cols.map(esc).join('、') || '—'}</td></tr>
      <tr><td>索引需处理</td><td>${(r.indexIssuesDetail || []).length}</td><td class="mono small">${(r.indexIssuesDetail || []).map((x) => `${esc(x.name)}(${esc(x.actual || '缺失')}→${esc(x.expected)})`).join('、') || '—'}</td></tr>
      <tr><td>类型不一致（仅提示）</td><td>${types.length}</td><td class="mono small">${types.map(esc).join('、') || '—'}</td></tr>
      <tr><td>库里多出的列（不处理）</td><td>${extras.length}</td><td class="mono small">${extras.map(esc).join('、') || '—'}</td></tr>
      </tbody></table>`
    + ((r.plan || []).length ? `<div class="hint" style="margin-top:6px"><b>将执行的增量 DDL：</b><pre class="sql">${esc((r.plan || []).join(';' + String.fromCharCode(10)))}</pre></div>` : '')
    + `<div class="hint" style="margin-top:6px">${esc(r.note || '')}</div>`;
}

/** 检查审核库结构与插件版本是否一致。 */
async function schemaCheck() {
  const out = $('schemaOut');
  try {
    out.innerHTML = '<div class="muted small">检查中…</div>';
    const r = await call('store/schemaCheck', {}, 120000);
    const st = r.selfTest;
    out.innerHTML = (st && !st.ok
      ? `<div class="errbox">写入自检失败：${esc(st.error)}<br>表结构看着对、但代码里的 SQL 写不进这张表（这类问题结构对比查不出来），请升级插件或先运行一次结构升级。</div>`
      : '') + schemaHtml(r);
    setStatus(st && !st.ok ? '自检发现写入不一致' : (r.needsUpgrade ? '结构不一致：可以点「不一致就升级」' : '结构一致 ✓'), (st && !st.ok) || r.needsUpgrade ? 'err' : 'ok');
  } catch (e) {
    out.innerHTML = `<div class="errbox">检查失败：${esc(e.message)}</div>`;
  }
}

/** 执行增量升级（不丢数据）。 */
async function schemaUpgrade() {
  const out = $('schemaOut');
  try {
    const pre = await call('store/schemaCheck', {}, 120000);
    if (!pre.needsUpgrade) { out.innerHTML = schemaHtml(pre); setStatus('结构已经一致，无需升级', 'ok'); return; }
    const ok = await dialog({
      title: '升级审核库结构', wide: true, okText: '确认升级',
      text: `将执行 <b>${(pre.plan || []).length}</b> 条增量 DDL（建表 / 加列 / 建索引 / 重建索引）：
        <pre class="sql">${esc((pre.plan || []).join(';' + String.fromCharCode(10)))}</pre>
        <div class="hint">不会删列删表，数据不受影响；列类型不一致只提示、不自动改。</div>`,
    });
    if (!ok) return;
    setStatus('正在升级审核库结构…');
    const r = await call('store/schemaUpgrade', {}, 300000);
    const bad = (r.applied || []).filter((x) => !x.ok);
    out.innerHTML = `<div class="${bad.length ? 'warnbox' : 'okbox'}">执行 ${r.applied.length} 条：成功 ${r.applied.length - bad.length}，失败 ${bad.length}`
      + (bad.length ? '<br>' + bad.map((x) => esc(x.ddl + ' → ' + x.error)).join('<br>') : '')
      + '</div>' + schemaHtml(r.after);
    setStatus(bad.length ? '升级完成，但有失败项，请看明细' : '结构升级完成', bad.length ? 'err' : 'ok');
  } catch (e) {
    out.innerHTML = `<div class="errbox">升级失败：${esc(e.message)}</div>`;
  }
}

/** 管理员改审核库连接（门户页已配置后不再显示管理员配置，改这里）；可顺带把旧库数据迁移到新库。 */
async function editStoreConnection() {
  const st = state.status || {};
  const v = await dialog({
    title: '修改库连接', wide: true, okText: '保存',
    text: '改完保存，本机会立刻按新连接访问库（密码留空 = 沿用已保存的）。<br>'
      + '<b>换库</b>时建议勾上下面这项：会把当前库的**用户 / 环境 / 审批流程 / 申请审批执行记录**整份搬到新库（新库里同名表会被覆盖）。',
    fields: [
      { name: 'host', label: '数据库地址', value: st.host || '' },
      { name: 'port', label: '端口（默认 3306）', value: String(st.port || 3306) },
      { name: 'username', label: '账号', value: st.username || '' },
      { name: 'password', label: '密码（留空 = 沿用已保存）' },
      { name: 'database', label: '审核库名', value: st.database || '' },
      { name: 'migrate', label: '把当前审核库的数据迁移到新库（新库同名表会被覆盖；新库不存在会自动建）', type: 'checkbox', value: false },
    ],
    validate: (x) => (x.host && x.database) ? null : '地址和审核库名不能为空',
  });
  if (!v) return;
  const conn2 = { provider: 'mysql', host: v.host.trim(), port: Number(v.port || 3306), username: v.username.trim(), database: v.database.trim() };
  try {
    if (v.migrate) {
      setStatus('正在迁移数据到新库…（库大时慢一些，别关窗口）');
      const m = await call('store/migrate', { connection: conn2, password: v.password || '' }, 1800000);
      const rows = (m.tables || []).filter((t) => t.rows > 0).map((t) => `${t.table} ${t.rows}`).join('，') || '无数据';
      await dialog({
        title: '迁移完成', wide: true, okText: '知道了',
        text: `源库：<b>${esc(m.source)}</b><br>目标库：<b>${esc(m.target)}</b><br>`
          + `共迁移 <b>${m.totalRows}</b> 行，耗时 ${m.elapsedMs} ms<br><span class="hint">明细：${esc(rows)}</span>`,
      });
    }
    setStatus('正在保存库连接…');
    const r = await call('store/configure', { connection: conn2, password: v.password || '' }, 60000);
    await refreshStatus();
    setStatus(`库连接已更新：${r.reachable ? '连接正常' : '连接异常（' + (r.error || '') + '）'}`, r.reachable ? 'ok' : 'err');
  } catch (e) {
    setStatus('失败：' + e.message, 'err');
  }
}

/** 管理员导出「审核库连接串」（给同事导入，免去人人手输地址密码）。 */
async function exportBundle() {
  const out = $('bundleOut');
  const include = $('bundlePwd') ? $('bundlePwd').checked : true;
  try {
    if (out) out.innerHTML = '<div class="muted small">生成中…</div>';
    const r = await call('store/exportBundle', { includePassword: include }, 60000);
    await dialog({
      title: '审核库连接串（发给同事）', wide: true, okText: '关闭', cancelText: '',
      extras: [
        {
          text: '📋 复制连接串',
          primary: true,
          onClick: async (v, box) => {
            const ta = box.querySelector('.bundlebox');
            const hint = box.querySelector('#copyHint');
            await copyText(r.bundle, hint, ta);
            return false;               // 复制后不关闭弹窗，方便继续粘贴/核对
          },
        },
        {
          text: '复制并关闭',
          onClick: async (v, box) => {
            const ta = box.querySelector('.bundlebox');
            const hint = box.querySelector('#copyHint');
            await copyText(r.bundle, hint, ta);
            await new Promise((res) => setTimeout(res, 350));   // 让"已复制"提示来得及看见
            return true;                // 关闭弹窗
          },
        },
      ],
      text: `<div class="hint">审核库：<b>${esc(r.host)}:${r.port} / ${esc(r.database)}</b>（账号 ${esc(r.user)}）</div>
        <textarea class="bundlebox" readonly rows="6" onclick="this.select()">${esc(r.bundle)}</textarea>
        <div class="split" style="margin-top:6px"><span class="hint" id="copyHint">点「📋 复制连接串」即可复制，或点文本框全选后 Ctrl+C</span></div>
        <div class="warnbox" style="margin-top:8px">${esc(r.warning)}</div>`,
    });
    if (out) out.innerHTML = '<div class="okbox">已生成连接串（弹窗里点一下文本框可全选复制）。</div>';
  } catch (e) {
    if (out) out.innerHTML = `<div class="errbox">生成失败：${esc(e.message)}</div>`;
  }
}

/* ---------- 本机连接映射：共享环境的目标身份 → 本机 DBX 连接 ---------- */
async function renderLocalMap() {
  const box = $('localMapBox');
  if (!box) return;
  box.innerHTML = '<div class="muted small">读取目标与本机连接…</div>';
  let data;
  try {
    data = await call('local/map', {}, 60000);
  } catch (e) {
    box.innerHTML = `<div class="errbox">读取失败：${esc(e.message)}</div>`;
    return;
  }
  const conns = data.localConnections || [];
  const targets = data.targets || [];
  const opts = (sel) => '<option value="">（自动匹配）</option>' + conns.map((c) =>
    `<option value="${esc(c.name)}"${c.name === sel ? ' selected' : ''}>${esc(c.name)}（${esc(c.host)}:${c.port}/${esc(c.username)}）</option>`).join('');
  const rowHtml = (t) => `<tr>
      <td>${t.moduleCode || t.dbName
        ? `<b>${esc(t.moduleName || t.moduleCode)}</b>${t.moduleName ? '<span class="hint"> · ' + esc(t.moduleCode) + '</span>' : ''}
           <div class="hint mono">${esc(t.dbName || '')}${t.shard ? ' · 分片 ' + t.shard : ''}</div>`
        : `<span class="chip">${esc(t.scope)}</span>`}</td>
      <td>${esc(t.scope)}</td>
      <td class="mono">${t.host ? esc(t.host) + ':' + t.port + (t.user ? '/' + esc(t.user) : '') : '<span class="chip err">未配置</span>'}</td>
      <td>${t.storedPwd ? '<span class="chip ok">库里已存密码·跨机可执行</span>'
        : (t.ok ? `<span class="chip ok">${esc(t.resolvedConnection)}</span><div class="hint">${esc(t.how)}</div>`
                : `<span class="chip err">未匹配</span><div class="hint">${esc(t.error || '')}</div>`)}</td>
      <td class="actions-cell">
        <select data-alias="${esc(t.key)}" style="max-width:220px">${opts(t.alias)}</select>
        <button class="btn ghost small" data-set="${esc(t.key)}">关联</button>
        <button class="btn ghost small" data-clear="${esc(t.key)}">取消关联</button>
        <button class="btn ghost small" data-t="${esc(t.envCode)}|${esc(t.host)}|${t.port}|${esc(t.user)}">测试</button>
      </td>
    </tr>`;
  // 环境以卡片方式选（和单次申请的目标环境一致）：选中哪个环境，下面就只显示这个环境的数据源
  const groups = [];
  const seen = new Map();
  for (const t of targets) {
    if (!seen.has(t.envCode)) { seen.set(t.envCode, { code: t.envCode, name: t.envName, level: t.level, flow: t.flowName, rows: [] }); groups.push(seen.get(t.envCode)); }
    seen.get(t.envCode).rows.push(t);
  }
  if (!groups.some((g) => g.code === state.lmEnv)) state.lmEnv = groups.length ? groups[0].code : '';
  const cur = groups.find((g) => g.code === state.lmEnv);
  box.innerHTML = `
    <div class="hint"><b>本机</b> DBX 里的连接：${conns.length ? conns.map((c) => `${esc(c.name)}(${esc(c.host)}:${c.port})`).join('、') : '（无）'}</div>
    <label class="field" style="margin-top:8px"><span>① 选择环境（点一张卡片，下面显示它的数据源）</span></label>
    <div class="envgrid" id="lmEnvGrid">${groups.map((g) => {
      const un = g.rows.filter((r) => !r.ok && !r.storedPwd).length;
      return `<button type="button" class="envcard${g.code === state.lmEnv ? ' on' : ''}" data-lmenv="${esc(g.code)}">
        <span class="code">${esc(g.code)}</span>
        <span class="nm">${esc(g.name || '')}</span>
        <span class="meta">${g.rows.length} 个数据源${un ? ` · <b>${un} 个未匹配</b>` : ' · 全部可解析'}</span>
        <span class="meta">${g.flow ? esc(g.flow) : '免审批'}</span>
      </button>`;
    }).join('') || '<span class="hint">还没有环境</span>'}</div>
    <label class="field" style="margin-top:10px"><span>② ${cur ? esc(cur.code) + (cur.name ? '（' + esc(cur.name) + '）' : '') : ''} 的数据源 —— 每个数据源都可以单独关联本机连接</span></label>
    <table class="compact" style="margin-top:6px"><thead><tr><th>数据源（模块 / 库）</th><th>范围</th><th>目标（地址:端口/账号）</th><th>本机解析结果</th><th>关联本机连接</th></tr></thead>
      <tbody>${(cur ? cur.rows.map(rowHtml).join('') : '') || '<tr><td colspan="5" class="hint">该环境还没有数据源（库），或都没配执行目标</td></tr>'}</tbody></table>`;
  box.querySelectorAll('[data-lmenv]').forEach((b) => b.addEventListener('click', async () => {
    state.lmEnv = b.getAttribute('data-lmenv');
    await renderLocalMap();
  }));
  box.querySelectorAll('[data-set]').forEach((b) => b.addEventListener('click', async () => {
    const key = b.getAttribute('data-set');
    const sel = box.querySelector(`[data-alias="${CSS.escape(key)}"]`);
    try {
      await call('local/setAlias', { key, connName: sel ? sel.value : '' }, 30000);
      setStatus(sel && sel.value ? `已把 ${key} 映射到本机连接 ${sel.value}` : `已清除 ${key} 的映射`, 'ok');
      await renderLocalMap();
    } catch (e) { setStatus('设置失败：' + e.message, 'err'); }
  }));
  box.querySelectorAll('[data-clear]').forEach((b) => b.addEventListener('click', async () => {
    try { await call('local/setAlias', { key: b.getAttribute('data-clear'), connName: '' }, 30000); setStatus('已清除映射', 'ok'); await renderLocalMap(); }
    catch (e) { setStatus('失败：' + e.message, 'err'); }
  }));
  box.querySelectorAll('[data-t]').forEach((b) => b.addEventListener('click', async () => {
    const [code, host, port, user] = b.getAttribute('data-t').split('|');
    try {
      setStatus(`测试 ${host}:${port} …`);
      const r = await call('env/test', { host, port: Number(port) || 3306, user, connName: '' }, 120000);
      setStatus(`${code}：连接成功 ${r.host} / ${r.user} / ${String(r.version).slice(0, 32)}（${r.resolvedBy}）`, 'ok');
    } catch (e) { setStatus(`${code} 连接失败：${e.message}`, 'err'); }
  }));
}

/* ---------- 库管理：环境 × 模块 × 分片 ---------- */
async function renderDbAdmin() {
  const box = $('dbAdminBox');
  if (!box) return;
  const envId = state.adminEnv || (state.allEnvs[0] && state.allEnvs[0].id) || '';
  const env = state.allEnvs.find((e) => e.id === envId);
  if (!env) { box.innerHTML = '<div class="hint">请先新增一个环境</div>'; return; }
  box.innerHTML = '<div class="muted small">读取库清单…</div>';
  let dbs = [];
  try {
    const res = await call('env/dbs', { envId }, 60000);
    dbs = res.dbs || [];
  } catch (e) {
    box.innerHTML = `<div class="errbox">读取失败：${esc(e.message)}</div>`;
    return;
  }
  state.adminDbs = dbs;
  const byMod = [...new Set(dbs.map((d) => d.moduleCode))];
  const rows = dbs.map((d) => `<tr>
      <td class="mono">${esc(d.moduleCode)}</td><td>${esc(d.moduleName || '')}</td>
      <td class="mono">${esc(d.dbName)}</td><td>${d.shard || ''}</td>
      <td>${d.host
        ? esc(d.host) + ':' + (d.port || 3306) + '<div class="hint">' + esc(d.user || '') + '</div>'
        : (env.connHost
          ? '<span class="chip">继承环境</span><div class="hint">' + esc(env.connHost + ':' + (env.connPort || 3306) + (env.connUser ? '/' + env.connUser : '')) + '</div>'
          : '<span class="chip err">未配置目标</span><div class="hint">这个模块库没有执行目标，执行会失败</div>')}</td>
      <td>${d.flowName ? `<span class="chip info">${esc(d.flowName)}</span><div class="hint">模块库绑定（同模块各分片共用）</div>`
        : (env.flowName ? `<span class="chip">继承环境</span><div class="hint">${esc(env.flowName)}</div>` : '<span class="chip">免审批</span>')}</td>
      <td>${d.hasPwd ? '<span class="chip ok">本库密码</span>' : '<span class="chip">继承/本机</span>'}</td>
      <td>${d.enabled ? '<span class="chip ok">启用</span>' : '<span class="chip">停用</span>'}</td>
      <td class="actions-cell"><button class="btn ghost small" data-dbedit="${esc(d.id)}">编辑</button>
        <button class="btn ghost small" data-dbcopy="${esc(d.id)}">复制</button>
        <button class="btn ghost small danger" data-dbdel="${esc(d.id)}">删除</button></td>
    </tr>`).join('');
  box.innerHTML = `
    <div class="split">
      <span class="chip info">${dbs.length} 个库</span>
      <span class="hint">模块 ${byMod.length} 个：${byMod.map(esc).join('、') || '—'}</span>
    </div>

    <div class="sect" style="margin-top:10px"><h4>库清单（点「编辑」把记录填到下面表单）</h4>
      <table class="compact"><thead><tr><th>模块</th><th>模块名</th><th>库名</th><th>分片</th><th>执行目标</th><th>审批流程</th><th>密码</th><th>状态</th><th>操作</th></tr></thead>
        <tbody>${rows || '<tr><td colspan="9" class="hint">该环境还没有库：用下面的表单新增，或点右上「从本机连接批量导入…」按模块/分片批量加（例如 dept 的 4 个分片）</td></tr>'}</tbody></table>
    </div>

    <div class="sect" style="margin-top:10px">
      <div class="split"><h4 style="margin:0">新增 / 编辑库（新增模块）</h4>
        <span class="spacer"></span>
        <button class="btn small" id="dImport">从本机连接批量导入…</button></div>
      <div class="hint">手工加一条就走下面的表单；要一次加一个模块的多个分片，点右上「从本机连接批量导入」——可多选本机连接，按 DBX 分组显示。</div>
      <div class="grid3">
        <label class="field"><span>模块</span>
          <select id="dModule">${(state.modules || []).map((m) => `<option value="${esc(m.code)}">${esc(m.code)}${m.name ? ' · ' + esc(m.name) : ''}</option>`).join('') || '<option value="">（请先在「模块字典」里配置模块）</option>'}</select></label>
        <label class="field"><span>库名</span><input id="dDb" type="text" spellcheck="false" /></label>
        <label class="field"><span>分片号</span><input id="dShard" type="number" value="1" /></label>
      </div>
      <div class="grid2">
        <label class="field"><span>数据库地址（可空）</span><input id="dHost" type="text" spellcheck="false" /></label>
        <label class="field"><span>端口（默认与环境一致）</span><input id="dPort" type="number" value="3306" /></label>
        <label class="field"><span>账号（可空）</span><input id="dUser" type="text" spellcheck="false" /></label>
        <label class="field"><span>密码（可空，加密存储）</span><input id="dPwd" type="password" spellcheck="false" /></label>
      </div>
      <div class="field"><span>审批流程（这个<b>模块</b>专用；留空 = 跟环境的流程。同一环境同一模块的各分片库共用一个流程）</span>
        <div class="dbgrid" id="dFlowTags"></div>
      </div>
      <div class="grid3">
        <label class="field"><span>排序</span><input id="dSort" type="number" value="100" /></label>
        <div class="field"><span>状态</span>
          <div class="split"><label class="inline"><input type="checkbox" id="dEn" checked /> 启用</label>
            <label class="inline"><input type="checkbox" id="dClearPwd" /> 清除本库密码</label></div>
        </div>
      </div>
      <div class="split">
        <button class="btn primary" id="dSave">保存库配置</button>
        <span class="hint" id="dHint"></span>
      </div>
    </div>`;

  let editingDb = '';
  state.editDbFlow = '';
  const renderDbFlowTags = (sel) => {
    const box2 = $('dFlowTags');
    if (!box2) return;
    const envFlow = env.flowName || '';
    box2.innerHTML = `<button type="button" class="lvtag${!sel ? ' on' : ''}" data-dflow="">跟随环境${envFlow ? '：' + esc(envFlow) : '（免审批）'}</button>` +
      (state.flows || []).filter((f) => f.enabled).map((f) =>
        `<button type="button" class="lvtag${f.id === sel ? ' on' : ''}" data-dflow="${esc(f.id)}">${esc(f.name)}<span class="lvuse">${f.requiredVotes}票</span></button>`).join('');
    box2.querySelectorAll('[data-dflow]').forEach((b) => b.addEventListener('click', () => {
      state.editDbFlow = b.getAttribute('data-dflow');
      renderDbFlowTags(state.editDbFlow);
    }));
  };
  const fillDb = (d) => {
    editingDb = d ? d.id : '';
    // 模块下拉：如果该库用的模块不在字典里（历史数据），临时补一个选项
    const sel = $('dModule');
    if (d && d.moduleCode && ![...sel.options].some((o) => o.value === d.moduleCode)) {
      const o = document.createElement('option');
      o.value = d.moduleCode; o.textContent = d.moduleCode + (d.moduleName ? ' · ' + d.moduleName : '');
      sel.appendChild(o);
    }
    if (d) sel.value = d.moduleCode;
    $('dDb').value = d ? d.dbName : '';
    $('dShard').value = d ? (d.shard || 1) : 1;
    $('dHost').value = d ? (d.host || '') : '';
    $('dPort').value = d ? (d.port || (env.connPort || 3306)) : (env.connPort || 3306);
    $('dUser').value = d ? (d.user || '') : '';
    $('dPwd').value = '';
    $('dClearPwd').checked = false;
    state.editDbFlow = d ? (d.flowId || '') : '';
    renderDbFlowTags(state.editDbFlow);
    $('dSort').value = d ? d.sortNo : 100;
    $('dEn').checked = d ? d.enabled : true;
    $('dSave').textContent = '保存库配置';
    $('dHint').textContent = d ? '正在编辑：' + d.dbName : '';
  };
  on('dSave', 'click', async () => {
    const code = $('dModule').value;
    const mod = (state.modules || []).find((m) => m.code === code);
    const db = {
      id: editingDb, envId, moduleCode: code, moduleName: mod ? mod.name : '',
      dbName: $('dDb').value.trim(), shard: Number($('dShard').value || 1),
      connName: '', host: $('dHost').value.trim(), port: Number($('dPort').value || 0), user: $('dUser').value.trim(),
      flowId: state.editDbFlow || '',
      enabled: $('dEn').checked, sortNo: Number($('dSort').value || 100), remark: '',
    };
    if (!db.dbName) return setStatus('库名必填', 'err');
    if (!db.moduleCode) return setStatus('请先在「模块字典」里配置模块', 'err');
    try {
      setStatus('保存库…');
      await call('env/dbSave', { db, password: $('dPwd').value, clearPwd: $('dClearPwd').checked }, 60000);
      setStatus('库已保存', 'ok');
      await renderEnvAdmin();
    } catch (e) { setStatus('保存失败：' + e.message, 'err'); }
  });

  if (!$('dFlowTags').innerHTML) renderDbFlowTags('');
  if ($('dPort')) $('dPort').value = env.connPort || 3306;   // 默认跟环境端口一致（库要用别的端口再改）
  box.querySelectorAll('[data-dbedit]').forEach((b) => b.addEventListener('click', () => fillDb(dbs.find((x) => x.id === b.getAttribute('data-dbedit')))));
  box.querySelectorAll('[data-dbcopy]').forEach((b) => b.addEventListener('click', async () => {
    const src = dbs.find((x) => x.id === b.getAttribute('data-dbcopy'));
    if (!src) return;
    // 猜下一个分片：apsbattest_deptrd1db → apsbattest_deptrd2db（分片 2）
    const m = /^(.*?)(\d+)(db.*)$/i.exec(src.dbName || '');
    const shard = Number(src.shard || 0);
    const guess = m
      ? { dbName: m[1] + (Number(m[2]) + 1) + m[3], shard: shard > 0 ? shard + 1 : Number(m[2]) + 1 }
      : { dbName: (src.dbName || '') + '-copy', shard: shard > 0 ? shard + 1 : 0 };
    const v = await dialog({
      title: `复制库配置 ${src.dbName}`,
      text: `模块 ${esc(src.moduleName || src.moduleCode)}；地址/账号/已存密码会照搬（${src.host ? esc(src.host) + ':' + (src.port || 3306) : '继承环境目标'}）。`,
      okText: '复制',
      fields: [
        { name: 'dbName', label: '新库名', value: guess.dbName },
        { name: 'shard', label: '分片号', value: String(guess.shard) },
      ],
      validate: (x) => (x.dbName && x.dbName.trim() ? null : '新库名不能为空'),
    });
    if (!v) return;
    try {
      setStatus('复制库配置…');
      await call('env/dbCopy', { id: src.id, dbName: v.dbName.trim(), shard: Number(v.shard || 0) }, 60000);
      setStatus(`已复制为 ${v.dbName.trim()}（分片 ${Number(v.shard) || 0}）`, 'ok');
      await renderDbAdmin();
    } catch (e) { setStatus('复制失败：' + e.message, 'err'); }
  }));
  box.querySelectorAll('[data-dbdel]').forEach((b) => b.addEventListener('click', async () => {
    const ok = await dialog({ title: '删除库记录', text: '只是从环境里移除该库的配置，不会动数据库本身。', okText: '确认删除' });
    if (!ok) return;
    try { await call('env/dbDelete', { id: b.getAttribute('data-dbdel') }, 60000); setStatus('已删除', 'ok'); await renderEnvAdmin(); }
    catch (e) { setStatus('删除失败：' + e.message, 'err'); }
  }));

  on('dImport', 'click', () => openConnImport(envId));
}

/**
 * 从本机连接批量导入（放在「新增 / 编辑库」里）：
 * ① 多选本机连接，按 DBX 侧栏分组层级显示；② 一次扫完所有选中的连接；
 * ③ 勾选库（可整组全选）后按各自的 地址/端口/账号 写进环境。
 */
async function openConnImport(envId) {
  if (!(state.connections || []).length) {
    try { const r = await call('dbx/listConnections', {}, 30000); state.connections = (r.connections || []).filter((c) => c.supported); } catch (e) { }
  }
  // 这个环境已有的库：用来把“已在环境里”的库置灰，避免重复添加
  try { const r = await call('env/dbs', { envId }, 60000); state.adminDbs = r.dbs || []; } catch (e) { }

  const conns = (state.connections || []).filter((c) => (c.dbType || 'mysql') === 'mysql');
  const have = new Set((state.adminDbs || []).map((d) => String(d.dbName || '').toLowerCase()));
  const sel = new Set();            // 已勾选的连接名
  const collapsed = new Set();      // 已收起的分组
  if (conns.length > 40) conns.forEach((c) => collapsed.add(c.group || ''));   // 连接多时默认收起，先看分组
  let scanned = false;

  const wrap = document.createElement('div');
  wrap.className = 'modal';
  wrap.innerHTML = `<div class="modal-box wide">
      <h3>从本机连接批量导入</h3>
      <div class="modal-body">
        <div class="hint">① 展开分组、勾选连接（可多选）→ ② 点「扫描选中的连接」→ ③ 勾选要加的库 → 点「添加勾选的库」。
          导入会把每个连接自己的 <b>地址 / 端口 / 账号</b> 写进库记录，密码仍按环境配置继承。</div>
        <div class="split" style="margin-top:8px">
          <input id="ciKw" type="text" placeholder="搜索连接名 / 地址 / 账号" spellcheck="false" style="max-width:220px" />
          <button class="btn small" id="ciExpand">展开全部</button>
          <button class="btn small" id="ciCollapse">收起全部</button>
          <span class="spacer"></span>
          <span class="hint" id="ciInfo">已选 0 个连接</span>
        </div>
        <div id="ciList" style="max-height:280px;overflow:auto;border:1px solid var(--color-border);border-radius:8px;padding:6px 8px;margin-top:6px"></div>
        <div class="row-actions" style="margin-top:10px">
          <button class="btn primary" id="ciScan">② 扫描选中的连接</button>
          <input id="ciFilter" type="text" placeholder="按库名过滤" spellcheck="false" style="max-width:170px" />
          <span class="hint" id="ciScanMsg"></span>
        </div>
        <div id="ciDbs"></div>
      </div>
      <div class="row-actions"><span class="hint" id="ciMsg">第 ① 步：在上面勾选连接</span><span class="spacer"></span>
        <button class="btn primary" id="ciAdd" disabled>添加勾选的库</button>
        <button class="btn" id="ciClose">关闭</button></div>
    </div>`;
  document.body.appendChild(wrap);
  const $q = (x) => wrap.querySelector(x);
  const close = () => wrap.remove();
  $q('#ciClose').onclick = close;
  wrap.addEventListener('mousedown', (ev) => { if (ev.target === wrap) close(); });

  const gDepth = (g) => (g ? g.split(' / ').length - 1 : 0);
  const gLabel = (g) => (g ? g.split(' / ').pop() : '未分组');
  function connGroups(kw) {
    const map = new Map();
    conns.forEach((c) => {
      const g = c.group || '';
      const hay = (c.name + ' ' + (c.host || '') + ' ' + (c.username || '') + ' ' + g).toLowerCase();
      if (kw && !hay.includes(kw)) return;
      if (!map.has(g)) map.set(g, []);
      map.get(g).push(c);
    });
    return map;
  }
  function renderConns() {
    const kw = ($q('#ciKw') || {}).value?.trim().toLowerCase() || '';
    const map = connGroups(kw);
    const names = [...map.keys()].filter(Boolean).sort();
    if (map.has('')) names.push('');
    let html = '';
    for (const g of names) {
      const list = map.get(g);
      const open = kw ? true : !collapsed.has(g);
      const selN = list.filter((c) => sel.has(c.name)).length;
      html += `<div class="cgrp" data-g="${esc(g)}" style="display:flex;align-items:center;gap:8px;margin:8px 0 2px;padding-left:${gDepth(g) * 14}px;cursor:pointer;user-select:none">
          <span style="width:12px;color:#6b7280">${open ? '▾' : '▸'}</span>
          <b style="font-size:13px;color:${g ? '#1e40af' : '#6b7280'}">${esc(gLabel(g))}</b>
          <span class="hint">${list.length} 个${selN ? ` · 已选 ${selN}` : ''}</span>
          <span class="spacer"></span>
          <button class="btn ghost small" data-gall="${esc(g)}">全选本组</button></div>`;
      if (open) html += list.map((c) => `<label class="tblrow" style="display:flex;gap:8px;align-items:center;padding:3px 6px 3px ${18 + gDepth(g) * 14}px">
          <input type="checkbox" data-conn="${esc(c.name)}" value="${esc(c.name)}" ${sel.has(c.name) ? 'checked' : ''} />
          <span>${esc(c.name)}</span>
          <span class="hint mono">${esc(c.host)}:${c.port || 3306}${c.username ? ' · ' + esc(c.username) : ''}</span></label>`).join('');
    }
    $q('#ciList').innerHTML = html || '<div class="muted small">没有匹配的连接</div>';
    $q('#ciInfo').textContent = `已选 ${sel.size} 个连接`;
  }
  $q('#ciList').addEventListener('click', (ev) => {
    const gall = ev.target.closest('[data-gall]');
    if (gall) {
      ev.stopPropagation();
      const g = gall.getAttribute('data-gall');
      const list = connGroups(($q('#ciKw') || {}).value?.trim().toLowerCase() || '').get(g) || [];
      const allOn = list.every((c) => sel.has(c.name));
      list.forEach((c) => (allOn ? sel.delete(c.name) : sel.add(c.name)));
      renderConns();
      return;
    }
    const head = ev.target.closest('.cgrp');
    if (!head) return;
    const g = head.getAttribute('data-g');
    if (collapsed.has(g)) collapsed.delete(g); else collapsed.add(g);
    renderConns();
  });
  $q('#ciList').addEventListener('change', (ev) => {
    const cb = ev.target.closest('input[data-conn]');
    if (!cb) return;
    const name = cb.getAttribute('data-conn') || cb.value;   // 注意：没有 value 属性时 checkbox.value 恒为 "on"
    if (cb.checked) sel.add(name); else sel.delete(name);
    $q('#ciInfo').textContent = `已选 ${sel.size} 个连接`;
  });
  $q('#ciKw').oninput = () => renderConns();
  $q('#ciExpand').onclick = () => { collapsed.clear(); renderConns(); };
  $q('#ciCollapse').onclick = () => { conns.forEach((c) => collapsed.add(c.group || '')); renderConns(); };

  state.impGroups = [];
  $q('#ciScan').onclick = async () => {
    const picked = conns.filter((c) => sel.has(c.name));
    if (!picked.length) { $q('#ciMsg').textContent = '第 ① 步：先在上面的列表里勾选连接（可点分组标题展开）'; return; }
    scanned = true;
    state.impGroups = [];
    $q('#ciScan').disabled = true;
    const box = $q('#ciDbs');
    for (let i = 0; i < picked.length; i++) {
      const c = picked[i];
      $q('#ciScanMsg').textContent = `扫描中 ${i + 1}/${picked.length}：${c.name}`;
      box.innerHTML = `<div class="muted small">正在扫描 ${i + 1}/${picked.length}：${esc(c.name)} …</div>`;
      try {
        const r = await call('env/discoverDbs', { connName: c.name }, 120000);
        state.impGroups.push({
          name: c.name, host: c.host, port: c.port || 3306, user: c.username || '',
          hostPort: r.hostPort || `${c.host}:${c.port || 3306}`, dbs: r.databases || [],
        });
      } catch (e) {
        state.impGroups.push({
          name: c.name, host: c.host, port: c.port || 3306, user: c.username || '',
          hostPort: '', dbs: [], error: e.message,
        });
      }
    }
    $q('#ciScan').disabled = false;
    const total = state.impGroups.reduce((a, g) => a + g.dbs.length, 0);
    $q('#ciScanMsg').textContent = `扫描完成：${picked.length} 个连接，共 ${total} 个库`;
    $q('#ciAdd').disabled = total === 0;
    $q('#ciMsg').textContent = total ? '第 ③ 步：勾选要加的库，再点「添加勾选的库」' : '扫描完成，但这些连接下没有可加的库（看下面的错误）';
    renderImpGroups(wrap);
  };
  $q('#ciFilter').oninput = () => renderImpGroups(wrap);
  $q('#ciAdd').onclick = async () => {
    if (!scanned) { $q('#ciMsg').textContent = '还没扫描：先点「② 扫描选中的连接」'; return; }
    const picked = [];
    state.impGroups.forEach((g, gi) => {
      wrap.querySelectorAll(`[data-dbgrp="${gi}"]`).forEach((cb) => {
        if (cb.checked && !cb.disabled) picked.push({ g, x: g.dbs[Number(cb.dataset.dbidx)] });
      });
    });
    if (!picked.length) { $q('#ciMsg').textContent = '扫描结果里还没有勾选任何库（每条库名前的勾选框）'; return; }
    const msg = $q('#ciMsg');
    let ok = 0, fail = 0;
    for (const { g, x } of picked) {
      const modCode = x.module || 'unknown';
      if (!(state.modules || []).some((m) => m.code === modCode)) {
        try { await call('module/save', { id: '', code: modCode, name: '', sortNo: 100 }, 30000); } catch (e) { /* 已存在则忽略 */ }
      }
      try {
        await call('env/dbSave', { db: {
          id: '', envId, moduleCode: modCode, moduleName: '', dbName: x.db, shard: x.shard || 1,
          connName: '', host: g.host, port: g.port, user: g.user,
          enabled: true, sortNo: 100, remark: '',
        } }, 60000);
        ok++;
      } catch (e) { fail++; }
      msg.textContent = `添加中… ${ok + fail}/${picked.length}`;
    }
    setStatus(`已添加 ${ok} 个库${fail ? `，${fail} 个已存在/失败` : ''}`, fail ? 'err' : 'ok');
    close();
    await renderEnvAdmin();
  };

  renderConns();
}

function renderImpGroups(wrap) {
  const box = wrap.querySelector('#ciDbs');
  if (!box) return;
  const kw = (wrap.querySelector('#ciFilter') || {}).value?.trim().toLowerCase() || '';
  const have = new Set((state.adminDbs || []).map((d) => String(d.dbName || '').toLowerCase()));
  box.innerHTML = (state.impGroups || []).map((g, gi) => {
    if (g.error) return `<div class="errbox" style="margin-top:8px">${esc(g.name)}：${esc(g.error)}</div>`;
    const list = g.dbs.filter((x) => !kw || String(x.db || '').toLowerCase().includes(kw));
    const rows = list.map((x) => {
      const di = g.dbs.indexOf(x);
      const dup = have.has(String(x.db || '').toLowerCase());
      return `<label class="tblrow" style="display:flex;gap:8px;align-items:center;padding:3px 6px${dup ? ';opacity:.55' : ''}">
          <input type="checkbox" data-dbgrp="${gi}" data-dbidx="${di}" ${dup ? 'disabled' : 'checked'} />
          <span class="mono">${esc(x.db)}</span>
          <span class="hint">${esc(x.module || '')}${x.shard ? ' #' + x.shard : ''}${dup ? ' · 已在环境里（不可重复添加）' : ''}</span></label>`;
    }).join('') || '<div class="muted small">没有匹配的库</div>';
    return `<div style="margin-top:10px">
        <div class="split"><b>${esc(g.name)}</b><span class="hint mono">${esc(g.hostPort || '')}</span>
          <span class="hint">${g.dbs.length} 个库</span>
          <span class="spacer"></span><button class="btn ghost small" data-allgrp="${gi}">全选/全不选</button></div>
        <div style="max-height:220px;overflow:auto;border:1px solid var(--color-border);border-radius:8px;padding:4px 6px">${rows}</div></div>`;
  }).join('') || '<div class="muted small" style="margin-top:8px">先点「② 扫描选中的连接」</div>';
  box.querySelectorAll('[data-allgrp]').forEach((b) => {
    b.onclick = () => {
      const gi = b.getAttribute('data-allgrp');
      const cbs = [...box.querySelectorAll(`[data-dbgrp="${gi}"]`)].filter((x) => !x.disabled);
      const on = cbs.some((x) => !x.checked);
      cbs.forEach((x) => (x.checked = on));
    };
  });
}

/* 模块字典 */
async function loadModules() {
  try {
    const r = await call('module/list', {}, 60000);
    state.modules = r.modules || [];
  } catch (e) { state.modules = []; }
}

/* ================= 模块字典 ================= */
async function renderModules() {
  await loadModules();
  await loadFlows();
  const mods = state.modules || [];
  if (!state.modSel) state.modSel = new Set();
  if (!state.modPage) state.modPage = 1;
  if (!state.modPageSize) state.modPageSize = 20;
  const size = state.modPageSize;
  const pages = Math.max(1, Math.ceil(mods.length / size));
  if (state.modPage > pages) state.modPage = pages;
  const cur = mods.slice((state.modPage - 1) * size, state.modPage * size);
  const rows = cur.map((m) => {
    const used = m.usedCount || 0;
    const canDel = used === 0;
    return `<tr>
      <td style="width:28px"><input type="checkbox" class="modrow" data-mid="${esc(m.id)}" ${canDel ? '' : 'disabled'}
        title="${esc(canDel ? '可勾选删除' : `还有 ${used} 条库配置在用，不能删除`)}" ${state.modSel.has(m.id) ? 'checked' : ''} /></td>
      <td class="mono">${esc(m.code)}</td><td>${esc(m.name || '')}</td>
      <td>${esc(((state.flows || []).find(f => f.id === m.defaultFlowId) || {}).name || '未配置')}</td>
      <td class="nw">${used} 条库配置</td>
      <td class="actions-cell nw"><button class="btn ghost small" data-medit="${esc(m.id)}">编辑</button>
        <button class="btn ghost small danger" data-mdel="${esc(m.id)}" data-mcode="${esc(m.code)}" ${canDel ? '' : 'disabled title="还有库配置在用，不能删除"'}>删除</button></td>
    </tr>`;
  }).join('');
  $('view').innerHTML = `
    <div class="panel">
      <div class="panel-head"><h3 class="pagehead">${ICON.modules}<span>模块管理</span></h3>
        <span class="hint">模块 code + 模块名称，所有环境共用；环境的「库配置」从这里下拉选择模块</span></div>
      <div class="grid2">
        <label class="field"><span>模块 code</span><input id="mCode" type="text" spellcheck="false" /></label>
        <label class="field"><span>模块名称</span><input id="mName" type="text" /></label>
        <label class="field"><span>排序</span><input id="mSort" type="number" value="100" /></label>
      </div>
      <div class="sect"><h4>模块默认审批流程（仅新申请使用，不改变旧单）</h4>
        <div class="dbgrid" id="mFlowChoices"></div>
        <div class="hint">优先级：环境内模块专用流程 → 本模块默认流程 → 环境默认流程。修改只影响之后创建的新单。</div>
      </div>
      <div class="split">
        <button class="btn primary" id="mSave">保存模块</button>
        <span class="hint" id="mHint">重命名会同步更新已引用它的库配置；还有库在用时不允删除。</span>
      </div>
    </div>
    <div class="panel" style="margin-top:12px">
      <div class="panel-head"><h3>模块列表（${mods.length}）</h3>
        <span class="hint">只有「0 条库配置」的模块能删除；被引用过的先改库配置</span></div>
      <div class="row-actions" style="margin:6px 0">
        <button class="btn small" id="modSelUnused">仅选中 0 条库配置（${mods.filter((m) => !(m.usedCount || 0)).length}）</button>
        <button class="btn ghost small" id="modSelClear">清空选择</button>
        <button class="btn danger small" id="modBatchDel" ${state.modSel.size ? '' : 'disabled'}>批量删除${state.modSel.size ? '（' + state.modSel.size + '）' : ''}</button>
        <span class="spacer"></span>
        <span class="hint">每页</span>
        <select id="modPageSize" style="max-width:90px">${[20, 50, 100].map((n) => `<option value="${n}" ${n === size ? 'selected' : ''}>${n}</option>`).join('')}</select>
        <span class="hint">第 ${state.modPage}/${pages} 页</span>
        <button class="btn ghost small" id="modPrev" ${state.modPage <= 1 ? 'disabled' : ''}>上一页</button>
        <button class="btn ghost small" id="modNext" ${state.modPage >= pages ? 'disabled' : ''}>下一页</button>
      </div>
      <table class="compact"><thead><tr><th><input type="checkbox" id="modSelAll" /></th><th>模块 code</th><th>模块名称</th><th>默认审批流程</th><th>被使用</th><th>操作</th></tr></thead>
        <tbody>${rows || '<tr><td colspan="6" class="hint">还没有模块：先在上面加（例如 dept / 存款；cfct / 客户）</td></tr>'}</tbody></table>
    </div>`;

  let editingMod = '';
  let defaultFlowId = '';
  const drawModuleFlows = () => {
    const box = $('mFlowChoices');
    box.innerHTML = [{id:'',name:'不设置模块默认（沿用其他配置）'}].concat((state.flows || []).filter(f => f.enabled || f.id === defaultFlowId))
      .map(f => `<button type="button" class="fchip${f.id === defaultFlowId ? ' on' : ''}" data-mf="${esc(f.id)}">${esc(f.flowNo || '')} ${esc(f.name)}</button>`).join('');
    box.querySelectorAll('[data-mf]').forEach(b => b.addEventListener('click', () => { defaultFlowId = b.getAttribute('data-mf'); drawModuleFlows(); }));
  };
  const fillMod = (m) => {
    defaultFlowId = m ? (m.defaultFlowId || '') : '';
    drawModuleFlows();
    editingMod = m ? m.id : '';
    $('mCode').value = m ? m.code : '';
    $('mName').value = m ? m.name : '';
    $('mSort').value = m ? m.sortNo : 100;
    $('mHint').textContent = m ? `正在编辑：${m.code}（保存后覆盖）` : '重命名会同步更新已引用它的库配置；还有库在用时不允删除。';
  };
  on('mSave', 'click', async () => {
    try {
      setStatus('保存模块…');
      await call('module/save', { id: editingMod, code: $('mCode').value.trim(), name: $('mName').value.trim(), sortNo: Number($('mSort').value || 100), defaultFlowId }, 60000);
      setStatus('模块已保存', 'ok');
      await renderModules();
    } catch (e) { setStatus('保存失败：' + e.message, 'err'); }
  });
  $('view').querySelectorAll('.modrow').forEach((cb) => {
    cb.addEventListener('change', () => {
      const id = cb.getAttribute('data-mid');
      if (cb.checked) state.modSel.add(id); else state.modSel.delete(id);
      renderModules();
    });
  });
  on('modSelAll', 'change', (ev) => {
    cur.forEach((m) => { if ((m.usedCount || 0) === 0) { if (ev.target.checked) state.modSel.add(m.id); else state.modSel.delete(m.id); } });
    renderModules();
  });
  on('modSelUnused', 'click', () => {
    mods.forEach((m) => { if ((m.usedCount || 0) === 0) state.modSel.add(m.id); });
    renderModules();
  });
  on('modSelClear', 'click', () => { state.modSel.clear(); renderModules(); });
  on('modPageSize', 'change', () => { state.modPageSize = Number($('modPageSize').value || 20); state.modPage = 1; renderModules(); });
  on('modPrev', 'click', () => { state.modPage = Math.max(1, state.modPage - 1); renderModules(); });
  on('modNext', 'click', () => { state.modPage = state.modPage + 1; renderModules(); });
  on('modBatchDel', 'click', async () => {
    const ids = [...state.modSel];
    if (!ids.length) return;
    const ok = await dialog({ title: '批量删除模块', okText: '确认删除',
      text: `将删除 ${ids.length} 个模块。<br><b>只有「0 条库配置」的模块会被删除</b>，被引用过的会自动跳过并提示原因。` });
    if (!ok) return;
    try {
      const r = await call('module/batchDelete', { ids }, 120000);
      const skipped = (r.skipped || []).map((x) => `${x.code}：${x.reason}`).join('<br>') || '无';
      await dialog({ title: '批量删除结果', okText: '知道了',
        text: `已删除 <b>${r.deleted}</b> 个；跳过 <b>${(r.skipped || []).length}</b> 个。<br><span class="hint">${skipped}</span>` });
      state.modSel.clear();
      await renderModules();
    } catch (e) { setStatus('批量删除失败：' + e.message, 'err'); }
  });
  $('view').querySelectorAll('[data-medit]').forEach((b) => b.addEventListener('click', () => fillMod(mods.find((m) => m.id === b.getAttribute('data-medit')))));
  $('view').querySelectorAll('[data-mdel]').forEach((b) => b.addEventListener('click', async () => {
    const code = b.getAttribute('data-mcode');
    const ok = await dialog({ title: `删除模块 ${code}`, text: '如果还有库配置在用这个模块，会提示先改掉它们。', okText: '确认删除' });
    if (!ok) return;
    try { await call('module/delete', { id: b.getAttribute('data-mdel'), code }, 30000); setStatus('已删除', 'ok'); await renderModules(); }
    catch (e) { setStatus('删除失败：' + e.message, 'err'); }
  }));
  fillMod(null);
}

/* ================= 审批流程配置 ================= */
async function loadFlows() {
  try {
    const r = await call('flow/list', {}, 60000);
    state.flows = r.flows || [];
  } catch (e) { state.flows = []; }
}

async function renderFlows() {
  await loadFlows();
  const users = (await call('user/list', {}, 60000)).users || [];
  const approverUsers = users.filter((u) => (u.roles || []).includes('approver') && u.enabled);
  const executorUsers = users.filter((u) => (u.roles || []).includes('executor') && u.enabled);
  const rows = (state.flows || []).map((f) => `<tr>
      <td class="mono">${esc(f.flowNo)}</td><td>${esc(f.name)}</td>
      <td>${f.approverNames.map((n) => `<span class="chip">${esc(n)}</span>`).join(' ') || '<span class="hint">（无）</span>'}
        <div class="hint">${f.rule === 'any' ? '任一批准即通过' : '全部批准才通过'} → ${f.requiredVotes} 票</div></td>
      <td>${(f.executorNames && f.executorNames.length) ? f.executorNames.map((n) => `<span class="chip info">${esc(n)}</span>`).join(' ') : (f.executorName ? `<span class="chip info">${esc(f.executorName)}</span>` : '<span class="hint">（未设置）</span>')}</td>
      <td>${f.usedByEnv ? '<span class="chip ok">已被环境引用</span>' : '<span class="hint">未使用</span>'}</td>
      <td>${f.enabled ? '<span class="chip ok">启用</span>' : '<span class="chip">停用</span>'}</td>
      <td class="actions-cell"><button class="btn ghost small" data-fedit="${esc(f.id)}">编辑</button>
        <button class="btn ghost small" data-fcopy="${esc(f.id)}">复制为新流程</button>
        <button class="btn ghost small danger" data-fdel="${esc(f.id)}">删除/停用</button></td>
    </tr>`).join('');
  $('view').innerHTML = `
    <div class="panel">
      <div class="panel-head"><h3 class="pagehead">${ICON.flows}<span>审批流程配置</span></h3>
        <span class="hint">流程决定「谁审批、谁执行、几票通过」；环境里关联流程后，审批与执行按流程流转</span></div>
      <div class="grid3">
        <label class="field"><span>流程 id（业务编号，如 FLOW-SIT-01）</span><input id="fNo" type="text" spellcheck="false" /></label>
        <label class="field"><span>流程名称</span><input id="fName" type="text" /></label>
        <label class="field"><span>审批规则</span>
          <select id="fRule"><option value="all">全部批准才通过（票数=审批人数）</option><option value="any">任一批准即通过（1 票）</option></select></label>
      </div>
      <div class="sect"><h4>审批人员（从「审批人」角色的用户里选，可多人）</h4>
        <div class="dbgrid" id="fApprovers">${approverUsers.map((u) => `<label class="lvtag" style="cursor:pointer"><input type="checkbox" class="fAppr" value="${esc(u.id)}" style="width:auto;margin-right:4px" />${esc(u.displayName || u.username)}（${esc(u.username)}）</label>`).join('') || '<span class="hint">还没有具备「审批人」角色的用户：请先到「用户管理」里给用户勾上审批人</span>'}</div>
      </div>
      <div class="sect"><h4>执行人员（从「执行人」角色的用户里选，<b>可多选</b>；名单内任一人均可执行）</h4>
        <div class="dbgrid" id="fExecutor">${executorUsers.map((u) => `<label class="lvtag" style="cursor:pointer"><input type="checkbox" class="fExec" value="${esc(u.id)}" style="width:auto;margin-right:4px" />${esc(u.displayName || u.username)}（${esc(u.username)}）</label>`).join('') || '<span class="hint">还没有具备「执行人」角色的用户：请先到「用户管理」里给用户勾上执行人</span>'}</div>
      </div>
      <div class="grid2">
        <label class="field"><span>备注</span><input id="fRemark" type="text" /></label>
        <div class="field"><span>状态</span><div class="split"><label class="inline"><input type="checkbox" id="fEn" checked /> 启用</label></div></div>
      </div>
      <div class="row-actions">
        <button class="btn primary" id="fSave">新增流程</button>
        <span class="hint" id="fHint">编辑已有流程：点下面表格里的「编辑」。</span>
      </div>
    </div>
    <div class="panel" style="margin-top:12px">
      <div class="panel-head"><h3>流程列表</h3></div>
      <table class="compact"><thead><tr><th>流程 id</th><th>名称</th><th>审批人</th><th>执行人</th><th>使用情况</th><th>状态</th><th>操作</th></tr></thead>
        <tbody>${rows || '<tr><td colspan="7" class="hint">还没有流程：先在上面新增，再到「环境管理」把环境关联到流程</td></tr>'}</tbody></table>
    </div>`;

  let editingFlow = '';
  const fillFlow = (f) => {
    editingFlow = f ? f.id : '';
    $('fNo').value = f ? f.flowNo : '';
    $('fName').value = f ? f.name : '';
    $('fRule').value = f ? f.rule : 'all';
    $('fRemark').value = f ? (f.remark || '') : '';
    $('fEn').checked = f ? f.enabled : true;
    document.querySelectorAll('.fAppr').forEach((cb) => { cb.checked = !!(f && f.approverIds.includes(cb.value)); });
    const execIds = (f && (f.executorIds || (f.executorId ? [f.executorId] : []))) || [];
    document.querySelectorAll('.fExec').forEach((cb) => { cb.checked = execIds.includes(cb.value); });
    $('fSave').textContent = f ? '保存修改' : '新增流程';
    $('fHint').textContent = f ? `正在编辑：${f.flowNo}` : '编辑已有流程：点表格里的「编辑」。';
  };
  on('fSave', 'click', async () => {
    const approverIds = [...document.querySelectorAll('.fAppr')].filter((c) => c.checked).map((c) => c.value);
    const executorIds = [...document.querySelectorAll('.fExec')].filter((c) => c.checked).map((c) => c.value);
    const flow = {
      id: editingFlow, flowNo: $('fNo').value.trim(), name: $('fName').value.trim(),
      approverIds, executorIds, executorId: executorIds[0] || '', rule: $('fRule').value,
      enabled: $('fEn').checked, remark: $('fRemark').value.trim(),
    };
    try {
      setStatus('保存流程…');
      const r = await call('flow/save', { flow }, 60000);
      setStatus(`流程已保存（需要 ${r.requiredVotes} 票）`, 'ok');
      await renderFlows();
    } catch (e) { setStatus('保存失败：' + e.message, 'err'); }
  });
  $('view').querySelectorAll('[data-fedit]').forEach((b) => b.addEventListener('click', () => fillFlow(state.flows.find((x) => x.id === b.getAttribute('data-fedit')))));
  $('view').querySelectorAll('[data-fcopy]').forEach(b => b.addEventListener('click', () => {
    const f = state.flows.find(x => x.id === b.getAttribute('data-fcopy'));
    if (!f) return;
    fillFlow(Object.assign({}, f, {id:'', flowNo:'', name:(f.name || '') + '（副本）'}));
    $('fHint').textContent = '复制为新流程：填写新的流程编号后保存，原流程与旧单保持不变。';
    $('fSave').textContent = '保存为新流程';
    $('fNo').focus();
  }));
  $('view').querySelectorAll('[data-fdel]').forEach((b) => b.addEventListener('click', async () => {
    const ok = await dialog({ title: '删除/停用流程', text: '被单据引用的流程保留，不直接删除；人员或票数可以在编辑中调整。已有快照的单子继续按原规则，旧单可跟随流程修改。', okText: '确认' });
    if (!ok) return;
    try { await call('flow/delete', { id: b.getAttribute('data-fdel') }, 30000); setStatus('已处理', 'ok'); await renderFlows(); }
    catch (e) { setStatus('操作失败：' + e.message, 'err'); }
  }));
  fillFlow(null);
}

/* ================= 用户管理 ================= */
async function renderUsers() {
  const res = await call('user/list', {}, 60000);
  const all = res.users || [];
  const f = state.userFilter || '';
  const kw = (state.userKw || '').trim().toLowerCase();
  const count = (rid) => all.filter((u) => (u.roles || []).includes(rid)).length;
  const users = all.filter((u) => (!f || (u.roles || []).includes(f))
    && (!kw || (u.username + ' ' + (u.displayName || '')).toLowerCase().includes(kw)));
  const rows = users.map((u) => `<tr>
      <td class="mono">${esc(u.username)}</td><td>${esc(u.displayName)}</td>
      <td>${(u.roles || []).map((r) => `<span class="chip role-${esc(r)}">${esc(ROLE_CN[r] || r)}</span>`).join(' ')}</td>
      <td>${u.enabled ? '<span class="chip ok">启用</span>' : '<span class="chip">停用</span>'}
        ${u.mustChangePwd ? '<span class="chip role-approver">首登须改密</span>' : ''}</td>
      <td class="hint">${esc(u.createdAt)} ${esc(u.createdBy)}</td>
      <td><button class="btn ghost small" data-edit="${esc(u.id)}">编辑</button>
          <button class="btn ghost small danger" data-del="${esc(u.id)}">删除</button></td>
    </tr>`).join('');
  const roleBox = Object.keys(ROLE_CN).map((r) => `<label class="lvtag" style="cursor:pointer"><input type="checkbox" class="uRole" value="${r}" style="width:auto;margin-right:4px" /> ${ROLE_CN[r]}</label>`).join('');
  $('view').innerHTML = `
    <div class="panel">
      <h3 class="pagehead">${ICON.users}<span>用户与角色（申请人提交、审批人批准、执行人执行、管理员维护）</span></h3>
      <div class="grid3">
        <label class="field"><span>用户名（登录名）</span><input id="uName" type="text" spellcheck="false" /></label>
        <label class="field"><span>显示名</span><input id="uDisplay" type="text" /></label>
        <label class="field"><span>密码（编辑时留空表示不改）</span><input id="uPwd" type="password" spellcheck="false" /></label>
      </div>
      <div class="split">${roleBox}<label class="inline"><input type="checkbox" id="uEn" checked /> 启用</label></div>
      <div class="row-actions"><button class="btn primary" id="uSave">新增用户</button>
        <button class="btn" id="uBatch">批量增加</button>
        <span class="hint" id="uHint"></span></div>
    </div>
    <div class="panel" style="margin-top:12px">
      <div class="panel-head"><h3>用户列表</h3>
        <span class="hint">共 ${all.length} 人，当前显示 ${users.length} 人</span></div>
      <div class="filterbar">
        <span class="hint">按角色过滤：</span>
        ${USER_FILTERS().map((x) => `<button type="button" class="lvtag${f === x.id ? ' on' : ''}" data-ufilter="${esc(x.id)}">
            ${x.icon}<span>${esc(x.label)}</span><span class="lvuse">${x.id ? count(x.id) : all.length}</span></button>`).join('')}
        <span class="spacer"></span>
        <input type="text" id="uKw" placeholder="搜索 用户名 / 显示名" value="${esc(state.userKw || '')}" style="max-width:220px" spellcheck="false" />
      </div>
      <table><thead><tr><th>用户名</th><th>显示名</th><th>角色</th><th>状态</th><th>创建</th><th>操作</th></tr></thead>
      <tbody>${rows || '<tr><td colspan="6" class="hint">没有符合条件的用户</td></tr>'}</tbody></table>
    </div>`;
  $('view').querySelectorAll('[data-ufilter]').forEach((b) => b.addEventListener('click', () => {
    const v = b.getAttribute('data-ufilter');
    state.userFilter = state.userFilter === v ? '' : v;
    renderUsers();
  }));
  const ukw = $('uKw');
  if (ukw) {
    ukw.addEventListener('input', () => {
      state.userKw = ukw.value;
      const pos = ukw.selectionStart;
      renderUsers().then(() => { const el2 = $('uKw'); if (el2) { el2.focus(); try { el2.setSelectionRange(pos, pos); } catch (e) { } } });
    });
  }
  on('uBatch', 'click', async () => {
    const v = await dialog({
      title: '批量增加用户',
      text: '每行一个用户，格式：用户名,显示名,密码（例如 huangzw,黄泽文,123）；也支持只有「用户名,密码」两列。逗号（中英文）、制表符、分号都行，# 开头的行忽略。\n导入的用户默认给「申请人」角色，可在列表里逐个调整；所有导入用户首次登录必须修改密码。',
      okText: '开始导入',
      fields: [{ name: 'text', label: '粘贴人员清单', multiline: true, rows: 14 }],
      validate: (x) => (x.text && x.text.trim()) ? null : '请先粘贴内容',
    });
    if (!v) return;
    try {
      setStatus('批量导入中…');
      const r = await call('user/batchAdd', { text: v.text, roles: ['requester'], mustChangePwd: true }, 180000);
      setStatus(`批量导入完成：新增 ${r.createdCount} 个（首次登录须改密码）；跳过 ${(r.skipped || []).length}；失败 ${(r.errors || []).length}`,
        (r.errors || []).length ? 'err' : 'ok');
      const detail = `新增 ${r.createdCount} 个：${(r.created || []).map((x) => x.username).join('、') || '无'}\n\n`
        + `跳过 ${(r.skipped || []).length} 个：${(r.skipped || []).join('；') || '无'}\n\n`
        + `失败 ${(r.errors || []).length} 个：${(r.errors || []).join('；') || '无'}`;
      await dialog({ title: '导入结果', text: detail, okText: '知道了' });
      await renderUsers();
    } catch (e) { setStatus('批量导入失败：' + e.message, 'err'); }
  });
  let editing = '';
  const fill = (u) => {
    editing = u ? u.id : '';
    $('uName').value = u ? u.username : '';
    $('uDisplay').value = u ? u.displayName : '';
    $('uPwd').value = '';
    document.querySelectorAll('.uRole').forEach((cb) => { cb.checked = !!(u && (u.roles || []).includes(cb.value)) || (!u && cb.value === 'requester'); });
    $('uEn').checked = u ? u.enabled : true;
    $('uSave').textContent = u ? '保存修改' : '新增用户';
    $('uHint').textContent = u ? '正在编辑：' + u.username : '';
  };
  fill(null);
  on('uSave', 'click', async () => {
    const roles = [...document.querySelectorAll('.uRole')].filter((c) => c.checked).map((c) => c.value);
    try {
      setStatus('保存用户…');
      await call('user/save', {
        user: { id: editing, username: $('uName').value.trim(), displayName: $('uDisplay').value.trim(), roles, enabled: $('uEn').checked },
        password: $('uPwd').value,
      }, 60000);
      setStatus('用户已保存', 'ok');
      await renderUsers();
    } catch (e) { setStatus('保存失败：' + e.message, 'err'); }
  });
  $('view').querySelectorAll('[data-edit]').forEach((b) => b.addEventListener('click', () => fill(users.find((u) => u.id === b.getAttribute('data-edit')))));
  $('view').querySelectorAll('[data-del]').forEach((b) => b.addEventListener('click', async () => {
    const ok = await dialog({ title: '删除用户', text: '删除后该账号将无法登录（历史申请与审计记录保留）。', okText: '确认删除' });
    if (!ok) return;
    try { await call('user/delete', { id: b.getAttribute('data-del') }, 60000); setStatus('已删除', 'ok'); await renderUsers(); }
    catch (e) { setStatus('删除失败：' + e.message, 'err'); }
  }));
}

/* ================= 审计日志 ================= */
async function renderAudit() {
  const res = await call('audit/list', { keyword: state.keyword, page: state.auPage, pageSize: state.auPageSize }, 60000);
  state.auTotal = res.total || 0;
  state.auPage = res.page || 1;
  state.auPages = res.pages || 1;
  const rows = (res.audits || []).map((a) => `<tr>
      <td class="hint">${esc(a.at)}</td><td>${esc(a.actorLabel || a.actor)}</td><td><span class="chip">${esc(a.action)}</span></td>
      <td class="mono">${esc(a.target)}</td><td>${esc(a.detail)}</td><td class="hint">${esc(a.host)}</td></tr>`).join('');
  $('view').innerHTML = `
    <div class="searchbar">
      <button class="btn small" id="aReload">刷新</button>
      <input type="text" id="aKw" placeholder="搜索 操作人/动作/对象/说明" value="${esc(state.keyword)}" />
      <span class="spacer"></span><span class="hint">共 ${state.auTotal} 条</span>
    </div>
    ${pagerHtml('au', state.auPage, state.auPages, state.auTotal, state.auPageSize)}
    <div class="panel"><h3 class="pagehead">${ICON.audit}<span>审计日志（登录、申请、审批、执行、环境与用户变更）</span></h3>
      <table><thead><tr><th>时间</th><th>操作人</th><th>动作</th><th>对象</th><th>说明</th><th>主机</th></tr></thead>
      <tbody>${rows || '<tr><td colspan="6" class="hint">暂无记录</td></tr>'}</tbody></table>
    </div>`;
  on('aReload', 'click', () => { state.keyword = $('aKw').value.trim(); renderAudit(); });
  on('aKw', 'change', () => { state.keyword = $('aKw').value.trim(); state.auPage = 1; renderAudit(); });
  wirePager('au', () => renderAudit());
}

/* ================= 顶栏动作 ================= */
function wire() {
  on('provider', 'change', syncProviderBoxes);
  on('btnTest', 'click', doTest);
  on('btnSave', 'click', doSave);
  on('btnInit', 'click', doInit);
  on('btnLogin', 'click', doLogin);
  on('loginPwd', 'keydown', (e) => { if (e.key === 'Enter') doLogin(); });
  on('btnLogout', 'click', async () => {
    try { await call('auth/logout', {}, 15000); } catch { }
    location.reload();
  });
  on('btnReload', 'click', async () => { await loadEnvs(); await openTab(state.tab); });
  on('btnPwd', 'click', async () => {
    const v = await dialog({
      title: '修改登录密码', okText: '修改',
      fields: [{ name: 'old', label: '原密码' }, { name: 'nu', label: '新密码（至少 6 位）' }],
      validate: (x) => (!x.nu || x.nu.length < 6) ? '新密码至少 6 位' : null,
    });
    if (!v) return;
    try { await call('auth/changePassword', { oldPassword: v.old, newPassword: v.nu }, 30000); setStatus('密码已修改', 'ok'); }
    catch (e) { setStatus('修改失败：' + e.message, 'err'); }
  });
}

/* ================= 演示模式（无 DBX 宿主时） ================= */
/* ================= 缺陷（测试域）：导入 / 列表 / 分析 / 内网拉取 =================
   业务与 upstream-pt 的「测试」菜单一致（缺陷导入 / 缺陷列表 / 缺陷分析 / 内网拉取），
   数据落在审核库的 bug_* 表里（建表语句在 Store.Schema，自检/升级会按表结构自动补）。
   ------------------------------------------------------------------------- */

const BUG_TABS = [
  { id: 'import', name: '缺陷导入', desc: '选 Excel → 勾项目/场景 → 入库', icon: 'cloudUp' },
  { id: 'list', name: '缺陷列表', desc: '按状态/等级/处理人筛，维护本地备注', icon: 'list' },
  { id: 'analysis', name: '缺陷分析', desc: '周期内分布、处理人×状态、趋势', icon: 'chart' },
  { id: 'pull', name: '内网拉取', desc: '粘 curl 配 Token，一键拉取导入', icon: 'cloudDown' },
  { id: 'daily', name: '缺陷日报', desc: '按场景出当天的汇总口径', icon: 'chart' },
  { id: 'dict', name: '编码字典', desc: '状态/等级/类型 编码 → 中文', icon: 'book' },
];

function bugInit() {
  if (!state.selIds) state.selIds = new Set();
  if (!state.bugFilters) state.bugFilters = { statuses: [], severities: [], types: [], scenarioNames: [], handlers: [], projects: [], handler: '', projectId: '', keyword: '', days: 0, phase: '' };
  if (!state.bugFilters.handlers) state.bugFilters.handlers = [];
  if (!state.bugFilters.projects) state.bugFilters.projects = [];
  if (!state.bugFilters.systems) state.bugFilters.systems = [];
  if (!state.bugPage) state.bugPage = 1;
  if (!state.bugPageSize) state.bugPageSize = 20;
  if (!state.bugStatsDays) state.bugStatsDays = 1;
  if (!state.bugStatsScen) state.bugStatsScen = [];
  if (state.bugRepFrom == null) state.bugRepFrom = '';
  if (state.bugRepTo == null) state.bugRepTo = new Date().toISOString().slice(0, 10);
  if (state.bugRepFetch == null) state.bugRepFetch = false;
  if (!state.bugTab) state.bugTab = 'import';
  if (!state.bugPreview) state.bugPreview = null;
  if (!state.bugBatches) state.bugBatches = [];
  if (!state.bugBatchPage) state.bugBatchPage = 1;
  if (!state.bugBatchPageSize) state.bugBatchPageSize = 20;
  if (!state.bugBatchPages) state.bugBatchPages = 1;
  if (!state.bugBatchTotal) state.bugBatchTotal = 0;
  if (!state.bugDetail) state.bugDetail = null;
}

async function renderBug() {
  bugInit();
  const view = $('view');
  view.innerHTML = `<div class="panel-head"><h3 class="pagehead">${ICON.bug}<span>缺陷管理</span></h3>
      <span class="hint">测试缺陷的导入 / 查询 / 分析；数据存在审核库的 bug_* 表里（结构自检会自动补齐）</span></div>
    <div class="toolwrap" style="margin-top:10px">
      <div class="toolnav" id="bugNav"></div>
      <div class="toolbody" id="bugBody"><div class="muted small">加载中…</div></div>
    </div>`;
  // 内网拉取 / 编码字典：只有管理员能看（后端也有 RequireAdmin 兜着）
  const tabs = BUG_TABS.filter((t) => (t.id === 'pull' || t.id === 'dict') ? isAdmin() : true);
  if (!tabs.some((t) => t.id === state.bugTab)) state.bugTab = 'list';
  $('bugNav').innerHTML = tabs.map((t) => `<button class="toolcard${state.bugTab === t.id ? ' on' : ''}" data-btab="${t.id}">
      <span class="tname">${esc(t.name)}</span><span class="hint">${esc(t.desc)}</span></button>`).join('');
  $('bugNav').querySelectorAll('[data-btab]').forEach((b) => b.addEventListener('click', () => {
    state.bugTab = b.getAttribute('data-btab');
    state.bugDetail = null;
    renderBug();
  }));
  if (state.bugTab === 'import') return renderBugImport();
  if (state.bugTab === 'list') return renderBugListPage();
  if (state.bugTab === 'analysis') return renderBugAnalysis();
  if (state.bugTab === 'pull') return renderBugPull();
  if (state.bugTab === 'daily') return renderBugDaily();
  if (state.bugTab === 'dict') return renderBugDict();
}

/* ---------- ① 缺陷导入 ---------- */
function bugScopeKey(p, s) { return (p || '') + '\u0001' + (s || ''); }

function bugScopeHtml(pv) {
  const sel = state.bugSelSet || new Set();
  return (pv.scopes || []).map((p) => {
    const pOn = (p.scenarios || []).every((s) => sel.has(bugScopeKey(p.name, s.name)));
    const some = (p.scenarios || []).some((s) => sel.has(bugScopeKey(p.name, s.name)));
    return `<div class="panel" style="margin-top:8px">
      <label class="inline" style="display:flex;gap:8px;align-items:center;font-weight:600">
        <input type="checkbox" data-bproj="${esc(p.name)}" ${pOn ? 'checked' : ''} style="width:auto" />
        <span>${esc(p.name)}</span>
        <span class="chip${p.isNew ? ' ok' : ''}">${p.isNew ? '新项目' : '已存在'}</span>
        <span class="hint">${p.rowCount} 行 · ${(p.scenarios || []).length} 个场景${some && !pOn ? '（部分选中）' : ''}</span>
      </label>
      <div class="row-actions" style="gap:6px;margin-top:6px">
        ${(p.scenarios || []).map((s) => `<button class="fchip${sel.has(bugScopeKey(p.name, s.name)) ? ' on' : ''}" data-bscen="${esc(p.name)}\u0001${esc(s.name)}">
          ${esc(s.name)} <span class="hint">${s.rowCount}</span>${s.isNew ? ' <span class="chip ok">新</span>' : ''}</button>`).join('')}
      </div>
    </div>`;
  }).join('');
}

async function renderBugImport() {
  const body = $('bugBody');
  body.innerHTML = `<h3 class="pagehead">${ICON.cloudUp}<span>缺陷导入</span></h3>
    <div class="panel">
      <label class="field"><span>Excel 完整路径（缺陷平台导出的原始表格）</span>
        <input id="bugPath" type="text" spellcheck="false" placeholder="例如 D:\\temp\\缺陷数据.xlsx" value="${esc(state.bugPath || '')}" /></label>
      <div class="row-actions">
        <button class="btn primary" id="bugPrev">${ICON.check}<span>预览（先看范围再导）</span></button>
        <label class="btn" style="cursor:pointer">选择本机文件（≤10MB）<input id="bugFile" type="file" accept=".xlsx" style="display:none" /></label>
        <span class="hint">大文件请直接填路径（界面把内容走桥传输会有体积上限）；表头必须是平台导出的原样 16 列</span>
      </div>
      <div id="bugPrevOut"></div>
    </div>
    <div class="panel" style="margin-top:10px">
      <div class="panel-head"><h3>导入历史</h3><span class="hint">按时间倒序；删除批次会同时删掉该批次导入的缺陷</span>
        <span class="spacer"></span>
        ${isAdmin() ? '<button class="btn small danger" id="bugBatchDelSel">删除选中</button>' : ''}
        <button class="btn small" id="bugBatchReload">刷新</button></div>
      <table><thead><tr>${isAdmin() ? '<th style="width:34px"><input type="checkbox" id="bugBatchAll" style="width:auto" title="全选本页" /></th>' : ''}<th>文件</th><th>总行</th><th>新增</th><th>更新</th><th>失败</th><th>跳过</th><th>状态</th><th>操作人</th><th>时间</th><th></th></tr></thead>
      <tbody id="bugBatchRows"><tr><td colspan="10" class="hint">加载中…</td></tr></tbody></table>
      <div id="bugBatchPager"></div>
    </div>`;
  on('bugPath', 'change', () => { state.bugPath = $('bugPath').value.trim(); });
  on('bugPrev', 'click', bugDoPreview);
  on('bugBatchReload', 'click', () => bugLoadBatches());
  on('bugFile', 'change', (ev) => {
    const f = ev.target.files && ev.target.files[0];
    if (!f) return;
    if (f.size > 10 * 1024 * 1024) return setStatus('文件超过 10MB，请改用路径方式导入', 'err');
    const fr = new FileReader();
    fr.onload = () => {
      state.bugBase64 = String(fr.result || '').split(',').pop();
      state.bugFileName = f.name;
      $('bugPath').value = '';
      state.bugPath = '';
      $('bugPrevOut').innerHTML = `<div class="hint">已选文件：${esc(f.name)}（${(f.size / 1024).toFixed(0)} KB）—— 点「预览」解析</div>`;
    };
    fr.readAsDataURL(f);
  });
  if (state.bugPreview) bugRenderPreview();
  await bugLoadBatches();
}

async function bugDoPreview() {
  const path = (state.bugPath || '').trim();
  if (!path && !state.bugBase64) return setStatus('请填写 Excel 路径，或先选择本机文件', 'err');
  setStatus('解析中…');
  try {
    const res = await call('bug/preview', { path, fileName: state.bugFileName || '', base64: state.bugBase64 || '' }, 120000);
    state.bugPath = path;
    state.bugPreview = res;
    // 默认全选（导整张表是最常见的）；想只导一部分就取消勾选
    state.bugSelSet = new Set();
    (res.scopes || []).forEach((p) => (p.scenarios || []).forEach((s) => state.bugSelSet.add(bugScopeKey(p.name, s.name))));
    bugRenderPreview();
    setStatus(`解析完成：${res.totalRows} 行`, 'ok');
  } catch (e) {
    $('bugPrevOut').innerHTML = `<div class="errbox">预览失败：${esc(e.message)}</div>`;
    setStatus('预览失败：' + e.message, 'err');
  }
}

function bugRenderPreview() {
  const pv = state.bugPreview;
  const out = $('bugPrevOut');
  if (!pv || !out) return;
  const sel = state.bugSelSet || new Set();
  const selRows = (pv.scopes || []).reduce((n, p) => n + (p.scenarios || []).filter((s) => sel.has(bugScopeKey(p.name, s.name))).reduce((a, s) => a + s.rowCount, 0), 0);
  out.innerHTML = `
    <div class="okbox" style="margin-top:8px">
      文件 <b>${esc(pv.fileName)}</b>：共 <b>${pv.totalRows}</b> 行；
      新项目 <b>${pv.newProjects}</b> 个、新场景 <b>${pv.newScenarios}</b> 个；
      已存在缺陷 <b>${pv.existingBugs}</b> 行（重复导入按「更新」处理）
    </div>
    <div class="row-actions" style="margin-top:8px">
      <b>② 选择要导入的范围</b>
      <button class="btn small" id="bugSelAll">全选</button>
      <button class="btn small" id="bugSelNone">全不选</button>
      <span class="hint">勾选决定入库范围，没勾的行会记为「跳过」</span>
      <span class="spacer"></span>
      <button class="btn primary" id="bugImport" ${selRows ? '' : 'disabled'}>导入选中的 ${selRows} 行</button>
    </div>
    <div id="bugScopeBox">${bugScopeHtml(pv)}</div>
    <div id="bugImportOut"></div>
    <div style="margin-top:10px"><b>③ 前 5 行预览</b></div>
    <div class="table-scroll"><table class="compact"><thead><tr><th>缺陷编号</th><th>项目</th><th>场景</th><th>状态</th><th>等级</th><th>处理人</th><th>标题</th><th>创建时间</th></tr></thead>
    <tbody>${(pv.sample || []).map((r) => `<tr><td class="mono">${esc(r.bugNo)}</td><td>${esc(r.projectName)}</td><td>${esc(r.testScenario)}</td>
      <td>${esc(r.status)}</td><td>${esc(r.severity)}</td><td>${esc(r.handler || '未指定')}</td><td>${esc(r.title)}</td><td class="hint">${esc(r.createdAtSrc)}</td></tr>`).join('')}</tbody></table></div>`;
  on('bugSelAll', 'click', () => {
    state.bugSelSet = new Set();
    (pv.scopes || []).forEach((p) => (p.scenarios || []).forEach((s) => state.bugSelSet.add(bugScopeKey(p.name, s.name))));
    bugRenderPreview();
  });
  on('bugSelNone', 'click', () => { state.bugSelSet = new Set(); bugRenderPreview(); });
  on('bugImport', 'click', bugDoImport);
  out.querySelectorAll('[data-bscen]').forEach((b) => b.addEventListener('click', () => {
    const k = b.getAttribute('data-bscen');
    if (state.bugSelSet.has(k)) state.bugSelSet.delete(k); else state.bugSelSet.add(k);
    bugRenderPreview();
  }));
  out.querySelectorAll('[data-bproj]').forEach((cb) => cb.addEventListener('change', () => {
    const p = (pv.scopes || []).find((x) => x.name === cb.getAttribute('data-bproj'));
    if (!p) return;
    const all = (p.scenarios || []).every((s) => state.bugSelSet.has(bugScopeKey(p.name, s.name)));
    (p.scenarios || []).forEach((s) => {
      const k = bugScopeKey(p.name, s.name);
      if (all) state.bugSelSet.delete(k); else state.bugSelSet.add(k);
    });
    bugRenderPreview();
  }));
}

async function bugDoImport() {
  const pv = state.bugPreview;
  if (!pv) return;
  const sel = Array.from(state.bugSelSet || []).map((k) => {
    const parts = String(k).split('\u0001');
    return { projectName: parts[0] || '', scenarioName: parts[1] || '' };
  });
  if (!sel.length) return setStatus('请至少勾选一个项目场景', 'err');
  const out = $('bugImportOut');
  out.innerHTML = `<div class="muted small">导入中…（${sel.length} 个项目场景）</div>`;
  try {
    const res = await call('bug/import', { path: state.bugPath || '', fileName: pv.fileName || '', base64: state.bugBase64 || '', selected: sel }, 300000);
    out.innerHTML = `<div class="${res.failed ? 'warnbox' : 'okbox'}" style="margin-top:8px">
      导入完成：总 ${res.total} 行 —— 新增 ${(res.insertedIds || []).length
        ? `<a class="linkcell" href="javascript:void(0)" id="impNewLink" title="看这次新增了哪些"><b>${res.inserted}</b></a>`
        : `<b>${res.inserted}</b>`}、更新 <b>${res.updated}</b>、失败 <b>${res.failed}</b>、跳过 <b>${res.skipped}</b>
      ${(res.errors || []).length ? `<div class="hint mono" style="margin-top:6px">${res.errors.map(esc).join('<br>')}</div>` : ''}</div>`;
    if ((res.insertedIds || []).length) {
      on('impNewLink', 'click', () => bugOpenListModal(`本次新增的 ${res.insertedIds.length} 条缺陷`,
        { ids: res.insertedIds.slice(0, 500) }, '点一行看详情'));
    }
    setStatus('导入完成', 'ok');
    await bugLoadBatches();
  } catch (e) {
    out.innerHTML = `<div class="errbox">导入失败：${esc(e.message)}</div>`;
    setStatus('导入失败：' + e.message, 'err');
  }
}

async function bugLoadBatches() {
  try {
    const res = await call('bug/batches', { page: state.bugBatchPage || 1, pageSize: state.bugBatchPageSize || 20 }, 60000);
    state.bugBatches = res.batches || [];
    state.bugBatchPage = res.page || 1;
    state.bugBatchPages = res.pages || 1;
    state.bugBatchTotal = res.total || 0;
    const tb = $('bugBatchRows');
    if (!tb) return;
    tb.innerHTML = state.bugBatches.length ? state.bugBatches.map((b) => `<tr>
        ${isAdmin() ? `<td><input type="checkbox" data-bpick="${esc(b.id)}" style="width:auto" /></td>` : ''}
        <td class="mono small">${esc(b.fileName)}</td><td>${b.total}</td>
        <td>${b.hasInserted && b.inserted > 0
          ? `<a class="linkcell" href="javascript:void(0)" data-bnew="${esc(b.id)}" title="看这批新增了哪些"><b>${b.inserted}</b></a>`
          : b.inserted}</td><td>${b.updated}</td><td>${b.failed ? '<span class="chip err">' + b.failed + '</span>' : 0}</td><td>${b.skipped}</td>
        <td><span class="badge ${b.status === 'done' ? 'executed' : b.status === 'failed' ? 'failed' : 'pending'}">${esc(b.status)}</span></td>
        <td>${esc(b.createBy)}</td><td class="hint">${esc(b.createdAt)}</td>
        <td>${isAdmin() ? `<button class="btn ghost small danger" data-bdel="${esc(b.id)}">删除批次</button>` : ''}</td></tr>`).join('')
      : `<tr><td colspan="${isAdmin() ? 11 : 10}" class="hint">还没有导入记录：填一个 Excel 路径点「预览」即可开始</td></tr>`;
    // 翻页控件（导入历史也必须有：批次一多，一页 20 条根本翻不到）
    const pager = $('bugBatchPager');
    if (pager) {
      pager.innerHTML = pagerHtml('bugBatch', state.bugBatchPage, state.bugBatchPages, state.bugBatchTotal, state.bugBatchPageSize || 20);
      wirePager('bugBatch', () => bugLoadBatches());
    }
    tb.querySelectorAll('[data-bnew]').forEach((a) => a.addEventListener('click', async (ev) => {
      ev.stopPropagation();
      try {
        const r = await call('bug/batchInserted', { id: a.getAttribute('data-bnew') }, 60000);
        bugOpenListModal(`本批次新增的 ${r.total} 条缺陷`, { ids: (r.ids || []).slice(0, 500) }, '点一行看详情');
      } catch (e) { setStatus('读取新增清单失败：' + e.message, 'err'); }
    }));
    const all = $('bugBatchAll');
    if (all) all.addEventListener('change', () => {
      tb.querySelectorAll('[data-bpick]').forEach((cb) => { cb.checked = all.checked; });
    });
    const delSel = $('bugBatchDelSel');
    if (delSel) delSel.addEventListener('click', async () => {
      const ids = Array.from(tb.querySelectorAll('[data-bpick]')).filter((cb) => cb.checked).map((cb) => cb.getAttribute('data-bpick'));
      if (!ids.length) return setStatus('先勾选要删除的批次', 'err');
      const typed = await askReason('批量删除导入批次',
        `将删除 ${ids.length} 个批次及其导入的缺陷（不可恢复）。输入「删除」确认`, '删除');
      if (typed === null) return;
      if (typed.trim() !== '删除') return setStatus('确认词不对，已取消', 'err');
      try {
        const r = await call('bug/batchDeleteMany', { ids }, 120000);
        setStatus(`已删除 ${r.batches} 个批次：缺陷 ${r.deletedDefects} 行、场景 ${r.deletedScenarios} 个、项目 ${r.deletedProjects} 个`, 'ok');
        await bugLoadBatches();
      } catch (e) { setStatus('批量删除失败：' + e.message, 'err'); }
    });
    tb.querySelectorAll('[data-bdel]').forEach((b) => b.addEventListener('click', async () => {
      const id = b.getAttribute('data-bdel');
      const okTyped = await askReason('删除导入批次', '这个批次导入的缺陷会被一起删除（不可恢复）。输入「删除」确认', '删除');
      if (okTyped === null) return;
      if (okTyped.trim() !== '删除') return setStatus('确认词不对，已取消', 'err');
      try {
        const r = await call('bug/batchDelete', { id }, 120000);
        setStatus(`已删除：缺陷 ${r.deletedDefects} 行、场景 ${r.deletedScenarios} 个、项目 ${r.deletedProjects} 个`, 'ok');
        await bugLoadBatches();
      } catch (e) { setStatus('删除失败：' + e.message, 'err'); }
    }));
  } catch (e) {
    const tb = $('bugBatchRows');
    if (tb) tb.innerHTML = `<tr><td colspan="10" class="errbox">读取导入历史失败：${esc(e.message)}</td></tr>`;
  }
}

/* ---------- ② 缺陷列表 ---------- */
async function bugLoadOptions(force) {
  if (!state.bugOpts || force) state.bugOpts = await call('bug/options', {}, 60000);
  return state.bugOpts;
}

function bugFilterChips(name, values, sel, extraAll) {
  // values 可能是字符串，也可能是 {value,label}（状态/等级/类型是编码，要显示中文）
  const raw = Array.isArray(values) ? values : (values ? [values] : []);
  const items = raw.map((v) => {
    if (v && typeof v === 'object') {
      const val = String(v.value ?? v.code ?? '');
      const lab = String(v.label ?? v.name ?? '').trim();
      return { value: val, label: lab || val };       // label 空就用编码，绝不渲染空白胶囊
    }
    return { value: String(v ?? ''), label: String(v ?? '').trim() };
  }).filter((it) => it.value !== '' || it.label !== '');   // 全空的不渲染
  const empty = items.length === 0;
  return `<div class="filtrow" style="margin:2px 0"><span class="lab">${esc(extraAll || name)}</span>
    <button class="fchip${(sel || []).length ? '' : ' on'}" data-bf="${name}:__all">全部</button>
    ${items.map((it) => `<button class="fchip${(sel || []).indexOf(it.value) >= 0 ? ' on' : ''}" data-bf="${name}:${esc(it.value)}" title="${esc(it.value)}">${esc(it.label)}</button>`).join('')}
    ${empty ? `<span class="chip" title="这一项没有可选项：可能还没导入数据，或后端返回为空">暂无可选项</span>` : ''}
  </div>`;
}

async function renderBugListPage() {
  const body = $('bugBody');
  let opts;
  try { opts = await bugLoadOptions(); }
  catch (e) { body.innerHTML = `<div class="errbox">读取筛选选项失败：${esc(e.message)}</div>`; return; }
  const f = state.bugFilters;
  const names = (opts.scenarios || []).map((s) => s.name).filter((v, i, a) => a.indexOf(v) === i);
  body.innerHTML = `<h3 class="pagehead">${ICON.list}<span>缺陷列表</span></h3>
    <div class="panel">
      ${bugFilterChips('projects', (opts.projects || []).map((x) => x.name || x.id), f.projects, '项目（来自缺陷数据）')}
      ${bugFilterChips('systems', (opts.systems || []).map((x) => x.value || x.name), f.systems, '所属系统')}
      ${bugFilterChips('statuses', opts.statuses, f.statuses, '状态')}
      ${bugFilterChips('severities', opts.severities, f.severities, '严重等级')}
      ${bugFilterChips('types', opts.types, f.types, '缺陷类型')}
      ${bugFilterChips('scenarioNames', names, f.scenarioNames, '测试场景')}
      ${bugFilterChips('handlers', opts.handlers.concat(['未指定']), f.handlers, '处理人（可多选）')}
      <div class="grid2" style="margin-top:8px">
        <label class="field"><span>关键字（编号 / 标题 / 描述 / 提交人）</span>
          <input id="bugKw" type="text" value="${esc(f.keyword || '')}" placeholder="回车搜索" /></label>
        <label class="field"><span>提交时间范围</span>
          <div class="row-actions" style="gap:6px;margin:0">
            ${[[0, '全部'], [7, '近 7 天'], [30, '近 30 天'], [90, '近 90 天']].map(([d, label]) =>
              `<button class="fchip${(f.days || 0) === d ? ' on' : ''}" data-bdays="${d}">${label}</button>`).join('')}
          </div></label>
      </div>
      <div class="row-actions"><button class="btn small" id="bugReset">清空筛选</button>
        <button class="btn small" id="bugOptReload">刷新筛选选项</button>
        <span class="hint">点一行看详情；筛选是「多选」——再点一下取消</span></div>
      ${(!(opts.statuses || []).length && !(opts.severities || []).length)
        ? `<div class="warnbox" style="margin-top:6px">筛选选项是空的（后端返回 0 个可选项）。点「刷新筛选选项」再试；仍为空就把下面这行发我：
            <div class="hint mono" style="word-break:break-all;margin-top:4px">options=${esc(JSON.stringify({ s: (opts.statuses || []).length, sv: (opts.severities || []).length, tp: (opts.types || []).length, tt: (opts.testTypes || []).length, hd: (opts.handlers || []).length, total: opts.total || 0, sample: (opts.statuses || []).slice(0, 2) }))}</div></div>`
        : ''}
    </div>
    <div id="bugListBox"><div class="muted small">加载中…</div></div>
    <div id="bugDetailBox"></div>`;
  body.querySelectorAll('[data-bf]').forEach((b) => b.addEventListener('click', () => {
    const raw = b.getAttribute('data-bf');
    const idx = raw.indexOf(':');
    const name = raw.slice(0, idx), val = raw.slice(idx + 1);
    if (val === '__all') {
      state.bugFilters[name] = [];
    } else {
      const arr = state.bugFilters[name] || [];
      const i = arr.indexOf(val);
      if (i >= 0) arr.splice(i, 1); else arr.push(val);
      state.bugFilters[name] = arr;
    }
    state.bugPage = 1;
    renderBugListPage();
  }));
  body.querySelectorAll('[data-bdays]').forEach((b) => b.addEventListener('click', () => {
    state.bugFilters.days = parseInt(b.getAttribute('data-bdays'), 10) || 0;
    state.bugPage = 1;
    renderBugListPage();
  }));
  on('bugKw', 'change', () => { state.bugFilters.keyword = $('bugKw').value.trim(); state.bugPage = 1; renderBugListPage(); });
  on('bugKw', 'keydown', (ev) => { if (ev.key === 'Enter') { state.bugFilters.keyword = $('bugKw').value.trim(); state.bugPage = 1; renderBugListPage(); } });
  on('bugOptReload', 'click', async () => {
    state.bugOpts = null;
    try { await bugLoadOptions(true); setStatus('筛选选项已重新读取', 'ok'); }
    catch (e) { setStatus('读取失败：' + e.message, 'err'); }
    renderBugListPage();
  });
  on('bugReset', 'click', () => {
    state.bugFilters = { statuses: [], severities: [], types: [], scenarioNames: [], handlers: [], projects: [], systems: [], handler: '', projectId: '', keyword: '', days: 0, phase: '' };
    state.bugPage = 1; renderBugListPage();
  });
  await bugLoadList();
}

async function bugLoadList() {
  const box = $('bugListBox');
  const f = state.bugFilters;
  // 连点几个 chip 会有多个请求在飞：只认最后一次，否则旧响应后到会把刚筛的结果冲掉（看着像“筛选没生效”）
  const seq = (state.bugListSeq = (state.bugListSeq || 0) + 1);
  try {
    const res = await call('bug/list', {
      page: state.bugPage, pageSize: state.bugPageSize,
      statuses: f.statuses, severities: f.severities, types: f.types, scenarioNames: f.scenarioNames,
      handler: '', handlers: f.handlers || [], projects: f.projects || [], systems: f.systems || [],
      projectId: f.projectId, keyword: f.keyword, days: f.days, phase: f.phase,
    }, 60000);
    if (seq !== state.bugListSeq) return;      // 过期响应，丢弃
    state.bugItems = res.items || [];
    state.bugTotal = res.total || 0;
    state.bugPages = res.pages || 1;
    state.bugPage = res.page || 1;
    const active = [];
    const lbl = (arr, opts, name) => { if (!(arr || []).length) return; active.push(name + '：' + arr.map((v) => {
      const hit = (opts || []).find((o) => (o.value || o) === v);
      return hit ? (hit.label || hit.value || v) : v;
    }).join('、')); };
    lbl(f.statuses, (state.bugOpts || {}).statuses, '状态');
    lbl(f.severities, (state.bugOpts || {}).severities, '等级');
    lbl(f.types, (state.bugOpts || {}).types, '类型');
    lbl(f.scenarioNames, ((state.bugOpts || {}).scenarios || []).map((x) => x.name), '场景');
    lbl(f.handlers, (state.bugOpts || {}).handlers, '处理人');
    if (f.keyword) active.push('关键字：' + f.keyword);
    if (f.days) active.push('近 ' + f.days + ' 天');
    box.innerHTML = `<div class="panel-head"><h3>缺陷（${res.total} 条）</h3><span class="hint">按提交时间倒序</span>
      ${active.length ? `<span class="chip info" title="当前生效的筛选条件">筛选：${esc(active.join(' · '))}</span>` : '<span class="hint">未筛选</span>'}
      ${active.length && res.total === 0 ? '<span class="chip err">没有匹配记录，试试取消一个条件</span>' : ''}</div>
      <div class="table-scroll"><table class="compact"><thead><tr>
        <th>缺陷编号</th><th>标题</th><th>项目</th><th>场景</th><th>状态</th><th>等级</th><th>类型</th><th>处理人</th><th>提交人</th><th>提交时间</th></tr></thead>
      <tbody>${state.bugItems.length ? state.bugItems.map((it, i) => `<tr class="clickable" data-brow="${i}">
        <td class="mono">${esc(it.bugNo)}</td><td>${esc(it.title || '')}</td><td>${esc(it.projectName)}</td><td>${esc(it.scenarioName)}</td>
        <td><span class="badge ${it.status === '已关闭' ? 'executed' : it.status === '待处理' ? 'pending' : 'draft'}" title="${esc(it.status || '')}">${esc(it.statusLabel || it.status || '—')}</span></td>
        <td title="${esc(it.severity || '')}">${esc(it.severityLabel || it.severity || '')}</td>
        <td title="${esc(it.bugType || '')}">${esc(it.typeLabel || it.bugType || '')}</td><td>${esc(it.handler || '未指定')}</td>
        <td>${esc(it.submitter || '')}</td><td class="hint">${esc(it.createdAtSrc || '')}</td></tr>`).join('')
        : '<tr><td colspan="10" class="hint">没有符合条件的缺陷：放宽筛选，或先在「缺陷导入」里导一批</td></tr>'}</tbody></table></div>
      ${pagerHtml('bug', state.bugPage, state.bugPages, state.bugTotal, state.bugPageSize)}`;
    wirePager('bug', () => bugLoadList());
    box.querySelectorAll('[data-brow]').forEach((tr) => tr.addEventListener('click', () => {
      bugOpenDetail(state.bugItems, parseInt(tr.getAttribute('data-brow'), 10), () => bugLoadList());
    }));
  } catch (e) {
    box.innerHTML = `<div class="errbox">查询失败：${esc(e.message)}</div>`;
  }
}

/** 用「详情链接模板 + 平台 bugId」拼出可以直接在浏览器打开的地址（没有 bugId 就返回空）。 */
function bugDetailUrl(it) {
  const o = state.bugOpts || {};
  let tpl = o.detailUrl || '';
  if (!tpl || !it) return '';
  const hasBug = !!it.srcId;
  if (!hasBug) {
    // 没有平台 bugId（Excel 导入 / 早期数据）：去掉 bugId 参数，只用 bNo 拼
    tpl = tpl.replace(/([?&])bugId=\{bugId\}&?/g, '$1').replace(/&&/g, '&').replace(/[?&]$/, '');
  }
  return tpl.replace(/\{base\}/g, o.baseUrl || '')
    .replace(/\{bugId\}/g, encodeURIComponent(it.srcId || ''))
    .replace(/\{bugNo\}/g, encodeURIComponent(it.bugNo || ''));
}

/** 缺陷详情弹窗（宽版）：上一条/下一条在“当前这批记录”里翻，不跳页。 */
const BUG_VERDICT_CHOICES = [
  ['D1','功能实现错误','系统实现与明确的需求基线不符，先排除环境与数据原因'],
  ['D2','账务与计算错误','借贷、总分、账实、利息、汇率、费用及尾差是否能对上'],
  ['D3','数据与迁移错误','字段映射、截断、单位、格式或迁移数据不一致'],
  ['D4','接口与联调错误','报文基线、幂等、重发、超时及联调问题'],
  ['D5','性能与容量','功能正确但响应、批量窗口或容量不达基线'],
  ['D6','安全、权限与合规','越权、复核绕过、信息泄露、审计或监管规则问题'],
  ['D7','参数配置错误','程序逻辑无误，参数或配置不符合业务基线'],
  ['R1','需求问题','需求遗漏、歧义或冲突，无法得到唯一结论'],
  ['R2','需求变更','基线冻结后新增或修改，须有变更依据'],
  ['X1','测试理解偏差','实现符合基线，测试理解有误，需引用条款'],
  ['X2','测试方式或用例错误','用例、预期计算或操作步骤错误'],
  ['X3','环境与数据问题','版本、网络、中间件、造数或前置条件问题'],
  ['X4','上游或第三方系统问题','根因在项目范围之外，需有上游证据'],
  ['X5','重复或缺信息','同根因重复提报或缺少定位所需信息'],
  ['X6','非缺陷项','优化建议、按设计实现或超出需求范围']
];

async function bugOpenDetail(list, idx, onSaved) {
  const it = list && list[idx];
  if (!it) return;
  if (!state.bugOpts) { try { await bugLoadOptions(); } catch (e) { } }   // 详情链接模板需要 options
  try { const fresh = await call('bug/get', { id: it.id }, 60000); if (fresh && fresh.id === it.id) Object.assign(it, fresh); } catch (e) { /* 读取失败时沿用已加载详情 */ }
  let chosenVerdict = it.manualVerdict || '';

  const old = document.querySelector('.modal.bugmodal');
  if (old) old.remove();
  const w = document.createElement('div');
  w.className = 'modal bugmodal';
  const kv = (k, v) => `<div class="bugkv"><span class="k">${esc(k)}</span><span class="v" title="${esc(v || '')}">${esc(v || '—')}</span></div>`;
  const block = (title, text) => `<div class="bugblock"><div class="bugblock-t">${esc(title)}</div><div class="bugdesc">${esc((text || '').trim() || '（无）')}</div></div>`;
  w.innerHTML = `<div class="modal-box bugwide">
    <div class="panel-head">
      <h3 class="pagehead">${ICON.bug}<span>${esc(it.bugNo)}</span></h3>
      <span class="chip info">${esc(it.projectName || '—')}${it.scenarioName ? ' / ' + esc(it.scenarioName) : ''}</span>
      <span class="chip" title="${esc(it.status || '')}">${esc(it.statusLabel || it.status || '—')}</span>
      <span class="chip" title="${esc(it.severity || '')}">${esc(it.severityLabel || it.severity || '—')}</span>
      ${it.typeLabel || it.bugType ? `<span class="chip" title="${esc(it.bugType || '')}">${esc(it.typeLabel || it.bugType)}</span>` : ''}
      <span class="spacer"></span>
      <span class="hint">第 ${idx + 1} / ${list.length} 条</span>
      <button class="btn small" id="bdPrev"${idx <= 0 ? ' disabled' : ''}>← 上一条</button>
      <button class="btn small" id="bdNext"${idx >= list.length - 1 ? ' disabled' : ''}>下一条 →</button>
      <button class="btn small" id="bdClose">关闭</button>
    </div>
    <div class="bugtitle">${esc(it.title || '(无标题)')}</div>
    <div class="bugkv-grid">
      ${kv('发现系统', it.foundSystem)}${kv('所属系统', it.belongSystem)}
      ${kv('测试类型', it.testTypeLabel || it.testType)}${kv('处理人', it.handler || '未指定')}
      ${kv('提交人', it.submitter)}${kv('提交时间', it.createdAtSrc)}
      ${kv('测试阶段', it.testPhase)}${kv('最近更新', it.updatedAt)}
    </div>
    ${block('缺陷描述', it.description)}
    ${it.closeNote ? block('结项缺陷说明', it.closeNote) : ''}
    ${it.solution ? block('解决方案', it.solution) : ''}
    <div class="sect" style="margin-top:10px">
      <h4>缺陷定性 <span class="hint">人工确认；只保存到本地缺陷记录，不回写原平台，报告优先使用</span></h4>
      <div id="bdVerdictCards" class="row-actions" style="gap:6px;flex-wrap:wrap"></div>
      <div id="bdVerdictHint" class="hint" style="margin-top:6px"></div>
    </div>
    <div class="grid2" style="margin-top:6px">
      <label class="field"><span>定性依据（可选，便于报告和复核）</span><textarea id="bdVerdictNote" rows="3" placeholder="填写需求条款、排查结论或证据">${esc(it.manualVerdictNote || '')}</textarea></label>
      <label class="field"><span>本地备注（只存审核库，不回写平台）</span><textarea id="bdNote" rows="3">${esc(it.localNote || '')}</textarea></label>
      <label class="field"><span>测试阶段</span><input id="bdPhase" type="text" value="${esc(it.testPhase || '')}" placeholder="例如 SIT-第2轮 / UAT-回归" /></label>
    </div>
    <div class="row-actions">
      <button class="btn primary" id="bdSave">保存到本地</button>
      ${bugDetailUrl(it) ? `<button class="btn" id="bdOpen" title="${esc(bugDetailUrl(it))}">${ICON.book}<span>在浏览器打开这个缺陷 ↗</span></button>` : '<span class="chip" title="没有配置详情链接模板">未配置平台链接</span>'}
      ${bugDetailUrl(it) && !it.srcId ? '<span class="chip" title="这条缺平台 bugId（Excel 导入或早期数据），只能按缺陷编号打开；重新拉取一次会补上">按编号打开</span>' : ''}
      <button class="btn ghost small" id="bdCopy">复制缺陷编号</button>
      <span class="spacer"></span>
      <span class="hint">导入于 ${esc(it.importedAt || '')}</span>
    </div>
  </div>`;
  document.body.appendChild(w);
  const drawVerdicts = () => {
    const cards = w.querySelector('#bdVerdictCards');
    cards.innerHTML = [['','未定性 / 使用自动初判','清除人工定性后，报告恢复自动初判']].concat(BUG_VERDICT_CHOICES)
      .map(([code,label,rule]) => `<button type="button" class="fchip${chosenVerdict === code ? ' on' : ''}" data-bv="${esc(code)}" title="${esc(rule)}">${esc(code)} ${esc(label)}</button>`).join('');
    const current = BUG_VERDICT_CHOICES.find(x => x[0] === chosenVerdict);
    w.querySelector('#bdVerdictHint').textContent = current ? current[0] + ' ' + current[1] + '：' + current[2] : '未保存人工定性，生成报告时使用自动初判。';
    cards.querySelectorAll('[data-bv]').forEach(b => b.addEventListener('click', () => { chosenVerdict = b.getAttribute('data-bv'); drawVerdicts(); }));
  };
  drawVerdicts();
  const close = () => w.remove();
  w.addEventListener('mousedown', (ev) => { if (ev.target === w) close(); });
  w.addEventListener('keydown', (ev) => {
    if (ev.key === 'Escape') close();
    if (/^(INPUT|TEXTAREA|SELECT)$/.test((ev.target || {}).tagName || '')) return;
    if (ev.key === 'ArrowLeft' && idx > 0) { close(); bugOpenDetail(list, idx - 1, onSaved); }
    if (ev.key === 'ArrowRight' && idx < list.length - 1) { close(); bugOpenDetail(list, idx + 1, onSaved); }
  });
  w.querySelector('#bdClose').addEventListener('click', close);
  const prev = w.querySelector('#bdPrev');
  if (prev && idx > 0) prev.addEventListener('click', () => { close(); bugOpenDetail(list, idx - 1, onSaved); });
  const next = w.querySelector('#bdNext');
  if (next && idx < list.length - 1) next.addEventListener('click', () => { close(); bugOpenDetail(list, idx + 1, onSaved); });
  w.querySelector('#bdCopy').addEventListener('click', async () => {
    try { await navigator.clipboard.writeText(it.bugNo); setStatus('已复制 ' + it.bugNo, 'ok'); }
    catch (e) { setStatus('复制失败，请手工选择', 'err'); }
  });
  const openBtn = w.querySelector('#bdOpen');
  if (openBtn) openBtn.addEventListener('click', async () => {
    const url = bugDetailUrl(it);
    let opened = false;
    try { opened = !!window.open(url, '_blank', 'noopener'); } catch (e) { opened = false; }
    if (!opened) {
      try { await navigator.clipboard.writeText(url); } catch (e) { }
      setStatus('浏览器没被唤起，链接已复制：' + url, 'ok');
    }
  });
  w.querySelector('#bdSave').addEventListener('click', async () => {
    const note = w.querySelector('#bdNote').value;
    const phase = w.querySelector('#bdPhase').value.trim();
    try {
      const manualVerdictNote = w.querySelector('#bdVerdictNote').value;
      await call('bug/update', { id: it.id, localNote: note, testPhase: phase, manualVerdict: chosenVerdict, manualVerdictNote }, 60000);
      it.localNote = note; it.testPhase = phase; it.manualVerdict = chosenVerdict; it.manualVerdictNote = manualVerdictNote;
      setStatus('已保存', 'ok');
      if (typeof onSaved === 'function') onSaved();
    } catch (e) { setStatus('保存失败：' + e.message, 'err'); }
  });
  setTimeout(() => w.focus(), 0);
}

/** 分析/字典里点“某状态/某人” → 弹出该条件下的记录列表（最多 100 条，可继续点开详情）。 */
async function bugOpenListModal(title, params, subtitle) {
  const old = document.querySelector('.modal.bugmodal');
  if (old) old.remove();
  const w = document.createElement('div');
  w.className = 'modal bugmodal';
  w.innerHTML = `<div class="modal-box bugwide">
    <div class="panel-head"><h3 class="pagehead">${ICON.list}<span>${esc(title)}</span></h3>
      ${subtitle ? `<span class="hint">${esc(subtitle)}</span>` : ''}
      <span class="spacer"></span><button class="btn small" id="blClose">关闭</button></div>
    <div id="blBox"><div class="muted small">加载中…</div></div>
  </div>`;
  document.body.appendChild(w);
  const close = () => w.remove();
  w.addEventListener('mousedown', (ev) => { if (ev.target === w) close(); });
  w.querySelector('#blClose').addEventListener('click', close);
  const box = w.querySelector('#blBox');
  try {
    const res = await call('bug/list', Object.assign({ page: 1, pageSize: 100 }, params || {}), 60000);
    const items = res.items || [];
    box.innerHTML = `<div class="hint">共 <b>${res.total}</b> 条${res.total > items.length ? `，这里显示前 ${items.length} 条` : ''}</div>
      <div class="table-scroll"><table class="compact"><thead><tr>
        <th>缺陷编号</th><th>标题</th><th>项目</th><th>状态</th><th>等级</th><th>处理人</th><th>提交时间</th></tr></thead>
      <tbody>${items.length ? items.map((it, i) => `<tr class="clickable" data-bl="${i}">
        <td class="mono">${esc(it.bugNo)}</td><td>${esc(it.title || '')}</td><td>${esc(it.projectName || '')}</td>
        <td title="${esc(it.status || '')}">${esc(it.statusLabel || it.status || '')}</td>
        <td title="${esc(it.severity || '')}">${esc(it.severityLabel || it.severity || '')}</td>
        <td>${esc(it.handler || '未指定')}</td><td class="hint">${esc(it.createdAtSrc || '')}</td></tr>`).join('')
        : '<tr><td colspan="7" class="hint">没有记录</td></tr>'}</tbody></table></div>`;
    box.querySelectorAll('[data-bl]').forEach((tr) => tr.addEventListener('click', () => {
      bugOpenDetail(items, parseInt(tr.getAttribute('data-bl'), 10), null);
    }));
  } catch (e) {
    box.innerHTML = `<div class="errbox">查询失败：${esc(e.message)}</div>`;
  }
}

/** 编码字典：把平台的状态/等级/类型编码（10701、10601…）起个中文名。 */
async function renderBugDict() {
  const body = $('bugBody');
  body.innerHTML = `<h3 class="pagehead">${ICON.book}<span>编码字典</span></h3>
    <div class="panel"><div class="hint">平台接口回的是编码（如状态 <span class="mono">10705</span>、等级 <span class="mono">10708</span>）。在这里给它起中文名，列表/详情/分析就显示中文（原始编码保留在 <span class="mono">title</span> 悬浮提示里，筛选仍按编码查）。</div>
      <div id="bugDictBox"><div class="muted small">加载中…</div></div></div>`;
  await bugLoadDict();
}

async function bugLoadDict() {
  const box = $('bugDictBox');
  if (!box) return;
  let res;
  try { res = await call('bug/dictList', {}, 60000); }
  catch (e) { box.innerHTML = `<div class="errbox">读取字典失败：${esc(e.message)}</div>`; return; }
  const rows = res.rows || [];
  const observed = res.observed || [];
  const KIND_CN = { status: '缺陷状态', severity: '严重等级', type: '缺陷类型', testtype: '测试类型' };
  const kindSec = (kind) => {
    const mine = rows.filter((r) => r.kind === kind);
    const miss = observed.filter((o) => o.kind === kind).map((o) => o.code);
    const codes = Array.from(new Set(mine.map((r) => r.code).concat(miss)));
    if (!codes.length) return `<div class="sect"><h4>${KIND_CN[kind]}</h4><div class="hint">数据里还没有这种编码</div></div>`;
    return `<div class="sect"><h4>${KIND_CN[kind]}（${codes.length} 个编码）</h4>
      <div class="table-scroll"><table class="compact"><thead><tr><th style="width:18%">编码</th><th style="width:40%">中文名</th><th></th></tr></thead>
      <tbody>${codes.map((code) => {
        const hit = mine.find((r) => r.code === code);
        return `<tr><td class="mono">${esc(code)}</td>
          <td><input data-dlabel="${kind}:${esc(code)}" type="text" value="${esc(hit ? hit.label : '')}" placeholder="例如 待处理 / 严重" /></td>
          <td>${hit ? `<button class="btn ghost small danger" data-ddel="${esc(hit.id)}">删除</button>` : '<span class="chip">待命名</span>'}</td></tr>`;
      }).join('')}</tbody></table></div>
      <div class="row-actions"><button class="btn primary small" data-dsave="${kind}">保存${KIND_CN[kind]}</button>
        <span class="hint">只保存填了中文名的行；同一个编码可以随时改</span></div>
      <div class="row-actions" style="margin-top:6px;gap:6px;align-items:flex-end">
        <label class="field" style="margin:0"><span>新增编码</span><input data-dnewcode="${kind}" type="text" placeholder="编码，如 10706" style="max-width:150px" /></label>
        <label class="field" style="margin:0"><span>中文名</span><input data-dnewlabel="${kind}" type="text" placeholder="如 处理中" style="max-width:180px" /></label>
        <button class="btn small" data-dadd="${kind}">＋ 添加</button>
        <span class="spacer"></span>
        <button class="btn small" data-dimport="${kind}">批量粘贴导入</button>
      </div>
      <div id="dictImp-${kind}" class="hidden" style="margin-top:6px">
        <label class="field"><span>每行一条：编码=中文名（也支持逗号/制表符分隔），已存在的会覆盖</span>
          <textarea data-dimpbox="${kind}" rows="4" placeholder="10705=待处理&#10;10706=处理中&#10;10708=严重"></textarea></label>
        <div class="row-actions"><button class="btn primary small" data-dimpgo="${kind}">导入</button>
          <span class="hint">用于把平台的一整份字典一次性贴进来</span></div>
      </div></div>`;
  };
  box.innerHTML = kindSec('status') + kindSec('severity') + kindSec('type') + kindSec('testtype');
  box.querySelectorAll('[data-dsave]').forEach((btn) => btn.addEventListener('click', async () => {
    const kind = btn.getAttribute('data-dsave');
    const inputs = Array.from(box.querySelectorAll(`[data-dlabel^="${kind}:"]`));
    let n = 0, err = '';
    for (const inp of inputs) {
      const label = inp.value.trim();
      if (!label) continue;
      const code = inp.getAttribute('data-dlabel').slice(kind.length + 1);
      try { await call('bug/dictSave', { kind, code, label }, 30000); n++; }
      catch (e) { err = e.message; }
    }
    state.bugOpts = null;          // 让筛选 chip 用上新的中文名
    setStatus(err ? `保存了 ${n} 项，最后一条失败：${err}` : `已保存 ${n} 项`, err ? 'err' : 'ok');
    await bugLoadDict();
  }));
  box.querySelectorAll('[data-dadd]').forEach((btn) => btn.addEventListener('click', async () => {
    const kind = btn.getAttribute('data-dadd');
    const code = (box.querySelector(`[data-dnewcode="${kind}"]`) || {}).value || '';
    const label = (box.querySelector(`[data-dnewlabel="${kind}"]`) || {}).value || '';
    if (!code.trim() || !label.trim()) return setStatus('编码和中文名都要填', 'err');
    try {
      await call('bug/dictSave', { kind, code: code.trim(), label: label.trim() }, 30000);
      state.bugOpts = null;
      setStatus('已添加', 'ok');
      await bugLoadDict();
    } catch (e) { setStatus('添加失败：' + e.message, 'err'); }
  }));
  box.querySelectorAll('[data-dimport]').forEach((btn) => btn.addEventListener('click', () => {
    const kind = btn.getAttribute('data-dimport');
    const el = box.querySelector(`#dictImp-${kind}`);
    if (el) el.classList.toggle('hidden');
  }));
  box.querySelectorAll('[data-dimpgo]').forEach((btn) => btn.addEventListener('click', async () => {
    const kind = btn.getAttribute('data-dimpgo');
    const boxEl = box.querySelector(`[data-dimpbox="${kind}"]`);
    const text = boxEl ? boxEl.value : '';
    if (!text.trim()) return setStatus('先把内容贴进来', 'err');
    try {
      const r = await call('bug/dictImport', { kind, text }, 60000);
      state.bugOpts = null;
      setStatus(`已导入 ${r.saved} 条${r.skipped ? `，跳过 ${r.skipped} 行` : ''}`, 'ok');
      await bugLoadDict();
    } catch (e) { setStatus('导入失败：' + e.message, 'err'); }
  }));
  box.querySelectorAll('[data-ddel]').forEach((btn) => btn.addEventListener('click', async () => {
    try {
      await call('bug/dictDelete', { id: btn.getAttribute('data-ddel') }, 30000);
      state.bugOpts = null;
      setStatus('已删除该映射', 'ok');
      await bugLoadDict();
    } catch (e) { setStatus('删除失败：' + e.message, 'err'); }
  }));
}

/* ---------- ③ 缺陷分析 ---------- */
async function renderBugAnalysis() {
  const body = $('bugBody');
  body.innerHTML = `<h3 class="pagehead">${ICON.chart}<span>缺陷分析</span></h3>
    <div class="panel"><div class="filtrow"><span class="lab">周期</span>
      ${[[1, '今天'], [3, '近 3 天'], [7, '近 7 天'], [30, '近 30 天'], [0, '全部']].map(([d, label]) =>
        `<button class="fchip${(state.bugStatsDays || 0) === d ? ' on' : ''}" data-bsd="${d}">${label}</button>`).join('')}
      <span class="hint">（按缺陷提交时间）</span></div>
      <div id="bugScenFilter" class="filtrow" style="margin-top:6px"><span class="lab">测试场景</span><span class="hint">加载中…</span></div>
      <div id="bugProjFilter" class="filtrow" style="margin-top:4px"><span class="lab">项目</span><span class="hint">加载中…</span></div>
      <div id="bugSysFilter" class="filtrow" style="margin-top:4px"><span class="lab">所属系统</span><span class="hint">加载中…</span></div></div>
    <div id="bugStatsBox"><div class="muted small">加载中…</div></div>
    <div class="panel" style="margin-top:12px">
      <div class="panel-head"><h3>${ICON.book}<span>生成缺陷分析报告</span></h3>
        <span class="hint">用上面的「测试场景 / 项目 / 所属系统」+ 下面的时间段，逐条定性（D1~X6）并输出 HTML 报告</span></div>
      <div class="filtrow" style="margin-top:6px">
        <span class="lab">时间段</span>
        <input type="date" id="bugRepFrom" value="${esc(state.bugRepFrom || '')}" />
        <span class="hint">至</span>
        <input type="date" id="bugRepTo" value="${esc(state.bugRepTo || '')}" />
        <span class="hint">（按缺陷提交时间；留空=不限）</span>
        <label class="inline" style="display:flex;gap:6px;align-items:center;margin-left:8px">
          <input type="checkbox" id="bugRepFetch" ${state.bugRepFetch ? 'checked' : ''} style="width:auto" /> 抓取平台详情
        </label>
        <span class="spacer"></span>
        <button class="btn primary small" id="bugRepGo">生成报告</button>
      </div>
      <div id="bugRepOut" class="hint"></div>
    </div>`;
  let opts = null;
  try { opts = await bugLoadOptions(); } catch (e) { }
  if (opts) {
    // 项目 chips（来自缺陷数据的 distinct 项目）
    const projNames = (opts.projects || []).map((x) => x.name || x.id).filter((v, i, a) => a.indexOf(v) === i);
    if (!state.bugStatsProj) state.bugStatsProj = [];
    if ($('bugProjFilter')) {
      $('bugProjFilter').innerHTML = `<span class="lab">项目</span>
        <button class="fchip${state.bugStatsProj.length ? '' : ' on'}" data-bpj="__all">全部</button>
        ${projNames.map((v) => `<button class="fchip${state.bugStatsProj.indexOf(v) >= 0 ? ' on' : ''}" data-bpj="${esc(v)}" title="${esc(v)}">${esc(v)}</button>`).join('')}`;
      $('bugProjFilter').querySelectorAll('[data-bpj]').forEach((b) => b.addEventListener('click', () => {
        const v = b.getAttribute('data-bpj');
        if (v === '__all') state.bugStatsProj = [];
        else {
          const i = state.bugStatsProj.indexOf(v);
          if (i >= 0) state.bugStatsProj.splice(i, 1); else state.bugStatsProj.push(v);
        }
        renderBugAnalysis();
      }));
    }
    // 所属系统 chips
    const sysNames = (opts.systems || []).map((x) => x.value || x.name).filter((v, i, a) => a.indexOf(v) === i);
    if (!state.bugStatsSys) state.bugStatsSys = [];
    if ($('bugSysFilter')) {
      $('bugSysFilter').innerHTML = `<span class="lab">所属系统</span>
        <button class="fchip${state.bugStatsSys.length ? '' : ' on'}" data-bsy="__all">全部</button>
        ${sysNames.map((v) => `<button class="fchip${state.bugStatsSys.indexOf(v) >= 0 ? ' on' : ''}" data-bsy="${esc(v)}" title="${esc(v)}">${esc(v)}</button>`).join('')}`;
      $('bugSysFilter').querySelectorAll('[data-bsy]').forEach((b) => b.addEventListener('click', () => {
        const v = b.getAttribute('data-bsy');
        if (v === '__all') state.bugStatsSys = [];
        else {
          const i = state.bugStatsSys.indexOf(v);
          if (i >= 0) state.bugStatsSys.splice(i, 1); else state.bugStatsSys.push(v);
        }
        renderBugAnalysis();
      }));
    }
    const names = (opts.scenarios || []).map((s) => s.name).filter((v, i, a) => a.indexOf(v) === i);
    $('bugScenFilter').innerHTML = `<span class="lab">测试场景</span>
      <button class="fchip${state.bugStatsScen.length ? '' : ' on'}" data-bsg="__all">全部</button>
      ${names.map((v) => `<button class="fchip${state.bugStatsScen.indexOf(v) >= 0 ? ' on' : ''}" data-bsg="${esc(v)}">${esc(v)}</button>`).join('')}`;
    $('bugScenFilter').querySelectorAll('[data-bsg]').forEach((b) => b.addEventListener('click', () => {
      const v = b.getAttribute('data-bsg');
      if (v === '__all') state.bugStatsScen = [];
      else {
        const i = state.bugStatsScen.indexOf(v);
        if (i >= 0) state.bugStatsScen.splice(i, 1); else state.bugStatsScen.push(v);
      }
      renderBugAnalysis();
    }));
  }
  body.querySelectorAll('[data-bsd]').forEach((b) => b.addEventListener('click', () => {
    state.bugStatsDays = parseInt(b.getAttribute('data-bsd'), 10) || 0;
    renderBugAnalysis();
  }));
  on('bugRepFrom', 'change', () => { state.bugRepFrom = ($('bugRepFrom') || {}).value || ''; });
  on('bugRepTo', 'change', () => { state.bugRepTo = ($('bugRepTo') || {}).value || ''; });
  on('bugRepFetch', 'change', () => { state.bugRepFetch = !!($('bugRepFetch') || {}).checked; });
  on('bugRepGo', 'click', bugMakeReport);
  await bugLoadStats();
}

/** 生成缺陷分析报告（HTML）：场景/项目/系统沿用分析页已选条件。 */
async function bugMakeReport() {
  const out = $('bugRepOut');
  const btn = $('bugRepGo');
  if (out) out.innerHTML = '生成中…（抓取详情时会逐条请求内网，可能要一会儿）';
  if (btn) btn.disabled = true;
  try {
    const r = await call('bug/report', {
      from: state.bugRepFrom || '', to: state.bugRepTo || '',
      scenarios: state.bugStatsScen || [], projects: state.bugStatsProj || [], systems: state.bugStatsSys || [],
      fetchDetail: !!state.bugRepFetch,
    }, 600000);
    const st = (r.byStatus || []).map((x) => x.name + ' ' + x.count).join(' · ');
    const vd = (r.byVerdict || []).map((x) => x.code + ' ' + x.count).join(' · ');
    if (out) out.innerHTML = `<div class="okbox" style="margin-top:8px">报告已生成：<b>${r.rows}</b> 条缺陷，${Math.round((r.bytes || 0) / 1024)} KB，用时 ${(r.ms / 1000).toFixed(1)}s
        ${r.fetchOk ? `（详情抓取成功 ${r.fetchOk}、失败 ${r.fetchFail}）` : ''}
        <div class="mono small" style="margin-top:4px;word-break:break-all">${esc(r.path)}</div></div>
      <div class="hint" style="margin-top:6px">按状态：${esc(st || '—')}</div>
      <div class="hint">按定性：${esc(vd || '—')}</div>
      <div class="row-actions" style="margin-top:6px"><button class="btn small" id="bugRepCopy">复制报告路径</button></div>`;
    on('bugRepCopy', 'click', async () => {
      try { await navigator.clipboard.writeText(r.path); setStatus('报告路径已复制', 'ok'); } catch (e) { setStatus('复制失败，请手动选择路径', 'err'); }
    });
    setStatus('缺陷分析报告已生成', 'ok');
  } catch (e) {
    if (out) out.innerHTML = `<div class="errbox">生成失败：${esc(e.message)}</div>`;
    setStatus('生成报告失败：' + e.message, 'err');
  } finally {
    if (btn) btn.disabled = false;
  }
}

function bugDistHtml(title, rows, total, kind) {
  const max = Math.max(1, ...(rows || []).map((r) => r.count));
  // kind：status/severity/type/project/scenario，决定点开时用什么条件去查记录
  return `<div class="panel"><div class="panel-head"><h3>${esc(title)}</h3><span class="hint">${(rows || []).length} 项 · 点一行看记录</span></div>
    ${(rows || []).length ? `<table class="compact"><tbody>${rows.map((r) => `<tr class="clickable" data-dist="${esc(kind || '')}|${esc(r.code || '')}|${esc(r.name || '')}">
      <td style="width:34%"><a class="linkcell" href="javascript:void(0)">${esc(r.name || '未知')}</a>${r.code && r.code !== r.name ? `<span class="hint mono" style="margin-left:6px">${esc(r.code)}</span>` : ''}</td>
      <td style="width:46%">${statsBar(r.count, max)}</td>
      <td style="width:20%;text-align:right"><b>${r.count}</b>${total ? `<span class="hint">（${Math.round(r.count * 100 / total)}%）</span>` : ''}</td></tr>`).join('')}</tbody></table>`
      : '<div class="hint">暂无数据</div>'}</div>`;
}

async function bugLoadStats() {
  const box = $('bugStatsBox');
  if (!box) return;
  try {
    const st = await call('bug/stats', { days: state.bugStatsDays || 0, scenarioNames: state.bugStatsScen,
      projects: state.bugStatsProj || [], systems: state.bugStatsSys || [] }, 120000);
    const h = st.handler || { statusColumns: [], rows: [], total: 0 };
    const scCount = (st.byScenario || []).length;
    box.innerHTML = `
      <div class="grid2" style="margin-top:10px;grid-template-columns:repeat(4,1fr)">
        <div class="panel"><div class="hint">缺陷总数</div><div style="font-size:24px;font-weight:700">${st.total}</div></div>
        <div class="panel"><div class="hint">处理人数</div><div style="font-size:24px;font-weight:700">${h.rows.length}</div></div>
        <div class="panel"><div class="hint">状态种类</div><div style="font-size:24px;font-weight:700">${(h.statusColumns || []).length}</div></div>
        <div class="panel"><div class="hint">涉及场景</div><div style="font-size:24px;font-weight:700">${scCount}</div></div>
      </div>
      <div class="panel" style="margin-top:10px">
        <div class="panel-head"><h3>处理人 × 状态</h3><span class="hint">谁手上还有多少没关；按总数倒序</span></div>
        ${h.rows.length ? `<div class="table-scroll"><table class="compact"><thead><tr><th>处理人</th>
          ${(h.statusColumns || []).map((c) => `<th>${esc(c)}</th>`).join('')}<th>合计</th></tr></thead>
          <tbody>${h.rows.map((r) => `<tr><td><b>${esc(r.handler)}</b></td>
            ${(h.statusColumns || []).map((c, ci) => `<td>${(r.statusCounts[c] || 0) ? `<a class="linkcell" href="javascript:void(0)" data-hsc="${esc(r.handler)}|${esc((h.statusColumnCodes || [])[ci] || c)}">${r.statusCounts[c]}</a>` : 0}</td>`).join('')}
            <td><b>${r.total}</b></td></tr>`).join('')}</tbody>
          <tfoot><tr><td class="hint">合计</td>
            ${(h.statusColumns || []).map((c) => `<td class="hint">${h.rows.reduce((n, r) => n + (r.statusCounts[c] || 0), 0)}</td>`).join('')}
            <td><b>${h.total}</b></td></tr></tfoot></table></div>` : '<div class="hint">暂无数据</div>'}
      </div>
      <div class="grid2" style="margin-top:10px">
        ${bugDistHtml('按状态', st.byStatus, st.total, 'status')}
        ${bugDistHtml('按严重等级', st.bySeverity, st.total, 'severity')}
        ${bugDistHtml('按缺陷类型', st.byBugType, st.total, 'type')}
        ${bugDistHtml('按项目（Top 20）', st.byProject, st.total, 'project')}
        ${bugDistHtml('按测试场景（Top 50）', st.byScenario, st.total, 'scenario')}
        <div class="panel"><div class="panel-head"><h3>按天趋势</h3><span class="hint">最多 90 天</span></div>
          ${(st.trend || []).length ? `<table class="compact"><tbody>${st.trend.map((t) => `<tr>
            <td class="mono" style="width:32%">${esc(t.date)}</td><td style="width:48%">${statsBar(t.count, Math.max(1, ...st.trend.map((x) => x.count)))}</td>
            <td style="width:20%;text-align:right"><b>${t.count}</b></td></tr>`).join('')}</tbody></table>` : '<div class="hint">暂无数据</div>'}</div>
      </div>
      <div class="hint" style="margin-top:8px">口径：总数按缺陷条数；「按项目/场景」是缺陷条数的归集；周期按缺陷提交时间（created_at_src）过滤，不是导入时间。</div>`;
    // 点“某状态/某等级/某处理人” → 弹出对应记录
    const baseParams = () => ({ days: state.bugStatsDays || 0, scenarioNames: state.bugStatsScen });
    box.querySelectorAll('[data-dist]').forEach((tr) => tr.addEventListener('click', () => {
      const raw = tr.getAttribute('data-dist') || '';
      const [kind, code, name] = raw.split('|');
      const p = baseParams();
      let title = name || code;
      if (kind === 'status') p.statuses = [code];
      else if (kind === 'severity') p.severities = [code];
      else if (kind === 'type') p.types = [code];
      else if (kind === 'project') p.projectName = name;
      else if (kind === 'scenario') p.scenarioNames = [name];
      else return;
      bugOpenListModal(title + ' 的缺陷', p, `周期：${state.bugStatsDays ? '近 ' + state.bugStatsDays + ' 天' : '全部'}`);
    }));
    box.querySelectorAll('[data-hsc]').forEach((a) => a.addEventListener('click', () => {
      const [handler, status] = (a.getAttribute('data-hsc') || '').split('|');
      const p = baseParams();
      p.handler = handler === '未指定' ? '未指定' : handler;
      if (status && status !== '未知') p.statuses = [status];
      bugOpenListModal(`${handler} · ${status}`, p, '按处理人×状态');
    }));
  } catch (e) {
    box.innerHTML = `<div class="errbox">统计失败：${esc(e.message)}</div>`;
  }
}

/* ---------- ③' 缺陷日报 ---------- */
function bugDailyInit() {
  const t = new Date();
  const today = t.getFullYear() + '-' + String(t.getMonth() + 1).padStart(2, '0') + '-' + String(t.getDate()).padStart(2, '0');
  if (!state.bugDailyFrom) state.bugDailyFrom = today;
  if (!state.bugDailyTo) state.bugDailyTo = today;
  if (state.bugDailyScn === undefined) state.bugDailyScn = '';
  if (!state.bugDailyProj) state.bugDailyProj = [];
  if (!state.bugDailySys) state.bugDailySys = [];
  if (!state.bugDailyGroupBy) state.bugDailyGroupBy = 'project';
}

async function renderBugDaily() {
  bugDailyInit();
  const body = $('bugBody');
  let opts = { scenarios: [] };
  try { opts = await bugLoadOptions(); } catch (e) { }
  const names = Array.from(new Set((opts.scenarios || []).map((x) => x.name).filter((x) => x))).sort();
  const isToday = state.bugDailyFrom === state.bugDailyTo;
  body.innerHTML = `<h3 class="pagehead">${ICON.chart}<span>缺陷日报</span></h3>
    <div class="panel">
      <label class="field"><span>① 选择测试场景（单选）</span></label>
      <div class="row-actions" id="bdScnChips" style="gap:6px">
        ${names.length ? names.map((n) => `<button class="fchip${state.bugDailyScn === n ? ' on' : ''}" data-bdscn="${esc(n)}" title="${esc(n)}">${esc(n)}</button>`).join('')
          : '<span class="hint">没有场景：先在「缺陷导入 / 内网拉取」里导一批数据</span>'}
      </div>
      <label class="field" style="margin-top:8px"><span>② 选择项目（可多选；不选 = 全部项目）</span></label>
      <div class="row-actions" id="bdProjChips" style="gap:6px">
        ${(opts.projects || []).map((x) => x.name || x.id).filter((v, i, a) => a.indexOf(v) === i).map((n) =>
          `<button class="fchip${state.bugDailyProj.indexOf(n) >= 0 ? ' on' : ''}" data-bdpj="${esc(n)}" title="${esc(n)}">${esc(n)}</button>`).join('')
          || '<span class="hint">没有项目：先导入/拉取缺陷数据</span>'}
      </div>
      <label class="field" style="margin-top:8px"><span>③ 选择所属系统（可多选；不选 = 全部系统）</span></label>
      <div class="row-actions" id="bdSysChips" style="gap:6px">
        ${(opts.systems || []).map((x) => x.value || x.name).filter((v, i, a) => a.indexOf(v) === i).map((n) =>
          `<button class="fchip${state.bugDailySys.indexOf(n) >= 0 ? ' on' : ''}" data-bdsy="${esc(n)}" title="${esc(n)}">${esc(n)}</button>`).join('')
          || '<span class="hint">数据里没有所属系统</span>'}
      </div>
      <div class="grid2" style="margin-top:8px">
        <label class="field"><span>④ 统计维度（日报里每个分组按哪个维度列一行）</span>
          <div class="row-actions" style="gap:6px;margin:0">
            <button class="fchip${state.bugDailyGroupBy === 'project' ? ' on' : ''}" data-bdgb="project">按项目</button>
            <button class="fchip${state.bugDailyGroupBy === 'system' ? ' on' : ''}" data-bdgb="system">按所属系统</button>
          </div></label>
        <label class="field"><span>⑤ 日期（今天 = 两个日期相同；时间段请改起止）</span>
          <div class="row-actions" style="gap:6px;margin:0">
            <button class="fchip${isToday ? ' on' : ''}" id="bdToday">今天</button>
            <input type="date" id="bdFrom" value="${esc(state.bugDailyFrom)}" />
            <span class="hint">至</span>
            <input type="date" id="bdTo" value="${esc(state.bugDailyTo)}" />
          </div></label>
        <label class="field"><span>&nbsp;</span>
          <div class="row-actions" style="margin:0"><button class="btn primary" id="bdRun">生成日报</button>
            <span class="hint">口径：累计=该场景全部缺陷；核心=处理人在用户管理里存在</span></div></label>
      </div>
    </div>
    <div id="bdOut"></div>`;
  body.querySelectorAll('[data-bdscn]').forEach((b) => b.addEventListener('click', () => {
    state.bugDailyScn = b.getAttribute('data-bdscn');
    renderBugDaily();
  }));
  body.querySelectorAll('[data-bdsy]').forEach((b) => b.addEventListener('click', () => {
    const v = b.getAttribute('data-bdsy');
    const i = state.bugDailySys.indexOf(v);
    if (i >= 0) state.bugDailySys.splice(i, 1); else state.bugDailySys.push(v);
    renderBugDaily();
  }));
  body.querySelectorAll('[data-bdgb]').forEach((b) => b.addEventListener('click', () => {
    state.bugDailyGroupBy = b.getAttribute('data-bdgb');
    renderBugDaily();
  }));
  body.querySelectorAll('[data-bdpj]').forEach((b) => b.addEventListener('click', () => {
    const v = b.getAttribute('data-bdpj');
    const i = state.bugDailyProj.indexOf(v);
    if (i >= 0) state.bugDailyProj.splice(i, 1); else state.bugDailyProj.push(v);
    renderBugDaily();
  }));
  on('bdToday', 'click', () => {
    const t = new Date();
    const today = t.getFullYear() + '-' + String(t.getMonth() + 1).padStart(2, '0') + '-' + String(t.getDate()).padStart(2, '0');
    state.bugDailyFrom = today; state.bugDailyTo = today;
    renderBugDaily();
  });
  on('bdFrom', 'change', () => { state.bugDailyFrom = ($('bdFrom') || {}).value || state.bugDailyFrom; });
  on('bdTo', 'change', () => { state.bugDailyTo = ($('bdTo') || {}).value || state.bugDailyTo; });
  on('bdRun', 'click', bugRunDaily);
}

async function bugRunDaily() {
  const out = $('bdOut');
  if (!out) return;
  if (!state.bugDailyScn) return setStatus('先选一个测试场景', 'err');
  out.innerHTML = '<div class="muted small">汇总中…</div>';
  try {
    const r = await call('bug/daily', {
      scenario: state.bugDailyScn, projects: state.bugDailyProj || [], systems: state.bugDailySys || [],
      groupBy: state.bugDailyGroupBy || 'project',
      from: state.bugDailyFrom, to: state.bugDailyTo,
    }, 120000);
    const a = r.all || {}, p = r.period || {}, pj = r.groups || [], dimName = r.dimName || '项目';
    out.innerHTML = `
      <div class="grid2" style="margin-top:10px;grid-template-columns:repeat(4,1fr)">
        <div class="panel"><div class="hint">累计（所有bug）</div><div style="font-size:22px;font-weight:700">${a.total}</div></div>
        <div class="panel"><div class="hint">涉及${esc(dimName)}</div><div style="font-size:22px;font-weight:700">${pj.length}</div></div>
        <div class="panel"><div class="hint">当天新增</div><div style="font-size:22px;font-weight:700">${p.newAll}</div></div>
        <div class="panel"><div class="hint">当天已关闭</div><div style="font-size:22px;font-weight:700">${p.closed}</div></div>
      </div>
      <div class="panel" style="margin-top:10px">
        <div class="panel-head"><h3>日报文本（可直接复制发群）</h3>
          <span class="hint">生成时间 ${esc(r.asOf)}</span>
          <span class="spacer"></span><button class="btn small" id="bdCopy">复制</button></div>
        <pre class="sql" id="bdText" style="white-space:pre-wrap">${esc(r.text || '')}</pre>
        <div class="hint">口径：① 累计 = 选定场景/项目下全部缺陷，不按时间过滤；② 当天新增按平台创建时间（bPublishTime），当天已关闭/待解决按当前状态 + 平台更新时间（bUpdateTime，缺失时退回创建时间）；③ 项目列表来自缺陷数据里出现过的项目。</div>
      </div>
      <div class="grid2" style="margin-top:10px">
        <div class="panel"><div class="panel-head"><h3>按${esc(dimName)}（${pj.length}）</h3><span class="hint">累计 / 当天</span></div>
          ${pj.length ? `<div class="table-scroll"><table class="compact"><thead><tr>
            <th>${esc(dimName)}</th><th>共</th><th>关闭</th><th>废弃</th><th>待解决</th><th>当天新增</th><th>当天已关闭</th></tr></thead>
            <tbody>${pj.map((x) => `<tr><td title="${esc(x.name)}">${esc(x.name)}</td><td><b>${x.total}</b></td>
              <td>${x.closed}</td><td>${x.discarded}</td><td>${x.todo}</td><td>${x.newIn}</td><td>${x.closedIn}</td></tr>`).join('')}</tbody></table></div>`
            : '<div class="hint">无</div>'}</div>
        <div class="panel"><div class="panel-head"><h3>累计按状态</h3></div>
          ${(a.byStatus || []).length ? `<table class="compact"><tbody>${a.byStatus.map((x) => `<tr><td>${esc(x.label || x.code)}</td>
            <td style="text-align:right"><b>${x.count}</b></td></tr>`).join('')}</tbody></table>` : '<div class="hint">无</div>'}</div>
      </div>`;
    on('bdCopy', 'click', async () => {
      try { await navigator.clipboard.writeText(r.text || ''); setStatus('日报文本已复制', 'ok'); }
      catch (e) { setStatus('复制失败，请手工选择文本', 'err'); }
    });
    setStatus('日报已生成', 'ok');
  } catch (e) {
    out.innerHTML = `<div class="errbox">生成失败：${esc(e.message)}</div>`;
    setStatus('生成失败：' + e.message, 'err');
  }
}

/* ---------- ④ 内网拉取 ---------- */
async function renderBugPull() {
  const body = $('bugBody');
  body.innerHTML = `<h3 class="pagehead">${ICON.cloudDown}<span>内网缺陷拉取</span></h3>
    <div class="panel"><div class="muted small">加载配置…</div></div>`;
  let cfg;
  try { cfg = await call('bug/pullConfig', {}, 60000); }
  catch (e) { body.innerHTML = `<div class="errbox">读取配置失败：${esc(e.message)}</div>`; return; }
  state.bugPull = cfg;
  // 后端是否真的在跑：宿主在侧车没起来时会回空结果，界面上只显示“后端返回空结果”，很难判断
  let hb = null;
  try { hb = await call('health/ping', {}, 8000); } catch (e) { hb = null; }
  const hbChip = hb
    ? `<span class="chip ok">后端 v${esc(hb.version || '?')}</span><span class="hint mono">${esc(hb.logPath || '')}</span>`
    : '<span class="chip err">后端没在运行</span><span class="hint">关掉 DBX（含托盘）重新打开再试</span>';
  body.innerHTML = `<h3 class="pagehead">${ICON.cloudDown}<span>内网缺陷拉取</span></h3>
    <div class="panel">
      <div class="panel-head"><h3>① 用 curl 一键回填（可选）</h3><span class="hint">浏览器里对导出接口「Copy as cURL」整段粘贴即可，只取 Bearer 与分页/项目条件，不保存 Cookie</span></div>
      <label class="field"><span>curl 文本</span><textarea id="bugCurl" rows="4" spellcheck="false" placeholder="curl 'http://db.example.com/prod-api/defect/bug/list?pageNum=1&pageSize=10000' -H 'authorization: Bearer eyJ...'"></textarea></label>
      <div class="row-actions"><button class="btn" id="bugCurlParse">解析并回填</button>
        <span class="hint">Token 会被加密后存进审核库的 bug_config，不回显明文</span></div>
    </div>
    <div class="panel" style="margin-top:10px">
      <div class="panel-head"><h3>①' 粘贴一条缺陷详情地址，自动生成「打开平台缺陷」的链接模板</h3>
        <span class="hint">在浏览器里随便打开一个缺陷详情页，把地址栏整段复制过来</span></div>
      <div class="row-actions" style="gap:8px;align-items:flex-end">
        <label class="field" style="margin:0;flex:1;min-width:320px"><span>缺陷详情 URL</span>
          <input id="bugDetailUrlIn" type="text" spellcheck="false" placeholder="http://db.example.com/test/defect/bugDetail?bugId=…&amp;bNo=BUG-…&amp;fresh=true" /></label>
        <button class="btn" id="bugUrlParse">解析并回填模板</button>
      </div>
      <div id="bugUrlParseOut" class="hint"></div>
    </div>
    <div class="panel" style="margin-top:10px">
      <div class="panel-head"><h3>② 拉取配置</h3>
        <span class="chip ${cfg.tokenSet ? 'ok' : ''}">${cfg.tokenSet ? 'Token 已保存 ' + esc(cfg.tokenPreview) : '还没有 Token'}</span></div>
      <div class="grid2">
        <label class="field"><span>内网地址</span><input id="bugBase" type="text" spellcheck="false" value="${esc(cfg.baseUrl || '')}" /></label>
        <label class="field"><span>Bearer Token（留空 = 保持原值）</span>
          <input id="bugToken" type="password" spellcheck="false" placeholder="${cfg.tokenSet ? '已保存，留空不改' : '粘贴 JWT（不含 Bearer 前缀也可以）'}" /></label>
        <label class="field"><span>pageNum</span><input id="bugPageNo" type="number" min="1" value="${cfg.pageNum || 1}" /></label>
        <label class="field"><span>pageSize（导出 xlsx 时用；列表接口固定 200 条/页翻页）</span><input id="bugPageSz" type="number" min="1" value="${cfg.pageSize || 10000}" /></label>
        <label class="field"><span>项目筛选 bPName（留空 = 全部；写项目名/编号片段，如 0630、核心）</span><input id="bugBp" type="text" value="${esc(cfg.bpName || '')}" /></label>
        <label class="field"><span>缺陷详情链接模板（点开原平台缺陷页用；支持 {base} {bugId} {bugNo}）</span>
          <input id="bugDetailUrl" type="text" spellcheck="false" value="${esc(cfg.detailUrl || '')}" placeholder="{base}/test/defect/bugDetail?bugId={bugId}&amp;bNo={bugNo}&amp;fresh=true" /></label>
        <label class="field"><span>定时自动拉取（只在本机生效，默认关闭；开启后由<b>独立后台进程</b>执行，并登记<b>开机自启</b> —— 关掉 DBX、重启电脑都会继续拉；平台会话是滑动过期，请求不断就不会失效）</span>
          <div class="row-actions" style="gap:8px;margin:0">
            <label class="inline" style="display:flex;gap:6px;align-items:center"><input type="checkbox" id="bugAuto" ${cfg.autoEnabled ? 'checked' : ''} style="width:auto" /> 开启</label>
            <span class="hint">每</span><input id="bugAutoMin" type="number" min="1" max="1440" value="${cfg.autoMinutes || 10}" style="max-width:90px" /><span class="hint">分钟拉一次（默认 10，改完点保存）</span>
            ${cfg.autoEnabled && cfg.autoOperator ? `<span class="chip">本机开启人：${esc(cfg.autoOperator)}</span>` : ''}
          </div></label>
        <label class="field"><span>自动续期（可选）：平台登录账号 / 口令 —— token 失效时用它自动换新 token</span>
          <div class="row-actions" style="gap:8px;margin:0">
            <input id="bugLoginUser" type="text" spellcheck="false" placeholder="平台账号（如 eu4001）" value="${esc(cfg.loginUser || '')}" style="max-width:180px" />
            <input id="bugLoginPwd" type="password" spellcheck="false" placeholder="${cfg.loginPwdSet ? '已保存，留空不改' : '平台口令'}" style="max-width:180px" />
            <button class="btn small" id="bugRelogin">立即续期</button>
            <span class="hint">${cfg.autoRelogin ? '<span class="chip ok">已配置</span> 失效后会自动换 token' : '没配也能用：失效时手动重新粘贴 curl 即可'}</span>
          </div></label>
      </div>
      <div class="row-actions">
        <button class="btn" id="bugPullSave">保存配置</button>
        <button class="btn primary" id="bugPullRun">${ICON.cloudDown}<span>立即拉取并导入</span></button>
        <button class="btn" id="bugProbe">${ICON.check}<span>测试列表接口（不写库）</span></button>
        <span class="hint">优先走列表接口（/prod-api/defect/bug/list 分页 JSON，200 条/页）→ 按缺陷编号 upsert；列表接口不通会自动退回「导出 → 下载 xlsx」。重复的算更新，不会重复建单</span>
      </div>
      ${cfg.lastState === 'token_expired' ? `<div class="errbox"><b>Token 已失效</b>${cfg.lastRunAt ? '（' + esc(cfg.lastRunAt) + '）' : ''}：${esc(cfg.lastResult || '平台拒绝认证')}<br>
        处理：① 浏览器重新登录 → 对接口 Copy as cURL → 上面粘贴解析；② 或填好「自动登录账号/口令」后点「立即续期」${cfg.autoRelogin ? '（已配置，可直接点）' : ''}。</div>` : ''}
      <div class="hint">${cfg.lastRunAt ? `上次拉取：${esc(cfg.lastRunAt)} · ${cfg.lastState === 'done' ? '成功' : cfg.lastState === 'token_expired' ? 'Token 失效' : '失败'}${cfg.lastResult ? '（' + esc(cfg.lastResult) + '）' : ''}` : '还没有拉取记录'}
        ${cfg.autostart && cfg.autostart.registered ? ' · <span class="chip ok">开机自启已登记</span>' : (cfg.autoEnabled ? ' · <span class="chip err">开机自启未登记：重启电脑后不会自动拉，token 会过期</span>' : '')}</div>
      <div class="row-actions">${hbChip}<button class="btn small" id="bugPullLog">${ICON.book}<span>查看拉取日志</span></button></div>
      <div id="bugLogOut"></div>
      <div id="bugPullOut"></div>
      <div id="bugProbeOut"></div>
    </div>`;
  on('bugCurlParse', 'click', async () => {
    const curl = $('bugCurl').value.trim();
    if (!curl) return setStatus('先把 curl 粘进来', 'err');
    try {
      const r = await call('bug/pullParseCurl', { curl }, 60000);
      if (r.baseUrl) $('bugBase').value = r.baseUrl;
      if (r.bearerToken) $('bugToken').value = r.bearerToken;
      if (r.pageNum) $('bugPageNo').value = r.pageNum;
      if (r.pageSize) $('bugPageSz').value = r.pageSize;
      $('bugBp').value = r.bpName || '';
      const small = r.pageSize && r.pageSize < 1000;
      setStatus(small
        ? `已回填，但 curl 里 pageSize=${r.pageSize}（只会拉 ${r.pageSize} 行），建议把 pageSize 改成 10000 再保存`
        : '已回填，确认后点「保存配置」', small ? 'err' : 'ok');
    } catch (e) { setStatus('解析失败：' + e.message, 'err'); }
  });
  on('bugUrlParse', 'click', async () => {
    const url = ($('bugDetailUrlIn') || {}).value || '';
    const box = $('bugUrlParseOut');
    if (!url.trim()) return setStatus('先把缺陷详情地址粘进来', 'err');
    try {
      const r = await call('bug/pullParseUrl', { url }, 30000);
      if ($('bugBase') && r.baseUrl) $('bugBase').value = r.baseUrl;
      if ($('bugDetailUrl')) $('bugDetailUrl').value = r.detailUrl;
      if (box) box.innerHTML = `已解析：<span class="mono">${esc(r.detailUrl)}</span>${r.bugId ? `（bugId=${esc(r.bugId)}）` : ''}`;
      setStatus('模板已回填，记得点「保存配置」', 'ok');
    } catch (e) {
      if (box) box.innerHTML = `<span class="errbox">解析失败：${esc(e.message)}</span>`;
      setStatus('解析失败：' + e.message, 'err');
    }
  });
  on('bugPullSave', 'click', async () => {
    try {
      const r = await call('bug/pullSave', {
        baseUrl: $('bugBase').value.trim(), bearerToken: $('bugToken').value.trim(),
        pageNum: parseInt($('bugPageNo').value, 10) || 1, pageSize: parseInt($('bugPageSz').value, 10) || 10000,
        bpName: $('bugBp').value.trim(),
        autoEnabled: !!($('bugAuto') && $('bugAuto').checked),
        autoMinutes: parseInt($('bugAutoMin') && $('bugAutoMin').value, 10) || 10,
        detailUrl: $('bugDetailUrl') ? $('bugDetailUrl').value.trim() : '',
        loginUser: $('bugLoginUser') ? $('bugLoginUser').value.trim() : '',
        loginPwd: $('bugLoginPwd') ? $('bugLoginPwd').value : '',
      }, 60000);
      setStatus('配置已保存（自动拉取只在本机生效）', 'ok');
      state.bugOpts = null;          // 详情链接模板/环境可能变了，重新拉一次 options
      $('bugToken').value = '';
      await renderBugPull();
    } catch (e) { setStatus('保存失败：' + e.message, 'err'); }
  });
  on('bugRelogin', 'click', async () => {
    try {
      setStatus('正在用账号口令换新 token…');
      const r = await call('bug/pullRelogin', {}, 120000);
      if (r.ok) {
        setStatus('续期成功，已换到新 token（长度 ' + r.tokenLen + '）', 'ok');
      } else {
        setStatus('续期失败：' + ((r.logs || []).slice(-1)[0] || '原因见拉取日志'), 'err');
      }
      const out = $('bugPullOut');
      if (out) out.innerHTML = `<pre class="sql small" style="max-height:180px;overflow:auto">${esc((r.logs || []).join('\n') || '(无日志)')}</pre>`;
    } catch (e) { setStatus('续期失败：' + e.message, 'err'); }
  });
  on('bugPullRun', 'click', bugDoPull);
  on('bugProbe', 'click', bugDoProbe);
  on('bugPullLog', 'click', bugShowLog);
}

/** 拉取日志（bug-pull.log 尾部）：内网用户不用找文件，直接看/复制发给开发。 */
async function bugShowLog() {
  const box = $('bugLogOut');
  if (!box) return;
  box.innerHTML = `<div class="muted small">读取日志…</div>`;
  try {
    const r = await call('bug/pullLog', { maxKb: 64 }, 60000);
    if (!r || !r.exists) {
      box.innerHTML = `<div class="warnbox" style="margin-top:6px">还没有拉取日志（${esc((r && r.path) || '')}）：先点一次「测试列表接口」或「立即拉取」。</div>`;
      return;
    }
    box.innerHTML = `<div class="panel" style="margin-top:8px">
      <div class="panel-head"><h3>拉取日志</h3><span class="hint mono">${esc(r.path)}（共 ${Math.round((r.bytes || 0) / 1024)} KB，显示尾部）</span>
        <span class="spacer"></span><button class="btn small" id="bugLogCopy">复制全部</button><button class="btn small" id="bugLogHide">收起</button></div>
      <pre class="sql" style="max-height:320px;overflow:auto">${esc(r.text || '(空)')}</pre></div>`;
    on('bugLogCopy', 'click', async () => {
      try { await navigator.clipboard.writeText(r.text || ''); setStatus('日志已复制', 'ok'); }
      catch (e) { setStatus('复制失败，请手工选择', 'err'); }
    });
    on('bugLogHide', 'click', () => { box.innerHTML = ''; });
  } catch (e) {
    box.innerHTML = `<div class="errbox" style="margin-top:6px">读取日志失败：${esc(e.message)}</div>`;
  }
}

/** 只打第一页、把原始应答摊开：拉不到数据时用它定位（不写库、不改配置）。 */
async function bugDoProbe() {
  const box = $('bugProbeOut');
  if (!box) return;
  box.innerHTML = `<div class="muted small">请求列表接口第一页…</div>`;
  try {
    const r = await call('bug/pullProbe', {}, 90000);
    const ok = !!r.ok;
    box.innerHTML = `<div class="${ok ? 'okbox' : 'warnbox'}" style="margin-top:8px">
      <b>${ok ? '接口正常，能拿到数据' : '接口没拿到数据'}</b>　HTTP ${esc(r.http || '')} · code ${esc(String(r.code))} · total ${esc(String(r.total))} · 本页 <b>${esc(String(r.rows))}</b> 行
      ${r.hint ? `<div class="hint">${esc(r.hint)}</div>` : ''}
      ${r.msg ? `<div class="hint">msg：${esc(r.msg)}</div>` : ''}
      <div class="hint mono" style="word-break:break-all">${esc(r.url || '')}</div>
      ${r.sample ? `<div class="hint mono" style="word-break:break-all">首行映射：${esc(JSON.stringify(r.sample))}</div>` : ''}
      ${r.cfg ? `<div class="hint mono" style="word-break:break-all">本次使用的配置：地址 ${esc(r.cfg.baseUrl)} · bPName「${esc(r.cfg.bpName || '空')}」 · pageNum ${esc(String(r.cfg.pageNum))} · Token ${esc(r.cfg.tokenPreview || '未设置')}（${esc(String(r.cfg.tokenLen || 0))} 字符）</div>` : ''}
      ${r.noFilter ? `<div class="hint mono">不带 bPName 再查一次：code ${esc(String(r.noFilter.code))} · total ${esc(String(r.noFilter.total))} · 本页 ${esc(String(r.noFilter.rows))}${r.noFilter.error ? '（' + esc(r.noFilter.error) + '）' : ''}</div>` : ''}
      ${r.rawHead ? `<div style="margin-top:6px"><b>原始应答（前 800 字）</b></div><pre class="sql" style="max-height:240px">${esc(r.rawHead)}</pre>` : ''}
      <div class="row-actions" style="margin-top:6px"><button class="btn ghost small" id="bugProbeCopy">复制诊断信息</button></div>
      <div id="bugProbeCopied" class="hint"></div></div>`;
    on('bugProbeCopy', 'click', async () => {
      try {
        await navigator.clipboard.writeText(JSON.stringify(r, null, 1));
        if ($('bugProbeCopied')) $('bugProbeCopied').textContent = '已复制，可直接发给我';
      } catch (e) { setStatus('复制失败，请手工选择文本', 'err'); }
    });
    setStatus(ok ? '接口正常' : '接口没返回数据，看下面的原始应答', ok ? 'ok' : 'err');
  } catch (e) {
    box.innerHTML = `<div class="errbox" style="margin-top:8px">测试失败：${esc(e.message)}</div>`;
  }
}

async function bugDoPull() {
  const out = $('bugPullOut');
  if (!out) return;
  // 先探活：宿主在侧车没起来时只会回“后端返回空结果”，用户看不出是网络问题还是后端没起来
  out.innerHTML = `<div class="muted small">确认后端在运行…</div>`;
  try {
    const ping = await call('health/ping', {}, 8000);
    if (!ping) throw new Error('后端无应答');
  } catch (e) {
    out.innerHTML = `<div class="errbox">后端没在运行，拉取请求发不出去（${esc(e.message)}）。<br>
      请完全退出 DBX（含托盘）后重新打开，再进「缺陷 → 内网拉取」重试；仍不行就把
      <span class="mono">${esc(state.logPath || '插件数据目录\\sidecar.log')}</span> 最后几行发我。</div>`;
    setStatus('后端没在运行', 'err');
    return;
  }
  out.innerHTML = `<div class="muted small">提交拉取任务…</div>`;
  let jobId = '';
  try {
    const st = await call('bug/pullStart', {}, 60000);
    jobId = (st && st.jobId) || '';
  } catch (e) {
    out.innerHTML = `<div class="errbox">发起拉取失败：${esc(e.message)}</div>`;
    setStatus('发起拉取失败：' + e.message, 'err');
    return;
  }
  if (!jobId) {
    out.innerHTML = `<div class="errbox">后端没返回任务号（侧车可能刚被重启）。请把 DBX 完全关掉重开再试。</div>`;
    return;
  }
  let n = 0, fails = 0;
  const tick = async () => {
    n++;
    let s = null;
    try { s = await call('bug/pullStatus', { jobId }, 60000); fails = 0; }
    catch (e) {
      fails++;
      if (fails >= 3) {
        out.innerHTML = `<div class="warnbox">进度读取连续失败（后端可能被重启）：${esc(e.message)}<br>
          已停止轮询；拉取任务可能已在后台跑完，稍后到「缺陷导入 → 导入历史」看批次结果。</div>`;
        return;
      }
      if (n < 600) setTimeout(tick, 2000);
      return;
    }
    if (s.state === 'running') {
      out.innerHTML = `<div class="muted small">${esc(s.message)}（已 ${s.elapsedSec}s）</div>`;
      if (n < 600) setTimeout(tick, 1500);
      return;
    }
    if (s.state === 'lost') {
      out.innerHTML = `<div class="warnbox">${esc(s.message || '任务不存在（后端可能已重启）')}；如已导入，可在「导入历史」核对。</div>`;
      return;
    }
    if (s.state === 'token_expired') {
      out.innerHTML = `<div class="errbox"><b>Token 已失效</b>：${esc(s.error || s.message)}<br>
        处理：浏览器重新登录 → 对接口 Copy as cURL → 上面粘贴解析；或填好「自动登录账号/口令」后点「立即续期」。</div>`;
      setStatus('Token 已失效，需要重新粘贴或续期', 'err');
      return;
    }
    if (s.state === 'error') {
      out.innerHTML = `<div class="errbox">拉取失败：${esc(s.error || s.message)}</div>`;
      setStatus('拉取失败：' + (s.error || ''), 'err');
      return;
    }
    const r = (s.result || {}).import || {};
    const modeTxt = (s.result || {}).mode === 'export' ? '导出 xlsx' : '列表接口';
    const errs = (r.errors || []).slice(0, 5);
    const bad = (r.failed || 0) > 0 || ((r.inserted || 0) + (r.updated || 0) === 0);
    out.innerHTML = `<div class="${bad ? 'warnbox' : 'okbox'}" style="margin-top:8px">
      ${bad ? '⚠ ' : ''}拉取完成（${modeTxt}）：${esc((s.result || {}).fileName || '')} 共 <b>${(s.result || {}).rowCount || 0}</b> 行
      —— 新增 ${(r.insertedIds || []).length ? `<a class="linkcell" href="javascript:void(0)" id="bugNewLink" title="看这次新增了哪些"><b>${r.inserted || 0}</b></a>` : `<b>${r.inserted || 0}</b>`}、
      更新 ${(r.updatedIds || []).length ? `<a class="linkcell" href="javascript:void(0)" id="bugUpdLink" title="看这次更新了哪些"><b>${r.updated || 0}</b></a>` : `<b>${r.updated || 0}</b>`}、
      失败 <b>${r.failed || 0}</b>
      ${errs.length ? `<div class="hint mono" style="margin-top:6px;max-height:160px;overflow:auto">${errs.map(esc).join('<br>')}</div>` : ''}
      ${bad ? '<div class="hint">一行都没入库时先看上面的失败原因；也可以点「测试列表接口」对照原始应答。</div>' : ''}
      <div class="row-actions" style="margin-top:6px"><button class="btn small" id="bugGoList">去缺陷列表查看（清空筛选）</button></div></div>`;
    on('bugNewLink', 'click', () => bugOpenListModal(`本次新增的 ${(r.insertedIds || []).length} 条缺陷`,
      { ids: (r.insertedIds || []).slice(0, 500) }, '点一行看详情'));
    on('bugUpdLink', 'click', () => bugOpenListModal(`本次更新的 ${(r.updatedIds || []).length} 条缺陷`,
      { ids: (r.updatedIds || []).slice(0, 500) }, '点一行看详情'));
    on('bugGoList', 'click', () => {
      state.bugFilters = { statuses: [], severities: [], types: [], scenarioNames: [], handlers: [], projects: [], systems: [], handler: '', projectId: '', keyword: '', days: 0, phase: '' };
      state.bugPage = 1; state.bugTab = 'list'; state.bugDetail = null;
      renderBug();
    });
    setStatus(bad ? `拉取完成，但有 ${r.failed || 0} 行失败` : '拉取导入完成', bad ? 'err' : 'ok');
  };
  tick();
}

const DEMO = {
  user: { username: 'admin', displayName: '张三', roles: ['admin', 'requester', 'approver', 'executor'], enabled: true },
  envs: [
    { id: 'e1', code: 'sit', name: '系统集成测试', level: 'sit', connName: 'demo', dbName: '', requiredApprovals: 1, executorRequired: 1, allowDdl: true, allowDml: true, enabled: true, sortNo: 10, connectionFound: true, forbidPatterns: 'drop database', dbCount: 8, modules: 'dept(4)、cfct(4)' },
    { id: 'e2', code: 'uat', name: '用户验收测试', level: 'uat', connName: 'demo', dbName: '', requiredApprovals: 2, executorRequired: 1, allowDdl: true, allowDml: false, enabled: true, sortNo: 30, connectionFound: true, forbidPatterns: 'drop database;truncate', dbCount: 2, modules: 'dept(1)、cfct(1)' },
    { id: 'e3', code: 'dev', name: '开发环境', level: 'dev', connName: 'demo', dbName: '', requiredApprovals: 0, executorRequired: 0, allowDdl: true, allowDml: true, enabled: true, sortNo: 1, connectionFound: true, forbidPatterns: '', dbCount: 2, modules: 'dept(1)' },
    { id: 'e4', code: 'psit', name: '准集成测试', level: 'psit', connName: 'demo', dbName: '', requiredApprovals: 1, executorRequired: 1, allowDdl: true, allowDml: true, enabled: true, sortNo: 20, connectionFound: true, forbidPatterns: 'drop database', dbCount: 2, modules: 'dept(1)' },
    { id: 'e5', code: '迁移', name: '迁移环境', level: '迁移', connName: 'demo', dbName: '', requiredApprovals: 2, executorRequired: 1, allowDdl: true, allowDml: true, enabled: true, sortNo: 40, connectionFound: true, forbidPatterns: 'drop database', dbCount: 2, modules: 'dept(1)' },
  ],
  requests: [
    { id: 'r1', reqNo: 'SCR-20260921-001', title: 'alter table kdpp_ovdf_catg_defn add column remark varchar(200)', envId: 'e1', envCode: 'sit', dbName: 'apsbattest_deptdb', changeType: 'ddl', risk: 'medium', applicant: '张三', status: 'pending', approvals: 0, createdAt: '2026-09-21 10:12:00', statementCount: 1, reason: '新增备注字段，配合需求 R-2026-118' },
    { id: 'r2', reqNo: 'SCR-20260921-002', title: 'update kdpp_ovdf_catg_defn set remark=\'历史数据\' where remark is null', envId: 'e1', envCode: 'sit', dbName: 'apsbattest_deptdb', changeType: 'dml', risk: 'low', applicant: '李四', status: 'approved', approvals: 1, createdAt: '2026-09-21 09:40:00', statementCount: 1, reason: '数据初始化' },
    { id: 'r4', reqNo: 'SCR-20260921-005', title: 'alter table kcub_corp_mntnc_summary drop column tax_res_code', envId: 'e3', envCode: 'uat', dbName: 'apsbattest_deptdb', changeType: 'ddl', risk: 'high', applicant: '张三', status: 'running', approvals: 1, createdAt: '2026-09-21 11:02:00', statementCount: 1, reason: '清理废弃列', execBy: 'wangwu', execAt: '2026-09-21 11:05:00' },
    { id: 'r5', reqNo: 'SCR-20260920-011', title: 'insert into kapb_outer_trfr_detl_test select * from kapb_outer_trfr_detl', envId: 'e1', envCode: 'sit', dbName: 'apsbattest_deptrd2db', changeType: 'dml', risk: 'medium', applicant: '李四', status: 'failed', approvals: 1, createdAt: '2026-09-20 18:20:00', statementCount: 1, reason: '测试数据构造', execBy: 'wangwu', execAt: '2026-09-20 18:26:00' },
    { id: 'r3', reqNo: 'SCR-20260920-004', title: 'drop table tmp_import_2026', envId: 'e2', envCode: 'prod', dbName: 'apsbizdb', changeType: 'ddl', risk: 'high', applicant: '张三', status: 'rejected', approvals: 0, createdAt: '2026-09-20 16:02:00', statementCount: 1, reason: '清理临时表' },
  ],
};
const DEMO_SQL = "alter table kdpp_ovdf_catg_defn add column remark varchar(200) comment '备注';";
const demoStatements = () => [{ seq: 1, type: 'ALTER', kind: 'ddl', target: 'kdpp_ovdf_catg_defn', preview: DEMO_SQL, flags: ['modify column（改结构，不可回退）'] }];

function demoRows(scope, p) {
  const s = SCOPE_BY_TAB[scope] || scope;
  p = p || {};
  let list = DEMO.requests.slice();
  if (s === 'todo_approve') list = list.filter((r) => r.status === 'pending');
  else if (s === 'todo_execute') list = list.filter((r) => r.status === 'approved');
  else if (s === 'exec_issues') list = list.filter((r) => r.status === 'running' || r.status === 'failed');
  else if (s === 'mine') list = list.filter((r) => r.applicant === DEMO.user.displayName);
  const sts = (p.status || '').split(',').filter((x) => x);
  const ens = (p.envId || '').split(',').filter((x) => x);
  if (sts.length) list = list.filter((r) => sts.indexOf(r.status) >= 0);
  if (ens.length) list = list.filter((r) => ens.indexOf(r.envId) >= 0);
  const size = p.pageSize || 100, page = Math.max(1, p.page || 1);
  const pages = Math.max(1, Math.ceil(list.length / size));
  return { rows: list.slice((page - 1) * size, page * size), total: list.length, page, pageSize: size, pages };
}

async function demoCall(method, p) {
  switch (method) {
    case 'store/status':
      return { configured: true, provider: 'sqlite', describe: '演示模式（本地假数据）', configPath: '(demo)', reachable: true, initialized: true, error: '', sqlitePath: '(demo)', connectionId: '', connectionName: '', database: '', host: '', port: 3306, username: '', hasPassword: false, userCount: 2, missingTables: [] };
    case 'health/ping':
      return { ok: true, version: 'demo', logPath: '(demo) sidecar.log' };
    case 'store/test':
      return { ok: true, version: '8.0.35-demo', databaseExists: true, missingTables: [], userCount: 2, databases: ['apssqlcr', 'apstestdb'], describe: '演示模式' };
    case 'dbx/listConnections':
      return { connections: [{ id: 'c1', name: 'demo', dbType: 'mysql', host: 'db.example.com', port: 3306, username: 'root', hasPassword: true, supported: true }] };
    case 'auth/login':
      return { token: 'demo', user: DEMO.user, store: '演示模式' };
    case 'store/overview':
      return { available: true, userCount: 3, users: [
        { username: 'admin', displayName: '张三', roles: ['admin', 'requester', 'approver', 'executor'] },
        { username: 'lisi', displayName: '李四', roles: ['approver'] },
        { username: 'dba', displayName: 'DBA小王', roles: ['executor'] }],
        flows: [
          { flowNo: 'FLOW-SIT-01', name: 'SIT 变更审批', approverNames: ['李四', '王五'], executorName: 'DBA小王', rule: 'all', requiredVotes: 2 },
          { flowNo: 'FLOW-DEV-01', name: '开发自助', approverNames: ['李四'], executorName: '', rule: 'any', requiredVotes: 1 }] };
    case 'env/list':
      return { envs: DEMO.envs, roles: ['admin', 'requester', 'approver', 'executor'] };
    case 'level/list':
      return { levels: [{ id: 'v1', code: 'dev', sortNo: 90, usedCount: 1 }, { id: 'v2', code: 'sit', sortNo: 90, usedCount: 1 },
                        { id: 'v3', code: 'psit', sortNo: 90, usedCount: 1 }, { id: 'v4', code: 'uat', sortNo: 90, usedCount: 1 },
                        { id: 'v5', code: '迁移', sortNo: 90, usedCount: 0 }] };
    case 'flow/list':
      return { flows: [
        { id: 'fl1', flowNo: 'FLOW-SIT-01', name: 'SIT 变更审批', approverNames: ['李四', '王五'], approverIds: ['u2', 'u3'], executorName: 'DBA小王', executorId: 'u4', rule: 'all', requiredVotes: 2, enabled: true, usedByEnv: true, remark: '' },
        { id: 'fl2', flowNo: 'FLOW-DEV-01', name: '开发自助（任一批准）', approverNames: ['李四'], approverIds: ['u2'], executorName: '', executorId: '', rule: 'any', requiredVotes: 1, enabled: true, usedByEnv: false, remark: '' }] };
    case 'env/dbs':
      return { dbs: (p.envId === 'e1'
        ? [
            { id: 'd1', envId: 'e1', moduleCode: 'dept', moduleName: '存款', dbName: 'apsbattest_deptrd1db', shard: 1, connName: '', flowId: 'fl1', flowName: 'SIT 变更审批（FLOW-SIT-01）', enabled: true, sortNo: 10 },
            { id: 'd2', envId: 'e1', moduleCode: 'dept', moduleName: '存款', dbName: 'apsbattest_deptrd2db', shard: 2, connName: '', flowId: 'fl1', flowName: 'SIT 变更审批（FLOW-SIT-01）', enabled: true, sortNo: 10 },
            { id: 'd3', envId: 'e1', moduleCode: 'dept', moduleName: '存款', dbName: 'apsbattest_deptrd3db', shard: 3, connName: '', enabled: true, sortNo: 10 },
            { id: 'd4', envId: 'e1', moduleCode: 'dept', moduleName: '存款', dbName: 'apsbattest_deptrd4db', shard: 4, connName: '', enabled: true, sortNo: 10 },
            { id: 'd5', envId: 'e1', moduleCode: 'cfct', moduleName: '客户', dbName: 'apsbattest_cfctrd1db', shard: 1, connName: '', enabled: true, sortNo: 20 },
            { id: 'd6', envId: 'e1', moduleCode: 'cfct', moduleName: '客户', dbName: 'apsbattest_cfctrd2db', shard: 2, connName: '', enabled: true, sortNo: 20 },
            { id: 'd7', envId: 'e1', moduleCode: 'cfct', moduleName: '客户', dbName: 'apsbattest_cfctrd3db', shard: 3, connName: '', enabled: true, sortNo: 20 },
            { id: 'd8', envId: 'e1', moduleCode: 'cfct', moduleName: '客户', dbName: 'apsbattest_cfctrd4db', shard: 4, connName: '', enabled: true, sortNo: 20 },
          ]
        : [{ id: 'd9', envId: 'e2', moduleCode: 'dept', moduleName: '存款', dbName: 'apsbizdb', shard: 0, connName: 'demo-prod', enabled: true, sortNo: 10 }]) };
    case 'store/schemaCheck':
      return { pluginVersion: 'demo', dbSchemaVersion: 'demo', versionSame: true, needsUpgrade: false,
        missingTables: 0, missingColumns: 0, typeWarnings: 0, indexIssues: 0,
        tables: [{ name: 'scr_request', exists: true, missingColumns: [], extraColumns: [], typeDiff: [] }],
        indexIssuesDetail: [], plan: [], note: '只会执行增量 DDL，不会删列删表。' };
    case 'store/schemaUpgrade':
      return { plan: [], applied: [], after: { pluginVersion: 'demo', dbSchemaVersion: 'demo', versionSame: true, needsUpgrade: false,
        tables: [], indexIssuesDetail: [], plan: [], note: '' } };
    case 'store/exportBundle':
      return { bundle: 'SCR1:DEMO-DEMO-DEMO', includePassword: p.includePassword !== false, host: 'db.example.com', port: 3306,
        user: 'demo', database: 'apssqlcr', provider: 'mysql',
        warning: '这条串里含审核库密码（AES-GCM 混淆，非密钥隔离）：谁拿到它、又装了本插件，就能解出该密码。' };
    case 'store/importBundle':
      return { ok: true, provider: 'mysql', host: 'db.example.com', port: 3306, user: 'demo', database: 'apssqlcr',
        hasPassword: true, reachable: true, error: '', hint: '已导入并试连成功，直接填自己的账号密码登录即可。' };
    case 'env/copy':
      return { ok: true, id: 'ecopy', code: p.code, copiedDbs: p.copyDbs === false ? 0 : 8 };
    case 'env/dbCopy':
      return { ok: true, id: 'dcopy' };
    case 'local/map':
      return {
        localConnections: [{ name: 'demo', host: 'db.example.com', port: 3306, username: 'demo', dbType: 'mysql' }],
        targets: [
          { envCode: 'sit', envName: '系统集成测试', level: 'sit', flowName: '开发常态审批（FLOW-DEV-01）', scope: '继承环境',
            moduleCode: 'dept', moduleName: '存款', dbName: 'apsbattest_deptrd1db', shard: 1, host: 'db.example.com', port: 3306,
            user: 'demo', key: 'db.example.com:3306:demo', alias: 'demo', resolvedConnection: 'demo', how: '映射命中（本机连接映射）', ok: true, error: '', storedPwd: false },
          { envCode: 'sit', envName: '系统集成测试', level: 'sit', flowName: '开发常态审批（FLOW-DEV-01）', scope: '继承环境',
            moduleCode: 'dept', moduleName: '存款', dbName: 'apsbattest_deptrd2db', shard: 2, host: 'db.example.com', port: 3306,
            user: 'demo', key: 'db.example.com:3306:demo', alias: 'demo', resolvedConnection: 'demo', how: '映射命中（本机连接映射）', ok: true, error: '', storedPwd: false },
          { envCode: 'sit', envName: '系统集成测试', level: 'sit', flowName: '开发常态审批（FLOW-DEV-01）', scope: '库单独指定',
            moduleCode: 'cfct', moduleName: '客户', dbName: 'apsbattest_cfctrd1db', shard: 1, host: 'db.example.com', port: 3306,
            user: 'demo2', key: 'db.example.com:3306:demo2', alias: '', resolvedConnection: '', how: '',
            ok: false, error: '本机没有指向该地址的连接；请在下面指定要用哪条本机连接', storedPwd: false },
          { envCode: 'sit', envName: '系统集成测试', level: 'sit', flowName: '开发常态审批（FLOW-DEV-01）', scope: '环境默认',
            moduleCode: '', moduleName: '', dbName: '', shard: 0, host: 'db.example.com', port: 3306, user: 'demo',
            key: 'db.example.com:3306:demo', alias: 'demo', resolvedConnection: 'demo', how: '环境/库里已存密码，不依赖本机连接', ok: true, error: '', storedPwd: true },
          { envCode: 'dev', envName: '开发环境', level: 'dev', flowName: '', scope: '库单独指定',
            moduleCode: 'dept', moduleName: '存款', dbName: 'apsdevdb', shard: 0, host: 'db.example.com', port: 3306,
            user: 'demo', key: 'db.example.com:3306:demo', alias: '', resolvedConnection: 'demo', how: '自动匹配同地址连接', ok: true, error: '', storedPwd: false },
          { envCode: 'dev', envName: '开发环境', level: 'dev', flowName: '', scope: '库单独指定',
            moduleCode: 'cfct', moduleName: '客户', dbName: 'apsdevcfctdb', shard: 0, host: '', port: 3306, user: '',
            key: ':3306', alias: '', resolvedConnection: '', how: '', ok: false, error: '该模块库还没配执行目标（地址/账号）', storedPwd: false }],
      };
    case 'env/tables':
      return {
        env: 'sit', connection: 'demo', host: 'db.example.com:3306',
        tables: ['kdpp_ovdf_catg_defn', 'kdpp_dept_acct', 'kdpp_cust_info', 'kdpp_cust_rel', 'scr_probe_demo'],
        perDb: [{ db: 'apsbattest_deptrd1db', count: 3, tables: [] }],
      };
    case 'env/discoverDbs':
      return { connection: p.connName, host: 'db.example.com:3306', databases: [
        { db: 'apsbattest_deptrd1db', module: 'dept', shard: 1 }, { db: 'apsbattest_deptrd2db', module: 'dept', shard: 2 },
        { db: 'apsbattest_cfctrd1db', module: 'cfct', shard: 1 }, { db: 'apstestdb', module: 'apstest', shard: 0 },
      ] };
    case 'env/databases':
      return { connection: 'demo', databases: ['apsbattest_deptdb', 'apsbattest_cfctdb', 'apstestdb'] };
    case 'request/list': {
      const r = demoRows(p.scope, p);
      return { requests: r.rows, total: r.total, page: r.page, pageSize: r.pageSize, pages: r.pages };
    }
    case 'request/check':
      return {
        changeType: 'ddl', risk: 'medium', statementCount: 1, blocked: [], warnings: ['脚本含 1 条 DDL：MySQL 中 DDL 会隐式提交，无法整体回滚，执行前请务必备份/确认'],
        statements: [{ seq: 1, type: 'ALTER', kind: 'ddl', target: 'kdpp_ovdf_catg_defn', preview: DEMO_SQL, flags: ['modify column（改结构，不可回退）'] }],
        issues: [
          { seq: 0, level: 'warn', message: '第 3 行出现全角标点「，」，MySQL 要用半角 , ; : ( )' },
          { seq: 1, level: 'warn', message: '第 1 条（ALTER）：modify column（改结构，不可回退）' },
        ],
        errorCount: 0, warnCount: 2, targetDbs: ['apsbattest_deptrd1db', 'apsbattest_deptrd2db'],
        dryRun: p.dryRun ? [
          { db: 'apsbattest_deptrd1db', status: 'ok', error: '', ran: 2, skipped: 1, ms: 412,
            statements: [{ seq: 1, type: 'ALTER', status: 'skipped', error: '预演跳过：DDL 会隐式提交', ms: 0 }] },
          { db: 'apsbattest_deptrd2db', status: 'error', error: "Unknown column 'remark2' in 'kdpp_ovdf_catg_defn'", ran: 1, skipped: 1, ms: 388,
            statements: [{ seq: 2, type: 'UPDATE', status: 'error', error: "Unknown column 'remark2'", ms: 12 }] },
        ] : [],
      };
    case 'request/get':
      return {
        request: DEMO.requests.find((r) => r.id === p.id) || DEMO.requests[0],
        sqlText: DEMO_SQL, rollbackSql: 'alter table kdpp_ovdf_catg_defn drop column remark;', sqlHash: 'a1b2c3d4e5f6',
        execResult: '', execAffected: 0,
        analysis: { changeType: 'ddl', risk: 'medium', statementCount: 1, warnings: [], statements: [{ seq: 1, type: 'ALTER', kind: 'ddl', target: 'kdpp_ovdf_catg_defn', preview: DEMO_SQL, flags: [] }] },
        env: DEMO.envs[0], requiredApprovals: 1, approvers: [],
        actions: [{ at: '2026-09-21 10:12:00', actor: '张三', action: 'submit', role: 'requester', comment: '提交申请' }],
        execLogs: [], canApprove: true, canExecute: false, canCancel: true, sqlChanged: false,
      };
    case 'user/list':
      return { users: [DEMO.user, { id: 'u2', username: 'lisi', displayName: '李四', roles: ['requester'], enabled: true, createdAt: '2026-09-20 09:00:00', createdBy: 'admin' }] };
    case 'rollout/list':
      return { rollouts: [{
        id: 'b1', rolloutNo: 'SCRB-20260921-001', title: '批量申请：新增备注字段（sit→uat→prod）', applicant: '张三',
        status: 'active', childCount: 3, createdAt: '2026-09-21 10:20:00', updatedAt: '', abortedAt: '',
        progress: 'sit ✔ → uat ⏳ → prod …',
      }] };
    case 'rollout/check':
      return {
        changeType: 'ddl', risk: 'medium', statementCount: 1, warnings: [], statements: demoStatements(),
        issues: [{ seq: 0, level: 'warn', message: '第 3 行出现全角标点「，」，MySQL 要用半角 , ; : ( )' }],
        errorCount: 0,
        envs: [
          { envId: 'e1', code: 'sit', name: 'SIT 测试环境', moduleCode: 'dept', databases: ['apsbattest_deptrd1db', 'apsbattest_deptrd2db'], level: 'test',
            flowName: 'SIT 变更审批（FLOW-SIT-01）', flowFrom: '模块库绑定', requiredApprovals: 2, executorRequired: 1, connectionFound: true, blocked: [] },
          { envId: 'e2', code: 'prod', name: '生产环境', moduleCode: 'dept', databases: ['apsbizdb'], level: 'prod',
            flowName: '开发自助（任一批准）（FLOW-DEV-01）', flowFrom: '环境默认', requiredApprovals: 1, executorRequired: 1, connectionFound: false, blocked: ['该环境还没选模块'] },
        ],
      };
    case 'rollout/get':
      return {
        rollout: { id: 'b1', rolloutNo: 'SCRB-20260921-001', title: '批量申请：新增备注字段（sit→uat→prod）', applicant: '张三', status: 'active', childCount: 3, createdAt: '2026-09-21 10:20:00', updatedAt: '', abortedAt: '', progress: 'sit ✔ → uat ⏳ → prod …' },
        sqlText: DEMO_SQL, rollbackSql: 'alter table kdpp_ovdf_catg_defn drop column remark;', sqlHash: 'a1b2c3d4e5f6',
        analysis: { changeType: 'ddl', risk: 'medium', statementCount: 1, warnings: [] },
        children: [
          { r: Object.assign({}, DEMO.requests[1], { rolloutsSeq: 1, rolloutSeq: 1, envCode: 'sit', dbName: 'apsbattest_deptdb', status: 'executed', approvals: 1 }), requiredApprovals: 1, execResult: '1 条成功 / 0 条失败，影响行数 0', execAt: '2026-09-21 10:40:00', execBy: 'dba1', execLogCount: 1, blockedBy: null },
          { r: Object.assign({}, DEMO.requests[0], { rolloutSeq: 2, envCode: 'uat', dbName: 'apsbattest_uatdb', status: 'approved', approvals: 1 }), requiredApprovals: 1, execResult: '', execAt: '', execBy: '', execLogCount: 0, blockedBy: null },
          { r: Object.assign({}, DEMO.requests[0], { id: 'r9', reqNo: 'SCR-20260921-009', rolloutSeq: 3, envCode: 'prod', dbName: 'apsbizdb', status: 'pending', approvals: 1 }), requiredApprovals: 2, execResult: '', execAt: '', execBy: '', execLogCount: 0, blockedBy: '批量申请按环境顺序执行：前序环境 uat（第 2 环）当前为 待执行，请先完成或由管理员跳过该环节' },
        ],
        actions: [{ at: '2026-09-21 10:20:00', actor: '张三', action: 'submit', role: 'requester', comment: '批量申请：sit → uat → prod' }],
        canAbort: true, isAdmin: true,
      };
    case 'backup/tables':
      return { provider: 'sqlite', database: '(demo)', tables: [
        { table: 'scr_exec_log', dateColumn: 'at', rows: 128340, oldest: '2024-03-02 09:11:00', error: '' },
        { table: 'scr_action', dateColumn: 'at', rows: 20114, oldest: '2024-05-19 14:02:11', error: '' },
        { table: 'scr_request', dateColumn: 'created_at', rows: 8721, oldest: '2024-05-19 13:58:40', error: '' },
        { table: 'scr_rollout', dateColumn: 'created_at', rows: 512, oldest: '2024-06-01 10:00:00', error: '' },
        { table: 'scr_audit', dateColumn: 'at', rows: 60433, oldest: '2024-02-11 08:30:00', error: '' }],
        backups: [{ table: 'scr_exec_log_20260101_20260101', rows: 20410 }] };
    case 'index/check':
      return { provider: 'sqlite', database: '(demo)', indexIssues: 0, indexIssuesDetail: [], plan: [],
        tables: [{ table: 'scr_request', indexCount: 2, indexes: [{ name: 'scr_request_status_idx', columns: 'status' }, { name: 'scr_request_applicant_idx', columns: 'applicant' }] }] };
    case 'index/optimize':
      return { ok: true, dryRun: !!p.dryRun, provider: 'sqlite', database: '(demo)', statements: ['reindex'],
        applied: p.dryRun ? [] : [{ sql: 'reindex', ok: true, note: '演示模式：未真正执行', error: '' }] };
    case 'audit/list':
      return { audits: [{ at: '2026-09-21 10:12:00', actor: '张三', action: 'requestSubmit', target: 'SCR-20260921-001', detail: 'sit/apsbattest_deptdb；ddl；风险 medium；1 条语句', host: 'DEMO-PC' }] };
    default:
      throw new Error('演示模式不支持：' + method);
  }
}

boot();

const ASSOC_DEFAULT_DIMS = () => ({ today: true, daysOn: false, days: 7, rangeOn: false, from: '', to: '' });

/** 关联调用：读对照表 → 在所选环境所有库查 tb_online_in_log → 生成 HTML 分析报告。 */
async function renderAssocCall() {
  const view = $('view');
  if (!state.assoc) state.assoc = { envs: [], paths: [], cfg: null, job: null, dims: ASSOC_DEFAULT_DIMS(), timeColumn: '', result: null };
  const A = state.assoc;
  view.innerHTML = `<div class="panel-head"><h3 class="pagehead">${ICON.link}<span>关联调用</span></h3>
      <span class="hint">按对照表的 ESB 系统号 + 迁入接口号，核对所选环境是否真的调用过，并统计成功/失败次数</span></div>
    <div class="panel" style="margin-top:10px">
      <div class="panel-head"><h3>① 对照表（Excel）</h3><span class="hint">留空＝使用插件内置的《新核心改造关联系统组_进度跟踪表》</span></div>
      <div class="filtrow">
        <input id="assocPath" type="text" style="min-width:420px;flex:1" spellcheck="false"
          placeholder="留空使用内置表；也可以填本机绝对路径，或点右侧选择文件" value="${esc(A.path || '')}" />
        <button class="btn" id="assocPick">选择文件…</button>
        <input id="assocFile" type="file" accept=".xlsx" class="hidden" />
      </div>
      <div class="hint" id="assocCfgHint">读取中…</div>
    </div>
    <div class="panel" style="margin-top:10px">
      <div class="panel-head"><h3>② 环境（可多选）</h3><span class="hint">会查这些环境下全部模块的所有分片库</span></div>
      <div class="envgrid" id="assocEnvs"><span class="hint">加载中…</span></div>
      <div class="filtrow" style="margin-top:10px"><span class="lab">时间字段</span>
        <input id="assocTimeCol" type="text" spellcheck="false" style="max-width:220px"
          placeholder="留空＝create_time（找不到再自动识别其它时间列）" value="${esc(A.timeColumn || '')}" />
        <span class="hint">目标表没有标准时间列时，可指定 tb_online_in_log 里的日期/时间列</span>
      </div>
    </div>
    <div class="panel" style="margin-top:10px">
      <div class="panel-head"><h3>③ 统计维度（至少选一个，最多三个）</h3></div>
      <div class="filtrow">
        <label class="inline" style="display:flex;gap:6px;align-items:center"><input type="checkbox" id="assocToday" style="width:auto" ${A.dims.today ? 'checked' : ''} /> 当天</label>
        <label class="inline" style="display:flex;gap:6px;align-items:center;margin-left:10px"><input type="checkbox" id="assocDaysOn" style="width:auto" ${A.dims.daysOn ? 'checked' : ''} /> 近</label>
        <input id="assocDays" type="number" min="1" max="365" value="${A.dims.days || 7}" style="max-width:80px" /><span class="hint">天</span>
        <label class="inline" style="display:flex;gap:6px;align-items:center;margin-left:10px"><input type="checkbox" id="assocRangeOn" style="width:auto" ${A.dims.rangeOn ? 'checked' : ''} /> 日期区间</label>
        <input id="assocFrom" type="date" value="${esc(A.dims.from || '')}" />
        <span class="hint">至</span>
        <input id="assocTo" type="date" value="${esc(A.dims.to || '')}" />
        <span class="spacer"></span>
        <button class="btn primary" id="assocGo">开始分析</button>
      </div>
      <div class="filtrow" style="margin-top:8px"><span class="lab">系统号别名</span>
        <textarea id="assocAlias" rows="2" spellcheck="false" style="flex:1;min-width:320px"
          placeholder="每行一个：主系统号=别名1,别名2（例如 0025=00F4）">${esc((state.assoc && state.assoc.aliases) || '0025=00F4')}</textarea>
      </div>
      <div class="hint">判定：tb_online_in_log 里存在该 start_system_id 且 internal_service_code 命中对照表 G 列 → 调用过；response_code='000000' 计成功，其它计失败。别名里的系统号会一起统计（如 0025 同时统计 00F4）。</div>
      <div id="assocOut" style="margin-top:8px"></div>
    </div>`;

  const cfg = A.cfg || (await call('assoc/config', {}, 60000).catch(() => null));
  if (cfg) {
    A.cfg = cfg;
    if (cfg.aliases && !A.aliases) A.aliases = cfg.aliases;
    const hint = $('assocCfgHint');
    if (hint) hint.innerHTML = `内置表：<span class="mono">${esc(cfg.defaultPath || '')}</span>　数据行 <b>${cfg.rows || 0}</b>，系统号 <b>${cfg.systems || 0}</b> 个　${cfg.exists === false ? '<span class="chip err">文件不存在</span>' : '<span class="chip ok">就绪</span>'}`;
  }
  const envs = await call('env/list', {}, 60000).catch(() => ({ envs: [] }));
  A.allEnvs = envs.envs || [];
  const box = $('assocEnvs');
  box.innerHTML = A.allEnvs.map((e) => `<button type="button" class="envcard${A.envs.includes(e.code) ? ' on' : ''}" data-aenv="${esc(e.code)}">
      <span class="code">${esc(e.code)}</span><span class="nm">${esc(e.name || '')}</span>
      <span class="meta">${e.dbCount || 0} 个库</span></button>`).join('') || '<span class="hint">还没有环境</span>';
  box.querySelectorAll('[data-aenv]').forEach((b) => b.addEventListener('click', () => {
    const code = b.getAttribute('data-aenv');
    const i = A.envs.indexOf(code);
    if (i >= 0) A.envs.splice(i, 1); else A.envs.push(code);
    b.classList.toggle('on');
  }));
  $('assocPick').addEventListener('click', () => $('assocFile').click());
  $('assocFile').addEventListener('change', async () => {
    const f = $('assocFile').files && $('assocFile').files[0];
    if (!f) return;
    try {
      setStatus('上传对照表…');
      const b64 = await new Promise((res, rej) => {
        const fr = new FileReader();
        fr.onload = () => res(String(fr.result || '').split(',')[1] || '');
        fr.onerror = rej;
        fr.readAsDataURL(f);
      });
      const r = await call('assoc/upload', { fileName: f.name, base64: b64 }, 120000);
      A.path = r.path;
      $('assocPath').value = r.path;
      setStatus(`已导入对照表：${r.rows} 行 / ${r.systems} 个系统号`, 'ok');
    } catch (e) { setStatus('上传失败：' + e.message, 'err'); }
  });
  $('assocGo').addEventListener('click', assocRun);
  if (A.job) assocPoll();
  if (A.result) assocRenderResult(A.result);
}

function assocReadDims() {
  const A = state.assoc;
  const dims = [];
  if ($('assocToday') && $('assocToday').checked) dims.push({ kind: 'today' });
  if ($('assocDaysOn') && $('assocDaysOn').checked) {
    const n = parseInt(($('assocDays') || {}).value, 10) || 0;
    if (n < 1) throw new Error('近 N 天的 N 必须 ≥ 1');
    dims.push({ kind: 'days', days: n });
  }
  if ($('assocRangeOn') && $('assocRangeOn').checked) {
    const from = ($('assocFrom') || {}).value || '', to = ($('assocTo') || {}).value || '';
    if (!from || !to) throw new Error('日期区间要同时选开始和结束');
    dims.push({ kind: 'range', from, to });
  }
  if (!dims.length) throw new Error('至少选择一个统计维度');
  return dims;
}

async function assocRun() {
  const A = state.assoc;
  const out = $('assocOut');
  let dims;
  try { dims = assocReadDims(); } catch (e) { return setStatus(e.message, 'err'); }
  if (!A.envs.length) return setStatus('请至少选择一个环境', 'err');
  A.dims = { today: !!($('assocToday') || {}).checked, daysOn: !!($('assocDaysOn') || {}).checked,
    days: parseInt(($('assocDays') || {}).value, 10) || 7, rangeOn: !!($('assocRangeOn') || {}).checked,
    from: ($('assocFrom') || {}).value || '', to: ($('assocTo') || {}).value || '' };
  A.timeColumn = ($('assocTimeCol') || {}).value.trim();
  A.path = ($('assocPath') || {}).value.trim();
  try {
    setStatus('提交分析…');
    if (out) out.innerHTML = '<div class="muted small">提交中…</div>';
    const aliases = (($('assocAlias') || {}).value || '').trim();
    A.aliases = aliases;
    const r = await call('assoc/start', { excelPath: A.path, envIds: A.envs.slice(), dims, timeColumn: A.timeColumn, aliases }, 120000);
    A.lastAliases = r.aliases || [];
    A.job = r.jobId; A.result = null;
    assocPoll();
  } catch (e) {
    if (out) out.innerHTML = `<div class="errbox">分析失败：${esc(e.message)}</div>`;
    setStatus('分析失败：' + e.message, 'err');
  }
}

async function assocPoll() {
  const A = state.assoc;
  const out = $('assocOut');
  try {
    const p = await call('assoc/progress', { jobId: A.job }, 60000);
    if (p.state === 'running') {
      if (out) out.innerHTML = `<div class="muted small">${esc(p.message || '分析中…')}（${p.done || 0}/${p.total || 0} 个库）</div>`;
      setTimeout(assocPoll, 1200);
      return;
    }
    A.job = null;
    if (p.state === 'error') {
      if (out) out.innerHTML = `<div class="errbox">分析失败：${esc(p.error || p.message || '')}</div>`;
      setStatus('分析失败', 'err');
      return;
    }
    A.result = p.result || null;
    assocRenderResult(A.result);
    setStatus('分析完成，已生成 HTML 报告', 'ok');
  } catch (e) {
    if (out) out.innerHTML = `<div class="errbox">读取进度失败：${esc(e.message)}</div>`;
  }
}

function assocRenderResult(r) {
  const out = $('assocOut');
  if (!out || !r) return;
  const dims = (r.perDim || []).map((d) => `<span class="chip">${esc(d.label)}：成功 <b>${d.ok}</b> / 失败 <b>${d.fail}</b></span>`).join(' ');
  const envs = (r.perEnv || []).map((e) => `<tr><td>${esc(e.code)}</td><td>${e.dbs}</td><td>${e.hitSystems}</td>
      <td class="hint mono">${esc((e.errors || []).slice(0, 3).map((x) => x.db + '：' + x.msg).join('；') || '—')}${(e.errors || []).length > 3 ? ' …共 ' + e.errors.length + ' 个库报错' : ''}</td></tr>`).join('');
  out.innerHTML = `<div class="okbox">报告已生成：<b>${r.rows}</b> 行明细，系统号 <b>${r.systems}</b> 个，其中已调用 <b>${r.calledSystems}</b> 个，用时 ${(r.ms / 1000).toFixed(1)}s
      <div class="mono small" style="margin-top:4px;word-break:break-all">${esc(r.path)}</div></div>
      <div class="hint" style="margin-top:6px">${dims || '—'}</div>
    ${(state.assoc.lastAliases || []).length ? `<div class="hint">系统号别名：${esc(state.assoc.lastAliases.join('；'))}</div>` : ''}
    ${envs ? `<table class="compact" style="margin-top:8px"><thead><tr><th>环境</th><th>查了库</th><th>命中系统</th><th>异常库</th></tr></thead><tbody>${envs}</tbody></table>` : ''}
    <div class="row-actions" style="margin-top:6px"><button class="btn small" id="assocCopy">复制报告路径</button></div>`;
  on('assocCopy', 'click', async () => {
    try { await navigator.clipboard.writeText(r.path); setStatus('报告路径已复制', 'ok'); }
    catch (e) { setStatus('复制失败，请手动选择路径', 'err'); }
  });
}

/* ================= 批量执行分析 ================= */
async function openBatchPage(ids) {
  const view = $('view');
  state.batchIds = ids.slice();
  state.batchEnv = '';
  state.batchResult = null;
  view.innerHTML = `<div class="panel-head"><h3 class="pagehead">${ICON.batch}<span>批量执行分析</span></h3>
      <span class="spacer"></span><button class="btn small" id="bpBack">← 返回列表</button></div>
    <div id="bpBox"><div class="muted small">读取所选单子…</div></div>`;
  on('bpBack', 'click', () => { state.view = ''; renderList(); });
  const details = [];
  for (const id of ids) {
    try { details.push(await call('request/get', { id }, 60000)); } catch (e) { /* 单张失败跳过 */ }
  }
  state.batchOrders = details;
  // 按环境 id 分组（后端要 envId），显示仍用环境代码
  const groups = {};
  const envLabel = {};
  details.forEach((d) => {
    const k = d.request.envId || d.request.envCode;
    envLabel[k] = envLabel[k] || d.request.envCode;
    (groups[k] = groups[k] || []).push(d);
  });
  const envs = Object.keys(groups);
  const box = $('bpBox');
  box.innerHTML = `<div class="panel"><div class="panel-head"><h3>① 选择环境环节</h3>
      <span class="hint">同一批单子按环境分组；先选一个环节，再对这个环节里的 SQL 做整体检查</span></div>
    <div class="envgrid" id="bpEnvs">${envs.map((k) => `<button type="button" class="envcard" data-benv="${esc(k)}">
        <span class="code">${esc(envLabel[k])}</span><span class="nm">${groups[k].length} 张单</span>
        <span class="meta">${groups[k].reduce((a, d) => a + (d.request.statementCount || 0), 0)} 条语句</span></button>`).join('')
      || '<span class="hint">没有可分析的单子</span>'}</div>
    <div class="row-actions" style="margin-top:10px"><button class="btn primary" id="bpRun" disabled>开始分析</button>
      <span class="hint" id="bpHint">先选一个环境</span></div></div>
    <div id="bpOut" style="margin-top:10px"></div>`;
  box.querySelectorAll('[data-benv]').forEach((b) => b.addEventListener('click', () => {
    state.batchEnv = b.getAttribute('data-benv');
    box.querySelectorAll('[data-benv]').forEach((x) => x.classList.toggle('on', x === b));
    $('bpRun').disabled = false;
    $('bpHint').textContent = `已选环境 ${envLabel[state.batchEnv] || state.batchEnv}（${groups[state.batchEnv].length} 张单）`;
  }));
  on('bpRun', 'click', async () => {
    if (!state.batchEnv) return;
    const out = $('bpOut');
    out.innerHTML = '<div class="muted small">分析中：合并 SQL → 排序 → 语法检查 → 预执行…</div>';
    try {
      const r = await call('request/batchAnalyze', { ids: ids, envId: state.batchEnv, dryRun: true, allowApproved: state.tab === 'execute' }, 300000);
      state.batchResult = r;
      renderBatchResult(r);
    } catch (e) {
      out.innerHTML = `<div class="errbox">分析失败：${esc(e.message)}</div>`;
    }
  });
}

function renderBatchResult(r) {
  const out = $('bpOut');
  if (!out) return;
  const okAll = (r.errorCount || 0) === 0;
  const dry = r.dryRun || [];
  out.innerHTML = `
    <div class="${okAll ? 'okbox' : 'errbox'}">${okAll ? '✔ 整批检查通过' : '✘ 整批存在错误'}：
      ${r.orders.length} 张单 / ${r.ddlCount} 条 DDL + ${r.dmlCount} 条 DML / 涉及 ${r.tableCount} 张表
      ${dry.length ? `　预执行：${dry.map((d) => `${esc(d.db)} ${d.status === 'ok' ? '通过' : '失败'}`).join('、')}` : ''}</div>
    ${(r.warnings || []).length ? `<div class="warnbox">${r.warnings.map(esc).join('<br>')}</div>` : ''}
    ${(r.issues || []).length ? `<div class="panel" style="margin-top:8px"><div class="panel-head"><h3>检核问题（${r.issues.length}）</h3></div>
      <table class="compact"><thead><tr><th>序号</th><th>级别</th><th>说明</th></tr></thead><tbody>
      ${r.issues.map((i) => `<tr><td>${i.seq || '—'}</td><td>${i.level === 'error' ? '<span class="badge rejected">错误</span>' : '<span class="badge pending">提示</span>'}</td><td>${esc(i.message)}</td></tr>`).join('')}
      </tbody></table></div>` : ''}
    <div class="panel" style="margin-top:8px"><div class="panel-head"><h3>执行顺序（按提交时间，从前到后）</h3>
      <span class="hint">批量审批 / 批量执行都按这个顺序推进；同一张表被多张单修改时见上面的提示</span></div>
      <div class="table-scroll"><table class="compact"><thead><tr><th>#</th><th>单号</th><th>类型</th><th>目标表</th><th>语句</th></tr></thead><tbody>
      ${r.statements.map((s) => `<tr><td>${s.seq}</td><td class="mono">${esc(s.reqNo)}</td>
        <td><span class="chip ${s.ddl ? 'info' : ''}">${s.ddl ? 'DDL' : 'DML'} · ${esc(s.type)}</span></td>
        <td class="mono">${esc(s.target || '')}</td><td class="mono small" style="white-space:pre-wrap">${esc(s.sql)}</td></tr>`).join('')}
      </tbody></table></div></div>
    ${(okAll && state.tab === 'approve' && r.checksRecorded) ? `<div class="panel" style="margin-top:8px"><div class="panel-head"><h3>下一步：批量审批</h3>
      <span class="hint">分析全通过才出现；点击后会先弹确认，再逐张记票（不自动执行 SQL）</span></div>
      <div class="row-actions"><button class="btn primary" id="bpApprove">审批这批（${r.orders.filter((o) => o.status === 'pending').length} 张待审批）</button>
        <span class="hint" id="bpApproveHint">按提交时间从前到后逐张记票；批准后进入「待执行」，执行仍需另行确认</span></div>
      <div id="bpApproveOut" style="margin-top:8px"></div></div>` : ''}
    ${(okAll && state.tab === 'execute') ? `<div class="panel" style="margin-top:8px"><div class="panel-head"><h3>下一步：依次执行</h3>
      <span class="hint">严格按提交时间从前到后，一张跑完再跑下一张；任何一张失败立即停止</span></div>
      <div class="row-actions"><button class="btn primary" id="bpExec">依次执行（${r.orders.filter((o) => o.status === 'approved').length} 张待执行）</button>
        <span class="hint">执行会真正改动目标库，请确认顺序无误</span></div>
      <div id="bpExecOut" style="margin-top:8px"></div></div>` : ''}
    ${(state.tab === 'approve' && !r.checksRecorded) ? `<div class="warnbox">本次分析没有完成预执行（目标库连不上或未跑），<b>不记录审批前置检核</b>，因此不能在这里批量审批；请到单据详情逐张「检查语法 / SQL 检核」后再批。</div>` : ''}
    ${dry.length ? `<div class="panel" style="margin-top:8px"><div class="panel-head"><h3>预执行明细</h3></div>
      <table class="compact"><thead><tr><th>库</th><th>结果</th><th>跑了/跳过</th><th>说明</th></tr></thead><tbody>
      ${dry.map((d) => `<tr><td class="mono">${esc(d.db)}</td><td>${d.status === 'ok' ? '<span class="chip ok">通过</span>' : '<span class="chip err">失败</span>'}</td>
        <td>${d.ran} / ${d.skipped}</td><td class="hint">${esc(d.error || '')}</td></tr>`).join('')}</tbody></table></div>` : ''}`;

  const ab = $('bpApprove');
  if (ab) ab.addEventListener('click', async () => {
    const pend = (r.orders || []).filter((o) => o.status === 'pending');
    if (!pend.length) { setStatus('没有待审批的单子', 'err'); return; }
    const pendList = pend.map((o) => '· ' + o.reqNo + '  ' + (o.title || '')).join(' / ');
    const c = await askReason('批量审批确认（' + pend.length + ' 张）',
      '将逐张批准：' + pendList + '。批准后进入「待执行」，不会自动执行 SQL。审批意见（可留空）', '确认批准');
    if (c === null) { setStatus('已取消', ''); return; }
    const out = $('bpApproveOut');
    if (out) out.innerHTML = '<div class="muted small">审批中…</div>';
    try {
      const res = await call('request/batchApprove', { ids: pend.map((o) => o.id), envId: state.batchEnv, comment: c }, 180000);
      const rows = (res.items || []).map((x) => `<tr><td class="mono nw">${esc(x.reqNo)}</td>
        <td>${x.ok ? '<span class="badge executed">已批准</span>' : '<span class="badge failed">跳过/失败</span>'}</td>
        <td class="hint">${esc(x.message || '')}</td></tr>`).join('');
      if (out) out.innerHTML = `<div class="${res.failed ? 'warnbox' : 'okbox'}">批准 ${res.approved} 张${res.failed ? '，未通过 ' + res.failed + ' 张' : ''}</div>
        <table class="compact"><thead><tr><th>单号</th><th>结果</th><th>说明</th></tr></thead><tbody>${rows}</tbody></table>`;
      setStatus(`批量审批完成：批准 ${res.approved} 张${res.failed ? '，失败 ' + res.failed + ' 张' : ''}`, res.failed ? 'err' : 'ok');
      refreshCounts();
    } catch (e) {
      if (out) out.innerHTML = `<div class="errbox">批量审批失败：${esc(e.message)}</div>`;
    }
  });

  const eb = $('bpExec');
  if (eb) eb.addEventListener('click', async () => {
    const q = (r.orders || []).filter((o) => o.status === 'approved');
    if (!q.length) { setStatus('没有待执行的单子', 'err'); return; }
    const brief = q.map((o) => '· ' + o.reqNo + '（' + (o.createdAt || '') + '）').join(' / ');
    const c = await askReason('批量执行确认（' + q.length + ' 张）',
      '将按提交时间依次执行：' + brief + '。任何一张失败会立即停止，后续不再执行。', '确认执行');
    if (c === null) { setStatus('已取消', ''); return; }
    const out = $('bpExecOut');
    const done = [];
    const paint = (note) => {
      if (!out) return;
      const tr = done.map((x) => `<tr><td class="mono nw">${esc(x.reqNo)}</td>
        <td>${x.ok ? '<span class="badge executed">成功</span>' : '<span class="badge failed">失败</span>'}</td>
        <td class="hint">${esc(x.msg || '')}</td></tr>`).join('');
      out.innerHTML = `<div class="hint">${esc(note || '')}</div>
        ${done.length ? `<table class="compact"><thead><tr><th>单号</th><th>结果</th><th>说明</th></tr></thead><tbody>${tr}</tbody></table>` : ''}`;
    };
    paint('准备执行…');
    for (let i = 0; i < q.length; i++) {
      const o = q[i];
      paint(`执行中 ${i + 1}/${q.length}：${o.reqNo}`);
      try {
        await call('request/executeStart', { id: o.id, dryRun: false, stopOnError: true, parallel: curParallel() }, 60000);
      } catch (e) {
        done.push({ reqNo: o.reqNo, ok: false, msg: '启动失败：' + e.message });
        paint('已停止');
        setStatus('批量执行已停止：' + o.reqNo + ' 启动失败', 'err');
        refreshCounts();
        return;
      }
      let st = null;
      for (let n = 0; n < 2400; n++) {
        await new Promise((res) => setTimeout(res, 1500));
        try { st = await call('request/executeStatus', { id: o.id }, 30000); } catch (err) { continue; }
        if (!st || !st.running) break;
        paint(`执行中 ${i + 1}/${q.length}：${o.reqNo} · 库 ${st.dbIndex || 0}/${st.dbTotal || 0} · 第 ${st.seq || 0}/${st.stmtTotal || 0} 条 · 已 ${st.elapsedSec || 0}s`);
      }
      const res = (st && st.result) || {};
      const ok = !!res.ok;
      done.push({ reqNo: o.reqNo, ok, msg: ok ? (res.summary || '已执行') : ((st && st.error) || res.summary || '执行失败') });
      paint(ok ? `已完成 ${i + 1}/${q.length}` : `第 ${i + 1} 张失败，已停止`);
      if (!ok) {
        setStatus('批量执行已停止：' + o.reqNo + ' 执行失败', 'err');
        refreshCounts();
        return;
      }
    }
    setStatus(`批量执行完成：${done.filter((x) => x.ok).length}/${done.length} 张成功`, 'ok');
    paint('全部执行完成');
    refreshCounts();
  });
}
