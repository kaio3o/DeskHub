# DeskHub

一個貼在 Windows 桌面上的個人專案工作站與桌面看板，集中顯示月曆、待辦看板、時間線、專案白板和隨手記紙條牆。資料存在本機，不需登入；Google 日曆同步是選用功能。

桌面層視窗固定在桌面最底層（其他視窗之下，按 `Win+D` 也不會消失），右上角可隨時開啟獨立的工作站視窗，且桌面看板與工作站視窗（含所有分頁與彈窗）即時共用同一套 9 款外觀主題。

也可以讓 Claude、Codex、Cursor、Antigravity 等 AI 工具直接整理任務、隨手記和白板，或調整主題配色，設定方式見[讓 AI 工具操作 DeskHub](#讓-ai-工具操作-deskhubmcp)。

## 畫面預覽

### 桌面層看板
![桌面層看板](docs/screenshots/desktop.png)

### 工作站：時間線首頁
![工作站時間線](docs/screenshots/workspace-timeline.png)

### 工作站：專案白板（貝茲連線、任務連動與深層子白板）
![工作站專案白板](docs/screenshots/workspace-board.png)

### 工作站：隨手記紙條牆
![工作站隨手記紙條牆](docs/screenshots/workspace-sticky.png)

## 技術亮點

- **零第三方 NuGet 依賴**：只用 .NET 10、WPF 與 Windows 內建 API，動畫、白板、OAuth 和 JSON 存檔都是自己寫的。
- **桌面層視窗**：以 Win32 把視窗固定在 `HWND_BOTTOM`，owner 設為 `Progman`，按 `Win+D` 也留在桌面上，而且照常能點（[DesktopLayer.cs](DesktopLayer.cs)）。
- **手寫 Google OAuth**：PKCE 授權流程與日曆 API 都直接用 `HttpClient`，憑證以 Windows DPAPI 加密保存（[GoogleCalendarService.cs](GoogleCalendarService.cs)）。
- **自製無限白板**：以 `MatrixTransform.Inverse` 換算座標，支援縮放、平移、吸附、群組、復原和可一直往下鑽的子白板（[CanvasBoardView.cs](CanvasBoardView.cs)）。
- **主題對比自動校正**：9 款主題同時套用到所有視窗，自訂強調色和底色太接近時會自動調整（[ThemeManager.cs](ThemeManager.cs)）。
- **內建自我測試與截圖**：`--selftest` 檢查存檔、語法解析、白板演算法和主題對比；`--screenshot <資料夾>` 用範例資料產生上面的畫面。

## 更新紀錄

### v2.2.0

- **讓 AI 工具操作 DeskHub**：新增 `DeskHub.Mcp.exe`，Claude、Codex、Cursor、Antigravity 等支援 MCP 的工具可以讀寫隨手記、任務和白板，也能自動排列白板。DeskHub 開著時畫面即時更新。
- **自訂主題**：可以請 AI 調整配色、圓角和字型，或自己寫主題檔；內建的 9 款不會被改動。
- 在工作站修改隨手記後，桌面層會跟著更新。
- 存檔時檔案短暫被其他程式占用，會自動重試。

### v2.1.1

- 修正在白板編輯連動任務時，會蓋掉看板上新備註的問題；節點卡片與搜尋也改用任務目前的備註。
- 修正隱藏的 Google 日曆仍出現在桌面層與行程提醒的問題。
- 修正淺色主題下，工作站的最小化與最大化按鈕滑過後看不見的問題。
- 便利貼打字停下來就會存檔，關閉工作站時也會再存一次。
- 「連同下游一起移除」會一併移除收合群組裡的節點。
- 背景同步與拖曳任務不再重畫便利貼；多行筆記不再於啟動時被拆開。
- 白板搜尋按 Enter 會依序跳到每一筆結果，並顯示目前是第幾筆；白板的待辦清單支援和桌面層相同的輸入語法。
- 設定新增「檢查更新」，可以直接在程式裡更新，不必再手動下載。
- 左鍵點系統匣圖示改為開啟工作站；中斷 Google 連結前會先確認。

### v2.1.0

- 白板群組、快速收進子白板、可收起的白板分頁、重新設計的待辦清單，以及自訂強調色。

### v2.0.0

- **獨立工作站視窗（延後載入）**：從桌面層右上角「開啟工作站」或系統匣開啟，具備可拖拉展開／收合的側邊欄與迷你月曆；五個空間（時間線、任務看板、整月日曆、專案白板、隨手記）按需具現化，降低常駐記憶體佔用。
- **時間線**：連續滾動檢視過去與未來日程，顯示日曆行程、待處理、進行中、逾期與已完成任務，支援快速定位今天與月曆跳轉。
- **專案白板與深層子白板**：
  - 無限點陣畫布（中鍵／Space 平移、滾輪縮放、`MatrixTransform.Inverse` 座標轉換）。
  - 節點四邊獨立高層級錨點拖曳拉出貝茲曲線，放開於空白處即彈出快建子節點面板，支援 `task` / `text` / `link` / `file` / `image`。
  - 每個任務卡片皆可點「子白板」鑽入更深層的獨立白板（附麵包屑返回上層），不把所有子項目堆在同一層。子白板的名稱跟著它的節點；節點移除後子白板不再出現，檔案會留著，復原時接得回來。
  - 群組：把節點框在一起，標題列拖曳時整組移動，可收合成摘要卡、換色、複製，或轉成子白板。選取節點後按 `Ctrl+G` 成組、`Ctrl+B` 收進新的子白板；把節點或群組拖到任務卡片上放開，就會收進那張卡片的子白板。
  - 下方的「待辦」會打開清單：依截止日排序，可以新增（語法和桌面層輸入列相同，預設放進待辦池）、勾選完成，點一下或拖到畫布上就放上白板；桌面層的任務也能直接拖進來。
  - 分頁按右鍵可以重新命名、建立副本、換順序、刪除，或「收起來」；收起的白板從分頁列右邊的「已收起」再打開。
  - 節點按右鍵可以換色、標記完成、改截止日、移出群組、移回上一層或移到其他白板；連線按右鍵可以插入任務、反轉或斷開。
  - 支援多選框選、對齊吸附、複製貼上（`Ctrl+C/V` 貼圖／網址）、拖入本機檔案至 `attachments/`（GUID 命名＋未引用附件清理）、`Ctrl+Z` 復原與環狀參照安全的子樹刪除。
- **隨手記紙條牆**：點陣自由畫布便利貼，支援拖曳、四角縮放、換色、置頂、一鍵轉待辦任務，與桌面層共用 `notes.json`。
- **9 款主題全域同步**：工作站視窗、5 個分頁、浮動工具列、右鍵選單與彈窗全面同步桌面層 9 款主題（含深色、淺色手帳、像素與透明 HUD 對應底色）。設定可以自訂強調色，和底色太接近時會自動加深或調亮，確保文字看得清楚。
- **全新去背小熊貓圖示**：多尺寸（16～256 px）`app.ico` 套用至執行檔、工作列與系統匣。
- **系統與存檔強化**：`Hub.Changed` 統一派發至 UI 執行緒並帶變更來源標記防重入；設定新增「關閉工作站時隱藏至背景／保留快取」開關；多螢幕拓樸位置各自記憶。

## 下載與安裝

1. 到 [Releases](https://github.com/kaio3o/DeskHub/releases/latest) 下載 `win-x64.zip` 壓縮檔。
2. 解壓縮到固定的資料夾，執行 `DeskHub.exe`。不需要另外安裝 .NET。

支援 Windows 10／11（x64）。程式沒有數位簽章，第一次執行時 Windows SmartScreen 可能會跳出警告；確認檔案是從上面的頁面下載後，按「其他資訊」→「仍要執行」。

## 從原始碼建置

- [.NET 10 SDK](https://dotnet.microsoft.com/download)

```powershell
dotnet run -c Release
```

發佈成單一執行檔（不需另外安裝 .NET），輸出到 `publish\DeskHub.exe`：

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
```

MCP 伺服器也發佈到同一個資料夾：

```powershell
dotnet publish DeskHub.Mcp -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=none -o publish
```

版本號在 [Directory.Build.props](Directory.Build.props)。要讓「檢查更新」找得到新版，GitHub Release 的標籤要是 `v2.2.0` 這種格式，附件是把 `publish` 裡的檔案直接壓在最上層、檔名以 `win-x64.zip` 結尾的壓縮檔，而且 repo 必須是公開的。

## 畫面

**左欄**
- **月曆**：週一開頭，今天以主題色標示。
  - 日期下的圓點依類型上色，以預設主題為例：
    - Google 行程：該日曆本身的顏色。
    - 逾期：紅色。
    - 進行中：主題色。
    - 截止：黃色。
    - 已完成：綠色。
  - 滑鼠停在某一天，會預覽當天的行程與任務。
  - 點某一天，右欄就切換到那天的行程。
  - 在月曆上捲動滑鼠滾輪換月份，點月份標題回到今天。
  - 把任務卡片拖到某一天，截止日就設成那天。
- **待辦池**：沒有期限的任務，項目之間有分隔線。要開始做時，拖進右邊看板；看板上的卡片也能拖回這裡。
- **隨手記**：一則一項。
  - 每頁放得下幾則就顯示幾則；在上面捲動滑鼠滾輪就能翻頁，下方有頁碼。
  - 點空白處或「＋」新增一則，點某一則可以編輯。
  - 編輯時，Enter 完成並接著新增下一則；Esc 取消；清空內容就會刪除這則。
  - 滑鼠移到某一則會出現「→ 轉任務」，按下後這則會加進待辦池。右鍵選單可以編輯、插入或刪除。
  - 內容會自動儲存。

**右欄**
- **日期與同步狀態**：「已同步 Google 日曆」按一下會立即同步；還沒連結時，按一下會開啟設定。
- **行程**：所選日期的 Google 行程，點一下會在瀏覽器開啟。
  - 這一列高度固定，有沒有行程都不會推動看板。
  - 行程太多時，用滑鼠滾輪左右捲動。
- **看板**：待處理、進行中、已完成三欄，卡片可以跨欄拖曳。
  - 「已完成」只顯示今天完成的項目，較早的可以在工作站的看板查看。
  - 取消勾選，會把項目移回待處理。
  - 點一下卡片，會在工作站開啟這個任務的白板。
  - 右鍵可以移回待辦池、設定或清除截止日、改名、刪除。
- **輸入列**：按 Enter 或「送出」新增，輸入時下方會即時顯示解析結果。
  - 打出 `!`、`#`、`@` 會跳出選項清單：↑↓ 選擇，Tab 或 Enter 套用，Esc 關閉。
  - 輸入列下方的提示列，會顯示語法說明與操作結果。

  | 寫法 | 效果 |
  |---|---|
  | `!今天`、`!明天`、`!下週五`、`!12/18` | 設定截止日（也可以按「今天」或截止日按鈕選日期） |
  | `#待處理`、`#進行中` | 放進看板的哪一欄（預設：待處理） |
  | `#待辦池`、`#backlog` | 放進待辦池 |
  | `#記`、`#隨手記` | 存成隨手記，不建立任務 |
  | `@15:00`、`@15:00-16:30`、`@明天14:00` | 建立 Google 日曆行程，不會新增任務。沒寫結束時間就是一小時（也可以按行程按鈕） |

## 工作站視窗

桌面層右上角按「開啟工作站」（或系統匣選單）會開啟獨立視窗。左側邊欄拖右緣的把手拉開或收起，只有這兩種寬度，下次開啟會記得。拉開後看得到頁面名稱與月曆：點日期會到時間線的那一天，點月份標題會看整個月。

- **時間線**：一天一列的連續日程，往上往下都能一直滑；上下緣會半透明露出前後幾天。上方只有「上個月」和「今天」。
- **看板**：與桌面層同一份任務，多了待辦池、備註、步驟、所在白板與完整的已完成紀錄。拖曳換欄，點一下任務會開啟它所在的白板（桌面層的看板卡片也一樣）；還沒有白板時會先問要放哪一塊。
- **白板**：畫布鋪滿整頁，操作列在下方，鍵盤圖示列出所有快速鍵。拖曳空白處可框選，多選後會出現對齊列。拖曳節點四邊的圓點可連線，拖曳四個角落改變大小。拖曳節點時會出現對齊線並吸附，按著 Ctrl 拖曳會拖出副本。移除節點不會詢問，按 Ctrl+Z 復原。滾輪縮放，中鍵或 Space 拖動畫布。
- **隨手記**：便利貼牆，與桌面層共用同一份資料。點文字直接編輯，最上面一行可以加標題，沒加就顯示時間；拖曳紙張移動，拖曳四個角落改變大小。滑鼠移上去會出現轉任務、換色、置頂和刪除。

切換與滾動動畫跟隨 Windows「動畫效果」設定，關閉後會直接切換。工作站視窗與所有分頁／彈窗即時同步桌面層的 9 款主題配色。

## 操作與設定

- **右鍵選單**：在視窗空白處按右鍵，可以：
  - 鎖定或解鎖位置。
  - 「對齊到」四個角落、上下置中或正中央。
  - 還原預設位置。
  - 開啟設定。
  - 結束 DeskHub。
- **系統匣**：左鍵點圖示開啟工作站，右鍵選單可以開啟工作站、開啟設定、傳送測試通知、鎖定位置、還原預設位置、結束 DeskHub。
- **位置**：
  - 解鎖後可以拖曳空白處移動視窗，拉右下角調整大小；解鎖期間外框會改成主題色。
  - 拖曳或調整大小時，靠近螢幕邊緣、16 px 留白處或中線會自動吸附，提示列會顯示對齊到哪裡。
  - 鎖定時會記住目前位置，每種螢幕配置各自記住。
- **設定視窗**：
  - **外觀主題**：9 款，點卡片立即套用。
    - 風格樣式：皇家紫金毛玻璃（預設）、溫柔粉彩手帳風、復古 16 位元像素 RPG、Google Material You。
    - 精選主題：午夜深海、溫潤手札紙、森林苔蘚與鼠尾草、極簡黑曜石。
    - 透明 HUD：Rainmeter 全透明 HUD。
  - **Google 帳號授權**：填入 Client ID／Client Secret，或匯入從 Google Cloud 下載的憑證 JSON，再按「連結帳號」。
  - **同步選項**：有截止日的任務是否同步到 Google 日曆，以及要在 DeskHub 顯示哪些日曆。
  - **啟動與資料管理**：
    - 開機自動啟動。
    - 右下角提醒通知，可以按「測試」預覽。
    - 刪除前是否確認。
    - 開啟資料夾。
    - 檢查更新：從 GitHub Releases 下載新版，核對 SHA-256 後替換檔案並重新啟動，資料會保留。
- **Google 同步**：有截止日的任務會變成 Google 日曆的全天行程。每 10 分鐘自動同步一次，也可以手動同步。
- **通知**：出現在右下角，樣式跟著主題。12 秒後自動關閉，滑鼠停在上面時不會關；點通知會跳到那一天。
  - 行程開始前 10 分鐘提醒。
  - 每天早上 9 點後，提醒今天截止或已逾期的任務。
- **結束**：右鍵選單或系統匣選「結束 DeskHub」，或按 Alt+F4。

### 設定 Google 日曆

1. 在 [Google Cloud Console](https://console.cloud.google.com/) 建立專案，並啟用 Google Calendar API。
2. 建立 OAuth 用戶端，類型選「電腦版應用程式」，再下載憑證 JSON。
3. 到 DeskHub 設定按「匯入憑證 JSON...」，然後按「連結帳號」，在瀏覽器完成授權。

若 OAuth 同意畫面停在「測試」狀態，refresh token 7 天後會過期；改成正式發布就不會。

## 讓 AI 工具操作 DeskHub（MCP）

`DeskHub.Mcp.exe` 是標準的 MCP `stdio` 伺服器，讓 Claude Desktop、Codex、Cursor、Antigravity 等工具讀寫隨手記、任務和白板，也能調整外觀主題。它和 `DeskHub.exe` 放在同一個資料夾，把完整路徑加進 AI 工具的設定就能用。

**Claude Code**

```powershell
claude mcp add --scope user deskhub -- "C:\你的資料夾\DeskHub\DeskHub.Mcp.exe"
```

**Codex**

```powershell
codex mcp add deskhub -- "C:\你的資料夾\DeskHub\DeskHub.Mcp.exe"
```

**Claude Desktop、Cursor、Antigravity** 在 MCP 設定檔加入（反斜線要寫兩個）：

```json
{
  "mcpServers": {
    "deskhub": { "command": "C:\\你的資料夾\\DeskHub\\DeskHub.Mcp.exe" }
  }
}
```

重新啟動 AI 工具後，問它「列出我的 DeskHub 白板」，有列出來就是設定成功。其他用法例如：

- 「把這份會議紀錄整理成任務，放進待辦池」
- 「在專案白板上畫出這個功能的流程，再自動排列」
- 「以午夜深海為底，做一款薄荷綠的主題並套用」

| 類別 | 工具 |
|---|---|
| 隨手記 | `list_notes`、`create_note`、`update_note`、`promote_note_to_task` |
| 任務 | `list_tasks`、`upsert_task` |
| 白板 | `list_boards`、`get_board`、`apply_board_ops`、`auto_layout_board` |
| 外觀主題 | `list_themes`、`get_theme`、`save_theme`、`apply_theme` |

- DeskHub 開著時會即時更新畫面；沒開時直接讀寫資料檔。DeskHub 開著卻連不上時只回錯誤，不會改檔案。
- 正在打字、拖曳或開著對話框時，AI 的修改會等最多 5 秒，還沒空就請它稍後再試。
- 不能刪除整塊白板，也碰不到附件、Google 登入資料和主題以外的設定。開啟了 Google 任務同步時，AI 改的任務也會同步過去。
- 設環境變數 `DESKHUB_MCP_LOG=debug` 可以在 stderr 看到每次呼叫的模式與耗時。

### 用 AI 調整主題

直接描述想要的樣子，例如「以午夜深海為底，做一款薄荷綠的主題並套用」。AI 會複製一份來改，內建的 9 款不會變動；文字和底色太接近時會收到提醒。

自訂主題存在資料夾 `themes\`，一檔一款，也可以自己寫，沒寫的值沿用 `basedOn` 的主題：

```json
{ "name": "薄荷夜", "basedOn": "ocean", "colors": { "Accent": "#5EEAD4" } }
```

重新打開設定就看得到新的主題檔；不要的主題，先換成別款再刪掉檔案。便利貼的紙色和白板群組的顏色是固定的，不跟著主題檔改變。

完整規格在 [docs/MCP_SPEC.md](docs/MCP_SPEC.md)。

## 資料

資料都放在 `%LOCALAPPDATA%\DeskHub\`，不會進版控：

| 檔案 | 內容 |
|---|---|
| `todo.json` | 任務（看板和待辦池） |
| `notes.json` | 隨手記，一則一筆 |
| `boards\` | 專案白板與子白板，一塊一檔；`index.json` 是白板清單 |
| `attachments\` | 白板上的圖片與檔案 |
| `settings.json` | 設定、使用中的主題與視窗位置 |
| `themes\` | 自訂主題，一檔一款 |
| `gcal_cache.json`、`gcal_deletes.json` | Google 日曆快取與待刪除佇列 |
| `google_auth.dat` | Google 登入憑證，以 Windows DPAPI 加密 |

要備份，先結束 DeskHub，再複製 `todo.json`、`notes.json`、`boards\` 和 `attachments\`；想保留設定與自訂主題，也一起複製 `settings.json` 和 `themes\`。

檔案損壞時，DeskHub 會把原檔改名成 `.bak-日期時間` 留在原地。

## 自我檢查

```powershell
dotnet build -c Release
```

```powershell
(Start-Process .\bin\Release\net10.0-windows\DeskHub.exe --selftest -Wait -PassThru).ExitCode
```

回傳 `0` 代表通過。

MCP 的測試（會在暫存資料夾開一個 DeskHub 測試即時模式，不碰你的資料）：

```powershell
dotnet run --project DeskHub.Mcp -c Release -- --selftest .\bin\Release\net10.0-windows\DeskHub.exe
```

## 程式結構

| 檔案 | 內容 |
|---|---|
| `MainWindow.xaml(.cs)` | 主視窗：月曆、待辦池、隨手記、看板、輸入列、位置吸附 |
| `QuickEntry.cs` | 輸入列語法解析與選項建議 |
| `ThemeManager.cs`、`DeskHub.Core\themes.json` | 套用主題；9 款內建主題的配色、圓角與字型 |
| `WorkspaceWindow.xaml(.cs)` | 工作站視窗、側邊欄與頁面切換 |
| `TimelineView.cs`、`KanbanView.cs`、`CanvasBoardView.cs`、`StickyBoardView.cs`、`CalendarView.cs` | 工作站的頁面與側邊欄月曆 |
| `BoardKeys.cs` | 白板的多選、快速鍵、對齊、剪貼簿與復原 |
| `WorkspaceTheme.xaml`、`Ui.cs` | 工作站的配色、按鈕樣式與共用零件 |
| `Motion.cs` | 切換、平滑捲動與彈窗進場動畫 |
| `Popups.cs` | 確認視窗、右下角通知、提醒排程 |
| `SettingsWindow.xaml(.cs)` | 設定視窗 |
| `GoogleCalendarService.cs` | Google OAuth、同步、新增行程 |
| `Hub.cs`、`Todo.cs`、`Settings.cs` | 共用資料、日期解析與設定 |
| `DeskHub.Core\` | 主程式與 MCP 共用的資料模型、JSON 存檔、工具定義與白板操作 |
| `DeskHub.Mcp\` | MCP `stdio` 伺服器與離線讀寫 |
| `LocalIpcServer.cs` | 主程式接受 MCP 連線的 Named Pipe |
| `Updater.cs` | 檢查、下載並套用新版 |
| `DesktopLayer.cs` | 把視窗固定在桌面層 |
| `TrayIcon.cs` | 系統匣圖示與選單 |

[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) 是早期的設計構想，有些內容已和目前做法不同。

## 授權

以 [MIT License](LICENSE) 釋出。
