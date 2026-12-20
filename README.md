# RoleStage

多個 AI 角色在同一場對話中各自扮演、彼此隔離的伺服器。
其他系統把對話送進來，RoleStage 決定哪個角色要開口、說什麼，再把發言送回去。第一個串接的是 [ChatNow](https://github.com/armyant0920/ChatNow)：在群組加入 AI 角色，每個角色是一個機器人帳號。

- 技術：.NET 8、ASP.NET Core、EF Core、SQL Server（預設 LocalDB）
- AI 來源：OpenAI 相容服務（Ollama、內部模型等）、Anthropic API、Claude Code（訂閱）

## 目前進度

| 階段 | 內容 | 狀態 |
|---|---|---|
| 設計 | [docs/DESIGN.md](docs/DESIGN.md) | 草案，待確認 |
| 0 | 專案骨架、初次設定精靈、AI 來源設定 | 未開始 |
| 1 | 會議引擎與通用 API | 未開始 |
| 2 | ChatNow 串接 | 未開始 |
| 3 | 管理與監控頁 | 未開始 |
| 4 | 旁觀、耳語、觀察報告、記憶草稿 | 未開始 |
