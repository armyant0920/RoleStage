// RoleStage：Team+ 網頁版的轉接程式。讀對話列表、打開的對話與訊息，把文字打進輸入框送出。
// 由背景在 Team+ 的網址上和 content.js 一起放進頁面；content.js 找到 ready() 為真的轉接程式就用它。
// Team+ 的訊息沒有編號，RoleStage 以「日期、時間、傳送者、內容」辨認同一則。
(function () {
  'use strict';
  const MAX_MESSAGES = 40;
  const sleep = ms => new Promise(r => setTimeout(r, ms));
  const norm = s => (s || '').replace(/\s+/g, ' ').trim();


  /** 元素的文字（<br> 當換行）。 */
  function textOf(el) {
    if (!el) return '';
    const c = el.cloneNode(true);
    c.querySelectorAll('br').forEach(br => br.replaceWith('\n'));
    c.querySelectorAll('.urlPreivewListViewPane, .urlPreviewListViewPane, script, style').forEach(x => x.remove());
    return c.textContent.replace(/\u00a0/g, ' ').split('\n').map(l => l.trim()).join('\n').trim();
  }

  const TP = {
    ready() { return !!document.querySelector('#divPersonalLogMain'); },

    me() { const el = document.querySelector('#userInfo .userName'); return el ? el.textContent.trim() : ''; },

    /** 「即時交談」的對話列表。 */
    chats() {
      return [...document.querySelectorAll('#divPersonalLogMain .logSection.personalLogSection[data-key]')]
        .filter(el => el.dataset.key && el.dataset.key !== 'superHub')
        .map(el => {
          const txts = el.querySelectorAll('.chatName .chatShowName .txt');
          const name = txts[0] ? txts[0].textContent.trim() : '';
          const count = txts[1] ? txts[1].textContent.trim() : '';
          const key = el.dataset.key;
          const unreadEl = el.querySelector('.unreadCount');
          const unread = unreadEl && unreadEl.style.display !== 'none' ? parseInt(unreadEl.textContent, 10) || 0 : 0;
          return {
            key, name,
            // 群組的名字後面有人數，代號是 GUID；個人的代號是對方的使用者編號
            isGroup: /^\(\d+\)$/.test(count) || /^[0-9a-f]{8}-[0-9a-f]{4}-/i.test(key),
            preview: textOf(el.querySelector('.contentBox .content')),
            time: (el.querySelector('.sendTime') || {}).textContent || '',
            unread, el,
          };
        });
    },

    pane() { return document.querySelector('.chatMessagePart.showMessage'); },

    openName() {
      const p = TP.pane();
      const t = p && p.querySelector('.chatMsgHeader .chatMsgName .chatShowName .txt');
      return t ? t.textContent.trim() : '';
    },

    /** 目前打開的對話（以名字對到列表上唯一的一個）。 */
    openChat(chats) {
      const name = TP.openName();
      if (!name) return null;
      const same = chats.filter(c => c.name === name);
      return same.length === 1 ? same[0] : null;
    },

    /**
     * 訊息的傳送者（別人的訊息）。Team+ 別人的訊息是 .yourMsg，名字在 .chatMsgUserInfo .chatMsgUserName；
     * 找不到時（改版）退回找名字像 name 的元素或頭像的 title。
     */
    senderOf(part) {
      const exact = part.querySelector('.chatMsgUserInfo .chatMsgUserName, .chatMsgUserName');
      if (exact && exact.textContent.trim()) return exact.textContent.trim();
      const named = [...part.querySelectorAll('[class]')].find(e =>
        /(^|\s)\S*(name|Name)\S*(\s|$)/.test(e.className) && !e.closest('.chatMsgContent') && !e.closest('.chatInfo')
        && e.children.length === 0 && e.textContent.trim());
      if (named) return named.textContent.trim();
      const img = part.querySelector('img[title], img[alt]');
      const t = img && (img.getAttribute('title') || img.getAttribute('alt'));
      return t && t.trim() ? t.trim() : '';
    },

    /** 打開的對話裡看得到的訊息（由舊到新，最多 MAX_MESSAGES 則）。 */
    messages(chat) {
      const p = TP.pane();
      if (!p) return [];
      let date = '';
      let lastSender = '';
      const out = [];
      for (const part of p.querySelectorAll('.chatMsgList .chatMsgPart')) {
        if (part.closest('.chatMessageTypingView')) continue;
        if (part.classList.contains('systemMessage')) {
          // 日期分隔：有 date class，或內容像日期（2026-12-23、今天、昨天）；「以下為未讀訊息」等其他系統訊息略過
          const t = part.textContent.trim();
          if (part.classList.contains('date') || /^(\d{4}[-/]\d{1,2}[-/]\d{1,2}|今天|昨天)/.test(t)) date = t;
          continue;
        }
        const mine = !!part.querySelector('.myMsg');
        const horm = part.querySelector('.chatMsgContentHorm');
        const kinds = horm ? [...horm.classList].filter(c => c !== 'chatMsgContentHorm') : [];
        let text = '';
        let photo = '';
        const box = part.querySelector('.textTruncateBox');
        if (box) text = textOf(box);
        else if (kinds.includes('photo')) {
          text = '（傳送了相片）';
          const img = part.querySelector('.chatPhoto img, .chatMsgContent img');
          photo = img ? (img.currentSrc || img.src || '') : '';
        }
        else if (kinds.includes('file')) {
          const title = part.querySelector('.infomationBlock .title, .title');
          text = '（傳送了檔案' + (title ? '：' + title.textContent.trim() : '') + '）';
        } else if (kinds.some(k => /sticker/i.test(k))) {
          // 貼圖也是圖片：一樣送給看得懂圖的模型（表達的情緒常常只在貼圖裡）
          text = '（傳送了貼圖）';
          const img = part.querySelector('.chatMsgContentHorm .chatMsgContent img');
          photo = img ? (img.currentSrc || img.src || '') : '';
        }
        else text = horm ? (textOf(horm.querySelector('.chatMsgContent') || horm) || '（' + (kinds[0] || '訊息') + '）') : '';
        if (!text) continue;
        let sender = '';
        if (!mine) {
          sender = TP.senderOf(part) || (chat && !chat.isGroup ? chat.name : '') || lastSender;
          lastSender = sender;
        }
        const time = part.querySelector('.chatTime');
        // 「回覆」某一則：引用的那一則（誰：內容）
        const rb = part.querySelector('.replyMessageItemView .replyBlock');
        const quote = rb ? [textOf(rb.querySelector('.title') || rb), textOf(rb.querySelector('.content') || rb)].filter(Boolean).join('：') : '';
        const m = { date, time: time ? time.textContent.trim() : '', sender, text, mine };
        if (quote) m.quote = quote;
        if (photo) m.photo = photo;
        out.push(m);
      }
      return out.slice(-MAX_MESSAGES);
    },

    /** 打開對話（切到「交談紀錄」再點那一列），等標題換成它。 */
    async open(chat) {
      if (TP.openName() === chat.name) return true;
      const tab = document.querySelector('#chatLogTab a[href="#chatLog"]');
      if (tab && !tab.classList.contains('current')) { tab.click(); await sleep(300); }
      const el = document.querySelector('#divPersonalLogMain .logSection.personalLogSection[data-key="' + CSS.escape(chat.key) + '"]') || chat.el;
      el.click();
      for (let i = 0; i < 25; i++) {
        await sleep(200);
        if (TP.openName() === chat.name) { await sleep(500); return true; }
      }
      return false;
    },

    input() { const p = TP.pane(); return p && p.querySelector('.sendChatMsgBox .contentEditBox[contenteditable="true"]'); },

    countMine(text) {
      const want = norm(text);
      return TP.messages(null).filter(m => m.mine && norm(m.text) === want).length;
    },

    /** 把文字打進輸入框送出，等它出現在畫面上。 */
    async send(text) {
      const box = TP.input();
      if (!box) throw new Error('找不到輸入框');
      const before = TP.countMine(text);
      box.focus();
      document.execCommand('selectAll', false);
      document.execCommand('delete', false);
      text.split('\n').forEach((line, i) => {
        if (i > 0) document.execCommand('insertLineBreak', false);
        if (line) document.execCommand('insertText', false, line);
      });
      box.dispatchEvent(new Event('input', { bubbles: true }));
      box.dispatchEvent(new KeyboardEvent('keyup', { bubbles: true, key: 'a' }));
      await sleep(200);
      const appeared = async () => {
        for (let i = 0; i < 30; i++) { await sleep(200); if (TP.countMine(text) > before) return true; }
        return false;
      };
      const btn = TP.pane().querySelector('.sendChatMsgBtnBox');
      if (btn) btn.click();
      if (await appeared()) return;
      // 送出鈕沒反應：改按 Enter（輸入框已經清空的話不會重送）
      const enter = { bubbles: true, cancelable: true, key: 'Enter', code: 'Enter', keyCode: 13, which: 13 };
      box.focus();
      box.dispatchEvent(new KeyboardEvent('keydown', enter));
      box.dispatchEvent(new KeyboardEvent('keypress', enter));
      box.dispatchEvent(new KeyboardEvent('keyup', enter));
      if (await appeared()) return;
      throw new Error('送出後沒有在畫面上看到這則訊息');
    },
  };

  TP.id = 'teamplus';
  TP.name = 'Team+';

  /** 「複製畫面結構」要的元素：列表前幾個、打開的對話的標題、最後幾則訊息、輸入區。 */
  TP.structure = function () {
      const pick = [];
      const list = document.querySelector('#divPersonalLogMain');
      if (list) [...list.querySelectorAll('.logSection')].slice(0, 3).forEach(x => pick.push(x));
      const pane = TP.pane();
      if (pane) {
        const head = pane.querySelector('.chatMsgHeader');
        if (head) pick.push(head);
        [...pane.querySelectorAll('.chatMsgList .chatMsgPart')].slice(-8).forEach(x => pick.push(x));
        const input = pane.querySelector('.chatRoomBottomPane');
        if (input) pick.push(input);
      }
      return pick;
  };

  globalThis.RSAdapters = globalThis.RSAdapters || {};
  globalThis.RSAdapters.teamplus = TP;
})();
