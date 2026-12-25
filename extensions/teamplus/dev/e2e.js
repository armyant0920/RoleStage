// 擴充功能端到端：假的 Team+ 與 Threads 頁 ↔ 擴充功能 ↔ RoleStage ↔ 假的 AI（內容全是虛構的）。
// 需要：RoleStage 在 http://localhost:5280 執行（管理員 admin / admin-password，預設 AI 來源回角色 JSON），
// 這個資料夾以 http://localhost:5399 提供（例如 python3 -m http.server 5399），以及已安裝的 Playwright 與 Chromium。
// 執行：node e2e.js（用新的瀏覽器設定檔，會在 RoleStage 建一個「Team+ 擴充功能（測試）」用戶端與一個分身角色）
const { chromium } = require('playwright');
const path = require('path');
const RS = 'http://localhost:5280', TP = 'http://localhost:5399/fake-teamplus.html', TH = 'http://localhost:5399/fake-threads.html', TX = 'http://localhost:5399/fake-x.html';
const EXT = path.resolve(__dirname, '..');
const out = require('os').tmpdir() + '/rs-teamplus-e2e-';
const ok = (c, w) => console.log((c ? '✔ ' : '✘ ') + w);
const sleep = ms => new Promise(r => setTimeout(r, ms));
async function until(f, ms, what) { const end = Date.now() + ms; while (Date.now() < end) { if (await f()) return true; await sleep(500); } console.log('  （等不到：' + what + '）'); return false; }
(async () => {
  const ctx = await chromium.launchPersistentContext(out + 'profile-' + Date.now(), {
    headless: true, channel: 'chromium', viewport: { width: 1280, height: 800 },
    args: ['--disable-extensions-except=' + EXT, '--load-extension=' + EXT],
  });
  let [sw] = ctx.serviceWorkers();
  if (!sw) sw = await ctx.waitForEvent('serviceworker');
  const extId = sw.url().split('/')[2];
  ok(!!extId, '擴充功能已載入：' + extId);

  // RoleStage：登入、建立用戶端金鑰、分身角色
  const rs = await ctx.newPage();
  await rs.goto(RS + '/login'); await rs.fill('input[name=UserName]', 'admin'); await rs.fill('input[name=Password]', 'admin-password'); await rs.click('button.primary');
  await rs.goto(RS + '/clients');
  await rs.fill('form[action*="handler=create"] input[name=Name]', 'Team+ 擴充功能（測試）');
  await rs.click('form[action*="handler=create"] button');
  const key = (await rs.textContent('.secret')).trim();
  ok(key.startsWith('rsk_'), '建立用戶端金鑰');
  await rs.goto(RS + '/roles/edit');
  const meName = '王小明的分身' + Date.now().toString().slice(-4);
  await rs.fill('input[name="Role.Name"]', meName);
  await rs.fill('textarea[name="Role.Persona"]', '後端工程師王小明（虛構），說話簡短有禮');
  await Promise.all([rs.waitForURL(/\/roles(\?|$)/), rs.click('button.primary:has-text("儲存")')]);

  // 擴充功能的設定頁
  // 舊版設定只有 Team+ 網址（tpUrl）：設定頁把它搬成平台清單的第一個
  await sw.evaluate(() => chrome.storage.local.set({ tpUrl: 'https://old-teamplus.example/' }));
  const opt = await ctx.newPage();
  await opt.goto('chrome-extension://' + extId + '/options.html');
  await opt.waitForSelector('#sites [data-url]');
  ok(await opt.inputValue('#sites [data-url]') === 'https://old-teamplus.example/' && await opt.inputValue('#sites [data-platform]') === 'teamplus', '舊的 Team+ 網址搬進平台清單');
  ok(await opt.locator('#sites option[value=telegram][disabled]').count() === 1 && await opt.locator('#sites option[value=threads][disabled], #sites option[value=x][disabled]').count() === 0, '規劃中的平台不能選，Threads 與 X 可以');
  await opt.fill('#rsUrl', RS); await opt.fill('#key', key); await opt.fill('#sites [data-url]', TP); await opt.check('#allowSwitch');
  await opt.click('#addSite');
  await opt.selectOption('#sites .site:nth-child(2) [data-platform]', 'threads');
  await opt.fill('#sites .site:nth-child(2) [data-url]', TH);
  await opt.click('#addSite');
  await opt.selectOption('#sites .site:nth-child(3) [data-platform]', 'x');
  await opt.fill('#sites .site:nth-child(3) [data-url]', TX);
  await opt.click('#test');
  await opt.waitForFunction(() => document.getElementById('msg').textContent.length > 0);
  ok((await opt.textContent('#msg')).includes('連線成功'), '設定頁「測試連線」：' + await opt.textContent('#msg'));
  await opt.click('#save');
  await opt.waitForFunction(() => document.getElementById('msg').textContent.includes('已儲存'));
  ok(true, '設定頁：' + await opt.textContent('#msg'));

  // 假的 Team+：面板出現、連上
  const tp = await ctx.newPage();
  await tp.goto(TP);
  await tp.waitForSelector('#rs-relay-panel', { timeout: 10000 });
  ok(await until(async () => (await tp.textContent('#rs-relay-panel [data-status]')).includes('已連線'), 15000, '面板連線'), '面板：' + await tp.textContent('#rs-relay-panel [data-status]'));

  // RoleStage 代答頁：選分身、自動送出前等 2 秒；李大華設成自動
  await rs.goto(RS + '/relay');
  ok(await rs.locator('tr[data-name="李大華"]').count() === 1, '代答頁列出 Team+ 的對話：' + (await rs.locator('tr[data-name]').count()) + ' 個（訊息情報不算）');
  await rs.goto(RS + '/relay?tab=settings');
  await rs.selectOption('select[name=roleId]', { label: meName });
  await rs.fill('input[name=autoDelaySeconds]', '2');
  await Promise.all([rs.waitForLoadState(), rs.click('form[action*="handler=settings"] button.primary')]);
  await rs.goto(RS + '/platforms');
  ok((await rs.textContent('.platform-card')).includes('擴充功能連線中'), '平台總覽：Team+ 擴充功能連線中');
  await rs.goto(RS + '/relay');
  await Promise.all([rs.waitForLoadState(), rs.selectOption('tr[data-name="李大華"] select[name=mode]', 'Auto')]);
  ok(await rs.inputValue('tr[data-name="李大華"] select[name=mode]') === 'Auto', '李大華設成「自動送出」');

  // 第一次讀：舊訊息只當背景
  const convId = (await rs.getAttribute('tr[data-name="李大華"] a', 'href')).split('/').pop();
  ok(await until(async () => { await rs.goto(RS + '/relay/conv/' + convId); return (await rs.locator('td', { hasText: '明天見' }).count()) > 0; }, 20000, '第一次讀'), '擴充功能打開對話讀到舊訊息（只當背景）');

  // 新訊息：分身回覆、擴充功能打字送出
  await tp.evaluate(() => window.fakeIncoming('1001', '李大華', '明天的會議改到幾點？'));
  const sent = await until(async () => ((await tp.evaluate(() => window.fakeSent || [])).some(s => s.key === '1001')), 60000, '自動回覆送出');
  const fs1 = await tp.evaluate(() => window.fakeSent || []);
  ok(sent, '自動回覆送進 Team+：' + JSON.stringify(fs1));
  ok(await until(async () => { await rs.goto(RS + '/relay/conv/' + convId); return (await rs.content()).includes('已送出'); }, 15000, '已送出'), 'RoleStage 記成「已送出」，畫面上那則也對到了');
  const roleRows = await rs.locator('td', { hasText: '好，我看一下' }).count();
  ok(roleRows === 1, '回覆只記一次（' + roleRows + '）');
  await tp.screenshot({ path: out + '1-auto.png' });

  // 群組：在 Team+ 裡打開它，直接在面板設成「寫草稿」
  await tp.evaluate(() => window.fakeOpen('3f2a9c10-0b1d-4e5f-9a7b-1c2d3e4f5a6b'));
  ok(await until(async () => (await tp.locator('#rs-relay-panel [data-mode]').count()) > 0 && (await tp.textContent('#rs-relay-panel [data-here]')).includes('專案群組'), 15000, '面板顯示目前的對話'), '面板顯示「這個對話：專案群組」');
  await tp.selectOption('#rs-relay-panel [data-mode]', 'Draft');
  ok(await until(async () => /專案群組\s*寫草稿\s*等對方傳新訊息/.test(await tp.textContent('#rs-relay-panel [data-summary]')), 15000, '面板的摘要'), '面板：' + await tp.textContent('#rs-relay-panel [data-summary]'));
  await tp.screenshot({ path: out + '0-panel.png' });
  await rs.goto(RS + '/relay');
  ok(await rs.inputValue('tr[data-name="專案群組"] select[name=mode]') === 'Draft', 'RoleStage 的代答頁也是「寫草稿」');
  const gid = (await rs.getAttribute('tr[data-name="專案群組"] a', 'href')).split('/').pop();
  ok(await until(async () => { await rs.goto(RS + '/relay/conv/' + gid); return (await rs.locator('td', { hasText: '大家辛苦了' }).count()) > 0; }, 20000, '群組第一次讀'), '群組讀到舊訊息');
  await tp.evaluate(() => window.fakeIncoming('3f2a9c10-0b1d-4e5f-9a7b-1c2d3e4f5a6b', '陳美玲', '@王小明 報表幫我看一下'));
  ok(await until(async () => (await tp.locator('#rs-relay-panel [data-approve]').count()) > 0, 60000, '草稿出現在面板'), '草稿出現在面板');
  await tp.screenshot({ path: out + '2-draft.png' });
  const before = (await tp.evaluate(() => window.fakeSent || [])).length;
  await tp.click('#rs-relay-panel [data-approve]');
  ok(await until(async () => (await tp.evaluate(() => window.fakeSent || [])).length > before, 20000, '核准後送出'), '在面板按「送出」後送進群組');
  // 群組裡的傳送者
  await rs.goto(RS + '/relay/conv/' + gid);
  ok((await rs.content()).includes('陳美玲'), '群組訊息的傳送者是陳美玲');

  // 相片與回覆：擴充功能從頁面下載相片、縮過送給 RoleStage；回覆帶引用
  await tp.evaluate(() => window.fakeIncoming('3f2a9c10-0b1d-4e5f-9a7b-1c2d3e4f5a6b', '陳美玲', '', { photo: 'sample-photo.png' }));
  await tp.evaluate(() => window.fakeIncoming('3f2a9c10-0b1d-4e5f-9a7b-1c2d3e4f5a6b', '陳美玲', '第二欄的數字不對', { reply: { title: '王小明', content: '報表在這' } }));
  ok(await until(async () => { await rs.goto(RS + '/relay/conv/' + gid); return (await rs.locator('img[alt=附圖]').count()) > 0; }, 30000, '相片'), '相片存進 RoleStage（對話頁看得到附圖）');
  ok(await until(async () => { await rs.goto(RS + '/relay/conv/' + gid); return (await rs.content()).includes('（回覆「王小明：報表在這」）第二欄的數字不對'); }, 20000, '回覆的引用'), '回覆帶上引用的那一則');
  await rs.screenshot({ path: out + '3-conv.png', fullPage: true });
  await rs.goto(RS + '/relay');
  await rs.screenshot({ path: out + '4-relay.png', fullPage: true });
  await sleep(1500);
  ok(await rs.locator('#rs-relay-panel').count() === 0, '不是 Team+ 的頁面不出現面板');

  // 右鍵選單「複製這一頁的畫面結構」：由擴充功能把挑選工具放進別的網頁（這裡直接呼叫，等同按了選單）
  const other = await ctx.newPage();
  await other.goto(TP.replace('fake-teamplus.html', 'fake-other-chat.html'));
  ok(await sw.evaluate(() => typeof chrome.contextMenus.create === 'function'), '右鍵選單可以使用');
  await sw.evaluate(async url => {
    const [tab] = await chrome.tabs.query({ url });
    await chrome.scripting.executeScript({ target: { tabId: tab.id }, files: ['sanitize.js', 'pick.js'] });
  }, TP.replace('fake-teamplus.html', 'fake-other-chat.html'));
  ok(await until(async () => (await other.locator('[data-rs-pick]').count()) === 1, 5000, '挑選工具'), '在別的網頁叫出挑選工具');
  await other.keyboard.press('Escape');

  // Threads：別人的個人頁 → 追蹤；單篇貼文與留言；自己的個人頁；動態
  const th = await ctx.newPage();
  await th.goto(TH + '?view=profile');
  await th.waitForSelector('#rs-relay-panel', { timeout: 10000 });
  ok(await until(async () => (await th.textContent('#rs-relay-panel [data-status]')).includes('已連線'), 15000, 'Threads 面板連線'), 'Threads 面板：' + await th.textContent('#rs-relay-panel [data-status]'));
  ok((await th.textContent('#rs-relay-panel .hd')).includes('RoleStage 讀取 Threads'), '面板是「讀取 Threads」');
  ok(await until(async () => (await th.locator('#rs-relay-panel [data-track]').count()) === 1, 10000, '追蹤鈕'), '個人頁的面板有「追蹤這個帳號」：' + await th.textContent('#rs-relay-panel [data-here]'));
  await th.click('#rs-relay-panel [data-track]');
  ok(await until(async () => (await th.textContent('#rs-relay-panel [data-tracked]')).includes('@lin.chiaying'), 15000, '追蹤中'), '追蹤後面板列出：' + await th.textContent('#rs-relay-panel [data-tracked]'));
  await th.screenshot({ path: out + '5-threads-panel.png' });
  // 追蹤之後：這個人的貼文的圖片與影片（封面與網址）送進 RoleStage
  ok(await until(async () => { await rs.goto(RS + '/platforms/threads'); const h = await rs.content(); return h.includes('handler=media') && h.includes('video.example.invalid/clip-0001.mp4'); }, 30000, '圖片'),
    '追蹤的人的圖片與影片網址存進 RoleStage');
  ok(await until(async () => { await rs.goto(RS + '/platforms/threads?tab=accounts'); return (await rs.locator('img.avatar').count()) > 0; }, 20000, '大頭貼'), '帳號分頁顯示大頭貼');
  await th.goto(TH + '?view=post');
  await th.waitForSelector('#rs-relay-panel');
  ok(await until(async () => { await rs.goto(RS + '/platforms/threads'); return (await rs.content()).includes('睡覺也是好選擇！'); }, 20000, '貼文頁'), 'RoleStage 的貼文分頁有追蹤帳號的串文與留言');
  ok((await rs.content()).includes('大家週末都去哪裡？') && !(await rs.content()).includes('我都在家睡覺'), '預設只顯示追蹤的帳號');
  await rs.goto(RS + '/platforms/threads?who=all');
  ok((await rs.content()).includes('我都在家睡覺'), '「所有看過的貼文」看得到沒追蹤的人的留言');
  await rs.screenshot({ path: out + '6-threads-posts.png', fullPage: true });
  await th.goto(TH + '?view=me');
  ok(await until(async () => { await rs.goto(RS + '/platforms/threads?tab=accounts'); return (await rs.content()).includes('你的帳號：@xiaoming.demo'); }, 20000, '認出自己'), '自己的個人頁：認出是你的帳號');
  // 帳號名單：打開「追蹤中」→ 往下多讀捲名單 → 一次設成 RoleStage 追蹤
  await th.click('text=位粉絲');
  await th.click('[data-tab=following]');
  ok(await until(async () => (await th.locator('#rs-relay-panel [data-track-all]').count()) > 0, 15000, '名單'), '面板認出帳號名單：' + await th.textContent('#rs-relay-panel [data-list]'));
  await th.click('#rs-relay-panel [data-more]');
  ok(await until(async () => (await th.textContent('#rs-relay-panel [data-status]')).includes('讀完了'), 60000, '捲名單'), '往下多讀捲名單：' + await th.textContent('#rs-relay-panel [data-status]'));
  ok((await th.textContent('#rs-relay-panel [data-list]')).includes('12 個帳號'), '名單讀到全部 12 個');
  await th.click('#rs-relay-panel [data-track-all]');
  ok(await until(async () => (await th.textContent('#rs-relay-panel [data-status]')).includes('設成追蹤'), 10000, '設成追蹤'), '面板：' + await th.textContent('#rs-relay-panel [data-status]'));
  await rs.goto(RS + '/platforms/threads?tab=accounts');
  ok((await rs.content()).includes('ma.siyu') && /帳號\s*1[0-9]\s*追蹤/.test(await rs.textContent('nav.tabs')), 'RoleStage 的帳號分頁：' + (await rs.textContent('nav.tabs')).replace(/\s+/g, ' '));
  await th.click('#people-dialog [data-close]');
  await rs.screenshot({ path: out + '7-threads-accounts.png', fullPage: true });
  await th.goto(TH + '?view=activity');
  ok(await until(async () => { await rs.goto(RS + '/platforms/threads?tab=notices'); return (await rs.content()).includes('這個報表我也想要一份'); }, 20000, '動態'), '動態頁的通知存進 RoleStage');
  await rs.goto(RS + '/platforms');
  ok((await rs.content()).includes('href="/platforms/threads"'), '平台總覽：Threads 可以管理');
  await rs.screenshot({ path: out + '8-platforms.png', fullPage: true });

  // 往下多讀：按了才捲動這一頁，邊捲邊存，到底就停
  await th.goto(TH + '?view=feed');
  await th.waitForSelector('#rs-relay-panel [data-more]');
  ok(await until(async () => (await th.textContent('#rs-relay-panel [data-status]')).includes('已連線'), 15000, '首頁連線'), '首頁面板連線');
  await th.click('#rs-relay-panel [data-more]');
  ok(await until(async () => (await th.textContent('#rs-relay-panel [data-status]')).includes('讀完了'), 90000, '多讀'), '往下多讀：' + await th.textContent('#rs-relay-panel [data-status]'));
  await rs.goto(RS + '/platforms/threads?who=all');
  ok((await rs.content()).includes('第 3 批的第 3 篇（虛構）'), '捲動時載入的貼文都存進 RoleStage');

  // 發文：RoleStage「現在寫一篇草稿」→ Threads 面板出現草稿 → 按「發佈」→ 擴充功能打開發文視窗送出 → 讀到自己的個人頁時對上
  await th.goto(TH + '?view=feed');
  await th.evaluate(() => localStorage.removeItem('fakePosts'));
  await rs.goto(RS + '/platforms/threads?tab=compose');
  await Promise.all([rs.waitForLoadState(), rs.click('form[action*="handler=writenow"] button')]);
  const draftText = (await rs.inputValue('form[action*="handler=post"] textarea[name=text]')).trim();
  ok(draftText.length > 0, '寫好一篇草稿：' + draftText.slice(0, 30) + '…');
  ok(await until(async () => (await th.locator('#rs-relay-panel [data-approve]').count()) > 0, 15000, 'Threads 面板的草稿'), 'Threads 面板出現草稿');
  await th.screenshot({ path: out + '9-threads-draft.png' });
  await th.click('#rs-relay-panel [data-approve]');
  ok(await until(async () => (await th.evaluate(() => window.fakePosted || [])).length > 0, 30000, '發佈'), '擴充功能打開發文視窗送出：' + JSON.stringify(await th.evaluate(() => window.fakePosted)));
  ok((await th.evaluate(() => window.fakePosted[0])).replace(/\s+/g, '') === draftText.replace(/\s+/g, ''), '送出的內容就是草稿');
  ok(await until(async () => { await rs.goto(RS + '/platforms/threads?tab=compose'); return (await rs.content()).includes('已送出'); }, 15000, '已送出'), 'RoleStage 記成「已送出」');
  await th.goto(TH + '?view=me');
  ok(await until(async () => { await rs.goto(RS + '/platforms/threads?tab=compose'); return (await rs.locator('a[href*="/post/DXnew"]').count()) > 0; }, 20000, '對上貼文'), '讀到自己的個人頁時對上那一篇（有連結）');
  await rs.screenshot({ path: out + '10-threads-compose.png', fullPage: true });
  // 個別平台停止記錄：面板按「停止記錄 Threads」→ 不讀不送；設定頁也看得到；再恢復
  await th.click('#rs-relay-panel [data-pause]');
  ok(await until(async () => (await th.textContent('#rs-relay-panel [data-status]')).includes('已停止記錄 Threads'), 10000, '停止記錄'), '面板：' + await th.textContent('#rs-relay-panel [data-status]'));
  const stored = await sw.evaluate(() => chrome.storage.local.get(['sites']));
  ok(stored.sites.some(x => x.platform === 'threads' && x.off) && stored.sites.some(x => x.platform === 'teamplus' && !x.off), '只停止 Threads，Team+ 照常');
  await opt.reload();
  await opt.waitForSelector('#sites [data-off]');
  ok(await opt.isChecked('#sites .site:nth-child(2) [data-off]'), '設定頁的 Threads 也是「停止」');
  await th.click('#rs-relay-panel [data-pause]');
  ok(await until(async () => (await th.textContent('#rs-relay-panel [data-pause]')).includes('停止記錄'), 10000, '恢復'), '恢復記錄 Threads');
  await rs.goto(RS + '/data');
  ok((await rs.content()).includes('資料庫用量'), '資料管理頁');
  await rs.screenshot({ path: out + '12-data.png', fullPage: true });
  await rs.goto(RS + '/platforms/usage?days=1');
  ok((await rs.content()).includes('社群：預演與寫貼文') && (await rs.content()).includes('Team+ 代答（分身寫回覆）'), '用量頁列出今天的 AI 呼叫（依用途）');
  await rs.screenshot({ path: out + '11-usage.png', fullPage: true });

  // X：首頁的時間軸（新版結構，跳過廣告、認得轉發）、舊版結構、自己的個人頁、發文
  const xp = await ctx.newPage();
  await xp.goto(TX + '?view=feed');
  await xp.evaluate(() => localStorage.removeItem('fakeXPosts'));
  await xp.waitForSelector('#rs-relay-panel', { timeout: 10000 });
  ok((await xp.textContent('#rs-relay-panel .hd')).includes('RoleStage 讀取 X'), '面板是「讀取 X」');
  ok(await until(async () => (await xp.textContent('#rs-relay-panel [data-status]')).includes('時間軸'), 15000, 'X 面板連線'), 'X 面板：' + await xp.textContent('#rs-relay-panel [data-status]'));
  ok(await until(async () => { await rs.goto(RS + '/platforms/x?who=all'); const h = await rs.content(); return h.includes('週末把舊筆電裝成家用伺服器') && h.includes('北部轉涼'); }, 20000, 'X 貼文'), 'X 的貼文存進 RoleStage');
  ok(!(await rs.content()).includes('限時優惠'), '廣告沒有存');
  await xp.goto(TX + '?view=legacy');
  ok(await until(async () => { await rs.goto(RS + '/platforms/x?who=all'); return (await rs.content()).includes('舊版畫面的貼文'); }, 20000, '舊版'), '舊版 X 的結構也讀得到');
  await rs.screenshot({ path: out + '13-x-posts.png', fullPage: true });
  await xp.goto(TX + '?view=feed');
  await xp.waitForSelector('#rs-relay-panel');
  await rs.goto(RS + '/platforms/x?tab=compose');
  await Promise.all([rs.waitForLoadState(), rs.click('form[action*="handler=writenow"] button')]);
  const xDraft = (await rs.inputValue('form[action*="handler=post"] textarea[name=text]')).trim();
  ok(xDraft.length > 0 && xDraft.length <= 140, 'X 的草稿不超過 140 字（' + xDraft.length + '）');
  ok(await until(async () => (await xp.locator('#rs-relay-panel [data-approve]').count()) > 0, 15000, 'X 草稿'), 'X 面板出現草稿');
  await xp.click('#rs-relay-panel [data-approve]');
  ok(await until(async () => (await xp.evaluate(() => window.fakeXPosted || [])).length > 0, 30000, 'X 發佈'), '擴充功能在 X 的發文框送出');
  ok(await until(async () => { await rs.goto(RS + '/platforms/x?tab=compose'); return (await rs.content()).includes('已送出'); }, 15000, 'X 已送出'), 'RoleStage 記成「已送出」');
  await ctx.close();
})().catch(e => { console.error(e); process.exit(1); });
