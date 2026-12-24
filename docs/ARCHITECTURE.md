# DeskHub 架構（C# WPF / .NET 10）

> **僅供歷史參考。** 這是 2026 年 12 月初的設計構想，部分內容已和目前做法不同。現況請看 [README](../README.md)。

獨立 app，不改 KuroCat；靈動島用 Islet 的修改版（Atoll 已棄用）。不寫手機 app、不架伺服器。

> 2026-12-07：同步暫停。代辦先存本機 `todo.json`，下面「登入」「代辦」與第 0 步等恢復同步時再用。Microsoft 版實作在 commit fabd23e。

```
Samsung 提醒事項 ── Microsoft To Do ──Graph API──┐
Samsung 行事曆   ── Google 日曆     ──API────────┤ DeskHub ─┬─ 狀態檔 ──> KuroCat
                                    本機 JSON ───┘          └─ 本機 HTTP ─> Islet
```

| 功能 | 資料來源 |
|---|---|
| 代辦看板（待處理／進行中／已完成） | Microsoft To Do |
| 月／週曆 | Google 日曆 |
| 活動紀錄 | Google「活動紀錄」日曆 |
| 喝水／飲料 | 本機 JSON |

## 視窗：桌面上、其他視窗之下

- `WindowStyle=None`、`AllowsTransparency=True`，不置頂。
- 攔截 `WM_WINDOWPOSCHANGING`，固定在 `HWND_BOTTOM`。
- 把視窗的 owner 設成 `Progman`，讓 `Win+D` 後仍留在桌面（需在本機實測）。
- **不用** `SetParent` 到 `WorkerW`：那一層在桌面圖示底下，收不到滑鼠點擊；Windows 11 24H2 起桌面視窗結構也改過。
- 不開滑鼠穿透，Hub 需要能點。

## 登入

| | 套件 | Token 保存 |
|---|---|---|
| Microsoft | `Microsoft.Identity.Client` | 加 `Microsoft.Identity.Client.Extensions.Msal`（MSAL 預設不落地保存） |
| Google | `Google.Apis.Calendar.v3` | 預設 `FileDataStore` 是明文，要自寫 `IDataStore` 用 DPAPI 加密 |

- 兩邊都走系統瀏覽器 + localhost 回呼。
- 事前要在 Microsoft Entra 與 Google Cloud 各註冊一個桌面 app。
- Google 專案要設為正式發布，否則 refresh token 7 天過期。
- 遇到授權失效要能重新跳登入。

## 代辦

- 欄位對應 `status`：`notStarted`、`inProgress`、`completed`。API 另有 `waitingOnOthers`、`deferred`，一律顯示在「待處理」，不改寫。
- 子任務對應 `checklistItems`。
- 只更新有改動的欄位（PATCH），避免蓋掉手機的修改。

## 喝水／飲料

- 以日期為 key 存 JSON，跨日自然歸零，歷史保留。
- 當天第一次達標：寫一筆活動紀錄事件、KuroCat 寫 `done`。用旗標避免重複寫入。

## 串接

- KuroCat：寫 `%LOCALAPPDATA%\KuroCat\agent-states\deskhub`，內容 `waiting_approval deskhub` 或 `done deskhub`。
- Islet（Electron，MIT，需保留版權聲明）：已知入口只有給 Claude Code 的 `127.0.0.1:47321/claude`（有驗證，細節未讀）。第 4 步決定沿用，或在修改版加一個自己的入口。
- Islet 中文化：介面字串寫死在 HTML/JS。用一個字典腳本在畫面上替換，少改原檔，方便跟進上游更新。

## 順序

0. 實測手機同步（下方清單）。
1. 桌面層視窗（先驗證可點擊、`Win+D` 不消失）+ 代辦。
2. 月／週曆。
3. 喝水／飲料 + 活動紀錄。
4. KuroCat、Islet 通知。
5. （之後再說）手機勾「喝水 2000ml」重複任務 → 桌面拉滿。

## 第 0 步實測清單

在 Samsung 提醒事項開啟「與 Microsoft To Do 同步」後：

- [ ] 電腦新增一筆 → 手機看得到
- [ ] 電腦勾完成 → 手機跟著完成
- [ ] 手機勾完成 → 電腦跟著完成
- [ ] 子項目雙向都看得到
- [ ] 把任務設成 `inProgress`（可用 Graph Explorer），手機改標題後 `status` 是否還在

雙向失敗 → 改用 Google Tasks。`status` 被洗掉 → 「進行中」改存本機 JSON。子項目不同步 → 子任務只在桌面使用。
