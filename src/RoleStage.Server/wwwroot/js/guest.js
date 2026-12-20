// 邀請連結進來的人看的對話頁（成品受試模式的受試者與觀察員畫面）。
// 參與者：看公開對話、發言、附圖、收回自己的訊息。觀察員：另外看得到代表角色的私密內容，可以對他耳語。
(function () {
  'use strict';
  const boot = JSON.parse(document.getElementById('g-boot').textContent);
  const API = '/api/stages/' + boot.id + '/guest';
  const $ = s => document.querySelector(s);
  const esc = s => String(s == null ? '' : s).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const tm = d => new Date(d).toLocaleTimeString('zh-TW', { hour: '2-digit', minute: '2-digit' });
  let V = null, last = 0, msgs = [], pend = [], sideKey = '';

  async function call(method, path, body) {
    const r = await fetch(API + path, { method, credentials: 'same-origin', headers: { 'X-RoleStage': '1', ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}) }, body: body !== undefined ? JSON.stringify(body) : undefined });
    if (r.status === 204) return null;
    const j = await r.json().catch(() => null);
    if (!r.ok) throw new Error((j && (j.title || j.code)) || ('HTTP ' + r.status));
    return j;
  }
  function toast(msg, bad) { const e = $('#g-error'); e.textContent = msg; e.className = 'status ' + (bad ? 'bad' : 'ok'); clearTimeout(toast.t); toast.t = setTimeout(() => { e.textContent = ''; }, 5000); }
  const imgs = ids => ids && ids.length ? '<div class="imgs">' + ids.map(id => '<a href="' + API + '/images/' + id + '" target="_blank"><img src="' + API + '/images/' + id + '" alt="附圖" loading="lazy" /></a>').join('') + '</div>' : '';

  function render() {
    const obs = V.me.kind === 'observer';
    $('#g-name').textContent = V.name;
    document.title = V.name + '｜RoleStage';
    $('#g-status').textContent = V.status === 'Open' ? '進行中' : '已結束';
    $('#g-status').className = 'pill ' + (V.status === 'Open' ? 'on' : '');
    const a = V.activity, names = id => (V.roles.find(r => r.id === id) || {}).name || '';
    $('#g-activity').textContent = a.thinking.length ? a.thinking.map(names).join('、') + ' 正在想…' : a.busy ? '對話進行中…' : '';
    $('#g-me').textContent = obs ? '你是觀察員，代表角色「' + V.me.roleName + '」。你的耳語只有這個角色知道，其他人看不到。' : '你在這場對話中是「' + V.me.name + '」。';
    $('#g-topic').textContent = V.topic || '（沒有場景說明）';
    // 對話（觀察員另外看到角色的內心獨白與自己的耳語）
    const items = msgs.map(m => ({ t: m.createdAt, m }));
    if (obs && V.private) {
      for (const x of V.private.thoughts) items.push({ t: x.createdAt, th: x });
      for (const x of V.private.whispers) items.push({ t: x.createdAt, w: x });
    }
    items.sort((x, y) => new Date(x.t) - new Date(y.t));
    const log = $('#g-log'), atEnd = log.scrollHeight - log.scrollTop - log.clientHeight < 80;
    log.innerHTML = items.map(it => {
      if (it.th) return '<div class="thought"><b>' + esc(V.me.roleName) + ' 心裡想：</b>' + esc(it.th.text) + '</div>';
      if (it.w) return '<div class="msg sys">你的耳語' + (it.w.once ? '（只影響下一次發言）' : '（之後都記得）') + '：' + esc(it.w.text) + '</div>';
      const m = it.m;
      if (m.retracted) return '<div class="msg sys">' + esc(m.name) + ' 收回了一則訊息</div>';
      const cls = 'msg' + (m.kind === 'Human' ? ' human' : m.kind === 'Narration' ? ' narr' : '');
      const color = m.kind === 'Role' && m.color ? ' style="border-left-color:' + esc(m.color) + '"' : '';
      const who = esc(m.name) + (m.mine ? '（你）' : obs && m.roleId === V.me.roleId ? '（你代表的角色）' : '');
      return '<div class="' + cls + '"' + color + '><span class="who">' + who + '</span><span class="t">' + tm(m.createdAt) + '</span>' +
        (m.mine && V.status === 'Open' ? ' <a href="#" class="small" data-retract="' + m.seq + '">收回</a>' : '') +
        '<div class="body">' + esc(m.text).replace(/\n/g, '<br>') + '</div>' + imgs(m.imageIds) + '</div>';
    }).join('') || '<p class="muted">對話還沒開始。</p>';
    if (atEnd) log.scrollTop = log.scrollHeight;
    // 輸入區
    const open = V.status === 'Open';
    $('#g-once').style.display = obs ? '' : 'none';
    $('#g-imgbtn').style.display = obs ? 'none' : '';
    $('#g-text').placeholder = obs ? '對 ' + V.me.roleName + ' 耳語，例如：問他有沒有實際做過' : '輸入訊息，Enter 送出，Shift+Enter 換行';
    $('#g-send').textContent = obs ? '耳語' : '送出';
    $('#g-text').disabled = $('#g-send').disabled = !open;
    // 側欄：觀察員看到角色的設定、交代與資料
    const key = JSON.stringify(V.private ? [V.private.persona, V.private.brief, V.private.docs] : null);
    if (key !== sideKey) {
      sideKey = key;
      const p = V.private;
      $('#g-side').innerHTML = !p ? '<div class="card small muted">角色的設定、私下交代與內心想法你看不到，只看得到大家在對話裡說的話。</div>' :
        '<details open class="card"><summary>' + esc(V.me.roleName) + ' 的設定</summary><pre>' + esc(['人格與背景：' + (p.persona || '（無）'), '知識與技能：' + (p.skills || '（無）'), '發言習慣：' + (p.style || '（無）'), '記憶：' + (p.memory || '（無）')].join('\n')) + '</pre></details>' +
        '<details open class="card"><summary>私下交代</summary><pre>' + esc(p.brief || '（無）') + '</pre><p class="small muted">「之後都記得」的耳語會接在這裡。</p></details>' +
        (p.docs.length ? '<details class="card"><summary>資料（' + p.docs.length + '）</summary>' + p.docs.map(d => '<h3>' + esc(d.title) + '</h3><pre>' + esc(d.text) + '</pre>' + imgs(d.imageIds)).join('') + '</details>' : '');
    }
  }

  async function load(wait) {
    try {
      const r = await call('GET', '?after=' + last + '&wait=' + (wait || 0));
      V = r;
      for (const m of r.items) { const i = msgs.findIndex(x => x.seq === m.seq); if (i >= 0) msgs[i] = m; else msgs.push(m); }
      last = r.last;
      render();
      return true;
    } catch (e) { toast('讀取失敗：' + e.message, true); return false; }
  }
  // 收回狀態會變：每隔一陣子整份重讀
  async function reloadAll() { last = 0; msgs = []; await load(0); }

  function drawPend() { $('#g-pend').innerHTML = pend.map((p, i) => '<span class="imgs" style="margin:0"><span class="ph"><img src="' + p.data + '" alt="待送出的圖" /><button type="button" class="sm x" data-pdel="' + i + '">×</button></span></span>').join(''); }
  async function addFiles(files) {
    for (const f of [...files].filter(x => /^image\//.test(x.type))) {
      if (pend.length >= 8) { toast('一則訊息最多 8 張圖', true); break; }
      try { pend.push(await window.RSImages.upload(API + '/images', f)); drawPend(); } catch (err) { toast('無法加入圖片：' + err.message, true); }
    }
  }

  async function send() {
    const text = $('#g-text').value.trim();
    if (!V || (!text && !pend.length)) return;
    const btn = $('#g-send');
    btn.disabled = true;
    try {
      if (V.me.kind === 'observer') await call('POST', '/whisper', { text, once: $('#g-once').value === 'once' });
      else await call('POST', '/messages', { text, imageIds: pend.map(p => p.id), externalId: 'g' + Date.now() + Math.random().toString(36).slice(2, 8) });
      $('#g-text').value = ''; pend = []; drawPend();
      await load(0);
    } catch (e) { toast(e.message, true); }
    btn.disabled = false;
  }

  document.addEventListener('click', e => {
    const t = e.target.closest('button,a');
    if (!t) return;
    if (t.id === 'g-send') send();
    else if (t.dataset.pdel !== undefined) { pend.splice(+t.dataset.pdel, 1); drawPend(); }
    else if (t.dataset.retract) { e.preventDefault(); if (confirm('收回這則訊息？')) call('POST', '/messages/' + t.dataset.retract + '/retract').then(reloadAll, err => toast(err.message, true)); }
  });
  let typedAt = 0;
  $('#g-text').addEventListener('input', () => {
    const now = Date.now();
    if (V && V.me.kind !== 'observer' && $('#g-text').value.trim() && now - typedAt > 2000) { typedAt = now; call('POST', '/typing').catch(() => { }); }
  });
  setInterval(() => {
    const el = $('#g-clock');
    if (!el || !V) return;
    if (!V.limitMinutes || V.status !== 'Open' || V.me.kind === 'observer') { el.textContent = ''; return; }
    if (!V.startedAt) { el.textContent = '限時 ' + V.limitMinutes + ' 分'; return; }
    const left = Math.max(0, new Date(V.startedAt).getTime() + V.limitMinutes * 60000 - Date.now());
    el.textContent = '剩 ' + String(Math.floor(left / 60000)).padStart(2, '0') + ':' + String(Math.floor(left / 1000) % 60).padStart(2, '0');
  }, 1000);
  $('#g-text').addEventListener('keydown', e => { if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); send(); } });
  $('#g-img').addEventListener('change', e => { const fs = [...e.target.files]; e.target.value = ''; addFiles(fs); });
  $('#g-text').addEventListener('paste', e => {
    if (V && V.me.kind === 'observer') return;
    const fs = e.clipboardData ? [...e.clipboardData.files].filter(f => /^image\//.test(f.type)) : [];
    if (fs.length) { if (![...e.clipboardData.types].includes('text/plain')) e.preventDefault(); addFiles(fs); }
  });

  // 長輪詢：有新訊息就馬上回來；狀態（誰在想）每輪更新
  (async function loop() {
    await load(0);
    let n = 0;
    for (; ;) {
      if (document.hidden) { await new Promise(r => setTimeout(r, 2000)); continue; }
      const ok = await load(10);
      if (!ok) await new Promise(r => setTimeout(r, 5000));
      if (++n % 15 === 0) await reloadAll();
    }
  })();
})();
