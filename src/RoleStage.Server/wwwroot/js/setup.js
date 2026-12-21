// 場景設定（成品的 drawRoomForm、readRoomForm、applyTpl、costHint）。送出時整份設定寫進隱藏欄位 Data。
(function () {
  'use strict';
  const boot = JSON.parse(document.getElementById('setup-boot').textContent);
  const $ = s => document.querySelector(s);
  const esc = s => String(s == null ? '' : s).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const role = id => boot.roles.find(r => r.id === id);
  const d = boot.draft;
  d.briefs = d.briefs || {};
  d.docs = d.docs || [];
  d.tpl = '';
  const box = $('#setup');
  // 附圖：開新場次時先傳到管理頁（還沒有場次），修改既有場次時傳到那一場
  const imgUp = boot.mode === 'new' ? '/api/admin/images' : '/api/stages/' + boot.stage.id + '/host/images';
  const localImg = new Map();
  const imgSrc = id => localImg.get(id) || (boot.mode === 'new' ? '/api/admin/images/' + id : '/api/stages/' + boot.stage.id + '/host/images/' + id);
  d.docs.forEach(x => { x.imgs = x.imgs || []; });

  // 參與者依標籤篩選時選的標籤
  const pkTags = new Set(), pkQ = {};
  // 套用文字與標籤篩選（篩掉的人還是保持勾選，只是暫時不顯示）
  function pkApply(name) {
    const f = document.querySelector('[data-pkfilter="' + name + '"]'), q = f ? f.value.trim().toLowerCase() : '';
    document.querySelectorAll('input[name="' + name + '"]').forEach(x => {
      const l = x.closest('label'), tags = (l.dataset.pktags || '').split(',').filter(Boolean).map(Number);
      const okTag = name !== 'part' || pkTags.size === 0 || tags.some(t => pkTags.has(t));
      l.hidden = !((!q || l.dataset.pkname.includes(q)) && okTag);
      if (l.parentElement.classList.contains('pkitem')) l.parentElement.hidden = l.hidden;
    });
  }
  // 勾選清單：全選、全清除，超過 6 人可以篩選（成品的 picker）
  function picker(name, items, checked, empty) {
    if (!items.length) return '<p class="small muted">' + esc(empty || '沒有可選的項目') + '</p>';
    return '<div class="small" style="margin:2px 0 4px"><span data-pkcount="' + name + '"></span>　<a href="#" data-pkall="' + name + '">全選</a>　<a href="#" data-pknone="' + name + '">全清除</a>' +
      (items.length > 6 ? '　<input type="text" data-pkfilter="' + name + '" placeholder="篩選：名字、別名或標籤" style="width:200px;padding:2px 6px" />' : '') + '</div>' +
      // 參與者可以依標籤篩選（比照角色庫：選多個時符合任一個）
      (name === 'part' && (boot.tags || []).length ? '<div class="tagbar" style="margin:0 0 4px">' + boot.tags.map(t => '<button type="button" class="tag" data-pktag="' + t.id + '" aria-pressed="' + pkTags.has(t.id) + '"><span class="tdot" style="background:var(--tag-' + esc(t.color) + ')"></span>' + esc(t.name) + '</button>').join('') + '</div>' : '') +
      '<div class="pick">' + items.map(x => (x.info && name === 'part' ? '<span class="pkitem">' : '') + '<label class="chk"' + (x.info && x.info.persona ? ' title="' + esc(x.info.persona.slice(0, 120)) + '"' : '') + ' data-pktags="' + esc((x.tagIds || []).join(',')) + '" data-pkname="' + esc((x.name + ' ' + (x.aliases || '') + ' ' + (x.tagNames || '')).toLowerCase()) + '"><input type="checkbox" name="' + name + '" value="' + x.id + '"' + (checked(x.id) ? ' checked' : '') + ' />' +
        '<span class="dot" style="background:' + esc(x.color) + '"></span>' + esc(x.name) + '</label>' +
        (x.info && name === 'part' ? '<button type="button" class="ri" data-rinfo="' + x.id + '" title="看「' + esc(x.name) + '」的設定" aria-label="看「' + esc(x.name) + '」的設定">ⓘ</button></span>' : '')).join('') + '</div>';
  }

  // 角色的設定（不用離開這一頁）：人格、技能、發言習慣、記憶、標籤
  const TIER = { quick: '快速', default: '一般', complex: '深思' };
  function roleInfo(id) {
    const x = role(id); if (!x || !x.info) return;
    let dlg = $('#ri-dlg');
    if (!dlg) { dlg = document.createElement('dialog'); dlg.id = 'ri-dlg'; dlg.className = 'dlg'; document.body.appendChild(dlg); }
    const tags = (boot.tags || []).filter(t => (x.tagIds || []).includes(t.id));
    const sec = (label, v) => '<h3 style="margin:12px 0 4px;font-size:14px">' + label + '</h3>' + (v ? '<div style="white-space:pre-wrap">' + esc(v) + '</div>' : '<div class="muted">（空）</div>');
    const on = !!document.querySelector('input[name="part"][value="' + id + '"]:checked');
    dlg.innerHTML = '<div class="dh"><span class="dot" style="background:' + esc(x.color) + '"></span><h2>' + esc(x.name) + '</h2><button type="button" class="x sm" data-riclose>關閉</button></div>' +
      '<div class="db"><div class="small muted">' + [x.aliases ? '別名：' + esc(x.aliases.split('\n').join('、')) : '', '等級：' + (TIER[x.info.tier] || '一般')].filter(Boolean).join('　') + '</div>' +
      (tags.length ? '<div style="margin-top:6px">' + tags.map(t => '<span class="tag"><span class="tdot" style="background:var(--tag-' + esc(t.color) + ')"></span>' + esc(t.name) + '</span>').join('') + '</div>' : '') +
      sec('人格與背景', x.info.persona) + sec('知識與技能', x.info.skills) + sec('發言習慣', x.info.style) + sec('記憶', x.info.memory) + '</div>' +
      '<div class="df">' + (boot.admin ? '<a class="btn" href="/roles/edit/' + id + '" target="_blank" rel="noopener">在新分頁編輯</a>' : '') +
      '<button type="button" class="' + (on ? '' : 'primary') + '" data-ritoggle="' + id + '">' + (on ? '移出這一場' : '加入這一場') + '</button></div>';
    if (!dlg.open) dlg.showModal();
  }
  document.addEventListener('click', e => {
    const t = e.target.closest('[data-riclose],[data-ritoggle]');
    if (!t) return;
    const dlg = $('#ri-dlg');
    if (t.dataset.ritoggle) {
      const cb = document.querySelector('input[name="part"][value="' + t.dataset.ritoggle + '"]');
      if (cb) { cb.checked = !cb.checked; read(); draw(); saveDraft(); }
    }
    dlg.close();
  });
  function pkCount() {
    document.querySelectorAll('[data-pkcount]').forEach(el => {
      const n = el.dataset.pkcount;
      el.textContent = '已選 ' + document.querySelectorAll('input[name="' + n + '"]:checked').length + ' / ' + document.querySelectorAll('input[name="' + n + '"]').length;
    });
  }

  function draw() {
    const parts = d.roleIds.map(role).filter(Boolean);
    const h = [];
    h.push('<div class="row"><div><label for="rm-name">名稱</label><input type="text" id="rm-name" maxlength="100" value="' + esc(d.name) + '" /></div>' +
      '<div><label for="rm-tpl">' + (boot.mode === 'edit' ? '套用範本到這一場 <span class="small muted">會改寫場景、稱呼與目標，不會開新場次</span>' : '場景範本 <span class="small muted">套用後填入建議內容，再自行修改</span>') + '</label>' +
      '<select id="rm-tpl"><option value="">（不套用）</option>' + boot.templates.map(t => '<option value="' + t.key + '"' + (d.tpl === t.key ? ' selected' : '') + '>' + esc(t.label) + '</option>').join('') + '</select></div></div>');
    if (boot.mode === 'edit') h.push('<p class="small muted" style="margin:6px 0 0">你正在修改「' + esc(boot.stage.name) + '」。要另開一場，按下方的「另存成新場次」。</p>');
    h.push('<label for="rm-topic">場景與背景 <span class="small muted">所有參與者都看得到</span></label><textarea id="rm-topic" style="min-height:110px">' + esc(d.topic) + '</textarea>');
    h.push('<label class="chk"><input type="checkbox" id="rm-spect"' + (d.spectate ? ' checked' : '') + ' />主持方旁觀（不在場）</label>' +
      '<p class="small muted" style="margin:0">角色之間自己對話，不會把你當成在場的人，也不會停下來等你回答；你可以用旁白推進情節、代替角色發言或點名。下方「你的稱呼與身分」不會送給角色。</p>');
    h.push('<div id="rm-hostbox"' + (d.spectate ? ' hidden' : '') + '><div class="row"><div><label for="rm-hn">你在場景中的稱呼 <span class="small muted">角色會這樣叫你，預設「主持人」</span></label>' +
      '<input type="text" id="rm-hn" maxlength="64" value="' + esc(d.hostName) + '" placeholder="例如：應徵者、新同事" /></div>' +
      '<div><label for="rm-ha">你的身分 <span class="small muted">所有參與者都看得到</span></label><input type="text" id="rm-ha" maxlength="300" value="' + esc(d.hostAs) + '" placeholder="例如：剛到職的新同事、來應徵的候選人" /></div></div>' +
      (boot.stage && boot.stage.humans > 1 ? '<p class="small muted" style="margin:4px 0 0">這場還有其他真人，在主持頁的「真人」區修改。</p>' : '') + '</div>');
    const linked = boot.stage && boot.stage.channel && boot.stage.channel !== 'None';
    if (linked) h.push('<p class="small muted" style="margin:10px 0 0">這一場接在 ChatNow 群組：角色的加入與移出請在群組選單的「AI 角色」操作，這裡的變更不會套用。</p>');
    h.push('<label>誰參與' + (boot.mode === 'edit' ? ' <span class="small muted">加入或移出的角色會記在系統訊息；移出的人之前說過的話會留著</span>' : '') + '</label>' +
      picker('part', boot.roles, id => d.roleIds.includes(id), '角色庫是空的，先到「角色庫」新增或匯入角色。'));

    h.push('<h2>資料</h2><p class="small muted" style="margin-top:0">履歷、職務需求、報表或規格圖等，可以只給部分角色看；你自己永遠看得到。每份文字最多送出 8000 字、最多 4 張圖（AI 來源要標示看得懂圖片才會送圖）。</p>');
    d.docs.forEach((doc, i) => {
      h.push('<div class="rolecard"><div style="display:flex;gap:6px"><input type="text" data-di="' + i + '" data-dk="title" maxlength="60" value="' + esc(doc.title) + '" placeholder="標題，例如：履歷" />' +
        '<button type="button" class="sm" data-docdel="' + i + '">移除</button></div>' +
        '<textarea data-di="' + i + '" data-dk="text" placeholder="貼上內容" style="margin-top:6px">' + esc(doc.text) + '</textarea>' +
        '<div class="imgs">' + (doc.imgs || []).map((id, k) => '<span class="ph"><img src="' + esc(imgSrc(id)) + '" alt="資料附圖 ' + (k + 1) + '" /><button type="button" class="sm x" data-dimgdel="' + i + ':' + k + '">×</button></span>').join('') +
        ((doc.imgs || []).length < 4 ? '<label class="btn sm" style="margin:0;align-self:center">加入圖片<input type="file" accept="image/*" multiple data-dimgadd="' + i + '" hidden /></label>' : '') + '</div>' +
        '<label class="chk"><input type="checkbox" data-dall="' + i + '"' + (doc.all !== false ? ' checked' : '') + ' />所有角色都看得到</label>' +
        (doc.all !== false ? '' : picker('vis' + i, parts, id => (doc.vis || []).includes(id), '先選參與者')) + '</div>');
    });
    h.push('<div class="actions" style="margin-top:4px"><button type="button" class="sm" id="doc-add">新增資料</button><label class="btn sm" style="margin:0;font-weight:normal">從文字檔新增<input type="file" id="doc-file" accept=".txt,.md,.csv,text/*" multiple hidden /></label></div>' +
      '<p class="small muted" id="rm-cost"></p>');

    h.push('<h2>私下交代</h2><p class="small muted" style="margin-top:0">只有該角色看得到，例如這次的目標或評估重點、對其他人的既有印象、不能說破的事。交代裡有目標的角色會隨著對話自評進度，只有你看得到。</p>');
    if (parts.length) {
      if (parts.length > 6) h.push('<input type="text" id="brief-filter" placeholder="篩選角色" style="max-width:220px;margin-bottom:6px" />');
      for (const p of parts) {
        const b = d.briefs[p.id] || '';
        h.push('<details class="rolecard" data-briefname="' + esc(p.name.toLowerCase()) + '"' + (b.trim() || parts.length <= 4 ? ' open' : '') + '><summary><span class="dot" style="background:' + esc(p.color) + '"></span>' + esc(p.name) +
          ' <span class="small muted" style="font-weight:normal">' + esc(b.trim() ? b.trim().slice(0, 40) : '（未填）') + '</span></summary><textarea data-brief="' + p.id + '" maxlength="3000">' + esc(b) + '</textarea></details>');
      }
    } else h.push('<p class="small muted">先勾選參與者。</p>');

    h.push('<h2>對話節奏</h2><div class="row"><div><label for="rm-max">自動續聊上限 <span class="small muted">你每說一次話，角色之間最多來回幾輪</span></label><input type="number" id="rm-max" min="1" max="40" value="' + d.maxTurns + '" /></div>' +
      '<div><label for="rm-quiet">等對方打完字（秒） <span class="small muted">最後一則送出未滿這個秒數時，角色先不開口</span></label><input type="number" id="rm-quiet" min="0" max="60" value="' + d.quietSec + '" /></div>' +
      // 節奏：0 快速（原本的速度）、1 真人速度、2 立即
      '<div><label for="rm-pacing">發言速度 <span class="small muted">一次說好幾則時怎麼送出</span></label><select id="rm-pacing">' +
      [[1, '真人速度：依字數打字，接在聊天群組時顯示「正在輸入」'], [0, '快速：每則之間停一下'], [2, '立即：一次全部送出']].map(([v, t]) => '<option value="' + v + '"' + ((d.pacing || 0) === v ? ' selected' : '') + '>' + t + '</option>').join('') +
      '</select></div></div>' +
      '<label class="chk"><input type="checkbox" id="rm-lite"' + (d.thinkLite ? ' checked' : '') + ' />角色精簡思考 <span class="small muted">每位角色決定要不要發言前少想一點，省額度；回應可能比較直接（支援的 AI 來源才有作用）</span></label>' +
      '<p class="small muted">用量的基本單位：每一輪會讓每位可以發言的角色各呼叫一次（上一位發言者除外），每次帶他自己的設定、場景和公開面板最近 40 則。下面的選項都是在這之上增加。</p>');
    h.push('<h2>進階設定</h2><p class="small muted" style="margin-top:0">都是選用的，預設只開內心獨白。</p>' +
      '<label class="chk"><input type="checkbox" id="rm-th"' + (d.thoughtsOn ? ' checked' : '') + ' />內心獨白</label>' +
      '<p class="small muted" style="margin:0">每個角色每次回覆多寫一兩句沒說出口的想法，只有你看得到。用量：每次呼叫的輸出多幾十字，提示裡多帶自己最近 3 則想法。</p>' +
      '<label for="rm-limit">時間限制（分鐘） <span class="small muted">0 = 不限</span></label><input type="number" id="rm-limit" min="0" max="240" value="' + d.limitMin + '" style="max-width:140px" />' +
      '<p class="small muted" style="margin:4px 0 0">從第一次發言開始計時，時間到自動散會。不會多呼叫 AI，只在角色提示裡多一行剩餘時間。</p>' +
      '<label for="rm-goal">檢查目標 <span class="small muted">判定者只看公開對話。可以寫整場的目標，也可以逐條寫各角色的目標，有新達成的會通知你，不會散會。角色看不到這裡；要讓角色知道，請寫進場景說明（大家都知道）或私下交代（只有那個角色知道）</span></label>' +
      '<textarea id="rm-goal" maxlength="2000">' + esc(d.goal) + '</textarea>' +
      '<label class="chk"><input type="checkbox" id="rm-goalauto"' + (d.goalAuto ? ' checked' : '') + ' />自動檢查目標</label>' +
      '<p class="small muted" style="margin:0">開：每次對話停下來時判定一次，多一次 AI 呼叫，送出目標與最近 200 則公開對話；全部達成後就不再自動判定。關：只有按主持頁的「檢查目標」才判定；沒填目標就完全不會呼叫。</p>' +
      '<label for="rm-prov">AI 來源</label><select id="rm-prov" style="max-width:320px"><option value="">預設</option>' +
      boot.providers.map(p => '<option value="' + p.id + '"' + (d.providerId === p.id ? ' selected' : '') + '>' + esc(p.name) + (p.isDefault ? '（預設）' : '') + '</option>').join('') + '</select>');
    box.innerHTML = h.join('');
    // 重畫後保留篩選條件
    document.querySelectorAll('[data-pkfilter]').forEach(f => { f.value = pkQ[f.dataset.pkfilter] || ''; pkApply(f.dataset.pkfilter); });
    pkApply('part');
    pkCount();
    cost();
  }

  function read() {
    if (!$('#rm-name')) return;
    d.name = $('#rm-name').value.trim();
    d.topic = $('#rm-topic').value.trim();
    d.spectate = $('#rm-spect').checked;
    d.hostName = $('#rm-hn').value.trim();
    d.hostAs = $('#rm-ha').value.trim();
    d.roleIds = [...document.querySelectorAll('input[name="part"]:checked')].map(x => +x.value);
    document.querySelectorAll('[data-di]').forEach(el => { d.docs[+el.dataset.di][el.dataset.dk] = el.value; });
    document.querySelectorAll('[data-dall]').forEach(el => {
      const i = +el.dataset.dall, doc = d.docs[i], bs = [...document.querySelectorAll('input[name="vis' + i + '"]')];
      doc.all = el.checked;
      if (bs.length) doc.vis = bs.filter(b => b.checked).map(b => +b.value);
    });
    document.querySelectorAll('[data-brief]').forEach(el => { d.briefs[el.dataset.brief] = el.value; });
    d.maxTurns = Math.max(1, Math.min(40, Math.round(+$('#rm-max').value) || 8));
    const q = Math.round(+$('#rm-quiet').value);
    d.quietSec = Number.isFinite(q) ? Math.max(0, Math.min(60, q)) : 4;
    d.thinkLite = $('#rm-lite').checked;
    d.pacing = +$('#rm-pacing').value;
    d.thoughtsOn = $('#rm-th').checked;
    d.limitMin = Math.max(0, Math.min(240, Math.round(+$('#rm-limit').value) || 0));
    d.goal = $('#rm-goal').value.trim();
    d.goalAuto = $('#rm-goalauto').checked;
    d.providerId = $('#rm-prov').value ? +$('#rm-prov').value : null;
  }

  // 成品的 costHint：資料每一輪都要重新送給看得到的角色
  function cost() {
    const el = $('#rm-cost');
    if (!el) return;
    const parts = [...document.querySelectorAll('input[name="part"]:checked')].map(x => +x.value);
    const docs = d.docs.map((doc, i) => { const ta = document.querySelector('[data-di="' + i + '"][data-dk="text"]'); return { ...doc, text: ta ? ta.value : doc.text }; });
    let ch = 0;
    for (const id of parts) ch += docs.filter(x => (x.text || '').trim() && (x.all !== false || (x.vis || []).includes(id))).reduce((s, x) => s + Math.min(8000, (x.text || '').trim().length), 0);
    el.textContent = ch ? '用量：角色每次呼叫都沒有記憶，資料每一輪都要重新送給看得到的角色。以目前設定，每一輪合計多送約 ' + ch.toLocaleString() + ' 字（' + parts.length + ' 位角色各自看得到的部分加總）。' : '用量：沒有資料時不會增加。';
  }

  function applyTpl(k) {
    const t = boot.templates.find(x => x.key === k);
    if (!t) return;
    read();
    d.tpl = k;
    d.topic = t.topic; d.hostName = t.hostName; d.hostAs = t.hostAs; d.goal = t.goal; d.limitMin = t.limit;
    if (t.maxTurns) d.maxTurns = t.maxTurns;
    if (boot.mode === 'new' && (!d.name || boot.templates.some(x => x.name === d.name))) d.name = t.name;
    for (const title of t.docs) if (!d.docs.some(x => x.title === title)) d.docs.push({ title, text: '', all: true, vis: [], imgs: [] });
    draw();
  }

  box.addEventListener('click', e => {
    const a = e.target.closest('a,button');
    if (!a) return;
    if (a.dataset.rinfo) { roleInfo(+a.dataset.rinfo); return; }
    if (a.dataset.pktag) {
      const id = +a.dataset.pktag;
      if (pkTags.has(id)) pkTags.delete(id); else pkTags.add(id);
      a.setAttribute('aria-pressed', String(pkTags.has(id)));
      pkApply('part');
    } else if (a.dataset.pkall || a.dataset.pknone) {
      e.preventDefault();
      const n = a.dataset.pkall || a.dataset.pknone;
      document.querySelectorAll('label:not([hidden]) > input[name="' + n + '"]').forEach(x => { x.checked = !!a.dataset.pkall; });
      if (n === 'part') { read(); draw(); } else { pkCount(); cost(); }
    } else if (a.id === 'doc-add') { read(); d.docs.push({ title: '', text: '', all: true, vis: [], imgs: [] }); draw(); }
    else if (a.dataset.docdel !== undefined) { read(); d.docs.splice(+a.dataset.docdel, 1); draw(); }
    else if (a.dataset.dimgdel) { read(); const [i, k] = a.dataset.dimgdel.split(':').map(Number); d.docs[i].imgs.splice(k, 1); draw(); }
  });
  box.addEventListener('change', async e => {
    const t = e.target;
    if (t.dataset.dimgadd !== undefined) {
      read();
      const doc = d.docs[+t.dataset.dimgadd], fs = [...t.files]; t.value = '';
      for (const f of fs) {
        if (doc.imgs.length >= 4) { alert('每份資料最多 4 張圖'); break; }
        try { const up = await window.RSImages.upload(imgUp, f); localImg.set(up.id, up.data); doc.imgs.push(up.id); }
        catch (err) { alert('無法加入圖片：' + err.message); }
      }
      draw();
      return;
    }
    if (t.id === 'rm-tpl') applyTpl(t.value);
    else if (t.id === 'rm-spect') $('#rm-hostbox').hidden = t.checked;
    else if (t.name === 'part' || t.dataset.dall !== undefined) { read(); draw(); }
    else if (t.id === 'doc-file') {
      read();
      for (const f of [...t.files]) d.docs.push({ title: f.name.replace(/\.[^.]+$/, '').slice(0, 60), text: (await f.text()).slice(0, 20000), all: true, vis: [], imgs: [] });
      draw();
    } else { pkCount(); cost(); }
  });
  box.addEventListener('input', e => {
    const t = e.target;
    if (t.dataset.pkfilter) {
      pkQ[t.dataset.pkfilter] = t.value;
      pkApply(t.dataset.pkfilter);
    } else if (t.id === 'brief-filter') {
      const q = t.value.trim().toLowerCase();
      document.querySelectorAll('[data-briefname]').forEach(x => { x.hidden = !!q && !x.dataset.briefname.includes(q); });
    } else if (t.dataset.dk === 'text') cost();
  });
  // 沒送出的內容暫存在這個分頁（sessionStorage，關掉分頁就清掉）：切到別的頁面再回來可以還原
  const draftKey = 'rs-setup:' + (boot.mode === 'new' ? 'new' : boot.stage.id);
  let saveTimer = 0, submitted = false;
  function saveDraft() {
    clearTimeout(saveTimer);
    if (submitted) return;
    saveTimer = setTimeout(() => { try { read(); sessionStorage.setItem(draftKey, JSON.stringify({ t: Date.now(), d })); } catch (e) { } }, 300);
  }
  box.addEventListener('input', saveDraft);
  box.addEventListener('change', saveDraft);
  // 上次沒送出的內容：讀進記憶體，讓使用者決定要不要還原（之後的輸入會蓋掉暫存，但這份還在）
  let pending = null;
  try {
    const x = JSON.parse(sessionStorage.getItem(draftKey) || 'null');
    const same = x && JSON.stringify(x.d) === JSON.stringify(d);
    if (x && x.d && !same && Date.now() - x.t < 24 * 3600 * 1000) pending = x;
  } catch (e) { }
  if (pending) {
    const bar = document.createElement('div');
    bar.className = 'alert ok';
    bar.id = 'setup-restore';
    bar.innerHTML = '這個分頁有上次沒送出的內容（' + esc(new Date(pending.t).toLocaleString('zh-TW', { hour12: false })) + (pending.d.name ? '，「' + esc(pending.d.name) + '」' : '') + '）。' +
      '<button type="button" class="sm primary" id="setup-restore-yes" style="margin-left:8px">還原</button> <button type="button" class="sm" id="setup-restore-no">不用了</button>';
    $('#setup-form').before(bar);
    $('#setup-restore-yes').addEventListener('click', () => {
      Object.keys(d).forEach(k => delete d[k]);
      Object.assign(d, pending.d);
      d.briefs = d.briefs || {}; d.docs = d.docs || []; d.tpl = '';
      d.docs.forEach(x => { x.imgs = x.imgs || []; });
      // 已經不在角色庫的角色拿掉
      d.roleIds = (d.roleIds || []).filter(id => role(id));
      draw(); bar.remove();
      try { sessionStorage.setItem(draftKey, JSON.stringify({ t: Date.now(), d })); } catch (e) { }
    });
    $('#setup-restore-no').addEventListener('click', () => { bar.remove(); try { sessionStorage.removeItem(draftKey); } catch (e) { } });
  }
  $('#setup-form').addEventListener('submit', () => {
    // 按按鈕時文字框失去焦點會觸發 change：送出後不再暫存，免得把剛清掉的又存回去
    submitted = true; clearTimeout(saveTimer);
    try { sessionStorage.removeItem(draftKey); } catch (e) { }
    read();
    const out = { ...d, briefs: Object.fromEntries(Object.entries(d.briefs).filter(([k]) => d.roleIds.includes(+k))) };
    delete out.tpl;
    $('#setup-data').value = JSON.stringify(out);
  });
  draw();
  if (boot.tpl) { $('#rm-tpl').value = boot.tpl; applyTpl(boot.tpl); }
})();
