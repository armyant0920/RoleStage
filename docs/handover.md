# 交接：RoleStage（2026-12-20）

新的對話（Claude Code）從這份接著做。先讀 `CLAUDE.md`（工作規則）、`docs/DESIGN.md`（已確認的設計）、`docs/decisions.md`。

## 1. 一句話現況

**平台架構在分支 `claude/platform-hub`**（2026-12-24，還沒合併）：第一步平台總覽與擴充功能多平台；第二步 Threads 讀取（追蹤、趨勢、預演、學習，`/platforms/threads`）；第三步排程發文（預設草稿，擴充功能 0.8.0 在 Threads 分頁送出）。
之後接入 X（同一套功能，`adapters/x.js`，2026-12-25）。下一步是回覆留言（第四步）。這些都只在假的 Threads 頁測過，等擁有者在真的 Threads 上試。

階段 0–1 完成並合併進 `main`。擁有者第一次驗收後改了方向：**RoleStage 本身要比照成品做成完整的多角色模擬**，同時保留 API。
這一輪把成品 v1.1.0-beta.38 的功能都做完了（DESIGN 第 12 節的對照表），139 個測試全綠，也用瀏覽器走過每個功能。
程式已合併進 `main`（2026-12-20），**等擁有者驗收**。
之後加了「匯入引導」（請其他 AI 寫場景檔）、「角色包引導」（請其他 AI 寫角色包），以及匯入時相符的角色先逐一決定，也已合併進 `main`（2026-12-20）。
角色刪除與角色標籤（含遷移 `RoleTags`）、場景設定看角色設定與暫存沒送出的內容，也已合併進 `main`（2026-12-20）。
**階段 2（ChatNow 串接）已做完、待驗收**（2026-12-21）：RoleStage 這邊在工作分支，ChatNow 那邊在 ChatNow repo 的 `claude/zealous-hopper-mhn6qi`（從一般版 `claude/trusting-cerf-u25ct3` 開出）。2026-12-22 依擁有者要求用 ChatNow 的 `scripts/erp-sync.sh` 同步到 `ERP` 分支（沒有衝突、沒有新套件；多一個只新增欄位的遷移 `RoleAccountsAppearAsUsers`；後端與端對端測試通過）。之後 ChatNow 一般版再有改動，照 ChatNow 的 docs/ERP.md 再同步一次。

## 2. 擁有者的要求

- 第一輪：先把 RoleStage 的 API 與管理介面做完、自己測試通過後通知驗收，附使用方法。（完成）
- 第二輪（2026-12-20）：「乾脆比照原版成品內容全部完成，變成可以直接在上面多角色開會，只是提供 API 服務就好」。（完成，待驗收）
- ~~驗收通過之前不要動 ChatNow。~~ 擁有者在 2026-12-21 確認開始 ChatNow 串接（階段 2），先在 ChatNow 一般版跑通，再同步到 ERP 分支。
- 不要改動 `claudeartifactrepo`（成品版）的任何程式，也不要發布或修改 claude.ai 上的成品。只讀它（對照資料用它的分支 `multi-role/examinee-mode` 的 `apps/multi-role-chat/index.html` 產生）。
- 一律用繁體中文回覆。

## 3. 第一次建置與實測的結果（2026-12-20）

環境：Linux 雲端容器，.NET 8.0 SDK，SQL Server 2022 Express（Docker，localhost:14334）。

- **建置**：修了 5 個編譯錯誤（設計時工廠、PromptBuilder 的方法群組、HostController 的變數名稱、兩個 xUnit 分析器規則）。
- **遷移**：`Initial` 已產生。注意啟動專案要用 SqlServer 專案本身（用 Server 專案的話，DI 會因為還沒設定資料庫而丟例外）：
  ```bash
  RoleStageEfTools=true dotnet ef migrations add 名稱 --project src/RoleStage.Data.SqlServer --startup-project src/RoleStage.Data.SqlServer
  ```
- **測試發現並修好的問題**：
  - HostController 的篩選器方法被當成動作（加 `[NonAction]`）；場次編號改從路由取，因為不是每個動作都有 `id` 參數。
  - 建立場次的 201、真人發言的 202 被 `ObjectResult` 蓋成 200。
  - 長輪詢被只給主持人看的訊息或狀態改變喚醒時，會回空的結果；也可能漏掉讀取與等待之間進來的訊息。
  - `(ClientId, ExternalRef)` 唯一索引用了 `HasFilter(null)`，SQL Server 把 NULL 當成相同值，同一個用戶端建不了第二場。
  - Razor 把中文編成 `&#x...;`（加 `WebEncoderOptions`）。
  - 設定完成後，管理員再進 `/setup` 改為回首頁。
  - 點名提示的刻意差異寫進 `decisions.md`，對照測試據此比對，其餘仍逐字相同。
- **實際跑起來發現並修好的問題**：
  - 主持頁的啟動資料用 PascalCase 序列化，JS 讀不到，「加入角色」和 AI 來源下拉是空的。
  - 從資料庫讀回的時間沒有 `Z`（EF 加了 UTC 轉換，不影響遷移）。
  - 正式環境中 API 的未處理例外會導到錯誤頁（POST 再被防偽驗證擋成 400）；改成一律回 problem+json 500 `internal_error`。
- **實測走過**（用假的 OpenAI 相容服務當 AI）：精靈（管理員、AI 來源測試連線）→ 匯入角色包 → 建試聊 → 主持頁發言、角色回應、內心獨白、交代、點名、暫停／繼續、收回、「這一輪」→ 送出紀錄與洩漏檢查 → 建用戶端金鑰 → 用 API 建場次、發言（202、重送 200）、長輪詢、409、400、401、404 → 主持連結只開那一場、用戶端拿不到交代 → `/openapi` 正常。
- **沒有實測**：真的 AI 模型（Ollama、Anthropic、Claude Code）；Windows 上的 LocalDB 與 F5；Claude Code 在 Windows 上的參數處理。

## 4. 程式地圖

```
src/RoleStage.Data/                Entities.cs（全部實體）、RoleStageDb.cs（模型設定、UTC 轉換）
src/RoleStage.Data.SqlServer/      UseRoleStageSqlServer、LocalDB 預設值、設計時工廠、遷移（只能往後加）
src/RoleStage.Server/
  Program.cs                       DI、驗證（Cookie＋rsk_ 金鑰）、Razor Pages、Swagger（/openapi）、例外處理
  Infrastructure/                  DatabaseConfig、SetupGate、Secrets（Data Protection）、ApiProblem
  Auth/Auth.cs                     ApiKeyHandler、HostLinks（主持連結）、CanHost、GuestClaim（邀請連結）
  Ai/                              AiService（選來源、同時上限、逾時、送圖上限）、Backends（OpenAI 相容、Anthropic、Claude Code；effort、附圖）
  Engine/                          ★ 從成品移植的核心
    PromptBuilder.cs               buildPrompt、sceneLines（含旁觀）、floorLines、judgePrompt、recap、memPrompt、condensePrompt、
                                   repPrompt、convPrompt、mergePrompt、collectAtt（挑附圖）
    StageEngine.cs                 runFloor（含旁觀 wrapUp、正在輸入）、nudge、checkGoal、maybeRecap、限時、清掉沒用到的上傳圖
    LeakCheck.cs（含附圖、耳語）、RoleReply.cs、TextUtil.cs、Snapshot.cs、StageStore.cs、ImageStore.cs
  Stages/
    StageService.cs                建立、場景設定（ApplySetupAsync）、真人發言、旁白、代打、收回、附圖、刪除
    MeetingService.cs              散會記憶草稿、寫入與整理記憶、觀察報告
    StageExport.cs                 匯出對話 Markdown、完整備份與匯入（和成品互通）、另存新場次
    ConversationImport.cs          從對話紀錄建立角色與場次、角色包逐一處理
    InviteService.cs               邀請連結（參與者、觀察員）、耳語
    RoleLibrary.cs                 角色包、版本紀錄；StageTemplates.cs 範本與範例
  Infrastructure/DataMaintenance.cs 資料管理：保留期限清理、大小與警示、備份（SQL Server 的部分在 RoleStage.Data.SqlServer/SqlServerMaintenance.cs）
  Social/SocialService.cs          社群平台（Threads）：收貼文、個人頁、動態；追蹤；趨勢分析、預演、從貼文學習
  Platforms/PlatformCatalog.cs     平台登記表（通訊／社群、有沒有轉接程式、管理頁）
  Api/                             SocialController、RelayController（擴充功能用）、StagesController（用戶端）、HostController（主持人）、GuestController（邀請連結）、AdminController（管理頁用）、Dtos
  Pages/                           Setup、Login、Index、Roles（含 Convert）、Stages（含 Setup 場景設定）、Providers、Clients、Logs、
                                   Host、HostEnter、Join、Chat、Account
  wwwroot/js/                      host.js、host-tools.js（主持頁對話框）、setup.js、convert.js、guest.js、images.js（純 JS）
tests/RoleStage.Server.Tests/      見第 6 節
tests/parity/make-fixtures.js      用成品自己的函式產生提示對照資料
```

## 5. 已實作的範圍

第一輪（階段 0–1）：設定精靈、AI 來源、會議引擎、多位真人、用戶端 API、主持人 API、管理頁。細節見 git 歷史與 `README.md`。

第二輪（比照成品，DESIGN 第 12 節）：

- **場景設定頁**：範本、載入範例、旁觀、你的稱呼與身分、誰參與、資料與可見範圍（含附圖）、私下交代、節奏、精簡思考、內心獨白、限時、檢查目標、AI 來源、用量估算；修改時以系統訊息記下改了什麼；另存成新場次。
- **散會**：記憶草稿（可修改）→ 寫入角色（寫入前存一版）→ 超過 700 字請 AI 整理。
- **觀察報告**：指定誰寫、對象、重點；存起來、可下載。
- **角色版本紀錄**：最多 10 版、可還原。
- **匯出與匯入**：Markdown（勾選私密內容）、完整備份（成品格式，含附圖）、場次清單的搜尋／封存／批次。
- **從對話紀錄建立角色**；角色包逐一處理（新建、整合、覆蓋、略過）。
- **角色庫管理**：搜尋、標籤（`/roles/tags`，比照 ChatNow）、批次匯出／貼標籤／刪除；刪除角色時私密內容一起刪、已發的訊息保留（`RoleLibrary.DeleteAsync`）。
- **給其他 AI 的引導**：場景檔（`/stages/import-guide`，新角色、場次與開場對話一起建立）與角色包（`/roles/pack-guide`）。原稿在 `docs/import-guide.md`、`docs/role-pack-guide.md`，內嵌在組件裡；測試會把引導裡的範例抽出來實際匯入，改引導時範例要保持能匯入。
- **主持方旁觀**（wrapUp、沒人想說時請最久沒說話的人接話）、**精簡思考**（effort=low，來源不支援就拿掉）。
- **附圖**：訊息與資料的附圖，照成品的 collectAtt 挑圖送給看得到的角色，來源不接受就不帶圖再送。
- **邀請連結**：參與者與觀察員、耳語、撤銷。
- **正在輸入時角色先等**、限時倒數。

## 6. 測試（222 個，全綠）

| 檔案 | 驗證什麼 |
|---|---|
| `ParityTests` | C# 組出的提示和成品**逐字相同**：6 個情境、75 份（角色發言、點名、目標判定、散會記憶、整理記憶、觀察報告、分析對話、整合角色；含旁觀、附圖與挑圖順序、耳語） |
| `IsolationTests` | 每個角色看不到別人的私密內容（一般模式與主持方旁觀：人格、技能、習慣、記憶、別名、交代、每輪的內心獨白與自評、只給某人的資料）；目標判定看不到私密內容；用戶端拿不到私密內容；收回；刪除 |
| `FloorTests`、`SpectateTests`、`TypingTests` | 輪流發言、點名、自評、目標、長輪詢、多位真人；旁觀的 wrapUp 與接話；精簡思考；正在輸入 |
| `MeetingTests` | 記憶草稿只有自己的內容、寫入格式與版本、整理記憶、版本上限與還原、觀察報告的隔離與保存 |
| `ExportTests`、`SetupPageTests`、`ConversationTests` | 匯出、備份往返、匯入成品格式、另存、場次清單；場景設定頁；從對話紀錄建立 |
| `ImageTests`、`InviteTests` | 附圖的可見範圍與洩漏、不接受圖片的來源、備份；參與者與觀察員看得到什麼、耳語、撤銷 |
| `ChatNowTests` | ChatNow 接頭（假的 ChatNow）：綁定群組、Webhook 簽章與去重、角色用機器人回到群組、收回與成員同步、重試與失敗通知、補齊、主持頁的限制與旁白、預設真人速度與正在輸入 |
| `PacingTests` | 每次最多幾則（合併、拆句、上下限）、真人速度的打字時間、API 設定速度 |
| `KeyRecoveryTests`（與 `BackendTests` 的一項） | 金鑰在這台電腦解不開時：不送出不帶金鑰的請求、AI 來源頁提示重新輸入、解不開的角色帳號不列給 ChatNow |
| `RelayTests` | Team+ 代答：對話列表、第一次讀只當背景、去重與對到送出的回覆、自動與草稿、關鍵字、只在被 @ 時、暫停、每小時上限、代答頁（另有 `extensions/teamplus/dev` 的擴充功能端到端腳本，需要手動跑） |
| `SecurityTests` | 驗證碼與 RFC 6238 範例一致、來源清單比對、連續失敗鎖定、兩步驟驗證（驗證碼不能重用、備用碼只能用一次、其他裝置登入失效、登出所有裝置）、來源清單格式、金鑰不能核准送出 |
| `SocialMediaDataTests` | Threads 圖片：依設定與帳號開關、影片只存封面與網址、管理頁看得到、分析與預演帶圖、來源拒絕圖片時重送；資料管理：保留期限清理（貼文刪掉圖片一起刪）、大小與警示、備份 |
| `SocialPostingTests` | Threads 發文：排程（時段、上限、草稿堆著不寫、方向輪流、先更新趨勢、自動送出）、核准、認領只給一個分頁、回報、取消、太久沒送改回草稿、沒回報當成失敗、讀到自己的貼文時對上、AI 寫的不拿來學也不當範本、發文分頁 |
| `SocialTests` | Threads：收貼文去重、留言記串文、截斷的內容不蓋掉完整的、個人頁認出自己、動態、用戶端隔離；追蹤；管理頁；趨勢分析與預演的提示內容；從貼文學習；刪除用戶端或角色時一起刪 |
| `AutoMemoryTests` | 自動累積記憶：條件（則數、安靜、有真人）、只帶新對話、沒開的角色不動、RoleStage 自己的聊天室不寫、散會手動寫入也算進度 |
| `ChatNowAccountsTests`、`ReplyHoursTests` | 角色帳號被邀進群組或收到私訊時自動開場（只開一場、主持人、成員決定角色進出）；回覆時段外不回話並回報離線、時段開始時回報在線並接著回；時段的格式 |
| `RoleManageTests` | 標籤規則、刪除角色（私密內容一起刪、其他角色與場次照常）、批次、匯出入帶標籤、標籤不進提示也不給用戶端 |
| `ScenarioImportTests`、`RolePackImportTests` | 引導裡的範例（加上 AI 的說明文字）能匯入；相符的角色先逐一決定（沿用、覆蓋、另外新建），場次指向選的角色；引導頁只附角色名稱 |
| `WebTests`、`SetupTests`、`BackendTests` | 管理頁、主持連結、精靈；三種 AI 來源（含 effort、附圖的送法） |

- `TestFactory` 對每個測試類別建一個新的資料庫，結束後刪除；AI 換成 `FakeAi`，並關掉發言停頓（`Engine:Pacing=false`；`EngineOptions` 在建置完才讀設定，測試的覆寫才會生效）。
- 對照資料：`node tests/parity/make-fixtures.js <成品的 index.html> tests/RoleStage.Server.Tests/Fixtures/parity.json`（成品 v1.1.0-beta.38）。
- 前端 JS 沒有自動測試；改完用 `node --check` 檢查語法，再用 Playwright 實際點過（這一輪每個功能都點過）。

## 7. 我知道可能有問題、要特別看的地方

- **編譯**：
  - Swashbuckle 10 的 `OpenApiSecuritySchemeReference` 寫法照抄 ChatNow。
  - `HostController` 自己實作 `IAsyncActionFilter`，用來做權限與錯誤轉換。
  - Razor 的 `checked="@bool"` 和 partial 的寫法。
- **口頭禪的表情符號**：.NET 的正規表示式沒有 `\p{Extended_Pictographic}`，所以 `TextUtil.IsPictographic` 用碼位範圍近似。對照資料裡有 😅，若對照測試在這裡失敗，就調整範圍。
- **Claude Code 在 Windows 上**：經 `cmd.exe /c` 執行、空字串參數 `--tools ""` 的處理都沒實測過。這是成品本地版就留下的未驗證項目。
- **只支援單一伺服器執行個體**：訊息編號鎖與長輪詢通知都在記憶體中。
- **執行期狀態重啟就歸零**：例如暫停、續聊輪數。資料庫裡的內容不受影響。
- **主持連結進來的人**：Cookie 宣告只有那一場的主持權限；如果同時是管理員，會保留管理員身分。

## 8. 刻意還沒做（不要當成漏掉）

- ChatNow 轉接層：階段 2 已完成（DESIGN 4.5），待擁有者驗收；已同步到 ChatNow 的 ERP 分支（2026-12-22）。
- 成品裡因為 claude.ai 平台才需要的部分：連線診斷、主持心跳、平台身分確認、受試大廳與指派、受試複本、舊紀錄搬到私人空間（見 `decisions.md`「受試模式改成邀請連結」）。
- 側欄「選擇顯示誰的內心獨白」（成品 beta.8）：主持頁只有全部顯示或全部隱藏。
- 送出紀錄的保留期限設定：目前紀錄永久保留，刪除場次時一起刪。
- Claude Code 不送圖（命令列沒有穩定的送圖方式）。

## 9. 和成品不同、刻意的決定

- **系統訊息一律只給主持人看。** 成品在非受試模式下，系統訊息（例如「大家都選擇沉默」）是公開的，角色看得到。RoleStage 的用戶端（ChatNow）上的真人看不到這些訊息，所以照受試模式的作法，都不放進角色的提示。這點已經寫進 `decisions.md`。
- **點名時的提示用「輪到你發言了，請回應。」** 這是成品受試模式的寫法。原因是在 ChatNow 裡，主持人從主持頁點名，其他人看不到這個動作。
- **收回訊息時，「誰看過」以送出紀錄的時間判斷**：收回前被送過提示的角色就算看過。
- 輪流發言的「設定是否改過」以 `Stage.UpdatedAt` 判斷，對應成品的 `r.rev`。
- 收回的訊息的附圖不送給角色（成品會送）；受試模式改成邀請連結。都寫在 `decisions.md`。
- 匯入場景檔或完整備份時，名稱或別名和角色庫相符的角色先逐一決定整合、覆蓋、沿用或另外新建（成品一律新建）；角色包一律先逐一決定。見 `decisions.md`。

## 10. 驗收時給擁有者的說明

已定稿，寫在 `README.md` 的「使用方法」，API 在 `docs/API.md`。以下是原本的草稿。

1. 啟動：Visual Studio 按 F5，或 `dotnet run`。第一次會進設定精靈（資料庫 → 管理員 → AI 來源）。
2. 角色庫：匯入成品匯出的角色包，或直接新增。
3. 場次 → 建立一場試聊 → 主持頁：以真人發言、寫交代、看內心獨白與自評；按「這一輪」可以看每個角色送出的完整提示。
4. 用戶端 → 建一把金鑰 → 到 `/openapi` 試打 API：
   - `POST /api/stages` 建場次；
   - `POST /api/stages/{id}/messages` 送真人訊息；
   - `GET /api/stages/{id}/messages?after=&wait=10` 取得角色發言。
5. 儀表板看用量、錯誤與洩漏警示。
