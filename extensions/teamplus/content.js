// RoleStage 代答（Team+）：內容腳本，在 Team+ 網頁版裡執行。
// 定期把對話列表送給 RoleStage；RoleStage 說要讀的對話（規則不是「只記錄」而且有新訊息），
// 打開它讀出訊息送過去；再取回要送出的回覆，打進輸入框送出。右下角的小面板顯示狀態與草稿。
// Team+ 的訊息沒有編號，RoleStage 以「日期、時間、傳送者、內容」辨認同一則。
(function () {
  'use strict';
  if (window.__rsRelay) return;
  window.__rsRelay = true;

  // 和 manifest.json 的 version 相同；RoleStage 的「代答」頁會比對，太舊時提醒重新載入
  const VERSION = '0.4.1';
  const TICK_MS = 3000;
  const MAX_MESSAGES = 40;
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

  function settings() {
    return new Promise(resolve => {
      try { chrome.storage.local.get(['allowSwitch', 'localPause', 'rsUrl'], v => resolve(v || {})); }
      catch (e) { resolve({}); }
    });
  }

  // ---------------------------------------------------------------- 讀 Team+ 的畫面

  /** 元素的文字（<br> 當換行）。 */
  function textOf(el) {
    if (!el) return '';
    const c = el.cloneNode(true);
    c.querySelectorAll('br').forEach(br => br.replaceWith('\n'));
    c.querySelectorAll('.urlPreivewListViewPane, .urlPreviewListViewPane, script, style').forEach(x => x.remove());
    return c.textContent.replace(/\u00a0/g, ' ').split('\n').map(l => l.trim()).join('\n').trim();
  }

  const TP = {
    ready() { return !!document.querySelector('#divPersonalLogMain'); },

    me() { const el = document.querySelector('#userInfo .userName'); return el ? el.textContent.trim() : ''; },

    /** 「即時交談」的對話列表。 */
    chats() {
      return [...document.querySelectorAll('#divPersonalLogMain .logSection.personalLogSection[data-key]')]
        .filter(el => el.dataset.key && el.dataset.key !== 'superHub')
        .map(el => {
          const txts = el.querySelectorAll('.chatName .chatShowName .txt');
          const name = txts[0] ? txts[0].textContent.trim() : '';
          const count = txts[1] ? txts[1].textContent.trim() : '';
          const key = el.dataset.key;
          const unreadEl = el.querySelector('.unreadCount');
          const unread = unreadEl && unreadEl.style.display !== 'none' ? parseInt(unreadEl.textContent, 10) || 0 : 0;
          return {
            key, name,
            // 群組的名字後面有人數，代號是 GUID；個人的代號是對方的使用者編號
            isGroup: /^\(\d+\)$/.test(count) || /^[0-9a-f]{8}-[0-9a-f]{4}-/i.test(key),
            preview: textOf(el.querySelector('.contentBox .content')),
            time: (el.querySelector('.sendTime') || {}).textContent || '',
            unread, el,
          };
        });
    },

    pane() { return document.querySelector('.chatMessagePart.showMessage'); },

    openName() {
      const p = TP.pane();
      const t = p && p.querySelector('.chatMsgHeader .chatMsgName .chatShowName .txt');
      return t ? t.textContent.trim() : '';
    },

    /** 目前打開的對話（以名字對到列表上唯一的一個）。 */
    openChat(chats) {
      const name = TP.openName();
      if (!name) return null;
      const same = chats.filter(c => c.name === name);
      return same.length === 1 ? same[0] : null;
    },

    /**
     * 訊息的傳送者（別人的訊息）。Team+ 別人的訊息是 .yourMsg，名字在 .chatMsgUserInfo .chatMsgUserName；
     * 找不到時（改版）退回找名字像 name 的元素或頭像的 title。
     */
    senderOf(part) {
      const exact = part.querySelector('.chatMsgUserInfo .chatMsgUserName, .chatMsgUserName');
      if (exact && exact.textContent.trim()) return exact.textContent.trim();
      const named = [...part.querySelectorAll('[class]')].find(e =>
        /(^|\s)\S*(name|Name)\S*(\s|$)/.test(e.className) && !e.closest('.chatMsgContent') && !e.closest('.chatInfo')
        && e.children.length === 0 && e.textContent.trim());
      if (named) return named.textContent.trim();
      const img = part.querySelector('img[title], img[alt]');
      const t = img && (img.getAttribute('title') || img.getAttribute('alt'));
      return t && t.trim() ? t.trim() : '';
    },

    /** 打開的對話裡看得到的訊息（由舊到新，最多 MAX_MESSAGES 則）。 */
    messages(chat) {
      const p = TP.pane();
      if (!p) return [];
      let date = '';
      let lastSender = '';
      const out = [];
      for (const part of p.querySelectorAll('.chatMsgList .chatMsgPart')) {
        if (part.closest('.chatMessageTypingView')) continue;
        if (part.classList.contains('systemMessage')) {
          // 日期分隔：有 date class，或內容像日期（2026-12-23、今天、昨天）；「以下為未讀訊息」等其他系統訊息略過
          const t = part.textContent.trim();
          if (part.classList.contains('date') || /^(\d{4}[-/]\d{1,2}[-/]\d{1,2}|今天|昨天)/.test(t)) date = t;
          continue;
        }
        const mine = !!part.querySelector('.myMsg');
        const horm = part.querySelector('.chatMsgContentHorm');
        const kinds = horm ? [...horm.classList].filter(c => c !== 'chatMsgContentHorm') : [];
        let text = '';
        let photo = '';
        const box = part.querySelector('.textTruncateBox');
        if (box) text = textOf(box);
        else if (kinds.includes('photo')) {
          text = '（傳送了相片）';
          const img = part.querySelector('.chatPhoto img, .chatMsgContent img');
          photo = img ? (img.currentSrc || img.src || '') : '';
        }
        else if (kinds.includes('file')) {
          const title = part.querySelector('.infomationBlock .title, .title');
          text = '（傳送了檔案' + (title ? '：' + title.textContent.trim() : '') + '）';
        } else if (kinds.some(k => /sticker/i.test(k))) {
          // 貼圖也是圖片：一樣送給看得懂圖的模型（表達的情緒常常只在貼圖裡）
          text = '（傳送了貼圖）';
          const img = part.querySelector('.chatMsgContentHorm .chatMsgContent img');
          photo = img ? (img.currentSrc || img.src || '') : '';
        }
        else text = horm ? (textOf(horm.querySelector('.chatMsgContent') || horm) || '（' + (kinds[0] || '訊息') + '）') : '';
        if (!text) continue;
        let sender = '';
        if (!mine) {
          sender = TP.senderOf(part) || (chat && !chat.isGroup ? chat.name : '') || lastSender;
          lastSender = sender;
        }
        const time = part.querySelector('.chatTime');
        // 「回覆」某一則：引用的那一則（誰：內容）
        const rb = part.querySelector('.replyMessageItemView .replyBlock');
        const quote = rb ? [textOf(rb.querySelector('.title') || rb), textOf(rb.querySelector('.content') || rb)].filter(Boolean).join('：') : '';
        const m = { date, time: time ? time.textContent.trim() : '', sender, text, mine };
        if (quote) m.quote = quote;
        if (photo && !mine) m.photo = photo;
        out.push(m);
      }
      return out.slice(-MAX_MESSAGES);
    },

    /** 打開對話（切到「交談紀錄」再點那一列），等標題換成它。 */
    async open(chat) {
      if (TP.openName() === chat.name) return true;
      const tab = document.querySelector('#chatLogTab a[href="#chatLog"]');
      if (tab && !tab.classList.contains('current')) { tab.click(); await sleep(300); }
      const el = document.querySelector('#divPersonalLogMain .logSection.personalLogSection[data-key="' + CSS.escape(chat.key) + '"]') || chat.el;
      el.click();
      for (let i = 0; i < 25; i++) {
        await sleep(200);
        if (TP.openName() === chat.name) { await sleep(500); return true; }
      }
      return false;
    },

    input() { const p = TP.pane(); return p && p.querySelector('.sendChatMsgBox .contentEditBox[contenteditable="true"]'); },

    countMine(text) {
      const want = norm(text);
      return TP.messages(null).filter(m => m.mine && norm(m.text) === want).length;
    },

    /** 把文字打進輸入框送出，等它出現在畫面上。 */
    async send(text) {
      const box = TP.input();
      if (!box) throw new Error('找不到輸入框');
      const before = TP.countMine(text);
      box.focus();
      document.execCommand('selectAll', false);
      document.execCommand('delete', false);
      text.split('\n').forEach((line, i) => {
        if (i > 0) document.execCommand('insertLineBreak', false);
        if (line) document.execCommand('insertText', false, line);
      });
      box.dispatchEvent(new Event('input', { bubbles: true }));
      box.dispatchEvent(new KeyboardEvent('keyup', { bubbles: true, key: 'a' }));
      await sleep(200);
      const appeared = async () => {
        for (let i = 0; i < 30; i++) { await sleep(200); if (TP.countMine(text) > before) return true; }
        return false;
      };
      const btn = TP.pane().querySelector('.sendChatMsgBtnBox');
      if (btn) btn.click();
      if (await appeared()) return;
      // 送出鈕沒反應：改按 Enter（輸入框已經清空的話不會重送）
      const enter = { bubbles: true, cancelable: true, key: 'Enter', code: 'Enter', keyCode: 13, which: 13 };
      box.focus();
      box.dispatchEvent(new KeyboardEvent('keydown', enter));
      box.dispatchEvent(new KeyboardEvent('keypress', enter));
      box.dispatchEvent(new KeyboardEvent('keyup', enter));
      if (await appeared()) return;
      throw new Error('送出後沒有在畫面上看到這則訊息');
    },
  };

  // ---------------------------------------------------------------- 面板

  /** 等 Team+ 的畫面出現（最多一分鐘）；不是 Team+ 的頁面就什麼都不做。 */
  async function waitForTeamPlus() {
    for (let i = 0; i < 120; i++) {
      if (TP.ready()) return true;
      await sleep(500);
    }
    return false;
  }

  waitForTeamPlus().then(found => { if (found) start(); });

  function start() {
    const panel = document.createElement('div');
    panel.id = 'rs-relay-panel';
    panel.innerHTML =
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
      '</style>' +
      '<div class="hd"><span class="dot"></span><span>RoleStage 代答</span><span class="st">' + VERSION + '</span><span class="st" data-count style="margin-left:auto"></span></div>' +
      '<div class="bd"><div class="st" data-status>啟動中…</div><div data-guide></div><div class="sec" data-here></div>' +
      '<div class="st" data-summary></div><div class="st warn" data-learn></div><div data-items></div>' +
      '<div class="ft"><button data-pause></button><button data-copy title="複製目前畫面的結構（文字、名字、網址都會換掉），用來調整擴充功能">複製畫面結構</button>' +
      '<a data-manage target="_blank" rel="noopener">在 RoleStage 管理</a></div></div>';
    document.body.appendChild(panel);
    const $p = s => panel.querySelector(s);
    $p('.hd').addEventListener('click', () => panel.classList.toggle('min'));

    let localPause = false;
    const renderPause = () => { $p('[data-pause]').textContent = localPause ? '繼續' : '暫停這個視窗'; };
    settings().then(v => { localPause = !!v.localPause; renderPause(); });
    $p('[data-pause]').addEventListener('click', () => {
      localPause = !localPause;
      try { chrome.storage.local.set({ localPause }); } catch (e) { /* 擴充功能已重新載入 */ }
      renderPause();
      status(localPause ? '這個視窗暫停中（不讀、不送）' : '繼續中…', localPause ? '' : 'on');
    });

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
          : '在 Team+ 打開一個對話，就可以在這裡設定要不要代答。') + '</div>';
        return;
      }
      const info = MODES.find(m => m[0] === mode) || MODES[0];
      $p('[data-here]').innerHTML = '這個對話：<b>' + esc(chat.name) + '</b>' + (chat.isGroup ? '（群組）' : '') +
        '<select data-mode>' + MODES.map(m => '<option value="' + m[0] + '"' + (m[0] === mode ? ' selected' : '') + '>' + m[1] + '</option>').join('') + '</select>' +
        '<div class="st">' + esc(info[2]) + '。' + (mode === 'Draft' || mode === 'Auto' ? '關鍵字、只在被 @ 時、時段、不放進學習建議等規則在 RoleStage 設定。' : '') + '</div>' +
        (activity[chat.key] ? '<div class="st">現在：<b>' + esc(activity[chat.key]) + '</b></div>' : '');
      $p('[data-mode]').addEventListener('change', async e => {
        const r = await api('POST', '/api/relay/mode', { platform: 'teamplus', key: chat.key, mode: e.target.value });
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
          '<button class="pri" data-approve="' + d.id + '">送出</button><button data-reject="' + d.id + '">不要</button></div>');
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
      const pick = [];
      const list = document.querySelector('#divPersonalLogMain');
      if (list) [...list.querySelectorAll('.logSection')].slice(0, 3).forEach(x => pick.push(x));
      const pane = TP.pane();
      if (pane) {
        const head = pane.querySelector('.chatMsgHeader');
        if (head) pick.push(head);
        [...pane.querySelectorAll('.chatMsgList .chatMsgPart')].slice(-8).forEach(x => pick.push(x));
        const input = pane.querySelector('.chatRoomBottomPane');
        if (input) pick.push(input);
      }
      const out = pick.map(el => {
        const c = el.cloneNode(true);
        c.querySelectorAll('svg, style, script').forEach(x => x.replaceWith(document.createComment(x.tagName)));
        const walk = document.createTreeWalker(c, NodeFilter.SHOW_TEXT);
        const texts = [];
        while (walk.nextNode()) texts.push(walk.currentNode);
        texts.forEach(t => { if (t.nodeValue.trim()) t.nodeValue = '文字'; });
        [c, ...c.querySelectorAll('*')].forEach(x => {
          for (const a of [...x.attributes]) {
            if (a.name === 'class' || a.name === 'contenteditable') continue;
            if (a.name === 'id' || a.name.startsWith('data-')) x.setAttribute(a.name, a.name === 'id' && !/[0-9a-f]{8}-/i.test(a.value) ? a.value : 'X');
            else x.removeAttribute(a.name);
          }
        });
        return c.outerHTML;
      }).join('\n\n');
      try { await navigator.clipboard.writeText(out); }
      catch (err) {
        const t = document.createElement('textarea');
        t.value = out; document.body.appendChild(t); t.select(); document.execCommand('copy'); t.remove();
      }
      status('已複製畫面結構（' + out.length + ' 字，已去除內容）', 'on');
    });

    // ---------------------------------------------------------------- 主迴圈

    const lastSent = new Map();   // 對話代號 → 上次送給 RoleStage 的訊息（沒變就不重送）
    let busy = false;
    let wake = null;
    const kick = () => { if (wake) wake(); };

    // 已經送過的相片（對話代號|網址）：同一張不重複下載、上傳
    const sentPhotos = new Set();

    /** 把相片縮成 JPEG（data URL）。先在頁面裡下載（帶 Team+ 的登入），不行再請背景下載；都不行傳回 null。 */
    async function shrinkPhoto(src) {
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
        const scale = Math.min(1, MAX_IMAGE_SIDE / Math.max(bmp.width, bmp.height));
        const c = document.createElement('canvas');
        c.width = Math.max(1, Math.round(bmp.width * scale));
        c.height = Math.max(1, Math.round(bmp.height * scale));
        c.getContext('2d').drawImage(bmp, 0, 0, c.width, c.height);
        return c.toDataURL('image/jpeg', 0.85);
      } catch (e) { return null; }
    }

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
        platform: 'teamplus', key: chat.key, name: chat.name, isGroup: chat.isGroup, preview: chat.preview, time: chat.time, messages: body,
      });
      if (r.ok) { lastSent.set(chat.key, sig); fresh.forEach(k => sentPhotos.add(k)); }
      return r;
    }

    async function tick() {
      if (!TP.ready()) { status('等待 Team+ 頁面…'); return; }
      if (localPause) return;
      const cfg = await settings();
      const allowSwitch = !!cfg.allowSwitch;
      let chats = TP.chats();
      const snap = await api('POST', '/api/relay/snapshot', {
        platform: 'teamplus', me: TP.me(), agent: '擴充功能 ' + VERSION + (allowSwitch ? '，會自動切換對話' : '，不切換對話'),
        chats: chats.map(c => ({ key: c.key, name: c.name, isGroup: c.isGroup, preview: c.preview, time: c.time, unread: c.unread })),
      });
      if (!snap.ok) { status(snap.error, 'err'); return; }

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
        status('擴充功能有新版 ' + snap.data.agentVersion + '：到 chrome://extensions 對「RoleStage 代答」按重新載入，再重新整理這一頁', 'err');
        return;
      }
      const modes = snap.data.modes || {};
      const activity = snap.data.activity || {};
      const chatsNow = TP.chats();
      renderHere(TP.openChat(chatsNow), modes, !!snap.data.hasPersona, activity);
      renderSummary(modes, activity, chatsNow);
      const n = snap.data.suggestions || 0;
      const learnHtml = n ? '有 ' + n + ' 個學習建議等你確認：<a target="_blank" rel="noopener" href="' + esc(((cfg.rsUrl || '').replace(/\/+$/, '')) + '/relay#learn') + '">到 RoleStage 確認</a>（不確認不會寫入角色）' : '';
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
})();
