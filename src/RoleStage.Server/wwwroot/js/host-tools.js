// 主持頁的對話框：散會寫入記憶、觀察報告。共用 host.js 提供的 window.RSHost。
(function () {
  'use strict';
  const H = window.RSHost;
  const $ = s => document.querySelector(s);
  const esc = H.esc;
  const dlg = $('#dlg');
  let onClose = null;

  function open(title, body, foot) {
    $('#dlg-title').textContent = title;
    $('#dlg-body').innerHTML = body;
    $('#dlg-foot').innerHTML = foot || '';
    if (!dlg.open) dlg.showModal();
  }
  function setBody(body, foot) { $('#dlg-body').innerHTML = body; if (foot !== undefined) $('#dlg-foot').innerHTML = foot; }
  function close() { dlg.close(); }
  dlg.addEventListener('close', () => { const f = onClose; onClose = null; if (f) f(); });
  $('#dlg-x').addEventListener('click', close);

  // 勾選清單（成品的 picker）：全選、全清除
  function picker(name, items, checked) {
    return '<div class="small" style="margin-bottom:4px"><a href="#" data-pkall="' + name + '">全選</a>　<a href="#" data-pknone="' + name + '">全清除</a></div>' +
      '<div class="pick">' + items.map(x => '<label class="chk"><input type="checkbox" name="' + name + '" value="' + esc(x.id) + '"' + (checked(x.id) ? ' checked' : '') + ' />' +
        (x.color ? '<span class="dot" style="background:' + esc(x.color) + '"></span>' : '') + esc(x.name) + '</label>').join('') + '</div>';
  }
  const picked = name => [...document.querySelectorAll('input[name="' + name + '"]:checked')].map(x => x.value);
  dlg.addEventListener('click', e => {
    const a = e.target.closest('a');
    if (!a) return;
    if (a.dataset.pkall || a.dataset.pknone) {
      e.preventDefault();
      const n = a.dataset.pkall || a.dataset.pknone;
      document.querySelectorAll('input[name="' + n + '"]').forEach(x => { x.checked = !!a.dataset.pkall; });
    }
  });

  // ---------------- 散會：寫入記憶（成品的 openEnd、genMemories、saveMemories） ----------------
  let mem = null;
  function openMemory() {
    const V = H.view();
    if (!V) return;
    mem = { items: V.roles.map(r => ({ id: r.id, name: r.name, color: r.color, on: true, text: '', err: '', busy: false })) };
    drawMemory();
  }
  function readMemory() {
    if (!mem) return;
    for (const it of mem.items) {
      const c = document.querySelector('input[name="mem"][value="' + it.id + '"]');
      if (c) it.on = c.checked;
      const t = document.querySelector('[data-mt="' + it.id + '"]');
      if (t && !it.busy) it.text = t.value.trim();
    }
  }
  function drawMemory() {
    const busy = mem.items.some(it => it.busy);
    const body = '<p style="margin-top:0">每個角色會以第一人稱，從自己的角度記下這場會議的重點，寫進角色的「記憶」。下次開會角色就會帶著這段記憶。' +
      '<br><a href="#" id="mem-rep">也可以請與會角色寫觀察報告</a></p>' +
      (mem.items.length ? '' : '<p class="muted">這場沒有角色。</p>') +
      (mem.items.length > 4 ? '<div class="small" style="margin-bottom:6px"><a href="#" data-pkall="mem">全選</a>　<a href="#" data-pknone="mem">全清除</a></div>' : '') +
      mem.items.map(it => '<div class="memitem"><label class="chk" style="margin:0"><input type="checkbox" name="mem" value="' + it.id + '"' + (it.on ? ' checked' : '') + (busy ? ' disabled' : '') + ' />' +
        '<span class="dot" style="background:' + esc(it.color) + '"></span><b>' + esc(it.name) + '</b></label>' +
        (it.err ? '<div class="small bad">產生失敗：' + esc(it.err) + '</div>' : '') +
        (it.busy ? '<div class="small muted busy">產生中</div>' : it.text || it.gen ? '<textarea data-mt="' + it.id + '" maxlength="400">' + esc(it.text) + '</textarea>' : '') + '</div>').join('') +
      '<p class="small muted">記憶會加上日期與這場的名稱，接在角色原本的記憶後面；寫入前會自動存一版（角色庫 → 編輯 → 版本紀錄可以還原）。記憶超過 700 字時會請 AI 整理。</p>';
    const can = mem.items.some(it => it.on && it.text);
    const foot = '<button id="mem-gen"' + (busy ? ' disabled' : '') + '>' + (mem.items.some(x => x.gen) ? '重新產生' : '產生記憶草稿') + '</button>' +
      '<button class="primary" id="mem-save"' + (busy || !can ? ' disabled' : '') + '>寫入記憶</button>';
    open('散會：寫入記憶', body, foot);
  }
  async function genMemory() {
    readMemory();
    const ids = mem.items.filter(it => it.on).map(it => it.id);
    if (!ids.length) { H.toast('至少選一位角色', true); return; }
    mem.items.forEach(it => { if (it.on) { it.busy = true; it.err = ''; } });
    drawMemory();
    try {
      const res = await H.call('POST', '/memories/drafts', { roleIds: ids });
      for (const x of res) { const it = mem.items.find(y => y.id === x.roleId); if (it) { it.text = x.text || ''; it.err = x.error || ''; it.gen = true; } }
    } catch (e) { H.toast(e.message, true); }
    mem.items.forEach(it => { it.busy = false; });
    if (dlg.open) drawMemory();
  }
  async function saveMemory() {
    readMemory();
    const items = mem.items.filter(it => it.on && it.text).map(it => ({ roleId: it.id, text: it.text }));
    if (!items.length) return;
    const btn = $('#mem-save');
    btn.disabled = true; btn.textContent = '寫入中…';
    try {
      const r = await H.call('POST', '/memories', { items });
      close();
      H.toast('已寫入 ' + r.saved + ' 個角色的記憶' + (r.condensed ? '，其中 ' + r.condensed + ' 個已整理過' : ''));
    } catch (e) { H.toast(e.message, true); btn.disabled = false; btn.textContent = '寫入記憶'; }
  }

  // ---------------- 觀察報告（成品的 openRep、drawRep、genReports） ----------------
  let rep = null;
  function subjects(V) {
    const humans = V.spectate ? [] : V.stage.humans;
    const o = [];
    if (humans.length === 1) o.push(['host', humans[0].name + '（真人）']);
    else for (const h of humans) o.push(['human:' + h.externalId, h.name + '（真人）']);
    o.push(['all', '整場對話']);
    for (const r of V.roles) o.push(['role:' + r.id, r.name]);
    return o;
  }
  async function openReport() {
    const V = H.view();
    if (!V) return;
    rep = { step: 'setup', roles: V.roles.map(r => r.id), subject: !V.spectate && V.stage.humans.length === 1 ? 'host' : 'all', focus: '', results: [], idx: 0, old: [] };
    try { rep.old = await H.call('GET', '/reports'); } catch (e) { rep.old = []; }
    drawReport();
  }
  function drawReport() {
    const V = H.view();
    if (rep.step === 'setup') {
      const subs = subjects(V);
      const body = '<p style="margin-top:0">每位角色各寫一份，從自己的立場出發。每份都是一次獨立的 AI 呼叫，只帶：角色自己的設定與私下交代、看得到的資料、自己的內心想法、完整的公開對話；看不到其他角色的設定、交代與內心想法。</p>' +
        '<label>誰來寫</label>' + (V.roles.length ? picker('rp', V.roles, id => rep.roles.includes(id)) : '<p class="muted">這場沒有角色。</p>') +
        '<label for="rep-subj">觀察對象</label><select id="rep-subj">' + subs.map(s => '<option value="' + esc(s[0]) + '"' + (s[0] === rep.subject ? ' selected' : '') + '>' + esc(s[1]) + '</option>').join('') + '</select>' +
        '<label for="rep-focus">特別想了解的事 <span class="small muted">選填，例如：被質疑時的反應、適不適合這個團隊</span></label><textarea id="rep-focus" maxlength="1000">' + esc(rep.focus) + '</textarea>' +
        (rep.old.length ? '<h3>之前的報告（' + rep.old.length + '）</h3>' + rep.old.map(x => '<div style="display:flex;gap:8px;border-bottom:1px solid var(--line);padding:4px 0"><span>' + esc(x.roleName) + ' → ' + esc(x.subjectLabel) +
          '・<span class="small muted">' + esc(new Date(x.createdAt).toLocaleString('zh-TW', { hour12: false })) + '</span></span><a href="#" style="margin-left:auto" data-oldrep="' + x.id + '">查看</a></div>').join('') +
          '<div class="actions"><a class="btn sm" download href="' + H.API + '/reports/markdown">下載全部（Markdown）</a></div>' : '');
      open('觀察報告', body, '<button class="primary" id="rep-go"' + (V.roles.length ? '' : ' disabled') + '>產生報告</button>');
    } else if (rep.step === 'busy') {
      setBody('<p class="busy">' + rep.n + ' 位角色撰寫中，每份需要一點時間</p>', '<button class="primary" disabled>撰寫中…</button>');
    } else {
      const x = rep.results[rep.idx];
      if (!x) return;
      const tabs = rep.results.length > 1 ? '<div class="tabs">' + rep.results.map((y, i) => '<button class="sm' + (i === rep.idx ? ' primary' : '') + '" data-repi="' + i + '">' + esc(y.name) + (y.error ? '・失敗' : '') + '</button>').join('') + '</div>' : '';
      const leaks = x.leaks || [];
      const body = tabs + '<p style="margin-top:0"><b>' + esc(x.name) + '</b> 對「' + esc(x.subjectLabel) + '」的觀察' + (x.focus ? '・重點：' + esc(x.focus) : '') + '</p>' +
        (x.logId ? '<p class="small ' + (leaks.length ? 'bad' : 'ok') + '">' + (leaks.length ? '發現不該給這個角色的內容：' + esc(leaks.join('、')) : '洩漏檢查通過：送出內容不含其他角色的設定、私下交代或內心想法，也不含沒給這個角色看的資料。') +
          (H.boot.admin ? '　<a href="/logs/detail/' + x.logId + '" target="_blank">看送出的完整內容</a>' : '') + '</p>' : '') +
        '<pre>' + esc(x.error ? '產生失敗：' + x.error : x.text) + '</pre>';
      const ids = rep.results.filter(y => y.id).map(y => y.id).join(',');
      const foot = (rep.fromOld ? '' : '<button id="rep-back">回到設定</button>') + '<button id="rep-copy">複製' + (rep.results.length > 1 ? '全部' : '') + '</button>' +
        (ids ? '<a class="btn primary" download href="' + H.API + '/reports/markdown?ids=' + ids + '">下載' + (rep.results.length > 1 ? '全部' : '') + '</a>' : '');
      open('觀察報告', body, foot);
    }
  }
  function repMarkdown() {
    const V = H.view();
    return '# 觀察報告：' + V.stage.name + '\n\n' + rep.results.map(x => '## ' + x.name + ' → ' + x.subjectLabel + '\n' + (x.focus ? '重點：' + x.focus + '\n' : '') + '\n' + (x.error ? '（產生失敗：' + x.error + '）' : x.text)).join('\n\n') + '\n';
  }
  async function genReport() {
    rep.roles = picked('rp').map(Number);
    rep.subject = $('#rep-subj').value;
    rep.focus = $('#rep-focus').value.trim();
    if (!rep.roles.length) { H.toast('至少選一位角色', true); return; }
    rep.step = 'busy'; rep.n = rep.roles.length; rep.fromOld = false;
    drawReport();
    try {
      rep.results = await H.call('POST', '/reports', { roleIds: rep.roles, subject: rep.subject, focus: rep.focus });
      rep.step = 'view'; rep.idx = 0;
    } catch (e) { H.toast(e.message, true); rep.step = 'setup'; }
    if (dlg.open) drawReport();
  }

  // ---------------- 匯出對話、完整備份、另存成新場次（成品的 openXport、另存成新聊天室） ----------------
  const XP = [['sys', '系統訊息（輪替說明等只有主持人看得到的行）', false], ['thoughts', '各角色的內心獨白', false], ['briefs', '私下交代、角色自評與檢查目標', false],
    ['docs', '資料', false], ['reports', '觀察報告', true], ['retracted', '收回訊息的原文（不勾時只寫「某某收回了一則訊息」）', false]];
  function xpUrl() { return H.API + '/export/markdown?' + XP.map(x => x[0] + '=' + (document.querySelector('[data-xo="' + x[0] + '"]').checked ? 'true' : 'false')).join('&'); }
  function openExport() {
    const V = H.view();
    if (!V) { H.toast('還在載入，請稍候再按一次', true); return; }
    const body = '<h3 style="margin-top:0">匯出對話</h3><p class="small" style="margin-top:0">產生一份可以直接閱讀的 Markdown 檔：標題、場景說明、參與者、時間，以及每則公開發言的時間與發言者。下面勾選的內容只有主持人看得到，匯出前請想好這份檔案會給誰。</p>' +
      XP.map(x => '<label class="chk"><input type="checkbox" data-xo="' + x[0] + '"' + (x[2] ? ' checked' : '') + ' />' + esc(x[1]) + '</label>').join('') +
      '<div class="actions"><button id="xp-copy">複製</button><a class="btn primary" id="xp-dl" download href="#">下載 Markdown</a></div>' +
      '<h3>完整備份</h3><p class="small" style="margin-top:0">這一場的全部內容（含私密內容）與角色庫，格式和「多角色模擬」成品相同（multi-role-chat），可以在成品或另一台 RoleStage 匯入。</p>' +
      '<div class="actions"><a class="btn" download href="' + H.API + '/export/backup">下載完整備份（JSON）</a></div>' +
      (H.boot.admin ? '<h3>另存成新場次</h3><p class="small" style="margin-top:0">用這一場目前的設定（角色、私下交代、資料、真人、目標、限時）開一場新的，不帶對話；這一場不變。</p>' +
      '<label for="xp-name">新場次的名稱</label><input type="text" id="xp-name" maxlength="100" value="' + esc(V.stage.name + '（副本）') + '" />' +
      '<div class="actions"><button class="primary" id="xp-clone">另存並打開</button></div>' : '');
    open('匯出／另存：' + V.stage.name, body, '');
  }

  // ---------------- 邀請連結（成品的受試模式：受試者與觀察員） ----------------
  let invNew = null;
  async function openInvites() {
    const V = H.view();
    if (!V) { H.toast('還在載入，請稍候再按一次', true); return; }
    let list = [];
    try { list = await H.call('GET', '/invites'); } catch (e) { H.toast(e.message, true); }
    const rn = id => (V.roles.find(r => r.id === id) || {}).name || '已移出的角色';
    const when = d => d ? new Date(d).toLocaleString('zh-TW', { hour12: false }) : '';
    const body = '<p style="margin-top:0">把連結傳給別人，對方用瀏覽器打開就能加入這一場，不需要帳號。</p>' +
      '<ul class="small" style="margin-top:0"><li><b>參與者</b>：以真人身分加入、發言，只看得到公開的對話；角色的設定與想法看不到。</li>' +
      '<li><b>觀察員</b>：代表一個角色，看得到他的設定、私下交代、資料與內心獨白，可以對他耳語（只有那個角色知道）。</li></ul>' +
      (invNew ? '<div class="alert ok"><div>' + esc(invNew.label) + ' 的連結（只顯示這一次）：</div><div class="secret" style="margin-top:6px">' + esc(invNew.url) + '</div>' +
        '<div class="actions" style="margin-top:6px"><button class="sm" id="inv-copy">複製連結</button></div></div>' : '') +
      '<h3>產生連結</h3><div class="row"><div><label for="inv-kind">身分</label><select id="inv-kind">' + (V.spectate ? '' : '<option value="Participant">參與者（真人）</option>') + '<option value="Observer">觀察員</option></select></div>' +
      '<div id="inv-rolebox"><label for="inv-role">觀察員代表的角色</label><select id="inv-role">' + V.roles.map(r => '<option value="' + r.id + '">' + esc(r.name) + '</option>').join('') + '</select></div>' +
      '<div><label for="inv-name">稱呼</label><input type="text" id="inv-name" maxlength="64" placeholder="可以留給對方填" /></div></div>' +
      '<div class="actions"><button class="primary" id="inv-make">產生連結</button></div>' +
      '<h3>這一場的邀請（' + list.length + '）</h3>' + (list.length ? '<table><tr><th>稱呼</th><th>身分</th><th>加入</th><th>最近</th><th></th></tr>' + list.slice().reverse().map(i =>
        '<tr><td>' + esc(i.name) + '</td><td>' + (i.kind === 'Observer' ? '觀察員：' + esc(rn(i.roleId)) : '參與者') + '</td><td class="small">' + (i.joinedAt ? when(i.joinedAt) : '<span class="muted">還沒加入</span>') + '</td>' +
        '<td class="small">' + when(i.lastSeenAt) + '</td><td>' + (i.revoked ? '<span class="muted small">已撤銷</span>' : '<button class="sm danger" data-invdel="' + i.id + '">撤銷</button>') + '</td></tr>').join('') + '</table>' : '<p class="muted small">還沒有邀請。</p>');
    open('邀請：' + V.stage.name, body, '');
    const kind = $('#inv-kind');
    const sync = () => { $('#inv-rolebox').style.display = kind.value === 'Observer' ? '' : 'none'; };
    kind.addEventListener('change', sync); sync();
  }

  // ---------------- 事件 ----------------
  document.addEventListener('click', e => {
    const t = e.target.closest('button,a');
    if (!t) return;
    const d = t.dataset;
    if (t.id === 'h-mem') openMemory();
    else if (t.id === 'h-inv') { invNew = null; openInvites(); }
    else if (t.id === 'inv-make') {
      const kind = $('#inv-kind').value, roleId = kind === 'Observer' ? +$('#inv-role').value : null;
      H.call('POST', '/invites', { kind, roleId, name: $('#inv-name').value.trim() || null }).then(r => {
        invNew = { url: r.url, label: r.invite.kind === 'Observer' ? '觀察員「' + r.invite.name + '」' : '參與者「' + r.invite.name + '」' };
        openInvites();
      }, e => H.toast(e.message, true));
    }
    else if (t.id === 'inv-copy') navigator.clipboard.writeText(invNew.url).then(() => H.toast('已複製連結'), () => H.toast('無法複製，請手動選取', true));
    else if (d.invdel) { if (confirm('撤銷這個邀請？對方會立刻無法再讀取或發言。')) H.call('DELETE', '/invites/' + d.invdel).then(() => { invNew = null; openInvites(); }, e => H.toast(e.message, true)); }
    else if (t.id === 'h-xp') openExport();
    else if (t.id === 'xp-dl') t.href = xpUrl();
    else if (t.id === 'xp-copy') {
      fetch(xpUrl(), { credentials: 'same-origin' }).then(r => r.ok ? r.text() : Promise.reject(new Error('HTTP ' + r.status)))
        .then(x => navigator.clipboard.writeText(x)).then(() => H.toast('已複製這場的對話（Markdown）'), e => H.toast('無法複製：' + e.message, true));
    }
    else if (t.id === 'xp-clone') {
      t.disabled = true;
      H.call('POST', '/clone', { name: $('#xp-name').value.trim() }).then(r => { location.href = '/host/' + r.id; }, e => { H.toast(e.message, true); t.disabled = false; });
    }
    else if (t.id === 'h-rep') openReport();
    else if (t.id === 'mem-gen') genMemory();
    else if (t.id === 'mem-save') saveMemory();
    else if (t.id === 'mem-rep') { e.preventDefault(); openReport(); }
    else if (t.id === 'rep-go') genReport();
    else if (t.id === 'rep-back') { rep.step = 'setup'; H.call('GET', '/reports').then(x => { rep.old = x; }, () => { }).finally(drawReport); }
    else if (t.id === 'rep-copy') { navigator.clipboard.writeText(repMarkdown()).then(() => H.toast('已複製'), () => H.toast('無法複製', true)); }
    else if (d.repi !== undefined) { rep.idx = +d.repi; drawReport(); }
    else if (d.oldrep) {
      e.preventDefault();
      const x = rep.old.find(y => String(y.id) === d.oldrep);
      if (!x) return;
      rep.results = [{ id: x.id, roleId: x.roleId, name: x.roleName, subjectLabel: x.subjectLabel, focus: x.focus, text: x.text }];
      rep.idx = 0; rep.step = 'view'; rep.fromOld = true;
      drawReport();
      $('#dlg-foot').insertAdjacentHTML('afterbegin', '<button id="rep-back">回到設定</button>');
    }
  });

  // 切換場次（只有管理員）：進行中、已散會分組
  (function () {
    const sel = $('#h-switch');
    const list = H.boot.stages || [];
    if (!sel || list.length < 2) return;
    const grp = (label, xs) => xs.length ? '<optgroup label="' + label + '">' + xs.map(x => '<option value="' + x.id + '"' + (x.id === H.ID ? ' selected' : '') + '>' + esc(x.name) + '</option>').join('') + '</optgroup>' : '';
    sel.innerHTML = grp('進行中', list.filter(x => x.open)) + grp('已散會', list.filter(x => !x.open)) + '<option value="all">全部場次…</option>';
    sel.style.display = '';
    sel.addEventListener('change', () => { location.href = sel.value === 'all' ? '/stages' : '/host/' + sel.value; });
  })();

  window.RSTools = { openMemory, openReport };
})();
