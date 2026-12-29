# DeskHub MCP 與本機 IPC 規格（v1）

本文件定義 DeskHub 供 AI 工具（Antigravity、Claude Desktop、Codex、Cursor 等）串接使用的標準 MCP Server 與本機 IPC 契約。實作前以此為準。

---

## 1. 目標與非目標

### 目標
- 透過標準 **MCP（Model Context Protocol）`stdio` JSON-RPC 2.0** 暴露 DeskHub 的隨手記、任務、白板操作能力。
- DeskHub 執行中時透過 Named Pipe **即時更新 UI 與資料**，避免外部直接改檔被舊記憶體覆蓋。
- DeskHub 未執行時可安全 fallback 為 **離線 JSON 讀寫**，支援多 MCP 實例並發而不掉資料。
- 不讓 WPF 主程式 `DeskHub.csproj` 引入多餘外部套件（若第三方套件輕量且完全符合需求，有條件允許），維持純淨 `net10.0-windows`。

### 第一版不做（Non-Goals）
- 不開放修改 `settings.json`；唯一例外是 `apply_theme` 只寫入 `Theme`（使用中的主題）。
- 不開放 Google 日曆憑證、授權與手動同步控制。
- 不開放任意檔案系統路徑讀寫或上傳/覆寫 `attachments/`。
- 行程只能唯讀列出（`list_events`），不能新增或修改。
- 不開放刪除整塊白板（`delete_board`）或批次清空任務/隨手記。
- 不新增 `FileSystemWatcher`（避免無窮 reload 迴圈與檔案鎖定競態）。
- 不做 SSE / HTTP MCP transport（本機桌面應用一律 `stdio`）。

---

## 2. 專案結構

```text
DeskHub/
├── DeskHub.csproj        # WPF 主程式 (OutputType=WinExe)，排除 DeskHub.Core 與 DeskHub.Mcp
├── LocalIpcServer.cs     # Named Pipe 伺服器，跑在主程式背景執行緒
├── DeskHub.Core/         # 共用 classlib：DTO、色票常數、JSON 設定、原子寫入、驗證、revision hash
│   └── DeskHub.Core.csproj
└── DeskHub.Mcp/          # 獨立 Console 專案 (OutputType=Exe)：標準 MCP stdio server + offline fallback
    └── DeskHub.Mcp.csproj
```

`DeskHub.csproj` **必須**加上排除規則，避免 SDK 萬用字元誤編子專案：

```xml
<PropertyGroup>
  <DefaultItemExcludes>$(DefaultItemExcludes);DeskHub.Core\**;DeskHub.Mcp\**</DefaultItemExcludes>
</PropertyGroup>
```

---

## 3. 雙模讀寫與併發控制

### 3.1 名稱隔離（依資料目錄）
- `dataDir` = `DESKHUB_DATA_DIR`（若有設）否則 `%LOCALAPPDATA%\DeskHub`。
- `dirHash` = `SHA256(normalizedLowerDataDir)` 前 8 個 hex 字元。
- Named Pipe：`DeskHub.Control.{dirHash}`（預設權限 `PipeOptions.CurrentUserOnly`）。
- 離線資料鎖 Named Mutex：`Local\DeskHub.DataLock.{dirHash}`。
- 主程式單實例 Mutex：`DeskHub.single`（位於 `App.xaml.cs`，見下註）。

> 註：預設資料目錄沿用 `DeskHub.single`，才認得出舊版主程式；自訂資料目錄用 `DeskHub.single.{dirHash}`。

### 3.2 路由規則（每次 `tools/call`）
1. 嘗試連線 `DeskHub.Control.{dirHash}`，短逾時 **200ms**。
2. 連上 → 走 **`mode: "live-ipc"`**。
3. 連不上（`TimeoutException` / `IOException`）：
   - 檢查 `DeskHub.single` Mutex 是否存在：
     - **存在**（代表 DeskHub 正開著但正忙/卡住）→ **不可**降級寫檔，直接回 `isError: true`（`DeskHub is running but IPC is busy; please retry.`）。
     - **不存在**（代表 DeskHub 未執行）→ 進入 **`mode: "offline-file"`**。
4. `offline-file` 寫入流程：
   - 取得 `Local\DeskHub.DataLock.{dirHash}`（等待逾時 5 秒，失敗回 `isError: true`）。
   - 以與主程式一致的 `JsonSerializerOptions`（含 `JsonNumberHandling.AllowNamedFloatingPointLiterals`）讀取最新檔。
   - 執行驗證與修改。
   - 以原子寫入（寫 `{path}.tmp` → `File.Move(tmp, path, overwrite: true)`）寫回，遇 `IOException` 重試最多 3 次（退避 50ms / 150ms / 300ms）。
   - 釋放 Mutex。

### 3.3 執行緒安全（Live IPC）
- 參數驗證、Schema 檢查與只讀快照儘量在背景執行緒完成。
- 所有會修改 `Hub.Tasks` / `Hub.Notes` / `BoardStore` 的操作，一律透過：
  ```csharp
  await Application.Current.Dispatcher
      .InvokeAsync(action, DispatcherPriority.Background)
      .Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
  ```
- 若使用者正在拖曳或開啟 Modal 對話框導致逾時，回傳 `isError: true`（`UI thread busy; timed out after 5s.`）。
- 寫入完成後呼叫對應的 `Hub.Commit(ChangeSource.*)`，確保桌面層與工作站即時刷新。

---

## 4. 本機 IPC 協議（v1）

- 編碼：UTF-8，單行 JSON（`LF` 結尾，禁止 pretty-print 換行）。
- 單筆請求上限：1 MiB。

### 請求格式
```json
{
  "protocolVersion": 1,
  "requestId": "req-001",
  "cmd": "update_note",
  "args": { "id": "...", "colorTag": "amber" }
}
```

### 成功回應
```json
{
  "protocolVersion": 1,
  "requestId": "req-001",
  "ok": true,
  "data": { ... }
}
```

### 失敗回應
```json
{
  "protocolVersion": 1,
  "requestId": "req-001",
  "ok": false,
  "error": { "code": "NOT_FOUND", "message": "Note not found: xxx" }
}
```

- `protocolVersion` 不符 → 回 `ok: false`, `code: "PROTOCOL_MISMATCH"`，絕不硬執行。
- 標準錯誤碼：`PROTOCOL_MISMATCH`、`INVALID_ARGS`、`NOT_FOUND`、`REVISION_CONFLICT`、`UI_BUSY`、`LIMIT_EXCEEDED`、`INTERNAL_ERROR`。

---

## 5. MCP `stdio` 協議邊界

- **stdin / stdout**：嚴格一行一個 JSON-RPC 2.0 訊息，不可輸出 BOM、不可 pretty-print。
- **stderr**：唯一允許寫 log 的通道。預設只記 `error`；設環境變數 `DESKHUB_MCP_LOG=debug` 才輸出請求/耗時/mode。
- 必須正確處理的 JSON-RPC 方法：
  - `initialize`：回傳 `protocolVersion`（支援協商 `2025-03-26`，相容 client 傳入的 `2024-11-05`）、`capabilities: { tools: {} }`、`serverInfo: { name: "deskhub-mcp", version: "<DeskHub 版本>" }`。
  - `notifications/initialized`（及任何無 `id` 的 notification）：**不得**回傳 response。
  - `ping`：回傳空物件 `{}`。
  - `tools/list`：回傳下方所有工具定義與完整 JSON Schema。
  - `tools/call`：
    - 協定錯誤（JSON 解析失敗、未知 method、缺少 `params.name`）→ JSON-RPC `error` object。
    - 業務錯誤（找不到 ID、色票非法、revision 衝突、IPC 逾時）→ JSON-RPC 正常 `result`，但設 `isError: true` 與文字說明。
- 所有 `tools/call` 成功回應一律包含：
  - `mode`: `"live-ipc"` | `"offline-file"`
  - `warning`: 選填字串（例如資料檔損壞已自動備份、或離線模式提示）
- 為了省 token，最外層以下的欄位若是 `null`、`""`、`false` 或 `[]` 就不寫出來（數字 `0` 會保留）；下方列的是完整欄位。`revision` 依完整內容計算，不受影響。省略在 `DeskHub.Mcp` 端進行，Named Pipe 上仍是完整資料。

### 命令列（只能讀）

`DeskHub.Mcp.exe call <工具> [key=value ...]`：只接受 `list_*`、`get_*`、`search_*`，和 MCP 共用驗證、路由與回傳內容。

- 成功時 stdout 輸出一行 JSON、結束碼 `0`；失敗時 stderr 輸出 `代碼: 說明`、結束碼 `1`。導向管線或檔案時固定為 UTF-8。
- 不開放寫入：修改走 MCP，AI 工具才能逐項控管權限。

---

## 6. 色票鍵名與樂觀鎖（重要契約）

### 色票鍵名（勿跨元件混用）
- **隨手記（`NoteItem.ColorTag`）**：`"lavender"` | `"amber"` | `"mint"` | `"rose"` | `"sky"`（空字串 `""` 表示未指定，由 UI 預設）
  - 對應：`StickyBoardView.cs` 的 `Papers`
- **白板節點與群組（`BoardNode.ColorTag`）**：`""` | `"amber"` | `"sage"` | `"sky"` | `"rose"` | `"violet"`
  - 對應：`BoardGroups.cs` 的 `GroupColorTags`
- **任務（`TodoTask.ColorTag`）**：接受白板群組同組色票鍵名或 `""`。

> 所有工具的 `inputSchema.enum` 必須嚴格分離，並在工具 `description` 中明確註記「勿跨元件混用色票鍵名」。

### 樂觀鎖（`revision`）
- `revision` 為物件序列化正規化欄位後的 SHA256 前 12 個 hex 字元（無須修改既有 JSON 檔案結構）。
- `BoardData` 另額外回傳 `updatedAt`（ISO 8601）。
- 所有修改類工具皆支援選填 `expectedRevision`；不符時回傳 `REVISION_CONFLICT` 與目前最新 `revision`，提醒 AI 先重讀再修改。

---

## 7. 第一批 MCP Tools 規格

### 7.1 隨手記（Notes）

#### `list_notes`
- 參數：`query?: string`、`pinned?: boolean`、`colorTag?: NoteColorTag`、`includeArchived?: boolean (default false)`、`limit?: integer (1..200, default 100)`
- 回傳：`{ mode, count, notes: [{ id, title, content, pinned, archived, colorTag, createdAt, hasBoardPosition, revision }] }`
- 說明：隱藏 `X`/`Y`/`Rotation`/`ZIndex` 等畫布雜訊。

#### `create_note`
- 參數：`title?: string`、`content: string`、`colorTag?: NoteColorTag`、`pinned?: boolean`
- 回傳：`{ mode, note: { ...精簡欄位, revision } }`

#### `update_note`
- 參數：`id: string`、`title?: string`、`content?: string`、`colorTag?: NoteColorTag`、`pinned?: boolean`、`expectedRevision?: string`
- 規則：只覆寫有傳入的欄位；未傳入者維持原值。
- 回傳：`{ mode, note: { ...精簡欄位, revision } }`

#### `promote_note_to_task`
- 參數：`noteId: string`、`afterAction?: "keep" | "delete" (default "keep")`、`dueDate?: string (YYYY-MM-DD)`、`colorTag?: BoardColorTag`、`inBacklog?: boolean (default true)`
- 規則：復用 `NoteItem.ToTask()` 邏輯；空白隨手記不可轉換，回 `INVALID_ARGS`。預設 `"keep"` 保留原隨手記，避免誤刪。
- 回傳：`{ mode, task: { ... }, noteAction: "kept" | "deleted", noteId }`

---

### 7.2 任務（Tasks）

#### `list_tasks`
- 參數：`column?: 0 | 1 | 2`、`inBacklog?: boolean`、`inInbox?: boolean`、`source?: string`、`colorTag?: BoardColorTag`、`dueFrom?: string`、`dueTo?: string`、`query?: string`、`limit?: integer (1..200, default 100)`
- 回傳：`{ mode, count, tasks: [{ id, title, column, inBacklog, inInbox, source, sourceId, sourceUrl, dueDate, dueTime, completedAt, note, steps: [{ name, done }], colorTag, repeat, revision }] }`

#### `upsert_task`
- 參數：`id?: string`（有傳則更新，無傳則新增）、`title?: string`、`note?: string`、`column?: 0 | 1 | 2`、`inBacklog?: boolean`、`inInbox?: boolean`、`source?: string`、`sourceId?: string`、`sourceUrl?: string`、`dueDate?: string | null`、`dueTime?: string | null (HH:mm)`、`colorTag?: BoardColorTag`、`steps?: [{ name: string, done?: boolean (default false) }]`、`repeat?: "" | "daily" | "weekly" | "monthly" | "review"`、`expectedRevision?: string`
- 規則：新增時 `title` 必填；`dueTime` 要有截止日，清掉 `dueDate` 會一起清掉；`column` 變更時自動維護 `CompletedAt`（與 `TodoTask.SetColumn` 一致）。重複任務設成 `column: 2` 時記為完成一次，並回到 0、把 `dueDate` 推到下一次；同一天再設一次不會多跳。新增時若帶 `sourceId` 或 `sourceUrl`，會套用防重複比對。`source` 省略時存成 `mcp`；`sourceUrl` 只收 http/https。命中既有項目時不修改，回傳 `{ mode, created: false, duplicate: true, task }`。
- 回傳：`{ mode, created: boolean, duplicate?: boolean, task: { ...精簡欄位, revision } }`

---

### 7.3 白板（Boards）

#### `list_boards`
- 參數：`includeShelved?: boolean (default false)`
- 回傳：`{ mode, boards: [{ id, name, parentBoardId, shelved, updatedAt, nodeCount, edgeCount }] }`

#### `get_board`
- 參數：`boardId: string`
- 回傳：`{ mode, board: { id, name, parentBoardId, updatedAt, revision, nodes: [{ id, kind, title, content, colorTag, groupId, collapsed, done, linkedTaskId, childBoardId, url }], edges: [{ id, fromId, toId, fromAnchor, toAnchor, label }] } }`
- 說明：刻意精簡，預設不塞入大量 pixel 座標；若呼叫端需要座標，可選傳 `includeGeometry?: boolean (default false)`。
- `compact?: boolean (default false)`：只看內容用。節點為 `{ n, kind, title, content, group, done, childBoardId, url }`，`n` 是這次回傳的編號，`group` 是所屬群組的編號；連線是 `"1->2: 文字"`。編號不能用在 `apply_board_ops`；同時傳 `includeGeometry` 時不附座標。

#### `apply_board_ops`
- 參數：
  - `boardId: string`
  - `clientRequestId?: string`（供除錯/追蹤）
  - `atomic?: boolean (default true)`：`true` 時先驗證全部 ops，有任一錯誤即整批不套用；`false` 時採 best-effort 逐筆套用。
  - `expectedRevision?: string`
  - `ops: BoardOp[]`（上限 **100** 筆）
- 支援的 `op.type`：
  - `add_node`：`{ opId?, type, kind: "task"|"text"|"link"|"group", tempId?, title, content?, url?, colorTag?, groupId?, linkedTaskId?, x?, y? }`
  - `update_node`：`{ opId?, type, nodeId, title?, content?, url?, colorTag?, groupId?, collapsed?, done? }`
  - `delete_node`：`{ opId?, type, nodeId, cascadeEdges?: boolean (default true) }`
  - `connect`：`{ opId?, type, fromId, toId, fromAnchor?, toAnchor?, label? }`（支援引用同批 `add_node` 的 `tempId`）
  - `disconnect`：`{ opId?, type, edgeId?, fromId?, toId? }`
  - `group_nodes`：`{ opId?, type, groupId, nodeIds: string[] }`
- 安全限制：不允許透過 `add_node`/`update_node` 設定任意 `mediaPath` 或建立 `file`/`image` 節點。
- 回傳：`{ mode, clientRequestId?, boardId, updatedAt, revision, applied: [{ opId?, index, type, createdId? }], errors: [{ opId?, index, code, message }] }`

#### `auto_layout_board`
- 參數：
  - `boardId: string`
  - `scope?: "all" | "group" (default "all")`
  - `groupId?: string`（`scope="group"` 時必填）
  - `direction?: "lr" | "tb" (default "lr")`
  - `fixedNodeIds?: string[]`（不移動這些節點的位置，保留手動擺放）
  - `expectedRevision?: string`
- 規則：依有向連線做分層（DAG）或無連線網格排列，並自動計算 `group` 外框包覆範圍；**不改動任何語意欄位**。
- 回傳：`{ mode, boardId, movedCount, updatedAt, revision }`

---

#### `create_child_board`
- 參數：`boardId: string`、`nodeId: string`（不能是群組）、`expectedRevision?: string`
- 規則：節點已有子白板時回傳原本那塊，`created` 為 `false`。
- 回傳：`{ mode, created, boardId, name, parentBoardId, parentRevision }`

---

### 7.4 跨元件

#### `search_all`
- 參數：`query: string`（空白隔開的關鍵字要全部出現）、`limit?: 1..200`
- 回傳：`{ mode, count, results: [{ type: "task" | "note" | "board" | "node", id, title, excerpt, archived?, boardId?, boardName? }] }`

#### `delete_item`
- 參數：`type: "task" | "note"`、`id: string`、`expectedRevision?: string`
- 規則：先寫進 `trash.json` 才從原處移除，30 天內可在 DeskHub 還原；任務已同步到 Google 時會排定移除對應行程。可用 `undo_last_action` 復原。
- 回傳：`{ mode, type, id, movedToTrash }`

#### `list_events`
- 參數：`from?: string (YYYY-MM-DD，預設今天)`、`to?: string（含，最多 62 天）`、`limit?: 1..200`
- 規則：唯讀，讀取上次同步的快取，並依使用者勾選的日曆過濾；不含說明與會議連結。
- 回傳：`{ mode, count, events: [{ id, title, start, end, isAllDay, location }] }`

---

### 7.5 外觀主題（Themes）

內建 9 款主題唯讀（`DeskHub.Core/themes.json`）；自訂主題存在 `{dataDir}/themes/{themeId}.json`，一檔一款，只寫了部分值時其餘沿用 `basedOn` 的主題。

- 顏色鍵名即 XAML 資源名稱，共 39 個，格式為 `#RRGGBB` 或 `#AARRGGBB`；`RootBackground`、`ProgressCardBackground`、`InputBorderBrush` 另可用漸層 `"#色1 #色2 角度"`。`DialogPanel` 與 `DialogCard` 必須不透明。
- `contrastProblems` 列出對比不足的文字組合，只提醒、不拒絕。使用者設了自訂強調色時另附 `warning`。

#### `list_themes`
- 回傳：`{ mode, currentThemeId, themes: [{ id, name, subtitle, builtIn, swatches }] }`；不合法的主題檔會略過並列在 `warning`。

#### `get_theme`
- 參數：`themeId?: string`（預設為使用中的主題）
- 回傳：`{ mode, theme: { id, name, subtitle, builtIn, colors, radius, borderWidth, font, revision }, contrastProblems, colorGuide }`；`colorGuide` 是每個顏色鍵名的用途，`save_theme` 的 schema 不再逐一列出。

#### `save_theme`
- 參數：`themeId?`（有傳則修改自訂主題，無傳則新增）、`basedOn?`、`name?`（新增時必填）、`subtitle?`、`colors?`、`radius?`（`root`/`card`/`column`/`control`/`day`/`pill`，0..40）、`borderWidth?`（0..4）、`font?`、`expectedRevision?`
- 規則：只覆寫有傳入的值；任何值不合法就整份不存。修改使用中的主題會立即重新套用。
- 回傳：`{ mode, created, theme, contrastProblems }`

#### `apply_theme`
- 參數：`themeId: string`
- 回傳：`{ mode, currentThemeId, contrastProblems }`

---

### 7.6 AI 操作復原（Undo）

紀錄存在 `{dataDir}/action_undo.json`，上限 50 步，離線與即時模式共用。涵蓋隨手記、任務、白板的新增、修改與刪除，以及 `apply_board_ops` 連帶改到的任務；`create_child_board` 和主題不在內。

- 只還原 AI 改得到的欄位；附件、專注時間和 Google 行程對應維持現況。
- 復原「新增」時，該項目移到回收桶。復原「刪除」時放回原處，並從回收桶移除。
- 內容在那筆操作之後又改過或已刪除時，什麼都不動並回傳 `REVISION_CONFLICT`。只有使用者能在 DeskHub 的系統匣或設定確認後強制復原。

#### `list_undo`
- 參數：`limit?: integer (1..50, default 20)`
- 回傳：`{ mode, count, entries: [{ id, timestamp, tool, summary, boardId, taskCount, noteCount }] }`，新的在前。

#### `undo_last_action`
- 參數：`id?: string`（省略時復原最新一筆）
- 回傳：`{ mode, undone: { ...同上 }, remainingCount }`；沒有可復原的紀錄時回傳 `NOT_FOUND`。

---

## 8. 安全與限制

| 項目 | 限制 |
|---|---|
| Named Pipe ACL | `PipeOptions.CurrentUserOnly`（僅目前 Windows 使用者） |
| 單次 IPC 訊息大小 | ≤ 1 MiB |
| `apply_board_ops` 單次筆數 | ≤ 100 |
| `content` / `note` 單欄長度 | ≤ 20,000 字元 |
| `title` 單欄長度 | ≤ 200 字元 |
| `steps` 單任務上限 | ≤ 100 筆 |
| 刪除操作 | 無 `delete_board`；`delete_item` 只移到回收桶；`promote_note_to_task` 預設 `keep` |

---

## 9. 打包與 AI 工具掛載

- 與 `DeskHub.exe` 放在同一個資料夾發行，`Updater` 會一起更新。
- 通用設定範例（Antigravity / Claude Desktop / Codex / Cursor）：

```json
{
  "mcpServers": {
    "deskhub": {
      "command": "C:\\你的資料夾\\DeskHub\\DeskHub.Mcp.exe"
    }
  }
}
```

---

## 10. 驗證矩陣（Done 定義）

1. **單元 / 契約測試（`DeskHub.Core`）**：
   - 隨手記與白板色票鍵名驗證與分流。
   - `NoteItem` 含 `NaN` 座標來回序列化不拋錯。
   - `revision` 雜湊穩定性與衝突偵測。
   - `apply_board_ops` `atomic: true` 失敗時不留半成品、`tempId` 連線解析正確。
2. **Live IPC 測試**：
   - 啟動隔離 `DESKHUB_DATA_DIR` 的 DeskHub。
   - 跑 stdio JSON-RPC 腳本：`initialize` → `notifications/initialized`（確認無回傳）→ `ping` → `tools/list` → 隨手記/任務/白板增改與 `auto_layout_board`。
   - 確認回傳皆為 `mode: "live-ipc"`，且 `DeskHub.exe --selftest` 通過。
3. **Offline Fallback 與併發測試**：
   - 關閉 DeskHub，確認回傳 `mode: "offline-file"`。
   - 同時啟動兩個 `DeskHub.Mcp.exe` 寫入不同隨手記，確認最終 `notes.json` 兩筆都在、無 JSON 損壞。
   - 驗證「`DeskHub.single` 存在但 Pipe 不通」時**回傳錯誤**而非 fallback 寫檔。
4. **跨 Client 實測**：
   - 在 Antigravity、Claude Desktop、Codex 各掛載一次，驗證工具列表載入正常、錯誤回傳格式無協定警告。
