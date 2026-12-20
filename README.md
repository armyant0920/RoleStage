# RoleStage

多個 AI 角色在同一場對話中各自扮演、彼此隔離的伺服器。

- **直接開會**：在 RoleStage 的主持頁建立場次、和角色們對話，功能比照 claude.ai 成品「多角色模擬」（散會記憶、觀察報告、旁觀、附圖、邀請別人加入等）。
- **提供 API**：其他系統把對話送進來，RoleStage 決定哪個角色要開口、說什麼，再把發言送回去。第一個要串接的是 [ChatNow](https://github.com/armyant0920/ChatNow)：在群組加入 AI 角色，每個角色是一個機器人帳號。

- 技術：.NET 8、ASP.NET Core、EF Core、SQL Server（預設 LocalDB）
- AI 來源：OpenAI 相容服務（Ollama、內部模型等）、Anthropic API、Claude Code（訂閱）

## 目前進度

| 階段 | 內容 | 狀態 |
|---|---|---|
| 設計 | [docs/DESIGN.md](docs/DESIGN.md) | 已確認 |
| 0 | 專案骨架、初次設定精靈、AI 來源設定 | 完成 |
| 1 | 會議引擎與通用 API（[docs/API.md](docs/API.md)） | 完成 |
| 1+ | 比照成品的完整功能，可以直接在 RoleStage 上開會（DESIGN 第 12 節） | 完成，待驗收 |
| 2 | ChatNow 串接 | 未開始（驗收後） |

## 使用方法

### 啟動

- **Windows**：Visual Studio 打開 `RoleStage.sln`，按 F5（profile `RoleStage`，http://localhost:5280）。資料庫預設用 LocalDB；第一次啟動會自動建立，之後更新版本時也會自動套用新的資料表變更。
- **命令列**：`dotnet run --project src/RoleStage.Server`。
- **Linux／macOS**：沒有 LocalDB，先用 Docker 起一個 SQL Server，再用 `RoleStage-Docker` profile（連線字串已寫在 profile 裡）：

```bash
docker run -d --name rs-mssql -e ACCEPT_EULA=Y -e MSSQL_PID=Express -e 'MSSQL_SA_PASSWORD=RoleStage_Dev_Passw0rd!' -p 14334:1433 mcr.microsoft.com/mssql/server:2022-latest
```

```bash
dotnet run --project src/RoleStage.Server --launch-profile RoleStage-Docker
```

### 第一次：設定精靈與 AI 來源

打開網站會自動進 `/setup`：資料庫（Windows 留空就用 LocalDB）→ 管理員帳號 → AI 來源（可以先跳過）。

「AI 來源」頁可以設定多個來源，其中一個是預設：

- **OpenAI 相容**：Ollama（`http://localhost:11434/v1`）、vLLM、LM Studio、公司內部模型。
- **Anthropic**：填 API 金鑰。
- **Claude Code**：用本機已登入的 `claude` 指令（訂閱）。

每個來源可以設快速、一般、深思三種模型、同時呼叫上限與逾時；模型看得懂圖片時勾「模型看得懂圖片」，角色才會收到附圖。按「測試連線」確認接得通。金鑰加密存放，畫面只顯示末四碼。

### 角色庫

- **新增角色**：名字、別名、人格與背景、知識與技能、記憶、發言習慣、模型等級。
- **從對話紀錄建立角色**：貼上會議紀錄、群組聊天匯出或逐字稿，AI 辨識發言者、推斷每個人的設定；已在角色庫的人可以把新資訊整合進去，也可以同時開一場、把原對話放進面板讓角色接著聊。
- **角色包**：匯入「多角色模擬」成品匯出的角色包（快速匯入，或在「從對話紀錄建立角色」頁逐一決定新建、整合、覆蓋、略過）；勾選角色可以匯出，成品也能匯入。
- **版本紀錄**：每次編輯、匯入覆蓋、寫入記憶前自動存一版（最多 10 版），在編輯頁可以還原。

### 開會

1. 「場次」→「開新場次」（或直接按「面試」「情境演練」「認識新環境」範本，或「載入範例」）。
   場景設定可以填：場景、你的稱呼與身分、誰參與、資料（可以只給部分角色看、可以附圖）、每個角色的私下交代、自動續聊上限、等對方打完字的秒數、精簡思考、內心獨白、時間限制、檢查目標、AI 來源。勾「主持方旁觀」時角色之間自己對話，你只用旁白推進。
2. 進到主持頁：下方選「以你的稱呼發言」「旁白」或「代替某角色發言」，Enter 送出；可以貼上或拖進圖片。
   - 黃底是內心獨白，灰字是只有你看得到的系統訊息；角色發言旁的「這一輪」可以看這一輪問了誰、意願多高，點名字看送出的完整提示與洩漏檢查。
   - 右邊：每個角色的私下交代、靜音、點名、移出；場景、真人、資料、目標、前情提要。
   - 上方：暫停、繼續、檢查目標、場景設定、寫入記憶、觀察報告、匯出／另存、邀請、散會。
3. **邀請別人**：「邀請」→ 產生「參與者」連結（對方以真人身分加入、只看得到公開對話）或「觀察員」連結（代表一個角色，看得到他的私密內容，可以對他耳語）。對方用瀏覽器打開、填稱呼就能加入，不需要帳號；可以隨時撤銷。
4. **散會**：按「散會」後可以請角色以第一人稱寫記憶（可修改後寫入角色庫），也可以請角色寫觀察報告（指定對象與想了解的重點）。
5. **匯出**：「匯出／另存」可以下載可閱讀的對話（Markdown，勾選要不要含私密內容）、完整備份（和成品互通）、或用目前設定另存成新場次。

### 場次清單

「場次」頁可以搜尋、依進行中／已散會／封存篩選；勾選後批次匯出對話（多場打包成 zip）、完整備份、封存、刪除。下方可以匯入成品或 RoleStage 的完整備份。刪除就是真的刪：對話、私密內容、附圖與送出紀錄一起刪除。

### 請其他 AI 寫場景

「場次」頁下方的「匯入」旁有 **匯入引導**（`/stages/import-guide`）：把引導整段複製給其他 AI（可以勾選附上角色庫已有的角色名稱），再說明想要的場景。AI 會寫出一份 JSON，整段貼回「匯入」的文字框即可（前後的說明文字與 ```json 會自動去掉）。

- 檔案裡的新角色會同時建進角色庫，場景與開場對話建成新的場次，匯入後直接打開主持頁，可以接著聊。
- 角色庫已經有的同名角色預設沿用原本的設定；勾選「用檔案的設定更新」才會更新（更新前自動存一版）。
- 格式就是「多角色模擬」的完整備份格式，同一份檔案也能匯入成品。原稿在 [docs/import-guide.md](docs/import-guide.md)。

### 讓其他系統呼叫（API）

1. 「用戶端」→ 建立一個用戶端，複製金鑰（`rsk_…`，只顯示一次）。
2. 到 `/openapi`，按 Authorize 貼上金鑰，就可以直接試打。
3. 最基本的三個呼叫：

```
POST /api/stages                               建立場次（指定角色與真人）
POST /api/stages/{id}/messages                 真人說話（可以附圖）
GET  /api/stages/{id}/messages?after=0&wait=25 取得角色的發言（長輪詢）
```

完整說明見 [docs/API.md](docs/API.md)。

### 監控

- 「儀表板」：進行中的場次、近 24 小時的 AI 呼叫次數、失敗、tokens、各來源的平均秒數，以及最近的錯誤與洩漏警示。
- 「送出紀錄」：每一次呼叫 AI（角色發言、目標判定、前情提要、記憶、觀察報告、分析對話……）的完整提示、原始回覆、隨附的圖片、耗時與洩漏檢查。

## 開發

```bash
dotnet build
dotnet test
```

- 測試需要 SQL Server：Windows 預設用 LocalDB，其他平台預設連 `localhost:14334`（上面的 Docker 指令）；也可以用環境變數 `ROLESTAGE_TEST_DB` 指定（不含 Database，測試會自己建、自己刪）。
- 改了實體要加遷移：

```bash
dotnet ef migrations add 名稱 --project src/RoleStage.Data.SqlServer --startup-project src/RoleStage.Data.SqlServer
```
