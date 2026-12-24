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
    post.media = [...box.querySelectorAll('picture, video')].filter(m => !within(m, nested)).length;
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
    return {
      handle, name, bio: bio.join('\n'),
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
      notices.push({ actor, text, post: pm ? pm[2] : '', at: time ? time.getAttribute('datetime') || '' : '', section: section ? section.textContent.trim() : '' });
      // 別人回覆、提及你：那則留言本身也是一篇貼文
      if (pm && actor && pm[1].toLowerCase() === actor.toLowerCase()) posts.push({ code: pm[2], author: pm[1], text: textOf(pa, []), at: time ? time.getAttribute('datetime') || '' : '' });
    }
    return { notices, posts };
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
      const out = { page, posts: [], profile: null, notices: [], label: '' };
      if (page === 'activity') {
        const r = readNotices();
        out.notices = r.notices;
        out.posts = r.posts;
        out.label = '動態';
        return out;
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
      return out;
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
