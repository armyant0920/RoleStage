// RoleStage：X（x.com）網頁版的轉接程式（社群型）。讀畫面上的貼文與個人頁，交給 content.js 送到 RoleStage；也能在首頁的發文框發文。
// 只讀使用者自己瀏覽時畫面上出現的內容，不會自己捲動或打開別的頁面（「往下多讀」是使用者按了才捲）。
// 支援兩種畫面：新版（role="article" 加上 …-text、…-attachments、…-counts 的 id）與舊版（data-testid="tweet"、"tweetText"）。
// X 的貼文網址是 /帳號/status/編號；新版沒有 <time datetime>，時間由貼文編號換算（X 的編號含有毫秒時間）。
(function () {
  'use strict';
  const MAX_POSTS = 60;
  const STATUS_RE = /^\/([A-Za-z0-9_]{1,15})\/status\/(\d{5,25})/;
  const USER_RE = /^\/([A-Za-z0-9_]{1,15})\/?$/;
  // 不是帳號的第一層路徑
  const RESERVED = new Set(['home', 'explore', 'notifications', 'messages', 'i', 'search', 'settings', 'compose', 'login', 'logout', 'signup', 'tos', 'privacy', 'hashtag', 'jobs', 'premium']);
  const LABELS = ['回覆', '轉發', '讚'];
  const sleep = ms => new Promise(r => setTimeout(r, ms));

  function pathOf(a) {
    try { return new URL(a.getAttribute('href'), location.href).pathname; } catch (e) { return ''; }
  }
  const userOf = p => { const m = p.match(USER_RE); return m && !RESERVED.has(m[1].toLowerCase()) ? m[1] : null; };

  /** X 的貼文編號（snowflake）換算成時間：前 41 位元是從 2010-11-04 起算的毫秒。 */
  function timeOfId(id) {
    try { return new Date(Number((BigInt(id) >> 22n) + 1288834974657n)).toISOString(); } catch (e) { return ''; }
  }

  /** 一段畫面的文字（<br> 與文字裡的換行都保留），略過按鈕與圖片。 */
  function textOf(el) {
    if (!el) return '';
    const c = el.cloneNode(true);
    c.querySelectorAll('br').forEach(br => br.replaceWith('\n'));
    c.querySelectorAll('img, svg, button, [role=button], style, script').forEach(x => {
      // 表情符號在舊版是 <img alt="😀">
      if (x.tagName === 'IMG' && x.getAttribute('alt')) x.replaceWith(x.getAttribute('alt')); else x.remove();
    });
    return c.textContent.replace(/\u00a0/g, ' ').split('\n').map(l => l.replace(/[ \t]+/g, ' ').trim()).join('\n').replace(/\n{3,}/g, '\n\n').trim();
  }

  /** 畫面上的貼文區塊（不含巢狀的、廣告）。 */
  function boxes() {
    const list = [...document.querySelectorAll('[role=article][data-href], article[data-testid="tweet"]')];
    return list.filter(b => !(b.parentElement && b.parentElement.closest('[role=article][data-href], article[data-testid="tweet"]')));
  }

  /** 貼文的網址連結：新版是覆蓋整篇的連結，舊版是時間的連結。 */
  function statusLink(box) {
    const own = [...box.querySelectorAll('a[href*="/status/"]')].filter(a => {
      const inner = a.parentElement && a.parentElement.closest('[role=article][data-href], article[data-testid="tweet"]');
      return !inner || inner === box;
    });
    const timed = own.find(a => a.querySelector('time')) || own.find(a => /-time$/.test(a.id || '')) || own[0];
    const m = timed && pathOf(timed).match(STATUS_RE);
    return m ? { a: timed, author: m[1], code: m[2] } : null;
  }

  function readPost(box) {
    const link = statusLink(box);
    if (!link) return null;
    const time = box.querySelector('time[datetime]');
    const post = { code: link.code, author: link.author, at: time ? time.getAttribute('datetime') : timeOfId(link.code) };
    post.text = textOf(box.querySelector('[id$="-text"], [data-testid="tweetText"]'));
    // 名字：連到作者帳號、文字不是 @帳號 的那個連結
    const nameA = [...box.querySelectorAll('a[href]')].find(a => userOf(pathOf(a)) && userOf(pathOf(a)).toLowerCase() === link.author.toLowerCase()
      && a.textContent.trim() && !a.textContent.trim().startsWith('@') && !a.querySelector('img'));
    if (nameA) post.name = nameA.textContent.trim();
    // 轉發：上方「某人已轉發」那一行
    const social = box.querySelector('[id$="-social"], [data-testid="socialContext"]');
    const ra = social && [...social.querySelectorAll('a[href]')].map(a => userOf(pathOf(a))).find(Boolean);
    if (ra && ra.toLowerCase() !== link.author.toLowerCase()) post.repostBy = ra;
    // 互動數：回覆、轉發、讚
    const counts = box.querySelector('[id$="-counts"]');
    const stats = [];
    if (counts) {
      [...counts.querySelectorAll('button')].slice(0, 3).forEach((b, i) => {
        const n = (b.querySelector('.x-animated-count-visual') || {}).textContent;
        if (n && /\d/.test(n)) stats.push(LABELS[i] + ' ' + n.trim());
      });
    } else {
      [['reply', '回覆'], ['retweet', '轉發'], ['like', '讚']].forEach(([id, label]) => {
        const b = box.querySelector('[data-testid="' + id + '"], [data-testid="un' + id + '"]');
        const n = b && (b.textContent || '').trim();
        if (n && /\d/.test(n)) stats.push(label + ' ' + n);
      });
    }
    if (stats.length) post.stats = stats.join('・');
    // 圖片與影片
    const area = box.querySelector('[id$="-attachments"]') || box;
    const files = [];
    for (const m of area.querySelectorAll('a[href*="/photo/"] img, [data-testid="tweetPhoto"] img, video')) {
      if (m.tagName === 'VIDEO') {
        const src = m.currentSrc || m.src || (m.querySelector('source') || {}).src || '';
        files.push({ video: /^https?:/.test(src) ? src : '', poster: m.poster || '' });
      } else if (!m.closest('a[href]') || pathOf(m.closest('a[href]')).includes('/photo/') || m.closest('[data-testid="tweetPhoto"]')) {
        files.push({ src: m.currentSrc || m.src || '' });
      }
    }
    post.media = files.length;
    if (files.length) post.files = files;
    // 大頭貼：連到作者帳號的連結裡的圖
    const av = [...box.querySelectorAll('a[href] img')].find(i => (userOf(pathOf(i.closest('a'))) || '').toLowerCase() === link.author.toLowerCase());
    if (av && (av.currentSrc || av.src)) post.avatar = av.currentSrc || av.src;
    return post;
  }

  function pageKind() {
    const p = location.pathname;
    if (STATUS_RE.test(p)) return 'post';
    if (/^\/notifications/.test(p)) return 'activity';
    if (userOf(p) || /^\/([A-Za-z0-9_]{1,15})\/(with_replies|media|highlights|articles|likes)\/?$/.test(p) && !RESERVED.has(p.split('/')[1].toLowerCase())) return 'profile';
    return 'feed';
  }

  /** 個人頁：帳號與名字（頁面標題是「名字 (@帳號) / X」），有「編輯個人資料」就是自己。 */
  function readProfile() {
    const handle = location.pathname.split('/')[1];
    const m = document.title.match(/^(.*?)\s*\(@([A-Za-z0-9_]{1,15})\)/);
    const texts = [...document.querySelectorAll('main a[href], main button, main [role=button]')].map(b => b.textContent.trim());
    const bioEl = document.querySelector('[data-testid="UserDescription"]');
    return {
      handle: m && m[2].toLowerCase() === handle.toLowerCase() ? m[2] : handle,
      name: m ? m[1].trim() : '',
      bio: bioEl ? textOf(bioEl) : '',
      followers: texts.find(t => /跟隨者|追隨者|粉絲|Followers/i.test(t)) || '',
      isMe: texts.some(t => /編輯個人資料|編輯個人檔案|Edit profile/i.test(t)),
      avatar: '',
    };
  }

  function withAvatars(out) {
    const map = {};
    const add = (h, src) => { if (h && src && /^(https?:|data:)/.test(src) && !map[h.toLowerCase()]) map[h.toLowerCase()] = src; };
    out.posts.forEach(p => { add(p.author, p.avatar); delete p.avatar; });
    out.avatars = map;
    return out;
  }

  // ---------------------------------------------------------------- 發文

  const POST_TEXT = /^(發佈|發布|發文|貼文|Post|Tweet)$/i;

  /** 發文框：新版是 [data-composer] 裡的 textarea，舊版是 data-testid="tweetTextarea_0" 的可編輯區。 */
  function composer() {
    const ta = [...document.querySelectorAll('[data-composer] textarea, [role=dialog] textarea')].find(t => t.offsetParent !== null || t.getClientRects().length);
    if (ta) return { el: ta, kind: 'textarea' };
    const ce = document.querySelector('[data-testid="tweetTextarea_0"][contenteditable="true"], [data-testid="tweetTextarea_0"] [contenteditable="true"]');
    return ce ? { el: ce, kind: 'editable' } : null;
  }

  const valueOf = c => c.kind === 'textarea' ? c.el.value : c.el.textContent;

  function postButton(c) {
    const scope = c.el.closest('form, [role=dialog], [data-composer]') || document;
    return [...scope.querySelectorAll('button, [role=button]')].find(b => POST_TEXT.test(b.textContent.trim()) && !b.disabled && b.getAttribute('aria-disabled') !== 'true')
      || document.querySelector('[data-testid="tweetButtonInline"]:not([aria-disabled="true"]), [data-testid="tweetButton"]:not([aria-disabled="true"])');
  }

  async function waitFor(f, ms) {
    for (let t = 0; t < ms; t += 200) { const v = f(); if (v) return v; await sleep(200); }
    return f();
  }

  const XA = {
    id: 'x',
    name: 'X',
    kind: 'feed',

    ready() {
      return /(^|\.)(x|twitter)\.com$/.test(location.hostname) || !!document.querySelector('[data-app-frame]') || !!document.querySelector('article[data-testid="tweet"]');
    },

    read() {
      const page = pageKind();
      const out = { page, posts: [], profile: null, notices: [], label: '', list: null };
      const seen = new Set();
      for (const b of boxes()) {
        const p = readPost(b);
        if (p && !seen.has(p.code)) { seen.add(p.code); out.posts.push(p); }
        if (out.posts.length >= MAX_POSTS) break;
      }
      if (page === 'post') {
        const m = location.pathname.match(STATUS_RE);
        out.posts.forEach(p => { if (m && p.code !== m[2]) p.thread = m[2]; });
        out.label = '單篇貼文' + (m ? '（@' + m[1] + '）' : '');
      } else if (page === 'profile') {
        out.profile = readProfile();
        out.label = '個人頁 @' + out.profile.handle;
      } else out.label = page === 'activity' ? '通知' : '時間軸';
      return withAvatars(out);
    },

    /** 你正在用發文框（裡面有字）：這時不要動它。 */
    busy() { const c = composer(); return !!(c && valueOf(c).trim()); },

    scrollDown() {
      const el = document.scrollingElement || document.documentElement;
      const before = el.scrollTop;
      el.scrollTop = before + Math.round(window.innerHeight * 0.85);
      return el.scrollTop > before;
    },

    /** 發一篇貼文：用首頁的發文框（沒有就按側邊欄的「發佈」打開發文視窗），打字、按發佈，等發文框清空。 */
    async post(text) {
      const fail = (msg, sent) => Object.assign(new Error(msg), { sent });
      let c = composer();
      if (c && valueOf(c).trim()) throw fail('發文框裡已經有字（你可能正在發文），等你送出或清掉再發', false);
      if (!c) {
        const open = document.querySelector('#sidebar-compose-post, a[href="/compose/post"], [data-testid="SideNav_NewTweet_Button"]');
        if (!open) throw fail('找不到發文框或「發佈」按鈕，請回到 X 首頁', false);
        open.click();
        c = await waitFor(composer, 8000);
        if (!c) throw fail('發文視窗沒有打開', false);
      }
      c.el.focus();
      if (c.kind === 'textarea') {
        // React 控制的輸入框：用原生的 value 設定，再觸發 input，畫面才會更新
        const set = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set;
        set.call(c.el, text);
        c.el.dispatchEvent(new Event('input', { bubbles: true }));
      } else {
        document.execCommand('selectAll', false);
        document.execCommand('insertText', false, text);
      }
      await sleep(400);
      if (!valueOf(c).replace(/\s+/g, '').includes(text.replace(/\s+/g, '').slice(0, 20))) throw fail('文字沒有打進發文框（請檢查，內容還沒送出）', false);
      const btn = await waitFor(() => postButton(c), 4000);
      if (!btn) throw fail('找不到可以按的「發佈」（請檢查發文框，內容還沒送出）', false);
      btn.click();
      const done = await waitFor(() => { const now = composer(); return !now || !valueOf(now).trim(); }, 20000);
      if (!done) throw fail('按了「發佈」但發文框沒有清空，請到 X 確認有沒有發出去', null);
      return 'sent';
    },

    structure() { return [document.querySelector('main') || document.body]; },
  };

  globalThis.RSAdapters = globalThis.RSAdapters || {};
  globalThis.RSAdapters.x = XA;
})();
