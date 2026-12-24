const { chromium } = require('playwright');
const fs = require('fs');
const path = require('path');
// 「複製這一頁的畫面結構」（右鍵選單叫出的挑選工具）：在別的網頁挑區塊、往外一層、複製；不能帶出名字、內容、網址與代號，重複的只留前幾個。
// 需要這個資料夾以 http://localhost:5399 提供。
(async () => {
  const ok = (c, m) => console.log((c ? '✔ ' : '✘ ') + m);
  const br = await chromium.launch();
  const ctx = await br.newContext();
  await ctx.grantPermissions(['clipboard-read', 'clipboard-write'], { origin: 'http://localhost:5399' });
  const pg = await ctx.newPage();
  await pg.goto('http://localhost:5399/fake-other-chat.html');
  for (const f of ['sanitize.js', 'pick.js']) await pg.addScriptTag({ content: fs.readFileSync(path.resolve(__dirname, '..', f), 'utf8') });
  ok(await pg.locator('[data-rs-pick]').count() === 1, '出現挑選工具的說明');
  // 點一則訊息裡的文字，再往外兩層到整個訊息列表
  await pg.locator('.bubble >> nth=3 >> .text').click();
  ok((await pg.textContent('[data-rs-pick]')).includes('p.text'), '選取了點到的元素：' + (await pg.textContent('[data-rs-pick] code')));
  await pg.click('[data-act=up]');
  await pg.click('[data-act=up]');
  ok((await pg.textContent('[data-rs-pick] code')) === 'section.msgs', '往外兩層到訊息列表：' + await pg.textContent('[data-rs-pick] code'));
  await pg.click('[data-act=up]');
  await pg.click('[data-act=copy]');
  await pg.waitForTimeout(200);
  const clipMain = await pg.evaluate(() => navigator.clipboard.readText());
  ok(clipMain.includes('href="/@X/post/X"') && clipMain.includes('href="#chatLog"'), '連結只留形狀：/@X/post/X、#chatLog');
  ok(clipMain.includes('datetime="0000-00-00T00:00:00.000Z"'), '時間只留格式');
  ok(!/linjiaying|C9xYz|utm|secret|frag/.test(clipMain), '連結裡的帳號、編號、參數都沒有帶出');
  await pg.waitForTimeout(300);
  const clip = await pg.evaluate(() => navigator.clipboard.readText());
  ok((await pg.textContent('[data-rs-pick]')).includes('已複製畫面結構'), '顯示已複製');
  const leaks = ['林佳穎', '黃俊傑', '秘密專案', '機密', '98765', '123', 'example.com', 'secret-avatar', '8842193', '5003', '傳訊息給'].filter(w => clip.includes(w));
  ok(leaks.length === 0, '沒有名字、內容、網址、代號：' + (leaks.join('、') || '無'));
  ok(clip.includes('class="bubble in"') && clip.includes('role="log"') && clip.includes('contenteditable="true"') && clip.includes('data-mid="X"'), '保留結構（class、role、contenteditable、data-* 名稱）');
  const bubbles = (clip.match(/class="bubble/g) || []).length;
  ok(bubbles <= 12 && clip.includes('省略'), '重複的訊息只留前幾個（' + bubbles + ' 個，其餘省略）');
  await pg.waitForTimeout(4200);
  ok(await pg.locator('[data-rs-pick]').count() === 0, '複製完自動關閉');
  // 再叫一次、按 Esc 取消
  await pg.evaluate(() => { window.__rsPick = false; });
  await pg.addScriptTag({ content: fs.readFileSync(path.resolve(__dirname, '..', 'pick.js'), 'utf8') });
  await pg.keyboard.press('Escape');
  ok(await pg.locator('[data-rs-pick]').count() === 0, 'Esc 取消');
  console.log(clip.slice(0, 600));
  await br.close();
})().catch(e => { console.error(e); process.exit(1); });
