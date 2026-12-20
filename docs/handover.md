# 交接：RoleStage（2026-12-20）

新的對話（Claude Code）從這份接著做。先讀 `CLAUDE.md`（工作規則）、`docs/DESIGN.md`（已確認的設計）、`docs/decisions.md`。

## 1. 一句話現況

設計已確認。階段 0–1 **已建置、已有初始遷移、50 個測試全綠**，也實際啟動走過整個流程（見第 3 節）。**等擁有者驗收。**
程式在分支 `claude/zealous-hopper-mhn6qi`（由 `dev/phase1` 接續）；`main` 目前只有文件。

## 2. 擁有者的要求（這一輪）

- 先把 RoleStage 的 API 與管理介面做完，**自己測試通過後**，通知擁有者驗收，並附上使用方法。
- **驗收通過之前不要動 ChatNow。** ChatNow 的串接（DESIGN 第 4 節、階段 2）等驗收後再做。
- 不要改動 `claudeartifactrepo`（成品版）的任何程式，也不要發布或修改 claude.ai 上的成品。
- 一律用繁體中文回覆。

## 3. 第一次建置與實測的結果（2026-12-20）

環境：Linux 雲端容器，.NET 8.0 SDK，SQL Server 2022 Express（Docker，localhost:14334）。

- **建置**：修了 5 個編譯錯誤（設計時工廠、PromptBuilder 的方法群組、HostController 的變數名稱、兩個 xUnit 分析器規則）。
- **遷移**：`Initial` 已產生。注意啟動專案要用 SqlServer 專案本身（用 Server 專案的話，DI 會因為還沒設定資料庫而丟例外）：
  ```bash
  dotnet ef migrations add 名稱 --project src/RoleStage.Data.SqlServer --startup-project src/RoleStage.Data.SqlServer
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
src/RoleStage.Data/                Entities.cs（全部實體）、RoleStageDb.cs（模型設定）
src/RoleStage.Data.SqlServer/      UseRoleStageSqlServer、LocalDB 預設值、設計時工廠（遷移放這裡）
src/RoleStage.Server/
  Program.cs                       DI、驗證（Cookie＋rsk_ 金鑰）、Razor Pages、Swagger（/openapi）
  Infrastructure/                  DatabaseConfig（連線字串存 appsettings.Local.json、遷移）、SetupGate、Secrets（Data Protection）、ApiProblem
  Auth/Auth.cs                     ApiKeyHandler、HostLinks（主持連結，10 分鐘）、CanHost 等
  Ai/                              AiService（選來源、同時上限、逾時）、Backends（OpenAI 相容、Anthropic、Claude Code）
  Engine/                          ★ 從成品移植的核心
    PromptBuilder.cs               buildPrompt、sceneLines、floorLines、ownRepeats、judgePrompt、recap 提示
    StageEngine.cs                 runFloor、nudge、checkGoal、maybeRecap、限時；每場的執行期狀態
    LeakCheck.cs、RoleReply.cs、TextUtil.cs、Snapshot.cs、StageStore.cs（訊息編號、長輪詢通知）
  Stages/                          StageService（建立、真人發言、旁白、代打、收回、刪除）、RoleLibrary（角色包）
  Api/                             StagesController（用戶端 API）、HostController（主持人 API）、Dtos
  Pages/                           Setup、Login、Index（儀表板）、Roles、Stages、Providers、Clients、Logs、Host、HostEnter、Account
  wwwroot/js/host.js               主持頁（純 JS，每 2 秒輪詢）
tests/RoleStage.Server.Tests/      見第 6 節
tests/parity/make-fixtures.js      用成品自己的函式產生提示對照資料
```

## 5. 已實作的範圍

- **設定精靈**（/setup）：
  - 資料庫：留空就用 LocalDB；連線字串寫入執行目錄的 `appsettings.Local.json`，放在環境變數之前，所以環境變數可以覆蓋。設定完成後，只有本機可以改連線字串。
  - 管理員帳號。
  - AI 來源，可以跳過。
- **AI 來源**：
  - 三種：OpenAI 相容、Anthropic、Claude Code。Claude Code 以子行程執行，提示從標準輸入送入，參數是 `--tools ""` 加換掉的 system prompt，沿用成品本地版的參數。
  - 每個來源可設快速、一般、深思三個等級的模型，加上同時呼叫上限和逾時，也有測試連線。
  - 金鑰加密存放，畫面只顯示末四碼。
- **會議引擎**：
  - 照成品移植：提示組裝、輪流發言、點名、內心獨白、自評（判斷沒變就不記）、口頭禪提醒、目標判定（只通知、不散會）、前情提要、收回訊息、限時。
  - 每次呼叫都寫進送出紀錄（PromptLog），附洩漏檢查結果。
- **多位真人**：輪流發言與提示都改成支援多位真人。只有一位真人時，提示和成品逐字相同；多位時用新寫法（DESIGN 6）。
- **用戶端 API**（`Authorization: Bearer rsk_…`）：
  - 場次的建立、查詢、修改、刪除。
  - 加入或移出角色、真人。
  - 真人發言：`externalId` 去重，回 202。
  - `GET messages?after=&wait=`：長輪詢。
  - 收回訊息、取得主持連結。
  - 用戶端只看得到自己的場次，拿不到私密內容與主持人專用的系統訊息。
- **主持人 API**（`/api/stages/{id}/host/...`）：
  - 用主持頁的 Cookie（POST 要帶 `X-RoleStage: 1` 擋跨站），或有主持權限的金鑰呼叫。
  - 涵蓋：私下交代、靜音、場景、目標、資料可見範圍、真人身分、旁白、代打、以真人發言、點名、暫停、繼續、檢查目標、結束、重開，以及每一輪的送出紀錄。
- **管理頁**：儀表板（24 小時用量、錯誤、洩漏警示）、角色庫（匯入匯出成品的角色包）、場次（建試聊、刪除）、AI 來源、用戶端金鑰（只顯示一次、可停用或重產、切換主持權限）、送出紀錄（完整提示與回覆）、帳號。

## 6. 測試（50 個，全綠）

| 檔案 | 驗證什麼 |
|---|---|
| `ParityTests` | C# 組出的提示和成品**逐字相同**：4 個情境、11 份提示，含收回、口頭禪、連續一來一往、請大家回應、限時、30 分鐘間隔、資料可見範圍、目標判定 |
| `IsolationTests` | 每個角色看不到別人的人格、記憶、交代、資料、內心獨白、自評；目標判定看不到私密內容；用戶端拿不到私密內容；用戶端之間互相看不到；收回的訊息只有看過的角色記得；刪除場次會一起刪掉 |
| `FloorTests` | 依意願選人、全員沉默、續聊上限與「繼續」、等真人回答時不插話、點名、自評去重、目標只通知不散會、externalId 去重、AI 全部失敗時暫停、長輪詢、多位真人 |
| `WebTests` | 沒登入就導到登入頁、API 要金鑰、每個管理頁都打得開、在主持頁試聊（含跨站標頭）、主持連結只開放那一場、角色包和成品互通、停用金鑰、problem+json |
| `SetupTests` | 精靈全流程（錯的連線字串、建表、管理員、AI 來源）；完成後匿名的人進不去 |
| `BackendTests` | 三種 AI 來源：用假的 HTTP 伺服器和假的 Claude Code 腳本（Windows 上略過腳本測試）、錯誤碼對應、逾時 |

- `TestFactory` 對每個測試類別建一個新的資料庫，結束後刪除；AI 換成 `FakeAi`，並關掉發言停頓（`Engine:Pacing=false`）。
- 對照資料重新產生的方式：`node tests/parity/make-fixtures.js <claudeartifactrepo>/apps/multi-role-chat/index.html tests/RoleStage.Server.Tests/Fixtures/parity.json`。目前的資料由成品 v1.1.0-beta.38 產生。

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

- 圖片：資料的附圖、訊息附圖、送圖片給模型。
- 旁觀模式（`wrapUp`）、耳語、觀察報告、記憶草稿：DESIGN 第 10 節的階段 4。
- `thinkLite`：欄位留著，介面沒有開放，因為各家來源沒有一致的作法。
- 角色版本紀錄：DESIGN 第 7 節列了 RoleVersions，還沒做。
- ChatNow 轉接層：階段 2，等擁有者驗收後才開始。
- 送出紀錄的保留期限設定：DESIGN 第 7 節有寫，還沒做，目前紀錄永久保留，刪除場次時一起刪。

## 9. 和成品不同、刻意的決定

- **系統訊息一律只給主持人看。** 成品在非受試模式下，系統訊息（例如「大家都選擇沉默」）是公開的，角色看得到。RoleStage 的用戶端（ChatNow）上的真人看不到這些訊息，所以照受試模式的作法，都不放進角色的提示。這點已經寫進 `decisions.md`。
- **點名時的提示用「輪到你發言了，請回應。」** 這是成品受試模式的寫法。原因是在 ChatNow 裡，主持人從主持頁點名，其他人看不到這個動作。
- **收回訊息時，「誰看過」以送出紀錄的時間判斷**：收回前被送過提示的角色就算看過。
- 輪流發言的「設定是否改過」以 `Stage.UpdatedAt` 判斷，對應成品的 `r.rev`。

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
