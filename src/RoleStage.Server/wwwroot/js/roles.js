// 角色庫：搜尋、依標籤篩選（比照 ChatNow：選多個時符合任一個）、全選目前列出的、批次操作。
// 篩選條件與排序記在網址（?q=…&tags=1,3&sort=updated），重新整理或做完批次操作回來時保留。
(function () {
  'use strict';
  const $ = s => document.querySelector(s);
  const rows = [...document.querySelectorAll('tr[data-role]')];
  const q = $('#rl-q'), form = $('#rl-form');
  if (!form) return;
  const url = new URL(location.href);
  let sel = new Set((url.searchParams.get('tags') || '').split(',').filter(Boolean));
  q.value = url.searchParams.get('q') || '';
  const sort = $('#rl-sort');
  if (sort && [...sort.options].some(o => o.value === url.searchParams.get('sort'))) sort.value = url.searchParams.get('sort');
  const SORTS = {
    '': (a, b) => a.dataset.name.localeCompare(b.dataset.name, 'zh-Hant'),
    updated: (a, b) => b.dataset.updated.localeCompare(a.dataset.updated),
    stages: (a, b) => (+b.dataset.nstages - +a.dataset.nstages) || a.dataset.name.localeCompare(b.dataset.name, 'zh-Hant'),
    tier: (a, b) => (+a.dataset.tier - +b.dataset.tier) || a.dataset.name.localeCompare(b.dataset.name, 'zh-Hant'),
  };

  const visible = () => rows.filter(r => !r.hidden);
  const boxes = () => rows.map(r => r.querySelector('input[name=ids]'));

  function apply() {
    const words = q.value.trim().toLowerCase().split(/\s+/).filter(Boolean);
    let n = 0;
    for (const r of rows) {
      const tags = (r.dataset.tags || '').split(',').filter(Boolean);
      const okTag = sel.size === 0 || [...sel].some(t => t === 'none' ? tags.length === 0 : tags.includes(t));
      const okQ = words.every(w => r.dataset.search.includes(w));
      r.hidden = !(okTag && okQ);
      // 被篩掉的不算勾選，免得批次操作動到看不到的角色
      if (r.hidden) r.querySelector('input[name=ids]').checked = false;
      if (!r.hidden) n++;
    }
    document.querySelectorAll('[data-tagf]').forEach(b => b.setAttribute('aria-pressed', String(b.dataset.tagf === '' ? sel.size === 0 : sel.has(b.dataset.tagf))));
    $('#rl-count').textContent = rows.length ? (n === rows.length ? '共 ' + rows.length + ' 個角色' : '列出 ' + n + ' / ' + rows.length + ' 個角色') : '';
    const empty = $('#rl-empty'); if (empty) empty.hidden = n > 0;
    if (sort && rows.length) {
      const body = rows[0].parentNode;
      rows.slice().sort(SORTS[sort.value] || SORTS['']).forEach(r => body.insertBefore(r, empty || null));
    }
    // 網址記住篩選條件；批次操作做完回到同一個畫面
    const u = new URL(location.href);
    q.value.trim() ? u.searchParams.set('q', q.value.trim()) : u.searchParams.delete('q');
    sel.size ? u.searchParams.set('tags', [...sel].join(',')) : u.searchParams.delete('tags');
    sort && sort.value ? u.searchParams.set('sort', sort.value) : u.searchParams.delete('sort');
    history.replaceState(null, '', u);
    $('#rl-back').value = u.pathname + u.search;
    count();
  }

  function count() {
    const c = boxes().filter(b => b.checked).length, v = visible().length;
    $('#rl-sel').textContent = c ? '已勾選 ' + c + ' 個' : '沒有勾選';
    const all = $('#rl-all');
    all.checked = v > 0 && visible().every(r => r.querySelector('input[name=ids]').checked);
    all.indeterminate = c > 0 && !all.checked;
  }

  q.addEventListener('input', e => { if (!e.isComposing) apply(); });
  q.addEventListener('compositionend', apply);
  if (sort) sort.addEventListener('change', apply);
  document.querySelectorAll('[data-tagf]').forEach(b => b.addEventListener('click', () => {
    const t = b.dataset.tagf;
    if (t === '') sel.clear(); else if (sel.has(t)) sel.delete(t); else sel.add(t);
    apply();
  }));
  $('#rl-all').addEventListener('change', e => { visible().forEach(r => { r.querySelector('input[name=ids]').checked = e.target.checked; }); count(); });
  form.addEventListener('change', e => { if (e.target.name === 'ids') count(); });

  form.addEventListener('submit', e => {
    const b = e.submitter, checked = boxes().filter(x => x.checked);
    form.querySelectorAll('input[data-tmp]').forEach(x => x.remove());
    if (b && b.id === 'rl-export' && !checked.length) {
      // 沒有勾選：匯出目前列出的（全部列出時送空清單＝全部）
      if (visible().length < rows.length) {
        if (!visible().length) { e.preventDefault(); alert('目前沒有列出任何角色'); return; }
        visible().forEach(r => { const h = document.createElement('input'); h.type = 'hidden'; h.name = 'ids'; h.value = r.dataset.role; h.dataset.tmp = '1'; form.appendChild(h); });
      }
      return;
    }
    if (b && b.hasAttribute('data-needsel') && !checked.length) { e.preventDefault(); alert('請先勾選角色'); return; }
    if (b && b.id === 'rl-del') {
      const rs = checked.map(x => x.closest('tr'));
      // 同一個場次可能有好幾個要刪的角色：照場次編號去重複
      const ids = new Set(rs.flatMap(r => (r.dataset.stages || '').split(',').filter(Boolean)));
      const names = rs.map(r => r.dataset.name), stages = ids.size, open = [...ids].filter(x => x.endsWith('*')).length;
      const msg = '刪除 ' + rs.length + ' 個角色：' + names.slice(0, 8).join('、') + (names.length > 8 ? ' 等' : '') + '？\n\n' +
        (stages ? '他們會從參加過的 ' + stages + ' 個場次中移除' + (open ? '（其中 ' + open + ' 場進行中）' : '') + '，已發過的訊息保留。\n' : '') +
        '角色的設定、記憶、版本紀錄，以及在各場次的私下交代、內心獨白、自評與送出紀錄會一起刪除，無法復原。\n需要的話，先用「匯出」備份。';
      if (!confirm(msg)) { e.preventDefault(); return; }
    }
  }, true);

  apply();
})();
