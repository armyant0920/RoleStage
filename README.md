# RoleStage

多個 AI 角色在同一場對話中各自扮演、彼此隔離的伺服器。
其他系統把對話送進來，RoleStage 決定哪個角色要開口、說什麼，再把發言送回去。第一個串接的是 [ChatNow](https://github.com/armyant0920/ChatNow)：在群組加入 AI 角色，每個角色是一個機器人帳號。

- 技術：.NET 8、ASP.NET Core、EF Core、SQL Server（預設 LocalDB）
- AI 來源：OpenAI 相容服務（Ollama、內部模型等）、Anthropic API、Claude Code（訂閱）

## 目前進度

| 階段 | 內容 | 狀態 |
|---|---|---|
| 設計 | [docs/DESIGN.md](docs/DESIGN.md) | 已確認 |
| 0 | 專案骨架、初次設定精靈、AI 來源設定 | 完成，待驗收 |
| 1 | 會議引擎與通用 API（[docs/API.md](docs/API.md)） | 完成，待驗收 |
| 2 | ChatNow 串接 | 未開始（驗收後） |
| 3 | 管理與監控頁 | 第一版已隨階段 0–1 完成 |
| 4 | 旁觀、耳語、觀察報告、記憶草稿 | 未開始 |

## 使用方法

### 啟動

- **Windows**：Visual Studio 打開 `RoleStage.sln`，按 F5（profile `RoleStage`，http://localhost:5280）。資料庫預設用 LocalDB，第一次啟動會自動建立。
- **命令列**：`dotnet run --project src/RoleStage.Server`。
- **Linux／macOS**：沒有 LocalDB，先用 Docker 起一個 SQL Server，再用 `RoleStage-Docker` profile（連線字串已寫在 profile 裡）：

```bash
docker run -d --name rs-mssql -e ACCEPT_EULA=Y -e MSSQL_PID=Express -e 'MSSQL_SA_PASSWORD=RoleStage_Dev_Passw0rd!' -p 14334:1433 mcr.microsoft.com/mssql/server:2022-latest
```

```bash
dotnet run --project src/RoleStage.Server --launch-profile RoleStage-Docker
```

### 第一次：設定精靈

打開網站會自動進 `/setup`：

1. **資料庫**：Windows 留空就用 LocalDB；其他情況填 SQL Server 連線字串。可以先按「測試連線」。連線字串存在執行目錄的 `appsettings.Local.json`（不進版本控制）。
2. **管理員**：帳號與密碼（至少 8 個字元）。
3. **AI 來源**：可以先跳過，之後到「AI 來源」頁設定。

### AI 來源

「AI 來源」頁可以設定多個來源，其中一個是預設：

- **OpenAI 相容**：Ollama（`http://localhost:11434/v1`）、vLLM、LM Studio、公司內部模型。
- **Anthropic**：填 API 金鑰。
- **Claude Code**：用本機已登入的 `claude` 指令（訂閱）。

每個來源可以設快速、一般、深思三種模型，以及同時呼叫上限與逾時。儲存前可以按「測試連線」。金鑰加密存放，畫面只顯示末四碼。

### 角色庫

- 「角色庫」頁可以直接新增角色，或匯入「多角色模擬」成品匯出的角色包（`multi-role-chat-roles` v1，選檔案或貼上 JSON）。
- 勾選角色可以匯出成同樣格式，成品也能匯入。

### 試聊與主持頁

1. 「場次」→ 勾選角色 → 「建立並打開主持頁」。
2. 主持頁左邊是對話：下方選「以真人發言」「旁白」或「代替某角色發言」。黃底是內心獨白，灰字是只有主持人看得到的系統訊息。
3. 右邊可以寫每個角色的私下交代（只有那個角色看得到）、靜音、點名、加入或移出角色，設定場景、資料（可以只給特定角色看）、目標與限時。
4. 角色發言旁的「這一輪」會列出這一輪問了哪些角色、各自的意願；點名字可以看送出的完整提示與原始回覆，以及洩漏檢查的結果。

### 讓其他系統呼叫（API）

1. 「用戶端」→ 建立一個用戶端，複製金鑰（`rsk_…`，只顯示一次）。
2. 到 `/openapi`，按 Authorize 貼上金鑰，就可以直接試打。
3. 最基本的三個呼叫：

```
POST /api/stages                               建立場次（指定角色與真人）
POST /api/stages/{id}/messages                 真人說話
GET  /api/stages/{id}/messages?after=0&wait=25 取得角色的發言（長輪詢）
```

完整說明見 [docs/API.md](docs/API.md)。

### 監控

- 「儀表板」：進行中的場次、近 24 小時的 AI 呼叫次數、失敗、tokens、各來源的平均秒數，以及最近的錯誤與洩漏警示。
- 「送出紀錄」：每一次呼叫 AI 的完整提示、原始回覆、耗時與洩漏檢查。刪除場次時一起刪除。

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
