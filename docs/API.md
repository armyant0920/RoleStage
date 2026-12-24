# RoleStage API

給 ChatNow 等用戶端呼叫的 REST API。執行中的伺服器在 `/openapi` 有可以直接試打的文件（Swagger），欄位說明以那裡為準；這份文件說明整體用法與規則。

## 驗證

- 每個用戶端一把金鑰，在管理頁「用戶端」建立。金鑰只在建立或重新產生時顯示一次。
- 每個請求帶 `Authorization: Bearer rsk_…`。
- 用戶端**只看得到、只能操作自己建立的場次**。管理頁建立的試聊不屬於任何用戶端，用戶端看不到。
- 「給主持權限」的金鑰才能呼叫 `/api/stages/{id}/host/...`（主持人 API）。ChatNow 這類一般用戶端不需要主持權限：主持人改用主持連結到 RoleStage 的主持頁操作，私密內容不經過用戶端。

## 錯誤格式

錯誤一律是 `application/problem+json`，帶機器可判斷的 `code`：

```json
{ "title": "找不到這場對話", "status": 404, "code": "stage_not_found" }
```

| 狀態 | code（舉例） | 意思 |
|---|---|---|
| 400 | `validation_failed`（附 `errors`）、`unknown_action`、`no_goal` | 輸入不正確 |
| 401 | `unauthorized` | 沒帶金鑰、金鑰錯誤或已停用 |
| 403 | `host_access_required` | 這把金鑰沒有主持權限 |
| 404 | `stage_not_found`、`role_not_found`、`message_not_found`、`human_not_found` | 找不到，或不是這個用戶端的 |
| 409 | `stage_exists`、`stage_ended`、`busy` | 狀態衝突 |
| 500 | `internal_error` | 伺服器錯誤（原因只記在伺服器記錄檔） |
| 503 | `setup_required` | 伺服器還沒完成初次設定 |

時間一律是 UTC（ISO 8601，結尾 `Z`）。列舉值用字串（例如 `"Open"`、`"Human"`）。

## 典型流程

```
GET  /api/roles                              有哪些角色可以加入
POST /api/stages                             建立一場對話（201）
POST /api/stages/{id}/messages               真人說話（202）
GET  /api/stages/{id}/messages?after=N&wait=25   取得角色的發言（長輪詢）
```

1. 建立場次時指定角色與真人。`externalRef` 是用戶端那邊的編號（例如 ChatNow 的對話編號），同一個用戶端內不能重複，之後可用 `GET /api/stages?externalRef=…` 找回來。
2. 真人每說一句就 `POST messages`。RoleStage 在背景決定哪些角色要開口，**這個呼叫不會等角色回覆**。
3. 用 `GET messages` 取角色的發言：`after` 帶上次回應的 `last`，`wait` 最多 30 秒。沒有新訊息時，伺服器會等到有新的公開訊息或逾時才回應。

## 用戶端 API

### 角色

| 方法 | 路徑 | 說明 |
|---|---|---|
| GET | `/api/roles` | 角色庫裡的角色：`id`、`key`、`name`、`aliases`、`color`。**拿不到**人格、記憶、技能、發言習慣，也拿不到管理頁的標籤。 |

### 場次

| 方法 | 路徑 | 說明 |
|---|---|---|
| POST | `/api/stages` | 建立。回 201 與場次內容。 |
| GET | `/api/stages?externalRef=` | 這個用戶端的場次（最新的 200 場）。 |
| GET | `/api/stages/{id}` | 一場的內容與目前活動。 |
| PATCH | `/api/stages/{id}` | 修改名稱、場景、續聊上限、安靜秒數、主持人、狀態（`Open`／`Ended`）。只傳要改的欄位。 |
| DELETE | `/api/stages/{id}` | 刪除。訊息、內心獨白、自評、私下交代、資料與送出紀錄**一起刪除**，無法復原。 |
| POST | `/api/stages/{id}/roles` | 加入角色：`{ "roleId": 3 }`。 |
| DELETE | `/api/stages/{id}/roles/{roleId}` | 移出角色。 |
| PUT | `/api/stages/{id}/humans/{externalId}` | 新增或修改真人：`name`、`identity`、`present`。 |
| POST | `/api/stages/{id}/host-link` | 主持連結（10 分鐘內有效），見下方。 |

建立場次的內容：

```json
{
  "name": "週會",
  "topic": "討論下週的上線日期",
  "externalRef": "chatnow-conv-42",
  "roleIds": [1, 2],
  "humans": [ { "externalId": "u1", "name": "小林", "identity": "專案負責人" } ],
  "hostExternalId": "u1",
  "maxTurns": 8,
  "quietSeconds": 3,
  "pacing": "Fast"
}
```

- `topic`、真人的 `identity` 所有角色都看得到。
- `maxTurns`（1–40）：真人沒說話時，角色之間最多自動續聊幾輪。
- `quietSeconds`（0–60）：真人停下來幾秒後角色才接話。
- `pacing`：角色送出發言的速度。`Fast`（快速，預設：一則接一則，中間短暫停頓）、`Human`（真人速度：依字數模擬打字，每秒約 5 字，第一則扣掉模型思考的時間；接在 ChatNow 的場次預設是這個）、`Instant`（立即：一次全部送出）。`PATCH` 也可以改。

回應裡的 `activity` 是這場目前的狀態：`busy`（正在輪流發言）、`paused`、`waitingHuman`（角色在等真人回答）、`thinking`（正在想的角色編號）、`judging`（正在判定目標）。可以拿來顯示「正在輸入」。

### 訊息

| 方法 | 路徑 | 說明 |
|---|---|---|
| POST | `/api/stages/{id}/messages` | 真人說話。新訊息回 **202**；同一個 `externalId` 重複送出回 **200**，只記一次。 |
| GET | `/api/stages/{id}/messages?after=&wait=&limit=` | 公開訊息，由舊到新。 |
| POST | `/api/stages/{id}/messages/{externalId}/retract` | 收回一則真人訊息（以用戶端的訊息編號指定）。回 204。 |
| POST | `/api/stages/{id}/images` | 上傳附圖：`{ "data": "data:image/jpeg;base64,…" }`，回 201 與 `{ "id": 12 }`。JPEG、PNG、WebP、GIF，3 MB 以內，建議先縮到 1280 像素以內。 |
| GET | `/api/stages/{id}/images/{imageId}` | 取得公開訊息的附圖。資料的附圖是私密內容，拿不到。 |
| POST | `/api/stages/{id}/typing` | 真人正在輸入：角色先等一下再開口（4.5 秒內有效，持續輸入時每兩秒送一次）。回 204。 |

```json
POST /api/stages/5/messages
{ "human": { "externalId": "u1", "name": "小林" }, "text": "大家覺得下週能上線嗎？", "externalId": "chatnow-msg-1001" }
```

- 第一次出現的真人會自動加入這場。
- 附圖：先 `POST images` 上傳，把拿到的編號放進 `imageIds`（最多 8 張）；有附圖時 `text` 可以是空的。
  角色只有在 AI 來源標示「模型看得懂圖片」時才會收到圖。
- `externalId` 是用戶端那邊的訊息編號：Webhook 重送時不會重複，收回時用它指定。

`GET messages` 的回應：

```json
{
  "items": [
    { "seq": 2, "kind": "Role", "speaker": { "type": "role", "roleId": 1, "name": "阿哲" },
      "text": "下週有點趕。", "retracted": false, "createdAt": "2026-12-20T06:48:54.0496007Z" }
  ],
  "last": 2,
  "activity": { "busy": true, "paused": false, "waitingHuman": false, "thinking": [2], "judging": false }
}
```

- `kind`：`Human`、`Role`、`Narration`（旁白）。只給主持人看的系統訊息不會出現。
- `imageIds`：附圖編號，用 `GET images/{imageId}` 取得。
- `last`：下次呼叫帶 `after=last`。
- 收回的訊息 `retracted` 為 `true`、`text` 是空字串（原文不再對外提供）。

### 主持連結

```json
POST /api/stages/5/host-link
{ "hostExternalId": "u1" }
→ { "url": "http://伺服器/host-enter?t=…", "expiresAt": "2026-12-20T06:58:54Z" }
```

把 `url` 給主持人用瀏覽器打開，就會進到 RoleStage 這一場的主持頁：寫私下交代、看內心獨白與自評、設目標、看送出紀錄。連結 10 分鐘內有效，只能進這一場，進不了管理頁。

## ChatNow 接頭

ChatNow 以自己的用戶端金鑰呼叫（不需要主持權限）。完整的規格與流程見 `docs/DESIGN.md` 4.5。

| 方法 | 路徑 | 說明 |
|---|---|---|
| PUT | `/api/chatnow/connection` | `{ "chatNowUrl": "http://chatnow.example" }`：記下 ChatNow 的網址。回應 `{ chatNowUrl, webhookUrl }`，`webhookUrl` 要設給每個角色機器人。 |
| GET | `/api/chatnow/role-bots` | 已登記的角色機器人：`[{ roleId, botUserId }]`。 |
| PUT | `/api/chatnow/role-bots/{roleId}` | `{ "botUserId": 7, "token": "cnb_…", "webhookSecret": "whsec_…" }`：登記或更新。權杖與密鑰加密存放，之後不會再回傳。 |
| GET | `/api/chatnow/conversations/{conversationId}` | 這個群組綁定的場次：`{ stageId, name, status, roles: [{ roleId, name, color, botUserId }] }`；還沒有回 404。 |
| POST | `/api/chatnow/conversations/{conversationId}/roles` | `{ "roleId": 3, "conversationName": "專案群組", "host": { "userId": 12, "name": "小林" } }`：角色加入群組。要先登記機器人，並先把機器人加進群組；這個群組還沒有場次就建立並綁定，主持人是 `host`。角色沒有機器人回 409 `role_bot_missing`。 |
| DELETE | `/api/chatnow/conversations/{conversationId}/roles/{roleId}` | 角色離開這場（ChatNow 把機器人移出群組時，RoleStage 也會從 Webhook 得知）。回 204。 |
| POST | `/api/chatnow/conversations/{conversationId}/host-link` | `{ "userId": 12, "name": "小林" }`：這個人成為主持人，回傳主持連結（同上方「主持連結」）。 |
| POST | `/api/chatnow/webhook/{clientId}` | 角色機器人的 Webhook。不帶金鑰：以機器人的 Webhook 密鑰驗證 `X-ChatNow-Signature`，時間戳記超過五分鐘拒絕（401）。 |

- 群組裡的訊息會從每個角色機器人各送來一次，RoleStage 以 ChatNow 的訊息編號去重；角色機器人自己的發言略過。
- 角色的發言由該角色的機器人送回群組（`clientMessageId` 為 `rs-{場次}-{序號}`），旁白以「【旁白】」開頭由第一個角色的機器人送出；發言裡的「@名字」會變成 ChatNow 的提及。
- 送不出去時（例如機器人已被移出群組），主持頁會出現系統訊息說明原因。
- RoleStage 啟動時與每三分鐘用 `GET /api/conversations/{id}/messages?after=` 補齊錯過的訊息。
- **自動開場**：角色帳號所在、但還沒有場次的對話送來事件時（被當成一般使用者邀進群組、有人私訊他），RoleStage 用機器人的權杖讀
  `GET /api/conversations/{id}` 與成員名單，自動開一場並綁定：群組的主持人是群組擁有者，私訊的主持人是對方（場次名稱「私訊：對方」）。
  之後角色的進出以群組成員為準：角色帳號被加進群組就加入這場，被移出就離開。
- **在線與回覆時段**：每分鐘（`Engine:PresenceSeconds`）以 `PUT /api/me/presence` 替回覆時段內的角色回報在線，時段結束時回報離線；
  RoleStage 停了，ChatNow 會在 3 分鐘後自動當成離線。角色的回覆時段在角色編輯頁設定，時區是 `Engine:TimeZone`（預設 `Asia/Taipei`）。

## 代答（瀏覽器擴充功能）

Team+ 代答的擴充功能以自己的用戶端金鑰呼叫。每個用戶端金鑰是一個使用者（一套分身與規則），規則在 RoleStage 的「代答」頁設定。

| 方法 | 路徑 | 說明 |
|---|---|---|
| POST | `/api/relay/snapshot` | `{ platform, me, agent, chats: [{ key, name, isGroup, preview, time, unread }] }`：對話列表。回應 `{ read: [key…], paused, hasPersona, modes: { key: mode }, agentVersion, activity: { key: 說明 }, suggestions }`：要打開讀完整訊息的對話（處理方式是只讀不回、寫草稿或自動送出，且列表上有變動或還沒讀過）、是否選好分身、每個對話的處理方式、目前的擴充功能版本、會讀的對話現在的狀況（還沒讀過、等新訊息、分身正在寫、有回覆等確認、規則設定不回的原因、分身這次判斷不用回）、等待確認的學習建議數。 |
| POST | `/api/relay/mode` | `{ platform, key, mode }`：設定一個對話的處理方式（`Ignore` 忽略、`Record` 不代答、`ReadOnly` 只讀不回、`Draft` 寫草稿、`Auto` 自動送出；面板用）。對話要先出現在列表上，否則 404。 |
| POST | `/api/relay/messages` | `{ platform, key, name, isGroup, preview, time, messages: [{ date, time, sender, text, mine, image?, quote? }] }`：打開的對話裡看得到的訊息（由舊到新）。`image` 是相片（`data:image/…;base64`，3 MB 以內，附在訊息上）；`quote` 是回覆時引用的那一則，加在內容前面；兩者都不影響辨認。平台沒有訊息編號，以日期、時間、傳送者與內容辨認，重送不會重複；第一次讀到的只當背景（回應 `history: true`）；`mine` 的訊息對到我們送出的那則，或記成分身說過的。 |
| GET | `/api/relay/outbox` | `{ paused, send: [{ id, key, name, text, sendAfter }], drafts: [{ id, conversationId, key, name, text, createdAt, note }] }`。`sendAfter` 之後送出。自動回覆在這裡把關：草稿模式、暫停、超過每小時上限、超過 10 分鐘沒送的改成草稿。 |
| POST | `/api/relay/outbox/{id}/ack` | `{ ok, error }`：送出的結果；失敗的原因會出現在主持頁。 |
| POST | `/api/relay/outbox/{id}/hold` | 倒數中取消自動送出（改成草稿）。 |
| POST | `/api/relay/drafts/{id}/approve` | `{ text }`：核准草稿（可以改內容）。 |
| POST | `/api/relay/drafts/{id}/reject` | 不要這則草稿（刪掉，分身之後不會當成自己說過）。 |

## 主持人 API

路徑都在 `/api/stages/{id}/host` 下。需要有主持權限的金鑰，或主持頁的登入（Cookie；POST／PUT／DELETE 要帶 `X-RoleStage: 1` 標頭）。這些 API 會回傳私密內容，**不要給一般用戶端主持權限**。

| 方法 | 路徑 | 說明 |
|---|---|---|
| GET | `/host?afterSeq=` | 主持人看到的全部內容：場次、目標、前情提要、角色（含私下交代）、資料、所有訊息（含系統訊息）、內心獨白、自評。 |
| GET | `/host/rounds/{roundId}` | 某一輪每個角色的送出紀錄：結果、洩漏檢查、錯誤。 |
| PUT | `/host/roles/{roleId}` | 私下交代（`brief`）、靜音（`muted`）。 |
| PUT | `/host/settings` | 名稱、場景、續聊上限、安靜秒數、目標（`goal`、`goalAuto`）、內心獨白開關（`thoughtsOn`）、限時（`limitMinutes`）、AI 來源（`aiProviderId` 或 `useDefaultProvider`）。 |
| POST | `/host/roles` | 加入角色。 |
| DELETE | `/host/roles/{roleId}` | 移出角色。 |
| PUT | `/host/humans/{externalId}` | 修改真人的名稱、身分、是否在場。 |
| PUT | `/host/documents` | 整批取代資料（最多 12 份）：`title`、`text`、`visibleToAll`、`visibleRoleIds`。 |
| POST | `/host/narrate` | 旁白：`{ "text": "…" }`，公開，不屬於任何人。 |
| POST | `/host/puppet` | 代替角色發言：`{ "roleId": 1, "text": "…" }`，其他人看不出是代打。 |
| POST | `/host/as-human` | 以真人發言（試聊用），內容和用戶端的 `POST messages` 相同。 |
| POST | `/host/messages/{seq}/retract` | 收回一則訊息（以 `seq` 指定）。 |
| POST | `/host/control` | `{ "action": "…" }`：`pause`、`resume`、`nudge`（點名，帶 `roleId`）、`checkGoal`、`end`、`reopen`。 |
| POST | `/host/typing` | 主持人正在輸入。 |
| POST | `/host/images` | 上傳附圖（訊息或資料用），回 `{ "id": … }`。 |
| GET | `/host/images/{imageId}` | 這一場的附圖（含資料的附圖）。 |
| POST | `/host/memories/drafts` | 散會：請角色以第一人稱寫記憶草稿（`roleIds` 不傳就是全部）。每個角色一次 AI 呼叫。 |
| POST | `/host/memories` | 把記憶寫進角色：`{ "items": [{ "roleId": 1, "text": "…" }] }`。寫入前自動存一版；超過 700 字的會請 AI 整理。 |
| GET | `/host/reports` | 這場已存的觀察報告（每場最多 30 份）。 |
| POST | `/host/reports` | 請角色寫觀察報告：`{ "roleIds": [1,2], "subject": "all", "focus": "…" }`。`subject`：`all`、`host`（唯一的真人）、`human:{externalId}`、`role:{id}`。 |
| GET | `/host/reports/markdown?ids=` | 觀察報告的 Markdown 檔。 |
| DELETE | `/host/reports/{reportId}` | 刪除一份報告。 |
| GET | `/host/export/markdown?sys=&thoughts=&briefs=&docs=&reports=&retracted=` | 匯出對話（Markdown）。預設只有公開內容與觀察報告；其他是只有主持人看得到的內容。 |
| GET | `/host/export/backup` | 這一場的完整備份（`multi-role-chat` v1，和成品互通，含角色庫與附圖）。 |
| POST | `/host/clone` | 另存成新場次：`{ "name": "…" }`，帶設定不帶對話。 |
| GET | `/host/invites` | 這一場的邀請連結。 |
| POST | `/host/invites` | 產生邀請連結：`{ "kind": "Participant" }` 或 `{ "kind": "Observer", "roleId": 1 }`，可帶 `name`。回 `{ "invite": …, "url": "…" }`，連結只在這時候拿得到。 |
| DELETE | `/host/invites/{inviteId}` | 撤銷邀請，立刻失效。 |

## 邀請連結

主持人產生的連結（`/join?t=…`）讓別人不用帳號就能加入一場：

- **參與者**：填稱呼後以真人身分發言，只看得到公開對話；可以附圖、收回自己的訊息。
- **觀察員**：代表一個角色，看得到他的設定、私下交代、看得到的資料與內心獨白；可以耳語（只影響下一次發言，或寫進私下交代之後都記得）。

他們用的是 `/chat/{id}` 頁面與 `/api/stages/{id}/guest`（登入 Cookie，不在 `/openapi` 列出），伺服器只回傳那個人可以看到的內容。

## 其他

- `GET /health`（不需金鑰）：`{"status":"ok"}`；資料庫連不上時是 `database_unavailable`，還沒設定時是 `setup_required`。
- 只支援單一伺服器執行個體（訊息編號與長輪詢的通知在記憶體中）。
- 伺服器重新啟動後，暫停、續聊輪數等執行期狀態會歸零；資料庫內容不受影響。
