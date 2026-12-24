const { chromium } = require('playwright');
const fs = require('fs');
const path = require('path');
// 「複製畫面結構」不能帶出名字、內容、網址與代號。需要這個資料夾以 http://localhost:5399 提供。
(async () => {
  const br = await chromium.launch();
  const ctx = await br.newContext();
  await ctx.grantPermissions(['clipboard-read', 'clipboard-write'], { origin: 'http://localhost:5399' });
  const pg = await ctx.newPage();
  await pg.goto('http://localhost:5399/fake-teamplus.html');
  await pg.evaluate(() => { window.fakeOpen('3f2a9c10-0b1d-4e5f-9a7b-1c2d3e4f5a6b'); window.fakeIncoming('3f2a9c10-0b1d-4e5f-9a7b-1c2d3e4f5a6b', '陳美玲', '機密：明年的預算是 123 萬 https://example.com/secret'); });
  await pg.addScriptTag({ content: "window.chrome = { runtime: { sendMessage: (m, cb) => cb({ ok: false, error: 'stub' }) }, storage: { local: { get: (k, cb) => cb({}), set: () => {} } } };" });
  await pg.addScriptTag({ content: fs.readFileSync(path.resolve(__dirname, '..', 'sanitize.js'), 'utf8') });
  await pg.addScriptTag({ content: fs.readFileSync(path.resolve(__dirname, '..', 'adapters', 'teamplus.js'), 'utf8') });
  await pg.addScriptTag({ content: fs.readFileSync(path.resolve(__dirname, '..', 'content.js'), 'utf8') });
  await pg.waitForSelector('#rs-relay-panel');
  await pg.click('#rs-relay-panel [data-copy]');
  await pg.waitForTimeout(500);
  const clip = await pg.evaluate(() => navigator.clipboard.readText());
  const leaks = ['陳美玲', '李大華', '王小明', '機密', '123', 'example.com', '專案群組', '3f2a9c10'].filter(w => clip.includes(w));
  console.log((leaks.length === 0 ? '✔' : '✘') + ' 複製的結構沒有名字、內容、網址、代號：' + (leaks.join('、') || '無'));
  console.log((clip.includes('chatMsgPart') && clip.includes('yourMsg') && clip.includes('chatMsgUserName') && clip.includes('contentEditBox') ? '✔' : '✘') + ' 結構（class）保留：' + clip.length + ' 字');
  console.log(clip.slice(0, 400));
  await br.close();
})();
