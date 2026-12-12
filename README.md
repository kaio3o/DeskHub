# DeskHub

貼在桌面上的小工具組：每日（喝水、飲料）、待辦、細項、月／週曆。目前是純本機版，不需登入、不連網。設計見 [ARCHITECTURE.md](ARCHITECTURE.md)。

## 執行

```powershell
dotnet run -c Release --project E:\PngTuber\DeskHub
```

- 待辦：按「＋ 新增待辦」開彈窗；**拖曳卡片**到別欄改狀態；勾方框直接完成；點卡片才會出現「細項」面板（`✕` 收起），可編輯標題、日期、子任務、備註。
- 月／週曆：有日期的待辦會顯示在當天；把卡片拖到某一天就設定日期。
- 每日：喝水和飲料計數，換日自動從 0 開始，歷史保留。

任一小工具標題列的 `⚙` 開啟設定：顯示哪些、位置鎖定、還原排列、深色／淺色、透明度、喝水目標、開機啟動。
位置預設鎖定；在設定勾「調整位置」後才能拖曳標題列、拉右下角，取消勾選即固定。「待辦」的 `✕` 或設定裡的按鈕結束全部。

## 資料

`%LOCALAPPDATA%\DeskHub\todo.json`（待辦）、`daily.json`（每日）、`settings.json`（視窗位置）。要備份就複製 `todo.json` 和 `daily.json`。

## 自我檢查

```powershell
dotnet build -c Release E:\PngTuber\DeskHub
```

```powershell
(Start-Process E:\PngTuber\DeskHub\bin\Release\net10.0-windows\DeskHub.exe --selftest -Wait -PassThru).ExitCode
```

回傳 `0` 代表通過。
