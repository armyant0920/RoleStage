// RoleStage：在任何網頁挑一個區塊，複製它的結構（不含文字、名字、網址）。
// 從右鍵選單「RoleStage：複製這一頁的畫面結構…」叫出來；只在按的這一頁、這一次執行。
(function () {
  'use strict';
  if (window.__rsPick) return;
  window.__rsPick = true;
  const S = globalThis.RSStructure;
  const Z = 2147483647;
  const box = document.createElement('div');
  box.style.cssText = 'position:fixed;pointer-events:none;border:2px solid #2563eb;background:rgba(37,99,235,.08);z-index:' + Z + ';transition:all .05s;display:none';
  const bar = document.createElement('div');
  bar.setAttribute('data-rs-pick', '');
  bar.style.cssText = 'position:fixed;left:50%;top:12px;transform:translateX(-50%);z-index:' + Z + ';background:#111827;color:#fff;font:14px/1.5 system-ui,sans-serif;padding:10px 14px;border-radius:10px;box-shadow:0 8px 24px rgba(0,0,0,.3);max-width:92vw';
  document.documentElement.append(box, bar);
  let hover = null, picked = null;

  const label = el => el.tagName.toLowerCase() + (el.id ? '#' + el.id : '') + [...el.classList].slice(0, 3).map(c => '.' + c).join('');
  const btn = (text, act) => '<button data-act="' + act + '" style="margin:6px 6px 0 0;padding:4px 10px;border-radius:6px;border:0;background:' + (act === 'copy' ? '#2563eb' : '#374151') + ';color:#fff;cursor:pointer;font:inherit">' + text + '</button>';

  function show(el) {
    if (!el) { box.style.display = 'none'; return; }
    const r = el.getBoundingClientRect();
    Object.assign(box.style, { display: 'block', left: r.left + 'px', top: r.top + 'px', width: r.width + 'px', height: r.height + 'px' });
  }

  function prompt() {
    picked = null;
    bar.innerHTML = '<b>RoleStage：挑選要複製結構的區塊</b><br>把滑鼠移到聊天視窗、對話列表或訊息列表上，點一下選取（Esc 取消）。' +
      '<br>' + btn('複製整頁', 'page') + btn('取消', 'cancel');
  }

  function chosen(el) {
    picked = el;
    show(el);
    const n = el.querySelectorAll('*').length;
    bar.innerHTML = '<b>選取了：</b><code style="color:#93c5fd">' + label(el).replace(/</g, '&lt;') + '</code>（' + n + ' 個元素）' +
      '<br><span style="color:#d1d5db">太小就按「往外一層」，直到框住整個聊天視窗或對話列表。文字、名字、網址會換掉，重複的項目只留前幾個。</span><br>' +
      btn('往外一層', 'up') + btn('往內一層', 'down') + btn('複製這個區塊', 'copy') + btn('重新選', 'again') + btn('取消', 'cancel');
  }

  async function done(el) {
    const text = S.sanitize(el);
    const ok = await S.copy(text);
    bar.innerHTML = ok
      ? '<b>已複製畫面結構</b>（' + text.length + ' 字，已去除文字、名字與網址）。貼給維護擴充功能的人即可。'
      : '<b>沒有複製成功</b>：瀏覽器不允許寫入剪貼簿，請再試一次。';
    show(null);
    setTimeout(stop, 4000);
  }

  function stop() {
    document.removeEventListener('mousemove', onMove, true);
    document.removeEventListener('click', onClick, true);
    document.removeEventListener('keydown', onKey, true);
    box.remove(); bar.remove();
    window.__rsPick = false;
  }

  function onMove(e) {
    if (picked || bar.contains(e.target)) return;
    hover = e.target;
    show(hover);
  }

  function onClick(e) {
    const b = e.target.closest && e.target.closest('[data-act]');
    if (bar.contains(e.target)) {
      e.preventDefault(); e.stopPropagation();
      if (!b) return;
      const act = b.dataset.act;
      if (act === 'cancel') stop();
      else if (act === 'page') done(document.body);
      else if (act === 'again') { prompt(); show(null); }
      else if (act === 'up' && picked && picked.parentElement && picked.parentElement !== document.documentElement) chosen(picked.parentElement);
      else if (act === 'down' && picked && picked.firstElementChild) chosen([...picked.children].sort((x, y) => y.querySelectorAll('*').length - x.querySelectorAll('*').length)[0]);
      else if (act === 'copy' && picked) done(picked);
      return;
    }
    if (picked) return;
    e.preventDefault(); e.stopPropagation();
    chosen(e.target);
  }

  function onKey(e) {
    if (e.key === 'Escape') { e.preventDefault(); stop(); }
  }

  document.addEventListener('mousemove', onMove, true);
  document.addEventListener('click', onClick, true);
  document.addEventListener('keydown', onKey, true);
  prompt();
})();
