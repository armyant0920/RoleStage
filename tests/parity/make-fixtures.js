// 用成品（claude.ai「多角色模擬」）自己的提示組裝函式，對固定的情境產生提示，
// 寫成 RoleStage 測試的對照資料：C# 移植的 PromptBuilder 對同樣的情境必須產生一字不差的提示。
//
//   node tests/parity/make-fixtures.js <成品的 index.html> tests/RoleStage.Server.Tests/Fixtures/parity.json
//
// 只讀成品的檔案，不修改它。情境全部是虛構的內容。
'use strict';
const fs = require('fs');
const vm = require('vm');
const [src, out] = process.argv.slice(2);
if (!src || !out) { console.error('用法：node make-fixtures.js <index.html> <輸出.json>'); process.exit(1); }
const html = fs.readFileSync(src, 'utf8');
const version = (html.match(/name="app-version" content="([^"]+)"/) || [])[1] || '?';

function grab(n) {
  let i = html.search(new RegExp('(async )?function ' + n + '\\('));
  if (i >= 0) {
    let j = i, d = 0, st = false;
    for (; j < html.length; j++) { const c = html[j]; if (c === '{') { d++; st = true } else if (c === '}') { d--; if (st && d === 0) { j++; break } } }
    return html.slice(i, j);
  }
  i = html.search(new RegExp('const ' + n + '\\s*='));
  if (i < 0) throw new Error('成品裡找不到 ' + n);
  return html.slice(i, html.indexOf('\n', i)).replace(/^const /, 'var ');
}
const names = ['buildPrompt', 'privLines', 'seenRetracted', 'sceneLines', 'docsBlock', 'transcript', 'lineOf', 'ownThoughts', 'floorLines',
  'ownRepeats', 'turnsBy', 'streakOf', 'lastSelf', 'visDocs', 'clipDoc', 'imgTag', 'imgRef', 'timeLeft', 'humanLabels', 'hostLabel', 'ownerLabel',
  'ownerPresent', 'isHumanMsg', 'lastHumanMsg', 'toAllMsg', 'spokeSince', 'EACH_RE', 'judgePrompt', 'isHostRef',
  'memPrompt', 'condensePrompt', 'repPrompt', 'convPrompt', 'clip', 'mergePrompt', 'collectAtt', 'uniq'];
const code = names.map(grab).join('\n');

async function run(sc) {
  const NOW = sc.now;
  const roles = sc.roles.map(r => ({ id: String(r.id), name: r.name, aliases: r.aliases || [], persona: r.persona || '', skills: r.skills || '', memory: r.memory || '', style: r.style || '', color: '#000', tier: 'default' }));
  const room = {
    id: 'room', name: sc.name, topic: sc.topic || '', hostName: sc.human ? sc.human.name : '', hostAs: sc.human ? sc.human.identity || '' : '',
    roleIds: roles.map(r => r.id), muted: sc.roles.filter(r => r.muted).map(r => String(r.id)),
    briefs: Object.fromEntries(sc.roles.filter(r => r.brief).map(r => [String(r.id), r.brief])),
    whispers: Object.fromEntries(sc.roles.filter(r => r.whispers).map(r => [String(r.id), r.whispers])),
    docs: (sc.docs || []).map(d => ({ title: d.title, text: d.text, imgs: (d.imgs || []).map(String), all: d.all, vis: (d.vis || []).map(String) })),
    messages: sc.messages.map((m, i) => ({
      id: 'm' + i, t: m.t,
      who: m.kind === 'human' ? 'user' : m.kind === 'role' ? String(m.roleId) : 'sys',
      ...(m.kind === 'narr' ? { narr: true } : {}), ...(m.kind === 'sys' ? { hostOnly: true } : {}),
      ...(m.kind === 'role' ? { name: roles.find(r => r.id === String(m.roleId)).name } : {}),
      text: m.text, ...(m.imgs ? { imgs: m.imgs.map(String) } : {}), ...(m.retracted ? { retracted: { seen: (m.seen || []).map(String) } } : {}),
    })),
    thoughts: (sc.thoughts || []).map(t => ({ roleId: String(t.roleId), text: t.text, name: roles.find(r => r.id === String(t.roleId)).name })),
    selfChecks: Object.fromEntries(Object.entries((sc.selfChecks || []).reduce((a, x) => { (a[x.roleId] = a[x.roleId] || []).push({ p: x.p, view: x.view, need: x.need || '' }); return a }, {})).map(([k, v]) => [String(k), v])),
    recap: sc.recap ? { text: sc.recap, upto: 0 } : null,
    thoughtsOn: sc.thoughtsOn !== false, spectate: !!sc.spectate, limitMin: sc.limitMinutes || 0, startedAt: sc.startedAt || null,
    goal: sc.goal || '', goalState: sc.prevHandled ? { handled: sc.prevHandled } : null, status: 'open',
  };
  const ctx = { S: { roles, hands: { room: (sc.hands || []).map(id => ({ roleId: String(id) })) } }, Date: class extends Date { static now() { return NOW } } };
  ctx.getRole = id => roles.find(r => r.id === id);
  // 圖片：成品的 collectAtt 依送圖上限挑出隨附的圖片（這裡只要編號，不需要真的圖）
  const allImgs = [...room.messages.flatMap(m => m.imgs || []), ...room.docs.flatMap(d => d.imgs || [])];
  ctx.S.imgs = new Map(allImgs.map(id => [id, { blob: 'blob' + id }]));
  ctx.imgMax = () => sc.imgMax || 0;
  ctx.loadImg = async () => { };
  vm.createContext(ctx);
  vm.runInContext(code, ctx);
  const prompts = {};
  const atts = {};
  for (const r of roles) atts[r.id] = await ctx.collectAtt(room, r.id);
  for (const r of roles) {
    prompts[r.id] = ctx.buildPrompt(room, r, false, atts[r.id]);
    prompts[r.id + ':nudge'] = ctx.buildPrompt(room, r, true, atts[r.id]);
    prompts[r.id + ':att'] = atts[r.id].ids.join(',');
  }
  if (room.goal) prompts.judge = ctx.judgePrompt(room);
  // 散會記憶、整理記憶、觀察報告
  for (const r of roles) prompts[r.id + ':mem'] = ctx.memPrompt(room, r);
  const r0 = roles[0], r1 = roles[1];
  prompts[r0.id + ':condense'] = ctx.condensePrompt(r0, (r0.memory ? r0.memory + '\n' : '') + '【2026/12/20 ' + room.name + '】這次會議的重點。');
  prompts[r0.id + ':rep:host:'] = ctx.repPrompt(room, r0, 'host', '', atts[r0.id]);
  if (r1) {
    prompts[r1.id + ':rep:all:他被質疑時的反應'] = ctx.repPrompt(room, r1, 'all', '他被質疑時的反應', atts[r1.id]);
    prompts[r0.id + ':rep:role:' + r1.id + ':適不適合這個團隊'] = ctx.repPrompt(room, r0, r1.id, '適不適合這個團隊', atts[r0.id]);
  }
  return prompts;
}

const T0 = Date.UTC(2026, 11, 20, 1, 0, 0);
const min = n => T0 + n * 60000;
const scenarios = [
  {
    key: 'empty',
    name: '週會', topic: '', now: min(0),
    human: { name: '小林', identity: '' },
    roles: [{ id: 1, name: '阿哲' }, { id: 2, name: '美玲', persona: '財務', style: '' }],
    messages: [],
  },
  {
    key: 'full',
    name: '採購會議', now: min(95),
    topic: '討論下季的伺服器採購。預算有限，要決定先買哪一批。',
    human: { name: '王經理', identity: '部門主管，最後拍板的人' },
    roles: [
      { id: 1, name: '阿哲', aliases: ['Jerry'], persona: '後端工程師，十年經驗，對未經壓測就上線很反感', skills: '效能調校、容量規劃', memory: '上次採購被砍預算，耿耿於懷', style: '講話很衝，常說「pls」，愛用 😅', brief: '想辦法讓主管同意先買資料庫主機。至少要拿到一個明確的承諾。' },
      { id: 2, name: '美玲', aliases: [], persona: '財務，保守，重視折舊與現金流', skills: '成本分析', memory: '', style: '說話客氣但堅持', brief: '', whispers: ['問他壓測數字', '提醒預算上限'] },
      { id: 3, name: '大偉', persona: '資安', skills: '弱點管理', style: '話少', muted: true },
    ],
    docs: [
      { title: '報價單', text: '資料庫主機 120 萬；應用伺服器 80 萬', all: true },
      { title: '內部評估', text: '舊資料庫主機明年三月保固到期，屆時故障風險明顯升高。', all: false, vis: [1] },
    ],
    messages: [
      { kind: 'narr', text: '會議室裡，大家剛坐下。', t: min(0) },
      { kind: 'human', text: '我們今天要決定先買哪一批，大家都說一下看法', t: min(1) },
      { kind: 'role', roleId: 1, text: '資料庫主機一定要先買 pls 😅', t: min(2) },
      { kind: 'role', roleId: 2, text: '先看現金流，這季不太寬裕。', t: min(3) },
      { kind: 'role', roleId: 1, text: '現金流再緊也要買 pls 😅 不然出事更貴', t: min(4) },
      { kind: 'sys', text: '這一輪大家都選擇沉默，等王經理發言。', t: min(5) },
      { kind: 'human', text: '阿哲你說的風險有數據嗎', t: min(6) },
      { kind: 'role', roleId: 1, text: '有啊 pls 😅 我上週才整理過', t: min(7) },
      { kind: 'human', text: '那個數字我記錯了，我收回', t: min(8), retracted: true, seen: [1] },
      { kind: 'role', roleId: 1, text: '經理你看一下報表 pls 😅', t: min(9) },
      { kind: 'human', text: '好', t: min(10) },
      { kind: 'role', roleId: 1, text: '所以結論是先買資料庫吧 pls 😅', t: min(11) },
      { kind: 'human', text: '我再想想', t: min(50) },
    ],
    thoughts: [
      { roleId: 1, text: '美玲每次都拿現金流擋，我得換個說法。' },
      { roleId: 2, text: '阿哲太急了，我要撐住預算的底線。' },
      { roleId: 1, text: '經理好像有點被說動了。' },
    ],
    selfChecks: [{ roleId: 1, p: 40, view: '主管有興趣但還沒承諾', need: '明確的同意' }],
    recap: '- 王經理請大家說看法\n- 阿哲主張先買資料庫主機',
    hands: [2],
    limitMinutes: 120, startedAt: min(0),
    goal: '1. 決定先買哪一批\n2. 阿哲拿到主管的明確承諾',
    prevHandled: ['大家都表達了看法'],
  },
  {
    key: 'toall',
    name: '午餐', topic: '決定午餐吃什麼', now: min(3),
    human: { name: '小林', identity: '' },
    roles: [{ id: 1, name: '阿哲' }, { id: 2, name: '美玲' }],
    messages: [
      { kind: 'human', text: '每個人都說一下想吃什麼', t: min(1) },
      { kind: 'role', roleId: 2, text: '我想吃麵', t: min(2) },
    ],
    thoughtsOn: false,
  },
  {
    key: 'nohuman',
    name: '空房間', topic: '測試', now: min(0),
    roles: [{ id: 1, name: '阿哲', brief: '觀察大家' }],
    messages: [{ kind: 'narr', text: '天色漸暗。', t: min(0) }],
    goal: '有人提到天色',
  },
  {
    // 主持方旁觀（不在場）：角色之間自己對話，提示不列真人，多問 wrapUp
    key: 'spectate', spectate: true,
    name: '茶水間', topic: '兩個同事在茶水間聊上週的專案延期', now: min(40),
    human: { name: '旁觀的主持人', identity: '不該出現在提示裡' },
    roles: [{ id: 1, name: '阿哲', persona: '工程師', brief: '想打聽延期的真正原因' }, { id: 2, name: '美玲', persona: '專案經理' }],
    messages: [
      { kind: 'narr', text: '咖啡機剛煮好一壺。', t: min(0) },
      { kind: 'role', roleId: 1, text: '上週那個延期到底怎麼回事？', t: min(1) },
      { kind: 'role', roleId: 2, text: '說來話長。', t: min(2) },
    ],
    limitMinutes: 30, startedAt: min(0),
    goal: '阿哲知道延期的原因',
  },
  {
    // 附圖：資料附圖（只有阿哲看得到的那份）與真人訊息附圖；送圖上限 6 張
    key: 'images', imgMax: 6,
    name: '設計審查', topic: '看新版登入頁的設計稿', now: min(5),
    human: { name: '小林', identity: '設計師' },
    roles: [{ id: 1, name: '阿哲' }, { id: 2, name: '美玲' }],
    docs: [
      { title: '設計稿', text: '第一版', all: true, imgs: [21, 22] },
      { title: '內部截圖', text: '', all: false, vis: [1], imgs: [23] },
    ],
    messages: [
      { kind: 'human', text: '大家看一下這兩張', t: min(1), imgs: [11, 12] },
      { kind: 'role', roleId: 1, text: '按鈕太小', t: min(2) },
      { kind: 'human', text: '還有這張', t: min(3), imgs: [13, 14, 15] },
    ],
  },
];

// 從對話紀錄建立角色：分析對話與整合角色的提示（虛構內容）
function extras() {
  const ctx = { S: { roles: [] }, today: () => '2026/12/20' };
  vm.createContext(ctx);
  vm.runInContext(code, ctx);
  const short = '小林：三週後上線沒問題\n美玲：那是日期還是願望？我要能跟上面交代的日子\n小林：好啦我再確認';
  const long = Array.from({ length: 1200 }, (_, i) => '阿哲：第 ' + i + ' 句，我覺得這個排程太趕了。').join('\n');
  const role = { name: '美玲', persona: '專案經理，保守', skills: '排程', style: '先問數字', memory: '【2026/12/1 週會】阿哲又在拖。' };
  const srcs = [{ persona: '重視交代', skills: '', style: '代表性原話：「那是日期還是願望？」', memory: '小林的日期不可信。' }];
  return {
    conv: [short, long].map(text => ({ text, expected: ctx.convPrompt(text) })),
    merge: [false, true].map(pk => ({
      name: role.name, role, srcs, lines: pk ? [] : ['那是日期還是願望？我要能跟上面交代的日子'], roomName: '上線討論', pk,
      expected: ctx.mergePrompt(role, srcs, pk ? [] : ['那是日期還是願望？我要能跟上面交代的日子'], { roomName: '上線討論' }, pk),
    })),
  };
}

(async () => {
const result = { generatedFrom: 'claudeartifactrepo apps/multi-role-chat v' + version, scenarios: [], extras: extras() };
for (const sc of scenarios) result.scenarios.push({ ...sc, expected: await run(sc) });
fs.writeFileSync(out, JSON.stringify(result, null, 1));
console.log('寫入 ' + out + '：' + scenarios.length + ' 個情境，成品版本 ' + version);

})();
