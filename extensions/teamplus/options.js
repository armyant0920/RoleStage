'use strict';
const $ = id => document.getElementById(id);
const show = (text, ok) => { $('msg').textContent = text; $('msg').className = ok ? 'ok' : 'err'; };

function originPattern(url) {
  const u = new URL(url);
  return u.protocol + '//' + u.hostname + '/*';
}

chrome.storage.local.get(['rsUrl', 'key', 'tpUrl', 'allowSwitch'], v => {
  $('rsUrl').value = v.rsUrl || 'http://localhost:5280';
  $('key').value = v.key || '';
  $('tpUrl').value = v.tpUrl || '';
  $('allowSwitch').checked = !!v.allowSwitch;
});

$('save').addEventListener('click', () => {
  const rsUrl = $('rsUrl').value.trim().replace(/\/+$/, '');
  const key = $('key').value.trim();
  const tpUrl = $('tpUrl').value.trim();
  let origins;
  try {
    origins = [originPattern(tpUrl), originPattern(rsUrl)];
  } catch (e) {
    show('請輸入完整的網址（http:// 或 https:// 開頭）', false);
    return;
  }
  // 要在按下的當下請求權限（瀏覽器規定），之後才能存設定
  chrome.permissions.request({ origins }, granted => {
    if (!granted) { show('沒有取得存取權限：擴充功能需要讀 Team+ 網頁版與連到 RoleStage', false); return; }
    chrome.storage.local.set({ rsUrl, key, tpUrl, allowSwitch: $('allowSwitch').checked }, () => {
      chrome.runtime.sendMessage({ type: 'register' }, r => {
        if (r && r.ok) show('已儲存。請重新整理 Team+ 網頁版。', true);
        else show('已儲存，但沒有註冊到 Team+ 頁面：' + ((r && r.error) || '未知的錯誤'), false);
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
