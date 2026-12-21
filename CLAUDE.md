# RoleStage

多個 AI 角色在同一場對話中各自扮演、彼此隔離的伺服器。其他系統（第一個是 ChatNow）把對話送進來，RoleStage 把角色的發言送回去。
設計與分階段計畫在 `docs/DESIGN.md`，不明顯的決定與理由在 `docs/decisions.md`。

**一律用繁體中文（台灣用語）回覆擁有者**，包括計畫、問題、進度與總結。程式識別名稱與指令照原樣。

## 目前狀態

設計已確認（2026-12-20）。依 `docs/DESIGN.md` 第 10 節分階段實作，進度在 `README.md`。
擁有者驗收時改變方向：RoleStage 本身要比照成品做成完整的多角色模擬（DESIGN 第 12 節），新的提示一律和成品逐字對照（`ParityTests`）。
**接手先讀 `docs/handover.md`**：目前的狀態、下一步與要注意的地方。

## 技術與相容性

- .NET 8（`net8.0`、8.0.x 套件、C# 12），ASP.NET Core、EF Core 8、SQL Server（預設 LocalDB）。和 ChatNow 一致。
- 擁有者用 Windows + Visual Studio，打開 `RoleStage.sln` 按 F5 就要能跑，不需要額外步驟。
- 擁有者的 Visual Studio 用 **.NET 8 SDK** 建置。`global.json` 允許換成較新的 SDK，開發環境有 .NET 10 SDK 時會用 10，抓不到只有 .NET 8 編譯器才有的錯誤（例如 `Split([',', …])` 在 .NET 8 會判定模稜兩可）。
  推送前在副本把 `global.json` 改成 `{ "sdk": { "version": "8.0.x", "rollForward": "disable" } }`（x 換成機器上的 8.0 SDK 版本），建置整個方案並跑一次測試。
- 管理頁用 Razor Pages，不引入 npm／Node 工具鏈。
- 套件越少越好：擁有者公司的電腦連不到 nuget.org，只能用公司鏡像。新增套件前先想有沒有內建的作法。
- 不要加 repo 層級的 `nuget.config` 去清除或鎖定套件來源（ChatNow 試過，會讓只能連公司鏡像的機器無法還原）。
- 套件版本只能用公司內部來源（Weberp）有的版本：EF Core 與 Mvc.Testing 8.0.11、Swashbuckle 6.8.0、Test.Sdk 18.11.0、xunit 2.9.2、xunit.runner.visualstudio 4.0.1（和 ChatNow 的 `ERP` 分支相同）。完整清單在 `docs/packages.md`，升級前先確認內部來源有。
- `Microsoft.EntityFrameworkCore.Design` 平常不引用（會帶進內部來源不一定有的一串套件）。新增遷移時要設環境變數：`RoleStageEfTools=true dotnet ef migrations add 名稱 --project src/RoleStage.Data.SqlServer --startup-project src/RoleStage.Data.SqlServer`。
- 呼叫 AI 用 `HttpClient` 直接打 API，不用各家 SDK。

## 慣例（沿用 ChatNow）

- 使用者看得到的文字（介面、API 錯誤訊息、程式註解、commit 訊息）用繁體中文。
- 資料存取只用可攜的 EF Core；SQL Server 專屬的東西放在 `RoleStage.Data.SqlServer`。
- 不分大小寫的查詢用正規化欄位，不依賴資料庫定序。
- 時間一律 UTC（`TimeProvider`，不用 `DateTime.Now`）。
- API 錯誤用 problem+json，帶機器可判斷的 `code`。
- 權杖、密鑰、AI 金鑰加密存放（ASP.NET Data Protection），畫面只顯示末幾碼，不寫進記錄檔。
- 改了實體就加遷移，並保持模型快照同步。擁有者已經有資料庫，遷移只能往後加，不能改寫已發布的遷移。
- 前端是純 JS（`wwwroot/js`），改完用 `node --check` 檢查語法；伺服器測試不會跑到瀏覽器裡的程式。

## 隔離是這個專案的核心

- 每個角色每次呼叫只拿到它被允許看到的資訊；提示在伺服器組裝，用戶端從頭到尾拿不到私密內容。
- 改到提示組裝、資料可見範圍、內心獨白、自評、目標判定時，隔離測試必須全綠。
- 新增私密資訊的種類時，同時擴充洩漏檢查與測試。
- 每次送出的完整提示與原始回覆都留在送出紀錄，可以逐字核對。
- 刪除就是真的刪：刪除場次時，私密內容與送出紀錄一起刪掉。

## 和其他 repo 的關係

- **成品版**：`armyant0920/claudeartifactrepo` 的 `apps/multi-role-chat`（claude.ai 成品「多角色模擬」）。
  RoleStage 的引擎照它的行為移植，它是參照。**這個專案的任何工作都不能改動那個 repo 的程式、也不能發布或修改那些成品。**
- **ChatNow**：`armyant0920/ChatNow`。串接需要的 ChatNow 改動在 ChatNow repo 另開分支做，遵守 ChatNow 自己的 `CLAUDE.md`。
  RoleStage 只透過 ChatNow 公開的 REST API 與 Webhook 溝通，不讀 ChatNow 的資料庫。
- 角色包格式 `multi-role-chat-roles` v1 是和成品共用的交換格式，匯入匯出都要和成品互通。

## 測試資料

角色資料可能描述真實的人。測試、範例與文件一律用虛構的名字與內容，真實的角色資料不能進 repo。
