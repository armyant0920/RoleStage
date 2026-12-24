// RoleStage：把頁面的一個區塊複製成「只有結構」的 HTML，給維護擴充功能的人看畫面怎麼組成。
// 保留標籤、class、id（看起來像編號的換成 X）、role、type、contenteditable 與 data-* 的名稱；
// 文字一律換成「文字」，其他屬性（網址、圖片、title、alt、aria-label、value…）全部拿掉，svg、style、script 換成註解。
// 同一層裡同一種元素（標籤加第一個 class 一樣，例如一百則訊息，不論「我的」「別人的」交錯）只留前幾個，其餘換成「省略 n 個」的註解。
(function () {
  'use strict';
  if (globalThis.RSStructure) return;
  const KEEP_SAME = 6;
  const MAX_CHARS = 300000;
  const KEEP_ATTR = new Set(['class', 'role', 'type', 'contenteditable']);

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
