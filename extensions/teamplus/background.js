// RoleStage 擴充功能：背景。替內容腳本呼叫 RoleStage（帶金鑰，不受頁面的 CSP 與 CORS 限制），
// 並依設定把內容腳本（共用核心加上該平台的轉接程式）註冊到各平台網頁版的網址。
'use strict';

const SCRIPT_PREFIX = 'rs-';
/** 有轉接程式（adapters/<代號>.js）的平台。 */
const ADAPTERS = ['teamplus', 'threads', 'x'];

/** 設定的平台網站；舊版只有 tpUrl（Team+）。 */
async function sites() {
  const v = await chrome.storage.local.get(['sites', 'tpUrl']);
  if (Array.isArray(v.sites)) return v.sites.filter(s => s && s.platform && s.url);
  return v.tpUrl ? [{ platform: 'teamplus', url: v.tpUrl }] : [];
}

/** 網址的「協定://主機/*」（不含連接埠：Chrome 的比對規則不分連接埠）。 */
function pattern(url) {
  const u = new URL(url);
  return u.protocol + '//' + u.hostname + '/*';
}

async function register() {
  const old = (await chrome.scripting.getRegisteredContentScripts()).map(s => s.id).filter(id => id.startsWith(SCRIPT_PREFIX));
  if (old.length) await chrome.scripting.unregisterContentScripts({ ids: old });
  const list = await sites();
  if (list.length === 0) return { ok: false, error: '還沒有設定平台的網址' };
  const errors = [];
  const scripts = [];
  for (const [i, s] of list.entries()) {
    if (!ADAPTERS.includes(s.platform)) { errors.push(s.platform + ' 還沒有轉接程式'); continue; }
    let p;
    try { p = pattern(s.url); } catch (e) { errors.push('網址不正確：' + s.url); continue; }
    if (!(await chrome.permissions.contains({ origins: [p] }))) { errors.push('還沒有允許存取 ' + p); continue; }
    scripts.push({ id: SCRIPT_PREFIX + s.platform + '-' + i, matches: [p], js: ['sanitize.js', 'adapters/' + s.platform + '.js', 'content.js'], runAt: 'document_idle' });
  }
  if (scripts.length) await chrome.scripting.registerContentScripts(scripts);
  return errors.length ? { ok: scripts.length > 0, error: errors.join('；') } : { ok: true };
}

/** 某個平台停止或恢復記錄（設定頁與面板共用）；其他平台不受影響。 */
async function setPlatformOff(platform, off) {
  const list = await sites();
  const next = list.map(s => s.platform === platform ? Object.assign({}, s, { off }) : s);
  await chrome.storage.local.set({ sites: next });
  return { ok: true };
}

async function callApi(method, path, body) {
  const { rsUrl, key } = await chrome.storage.local.get(['rsUrl', 'key']);
  if (!rsUrl || !key) return { ok: false, status: 0, setup: true, error: '這個擴充功能（編號 ' + chrome.runtime.id.slice(0, 8) + '…）還沒有設定 RoleStage 網址與金鑰' };
  try {
    const r = await fetch(rsUrl.replace(/\/+$/, '') + path, {
      method,
      headers: { Authorization: 'Bearer ' + key, 'Content-Type': 'application/json' },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
    const text = await r.text();
    let data = null;
    try { data = text ? JSON.parse(text) : null; } catch (e) { data = null; }
    if (!r.ok) return { ok: false, status: r.status, error: (data && data.title) || ('RoleStage 回應 ' + r.status) };
    return { ok: true, status: r.status, data };
  } catch (e) {
    return { ok: false, status: 0, error: '連不上 RoleStage（' + rsUrl + '）' };
  }
}

/** 下載平台上的圖片（頁面裡下載不了時，例如放在另一個網址）：傳回 data URL，8 MB 以內。只下載已允許存取的網址（沒允許時 permission: true）。 */
async function fetchImage(url) {
  try {
    const u = new URL(url);
    if (!(await chrome.permissions.contains({ origins: [u.protocol + '//' + u.hostname + '/*'] }))) return { ok: false, permission: true };
    const r = await fetch(url, { credentials: 'include' });
    if (!r.ok) return { ok: false };
    const type = (r.headers.get('content-type') || '').split(';')[0];
    if (!type.startsWith('image/')) return { ok: false };
    const buf = new Uint8Array(await r.arrayBuffer());
    if (buf.length > 8_000_000) return { ok: false };
    let bin = '';
    for (let i = 0; i < buf.length; i += 0x8000) bin += String.fromCharCode.apply(null, buf.subarray(i, i + 0x8000));
    return { ok: true, dataUrl: 'data:' + type + ';base64,' + btoa(bin) };
  } catch (e) {
    return { ok: false };
  }
}

chrome.runtime.onMessage.addListener((msg, sender, reply) => {
  if (msg && msg.type === 'image') { fetchImage(msg.url).then(reply); return true; }
  if (msg && msg.type === 'api') { callApi(msg.method, msg.path, msg.body).then(reply); return true; }
  if (msg && msg.type === 'options') { chrome.runtime.openOptionsPage(); reply({ ok: true }); return false; }
  if (msg && msg.type === 'platformOff') { setPlatformOff(msg.platform, !!msg.off).then(reply); return true; }
  if (msg && msg.type === 'register') { register().then(reply, e => reply({ ok: false, error: String(e) })); return true; }
  return false;
});

// 右鍵選單：在任何網頁挑一個區塊、複製它的結構（給維護擴充功能的人看新的通訊軟體怎麼組成）。
// 只用「目前分頁」權限：按了才在這一頁執行，不需要事先允許網站。
const PICK_MENU = 'rs-pick-structure';

function menus() {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({ id: PICK_MENU, title: 'RoleStage：複製這一頁的畫面結構…', contexts: ['all'] });
  });
}

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  if (info.menuItemId !== PICK_MENU || !tab || tab.id === undefined) return;
  try {
    await chrome.scripting.executeScript({ target: { tabId: tab.id }, files: ['sanitize.js', 'pick.js'] });
  } catch (e) {
    // chrome:// 頁面、擴充功能商店、別的擴充功能的頁面（例如 LINE 的 Chrome 版）不允許放程式進去
    chrome.action.setBadgeText({ tabId: tab.id, text: '不行' });
    chrome.action.setTitle({ tabId: tab.id, title: '這一頁不允許擴充功能執行（瀏覽器內建頁面或別的擴充功能的頁面）' });
    setTimeout(() => chrome.action.setBadgeText({ tabId: tab.id, text: '' }), 4000);
  }
});

chrome.runtime.onInstalled.addListener(() => { register(); menus(); });
chrome.runtime.onStartup.addListener(() => { register(); menus(); });
chrome.action.onClicked.addListener(() => chrome.runtime.openOptionsPage());
