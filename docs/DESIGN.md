# RoleStage 設計

狀態：**已確認**（2026-12-20）。第 9 節的三項建議擁有者都同意了；之後有變動直接改這份文件，並在 `decisions.md` 記下理由。

## 1. 定位

RoleStage 是一個獨立的伺服器，提供「多個 AI 角色在同一場對話中各自扮演、彼此隔離」的能力。
其他系統把對話送進來，RoleStage 決定哪個角色要開口、說什麼，再把結果送回去。

- **第一個用戶端是 ChatNow**：在 ChatNow 的群組加入 AI 角色，每個角色是一個獨立的機器人帳號。
- **本身就是完整的多角色模擬**（2026-12-20 擁有者驗收時改變，見第 12 節與 `decisions.md`）：可以直接在 RoleStage 的主持頁開會，
  功能比照成品 v1.1.0-beta.38；對外仍提供 API，ChatNow 等用戶端的聊天畫面在它們自己那邊。
- **前身**：claude.ai 成品「多角色模擬」（repo `armyant0920/claudeartifactrepo`，`apps/multi-role-chat`）。
  RoleStage 把它的會議引擎搬到伺服器、改寫成 C#；成品本身維持原樣，不受這個專案影響。

### 和成品版的主要差別

| | 成品版（claude.ai） | RoleStage |
|---|---|---|
| 會議引擎（組提示、輪流發言、目標、自評、前情提要） | 在主持人的瀏覽器分頁執行，分頁關掉就停 | 在伺服器背景執行，不需要任何人開著網頁 |
| 私密內容（角色設定、交代、內心獨白、自評） | 存在擁有者的資料庫空間，在瀏覽器組成提示 | 只存在 RoleStage 的資料庫，提示在伺服器組裝；用戶端從頭到尾拿不到 |
| 真人 | 一位（受試者）加主持人 | 群組裡的所有真人成員；邀請連結加入的參與者 |
| 聊天畫面 | 成品本身 | RoleStage 的主持頁與邀請連結的對話頁；用戶端（ChatNow）自己的畫面 |

把提示移到伺服器組裝，正好解決成品 `docs/isolation.md`「限制」一節寫的問題：懂技術的人無法再改頁面繞過隔離。

## 2. 技術選擇

- **.NET 8、ASP.NET Core、EF Core 8、SQL Server**（預設 LocalDB），和 ChatNow 一致；Visual Studio 按 F5 就能跑。
- **管理頁用 Razor Pages**，不用 Vue／npm：頁面很少，不值得多一套前端工具鏈，在連不到 npm 的環境也能建置。
- **套件越少越好**：公司電腦連不到 nuget.org，只能走公司的鏡像。預計只用 EF Core（SqlServer、Design）、`Microsoft.Extensions.Identity.Core`（密碼雜湊）、測試用的 xUnit 與 `Mvc.Testing`。
- 呼叫 AI 不用各家的 SDK，直接用 `HttpClient`（OpenAI 相容與 Anthropic 都是簡單的 JSON API），Claude Code 用子行程。

## 3. 架構

```
            ChatNow（或其他用戶端）
   Webhook ↓                 ↑ 以角色的機器人權杖發言
 ┌──────────────────────────────────────────────┐
 │ RoleStage                                     │
 │  用戶端轉接層   ChatNow 轉接 │ 通用 API        │
 │  ───────────────────────────────────────────  │
 │  會議引擎（每場一個執行序列）                  │
 │   提示組裝 · 輪流發言 · 前情提要 · 目標 · 自評 │
 │  ───────────────────────────────────────────  │
 │  AI 來源：OpenAI 相容 │ Anthropic │ Claude Code│
 │  資料：SQL Server（EF Core）                   │
 └──────────────────────────────────────────────┘
```

- **會議引擎不認識 ChatNow**：只處理「場次、角色、公開訊息、真人」這些概念。
  ChatNow 的事件由轉接層翻譯成引擎的輸入，引擎的發言再由轉接層送回 ChatNow。
  之後要接別的系統，就是再寫一個轉接層，或直接用通用 API。
- **每場一個執行序列**：同一場的事件依序處理，避免兩次輪流發言同時進行；不同場平行執行。
  AI 呼叫另外有全域的同時呼叫上限（依 AI 來源設定）。
- **伺服器重新啟動**：進行中的場次在啟動時恢復；ChatNow 的 Webhook 佇列在記憶體中，重啟可能遺失事件，
  所以轉接層對每個進行中的場次用 `GET /api/conversations/{id}/messages?after=` 補齊。

### 專案結構

```
RoleStage.sln
src/RoleStage.Server/          API、會議引擎、轉接層、Razor 管理頁
src/RoleStage.Data/            EF Core 實體與 DbContext（可攜，不寫 SQL Server 專屬語法）
src/RoleStage.Data.SqlServer/  SQL Server 專屬的部分與遷移
tests/RoleStage.Server.Tests/  整合測試（假的 AI、假的 ChatNow），含隔離測試
docs/
```

## 4. 和 ChatNow 的串接

### 4.1 角色與機器人帳號

**每個角色對應一個 ChatNow 機器人帳號**，同一個角色可以加入多個群組，帳號共用。

ChatNow 的機器人只有管理員能建立（`api/admin/bots`）。RoleStage **不持有 ChatNow 的管理員權杖**，權限太大。建議的流程：

1. ChatNow 管理員在 ChatNow 的系統設定填入 RoleStage 網址與 RoleStage 發給它的用戶端金鑰。
2. 群組成員在 ChatNow 按「加入 AI 角色」：ChatNow 向 RoleStage 取得角色清單（`GET /api/roles`）。
3. 選定角色後，若這個角色還沒有機器人帳號，**由 ChatNow 自己建立**，Webhook 網址設為 RoleStage 的接收位址，
   再把機器人編號、權杖與 Webhook 密鑰交給 RoleStage（`PUT /api/chatnow/role-bots/{roleId}`）。
4. ChatNow 把機器人加入群組，並通知 RoleStage 這個群組綁定到哪一場（沒有就建立）。

所以 ChatNow 那邊要加：RoleStage 連線設定、「加入 AI 角色」的介面、自動建立機器人。這些在 ChatNow repo 另開分支做。

### 4.2 事件進來

- 每個角色機器人都設了 Webhook，所以群組裡一則訊息會送來 N 次（每個角色機器人各一次）。
  RoleStage 以 `(ChatNow 站台, conversationId, messageId, 事件)` 去重，只處理一次。
- 先驗證簽章（HMAC-SHA256、固定時間比較、拒絕超過五分鐘的時間戳記），10 秒內回 2xx，處理放到背景。
- `MessageCreated`：
  - 發送者是本場綁定的角色機器人 → 那是 RoleStage 自己送出的發言，只核對已記錄，不觸發輪流。
  - 發送者是別的機器人 → 當成公開訊息記錄，但不算真人（不會讓角色等他回答）。
  - 發送者是真人 → 記錄並觸發輪流發言。
- `MessageUpdated`：編輯與收回同步到公開紀錄。收回的處理沿用成品版：收回前被問過的角色在自己的私有區塊看得到原文，其他角色只看到「收回了一則訊息」。
- `ConversationUpdated`：重新取得成員（`GET /api/conversations/{id}/members`，有 `IsBot`），更新真人名單。
- `ConversationRemoved`：角色被移出群組，該角色在這場停止發言。
- 附件：用機器人權杖下載圖片，AI 來源支援圖片時才附上，否則在提示裡標示「未附上」（沿用成品版）。

### 4.3 發言回去

- 以該角色的機器人權杖呼叫 `POST /api/conversations/{id}/messages`，帶 `clientMessageId`（由場次與發言編號組成），重試不會重複發言。
- 角色要點名真人時，對應到 `mentionedUserIds`。
- 一次發言可以分 1 到 3 則訊息，之間依長度稍微間隔，像真人打字。
- 429 依 `Retry-After` 等待後重試。

### 4.4 ChatNow 現有限制與對策

| 限制 | 對策 |
|---|---|
| Webhook 不送「正在輸入」 | 真人發言後等一段安靜時間再開始輪流（成品版的 `waitQuiet` 改用時間判斷）；真人在角色思考時又說話，照成品版重新問一次 |
| 機器人無法顯示「正在輸入」 | 第一版不做；之後可用機器人權杖連 SignalR 呼叫 `Typing` |
| Webhook 佇列在記憶體 | 啟動時與定期用 `after=` 補齊 |
| 訊息最多 4000 字 | 角色每則上限沿用成品版的 1500 字 |

### 4.5 實作規格（2026-12-21 確定）

擁有者確認：先在 ChatNow 一般版（`claude/trusting-cerf-u25ct3`）跑通，功能正常後再同步到 ERP 分支。
RoleStage 這邊先做「通道」介面（通用），ChatNow 是第一個實作；之後接 Telegram 等平台時只加新的實作。

**RoleStage 的資料**

| 實體 | 欄位 | 說明 |
|---|---|---|
| `ApiClient` | `ChatNowUrl` | 這個用戶端是 ChatNow 時，RoleStage 呼叫 ChatNow API 的網址 |
| `ChatNowBot`（新） | `ClientId`、`RoleId`、`BotUserId`、`Token`、`WebhookSecret` | 角色在某個 ChatNow 站台的機器人；權杖與密鑰以 Data Protection 加密。角色刪除時一起刪除 |
| `Stage` | `Channel`（None／ChatNow）、`ChannelConversationId`、`ChannelCursor` | 綁定的 ChatNow 群組；`ChannelCursor` 是已處理到的 ChatNow 訊息編號（補齊用） |
| `StageMessage` | `OutboundState`（None／Pending／Sent／Failed）、`OutboundError` | 要送到 ChatNow 的發言與結果；送出後 `ExternalId` 記 ChatNow 的訊息編號 |

**RoleStage 給 ChatNow 的 API**（ChatNow 用自己的用戶端金鑰呼叫）

| 方法 | 路徑 | 說明 |
|---|---|---|
| PUT | `/api/chatnow/connection` | `{ chatNowUrl }`：記下 ChatNow 的網址；回傳 ChatNow 要設給機器人的 `webhookUrl`（`/api/chatnow/webhook/{用戶端編號}`） |
| GET | `/api/chatnow/role-bots` | 已登記的角色機器人（`roleId`、`botUserId`） |
| PUT | `/api/chatnow/role-bots/{roleId}` | `{ botUserId, token, webhookSecret }`：登記或更新角色的機器人 |
| GET | `/api/chatnow/conversations/{conversationId}` | 這個群組綁定的場次與在場角色 |
| POST | `/api/chatnow/conversations/{conversationId}/roles` | `{ roleId, conversationName, host: { userId, name } }`：沒有場次就建立並綁定，再加入角色 |
| DELETE | `/api/chatnow/conversations/{conversationId}/roles/{roleId}` | 角色離開這場 |
| POST | `/api/chatnow/conversations/{conversationId}/host-link` | `{ userId, name }`：主持連結（主持人換成這個人） |
| POST | `/api/chatnow/webhook/{clientId}` | 機器人的 Webhook（不帶金鑰，以簽章驗證） |

**事件進來**：依 `botUserId` 找到機器人密鑰驗證簽章（時間戳記超過五分鐘拒絕）；收下就回 200，處理放背景。
同一則訊息會從每個角色機器人各來一次，以 `ExternalId = "cn-msg-{訊息編號}"` 去重。
發送者是這個站台的角色機器人就略過；是其他機器人（成員名單的 `isBot`）就記成不在場的真人，不會讓角色等他。
`MessageUpdated` 的 `deleted` 同步收回，內容變更同步編輯；`ConversationUpdated` 重新取得成員；`ConversationRemoved` 讓那個角色離開這場。

**發言回去**：角色的發言寫入時標成 Pending，背景依序以該角色的機器人送出（`clientMessageId = "rs-{場次}-{序號}"`，重送不會重複）；
429 依 `Retry-After`、連不上或 5xx 稍後重試；403／404 代表角色已不在群組，標成 Failed。旁白以「【旁白】」開頭，由場上第一個角色的機器人送出。
重新啟動時重送 Pending 的發言，並以 `GET /api/conversations/{id}/messages?after=ChannelCursor` 補齊錯過的訊息。

**ChatNow 那邊**：系統設定填 RoleStage 網址與金鑰（金鑰加密存放，未設定時整個功能隱藏）；
~~群組的擁有者與管理員可以「加入 AI 角色」：沒有機器人就由 ChatNow 建立（帳號 `rs-角色key`）~~（2026-12-21 改成下面的做法，見 decisions）。
系統管理員替角色建立帳號（帳號名稱、顯示名稱自訂，Webhook 指向 RoleStage），帳號是「以一般使用者呈現的機器人」：
只有系統管理員知道是 AI，其他人把它當一般使用者搜尋、加聯絡人、邀進群組、私訊。帳號所在的對話第一次送來事件時 RoleStage 自動開場；
角色的進出以群組成員為準。系統管理員另外可以在群組的「AI 角色」加入、移出角色或打開主持頁。
在線狀態由 RoleStage 依角色的回覆時段回報（`PUT /api/me/presence`）。

### 4.6 代答（2026-12-23）

擁有者要讓 AI 在公司的 Team+ 裡以**他自己的帳號**代為回覆。Team+ 拿不到 API、也沒有後台權限，所以用瀏覽器擴充功能讀網頁版的畫面、在輸入框打字送出。

- **場次的通道 `Relay`**：每個 Team+ 對話對應一場（第一次讀到訊息時建立），場上只有使用者的「分身」角色；對方是真人。
  分身說完就停（不會自己接著講），回覆以「拉」的方式交給擴充功能（`/api/relay/outbox`），不經過 ChannelWorker。
- **規則在 RoleStage**（`RelayConversation`）：只記錄／草稿／自動、關鍵字、只在被 @ 時、回覆時段、對話自己的分身；整體設定（`RelayProfile`）：分身、自動送出前的等待、每小時上限、暫停。
  規則不允許時，引擎把分身當成不在（同回覆時段的做法），所以不會呼叫 AI。
- **辨認訊息**：Team+ 的畫面沒有訊息編號，以「對話＋日期＋時間＋傳送者＋內容＋同樣內容的第幾則」雜湊成 ExternalId；
  送出的回覆先記成 `rl-sent-{id}`，畫面上出現時以內容對回同一則。第一次讀到的對話，畫面上的舊訊息只當背景、不觸發回覆。
- **擴充功能**（`extensions/teamplus`，MV3、純 JS）：背景替內容腳本呼叫 RoleStage（帶金鑰，避開頁面的 CSP），內容腳本只在設定的 Team+ 網址上執行。
  讀的部分只依賴 Team+ 頁面的 class 名稱，改版時集中在 content.js 的 `TP` 物件調整；面板的「複製畫面結構」產生去除內容的結構樣本。

## 5. 通用 API（給 ChatNow 以外的用戶端）

用戶端以 RoleStage 發的金鑰（`Authorization: Bearer rsk_…`）呼叫。初步範圍：

| 用途 | API |
|---|---|
| 角色清單、匯入匯出角色包 | `GET /api/roles`、`POST /api/roles/import`、`GET /api/roles/export` |
| 建立、設定、結束場次 | `POST /api/stages`、`PATCH /api/stages/{id}`、`POST /api/stages/{id}/end` |
| 送進一則公開訊息 | `POST /api/stages/{id}/messages` |
| 取得角色的發言 | 用戶端設定回呼網址時以 Webhook 推送；或 `GET /api/stages/{id}/events?after=` 輪詢 |
| 主持人專用：私下交代、資料、內心獨白、自評、目標判定 | `/api/stages/{id}/host/...` |

ChatNow 轉接層內部也走同一套引擎服務，只是事件來源與發言去處不同。
API 規格以程式產生的 OpenAPI 為準，這張表只是範圍。

## 6. 會議引擎（從成品搬過來的部分）

照成品現有的行為搬，成品的程式與 23 個測試檔是參照（`claudeartifactrepo` 分支 `multi-role/examinee-mode`，commit 001557a）。

| 項目 | 成品中的位置 | 備註 |
|---|---|---|
| 角色提示組裝 | `buildPrompt`、`privLines`、`sceneLines`、`docsBlock`、`transcript`、`floorLines` | 提示內容先逐字搬，之後再調 |
| 回覆解析 | `askRole`、`parseJSON` | JSON：addressedTo、finished、thought、selfCheck、wrapUp、yieldTo、urgency、messages、expectReply |
| 輪流發言 | `runFloor`、`waitQuiet`、`pool` | 每輪平行問所有候選角色（同時最多 3 個），依意願、讓位、發言次數選人；連續沉默的角色隔輪才問；每則真人訊息後最多自動續聊 N 輪（預設 8） |
| 前情提要 | `maybeRecap` | 公開訊息超過視窗時整理前段重點 |
| 內心獨白、自評、口頭禪提醒 | `keepThoughts`、`keepSelf`、`ownRepeats` | |
| 目標判定 | `judgePrompt`、`checkGoal` | 只通知主持人，不散會 |
| 洩漏檢查 | `leakCheck`、`imgLeaks` | 改在伺服器對每次送出的提示執行，結果存進送出紀錄 |
| 角色包 | `multi-role-chat-roles` v1 | 匯入匯出要和成品互通，用成品匯出的檔案當測試資料 |

### 要重新設計的部分

- **多位真人**：成品的輪流邏輯假設一位真人（`humanLabels`、等真人回答的 `waitHost`）。ChatNow 群組本來就有多位真人，
  這在成品是「延後的大改動」，這裡變成必要。第一版的作法：真人名單取自群組成員（排除機器人）；
  「問題是問真人的」改成「問某位或某些真人的」，等到其中被問的人回應或安靜時間到為止。這部分要用真實對話驗證。
- **主持人**：成品的主持人就是擁有者。在 ChatNow 裡誰是主持人、私密內容在哪裡看，見第 9 節。
- **時間**：成品的限時與倒數以主持人分頁的時鐘為準；伺服器版以伺服器時間為準，旁觀場次不設限時（成品版踩過的問題）。

### 第一版不搬

受試模式的大廳、指派與觀察員、自我測試：在 ChatNow 裡由群組成員資格取代。
觀察員的耳語之後可以改成「私訊角色的機器人帳號」。主持方旁觀（只用旁白推進）放到第二階段。

## 7. 資料

| 資料表 | 內容 | 誰讀得到 |
|---|---|---|
| Roles、RoleVersions | 人格、技能、記憶、發言習慣、別名、等級、版本紀錄 | 主持人與管理員 |
| Stages | 場景、設定（續聊輪數、內心獨白、目標）、狀態、前情提要 | 主持人 |
| StageRoles | 場次中的角色、私下交代、靜音 | 主持人 |
| StageHumans | 真人：外部編號、顯示名稱、身分說明 | 主持人 |
| Documents | 資料（文字、圖片）與可見範圍 | 主持人 |
| PublicMessages | 公開對話（含外部訊息編號，用來去重與對應） | 主持人；用戶端本來就有 |
| Thoughts、SelfChecks、GoalChecks | 內心獨白、自評、目標判定 | 主持人 |
| PromptLogs | 每次送出的完整提示、原始回覆、洩漏檢查結果、用量 | 管理員與該場主持人；保留期限可設定 |
| Clients、ChatNowSites、RoleBots、StageBindings | 用戶端金鑰、ChatNow 站台、角色機器人權杖與 Webhook 密鑰、群組與場次的對應 | 只有伺服器 |
| AiProviders、Settings、Users | AI 來源、系統設定、管理員帳號 | 管理員 |

- 權杖、Webhook 密鑰、AI 金鑰以 ASP.NET Data Protection 加密後存放，畫面上只顯示末幾碼。
- 時間一律 UTC（`TimeProvider`）。只用可攜的 EF Core。
- **刪除就是真的刪**：刪除場次時，公開紀錄、私密內容與送出紀錄一起刪除（沿用成品 beta.32 的原則）。

## 8. 初次啟動、設定與 AI 來源

### 初次設定精靈

1. **資料庫**：不填就用 LocalDB（`(localdb)\MSSQLLocalDB`，資料庫 `RoleStage`）；也可以貼連線字串。按「測試」確認連得上後建立資料表。
   連線字串必須存在資料庫以外的地方（設定檔），否則精靈本身沒地方存，所以寫在執行目錄的 `appsettings.Local.json`。
   沒有 LocalDB 的機器（Linux、Docker）不提供預設值，必須填連線字串。
2. **管理員帳號**：帳號與密碼。
3. **AI 來源**（可以跳過，之後在管理頁設定）：類型、位址、金鑰、模型，按「測試連線」確認。

精靈只在還沒有管理員時出現；完成後一律要登入。

### AI 來源

| 類型 | 說明 |
|---|---|
| OpenAI 相容 | Ollama、vLLM、內部 Qwen 等。可附圖時把圖片送出；去掉回覆中的 `<think>` 段落 |
| Anthropic API | 用 API 金鑰計費 |
| Claude Code | 用這台電腦已登入的 Claude Code（訂閱）。以子行程呼叫、關閉工具、換掉系統提示，沿用成品本地版已驗證的參數。訂閱是否允許多人共用請擁有者自行確認條款 |

- 成品版的「快速、一般、複雜」三種等級，對應到每個來源可分別指定的模型。
- 每個來源設定同時呼叫上限；用量（次數、tokens）依場次與角色統計，顯示在監控頁。

## 9. 擁有者確認的事（2026-12-20）

1. **ChatNow 裡誰是主持人、私密內容在哪裡看。** 私下交代、資料、內心獨白、自評、目標判定，只有主持人看得到：
   - 在群組加入第一個 AI 角色的人就是這場的主持人。之後可以由群組擁有者轉交。
   - 私密畫面放在 RoleStage：ChatNow 替主持人向 RoleStage 要一個短效的簽章連結，用瀏覽器打開「這一場的主持頁」，
     在那裡寫交代、看內心獨白與自評、看送出紀錄。ChatNow 只需要加一個「主持設定」按鈕，不用自己做這些畫面。
2. **建立機器人帳號由 ChatNow 負責**（4.1 的流程），ChatNow 這邊的改動可以接受。
3. **第一版範圍**：只做「ChatNow 群組裡，真人和多個角色對話」，包含場景、私下交代、資料、內心獨白、自評、目標判定、送出紀錄。
   旁觀、耳語、觀察報告、記憶草稿放第二階段。

## 10. 分階段

| 階段 | 內容 | 完成的判斷 |
|---|---|---|
| 0 | 專案骨架、初次設定精靈、登入、AI 來源設定與測試連線、健康檢查 | Windows 上 F5 可跑；Linux 用連線字串可跑；`dotnet test` 綠 |
| 1 | 會議引擎與通用 API：角色包匯入匯出、場次、提示組裝、輪流發言、前情提要、內心獨白、自評、目標判定、送出紀錄與洩漏檢查 | 隔離測試（移植自成品）全綠；用成品匯出的角色包與聊天室檔案跑同一段對話，提示內容與成品一致 |
| 2 | ChatNow 轉接（RoleStage 這邊）與 ChatNow 的「加入 AI 角色」（ChatNow 那邊） | 在 ChatNow 群組實際對話；重啟後補齊；重複事件不重複發言 |
| 3 | 管理與監控頁：進行中的場次、錯誤、用量、送出紀錄查詢 | |
| 4 | 旁觀（旁白推進）、耳語（私訊角色機器人）、觀察報告、記憶草稿 | |

## 11. 驗證原則

- **隔離一定要有測試**：每次修改提示組裝或資料可見範圍，隔離測試必須全綠；新增私密資訊的種類時，同時擴充洩漏檢查與測試。
- 後端測試是對真的 SQL Server 跑的整合測試（和 ChatNow 相同作法），AI 與 ChatNow 都用假的伺服器。
- 引擎移植以成品的行為為準：用同一份輸入比對兩邊組出的提示。

## 12. 比照成品的完整功能（2026-12-20 擴充）

擁有者驗收時決定 RoleStage 本身就要能直接開會（`decisions.md`「RoleStage 本身就是完整的多角色模擬」）。
以成品 v1.1.0-beta.38 為準，新增的提示一律和成品逐字對照（`ParityTests`，對照資料由成品自己的函式產生）。

| 成品功能 | RoleStage 的位置 |
|---|---|
| 開新聊天室／場景設定、範本、載入範例、用量估算 | 「場次」頁 → 開新場次（`/stages/setup`）；主持頁 →「場景設定」 |
| 全部聊天室：搜尋、分組、封存、批次匯出與刪除 | 「場次」頁 |
| 散會寫入記憶、整理記憶 | 主持頁「散會」「寫入記憶」 |
| 角色版本紀錄與還原 | 角色庫 → 編輯 → 版本紀錄 |
| 觀察報告 | 主持頁「觀察報告」 |
| 匯出對話（Markdown）、完整備份與匯入、另存成新聊天室 | 主持頁「匯出／另存」；「場次」頁的批次匯出與匯入 |
| 從對話紀錄建立、角色包逐一處理（新建／整合／覆蓋／略過） | 角色庫 →「從對話紀錄建立角色」 |
| 主持方旁觀、wrapUp | 場景設定 →「主持方旁觀（不在場）」 |
| 角色精簡思考 | 場景設定；送 `effort: low`（來源不支援就拿掉） |
| 附圖（訊息、資料、送圖給模型、洩漏檢查） | 主持頁、場景設定；AI 來源要勾「模型看得懂圖片」 |
| 受試模式：受試者、觀察員、耳語 | 主持頁「邀請」：參與者與觀察員連結 |
| 使用者正在輸入時角色先等、限時倒數 | 主持頁、參與者頁；用戶端 API `POST typing` |

**刻意不搬**：連線診斷、主持心跳、平台身分確認、受試大廳與指派、受試複本與殘留清除、舊紀錄搬到私人空間——都是 claude.ai 平台的限制造成的，
RoleStage 用伺服器、資料庫與自己的登入解決。

