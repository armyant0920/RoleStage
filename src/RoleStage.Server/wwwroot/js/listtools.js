// 清單的檢索、篩選、排序與全選：在瀏覽器裡做（不重新載入），條件記在這台電腦的 localStorage。
// 用法：<table data-lt="名稱">，每一列 <tr data-lt-row data-欄位="…">；頁面上的控制項：
//   [data-lt-q]                          搜尋：比對列的 data-search（沒有時用 data-name），不分大小寫
//   select[data-lt-f="欄位"]             篩選：空白＝全部；"a|b"＝任一個；欄位是 tags 時比對一行一個的標籤，"-"＝沒有標籤
//   input[type=checkbox][data-lt-f="欄位"] 勾選時只留這個欄位大於 0 的列
//   select[data-lt-sort]                 排序：選項的值是「欄位:num 或 text[:desc]」，可以用逗號接第二個鍵
//   [data-lt-count]                      顯示「顯示 n / 全部 m 個」
//   input[type=checkbox][data-lt-all]    勾選目前看得到的列（列裡的 input[name=ids]）
// 篩選或勾選改變時，在 table 上發出 lt:change 事件（detail：{ shown, picked }）。
(function () {
  'use strict';
  for (const table of document.querySelectorAll('table[data-lt]')) setup(table);

  function setup(table) {
    const key = 'rs-lt-' + table.dataset.lt;
    const scope = table.closest('[data-lt-scope]') || document;
    const q = scope.querySelector('[data-lt-q]');
    const filters = [...scope.querySelectorAll('[data-lt-f]')];
    const sort = scope.querySelector('[data-lt-sort]');
    const count = scope.querySelector('[data-lt-count]');
    const all = scope.querySelector('[data-lt-all]');
    const rows = [...table.querySelectorAll('tr[data-lt-row]')];
    const body = rows.length ? rows[0].parentNode : null;
    const controls = [q, sort, ...filters].filter(Boolean);
    const id = el => el === q ? 'q' : el === sort ? 'sort' : 'f:' + el.dataset.ltF;
    const value = el => el.type === 'checkbox' ? el.checked : el.value;

    try {
      const saved = JSON.parse(localStorage.getItem(key) || '{}');
      for (const el of controls) {
        const v = saved[id(el)];
        if (v === undefined) continue;
        if (el.type === 'checkbox') el.checked = !!v;
        else if (el.tagName !== 'SELECT' || [...el.options].some(o => o.value === v)) el.value = v;
      }
    } catch (e) { /* 存的條件壞了就不用 */ }

    function keyOf(spec) {
      return spec.split(',').filter(Boolean).map(part => {
        const [field, type, dir] = part.split(':');
        return { field, num: type === 'num', desc: dir === 'desc' };
      });
    }

    function compare(keys) {
      return (a, b) => {
        for (const k of keys) {
          const x = a.dataset[k.field] || '', y = b.dataset[k.field] || '';
          const c = k.num ? (+x || 0) - (+y || 0) : x.localeCompare(y, 'zh-Hant');
          if (c) return k.desc ? -c : c;
        }
        return 0;
      };
    }

    function matches(tr) {
      if (q && q.value.trim()) {
        const text = (tr.dataset.search || tr.dataset.name || '').toLowerCase();
        if (!q.value.trim().toLowerCase().split(/\s+/).every(w => text.includes(w))) return false;
      }
      for (const el of filters) {
        const field = el.dataset.ltF, v = tr.dataset[field] || '';
        if (el.type === 'checkbox') { if (el.checked && !(+v > 0)) return false; continue; }
        if (!el.value) continue;
        if (field === 'tags') {
          const tags = v ? v.split('\n') : [];
          if (el.value === '-' ? tags.length > 0 : !tags.includes(el.value)) return false;
        } else if (!el.value.split('|').includes(v)) return false;
      }
      return true;
    }

    function picked() {
      return table.querySelectorAll('input[name=ids]:checked').length;
    }

    function apply() {
      const state = {};
      controls.forEach(el => { state[id(el)] = value(el); });
      try { localStorage.setItem(key, JSON.stringify(state)); } catch (e) { }
      let shown = 0;
      for (const tr of rows) {
        const ok = matches(tr);
        tr.hidden = !ok;
        if (ok) shown++;
        else tr.querySelectorAll('input[name=ids]').forEach(cb => { cb.checked = false; });
      }
      if (sort && sort.value && body) rows.slice().sort(compare(keyOf(sort.value))).forEach(tr => body.appendChild(tr));
      if (count) count.textContent = shown === rows.length ? '' : '顯示 ' + shown + ' / ' + rows.length + ' 個';
      if (all) all.checked = false;
      changed(shown);
    }

    function changed(shown) {
      table.dispatchEvent(new CustomEvent('lt:change', { detail: { shown: shown ?? rows.filter(r => !r.hidden).length, picked: picked() } }));
    }

    controls.forEach(el => el.addEventListener(el.type === 'search' || el.type === 'text' ? 'input' : 'change', apply));
    if (all) all.addEventListener('change', () => {
      rows.forEach(tr => { if (!tr.hidden) tr.querySelectorAll('input[name=ids]').forEach(cb => { cb.checked = all.checked; }); });
      changed();
    });
    table.addEventListener('change', e => { if (e.target.name === 'ids') changed(); });
    // 點列上的標籤（[data-lt-tag]）：只看這個標籤
    table.addEventListener('click', e => {
      const t = e.target.closest('[data-lt-tag]');
      const f = filters.find(el => el.dataset.ltF === 'tags');
      if (!t || !f) return;
      f.value = t.dataset.ltTag;
      apply();
    });
    apply();
  }
})();
