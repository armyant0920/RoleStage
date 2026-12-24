// RoleStage 代答（Team+）：背景。替內容腳本呼叫 RoleStage（帶金鑰，不受頁面的 CSP 與 CORS 限制），
// 並依設定把內容腳本註冊到 Team+ 網頁版的網址。
'use strict';

const SCRIPT_ID = 'rs-teamplus';

/** 網址的「協定://主機/*」（不含連接埠：Chrome 的比對規則不分連接埠）。 */
function pattern(url) {
  const u = new URL(url);
  return u.protocol + '//' + u.hostname + '/*';
}

async function register() {
  const { tpUrl } = await chrome.storage.local.get('tpUrl');
  try { await chrome.scripting.unregisterContentScripts({ ids: [SCRIPT_ID] }); } catch (e) { /* 還沒註冊過 */ }
  if (!tpUrl) return { ok: false, error: '還沒有設定 Team+ 網址' };
  const p = pattern(tpUrl);
  if (!(await chrome.permissions.contains({ origins: [p] }))) return { ok: false, error: '還沒有允許存取 ' + p };
  await chrome.scripting.registerContentScripts([{ id: SCRIPT_ID, matches: [p], js: ['sanitize.js', 'content.js'], runAt: 'document_idle' }]);
  return { ok: true };
}

async function callApi(method, path, body) {
  const { rsUrl, key } = await chrome.storage.local.get(['rsUrl', 'key']);
  if (!rsUrl || !key) return { ok: false, status: 0, error: '還沒有設定 RoleStage 網址與金鑰（擴充功能的設定頁）' };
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

/** 下載 Team+ 的相片（頁面裡下載不了時，例如放在另一個網址）：傳回 data URL，8 MB 以內。只下載已允許存取的網址。 */
async function fetchImage(url) {
  try {
    const u = new URL(url);
    if (!(await chrome.permissions.contains({ origins: [u.protocol + '//' + u.hostname + '/*'] }))) return { ok: false };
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
