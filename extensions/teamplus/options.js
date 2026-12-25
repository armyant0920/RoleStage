'use strict';
const $ = id => document.getElementById(id);
const show = (text, ok) => { $('msg').textContent = text; $('msg').className = ok ? 'ok' : 'err'; };

// 平台清單：和 RoleStage 的平台登記表相同；available 的才有轉接程式
const PLATFORMS = [
  { id: 'teamplus', name: 'Team+', available: true, hint: 'https://tp.example.com/' },
  // Threads 的圖片放在 Meta 的圖片伺服器（不同網址），要另外允許才能下載
  { id: 'threads', name: 'Threads', available: true, hint: 'https://www.threads.com/', extra: ['https://*.cdninstagram.com/*', 'https://*.fbcdn.net/*'], extraFor: /(^|\.)threads\.(com|net)$/ },
  // X 的圖片與影片封面放在 twimg.com
  { id: 'x', name: 'X', available: true, hint: 'https://x.com/', extra: ['https://pbs.twimg.com/*', 'https://video.twimg.com/*'], extraFor: /(^|\.)(x|twitter)\.com$/ },
  { id: 'telegram', name: 'Telegram（規劃中）', available: false, hint: 'https://web.telegram.org/' },
];

// 版本與編號：瀏覽器裡裝了兩份擴充功能時，看編號就知道這是哪一份（和面板上顯示的編號比對）
document.getElementById('about').textContent = chrome.runtime.getManifest().version + '　編號 ' + chrome.runtime.id.slice(0, 8) + '…';

function originPattern(url) {
  const u = new URL(url);
  return u.protocol + '//' + u.hostname + '/*';
}

function addRow(site) {
  const row = document.createElement('div');
  row.className = 'site';
  row.innerHTML = '<select data-platform>' + PLATFORMS.map(p => '<option value="' + p.id + '"' + (p.available ? '' : ' disabled') + '>' + p.name + '</option>').join('') + '</select>' +
    '<input type="text" data-url placeholder="https://…" /><label class="chk" title="停止時這個平台不讀、不存、不送；其他平台照常"><input type="checkbox" data-off />停止</label>' +
    '<button type="button" data-remove title="拿掉">✕</button>';
  const sel = row.querySelector('[data-platform]'), url = row.querySelector('[data-url]');
  sel.value = site && site.platform || 'teamplus';
  url.value = site && site.url || '';
  row.querySelector('[data-off]').checked = !!(site && site.off);
  url.placeholder = (PLATFORMS.find(p => p.id === sel.value) || PLATFORMS[0]).hint;
  sel.addEventListener('change', () => { url.placeholder = (PLATFORMS.find(p => p.id === sel.value) || PLATFORMS[0]).hint; });
  row.querySelector('[data-remove]').addEventListener('click', () => { row.remove(); if (!$('sites').children.length) addRow(); });
  $('sites').appendChild(row);
}

function readSites() {
  return [...$('sites').querySelectorAll('.site')].map(r => ({ platform: r.querySelector('[data-platform]').value, url: r.querySelector('[data-url]').value.trim(), off: r.querySelector('[data-off]').checked })).filter(s => s.url);
}

chrome.storage.local.get(['rsUrl', 'key', 'tpUrl', 'sites', 'allowSwitch'], v => {
  $('rsUrl').value = v.rsUrl || 'http://localhost:5280';
  $('key').value = v.key || '';
  // 舊版只有 Team+ 網址（tpUrl）：搬成平台清單的第一個
  const list = Array.isArray(v.sites) ? v.sites : v.tpUrl ? [{ platform: 'teamplus', url: v.tpUrl }] : [];
  (list.length ? list : [null]).forEach(addRow);
  $('allowSwitch').checked = !!v.allowSwitch;
});

$('addSite').addEventListener('click', () => addRow());

$('save').addEventListener('click', () => {
  const rsUrl = $('rsUrl').value.trim().replace(/\/+$/, '');
  const key = $('key').value.trim();
  const sites = readSites();
  if (sites.length === 0) { show('請至少填一個平台的網址', false); return; }
  let origins;
  try {
    const extra = sites.flatMap(s => {
      const p = PLATFORMS.find(x => x.id === s.platform) || {};
      return p.extra && (!p.extraFor || p.extraFor.test(new URL(s.url).hostname)) ? p.extra : [];
    });
    origins = [...new Set([...sites.map(s => originPattern(s.url)), ...extra, originPattern(rsUrl)])];
  } catch (e) {
    show('請輸入完整的網址（http:// 或 https:// 開頭）', false);
    return;
  }
  // 要在按下的當下請求權限（瀏覽器規定），之後才能存設定
  chrome.permissions.request({ origins }, granted => {
    if (!granted) { show('沒有取得存取權限：擴充功能需要讀平台的網頁版與連到 RoleStage', false); return; }
    const team = sites.find(s => s.platform === 'teamplus');
    chrome.storage.local.set({ rsUrl, key, sites, tpUrl: team ? team.url : '', allowSwitch: $('allowSwitch').checked }, () => {
      chrome.runtime.sendMessage({ type: 'register' }, r => {
        if (r && r.ok && !r.error) show('已儲存。請重新整理那些平台的網頁版。', true);
        else if (r && r.ok) show('已儲存，部分平台沒有註冊：' + r.error, false);
        else show('已儲存，但沒有註冊到平台的頁面：' + ((r && r.error) || '未知的錯誤'), false);
      });
    });
  });
});

$('test').addEventListener('click', () => {
  const rsUrl = $('rsUrl').value.trim().replace(/\/+$/, '');
  const key = $('key').value.trim();
  chrome.storage.local.set({ rsUrl, key }, () => {
    chrome.runtime.sendMessage({ type: 'api', method: 'GET', path: '/api/relay/outbox' }, r => {
      if (r && r.ok) show('連線成功。' + (r.data.paused ? '（代答目前暫停中）' : ''), true);
      else show('連線失敗：' + ((r && r.error) || '未知的錯誤'), false);
    });
  });
});
