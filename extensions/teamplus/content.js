// RoleStage 擴充功能：內容腳本的共用核心，在各平台的網頁版裡執行（目前有 Team+、Threads、X）。
// 讀寫畫面的部分在 adapters/<平台>.js（轉接程式），這裡不管是哪個平台：
// 定期把對話列表送給 RoleStage；RoleStage 說要讀的對話（處理方式是只讀不回、寫草稿或自動送出，而且有新訊息），
// 打開它讀出訊息送過去；再取回要送出的回覆，打進輸入框送出。右下角的小面板顯示狀態與草稿。
(function () {
  'use strict';
  if (window.__rsRelay) return;
  window.__rsRelay = true;

  // 和 manifest.json 的 version 相同；RoleStage 的「代答」頁會比對，太舊時提醒重新載入
  const VERSION = '0.14.0';
  const TICK_MS = 3000;
  // 相片縮到最長邊幾像素再送給 RoleStage（RoleStage 收 3 MB 以內）
  const MAX_IMAGE_SIDE = 1280;

  const sleep = ms => new Promise(r => setTimeout(r, ms));
  const norm = s => (s || '').replace(/\s+/g, ' ').trim();

  /** 透過背景呼叫 RoleStage。 */
  function api(method, path, body) {
    return new Promise(resolve => {
      try {
        chrome.runtime.sendMessage({ type: 'api', method, path, body }, r => {
          resolve(r || { ok: false, error: (chrome.runtime.lastError && chrome.runtime.lastError.message) || '擴充功能沒有回應' });
        });
      } catch (e) {
        // 擴充功能更新或重新載入之後，舊頁面上的腳本會失去連線：請使用者重新整理
        resolve({ ok: false, error: '擴充功能已重新載入，請重新整理這一頁' });
      }
    });
  }

  /** 沒設定網址或金鑰時，面板上的說明與「打開這個擴充功能的設定」（裝了兩份擴充功能時，才不會設到另一份）。 */
  function setupHtml(r) {
    return '<div class="st warn sec">' + String(r.error).replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c])) +
      '。如果你已經設定過，可能是瀏覽器裡裝了兩份 RoleStage 擴充功能，各有各的設定：到 chrome://extensions 留下一份就好。' +
      '<div><button data-open-options>打開這個擴充功能的設定</button></div></div>';
  }

  function bindSetup(root) {
    root.addEventListener('click', e => {
      if (!e.target.closest('[data-open-options]')) return;
      e.stopPropagation();
      try { chrome.runtime.sendMessage({ type: 'options' }); } catch (err) { /* 擴充功能已重新載入 */ }
    });
  }

  function settings() {
    return new Promise(resolve => {
      try { chrome.storage.local.get(['allowSwitch', 'rsUrl', 'sites'], v => resolve(v || {})); }
      catch (e) { resolve({}); }
    });
  }

  /**
   * 這個平台有沒有停止記錄（設定頁每個平台各自的「停止」，或面板上的按鈕）。停止時不讀、不存、不送；其他平台照常。
   * onChange：設定改了（包括在設定頁改）就呼叫。
   */
  function watchOff(platform, onChange) {
    const read = v => Array.isArray(v) && v.some(x => x && x.platform === platform && x.off);
    try {
      chrome.storage.local.get(['sites'], v => onChange(read(v && v.sites)));
      chrome.storage.onChanged.addListener((ch, area) => { if (area === 'local' && ch.sites) onChange(read(ch.sites.newValue)); });
    } catch (e) { /* 擴充功能已重新載入 */ }
  }

  function setOff(platform, off) {
    try { chrome.runtime.sendMessage({ type: 'platformOff', platform, off }); } catch (e) { /* 擴充功能已重新載入 */ }
  }

  /** 把相片縮成 JPEG（data URL）。先在頁面裡下載（帶平台的登入），不行再請背景下載；都不行傳回 null。 */
  async function shrinkPhoto(src, maxSide) {
    let blob = null;
    try {
      const res = await fetch(src, { credentials: 'include' });
      if (res.ok) blob = await res.blob();
    } catch (e) { blob = null; }
    if (!blob || !blob.type.startsWith('image/')) {
      const r = await new Promise(res => chrome.runtime.sendMessage({ type: 'image', url: src }, res));
      if (!r || !r.ok) return null;
      try { blob = await (await fetch(r.dataUrl)).blob(); } catch (e) { return null; }
    }
    try {
      const bmp = await createImageBitmap(blob);
      const scale = Math.min(1, (maxSide || MAX_IMAGE_SIDE) / Math.max(bmp.width, bmp.height));
      const c = document.createElement('canvas');
      c.width = Math.max(1, Math.round(bmp.width * scale));
      c.height = Math.max(1, Math.round(bmp.height * scale));
      c.getContext('2d').drawImage(bmp, 0, 0, c.width, c.height);
      return c.toDataURL('image/jpeg', 0.85);
    } catch (e) { return null; }
  }

  // ---------------------------------------------------------------- 這個網站的轉接程式

  // adapters/*.js（背景依網站和這個檔案一起放進頁面）登記在 RSAdapters；找到畫面對得上的那一個就用它
  let TP = null;

  // ---------------------------------------------------------------- 面板

  /** 面板的樣式（通訊與社群兩種面板共用）。 */
  const PANEL_STYLE =
      '<style>' +
      '#rs-relay-panel{position:fixed;right:16px;bottom:16px;z-index:2147483000;width:300px;max-height:60vh;overflow:auto;background:#fff;border:1px solid #c8d0da;' +
      'border-radius:10px;box-shadow:0 6px 24px rgba(0,0,0,.18);font:13px/1.5 system-ui,"Microsoft JhengHei",sans-serif;color:#1f2933}' +
      '#rs-relay-panel .hd{display:flex;align-items:center;gap:6px;padding:8px 10px;border-bottom:1px solid #e3e7ee;cursor:pointer;font-weight:600}' +
      '#rs-relay-panel .dot{width:8px;height:8px;border-radius:50%;background:#aab4c0}#rs-relay-panel .dot.on{background:#17a34a}#rs-relay-panel .dot.err{background:#d92d20}' +
      '#rs-relay-panel .bd{padding:8px 10px}#rs-relay-panel.min .bd{display:none}#rs-relay-panel .st{color:#52606d;font-size:12px}' +
      '#rs-relay-panel .it{border:1px solid #e3e7ee;border-radius:8px;padding:6px 8px;margin-top:6px}#rs-relay-panel .it b{font-size:12px}' +
      '#rs-relay-panel .tx{white-space:pre-wrap;margin:2px 0 4px}#rs-relay-panel button{font:inherit;font-size:12px;padding:2px 8px;border:1px solid #c8d0da;border-radius:6px;background:#fff;cursor:pointer;margin-right:4px}' +
      '#rs-relay-panel button.pri{background:#1673c9;border-color:#1673c9;color:#fff}#rs-relay-panel .ft{margin-top:8px;display:flex;flex-wrap:wrap;gap:4px;align-items:center}' +
      '#rs-relay-panel .sec{margin-top:8px;padding-top:8px;border-top:1px solid #eef1f5}#rs-relay-panel .warn{color:#b54708}' +
      '#rs-relay-panel select{font:inherit;font-size:12px;padding:2px 4px;border:1px solid #c8d0da;border-radius:6px;width:100%;margin:4px 0}' +
      '#rs-relay-panel a{color:#1673c9}' +
      '</style>';


  /** 等轉接程式認得的畫面出現（最多一分鐘）；認不得的頁面就什麼都不做。 */
  async function waitForAdapter() {
    for (let i = 0; i < 120; i++) {
      TP = Object.values(globalThis.RSAdapters || {}).find(a => { try { return a.ready(); } catch (e) { return false; } }) || null;
      if (TP) return true;
      await sleep(500);
    }
    return false;
  }

  waitForAdapter().then(found => { if (found) (TP.kind === 'feed' ? startFeed : start)(); });

  function start() {
    const panel = document.createElement('div');
    panel.id = 'rs-relay-panel';
    panel.innerHTML =
      PANEL_STYLE +
      '<div class="hd"><span class="dot"></span><span>RoleStage 代答</span><span class="st">' + VERSION + '</span><span class="st" data-count style="margin-left:auto"></span></div>' +
      '<div class="bd"><div class="st" data-status>啟動中…</div><div data-guide></div><div class="sec" data-here></div>' +
      '<div class="st" data-summary></div><div class="st warn" data-learn></div><div data-items></div>' +
      '<div class="ft"><button data-pause></button><button data-copy title="複製目前畫面的結構（文字、名字、網址都會換掉），用來調整擴充功能">複製畫面結構</button>' +
      '<a data-manage target="_blank" rel="noopener">在 RoleStage 管理</a></div></div>';
    document.body.appendChild(panel);
    const $p = s => panel.querySelector(s);
    $p('.hd').addEventListener('click', () => panel.classList.toggle('min'));
    bindSetup(panel);

    let localPause = false;
    const renderPause = () => { $p('[data-pause]').textContent = localPause ? '恢復記錄 ' + TP.name : '停止記錄 ' + TP.name; };
    watchOff(TP.id, off => {
      localPause = off;
      renderPause();
      status(off ? '已停止記錄 ' + TP.name + '（不讀、不存、不送；其他平台照常）' : '繼續中…', off ? '' : 'on');
    });
    $p('[data-pause]').addEventListener('click', e => { e.stopPropagation(); setOff(TP.id, !localPause); });

    try { chrome.storage.local.get(['rsUrl'], v => { if (v && v.rsUrl) $p('[data-manage]').href = v.rsUrl.replace(/\/+$/, '') + '/relay'; }); } catch (e) { /* 擴充功能已重新載入 */ }

    // 和 RoleStage 的 RelayModes 同一套說法（完整的說明表在 RoleStage 的「代答」頁）
    const MODES = [
      ['Ignore', '忽略', '什麼都不做，連列表上的預覽都不存（只留對話名稱）'],
      ['Record', '不代答', '不打開、不回覆，只存列表上那一行預覽；對方不會看到已讀'],
      ['ReadOnly', '只讀不回', '有新訊息時打開讀完整訊息、存起來當學習材料，從不回覆；對方會看到已讀'],
      ['Draft', '寫草稿', '打開讀完整訊息，分身寫好回覆，等你在這裡按「送出」；對方會看到已讀'],
      ['Auto', '自動送出', '打開讀完整訊息，分身寫好就送（送出前倒數，可以取消）；對方會看到已讀'],
    ];
    // null：還沒畫過（第一次沒有打開對話時也要畫出提示）
    let hereSig = null;

    /** 目前打開的對話：在這裡直接設定要不要代答。 */
    function renderHere(chat, modes, hasPersona, activity) {
      const guide = hasPersona ? '' : '<div class="st warn sec">還沒選分身：到 RoleStage 的「代答」頁選一個代表你的角色，分身才會寫回覆。</div>';
      if ($p('[data-guide]').innerHTML !== guide) $p('[data-guide]').innerHTML = guide;
      const mode = chat ? (modes[chat.key] || 'Record') : '';
      const openName = TP.openName();
      const sig = chat ? chat.key + '|' + mode + '|' + (activity[chat.key] || '') : 'none|' + openName;
      if (sig === hereSig) return;
      hereSig = sig;
      if (!chat) {
        $p('[data-here]').innerHTML = '<div class="st">' + (openName
          ? '打開的對話「' + esc(openName) + '」在左邊列表上找不到唯一的同名對話（可能有同名的對話，或還沒捲動到），暫時無法在這裡設定；可以到 RoleStage 的「代答」頁設定。'
          : '在 ' + TP.name + ' 打開一個對話，就可以在這裡設定要不要代答。') + '</div>';
        return;
      }
      const info = MODES.find(m => m[0] === mode) || MODES[0];
      $p('[data-here]').innerHTML = '這個對話：<b>' + esc(chat.name) + '</b>' + (chat.isGroup ? '（群組）' : '') +
        '<select data-mode>' + MODES.map(m => '<option value="' + m[0] + '"' + (m[0] === mode ? ' selected' : '') + '>' + m[1] + '</option>').join('') + '</select>' +
        '<div class="st">' + esc(info[2]) + '。' + (mode === 'Draft' || mode === 'Auto' ? '關鍵字、只在被 @ 時、時段、不放進學習建議等規則在 RoleStage 設定。' : '') + '</div>' +
        (activity[chat.key] ? '<div class="st">現在：<b>' + esc(activity[chat.key]) + '</b></div>' : '');
      $p('[data-mode]').addEventListener('change', async e => {
        const r = await api('POST', '/api/relay/mode', { platform: TP.id, key: chat.key, mode: e.target.value });
        if (!r.ok) { status(r.error, 'err'); hereSig = ''; return; }
        modes[chat.key] = r.data;
        hereSig = '';
        const name = (MODES.find(m => m[0] === e.target.value) || MODES[1])[1];
        status('已改成「' + name + '」' + (e.target.value === 'Draft' || e.target.value === 'Auto' ? '。之前的訊息只當背景，之後的新訊息才會回覆' : ''), 'on');
        kick();
      });
    }

    /** 會讀的對話各自的狀況。 */
    function renderSummary(modes, activity, chats) {
      const names = new Map(chats.map(c => [c.key, c.name]));
      const keys = Object.keys(modes).filter(k => ['ReadOnly', 'Draft', 'Auto'].includes(modes[k]));
      const html = keys.length === 0 ? '目前沒有對話在讀或代答（都是不代答或忽略）。'
        : '處理中的對話：' + keys.map(k => {
          const m = MODES.find(x => x[0] === modes[k]);
          return '<div class="it"><b>' + esc(names.get(k) || k) + '</b>　' + esc(m ? m[1] : '') + '<div class="tx">' + esc(activity[k] || '') + '</div></div>';
        }).join('');
      if ($p('[data-summary]').innerHTML !== html) $p('[data-summary]').innerHTML = html;
    }

    function status(text, kind) {
      $p('[data-status]').textContent = text;
      $p('.dot').className = 'dot' + (kind ? ' ' + kind : '');
    }

    const esc = s => String(s).replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));

    /** 草稿與倒數中的回覆。 */
    function renderItems(box, waiting) {
      const now = Date.now();
      const rows = [];
      for (const s of box.send) {
        const left = Math.ceil((Date.parse(s.sendAfter.endsWith('Z') ? s.sendAfter : s.sendAfter + 'Z') - now) / 1000);
        rows.push('<div class="it"><b>' + esc(s.name) + '</b>　' + (waiting.has(s.id) ? '請打開這個對話，打開後會自動送出' : left > 0 ? left + ' 秒後送出' : '送出中…') +
          '<div class="tx">' + esc(s.text) + '</div>' + (left > 0 ? '<button data-hold="' + s.id + '">取消，改成草稿</button>' : '') + '</div>');
      }
      for (const d of box.drafts) {
        rows.push('<div class="it"><b>' + esc(d.name) + '</b>　' + esc(d.note || '草稿') + '<div class="tx">' + esc(d.text) + '</div>' +
          (box.canApprove === false ? '<span class="st">這把金鑰不能核准送出：到 RoleStage 的「待確認的回覆」核准　</span>' : '<button class="pri" data-approve="' + d.id + '">送出</button>') +
          '<button data-reject="' + d.id + '">不要</button></div>');
      }
      $p('[data-items]').innerHTML = rows.join('');
      $p('[data-count]').textContent = box.drafts.length ? box.drafts.length + ' 則草稿' : '';
    }

    $p('[data-items]').addEventListener('click', async e => {
      const b = e.target.closest('button');
      if (!b) return;
      e.stopPropagation();
      b.disabled = true;
      if (b.dataset.hold) await api('POST', '/api/relay/outbox/' + b.dataset.hold + '/hold');
      if (b.dataset.approve) await api('POST', '/api/relay/drafts/' + b.dataset.approve + '/approve', {});
      if (b.dataset.reject) await api('POST', '/api/relay/drafts/' + b.dataset.reject + '/reject');
      kick();
    });

    // 複製畫面結構：保留標籤與 class，文字、名字、網址、代號都換掉，可以放心貼給維護擴充功能的人
    $p('[data-copy]').addEventListener('click', async e => {
      e.stopPropagation();
      const pick = TP.structure ? TP.structure() : [document.body];
      const out = globalThis.RSStructure.sanitize(pick);
      await globalThis.RSStructure.copy(out);
      status('已複製畫面結構（' + out.length + ' 字，已去除內容）', 'on');
    });

    // ---------------------------------------------------------------- 主迴圈

    const lastSent = new Map();   // 對話代號 → 上次送給 RoleStage 的訊息（沒變就不重送）
    let busy = false;
    let wake = null;
    const kick = () => { if (wake) wake(); };

    // 已經送過的相片（對話代號|網址）：同一張不重複下載、上傳
    const sentPhotos = new Set();

    async function readChat(chat) {
      const msgs = TP.messages(chat);
      const sig = JSON.stringify(msgs);
      if (lastSent.get(chat.key) === sig) return { ok: true, skipped: true };
      // 相片：只附最近 20 則裡、還沒送過的（RoleStage 第一次讀只保留最近 20 則）
      const body = [];
      const fresh = [];
      for (const [i, m] of msgs.entries()) {
        const { photo, ...rest } = m;
        if (photo && i >= msgs.length - 20 && !sentPhotos.has(chat.key + '|' + photo)) {
          const data = await shrinkPhoto(photo);
          if (data) { rest.image = data; fresh.push(chat.key + '|' + photo); }
        }
        body.push(rest);
      }
      const r = await api('POST', '/api/relay/messages', {
        platform: TP.id, key: chat.key, name: chat.name, isGroup: chat.isGroup, preview: chat.preview, time: chat.time, messages: body,
      });
      if (r.ok) { lastSent.set(chat.key, sig); fresh.forEach(k => sentPhotos.add(k)); }
      return r;
    }

    async function tick() {
      if (!TP.ready()) { status('等待 ' + TP.name + ' 頁面…'); return; }
      if (localPause) return;
      const cfg = await settings();
      const allowSwitch = !!cfg.allowSwitch;
      let chats = TP.chats();
      const snap = await api('POST', '/api/relay/snapshot', {
        platform: TP.id, me: TP.me(), agent: '擴充功能 ' + VERSION + (allowSwitch ? '，會自動切換對話' : '，不切換對話'),
        chats: chats.map(c => ({ key: c.key, name: c.name, isGroup: c.isGroup, preview: c.preview, time: c.time, unread: c.unread })),
      });
      if (!snap.ok) { status(snap.status === 0 && snap.setup ? '還沒設定' : snap.error, 'err'); $p('[data-guide]').innerHTML = snap.setup ? setupHtml(snap) : ''; return; }

      // 讀：目前打開的對話直接讀；其他的要能切換才讀
      const toRead = snap.data.read || [];
      let pendingOpen = 0;
      for (const key of toRead) {
        chats = TP.chats();
        const chat = chats.find(c => c.key === key);
        if (!chat) continue;
        const open = TP.openChat(chats);
        if (!open || open.key !== key) {
          if (!allowSwitch) { pendingOpen++; continue; }
          if (!(await TP.open(chat))) continue;
        }
        await readChat(chat);
      }

      // 送：到時間的回覆，打開那個對話打字送出
      const box = await api('GET', '/api/relay/outbox');
      if (!box.ok) { status(box.error, 'err'); return; }
      const waiting = new Set();
      for (const item of box.data.send) {
        const due = Date.parse(item.sendAfter.endsWith('Z') ? item.sendAfter : item.sendAfter + 'Z');
        if (due > Date.now()) continue;
        chats = TP.chats();
        const chat = chats.find(c => c.key === item.key);
        const open = TP.openChat(chats);
        if (!chat || !open || open.key !== item.key) {
          if (!chat || !allowSwitch) { waiting.add(item.id); continue; }
          if (!(await TP.open(chat))) { waiting.add(item.id); continue; }
        }
        try {
          await TP.send(item.text);
          await api('POST', '/api/relay/outbox/' + item.id + '/ack', { ok: true });
        } catch (e) {
          await api('POST', '/api/relay/outbox/' + item.id + '/ack', { ok: false, error: e.message || String(e) });
        }
        // 送完馬上讀一次，RoleStage 才對得到畫面上的這則
        lastSent.delete(item.key);
        const again = TP.chats().find(c => c.key === item.key);
        if (again) await readChat(again);
      }

      // 目前打開的對話：規則不是「只記錄」的話隨時讀（RoleStage 會去重）
      const open = TP.openChat(TP.chats());
      if (open && toRead.includes(open.key) === false && lastSent.has(open.key)) await readChat(open);

      const fresh = await api('GET', '/api/relay/outbox');
      if (fresh.ok) renderItems(fresh.data, waiting);
      if (snap.data.agentVersion && snap.data.agentVersion !== VERSION) {
        status('擴充功能有新版 ' + snap.data.agentVersion + '：到 chrome://extensions 對 RoleStage 的擴充功能按重新載入，再重新整理這一頁', 'err');
        return;
      }
      const modes = snap.data.modes || {};
      const activity = snap.data.activity || {};
      const chatsNow = TP.chats();
      renderHere(TP.openChat(chatsNow), modes, !!snap.data.hasPersona, activity);
      renderSummary(modes, activity, chatsNow);
      const n = snap.data.suggestions || 0;
      const learnHtml = n ? '有 ' + n + ' 個學習建議等你確認：<a target="_blank" rel="noopener" href="' + esc(((cfg.rsUrl || '').replace(/\/+$/, '')) + '/relay?tab=learn') + '">到 RoleStage 確認</a>（不確認不會寫入角色）' : '';
      if ($p('[data-learn]').innerHTML !== learnHtml) $p('[data-learn]').innerHTML = learnHtml;
      const paused = snap.data.paused ? '（RoleStage 設定為暫停）' : '';
      status('已連線 ' + new Date().toLocaleTimeString() + paused + (pendingOpen ? '　有 ' + pendingOpen + ' 個對話有新訊息，打開後才會讀' : ''), 'on');
    }

    async function loop() {
      for (;;) {
        if (!busy) {
          busy = true;
          try { await tick(); } catch (e) { status('發生錯誤：' + (e.message || e), 'err'); }
          busy = false;
        }
        await new Promise(r => { wake = r; setTimeout(r, TICK_MS); });
        wake = null;
      }
    }

    loop();
  }

  const escHtml = s => String(s).replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));

  /**
   * 社群平台（Threads 等）：把使用者瀏覽時畫面上的貼文、個人頁與動態送給 RoleStage（畫面有變才送，至少每分鐘一次）。
   * 不會自己捲動或打開別的頁面。面板上可以追蹤正在看的帳號、標成自己的帳號。
   */
  function startFeed() {
    const FEED_TICK_MS = 4000;
    const panel = document.createElement('div');
    panel.id = 'rs-relay-panel';
    panel.innerHTML = PANEL_STYLE +
      '<div class="hd"><span class="dot"></span><span>RoleStage 讀取 ' + escHtml(TP.name) + '</span><span class="st">' + VERSION + '</span></div>' +
      '<div class="bd"><div class="st" data-status>啟動中…</div><div class="st warn" data-media-note></div><div class="sec" data-list></div><div class="sec" data-here></div><div class="sec st" data-tracked></div><div data-items></div>' +
      '<div class="ft"><button data-more title="往下捲動目前這一頁，邊捲邊存（例如追蹤的人的個人頁），沒有新貼文或 3 分鐘後自動停">往下多讀</button>' +
      '<button data-pause></button><button data-copy title="複製目前畫面的結構（文字、名字、網址都會換掉），用來調整擴充功能">複製畫面結構</button>' +
      '<a data-manage target="_blank" rel="noopener">在 RoleStage 管理</a></div></div>';
    document.body.appendChild(panel);
    const $p = s => panel.querySelector(s);
    $p('.hd').addEventListener('click', () => panel.classList.toggle('min'));
    bindSetup(panel);
    const status = (text, kind) => { $p('[data-status]').textContent = text; $p('.dot').className = 'dot' + (kind ? ' ' + kind : ''); };

    let localPause = false;
    const renderPause = () => { $p('[data-pause]').textContent = localPause ? '恢復記錄 ' + TP.name : '停止記錄 ' + TP.name; };
    settings().then(v => { if (v.rsUrl) $p('[data-manage]').href = v.rsUrl.replace(/\/+$/, '') + '/platforms/' + TP.id; });
    watchOff(TP.id, off => {
      localPause = off;
      if (off && moreRun) moreRun.stop = true;
      renderPause();
      status(off ? '已停止記錄 ' + TP.name + '（不讀、不存、不發文；其他平台照常）' : '繼續中…', off ? '' : 'on');
    });
    $p('[data-pause]').addEventListener('click', e => { e.stopPropagation(); setOff(TP.id, !localPause); });
    $p('[data-copy]').addEventListener('click', async e => {
      e.stopPropagation();
      const out = globalThis.RSStructure.sanitize(TP.structure ? TP.structure() : [document.body]);
      await globalThis.RSStructure.copy(out);
      status('已複製畫面結構（' + out.length + ' 字，已去除內容）', 'on');
    });

    let lastSig = '';
    let lastAt = 0;
    let account = null;
    let tracked = [];
    let hereSig = null;
    let trackedSig = null;

    function renderHere(r) {
      const p = r.profile;
      const sig = p ? JSON.stringify([p.handle, account]) : 'none|' + r.page;
      if (sig === hereSig) return;
      hereSig = sig;
      if (!p) {
        $p('[data-here]').innerHTML = '<div class="st">你瀏覽時畫面上的貼文會存到 RoleStage（不會自己捲動或開別的頁面）。打開一個人的個人頁，可以在這裡追蹤他。</div>';
        return;
      }
      const a = account && account.handle.toLowerCase() === p.handle.toLowerCase() ? account : { tracked: false, isMe: false, posts: 0 };
      $p('[data-here]').innerHTML = '這個帳號：<b>@' + escHtml(p.handle) + '</b>' + (p.name ? '（' + escHtml(p.name) + '）' : '') +
        '<div class="st">已存 ' + a.posts + ' 篇' + (a.roleName ? '，對應到角色「' + escHtml(a.roleName) + '」' : '') + (a.isMe ? '，這是你的帳號' : '') + '</div>' +
        '<div class="st">「追蹤」只是 RoleStage 裡的標記（分析、學習、存圖片的對象），不會在 ' + escHtml(TP.name) + ' 上追蹤對方。</div>' +
        '<div class="ft"><button data-track class="' + (a.tracked ? '' : 'pri') + '">' + (a.tracked ? '取消追蹤' : '追蹤這個帳號') + '</button>' +
        (a.isMe ? '' : '<button data-me>這是我的帳號</button>') + '</div>';
      const set = async body => {
        const res = await api('POST', '/api/social/account', Object.assign({ platform: TP.id, handle: p.handle }, body));
        if (!res.ok) { status(res.error, 'err'); return; }
        account = res.data;
        lastSig = '';
        hereSig = null;
        status(body.tracked === true ? '已追蹤 @' + p.handle : body.tracked === false ? '已取消追蹤 @' + p.handle : '已標成你的帳號', 'on');
        renderHere(r);
      };
      $p('[data-track]').addEventListener('click', e => { e.stopPropagation(); set({ tracked: !a.tracked }); });
      const me = $p('[data-me]');
      if (me) me.addEventListener('click', e => { e.stopPropagation(); set({ isMe: true }); });
    }

    // 開著的帳號名單（粉絲、追蹤中…）：一次設成在 RoleStage 追蹤
    let listSig = null;
    let currentList = null;
    function renderList(r) {
      currentList = r.list;
      const sig = r.list ? r.list.title + '|' + r.list.people.length : '';
      if (sig === listSig) return;
      listSig = sig;
      $p('[data-list]').innerHTML = !r.list ? '' :
        '名單「<b>' + escHtml(r.list.title) + '</b>」目前讀到 ' + r.list.people.length + ' 個帳號' +
        '<div class="st">名單很長時先按「往下多讀」捲到底，再設定。只是 RoleStage 裡的追蹤，不會改 ' + escHtml(TP.name) + ' 上的追蹤。</div>' +
        '<div class="ft"><button class="pri" data-track-all>把這 ' + r.list.people.length + ' 個設成 RoleStage 追蹤</button></div>';
    }
    $p('[data-list]').addEventListener('click', async e => {
      if (!e.target.closest('[data-track-all]') || !currentList) return;
      e.stopPropagation();
      const handles = currentList.people.map(p => p.handle);
      const res = await api('POST', '/api/social/track-many', { platform: TP.id, handles, tracked: true });
      if (!res.ok) { status(res.error, 'err'); return; }
      status('已把名單上的 ' + handles.length + ' 個帳號設成追蹤（新加 ' + res.data + ' 個）', 'on');
      lastSig = '';
    });

    function renderTracked() {
      const sig = JSON.stringify(tracked);
      if (sig === trackedSig) return;
      trackedSig = sig;
      $p('[data-tracked]').innerHTML = tracked.length === 0
        ? '還沒有追蹤的帳號：打開一個人的個人頁，按「追蹤這個帳號」。'
        : '追蹤中：' + tracked.map(t => '<a href="/@' + encodeURIComponent(t.handle) + '">@' + escHtml(t.handle) + '</a>' + (t.isMe ? '（你）' : '') + ' ' + t.posts + ' 篇').join('、');
    }

    // ---------------------------------------------------------------- 發文：草稿、排定送出的貼文

    const due = s => Date.parse(s.endsWith('Z') ? s : s + 'Z');
    let itemsSig = '';
    let note = '';

    function renderItems(box) {
      const now = Date.now();
      const rows = [];
      for (const s of box.send) {
        const left = Math.ceil((due(s.sendAfter) - now) / 1000);
        rows.push('<div class="it"><b>' + escHtml(s.roleName || '貼文') + '</b>　' + (left > 0 ? (left > 120 ? Math.ceil(left / 60) + ' 分鐘' : left + ' 秒') + '後發佈' : '發佈中…') +
          '<div class="tx">' + escHtml(s.text) + '</div>' + (left > 0 ? '<button data-hold="' + s.id + '">取消，改成草稿</button>' : '') + '</div>');
      }
      for (const d of box.drafts) {
        rows.push('<div class="it"><b>' + escHtml(d.roleName || '草稿') + '</b>　' + escHtml(d.note || '草稿') + '　草稿' +
          (d.error ? '<div class="st warn">' + escHtml(d.error) + '</div>' : '') + '<div class="tx">' + escHtml(d.text) + '</div>' +
          (box.canApprove === false ? '<span class="st">這把金鑰不能核准送出：到 RoleStage 的「發文」分頁核准　</span>' : '<button class="pri" data-approve="' + d.id + '">發佈</button>') +
          '<button data-reject="' + d.id + '">不要</button></div>');
      }
      const html = (note ? '<div class="st warn sec">' + escHtml(note) + '</div>' : '') + (rows.length ? '<div class="sec">' + rows.join('') + '</div>' : '');
      const sig = html.replace(/\d+ (秒|分鐘)後/g, '');
      if (sig !== itemsSig || box.send.length) { itemsSig = sig; $p('[data-items]').innerHTML = html; }
    }

    $p('[data-items]').addEventListener('click', async e => {
      const b = e.target.closest('button');
      if (!b) return;
      e.stopPropagation();
      b.disabled = true;
      let r = { ok: true };
      if (b.dataset.hold) r = await api('POST', '/api/social/outbox/' + b.dataset.hold + '/hold');
      if (b.dataset.approve) r = await api('POST', '/api/social/drafts/' + b.dataset.approve + '/approve', {});
      if (b.dataset.reject) r = await api('POST', '/api/social/drafts/' + b.dataset.reject + '/reject');
      if (!r.ok) status(r.error, 'err');
      itemsSig = '';
    });

    /** 到時間的貼文：先向 RoleStage 認領（只有一個分頁拿得到），打開發文視窗送出，回報結果。 */
    async function sendDue(box) {
      note = '';
      if (!TP.post) return;
      for (const item of box.send) {
        if (due(item.sendAfter) > Date.now()) continue;
        if (TP.busy()) { note = '有貼文到時間了：你正在用發文視窗，關掉後才發佈'; return; }
        const c = await api('POST', '/api/social/outbox/' + item.id + '/claim');
        if (!c.ok) continue;
        status('發佈中：' + item.text.slice(0, 20) + '…', 'on');
        try {
          await TP.post(item.text);
          await api('POST', '/api/social/outbox/' + item.id + '/ack', { ok: true });
          status('已發佈 ' + new Date().toLocaleTimeString(), 'on');
        } catch (e) {
          await api('POST', '/api/social/outbox/' + item.id + '/ack', { ok: false, error: e.message || String(e) });
          status('發佈失敗：' + (e.message || e), 'err');
          note = '發佈失敗：' + (e.message || e) + '（在 RoleStage 的「發文」分頁可以再送一次）';
        }
        lastSig = '';
        return; // 一次只發一篇
      }
    }

    /** 讀畫面送給 RoleStage（畫面有變才送，至少每分鐘一次；force：一定送）。傳回 RoleStage 的回應，沒送或失敗時是 null。 */
    async function ingest(force) {
      const r = TP.read();
      const sig = location.pathname + '|' + JSON.stringify([r.posts.map(p => [p.code, p.text.length, p.stats || '']), r.notices.length, r.profile, r.list ? r.list.people.length : 0]);
      let data = null;
      if (force || sig !== lastSig || Date.now() - lastAt > 60000) {
        const res = await api('POST', '/api/social/ingest', {
          platform: TP.id, page: r.page, agent: '擴充功能 ' + VERSION, posts: r.posts, profile: r.profile, notices: r.notices,
          people: r.list ? r.list.people.map(p => ({ handle: p.handle, name: p.name })) : null,
        });
        if (!res.ok) {
          status(res.setup ? '還沒設定' : res.error, 'err');
          if (res.setup) { $p('[data-here]').innerHTML = setupHtml(res); hereSig = null; }
          return null;
        }
        lastSig = sig;
        lastAt = Date.now();
        account = res.data.account || null;
        tracked = res.data.tracked || [];
        data = res.data;
        if (data.mediaWanted && data.mediaWanted.length) await uploadMedia(r, data.mediaWanted);
        if (data.avatarWanted && data.avatarWanted.length) await uploadAvatars(r, data.avatarWanted);
        if (data.agentVersion && data.agentVersion !== VERSION) {
          status('擴充功能有新版 ' + data.agentVersion + '：到 chrome://extensions 對 RoleStage 的擴充功能按重新載入，再重新整理這一頁', 'err');
          return data;
        }
        if (!moreRun) status('已連線 ' + new Date().toLocaleTimeString() + '　' + r.label + '：' +
          (r.page === 'activity' ? data.notices + ' 則新動態' : '畫面上 ' + data.posts + ' 篇' + (data.newPosts ? '（新的 ' + data.newPosts + ' 篇）' : '')), 'on');
      }
      renderHere(r);
      renderTracked();
      renderList(r);
      return data;
    }

    // ---------------------------------------------------------------- 圖片與影片：RoleStage 說要的才下載、縮小後送過去

    const mediaDone = new Set();
    let mediaNote = '';

    async function uploadMedia(r, wanted) {
      let budget = 12;
      for (const code of wanted) {
        const p = r.posts.find(x => x.code === code);
        if (!p || !p.files) continue;
        for (const [i, f] of p.files.entries()) {
          const key = code + '|' + i;
          if (mediaDone.has(key) || budget <= 0) continue;
          budget--;
          const isVideo = 'video' in f;
          const src = isVideo ? f.poster : f.src;
          const img = src ? await shrinkPhoto(src) : null;
          if (!img && !(isVideo && f.video)) { mediaNote = '有圖片下載不了：到擴充功能的設定頁按「儲存並允許」，允許下載 ' + TP.name + ' 的圖片'; mediaDone.add(key); continue; }
          const res = await api('POST', '/api/social/media', { platform: TP.id, code, index: i, kind: isVideo ? 'video' : 'image', image: img, videoUrl: isVideo ? f.video : null });
          mediaDone.add(key);
          if (res.ok) mediaNote = '';
        }
      }
      const note = $p('[data-media-note]');
      if (note.textContent !== mediaNote) note.textContent = mediaNote;
    }

    // 大頭貼：RoleStage 說要的（還沒有或超過一週），縮成 128 像素送過去；同一個帳號這個分頁只送一次
    const avatarDone = new Set();
    async function uploadAvatars(r, wanted) {
      let budget = 10;
      for (const h of wanted) {
        const key = h.toLowerCase();
        const src = r.avatars && r.avatars[key];
        if (!src || avatarDone.has(key) || budget-- <= 0) continue;
        avatarDone.add(key);
        const img = await shrinkPhoto(src, 128);
        if (img) await api('POST', '/api/social/avatar', { platform: TP.id, handle: h, image: img });
      }
    }

    async function tick() {
      if (localPause || !TP.ready() || moreRun) return;
      const box = await api('GET', '/api/social/outbox?platform=' + encodeURIComponent(TP.id));
      if (box.ok) { await sendDue(box.data); renderItems(box.data); }
      await ingest(false);
    }

    // ---------------------------------------------------------------- 往下多讀：你按了才捲動目前這一頁，邊捲邊存

    const MORE_STEPS = 40;
    const MORE_MS = 180000;
    let moreRun = null;
    const renderMore = () => { $p('[data-more]').textContent = moreRun ? '停止多讀' : '往下多讀'; };

    async function readMore() {
      const run = { stop: false, fresh: 0, steps: 0, people: currentList ? currentList.people.length : 0 };
      moreRun = run;
      renderMore();
      const started = Date.now();
      let idle = 0;
      try {
        await ingest(true);
        while (!run.stop && run.steps < MORE_STEPS && Date.now() - started < MORE_MS) {
          const moved = TP.scrollDown();
          run.steps++;
          // 等 Threads 載入新的貼文
          await sleep(1500);
          const data = await ingest(true);
          if (!data) break;
          run.fresh += data.newPosts || 0;
          // 名單：帳號變多也算有讀到新的
          const people = currentList ? currentList.people.length : 0;
          const grew = people > run.people;
          run.people = Math.max(run.people, people);
          idle = data.newPosts > 0 || grew ? 0 : idle + 1;
          status('往下多讀中：捲了 ' + run.steps + ' 次，新存了 ' + run.fresh + ' 篇' + (currentList ? '，名單 ' + people + ' 個帳號' : ''), 'on');
          if ((!moved && idle >= 2) || idle >= 4) break;
        }
      } finally {
        moreRun = null;
        renderMore();
      }
      status((run.stop ? '已停止' : '讀完了') + '：捲了 ' + run.steps + ' 次，新存了 ' + run.fresh + ' 篇' + (currentList ? '，名單 ' + currentList.people.length + ' 個帳號' : ''), 'on');
    }

    renderMore();
    $p('[data-more]').addEventListener('click', e => {
      e.stopPropagation();
      if (moreRun) { moreRun.stop = true; return; }
      if (localPause) { status('已停止記錄 ' + TP.name + '，先按「恢復記錄」', 'err'); return; }
      readMore();
    });

    (async function loop() {
      for (;;) {
        try { await tick(); } catch (e) { status('發生錯誤：' + (e.message || e), 'err'); }
        await sleep(FEED_TICK_MS);
      }
    })();
  }
})();
