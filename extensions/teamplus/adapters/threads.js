// RoleStage：Threads 網頁版的轉接程式（社群型）。讀畫面上的貼文、個人頁與動態（通知），交給 content.js 送到 RoleStage。
// 只讀使用者自己瀏覽時畫面上出現的內容，不會自己捲動或打開別的頁面。
// Threads 的 class 是自動產生、會變的；這裡只靠比較穩定的線索：貼文的網址（/@帳號/post/代號）、<time datetime>、
// data-pressable-container、data-activity-*、role="button"、標題 h1/h2。
(function () {
  'use strict';
  const MAX_POSTS = 60;
  const POST_RE = /^\/@([A-Za-z0-9._]+)\/post\/([A-Za-z0-9_-]+)/;
  const USER_RE = /^\/@([A-Za-z0-9._]+)\/?$/;
  const PROFILE_RE = /^\/@([A-Za-z0-9._]+)(\/(replies|media|reposts))?\/?$/;
  const LABELS = [['讚', /讚|like/i], ['回覆', /回覆|reply|comment/i], ['轉發', /轉發|repost/i], ['分享', /分享|share/i]];

  function pathOf(a) {
    try { return new URL(a.getAttribute('href'), location.href).pathname; } catch (e) { return ''; }
  }

  /** 元素是不是在 skip 裡的某個元素之內。 */
  const within = (node, skip) => skip.some(s => s && s.contains(node));

  /** 一段畫面的文字：略過按鈕、圖片、時間與 skip 的區塊；不同的區塊之間換行。 */
  function textOf(root, skip) {
    const out = [];
    let lastBlock = null;
    const walker = document.createTreeWalker(root, NodeFilter.SHOW_ELEMENT | NodeFilter.SHOW_TEXT, {
      acceptNode(n) {
        if (n.nodeType === 3) return NodeFilter.FILTER_ACCEPT;
        if (skip.includes(n) || n.getAttribute('role') === 'button' || /^(IMG|PICTURE|VIDEO|SVG|STYLE|SCRIPT|TIME|BUTTON|INPUT)$/i.test(n.tagName)) return NodeFilter.FILTER_REJECT;
        return n.tagName === 'BR' ? NodeFilter.FILTER_ACCEPT : NodeFilter.FILTER_SKIP;
      },
    });
    for (let n = walker.nextNode(); n; n = walker.nextNode()) {
      if (n.nodeType === 1) { out.push('\n'); continue; }
      const t = n.nodeValue.replace(/\u00a0/g, ' ');
      if (!t.trim()) continue;
      const block = n.parentElement && n.parentElement.closest('div');
      if (lastBlock && block !== lastBlock && out.length && out[out.length - 1] !== '\n') out.push('\n');
      lastBlock = block;
      out.push(t);
    }
    return out.join('').split('\n').map(l => l.replace(/\s+/g, ' ').trim()).filter(Boolean).join('\n');
  }

  /** 貼文的網址連結（裡面有 <time> 的那一個）。 */
  function postLink(box) {
    for (const t of box.querySelectorAll('time[datetime]')) {
      if (t.closest('[data-pressable-container]') !== box) continue;
      const a = t.closest('a[href]');
      const m = a && pathOf(a).match(POST_RE);
      if (m) return { a, time: t, author: m[1], code: m[2] };
    }
    return null;
  }

  /** 讀一篇貼文（data-pressable-container）。 */
  function readPost(box) {
    const link = postLink(box);
    if (!link) return null;
    // 標題列：同時包含作者名字連結與時間的最小區塊（名字、時間、「作者」等標記都不算內文）
    const isName = a => pathOf(a).replace(/\/$/, '') === '/@' + link.author && !a.querySelector('img');
    let header = link.a.parentElement;
    while (header && header !== box && ![...header.querySelectorAll('a[href]')].some(isName)) header = header.parentElement;
    if (header === box) header = link.a;
    const nested = [...box.querySelectorAll('[data-pressable-container]')];
    const skip = [header, ...nested];
    const post = { code: link.code, author: link.author, at: link.time.getAttribute('datetime') || '', text: textOf(box, skip) };
    // 作者的大頭貼：貼文區塊裡第一張不屬於貼文內容（picture）的圖
    const av = [...box.querySelectorAll('img')].find(i => !i.closest('picture') && !within(i, nested));
    if (av && (av.currentSrc || av.src)) post.avatar = av.currentSrc || av.src;
    // 引用的貼文
    for (const n of nested) { const q = postLink(n); if (q) { post.quote = q.code; break; } }
    // 互動數：按鈕列的前四個（讚、回覆、轉發、分享）；圖示有 aria-label 時以它為準
    const buttons = [...box.querySelectorAll('[role=button]')].filter(b => !within(b, skip) && b.querySelector('svg, [aria-label]')
      && !b.querySelector('img') && !(b.parentElement && b.parentElement.closest('[role=button]')));
    const stats = [];
    buttons.slice(0, 4).forEach((b, i) => {
      const n = b.textContent.replace(/\s+/g, '').trim();
      if (!/^\d[\d.,]*(萬|千|億|K|M|k)?$/.test(n)) return;
      const aria = (b.querySelector('[aria-label]') || b).getAttribute('aria-label') || '';
      const hit = LABELS.find(l => l[1].test(aria));
      stats.push((hit ? hit[0] : LABELS[i][0]) + ' ' + n);
    });
    if (stats.length) post.stats = stats.join('・');
    // 圖片與影片：圖片的網址；影片的網址與封面（video 的 poster，沒有時找同一區塊裡的圖）
    const files = [];
    const avatar = img => !!img.closest('a[href^="/@"]') && !img.closest('picture');
    for (const m of box.querySelectorAll('picture img, video')) {
      if (within(m, nested)) continue;
      if (m.tagName === 'VIDEO') {
        const src = m.currentSrc || m.src || (m.querySelector('source') || {}).src || '';
        let poster = m.poster || '';
        for (let up = m.parentElement, i = 0; !poster && up && up !== box && i < 8; up = up.parentElement, i++) {
          const img = [...up.querySelectorAll('img')].find(x => !avatar(x) && !x.closest('picture'));
          if (img) poster = img.currentSrc || img.src || '';
        }
        files.push({ video: /^https?:/.test(src) ? src : '', poster });
      } else files.push({ src: m.currentSrc || m.src || '' });
    }
    post.media = files.length;
    if (files.length) post.files = files;
    return post;
  }

  /** 頂端標題列的連結（單篇貼文頁是那篇貼文、個人頁是那個帳號）。 */
  function titleHref() {
    const h = document.querySelector('a[href] > h1');
    return h ? pathOf(h.parentElement) : '';
  }

  /** 個人頁的帳號：網址，或「回覆」分頁的連結。 */
  function profileHandle() {
    const m = location.pathname.match(PROFILE_RE);
    if (m) return m[1];
    const tab = [...document.querySelectorAll('a[href$="/replies"]')].map(pathOf).map(p => p.match(/^\/@([A-Za-z0-9._]+)\/replies\/?$/)).find(Boolean);
    return tab ? tab[1] : '';
  }

  function pageKind() {
    if (document.querySelector('[data-activity-feed-anchor]') || /^\/activity/.test(location.pathname)) return 'activity';
    if (POST_RE.test(location.pathname) || POST_RE.test(titleHref())) return 'post';
    if (profileHandle()) return 'profile';
    return 'feed';
  }

  /** 個人頁上方：名字、簡介、粉絲數，以及是不是自己（有「編輯個人檔案」）。 */
  function readProfile(handle) {
    const tabs = [...document.querySelectorAll('a[href]')].find(a => pathOf(a).toLowerCase() === '/@' + handle.toLowerCase() + '/replies');
    const region = (tabs && tabs.closest('[role=region]')) || document.querySelector('[role=region]') || document.body;
    const h1 = region.querySelector('h1');
    const name = h1 ? h1.textContent.trim() : '';
    const firstPost = region.querySelector('[data-pressable-container]');
    const before = n => (!tabs || (n.compareDocumentPosition(tabs) & Node.DOCUMENT_POSITION_FOLLOWING)) && (!firstPost || (n.compareDocumentPosition(firstPost) & Node.DOCUMENT_POSITION_FOLLOWING));
    const bio = [];
    const buttonTexts = [];
    const walker = document.createTreeWalker(region, NodeFilter.SHOW_TEXT);
    for (let n = walker.nextNode(); n; n = walker.nextNode()) {
      if (!before(n)) break;
      const t = n.nodeValue.replace(/\s+/g, ' ').trim();
      if (!t || (h1 && h1.contains(n))) continue;
      const btn = n.parentElement.closest('[role=button], a[href]');
      if (btn) { const bt = btn.textContent.replace(/\s+/g, ' ').trim(); if (!buttonTexts.includes(bt)) buttonTexts.push(bt); continue; }
      if (t === handle || t === '@' + handle || /^[·•|]$/.test(t)) continue;
      bio.push(t);
    }
    const avImg = [...region.querySelectorAll('img')].find(i => before(i) && !i.closest('picture'));
    return {
      handle, name, bio: bio.join('\n'), avatar: avImg ? (avImg.currentSrc || avImg.src || '') : '',
      followers: buttonTexts.find(t => /粉絲|follower/i.test(t)) || '',
      isMe: buttonTexts.some(t => /編輯個人檔案|edit profile/i.test(t)),
    };
  }

  /** 動態頁的每一則：誰、做了什麼（畫面上的文字）、相關的貼文、時間、分段標題。 */
  function readNotices() {
    const heads = [...document.querySelectorAll('h2')];
    const notices = [];
    const posts = [];
    for (const anchor of document.querySelectorAll('[data-activity-feed-anchor]')) {
      const nameEl = anchor.querySelector('[data-activity-profile-name]');
      const actorA = (nameEl && nameEl.querySelector('a[href]')) || [...anchor.querySelectorAll('a[href]')].find(a => USER_RE.test(pathOf(a)) && !a.querySelector('img'));
      const am = actorA && pathOf(actorA).match(USER_RE);
      const actor = am ? am[1] : '';
      const time = anchor.querySelector('time[datetime]');
      const pa = [...anchor.querySelectorAll('a[href]')].find(a => POST_RE.test(pathOf(a)) && a.textContent.trim());
      const pm = pa && pathOf(pa).match(POST_RE);
      const section = heads.filter(h => h.compareDocumentPosition(anchor) & Node.DOCUMENT_POSITION_FOLLOWING).pop();
      const text = textOf(anchor, [nameEl].filter(Boolean));
      const avA = [...anchor.querySelectorAll('a[href] img')].find(i => (pathOf(i.closest('a')).match(USER_RE) || [])[1] === actor);
      notices.push({ actor, text, post: pm ? pm[2] : '', at: time ? time.getAttribute('datetime') || '' : '', section: section ? section.textContent.trim() : '',
        avatar: avA ? (avA.currentSrc || avA.src || '') : '' });
      // 別人回覆、提及你：那則留言本身也是一篇貼文
      if (pm && actor && pm[1].toLowerCase() === actor.toLowerCase()) posts.push({ code: pm[2], author: pm[1], text: textOf(pa, []), at: time ? time.getAttribute('datetime') || '' : '' });
    }
    return { notices, posts };
  }

  const sleep = ms => new Promise(r => setTimeout(r, ms));
  const norm = t => (t || '').replace(/\s+/g, '');
  const OPEN_TEXT = /^(有什麼新鮮事|What'?s new)/i;
  const POST_TEXT = /^(發佈|發布|Post)$/i;

  /** 發文視窗（Threads 的發文視窗有 data-barcelona-composer-* 標記）。 */
  const composerBody = () => document.querySelector('[data-barcelona-composer-body]');
  function composerRoot() {
    const head = document.querySelector('[data-barcelona-composer-header]');
    const foot = document.querySelector('[data-barcelona-composer-footer]');
    if (!head || !foot) return composerBody();
    let r = head.parentElement;
    while (r && !r.contains(foot)) r = r.parentElement;
    return r;
  }

  /** 打開發文視窗的地方：首頁上方的「有什麼新鮮事？」，或側邊欄的「建立」圖示。 */
  function opener() {
    const textHit = [...document.querySelectorAll('[role=button], [tabindex], span, div')].find(el => el.children.length <= 2 && OPEN_TEXT.test(el.textContent.trim()) && el.textContent.trim().length < 30
      && !el.closest('#rs-relay-panel'));
    if (textHit) return textHit.closest('[role=button]') || textHit;
    const icon = document.querySelector('svg[aria-label="建立"], svg[aria-label="Create"], svg[aria-label="新串文"], svg[aria-label="New thread"]');
    return icon ? icon.closest('[role=button], a') : null;
  }

  async function waitFor(f, ms) {
    for (let t = 0; t < ms; t += 200) { const v = f(); if (v) return v; await sleep(200); }
    return f();
  }

  /**
   * 開著的帳號名單（在個人頁點粉絲數打開的「粉絲／追蹤中」視窗，或其他列出很多帳號的彈出視窗）：
   * 視窗（role=dialog）裡有 3 個以上連到個人頁的帳號。傳回標題（選中的分頁或視窗標題）與帳號；沒有時是 null。
   */
  function readList() {
    for (const dlg of document.querySelectorAll('[role=dialog]')) {
      if (dlg.querySelector('[data-barcelona-composer-body]') || dlg.closest('#rs-relay-panel')) continue;
      const seen = new Map();
      for (const a of dlg.querySelectorAll('a[href]')) {
        const m = pathOf(a).match(USER_RE);
        if (!m || seen.has(m[1].toLowerCase())) continue;
        // 這個帳號那一列：往上找到同時有大頭貼、但不含別的帳號連結的區塊
        let row = a;
        for (let up = a.parentElement, i = 0; up && up !== dlg && i < 8; up = up.parentElement, i++) {
          const others = [...up.querySelectorAll('a[href]')].some(x => { const mm = pathOf(x).match(USER_RE); return mm && mm[1].toLowerCase() !== m[1].toLowerCase(); });
          if (others) break;
          row = up;
        }
        const img = row.querySelector('img');
        const lines = textOf(row, []).split('\n').filter(l => l && l !== m[1] && l !== '@' + m[1]);
        seen.set(m[1].toLowerCase(), { handle: m[1], name: lines[0] || '', avatar: img ? (img.currentSrc || img.src || '') : '' });
      }
      if (seen.size < 3) continue;
      const tab = dlg.querySelector('[role=tab][aria-selected="true"]');
      const head = dlg.querySelector('h1, h2');
      return { title: (tab || head || {}).textContent ? (tab || head).textContent.trim() : '帳號名單', people: [...seen.values()] };
    }
    return null;
  }

  /** 這一頁看到的大頭貼：帳號（小寫）→ 圖片網址。不送給 RoleStage 的內容裡（只用來下載 RoleStage 要的那幾張）。 */
  function withAvatars(out) {
    const map = {};
    const add = (h, src) => { if (h && src && /^(https?:|data:)/.test(src) && !map[h.toLowerCase()]) map[h.toLowerCase()] = src; };
    out.posts.forEach(p => { add(p.author, p.avatar); delete p.avatar; });
    if (out.list) out.list.people.forEach(p => { add(p.handle, p.avatar); delete p.avatar; });
    out.notices.forEach(n => { add(n.actor, n.avatar); delete n.avatar; });
    if (out.profile) { add(out.profile.handle, out.profile.avatar); delete out.profile.avatar; }
    out.avatars = map;
    return out;
  }

  const TH = {
    id: 'threads',
    name: 'Threads',
    kind: 'feed',

    ready() {
      return !!document.querySelector('#barcelona-header') || (/threads\.(com|net)$/.test(location.hostname) && !!document.querySelector('[data-pressable-container]'));
    },

    /** 目前這一頁讀到的內容。 */
    read() {
      const page = pageKind();
      const out = { page, posts: [], profile: null, notices: [], label: '', list: readList() };
      if (page === 'activity') {
        const r = readNotices();
        out.notices = r.notices;
        out.posts = r.posts;
        out.label = '動態';
        return withAvatars(out);
      }
      const boxes = [...document.querySelectorAll('[data-pressable-container]')]
        .filter(b => !b.closest('[data-activity-feed-anchor]') && !(b.parentElement && b.parentElement.closest('[data-pressable-container]')));
      const seen = new Set();
      for (const b of boxes) {
        const p = readPost(b);
        if (p && !seen.has(p.code)) { seen.add(p.code); out.posts.push(p); }
        if (out.posts.length >= MAX_POSTS) break;
      }
      if (page === 'post') {
        const m = location.pathname.match(POST_RE) || titleHref().match(POST_RE);
        const thread = m ? m[2] : '';
        out.posts.forEach(p => { if (thread && p.code !== thread) p.thread = thread; });
        out.label = '單篇貼文' + (m ? '（@' + m[1] + '）' : '');
      } else if (page === 'profile') {
        const h = profileHandle();
        out.profile = readProfile(h);
        out.label = '個人頁 @' + h;
      } else out.label = '動態消息';
      return withAvatars(out);
    },

    /** 你正在發文（發文視窗開著）：這時不要動它。 */
    busy() { return !!composerBody(); },

    /** 往下捲大約一個畫面（中間欄自己可以捲的話捲它，否則捲整頁），讓 Threads 載入更多。傳回有沒有捲動。 */
    scrollDown() {
      // 開著帳號名單時捲名單（視窗裡可以捲的那一塊）
      if (readList()) {
        const dlg = [...document.querySelectorAll('[role=dialog]')].find(d => !d.querySelector('[data-barcelona-composer-body]'));
        const box = dlg && [dlg, ...dlg.querySelectorAll('*')].find(el => el.scrollHeight > el.clientHeight + 10 && /(auto|scroll)/.test(getComputedStyle(el).overflowY));
        if (box) { const b0 = box.scrollTop; box.scrollTop = b0 + Math.round(box.clientHeight * 0.85); return box.scrollTop > b0; }
      }
      const col = document.querySelector('[role=region][data-column-scrollable]');
      const el = col && col.scrollHeight > col.clientHeight + 10 ? col : (document.scrollingElement || document.documentElement);
      const before = el.scrollTop;
      el.scrollTop = before + Math.round((el === col ? col.clientHeight : window.innerHeight) * 0.85);
      return el.scrollTop > before;
    },

    /**
     * 發一篇貼文：打開發文視窗、打字、按「發佈」，等發文視窗關掉。
     * 傳回 'sent'；還沒按發佈就失敗時丟出 Error（message 說原因，sent: false）；按了發佈但不確定有沒有發出去時丟出 Error（sent: null）。
     */
    async post(text) {
      const fail = (msg, sent) => Object.assign(new Error(msg), { sent });
      if (composerBody()) throw fail('發文視窗已經開著（你可能正在發文），等你關掉再送', false);
      const open = opener();
      if (!open) throw fail('找不到「有什麼新鮮事？」或「建立」，請回到 Threads 首頁', false);
      open.click();
      const box = await waitFor(() => { const b = composerBody(); return b && b.querySelector('[contenteditable="true"][role="textbox"], [contenteditable="true"]'); }, 8000);
      if (!box) throw fail('發文視窗沒有打開', false);
      box.focus();
      document.execCommand('selectAll', false);
      document.execCommand('delete', false);
      text.split('\n').forEach((line, i) => {
        if (i > 0) document.execCommand('insertParagraph', false);
        if (line) document.execCommand('insertText', false, line);
      });
      box.dispatchEvent(new Event('input', { bubbles: true }));
      await sleep(400);
      const want = norm(text).slice(0, 20);
      if (!norm(box.textContent).includes(want)) throw fail('文字沒有打進發文視窗（請檢查發文視窗，內容還沒送出）', false);
      const root = composerRoot() || document;
      const btn = await waitFor(() => [...root.querySelectorAll('[role=button], button')].find(b => POST_TEXT.test(b.textContent.trim()) && b.getAttribute('aria-disabled') !== 'true' && !b.disabled), 4000);
      if (!btn) throw fail('找不到可以按的「發佈」（請檢查發文視窗，內容還沒送出）', false);
      btn.click();
      const closed = await waitFor(() => !composerBody(), 20000);
      if (!closed) throw fail('按了「發佈」但發文視窗沒有關，請到 Threads 確認有沒有發出去', null);
      return 'sent';
    },

    /** 「複製畫面結構」：中間欄（有的話），否則整頁。 */
    structure() {
      const region = document.querySelector('[role=region]');
      return [region || document.body];
    },
  };

  globalThis.RSAdapters = globalThis.RSAdapters || {};
  globalThis.RSAdapters.threads = TH;
})();
