# DeskHub

貼在桌面上的代辦看板，資料來自 Microsoft To Do。設計見 [ARCHITECTURE.md](ARCHITECTURE.md)。

## 執行

```powershell
dotnet run -c Release --project E:\PngTuber\DeskHub
```

拖曳標題列移動，右下角調整大小，`✕` 結束。

## 註冊 Microsoft 應用程式（只做一次）

1. 到 <https://entra.microsoft.com> → 應用程式註冊 → 新增註冊。
2. 名稱填 `DeskHub`；支援的帳戶類型選「任何組織目錄中的帳戶和個人 Microsoft 帳戶」。
3. 重新導向 URI：平台選「公用用戶端/原生」，值填 `http://localhost`。
4. 註冊後複製「應用程式 (用戶端) 識別碼」，貼進 DeskHub，按「登入 Microsoft」。

不需要建立用戶端密碼。登入時同意讀寫代辦（`Tasks.ReadWrite`）。
如果個人帳戶被告知不能在目錄外註冊應用程式，需要先建立一個免費的 Azure 帳戶取得目錄。

## 本機資料

`%LOCALAPPDATA%\DeskHub\`：`settings.json`（設定）、`msal.cache`（DPAPI 加密的登入資料）。

## 自我檢查

```powershell
dotnet build -c Release E:\PngTuber\DeskHub
```

```powershell
(Start-Process E:\PngTuber\DeskHub\bin\Release\net10.0-windows\DeskHub.exe --selftest -Wait -PassThru).ExitCode
```

回傳 `0` 代表通過。
