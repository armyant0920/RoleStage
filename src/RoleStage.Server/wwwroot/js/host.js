// 主持頁：定期取得 /api/stages/{id}/host，顯示對話、內心獨白、自評，並提供設定與控制。
(function () {
  'use strict';
  const boot = JSON.parse(document.getElementById('h-boot').textContent);
  const ID = boot.id;
  const API = '/api/stages/' + ID + '/host';
  const $ = s => document.querySelector(s);
  const esc = s => String(s == null ? '' : s).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const tm = d => new Date(d).toLocaleTimeString('zh-TW', { hour: '2-digit', minute: '2-digit', second: '2-digit' });
  let V = null;          // 最新的主持資料
  let sideKey = '';      // 側欄結構（角色、真人、資料數）變了才重畫，避免蓋掉正在輸入的內容
  let logKey = '';

  async function call(method, path, body) {
    const r = await fetch(API + path, {
      method, credentials: 'same-origin',
      headers: { 'X-RoleStage': '1', ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}) },
      body: body !== undefined ? JSON.stringify(body) : undefined,
    });
    if (r.status === 204) return null;
    const j = await r.json().catch(() => null);
    if (!r.ok) throw new Error((j && (j.title || j.code)) || ('HTTP ' + r.status));
    return j;
  }

  function toast(msg, bad) {
    const e = $('#h-error');
    e.textContent = msg;
    e.className = 'status ' + (bad ? 'bad' : 'ok');
    clearTimeout(toast.t);
    toast.t = setTimeout(() => { e.textContent = ''; }, 5000);
  }

  async function act(f, okMsg) {
    try { await f(); if (okMsg) toast(okMsg); await load(); return true; }
    catch (e) { toast(e.message, true); return false; }
  }

  const roleName = id => { const r = V && V.roles.find(x => x.id === id); return r ? r.name : (boot.library.find(x => x.id === id) || {}).name || '角色'; };
  const roleColor = id => { const r = V && V.roles.find(x => x.id === id); return r ? r.color : '#999'; };

  // ---------------- 對話 ----------------
  function renderLog() {
    const showTh = $('#h-showth').checked, showSys = $('#h-showsys').checked;
    const key = JSON.stringify([V.messages.length, V.messages.filter(m => m.retracted).length, V.thoughts.length, showTh, showSys, V.messages.length ? V.messages[V.messages.length - 1].seq : 0]);
    if (key === logKey) return;
    logKey = key;
    const log = $('#h-log');
    const atBottom = log.scrollHeight - log.scrollTop - log.clientHeight < 60;
    const byAfter = new Map();
    for (const t of V.thoughts) { const k = t.afterMessageId || 0; if (!byAfter.has(k)) byAfter.set(k, []); byAfter.get(k).push(t); }
    const out = [];
    const th = list => showTh && list ? list.map(t => '<div class="thought"><b>' + esc(roleName(t.roleId)) + ' 心裡想：</b>' + esc(t.text) + '</div>').join('') : '';
    out.push(th(byAfter.get(0)));
    for (const m of V.messages) {
      const k = m.kind;
      if (k === 'System' && !showSys) { out.push(th(byAfter.get(m.id))); continue; }
      let cls = 'msg', who = m.speaker.name, extra = '';
      if (k === 'Human') cls += ' human';
      else if (k === 'Narration') { cls += ' narr'; who = '旁白'; }
      else if (k === 'System') cls += ' sys';
      if (m.retracted) cls += ' retracted';
      if (k === 'Role') {
        if (m.puppet) extra += ' <span class="pill">代打</span>';
        if (m.roundId) extra += ' <a href="#" class="small" data-round="' + m.roundId + '">這一輪</a>';
      }
      if ((k === 'Human' || k === 'Narration' || (k === 'Role' && m.puppet)) && !m.retracted) extra += ' <a href="#" class="small" data-retract="' + m.seq + '">收回</a>';
      const color = k === 'Role' ? ' style="border-left-color:' + esc(roleColor(m.speaker.roleId)) + '"' : '';
      if (k === 'System') out.push('<div class="' + cls + '">' + esc(m.text) + ' <span class="t">' + tm(m.createdAt) + '</span></div>');
      else out.push('<div class="' + cls + '"' + color + '><span class="who">' + esc(who) + '</span><span class="t">' + tm(m.createdAt) + '</span>' + extra +
        '<div class="body">' + esc(m.text).replace(/\n/g, '<br>') + (m.retracted ? '<span class="small muted">（已收回；收回前問過的角色記得內容）</span>' : '') + '</div>' + imgsHtml(m.imageIds) + '</div>');
      out.push(th(byAfter.get(m.id)));
    }
    log.innerHTML = out.join('') || '<p class="muted">還沒有訊息。用下方的輸入框以真人發言或寫一段旁白開始。</p>';
    if (atBottom) log.scrollTop = log.scrollHeight;
  }

  const imgUrl = id => API + '/images/' + id;
  function imgsHtml(ids) { return ids && ids.length ? '<div class="imgs">' + ids.map(id => '<a href="' + imgUrl(id) + '" target="_blank"><img src="' + imgUrl(id) + '" alt="附圖" loading="lazy" /></a>').join('') + '</div>' : ''; }

  function renderHead() {
    const s = V.stage, a = s.activity;
    $('#h-name').textContent = s.name;
    document.title = s.name + '｜RoleStage';
    const st = $('#h-status');
    st.textContent = s.status === 'Open' ? '進行中' : '已結束';
    st.className = 'pill ' + (s.status === 'Open' ? 'on' : '');
    const bits = [];
    if (a.thinking.length) bits.push(a.thinking.map(roleName).join('、') + ' 思考中…');
    else if (a.waitingHuman) bits.push('等真人說完…');
    else if (a.busy) bits.push('輪流發言中…');
    else if (V.spectate && s.status === 'Open') bits.push('旁觀中，已停下');
    if (a.judging) bits.push('目標判定中…');
    if (a.paused) bits.push('自動續聊已暫停');
    if (V.goalState) bits.push('目標：' + (V.goalState.done ? '全部達成' : '進度 ' + V.goalState.progress + '%'));
    $('#h-activity').textContent = bits.join('　');
    $('#h-end').textContent = s.status === 'Open' ? '散會' : '重新開會';
    $('#h-goal').style.display = V.goal ? '' : 'none';
    $('#h-resume').disabled = s.status !== 'Open';
    $('#h-pause').disabled = s.status !== 'Open';
  }

  function renderAs() {
    const sel = $('#h-as'), cur = sel.value;
    // 接在 ChatNow 的場次：真人直接在群組發言；這裡只能下旁白或代替角色發言（會送到群組）
    const linked = V.channel && V.channel !== 'None';
    const humans = V.spectate || linked ? [] : V.stage.humans.filter(h => h.present);
    const opts = humans.map(h => ['h:' + h.externalId, '以「' + h.name + '」發言']);
    if (!humans.length && !V.spectate && !linked) opts.push(['h:host', '以「主持人」發言']);
    opts.push(['narr', '旁白']);
    for (const r of V.roles) opts.push(['p:' + r.id, '代替 ' + r.name + ' 發言']);
    const html = opts.map(o => '<option value="' + esc(o[0]) + '">' + esc(o[1]) + '</option>').join('');
    if (sel.dataset.html !== html) { sel.innerHTML = html; sel.dataset.html = html; if (opts.some(o => o[0] === cur)) sel.value = cur; }
  }

  // ---------------- 側欄 ----------------
  function lastSelf(roleId) { const a = V.selfChecks.filter(x => x.roleId === roleId); return a.length ? a[a.length - 1] : null; }

  function renderSide() {
    const key = JSON.stringify([V.roles.map(r => r.id), V.stage.humans.map(h => h.externalId), V.documents.length]);
    if (key === sideKey) { refreshLive(); return; }
    sideKey = key;
    const s = V.stage;
    const notIn = boot.library.filter(r => !V.roles.some(x => x.id === r.id));
    const linked = V.channel && V.channel !== 'None';
    const h = [];
    h.push('<details open class="card"><summary>角色（' + V.roles.length + '）</summary>');
    for (const r of V.roles) {
      h.push('<div class="rolecard" data-role="' + r.id + '"><div class="head"><span class="dot" style="background:' + esc(r.color) + '"></span><b>' + esc(r.name) + '</b>' +
        '<label class="chk small" style="margin:0 0 0 auto"><input type="checkbox" data-mute="' + r.id + '"' + (r.muted ? ' checked' : '') + ' />靜音</label>' +
        '<button class="sm" data-nudge="' + r.id + '">點名</button>' + (linked ? '' : '<button class="sm danger" data-remove="' + r.id + '">移出</button>') + '</div>' +
        '<label class="small" style="font-weight:normal;margin:6px 0 2px">私下交代（只有這個角色看得到）</label>' +
        '<textarea data-brief="' + r.id + '" rows="3">' + esc(r.brief) + '</textarea>' +
        '<div class="actions" style="margin-top:4px"><button class="sm" data-savebrief="' + r.id + '">儲存交代</button></div>' +
        '<div class="sc" data-sc="' + r.id + '"></div></div>');
    }
    if (linked) h.push('<p class="small muted" style="margin:6px 0 0">這一場接在 ChatNow 群組：角色的加入與移出請在群組選單的「AI 角色」操作；真人直接在群組裡發言。這裡的旁白與代替角色發言會送到群組。</p>');
    else if (notIn.length) h.push('<div class="actions"><select id="h-addrole" style="width:auto">' + notIn.map(r => '<option value="' + r.id + '">' + esc(r.name) + '</option>').join('') + '</select><button class="sm" id="h-addrole-btn">加入角色</button></div>');
    h.push('</details>');

    h.push('<details open class="card"><summary>場景</summary>' +
      '<label>名稱</label><input type="text" id="s-name" value="' + esc(s.name) + '" />' +
      '<label>場景與背景（所有角色都看得到）</label><textarea id="s-topic" rows="5">' + esc(s.topic) + '</textarea>' +
      '<div class="row"><div><label>自動續聊上限（輪）</label><input type="number" id="s-max" min="1" max="40" value="' + s.maxTurns + '" /></div>' +
      '<div><label>真人安靜幾秒後接話</label><input type="number" id="s-quiet" min="0" max="60" value="' + s.quietSeconds + '" /></div>' +
      '<div><label>限時（分鐘，0＝不限）</label><input type="number" id="s-limit" min="0" max="240" value="' + V.limitMinutes + '" /></div></div>' +
      '<label class="chk"><input type="checkbox" id="s-th"' + (V.thoughtsOn ? ' checked' : '') + ' />記錄內心獨白</label>' +
      '<label>AI 來源</label><select id="s-prov"><option value="">預設</option>' + boot.providers.map(p => '<option value="' + p.id + '"' + (V.aiProviderId === p.id ? ' selected' : '') + '>' + esc(p.name) + (p.isDefault ? '（預設）' : '') + '</option>').join('') + '</select>' +
      '<div class="actions"><button class="primary sm" id="s-save">儲存場景</button></div></details>');

    h.push('<details open class="card"><summary>真人（' + s.humans.length + '）</summary>');
    if (!s.humans.length) h.push('<p class="small muted">還沒有真人。以真人發言時會自動加入。</p>');
    for (const x of s.humans) {
      h.push('<div class="rolecard" data-human="' + esc(x.externalId) + '"><div class="row"><div><label class="small">稱呼</label><input type="text" data-hname value="' + esc(x.name) + '" /></div>' +
        '<div><label class="small">身分（所有角色都看得到）</label><input type="text" data-hid value="' + esc(x.identity) + '" /></div></div>' +
        '<div class="actions" style="margin-top:4px"><label class="chk small" style="margin:0"><input type="checkbox" data-hpresent' + (x.present ? ' checked' : '') + ' />在場</label><button class="sm" data-savehuman>儲存</button><span class="small muted">編號 ' + esc(x.externalId) + '</span></div></div>');
    }
    h.push('</details>');

    h.push('<details class="card"' + (V.documents.length ? ' open' : '') + '><summary>資料（' + V.documents.length + '）</summary><div id="d-list"></div>' +
      '<div class="actions"><button class="sm" id="d-add">新增一份</button><button class="primary sm" id="d-save">儲存資料</button></div></details>');

    h.push('<details open class="card"><summary>目標</summary>' +
      '<textarea id="g-text" rows="4" placeholder="可以逐條寫整場與各角色的目標，以及怎樣算達成">' + esc(V.goal) + '</textarea>' +
      '<label class="chk"><input type="checkbox" id="g-auto"' + (V.goalAuto ? ' checked' : '') + ' />每次輪流發言結束後自動檢查</label>' +
      '<div id="g-state" class="small"></div>' +
      '<div class="actions"><button class="primary sm" id="g-save">儲存目標</button></div></details>');

    h.push('<details class="card"><summary>前情提要</summary><div id="r-text" class="small"></div></details>');
    h.push('<p class="small"><a href="/logs/detail/0" id="h-logs-hint" style="display:none"></a>' + (boot.admin ? '<a href="/logs?stage=' + ID + '">這一場的所有送出紀錄</a>' : '') + '</p>');
    $('#h-side').innerHTML = h.join('');
    drawDocs(V.documents.map(d => ({ ...d })));
    refreshLive();
  }

  function refreshLive() {
    for (const r of V.roles) {
      const el = document.querySelector('[data-sc="' + r.id + '"]');
      if (!el) continue;
      const sc = lastSelf(r.id), n = V.selfChecks.filter(x => x.roleId === r.id).length;
      el.innerHTML = sc ? '<b>自評 ' + sc.progress + '%</b>：' + esc(sc.view) + (sc.need ? '<br><span class="muted">還缺：' + esc(sc.need) + '</span>' : '') + (n > 1 ? ' <span class="muted">（共 ' + n + ' 筆）</span>' : '')
        : (r.brief ? '<span class="muted">還沒有自評（有私下交代的角色每次回覆都會自評）</span>' : '');
      const m = document.querySelector('[data-mute="' + r.id + '"]');
      if (m && document.activeElement !== m) m.checked = r.muted;
    }
    const g = $('#g-state');
    if (g) {
      const gs = V.goalState;
      g.innerHTML = !V.goal ? '<span class="muted">沒有設定目標。</span>' : !gs ? '<span class="muted">還沒檢查過。</span>' :
        '<b>' + (gs.done ? '全部達成' : '進度 ' + gs.progress + '%') + '</b>' + (gs.reason ? '：' + esc(gs.reason) : '') +
        (gs.handled.length ? '<br>已達成：' + gs.handled.map(esc).join('；') : '') + (gs.missing.length ? '<br><span class="muted">還沒：' + gs.missing.map(esc).join('；') + '</span>' : '');
    }
    const rt = $('#r-text');
    if (rt) rt.innerHTML = V.recap ? esc(V.recap).replace(/\n/g, '<br>') : '<span class="muted">對話還不長，沒有前情提要。超過 70 則公開訊息後，程式會把較早的部分整理成重點給角色看。</span>';
  }

  let docs = [];
  function drawDocs(list) {
    docs = list;
    const el = $('#d-list');
    if (!el) return;
    el.innerHTML = docs.map((d, i) => '<div class="rolecard" data-doc="' + i + '"><input type="text" data-dtitle placeholder="標題" value="' + esc(d.title) + '" />' +
      '<textarea data-dtext rows="4" placeholder="內容" style="margin-top:4px">' + esc(d.text) + '</textarea>' +
      '<div class="imgs" data-dimgs="' + esc((d.imageIds || []).join(',')) + '">' + (d.imageIds || []).map(id => '<span class="ph"><img src="' + imgUrl(id) + '" alt="資料附圖" /><button type="button" class="sm x" data-dimgdel="' + i + ':' + id + '">×</button></span>').join('') +
      ((d.imageIds || []).length < 4 ? '<label class="btn sm" style="margin:0;align-self:center">加入圖片<input type="file" accept="image/*" data-dimgadd="' + i + '" hidden /></label>' : '') + '</div>' +
      '<div class="small" style="margin-top:4px">誰看得到：<label class="chk" style="display:inline-flex;margin:0 8px 0 0"><input type="checkbox" data-dall' + (d.visibleToAll ? ' checked' : '') + ' />所有角色</label>' +
      V.roles.map(r => '<label class="chk" style="display:inline-flex;margin:0 8px 0 0"><input type="checkbox" data-dvis="' + r.id + '"' + (d.visibleRoleIds.includes(r.id) ? ' checked' : '') + (d.visibleToAll ? ' disabled' : '') + ' />' + esc(r.name) + '</label>').join('') +
      ' <button class="sm danger" data-ddel="' + i + '">刪除</button></div></div>').join('') || '<p class="small muted">沒有資料。資料可以只給特定角色看。</p>';
  }
  function readDocs() {
    return [...document.querySelectorAll('[data-doc]')].map(el => ({
      title: el.querySelector('[data-dtitle]').value.trim(), text: el.querySelector('[data-dtext]').value,
      visibleToAll: el.querySelector('[data-dall]').checked,
      visibleRoleIds: [...el.querySelectorAll('[data-dvis]:checked')].map(x => +x.dataset.dvis),
      imageIds: (el.querySelector('[data-dimgs]').dataset.dimgs || '').split(',').filter(Boolean).map(Number),
    }));
  }

  // ---------------- 事件 ----------------
  document.addEventListener('click', async e => {
    const t = e.target.closest('button,a');
    if (!t) return;
    const d = t.dataset;
    if (d.nudge) act(() => call('POST', '/control', { action: 'nudge', roleId: +d.nudge }), '已點名');
    else if (d.remove) { if (confirm('把 ' + roleName(+d.remove) + ' 移出這場？')) act(() => call('DELETE', '/roles/' + d.remove), '已移出'); }
    else if (d.savebrief) act(() => call('PUT', '/roles/' + d.savebrief, { brief: document.querySelector('[data-brief="' + d.savebrief + '"]').value }), '交代已儲存');
    else if (t.id === 'h-addrole-btn') { const v = +$('#h-addrole').value; sideKey = ''; act(() => call('POST', '/roles', { roleId: v }), '已加入'); }
    else if (t.id === 's-save') act(() => call('PUT', '/settings', {
      name: $('#s-name').value, topic: $('#s-topic').value, maxTurns: +$('#s-max').value, quietSeconds: +$('#s-quiet').value,
      limitMinutes: +$('#s-limit').value, thoughtsOn: $('#s-th').checked,
      ...($('#s-prov').value ? { aiProviderId: +$('#s-prov').value } : { useDefaultProvider: true }),
    }), '場景已儲存');
    else if (d.savehuman !== undefined) {
      const box = t.closest('[data-human]');
      act(() => call('PUT', '/humans/' + encodeURIComponent(box.dataset.human), {
        externalId: box.dataset.human, name: box.querySelector('[data-hname]').value, identity: box.querySelector('[data-hid]').value, present: box.querySelector('[data-hpresent]').checked,
      }), '已儲存');
    }
    else if (t.id === 'd-add') { const cur = readDocs(); cur.push({ title: '', text: '', visibleToAll: true, visibleRoleIds: [] }); drawDocs(cur); }
    else if (d.ddel !== undefined) { const cur = readDocs(); cur.splice(+d.ddel, 1); drawDocs(cur); }
    else if (d.dimgdel) { const [i, id] = d.dimgdel.split(':'); const cur = readDocs(); cur[+i].imageIds = cur[+i].imageIds.filter(x => String(x) !== id); drawDocs(cur); }
    else if (t.id === 'd-save') { const cur = readDocs(); sideKey = ''; act(() => call('PUT', '/documents', cur), '資料已儲存'); }
    else if (t.id === 'g-save') act(() => call('PUT', '/settings', { goal: $('#g-text').value, goalAuto: $('#g-auto').checked }), '目標已儲存');
    else if (t.id === 'h-pause') act(() => call('POST', '/control', { action: 'pause' }), '已暫停自動續聊');
    else if (t.id === 'h-resume') act(() => call('POST', '/control', { action: 'resume' }), '繼續');
    else if (t.id === 'h-goal') act(() => call('POST', '/control', { action: 'checkGoal' }), '檢查中…');
    else if (t.id === 'h-end') {
      const ending = V.stage.status === 'Open';
      if (ending && !confirm('宣布散會？角色不會再發言，之後可以重新開會。')) return;
      act(() => call('POST', '/control', { action: ending ? 'end' : 'reopen' })).then(ok => { if (ok && ending && window.RSTools) window.RSTools.openMemory(); });
    }
    else if (t.id === 'h-send') send();
    else if (d.retract) { e.preventDefault(); if (confirm('收回這則訊息？')) act(() => call('POST', '/messages/' + d.retract + '/retract')); }
    else if (d.round) {
      e.preventDefault();
      try {
        const list = await call('GET', '/rounds/' + d.round);
        const box = $('#h-round');
        box.innerHTML = '<div style="display:flex"><b>這一輪問了 ' + list.length + ' 個角色</b><a href="#" style="margin-left:auto" data-close>關閉</a></div><ul style="margin:8px 0 0;padding-left:18px">' +
          list.map(x => '<li><a href="/logs/detail/' + x.id + '" target="_blank">' + esc(roleName(x.roleId)) + '</a>：' + esc(x.error || x.summary || '') +
            (x.leaks ? ' <span class="bad">洩漏：' + esc(x.leaks.replace(/\n/g, '、')) + '</span>' : '') + '</li>').join('') + '</ul>' +
          '<div class="small muted" style="margin-top:6px">點名字看送出的完整提示與原始回覆。</div>';
        box.style.display = '';
      } catch (err) { toast(err.message, true); }
    }
    else if (d.close !== undefined) { e.preventDefault(); $('#h-round').style.display = 'none'; }
  });
  // 附圖：送出前先上傳（以真人發言時才能附圖，和成品相同）
  let pend = [];
  function drawPend() {
    $('#h-pend').innerHTML = pend.map((p, i) => '<span class="imgs" style="margin:0"><span class="ph"><img src="' + p.data + '" alt="待送出的圖" /><button type="button" class="sm x" data-pdel="' + i + '">×</button></span></span>').join('');
  }
  async function addFiles(files) {
    for (const f of [...files].filter(x => /^image\//.test(x.type))) {
      if (pend.length >= 8) { toast('一則訊息最多 8 張圖', true); break; }
      try { pend.push(await window.RSImages.upload(API + '/images', f)); drawPend(); }
      catch (err) { toast('無法加入圖片：' + err.message, true); }
    }
  }
  document.addEventListener('click', e => { const t = e.target.closest('[data-pdel]'); if (t) { pend.splice(+t.dataset.pdel, 1); drawPend(); } });
  $('#h-text').addEventListener('paste', e => {
    const fs = e.clipboardData ? [...e.clipboardData.files].filter(f => /^image\//.test(f.type)) : [];
    if (!fs.length) return;
    if (![...e.clipboardData.types].includes('text/plain')) e.preventDefault();
    addFiles(fs);
  });
  const chat = document.querySelector('.host .chat');
  chat.addEventListener('dragover', e => { if (e.dataTransfer && [...e.dataTransfer.types].includes('Files')) e.preventDefault(); });
  chat.addEventListener('drop', e => { if (!e.dataTransfer || !e.dataTransfer.files.length) return; e.preventDefault(); addFiles(e.dataTransfer.files); });

  document.addEventListener('change', async e => {
    const t = e.target;
    if (t.id === 'h-img') { const fs = [...t.files]; t.value = ''; addFiles(fs); return; }
    if (t.dataset.dimgadd !== undefined) {
      const i = +t.dataset.dimgadd, f = t.files[0]; t.value = '';
      if (!f) return;
      try { const up = await window.RSImages.upload(API + '/images', f); const cur = readDocs(); cur[i].imageIds = [...cur[i].imageIds, up.id].slice(0, 4); drawDocs(cur); toast('已加入圖片，記得按「儲存資料」'); }
      catch (err) { toast('無法加入圖片：' + err.message, true); }
      return;
    }
    if (t.dataset.mute) act(() => call('PUT', '/roles/' + t.dataset.mute, { muted: t.checked }), t.checked ? '已靜音' : '已取消靜音');
    if (t.dataset.dall !== undefined) t.closest('[data-doc]').querySelectorAll('[data-dvis]').forEach(x => { x.disabled = t.checked; });
    if (t.id === 'h-showth' || t.id === 'h-showsys') { logKey = ''; renderLog(); }
  });
  // 正在輸入：角色先等一下（成品的 hostTyping），每兩秒最多送一次
  let typedAt = 0;
  $('#h-text').addEventListener('input', () => {
    const now = Date.now();
    if ($('#h-text').value.trim() && $('#h-as').value.startsWith('h:') && now - typedAt > 2000) { typedAt = now; call('POST', '/typing').catch(() => { }); }
  });
  // 限時倒數（成品的 tick）
  setInterval(() => {
    const el = $('#h-clock');
    if (!el || !V) return;
    const lim = V.limitMinutes, st = V.startedAt;
    if (!lim || V.stage.status !== 'Open') { el.textContent = ''; return; }
    if (!st) { el.textContent = '限時 ' + lim + ' 分，' + (V.spectate ? '第一則旁白後' : '真人發言後') + '開始'; return; }
    const left = Math.max(0, new Date(st).getTime() + lim * 60000 - Date.now());
    el.textContent = '剩 ' + String(Math.floor(left / 60000)).padStart(2, '0') + ':' + String(Math.floor(left / 1000) % 60).padStart(2, '0');
  }, 1000);
  $('#h-text').addEventListener('keydown', e => { if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); send(); } });

  async function send() {
    const text = $('#h-text').value.trim(), as = $('#h-as').value;
    if (!text && !pend.length) return;
    if (pend.length && !as.startsWith('h:')) { toast('只有以真人發言時可以附圖', true); return; }
    try {
      if (as === 'narr') await call('POST', '/narrate', { text });
      else if (as.startsWith('p:')) await call('POST', '/puppet', { text, roleId: +as.slice(2) });
      else {
        const ext = as.slice(2), h = V.stage.humans.find(x => x.externalId === ext);
        await call('POST', '/as-human', { human: { externalId: ext, name: h ? h.name : '主持人' }, text, imageIds: pend.map(p => p.id) });
      }
      $('#h-text').value = '';
      pend = []; drawPend();
      await load();
    } catch (e) { toast(e.message, true); }
  }

  async function load() {
    try {
      V = await call('GET', '');
      renderHead(); renderAs(); renderLog(); renderSide();
      if (V.lastError && V.stage.activity.paused) $('#h-error').textContent = V.lastError;
    } catch (e) { toast('讀取失敗：' + e.message, true); }
  }
  // 對話框等其他功能（host-tools.js）共用
  window.RSHost = { ID, API, boot, call, toast, esc, roleName, roleColor, load, view: () => V };
  load();
  setInterval(() => { if (!document.hidden) load(); }, 2000);
})();
