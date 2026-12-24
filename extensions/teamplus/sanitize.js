// RoleStage：把頁面的一個區塊複製成「只有結構」的 HTML，給維護擴充功能的人看畫面怎麼組成。
// 保留標籤、class、id（看起來像編號的換成 X）、role、type、contenteditable 與 data-* 的名稱；
// 連結（href）只留網址的形狀：主機與參數拿掉，帳號與編號換成 X，只有常見的路徑字（post、status、search…）照留，例如 /@X/post/X；
// 時間（datetime）只留格式，數字都換成 0。
// 文字一律換成「文字」，其他屬性（圖片、title、alt、aria-label、value…）全部拿掉，svg、style、script 換成註解。
// 同一層裡同一種元素（標籤加第一個 class 一樣，例如一百則訊息，不論「我的」「別人的」交錯）只留前幾個，其餘換成「省略 n 個」的註解。
(function () {
  'use strict';
  if (globalThis.RSStructure) return;
  const KEEP_SAME = 6;
  const MAX_CHARS = 300000;
  const KEEP_ATTR = new Set(['class', 'role', 'type', 'contenteditable']);
  // 網址裡照留的路徑字（其他一律換成 X，免得帶出帳號或編號）
  const PATH_WORDS = new Set(['post', 'posts', 'status', 'search', 'activity', 'notifications', 'home', 'explore', 'messages', 'message', 'settings',
    'i', 'p', 'u', 't', 'k', 'a', 'video', 'videos', 'photo', 'photos', 'reel', 'reels', 'replies', 'reply', 'media', 'likes', 'following', 'followers',
    'lists', 'communities', 'saved', 'direct', 'inbox', 'chat', 'chats', 'profile', 'compose', 'hashtag', 'tag', 'tags', 'topics', 'trending', 'feed', 'web']);

  /** 網址只留形狀：/@X/post/X、#X。 */
  function maskHref(v) {
    const h = (v || '').trim();
    if (!h) return '';
    if (h.startsWith('#')) return /^#[A-Za-z][A-Za-z-]{1,20}$/.test(h) ? h : '#X';
    if (/^(javascript|mailto|tel):/i.test(h)) return h.split(':')[0] + ':X';
    let path;
    try { path = new URL(h, location.href).pathname; } catch (e) { return 'X'; }
    return path.split('/').map(seg => !seg ? seg : seg.startsWith('@') ? '@X' : PATH_WORDS.has(seg.toLowerCase()) ? seg : 'X').join('/');
  }

  function sig(el) {
    return el.tagName + '.' + (el.classList[0] || '');
  }

  function clean(root) {
    root.querySelectorAll('svg, style, script, noscript, template').forEach(x => x.replaceWith(document.createComment(x.tagName.toLowerCase())));
    const walk = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
    const texts = [];
    while (walk.nextNode()) texts.push(walk.currentNode);
    texts.forEach(t => { if (t.nodeValue.trim()) t.nodeValue = '文字'; });
    for (const x of [root, ...root.querySelectorAll('*')]) {
      for (const a of [...x.attributes]) {
        if (KEEP_ATTR.has(a.name)) continue;
        if (a.name === 'id') x.setAttribute('id', /\d{3,}|[0-9a-f]{8}-/i.test(a.value) ? 'X' : a.value);
        else if (a.name === 'href') x.setAttribute('href', maskHref(a.value));
        else if (a.name === 'datetime') x.setAttribute('datetime', a.value.replace(/\d/g, '0'));
        else if (a.name.startsWith('data-')) x.setAttribute(a.name, 'X');
        else x.removeAttribute(a.name);
      }
    }
    // 同一層裡同一種元素只留前 KEEP_SAME 個（保留原本的先後，看得出交錯的樣子）
    for (const parent of [root, ...root.querySelectorAll('*')]) {
      const seen = new Map();
      let dropped = 0;
      let last = null;
      for (const k of [...parent.children]) {
        const n = (seen.get(sig(k)) || 0) + 1;
        seen.set(sig(k), n);
        if (n > KEEP_SAME) { k.remove(); dropped++; } else last = k;
      }
      if (dropped && last) last.after(document.createComment('省略 ' + dropped + ' 個同樣的元素'));
    }
    return root;
  }

  /** 一個或多個元素 → 只有結構的 HTML。 */
  function sanitize(elements) {
    const list = Array.isArray(elements) ? elements : [elements];
    let out = list.filter(Boolean).map(el => clean(el.cloneNode(true)).outerHTML).join('\n\n');
    if (out.length > MAX_CHARS) out = out.slice(0, MAX_CHARS) + '\n<!-- 太長，後面省略；可以選小一點的區塊 -->';
    return out;
  }

  async function copy(text) {
    try { await navigator.clipboard.writeText(text); return true; }
    catch (e) {
      const t = document.createElement('textarea');
      t.value = text;
      t.style.cssText = 'position:fixed;left:-9999px;top:0';
      document.body.appendChild(t);
      t.select();
      const ok = document.execCommand('copy');
      t.remove();
      return ok;
    }
  }

  globalThis.RSStructure = { sanitize, copy };
})();
