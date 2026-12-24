// 從對話紀錄建立角色（成品的 openConv、drawConv、cleanConv、parseTranscript、convNext、convCommit），
// 以及逐一選擇處理方式的角色包匯入（openPkg）。解析對話的程式照成品；呼叫 AI 與寫入在伺服器。
(function () {
  'use strict';
  const boot = JSON.parse(document.getElementById('cv-boot').textContent);
  const $ = s => document.querySelector(s);
  const esc = s => String(s == null ? '' : s).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const uniq = a => [...new Set(a)];
  const body = $('#cv'), foot = $('#cv-foot');
  const getRole = id => boot.roles.find(r => String(r.id) === String(id));
  const COLORS = boot.colors;
  const TIERS = { quick: '快速', default: '一般', complex: '深思' };
  const color = c => /^#[0-9a-f]{6}$/i.test(c || '') ? c : '#7a8a90';
  const CV_FIELDS = [['persona', '人格與背景'], ['skills', '知識與技能'], ['style', '發言習慣'], ['memory', '記憶']];
  const norm = t => String(t || '').replace(/\s+/g, '').toLowerCase();
  let C = { step: 'input', text: boot.text || '', err: boot.err || '' };

  // 讀文字檔：先當 UTF-8，不是的話改用 Big5（台灣 Windows 記事本的舊預設）
  async function readText(f) {
    const buf = await f.arrayBuffer();
    try { return new TextDecoder('utf-8', { fatal: true }).decode(buf); }
    catch (e) { try { return new TextDecoder('big5').decode(buf); } catch (e2) { return new TextDecoder().decode(buf); } }
  }

  async function call(path, data) {
    const r = await fetch('/api/admin/' + path, { method: 'POST', credentials: 'same-origin', headers: { 'Content-Type': 'application/json', 'X-RoleStage': '1' }, body: JSON.stringify(data) });
    const j = await r.json().catch(() => null);
    if (!r.ok) throw new Error((j && (j.title || j.code)) || ('HTTP ' + r.status));
    return j;
  }

  // ---------------- 成品的 parseJSON、flat、pick、autoMatch、cleanConv ----------------
  function parseJSON(t) { t = String(t || '').replace(/```(?:json)?/gi, ''); const a = t.indexOf('{'), b = t.lastIndexOf('}'); if (a < 0 || b < a) return null; try { return JSON.parse(t.slice(a, b + 1)); } catch (e) { return null; } }
  function flat(v) {
    if (v == null) return '';
    if (typeof v === 'string') return v;
    if (typeof v === 'number' || typeof v === 'boolean') return String(v);
    if (Array.isArray(v)) return v.map(flat).filter(Boolean).join('、');
    if (typeof v === 'object') return Object.entries(v).map(([k, x]) => { const t = flat(x); return t ? (/^\d+$/.test(k) ? t : k + '：' + t) : ''; }).filter(Boolean).join('；');
    return '';
  }
  function pick(x, keys) { for (const k of keys) if (x && x[k] != null && flat(x[k]).trim()) return flat(x[k]).trim(); return ''; }
  function autoMatch(name, labels) {
    const keys = [name, ...labels].map(norm).filter(Boolean);
    return boot.roles.find(x => [x.name, ...(x.aliases || [])].map(norm).some(k => keys.includes(k))) || null;
  }
  function cleanConv(j) {
    const s = (v, n) => flat(v).trim().slice(0, n), arr = v => (Array.isArray(v) ? v : typeof v === 'string' ? v.split(/[、,，]/) : []).map(x => flat(x).trim().slice(0, 40)).filter(Boolean);
    const list = Array.isArray(j && j.roles) ? j.roles : Array.isArray(j && j.characters) ? j.characters : Array.isArray(j && j.speakers) ? j.speakers : [];
    const roles = list.map(x => x && typeof x === 'object' && x.settings && typeof x.settings === 'object' ? { ...x.settings, ...x } : x).filter(x => x && pick(x, ['name', '名字', '名稱'])).slice(0, 8).map((x, i) => {
      const name = pick(x, ['name', '名字', '名稱']).slice(0, 20), labels = arr(x.labels || x.aliases); if (!labels.includes(name)) labels.push(name);
      const m = autoMatch(name, labels);
      return {
        action: m ? String(m.id) : 'new', match: m ? String(m.id) : null, name, labels, tier: 'default', color: COLORS[(boot.roles.length + i) % COLORS.length],
        persona: pick(x, ['persona', 'personality', '人格', '人格與背景', '性格', '背景']).slice(0, 1500), skills: pick(x, ['skills', 'skill', 'expertise', '知識與技能', '技能', '專長']).slice(0, 1500),
        style: pick(x, ['style', 'speakingStyle', '發言習慣', '說話風格', '語氣']).slice(0, 1200), memory: pick(x, ['memory', '記憶']).slice(0, 800),
      };
    });
    const h = j && j.host && typeof j.host === 'object' ? j.host : null;
    if (h) {
      const labels = arr(h.labels || h.aliases), name = (pick(h, ['name', '名字', '名稱']) || labels[0] || '我').slice(0, 20); if (name !== '我' && !labels.includes(name)) labels.push(name);
      const hm = name !== '我' ? autoMatch(name, labels) : null;
      roles.push({
        self: true, action: hm ? String(hm.id) : 'host', match: hm ? String(hm.id) : null, name, labels, tier: 'default', color: COLORS[(boot.roles.length + roles.length) % COLORS.length],
        persona: pick(h, ['persona', 'personality', '人格', '人格與背景', '性格', '背景']).slice(0, 1500), skills: pick(h, ['skills', 'skill', 'expertise', '知識與技能', '技能', '專長']).slice(0, 1500),
        style: pick(h, ['style', 'speakingStyle', '發言習慣', '說話風格', '語氣']).slice(0, 1200), memory: pick(h, ['memory', '記憶']).slice(0, 800),
      });
    }
    return { roomName: s(j && j.roomName, 40) || '匯入的對話', topic: s(j && j.topic, 1500), roles };
  }

  // ---------------- 成品的 parseTranscript、parseBlocks ----------------
  const escRe = t => t.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const NOISE = [/^(?:上午|下午|AM|PM|am|pm)?\s*\d{1,2}:\d{2}(?::\d{2})?$/, /^已讀(?:\s*\(\d+\))?$/, /已收回訊息/, /^您已收回訊息/, /^[\d.]+\s*[KMG]?B\s*\|\s*\.\w+$/i, /^顯示全部$/, /^\d{2,4}[\/.\-年]\d{1,2}[\/.\-月]\d{1,2}日?\s*(?:[(（]?(?:星期|週|周)?[一二三四五六日天][)）]?)?$/];
  const isTime = l => NOISE[0].test(l.trim());
  function parseBlocks(text, speakers) {
    const host = speakers.find(sp => sp.self) || speakers.find(sp => sp.host), labelOf = new Map();
    speakers.forEach(sp => sp.labels.forEach(l => labelOf.set(l.trim(), sp)));
    const lines = text.replace(/\r/g, '').split('\n').map(l => l.trim());
    const msgs = []; let block = [], skipped = 0;
    const flush = () => {
      const read = block.some(l => NOISE[1].test(l)), b = block.filter(l => l && !NOISE.some(re => re.test(l))); block = [];
      if (!b.length) return;
      let sp = labelOf.get(b[0]), rest = b;
      if (sp) rest = b.slice(1); else if (read) sp = host || { host: true, labels: [], name: '主持人' };
      if (!sp) { skipped += b.length; return; }
      if (rest.length >= 2 && labelOf.has(rest[0])) rest = ['（回覆 ' + rest[0] + '：' + rest[1] + '）', ...rest.slice(2)];
      const t = rest.join('\n').trim(); if (t) msgs.push({ sp, text: t });
    };
    for (const l of lines) { block.push(l); if (isTime(l)) flush(); }
    flush();
    return { msgs, skipped };
  }
  function parseTranscript(text, speakers) {
    const nonEmpty = text.split('\n').filter(l => l.trim()), times = nonEmpty.filter(isTime).length;
    if (nonEmpty.length > 20 && times / nonEmpty.length > 0.2) return parseBlocks(text, speakers);
    const TIME = '(?:(?:上午|下午|AM|PM|am|pm)\\s*)?\\d{1,2}:\\d{2}(?::\\d{2})?', T = '(?:[\\[(（【]?' + TIME + '[\\])）】]?\\s*)?';
    const pats = [];
    speakers.forEach(sp => sp.labels.forEach(l => {
      const a = escRe(l); pats.push({
        sp, len: l.length,
        inline: new RegExp('^\\s*' + T + '[\\[【(（「]?' + a + '[\\]】)）」]?\\s*' + T + '[:：\\t]\\s*(.*)$'),
        brack: new RegExp('^\\s*' + T + '[\\[【]' + a + '[\\]】]\\s*(.+)$'),
        alone: new RegExp('^\\s*' + T + '[\\[【]?' + a + '[\\]】]?\\s*' + T + '$'),
      });
    }));
    pats.sort((x, y) => y.len - x.len);
    const msgs = []; let cur = null, skipped = 0;
    for (const raw of text.replace(/\r/g, '').split('\n')) {
      const line = raw.trimEnd();
      if (!line.trim()) { if (cur && cur.text) cur.text += '\n'; continue; }
      let hit = null;
      for (const p of pats) { let m; if ((m = line.match(p.inline)) || (m = line.match(p.brack))) { hit = { sp: p.sp, text: m[1] || '' }; break; } if (p.alone.test(line)) { hit = { sp: p.sp, text: '' }; break; } }
      if (hit) { cur = { sp: hit.sp, text: hit.text }; msgs.push(cur); continue; }
      if (/^\s*\d{2,4}[\/.\-年]\d{1,2}[\/.\-月]\d{1,2}/.test(line) && line.trim().length < 30) continue;
      if (cur) cur.text += (cur.text && !cur.text.endsWith('\n') ? '\n' : '') + line.trim(); else skipped++;
    }
    return { msgs: msgs.map(m => ({ sp: m.sp, text: m.text.replace(/\n{2,}/g, '\n').trim() })).filter(m => m.text), skipped };
  }
  const convSpeakers = R => R.roles.map((r, i) => ({ labels: r.labels, idx: i, name: r.name, self: !!r.self, host: r.action === 'host' }));
  const isUpdate = a => a !== 'new' && a !== 'skip' && a !== 'host' && !String(a).startsWith('ow:') && !String(a).startsWith('use:') && !!getRole(a);
  function updateGroups(R) { const g = new Map(); R.roles.forEach((r, i) => { if (isUpdate(r.action)) { if (!g.has(r.action)) g.set(r.action, []); g.get(r.action).push(i); } }); return g; }
  // 處理方式和對象角色分開選（角色多時一個下拉選單太長）；內部仍用原本的 action：
  // new、skip、host、角色編號（整合／更新）、ow:編號（覆蓋）、use:編號（沿用）
  const kindOf = a => { a = String(a); return a === 'new' || a === 'skip' || a === 'host' ? a : a.startsWith('ow:') ? 'ow' : a.startsWith('use:') ? 'use' : 'merge'; };
  const pickOf = a => { a = String(a); const k = kindOf(a); return k === 'ow' ? a.slice(3) : k === 'use' ? a.slice(4) : k === 'merge' ? a : ''; };
  const encode = (k, id) => k === 'merge' ? String(id) : k === 'ow' ? 'ow:' + id : k === 'use' ? 'use:' + id : k;
  const needsRole = k => k === 'merge' || k === 'ow' || k === 'use';
  function kindOptions(r) {
    const pk = C.src === 'pkg', has = boot.roles.length > 0, k = kindOf(r.action), o = [];
    if (r.self) o.push(['host', '當作主持人（我自己），不建角色']);
    o.push(['new', '新建角色']);
    if (has) o.push(['merge', pk ? '整合進既有角色' : '更新既有角色']);
    if (has && pk) o.push(['ow', '覆蓋既有角色']);
    // 匯入場景檔：場次裡會用到這個角色，所以不能略過，改成可以沿用既有角色、不改設定
    if (has && C.scene) o.push(['use', '沿用既有角色（不改設定）']);
    if (!C.scene) o.push(['skip', '不建立']);
    return o.map(([v, t]) => '<option value="' + v + '"' + (k === v ? ' selected' : '') + '>' + t + '</option>').join('');
  }
  // 依篩選字（名字或別名）列出角色；相符的排最前面
  const roleHit = (x, q) => !q || [x.name, ...(x.aliases || []), ...(x.tags || [])].some(l => norm(l).includes(q));
  function roleList(r) {
    const q = norm(r.q || ''), cur = pickOf(r.action);
    const hits = boot.roles.filter(x => roleHit(x, q));
    const list = hits.length ? hits : boot.roles.filter(x => String(x.id) === cur);
    return list.slice().sort((a, b) => (String(b.id) === String(r.match)) - (String(a.id) === String(r.match)));
  }
  function rolePicker(r, i) {
    const cur = pickOf(r.action), list = roleList(r), q = (r.q || '').trim(), n = boot.roles.filter(x => roleHit(x, norm(q))).length;
    return '<div><label>角色 <span class="small muted">' + (!q ? '共 ' + n + ' 個' : n ? '符合「' + esc(q) + '」的 ' + n + ' 個' : '沒有符合「' + esc(q) + '」的角色') + '</span></label>' +
      '<input type="search" data-cvq="' + i + '" placeholder="篩選：輸入名字、別名或標籤" value="' + esc(r.q || '') + '" style="margin-bottom:6px" />' +
      '<select data-cvrole="' + i + '">' + list.map(x => '<option value="' + x.id + '"' + (String(x.id) === cur ? ' selected' : '') + '>' + esc(x.name) + ((x.aliases || []).length ? '（' + esc(x.aliases.join('、')) + '）' : '') + (String(x.id) === String(r.match) ? '・相符' : '') + '</option>').join('') + '</select></div>';
  }
  // 換處理方式或角色後的 action；換到需要角色的處理方式時，先用原本選的、相符的，或清單第一個
  function setAction(r, kind, pick) {
    if (!needsRole(kind)) { r.action = kind; return; }
    const ok = id => id && boot.roles.some(x => String(x.id) === String(id));
    const id = ok(pick) ? pick : ok(pickOf(r.action)) ? pickOf(r.action) : ok(r.match) ? r.match : (roleList(r)[0] || boot.roles[0]).id;
    r.action = encode(kind, id);
  }


  // 貼上的是 JSON 檔（角色包或完整備份）時回傳 { j }；看得出是角色包但 JSON 壞掉時回傳 { err }；其他（一般對話）回傳 null。
  // 其他 AI 寫的角色包常在前後加說明文字或 ```json 圍欄，也可能有多餘的逗號，這裡都容忍。
  function fileOf(text) {
    const t = String(text || '');
    const fmt = /"format"\s*:\s*"(multi-role-chat(?:-roles)?)"/.exec(t);
    try { const j = JSON.parse(t); if (j && typeof j === 'object' && fmt) return { j }; } catch (e) { }
    if (!fmt) return null;
    let body = t;
    const fence = /```(?:json)?\s*\n([\s\S]*?)```/i.exec(body);
    if (fence) body = fence[1];
    const a = body.indexOf('{'), b = body.lastIndexOf('}');
    if (a >= 0 && b > a) {
      body = body.slice(a, b + 1);
      for (const x of [body, body.replace(/,(\s*[}\]])/g, '$1')]) { try { const j = JSON.parse(x); if (j && typeof j === 'object') return { j }; } catch (e) { } }
    }
    return { err: fmt[1] === 'multi-role-chat-roles' ? '看起來是角色包，但 JSON 格式有錯（可能少了逗號、引號或括號，或沒有輸出完整），請請 AI 重新輸出完整的 JSON。' : '看起來是完整備份或場景檔，請到「場次」頁下方的「匯入」。' };
  }

  // 成品的 openPkg：角色包逐一選擇處理方式
  function openPkg(j, scene) {
    const str = (v, n) => typeof v === 'string' ? v.slice(0, n) : '';
    const roles = (Array.isArray(j.roles) ? j.roles : []).filter(x => x && typeof x.name === 'string' && x.name.trim()).slice(0, 40).map(x => {
      const name = x.name.trim().slice(0, 20), labels = uniq([name, ...(Array.isArray(x.aliases) ? x.aliases : []).filter(a => typeof a === 'string' && a.trim()).map(a => a.trim().slice(0, 40))]).slice(0, 20);
      const byKey = typeof x.id === 'string' && boot.roles.find(r => r.key === x.id);
      const m = byKey || autoMatch(name, labels);
      const tags = uniq((Array.isArray(x.tags) ? x.tags : []).filter(t => typeof t === 'string' && t.trim()).map(t => t.trim().slice(0, 20))).slice(0, 20);
      return { action: m ? String(m.id) : 'new', match: m ? String(m.id) : null, srcId: str(x.id, 40), srcName: x.name.trim(), name, labels, tags, tier: TIERS[x.tier] ? x.tier : 'default', color: color(x.color), persona: str(x.persona, 3000), skills: str(x.skills, 3000), style: str(x.style, 2000), memory: str(x.memory, 4000) };
    });
    if (!roles.length) { C.err = '檔案裡沒有角色'; draw(); return; }
    C = { step: 'review', src: 'pkg', scene: scene || null, text: '', raw: '', makeRoom: false, merges: null, result: { roomName: '', topic: '', roles } };
    draw();
  }

  // ---------------- 畫面 ----------------
  function draw() {
    const c = C;
    if (c.step === 'input') {
      body.innerHTML = '<p style="margin-top:0">貼上一段多人對話，例如會議紀錄、群組聊天匯出或逐字稿。AI 會辨識發言者，依各自的言行推斷人格、技能、發言習慣與記憶。已經在角色庫裡的人，可以把這次的新資訊整合進原本的設定。也可以選「多角色模擬」匯出的角色包，逐一決定新建、整合、覆蓋或略過。</p>' +
        '<label for="cv-text">對話內容 <span class="small muted" id="cv-len">' + c.text.length + ' 字</span></label><textarea id="cv-text" style="min-height:260px" placeholder="例如：&#10;A君：三週後上線沒問題&#10;B君：那是日期還是願望？我要能跟上面交代的日子"></textarea>' +
        '<div class="actions"><label class="btn sm" style="margin:0;font-weight:normal">選擇文字檔或角色包<input type="file" id="cv-file" accept=".txt,.md,.csv,.json,text/*,application/json" hidden /></label><span class="small muted">超過 3 萬字時，只取開頭與結尾送去分析</span></div>' +
        (c.err ? '<p class="bad">' + esc(c.err) + '</p>' : '');
      $('#cv-text').value = c.text;
      foot.innerHTML = '<a class="btn" href="/roles">返回角色庫</a><button class="primary" id="cv-go">分析對話</button>';
    } else if (c.step === 'busy' || c.step === 'merging') {
      const n = c.step === 'busy' ? 0 : updateGroups(c.result).size;
      body.innerHTML = '<p class="busy">' + (c.step === 'busy' ? 'AI 正在分析 ' + c.text.length + ' 字的對話，辨識發言者與各自的設定' : 'AI 正在把這次的新資訊整合進 ' + n + ' 個既有角色') + '</p>';
      foot.innerHTML = '<button class="primary" disabled>處理中…</button>';
    } else if (c.step === 'review') {
      const R = c.result, pk = c.src === 'pkg', parsed = pk ? { msgs: [], skipped: 0 } : parseTranscript(c.text, convSpeakers(R));
      const counts = R.roles.map((r, i) => parsed.msgs.filter(m => m.sp.idx === i).length), hostN = parsed.msgs.filter(m => m.sp.host).length;
      const nUp = updateGroups(R).size;
      body.innerHTML = (c.scene ? '<p style="margin-top:0">要匯入的場景檔（' + esc(c.scene.rooms.map(n => '「' + n + '」').join('') || '沒有場景') + '）裡有 ' + R.roles.length + ' 個角色，其中有些和角色庫裡的角色名稱或別名相符，可能是同一個人。請逐一決定：整合（請 AI 把新舊設定合在一起）、覆蓋、沿用角色庫原本的設定，或另外新建。決定後接著建立場次。</p>' :
        pk ? '<p style="margin-top:0">從檔案讀到 ' + R.roles.length + ' 個角色。名稱、別名或 ID 對得到角色庫裡的角色時，預設整合；也可以改成覆蓋、新建或略過。</p>' :
        '<div class="rolecard" style="margin-bottom:14px"><label class="chk"><input type="checkbox" id="cv-room"' + (c.makeRoom !== false ? ' checked' : '') + ' />同時開一場，把原對話放進公開面板，讓角色接著聊</label>' +
        '<p class="small muted" style="margin:2px 0 10px">辨識出 ' + parsed.msgs.length + ' 則訊息' + (hostN ? '，其中 ' + hostN + ' 則歸給主持人' : '，沒有訊息歸給主持人') + (parsed.skipped ? '；開頭 ' + parsed.skipped + ' 行對不到發言者，已略過' : '') + '。</p>' +
        '<label for="cv-name">場次名稱</label><input type="text" id="cv-name" maxlength="40" value="' + esc(R.roomName) + '" /><label for="cv-topic">主題與背景 <span class="small muted">所有參與者都看得到</span></label><textarea id="cv-topic">' + esc(R.topic) + '</textarea></div>') +
        '<h2>' + (pk ? '匯入的角色' : '辨識出的發言者') + '（' + R.roles.length + '）</h2>' + (R.roles.length ? R.roles.map((r, i) => {
          const up = isUpdate(r.action), tgt = up ? getRole(r.action) : null, ow = String(r.action).startsWith('ow:') ? getRole(r.action.slice(3)) : null, pre = up ? (pk ? '匯入的' : '這段對話推斷的') : '';
          const use = String(r.action).startsWith('use:') ? getRole(r.action.slice(4)) : null;
          const dup = r.action === 'new' && boot.roles.some(x => [x.name, ...(x.aliases || [])].map(norm).includes(norm(r.name)));
          return '<div class="rolecard" style="border-left:5px solid ' + color(up ? tgt.color : ow ? ow.color : r.color) + '">' + (r.self ? '<p class="small" style="margin:0 0 8px;font-weight:600">匯出者：沒有署名、後面跟著「已讀」的訊息都算這個人的。' + (r.match && getRole(r.match) ? '名稱和角色庫裡的「' + esc(getRole(r.match).name) + '」相符，預設整合' : '預設當作主持人') + '，也可以改成其他處理方式。</p>' : '') +
            '<div class="row"><div><label>處理方式</label><select data-cvkind="' + i + '">' + kindOptions(r) + '</select></div>' + (needsRole(kindOf(r.action)) ? rolePicker(r, i) : '') + '</div>' +
            '<p class="small muted" style="margin:6px 0 0">' + (pk ? '檔案裡的名稱與別名：「' + esc(r.labels.join('」「')) + '」' : '紀錄中寫作「' + esc(r.labels.join('」「')) + '」・' + counts[i] + ' 則發言') + (r.match && getRole(r.match) ? '・和角色庫的「' + esc(getRole(r.match).name) + '」相符' : '') +
              ((r.tags || []).length ? '・標籤：' + esc(r.tags.join('、')) + (String(r.action).startsWith('use:') || r.action === 'skip' || r.action === 'host' ? '（不會貼上）' : '（會貼上，沒有的標籤會新建）') : '') + '</p>' +
            (use ? '<p class="small" style="margin:6px 0 0">場次裡的「' + esc(r.srcName || r.name) + '」由角色庫的「' + esc(use.name) + '」擔任，沿用原本的設定，檔案裡的設定不採用。</p>' :
              r.action === 'host' ? '<p class="small muted" style="margin:6px 0 0">發言會以主持人身分放進面板。</p>' : r.action === 'skip' ? '<p class="small muted" style="margin:6px 0 0">不建立角色；發言會以這個名字放進面板（不算在場的人）。</p>' :
              (up ? '<p class="small" style="margin:6px 0 0">' + (pk ? '下一步會把以下匯入的設定，整合進「' + esc(tgt.name) + '」原本的設定。' : '下一步會把以下推斷，連同這次的 ' + counts[i] + ' 則發言，整合進「' + esc(tgt.name) + '」原本的設定。') + '</p>' : ow ? '<p class="small" style="margin:6px 0 0">儲存時會用以下內容覆蓋「' + esc(ow.name) + '」的人格、技能、發言習慣與記憶，名稱和代表色不變（覆蓋前會存一版）。</p>' :
                (dup ? '<p class="small bad" style="margin:6px 0 0">角色庫已經有叫「' + esc(r.name) + '」的角色，另外新建會有兩個同名的角色，建議改個名字。</p>' : '') +
                '<div class="row"><div><label>名稱</label><input type="text" data-cv="' + i + '" data-k="name" maxlength="20" value="' + esc(r.name) + '" /></div><div><label>模型等級</label><select data-cv="' + i + '" data-k="tier">' + Object.entries(TIERS).map(([k, v]) => '<option value="' + k + '"' + (r.tier === k ? ' selected' : '') + '>' + v + '</option>').join('') + '</select></div></div>') +
              CV_FIELDS.map(([k, label]) => '<label>' + pre + label + '</label><textarea data-cv="' + i + '" data-k="' + k + '">' + esc(r[k]) + '</textarea>').join('')) + '</div>';
        }).join('') : '<p class="bad">沒有辨識出角色，回上一步換一段對話試試。</p>') +
        (pk ? '' : '<details style="margin-top:8px"><summary class="small">AI 的原始分析結果</summary><pre>' + esc(c.raw || '') + '</pre></details>');
      foot.innerHTML = (c.scene ? '<a class="btn" href="/stages#import">取消匯入</a>' : '<button id="cv-back">回上一步</button>') + '<button class="primary" id="cv-make"' + (R.roles.length ? '' : ' disabled') + '>' + (nUp ? '下一步：整合 ' + nUp + ' 個既有角色' : c.scene ? '匯入場次' : pk ? '匯入' : '建立角色') + '</button>';
    } else if (c.step === 'merge') {
      body.innerHTML = '<p style="margin-top:0">以下是整合後的設定，可以直接修改。展開「原本的設定」可以對照。按「儲存」才會寫入角色庫（寫入前會存一版）。</p>' + c.merges.map((m, k) => {
        const role = getRole(m.roleId); if (!role) return '';
        return '<div class="rolecard" style="border-left:5px solid ' + color(role.color) + '"><h3 style="margin:0 0 4px">' + esc(role.name) + '</h3>' +
          '<p class="small ' + (m.err ? 'bad' : '') + '" style="margin:0 0 10px">' + esc(m.err ? '整合失敗（' + m.err + '），下面是把新記憶直接接在原本設定後面的版本，請手動調整。' : (m.changes || '已整合。')) + '</p>' +
          (m.newAliases.length ? '<p class="small muted" style="margin:0 0 10px">會加入別名：' + esc(m.newAliases.join('、')) + '</p>' : '') +
          CV_FIELDS.map(([f, label]) => '<label>' + label + '</label><textarea data-mg="' + k + '" data-k="' + f + '" style="min-height:' + (f === 'memory' ? 110 : 84) + 'px">' + esc(m.out[f]) + '</textarea>').join('') +
          '<details><summary class="small">原本的設定</summary><pre>' + esc(CV_FIELDS.map(([f, label]) => label + '：' + (m.before[f] || '（空）')).join('\n\n')) + '</pre></details></div>';
      }).join('') + (c.result.roles.some(r => r.action === 'new') ? '<p class="small muted">另外會新建 ' + c.result.roles.filter(r => r.action === 'new').length + ' 個角色。</p>' : '') +
        (c.scene ? '<p class="small muted">儲存後接著建立場次。</p>' : '');
      foot.innerHTML = '<button id="cv-back2">回上一步</button><button class="primary" id="cv-save">儲存</button>';
    }
  }

  function read() {
    const c = C;
    if (c.step !== 'review') return;
    document.querySelectorAll('[data-cv]').forEach(el => { c.result.roles[+el.dataset.cv][el.dataset.k] = el.value.trim(); });
    document.querySelectorAll('[data-cvkind]').forEach(el => {
      const i = +el.dataset.cvkind, r = c.result.roles[i], pick = document.querySelector('[data-cvrole="' + i + '"]');
      setAction(r, el.value, pick ? pick.value : null);
    });
    c.makeRoom = $('#cv-room') ? $('#cv-room').checked : false;
    if ($('#cv-name')) { c.result.roomName = $('#cv-name').value.trim() || '匯入的對話'; c.result.topic = $('#cv-topic').value.trim(); }
  }

  async function analyze() {
    const c = C;
    c.text = $('#cv-text').value; c.err = '';
    const f = fileOf(c.text);
    if (f && f.err) { c.err = f.err; draw(); return; }
    if (f && f.j.format === 'multi-role-chat') { c.err = '這是完整備份或場景檔（含聊天室），請到「場次」頁下方的「匯入」。'; draw(); return; }
    if (f && f.j.format === 'multi-role-chat-roles') { openPkg(f.j); return; }
    if (c.text.trim().length < 20) { c.err = '對話太短，至少貼幾句來回。'; draw(); return; }
    c.step = 'busy'; draw();
    try {
      const r = await call('conversation/analyze', { text: c.text });
      if (r.error) throw new Error(r.error);
      const j = parseJSON(r.raw);
      if (!j) throw new Error('AI 的回覆不是有效的 JSON，請再試一次');
      C = { step: 'review', text: c.text, result: cleanConv(j), raw: r.raw || '', makeRoom: true, merges: null };
    } catch (e) { c.step = 'input'; c.err = '分析失敗：' + e.message; }
    draw();
  }

  async function next() {
    read();
    const c = C, R = c.result, groups = updateGroups(R), pk = c.src === 'pkg';
    if (R.roles.some(r => r.action === 'new' && !r.name)) { alert('新建的角色需要名字'); return; }
    if (!c.scene && !R.roles.some(r => (r.action === 'new' && r.name) || String(r.action).startsWith('ow:')) && !groups.size) { alert('沒有要建立或更新的角色'); return; }
    if (!groups.size) return commit();
    c.step = 'merging'; draw();
    const parsed = pk ? { msgs: [] } : parseTranscript(c.text, convSpeakers(R));
    c.merges = await Promise.all([...groups].map(async ([tid, idxs]) => {
      const role = getRole(tid), srcs = idxs.map(i => R.roles[i]);
      const lines = parsed.msgs.filter(m => idxs.includes(m.sp.idx)).map(m => m.text.replace(/\n/g, ' ').slice(0, 300)).slice(-40);
      const before = { persona: role.persona, skills: role.skills, style: role.style, memory: role.memory };
      const known = [role.name, ...(role.aliases || [])].map(norm);
      const newAliases = uniq(srcs.flatMap(s => s.labels)).filter(l => !known.includes(norm(l)));
      try {
        const r = await call('conversation/merge', { roleId: +tid, srcs: srcs.map(s => ({ persona: s.persona, skills: s.skills, style: s.style, memory: s.memory })), lines, roomName: R.roomName, pk });
        return { roleId: +tid, idxs, before, newAliases, changes: r.changes, err: r.error, out: { persona: r.persona, skills: r.skills, style: r.style, memory: r.memory } };
      } catch (e) {
        return { roleId: +tid, idxs, before, newAliases, err: e.message, out: { ...before } };
      }
    }));
    c.step = 'merge'; draw();
  }

  async function commit() {
    const c = C, R = c.result;
    if (c.step === 'merge') document.querySelectorAll('[data-mg]').forEach(el => { c.merges[+el.dataset.mg].out[el.dataset.k] = el.value.trim(); });
    const parsed = c.src === 'pkg' || !c.makeRoom ? { msgs: [] } : parseTranscript(c.text, convSpeakers(R));
    const btn = $('#cv-save') || $('#cv-make');
    if (btn) { btn.disabled = true; btn.textContent = '儲存中…'; }
    try {
      const r = await call('conversation/commit', {
        pk: c.src === 'pkg', roomName: R.roomName, topic: R.topic, makeRoom: !!c.makeRoom && c.src !== 'pkg', scene: c.scene ? c.scene.token : null, suggestion: c.suggestion || null,
        roles: R.roles.map(x => ({ action: String(x.action), name: x.name, labels: x.labels, tier: x.tier, color: x.color, persona: x.persona, skills: x.skills, style: x.style, memory: x.memory, srcId: x.srcId || null, srcName: x.srcName || null, tags: x.tags || [] })),
        merges: (c.step === 'merge' ? c.merges : []).map(m => ({ roleId: m.roleId, idxs: m.idxs, persona: m.out.persona, skills: m.out.skills, style: m.out.style, memory: m.out.memory, newAliases: m.newAliases })),
        messages: parsed.msgs.map(m => ({ idx: m.sp.host ? null : m.sp.idx, host: !!m.sp.host, name: m.sp.name || '', text: m.text })),
      });
      const msg = [r.created ? '新建 ' + r.created + ' 個角色' : '', r.updated ? '更新 ' + r.updated + ' 個角色' : '', r.stageId ? '開了一場' : ''].filter(Boolean).join('、') || '沒有變更';
      // 匯入場景檔：結果由伺服器放在下一頁的提示
      location.href = r.stageId ? '/host/' + r.stageId : c.scene ? '/stages' : c.suggestion ? '/relay?msg=' + encodeURIComponent(msg) : '/roles?msg=' + encodeURIComponent(msg);
    } catch (e) {
      alert('儲存失敗：' + e.message);
      if (btn) { btn.disabled = false; btn.textContent = '儲存'; }
    }
  }

  document.addEventListener('click', e => {
    const t = e.target.closest('button');
    if (!t) return;
    if (t.id === 'cv-go') analyze();
    else if (t.id === 'cv-back') { C = { step: 'input', text: C.text }; draw(); }
    else if (t.id === 'cv-make') next();
    else if (t.id === 'cv-back2') { C.step = 'review'; draw(); }
    else if (t.id === 'cv-save') commit();
  });
  document.addEventListener('change', async e => {
    const t = e.target;
    if (t.id === 'cv-file' && t.files[0]) {
      const text = (await readText(t.files[0])).slice(0, 200000);
      const f = fileOf(text);
      if (f && !f.err && f.j.format === 'multi-role-chat-roles') { openPkg(f.j); return; }
      C.text = text; draw();
    } else if (t.dataset.cvkind !== undefined || t.dataset.cvrole !== undefined) { read(); draw(); }
  });
  // 注音等輸入法組字中不重畫（會打斷輸入），組字完成再篩選
  document.addEventListener('compositionend', e => { if (e.target.dataset && e.target.dataset.cvq !== undefined) filterRoles(e.target); });
  document.addEventListener('input', e => {
    const t = e.target;
    if (t.id === 'cv-text') $('#cv-len').textContent = t.value.length + ' 字';
    else if (t.dataset.cvq !== undefined && !e.isComposing) filterRoles(t);
  });
  // 篩選角色：目前選的不在結果裡時，改選第一個符合的；重畫後游標留在篩選框
  function filterRoles(t) {
    read();
    const i = +t.dataset.cvq, r = C.result.roles[i], pos = t.selectionStart;
    r.q = t.value;
    const list = roleList(r);
    if (list.length && !list.some(x => String(x.id) === pickOf(r.action))) r.action = encode(kindOf(r.action), list[0].id);
    draw();
    const n = document.querySelector('[data-cvq="' + i + '"]');
    if (n) { n.focus(); try { n.setSelectionRange(pos, pos); } catch (err) { } }
  }
  draw();
  // 代答的學習建議：已經分析好，直接進確認畫面；新建的角色貼上「Team+ 聯絡人」標籤，預設不開新場次
  if (boot.preset) {
    const j = parseJSON(boot.preset.raw);
    const h = document.querySelector('h1');
    if (h) h.textContent = '學習建議：逐一決定每個人';
    if (j) {
      const result = cleanConv(j);
      result.roles.forEach(r => { if (r.action === 'new') r.tags = ['Team+ 聯絡人']; });
      C = { step: 'review', text: boot.text || '', result, raw: boot.preset.raw || '', makeRoom: false, merges: null, suggestion: boot.preset.id };
    } else C = { step: 'input', text: boot.text || '', err: '學習建議的分析結果讀不出來，可以按「分析」重新分析。' };
    draw();
  }
  // 「場次」頁匯入的場景檔，有角色和角色庫相符：先逐一決定
  else if (boot.scene) { const h = document.querySelector('h1'); if (h) h.textContent = '匯入場景：先決定角色怎麼處理'; openPkg({ roles: boot.scene.roles }, boot.scene); }
  // 從角色庫頁貼上或選檔送來的：直接開始
  else if (boot.autostart) analyze();
})();
