// 附圖：瀏覽器先縮成 JPEG 再上傳（成品的 shrink：最長邊 1280，太大就再縮）。
window.RSImages = (function () {
  'use strict';
  async function shrink(file) {
    let src;
    try { src = await createImageBitmap(file); }
    catch (e) { src = await new Promise((ok, no) => { const im = new Image(); im.onload = () => ok(im); im.onerror = no; im.src = URL.createObjectURL(file); }); }
    const W = src.width, H = src.height;
    for (const [max, q] of [[1280, .82], [1024, .72], [800, .65]]) {
      const sc = Math.min(1, max / Math.max(W, H)), w = Math.max(1, Math.round(W * sc)), h = Math.max(1, Math.round(H * sc));
      const cv = document.createElement('canvas'); cv.width = w; cv.height = h;
      const cx = cv.getContext('2d'); cx.fillStyle = '#fff'; cx.fillRect(0, 0, w, h); cx.drawImage(src, 0, 0, w, h);
      const data = cv.toDataURL('image/jpeg', q);
      if (data.length <= 600000 || max === 800) return data;
    }
  }
  /** 縮圖並上傳到 url（POST {data}），傳回 { id, data }。 */
  async function upload(url, file) {
    if (!/^image\//.test(file.type)) throw new Error('不是圖片');
    if (file.size > 20e6) throw new Error('圖片超過 20 MB');
    const data = await shrink(file);
    const r = await fetch(url, { method: 'POST', credentials: 'same-origin', headers: { 'Content-Type': 'application/json', 'X-RoleStage': '1' }, body: JSON.stringify({ data }) });
    const j = await r.json().catch(() => null);
    if (!r.ok) throw new Error((j && (j.title || j.code)) || ('HTTP ' + r.status));
    return { id: j.id, data };
  }
  return { shrink, upload };
})();
