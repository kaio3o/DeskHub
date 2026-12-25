using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DeskHub;

public partial class App : Application
{
    const string WaitArg = "--wait-exit";
    static Mutex? single;

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int SetCurrentProcessExplicitAppUserModelID(string id);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains("--selftest")) { Shutdown(SelfTest() ? 0 : 1); return; }
        var shotIdx = Array.IndexOf(e.Args, "--screenshot");
        if (shotIdx >= 0 && shotIdx + 1 < e.Args.Length)
        {
            CaptureScreenshots(e.Args[shotIdx + 1]);
            return;
        }
        // 只記錄、不吞掉：繼續用不知道壞在哪的狀態執行，可能會存壞資料。
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Log.Write("未處理的例外", args.ExceptionObject);
            MessageBox.Show($"DeskHub 遇到問題，必須關閉。\n詳細內容記在：{Log.FilePath}", "DeskHub", MessageBoxButton.OK, MessageBoxImage.Error);
        };
        TaskScheduler.UnobservedTaskException += (_, args) => Log.Write("背景工作的例外", args.Exception);
        if (Updater.TryApply(e.Args)) { Shutdown(); return; }
        if (e.Args is [WaitArg, var pid] && int.TryParse(pid, out var old)) Updater.WaitForExit(old);
        single = new Mutex(true, DataDir.SingleName, out var first);
        if (!first) { Shutdown(); return; }
        // MCP 離線寫檔時會先確認 single 不存在；這裡等它寫完再載入，兩邊才不會互相蓋掉。
        try { DataDir.Locked(() => { Backup.FinishRestore(); return true; }); } catch (TimeoutException) { }
        SetCurrentProcessExplicitAppUserModelID("DeskHub.App"); // 工作列改用視窗自己的圖示，不用捷徑的舊快取
        ThemeManager.ApplyCurrent();
        ShowMain();
        LocalIpcServer.Start();
        _ = Updater.CleanUpAsync();
    }

    MainWindow main = null!;
    TrayIcon? tray;
    bool quitting;

    void ShowMain()
    {
        tray = new TrayIcon(this);
        main = new MainWindow();
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        SessionEnding += (_, _) => Hub.Save();
        // Alt+F4 quits DeskHub rather than leaving it running with nothing on screen.
        main.Closing += (_, args) =>
        {
            if (quitting) return;
            args.Cancel = true;
            Dispatcher.BeginInvoke(Quit);
        };
        main.Show();
        Reminders.ShowDay = main.ShowDay;
        if (!QuickCapture.Register(Settings.Current.CaptureHotkey))
            Toast.Post("快速記錄", $"{Settings.Current.CaptureHotkey} 被其他程式占用", "點這裡到設定換一組熱鍵。", Palette.Res("Error"), SettingsWindow.Open);
        Trash.PurgeExpired();

        // Past midnight "today" moves on; Google is re-read every 10 minutes.
        var day = DateTime.Today;
        var lastGoogleSync = DateTime.Now;
        var lastInput = DateTime.UtcNow;
        var lastTrim = DateTime.MinValue;
        InputManager.Current.PreProcessInput += (_, _) => lastInput = DateTime.UtcNow;

        var displayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        displayTimer.Tick += (_, _) =>
        {
            displayTimer.Stop();
            main.RestoreForCurrentTopology();
        };
        void OnDisplayChanged(object? s, EventArgs ev) => Dispatcher.BeginInvoke(() =>
        {
            displayTimer.Stop();
            displayTimer.Start();
        });
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        Exit += (_, _) => SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;

        if (GoogleCalendarService.IsConnected)
            _ = GoogleCalendarService.SyncAllAsync();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        timer.Tick += (_, _) =>
        {
            if (day != DateTime.Today)
            {
                day = DateTime.Today;
                Trash.PurgeExpired();
                main.GoToToday();
            }
            if (GoogleCalendarService.IsConnected && (DateTime.Now - lastGoogleSync).TotalMinutes >= 10)
            {
                lastGoogleSync = DateTime.Now;
                _ = GoogleCalendarService.SyncAllAsync();
            }
            Reminders.Check();
            Backup.Daily();
            var nowUtc = DateTime.UtcNow;
            if ((nowUtc - lastInput).TotalSeconds >= 30 && (nowUtc - lastTrim).TotalSeconds >= 60)
            {
                lastTrim = nowUtc;
                DesktopLayer.TrimWorkingSet();
            }
        };
        timer.Start();
    }

    public void ApplySettings() => main.ApplyLock();
    public void ApplyTheme(string themeId)
    {
        Settings.Current.Theme = themeId;
        Settings.Current.Save();
        ThemeManager.Apply(themeId);
        main.ApplyTheme();
        WorkspaceWindow.ApplyThemeIfOpen();
        SettingsWindow.RefreshThemes();
    }
    public void RememberPlacements() => main.Remember();
    public void ResetPlacements() => main.ResetPlacement();

    // DialogWindow template: controls handle their own clicks, so only empty space and labels reach here.
    void DialogDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) Window.GetWindow((DependencyObject)sender)?.DragMove();
    }

    void DialogCloseClick(object sender, RoutedEventArgs e) => Window.GetWindow((DependencyObject)sender)?.Close();

    public void Quit()
    {
        quitting = true;
        WorkspaceWindow.ForceClose();
        Hub.Save();
        main.Remember();
        tray?.Dispose();
        Shutdown();
    }

    // 新的程式會等這個結束才繼續啟動。
    public void Restart()
    {
        using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { ArgumentList = { WaitArg, Environment.ProcessId.ToString() } });
        Quit();
    }

    async void CaptureScreenshots(string outputDir)
    {
        try
        {
            Directory.CreateDirectory(outputDir);
            ThemeManager.ApplyCurrent();
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // 寫入唯讀展示用範例資料（在 --screenshot 隔離目錄下執行，不影響使用者真實資料）
            var today = DateTime.Today;
            var t1 = new TodoTask { Title = "DeskHub 工作站架構整理", Column = 1, DueDate = today.AddDays(2), Note = "整合白板節點、時間線與主題同步" };
            var t2 = new TodoTask { Title = "實作白板貝茲曲線與錨點吸附", Column = 0, DueDate = today };
            var t3 = new TodoTask { Title = "更新 README 與發佈新版", Column = 0, DueDate = today.AddDays(1) };
            var t4 = new TodoTask { Title = "替換小熊貓去背圖示", Column = 2, DueDate = today, CompletedAt = DateTime.Now };
            var t5 = new TodoTask { Title = "研究深層子白板匯出功能", InBacklog = true };
            Hub.Tasks.Clear();
            Hub.Tasks.AddRange([t1, t2, t3, t4, t5]);

            Hub.Notes.Clear();
            Hub.Notes.AddRange([
                new NoteItem { Content = "發佈前檢查清單\n• 跑 --selftest\n• 確認 9 款主題同步\n• 補上最新截圖", ColorTag = "amber", X = 48, Y = 40, Width = 240, Height = 170, ZIndex = 1 },
                new NoteItem { Content = "白板快速鍵\nCtrl+C / V 複製貼上\nCtrl+Z 復原\nSpace 拖曳畫布", ColorTag = "lavender", X = 328, Y = 56, Width = 240, Height = 170, ZIndex = 2 },
                new NoteItem { Content = "靈感草稿\n每個任務都可以往下展開專屬的深層子白板！", ColorTag = "mint", X = 608, Y = 44, Width = 240, Height = 165, ZIndex = 3 },
            ]);
            Hub.Save();

            var demoBoard = BoardStore.EnsureDefaultBoard();
            demoBoard.Name = "DeskHub 專案白板";
            var n1 = new BoardNode { Kind = "task", X = 120, Y = 180, Width = 256, Height = 138, Title = t1.Title, Content = t1.Note, LinkedTaskId = t1.Id };
            var n2 = new BoardNode { Kind = "task", X = 480, Y = 90, Width = 252, Height = 132, Title = t2.Title, Content = "拖曳四邊圓點建立貝茲連線，放開於空白處快建子節點。", LinkedTaskId = t2.Id };
            var n3 = new BoardNode { Kind = "text", X = 480, Y = 265, Width = 252, Height = 108, Title = "主題同步備忘", Content = "工作站與桌面層共用 9 款主題，切換時即時生效。" };
            var n4 = new BoardNode { Kind = "link", X = 480, Y = 415, Width = 252, Height = 96, Title = "DeskHub GitHub", Url = "https://github.com/kaio3o/DeskHub" };
            demoBoard.Nodes = [n1, n2, n3, n4];
            demoBoard.Edges =
            [
                new BoardEdge { FromId = n1.Id, ToId = n2.Id, FromAnchor = "right", ToAnchor = "left" },
                new BoardEdge { FromId = n1.Id, ToId = n3.Id, FromAnchor = "right", ToAnchor = "left" },
                new BoardEdge { FromId = n1.Id, ToId = n4.Id, FromAnchor = "right", ToAnchor = "left" },
            ];
            BoardStore.SaveBoard(demoBoard);

            var desktopWin = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -3000, Top = 0, ShowActivated = false };
            desktopWin.Show();
            await Task.Delay(500);
            SaveElementPng((FrameworkElement)desktopWin.Content, Path.Combine(outputDir, "desktop.png"));
            desktopWin.Close();

            WorkspaceWindow.Open("timeline");
            await Task.Delay(500);
            if (WorkspaceWindow.CaptureRoot is { } root1)
                SaveElementPng(root1, Path.Combine(outputDir, "workspace-timeline.png"));

            WorkspaceWindow.Open("board");
            await Task.Delay(500);
            if (WorkspaceWindow.CaptureRoot is { } root2)
                SaveElementPng(root2, Path.Combine(outputDir, "workspace-board.png"));

            WorkspaceWindow.Open("sticky");
            await Task.Delay(500);
            if (WorkspaceWindow.CaptureRoot is { } root3)
                SaveElementPng(root3, Path.Combine(outputDir, "workspace-sticky.png"));

            WorkspaceWindow.ForceClose();
            Shutdown(0);
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(outputDir, "shot_error.txt"), ex.ToString());
            Shutdown(1);
        }
    }

    static void SaveElementPng(FrameworkElement el, string path)
    {
        el.UpdateLayout();
        var w = Math.Max(1, (int)Math.Ceiling(el.ActualWidth));
        var h = Math.Max(1, (int)Math.Ceiling(el.ActualHeight));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(el);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    // 讀不到或損壞的檔案不能被空白內容蓋掉，附件也不能因此被當成沒人用。
    static bool DataSafetyTest()
    {
        if (!DataDir.Dir.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)) return false; // 絕不碰真實資料
        static FileStream Lock(string path) => File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        Directory.CreateDirectory(AttachmentStore.Dir);
        var (used, lost) = (Guid.NewGuid().ToString("N") + ".png", Guid.NewGuid().ToString("N") + ".png");
        foreach (var name in new[] { used, lost }) File.WriteAllText(Path.Combine(AttachmentStore.Dir, name), "x");
        BoardStore.SaveBoard(new BoardData { Id = "a", Name = "甲", Nodes = [new BoardNode { Kind = "image", MediaPath = used }] });
        BoardStore.SaveBoard(new BoardData { Id = "b", Name = "乙" });
        bool OnlyLost() => AttachmentStore.FindOrphans() is [var only] && only.Name == lost;
        var ok = OnlyLost();

        // 白板讀不到：替身不能存檔，附件清理要停下來
        var path = BoardFiles.BoardPath("a");
        var before = File.ReadAllText(path);
        BoardData unread;
        using (Lock(path))
        {
            unread = BoardStore.LoadBoard("a");
            try { AttachmentStore.FindOrphans(); ok = false; }
            catch (IOException) { }
        }
        BoardStore.SaveBoard(unread);
        ok &= unread.Unread && File.ReadAllText(path) == before && !BoardStore.LoadBoard("a").Unread;

        // 索引讀不到：不新建預設白板、不寫索引
        before = File.ReadAllText(BoardFiles.IndexPath);
        using (Lock(BoardFiles.IndexPath))
            ok &= BoardStore.EnsureDefaultBoard().Unread && !BoardStore.EditIndex(index => index.Clear());
        ok &= File.ReadAllText(BoardFiles.IndexPath) == before;

        // 索引損壞：從白板檔重建
        File.WriteAllText(BoardFiles.IndexPath, "{ broken");
        ok &= BoardStore.LoadIndex().Select(x => x.Name).Order().SequenceEqual(new[] { "甲", "乙" }.Order());

        // 白板損壞：原檔改名保留，它用到的附件仍算有人用
        File.WriteAllText(path, $"broken {used}");
        ok &= BoardStore.LoadBoard("a") is { Unread: false, Nodes.Count: 0 } && Directory.GetFiles(BoardFiles.BoardsDir, "a.json.bak-*").Length == 1 && OnlyLost();

        // 設定檔
        var settingsPath = Path.Combine(DataDir.Dir, "settings-test.json");
        new Settings { Theme = "keep" }.Save(settingsPath);
        Settings blocked;
        using (Lock(settingsPath)) blocked = Settings.Load(settingsPath);
        blocked.Save(settingsPath);
        ok &= Settings.Load(settingsPath).Theme == "keep";
        File.WriteAllText(settingsPath, "{ broken");
        Settings.Load(settingsPath).Save(settingsPath);
        return ok && Directory.GetFiles(DataDir.Dir, "settings-test.json.bak-*").Length == 1 && File.ReadAllText(settingsPath).StartsWith('{');
    }

    static bool TrashTest()
    {
        var task = new TodoTask { Title = "刪掉的任務", GoogleEventId = "g1" };
        var note = new NoteItem { Content = "刪掉的筆記" };
        var pic = Guid.NewGuid().ToString("N") + ".png";
        File.WriteAllText(Path.Combine(AttachmentStore.Dir, pic), "x");
        Hub.Tasks.Add(task);
        Hub.Notes.Add(note);
        BoardStore.SaveBoard(new BoardData { Id = "p", Name = "上層", Nodes = [new BoardNode { ChildBoardId = "c" }] });
        BoardStore.SaveBoard(new BoardData { Id = "c", Name = "下層", ParentBoardId = "p", Nodes = [new BoardNode { Kind = "image", MediaPath = pic }] });
        var ok = Trash.PutTask(task) && Trash.PutNote(note) && Trash.PutNote(new NoteItem { Content = " " });
        ok &= BoardStore.TrashWithChildren(BoardStore.LoadIndex().First(x => x.Id == "p"));
        ok &= !Hub.Tasks.Contains(task) && !Hub.Notes.Contains(note) && Hub.PendingGoogleDeletes.Any(x => x.EventId == "g1")
            && !File.Exists(BoardFiles.BoardPath("p")) && !File.Exists(BoardFiles.BoardPath("c"))
            && AttachmentStore.FindOrphans().All(f => f.Name != pic);

        // 從檔案重讀，確定三種都存得回來
        var saved = new JsonStore<List<TrashItem>>(Path.Combine(DataDir.Dir, "trash.json")).Value;
        ok &= saved.Select(x => x.Kind).SequenceEqual(["任務", "隨手記", "白板"]);
        foreach (var item in Hub.Trash.ToList()) ok &= Trash.Restore(item);
        ok &= Hub.Trash.Count == 0 && Hub.Tasks.Contains(task) && task.GoogleEventId == null && Hub.Notes.Contains(note)
            && BoardStore.LoadBoard("c").Nodes.Count == 1 && BoardStore.LoadIndex().First(x => x.Id == "c").ParentBoardId == "p";

        // 過期的才清掉
        Hub.Trash.Add(new TrashItem { Note = note, DeletedAt = DateTime.Now.AddDays(-Trash.KeepDays - 1) });
        Hub.Trash.Add(new TrashItem { Note = note, DeletedAt = DateTime.Now.AddDays(-Trash.KeepDays + 1) });
        Trash.PurgeExpired();
        ok &= Hub.Trash.Count == 1;

        // 寫不進檔案：項目留著並說明原因
        using (File.Open(Path.Combine(DataDir.Dir, "trash.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            ok &= Trash.Purge([.. Hub.Trash]).Length > 0 && Hub.Trash.Count == 1;
        return ok && Trash.Purge([.. Hub.Trash]) == "" && Hub.Trash.Count == 0;
    }

    static bool BackupTest(string dir)
    {
        string At(string name) => Path.Combine(dir, name);
        void Put(string name, string text) { Directory.CreateDirectory(Path.GetDirectoryName(At(name))!); File.WriteAllText(At(name), text); }
        Put("todo.json", """[{"Title":"備份時"}]""");
        Put("notes.json", "[]");
        Put("settings.json", """{"Theme":"ocean","GoogleClientSecret":"s3cret"}""");
        Put("boards/index.json", """[{"Id":"b1","Name":"甲"}]""");
        Put("boards/b1.json", """{"Id":"b1","Name":"甲"}""");
        Put("attachments/a.png", "pic");
        Put("google_auth.dat", "token");
        var zip = At("out.zip");
        Backup.Pack(zip, Backup.ReadTexts(dir), Backup.AttachmentFiles(dir));
        using (var made = System.IO.Compression.ZipFile.OpenRead(zip))
        {
            var names = made.Entries.Select(x => x.FullName).ToList();
            using var reader = new StreamReader(made.GetEntry("settings.json")!.Open());
            if (names.Contains("google_auth.dat") || !names.Contains("attachments/a.png") || reader.ReadToEnd().Contains("s3cret")) return false;
        }

        // 備份之後的修改：還原後要消失，但留在「還原前」備份裡
        Put("todo.json", """[{"Title":"之後"}]""");
        Put("boards/b2.json", """{"Id":"b2"}""");
        Backup.Stage(zip, dir);
        var ok = File.ReadAllText(At("todo.json")).Contains("之後");
        Backup.Apply(dir);
        ok &= File.ReadAllText(At("todo.json")).Contains("備份時") && !File.Exists(At("boards/b2.json")) && File.Exists(At("boards/b1.json"))
            && Settings.Load(At("settings.json")) is { Theme: "ocean", GoogleClientSecret: "s3cret" }
            && File.ReadAllText(At("google_auth.dat")) == "token" && !Directory.Exists(At("restore"))
            && Directory.GetFiles(At("backups"), "還原前-*.zip").Length == 1;

        // 壞掉的主題檔略過，現有的不會被蓋掉
        Put("themes/mine.json", """{"name":"現有"}""");
        Backup.Pack(zip, [("todo.json", "[]"), ("notes.json", "[]"), ("themes/mine.json", "{ broken"), ("themes/good.json", """{"name":"好的"}""")], []);
        ok &= Backup.Stage(zip, dir).SequenceEqual(["mine.json"]);
        Backup.Apply(dir);
        ok &= File.ReadAllText(At("themes/mine.json")).Contains("現有") && File.Exists(At("themes/good.json"));
        Put("todo.json", """[{"Title":"備份時"}]""");

        // 壞檔、別的壓縮檔、想寫到資料夾外面的，都要擋下而且不留下東西
        foreach (var texts in new List<(string, string)>[]
        {
            [("todo.json", "[]")],
            [("todo.json", "{ broken"), ("notes.json", "[]")],
            [("todo.json", "[]"), ("notes.json", "[]"), ("../evil.json", "x")],
            [("todo.json", "[]"), ("notes.json", "[]"), ("attachments/../../evil.txt", "x")],
            [("todo.json", "[]"), ("notes.json", "[]"), ("google_auth.dat", "x")],
        })
        {
            Backup.Pack(zip, texts, []);
            try { Backup.Stage(zip, dir); ok = false; }
            catch (InvalidDataException) { }
        }
        ok &= !Directory.Exists(At("restore")) && !Directory.Exists(At("restore.tmp")) && File.ReadAllText(At("todo.json")).Contains("備份時");

        for (var i = 1; i <= 9; i++) Put($"backups/自動備份-2026010{i}.zip", "");
        Backup.Prune(At("backups"));
        ok &= Directory.GetFiles(At("backups"), "自動備份-*.zip").Length == 7 && File.Exists(At("backups/自動備份-20260109.zip"));

        // 日誌換檔後最多三份
        for (var i = 0; i < 5; i++) Log.Write(At("logs/deskhub.log"), "測試", new IOException($"第 {i} 次"), 1);
        return ok && Directory.GetFiles(At("logs")).Length == 3 && File.ReadAllText(At("logs/deskhub.log")).Contains("第 4 次");
    }

    static bool DueTimeTest()
    {
        var today = DateTime.Today;
        TimeSpan At(int h, int m = 0) => new(h, m, 0);
        bool Reads(string text, string title, DateTime? due, TimeSpan? time) =>
            QuickEntry.Parse(text).ToTask() is var t && t.Title == title && t.DueDate == due && t.DueTime == time;

        var ok = Reads("交報告 !明天 15:00", "交報告", today.AddDays(1), At(15))
            && Reads("交報告 !明天15:00", "交報告", today.AddDays(1), At(15))
            && Reads("!明天 9:30 交報告", "交報告", today.AddDays(1), At(9, 30))
            && Reads("交報告 !明天 #進行中 15:00", "交報告 15:00", today.AddDays(1), null) // 時間要緊接在日期後面
            && Reads("看 15:00 的比賽 !明天", "看 15:00 的比賽", today.AddDays(1), null)
            && Reads("x !明天 25:00", "x 25:00", today.AddDays(1), null)
            && Reads("x !明天25:00", "x !明天25:00", null, null)
            && Reads("吃藥 ~每天 8:00", "吃藥", today, At(8))
            && QuickEntry.Parse("x !0:00") is { DueTime: { } midnight } soon && midnight == At(0) && soon.Due == today.AddDays(1)
            && QuickEntry.Suggest("!明天15", DateTime.Now)[0].Token == "!明天15:00"
            && QuickEntry.Suggest("!12/30", DateTime.Now)[0].Token == "!12/30";

        // 前 10 分鐘提醒一次，延後再一次；改時間會重新提醒，隔天就不再補
        var task = new TodoTask { DueDate = today, DueTime = At(15) };
        var due = today + At(15);
        ok &= !task.NeedsReminder(due.AddMinutes(-11)) && task.NeedsReminder(due.AddMinutes(-10)) && task.NeedsReminder(due.AddHours(2))
            && !task.NeedsReminder(due.AddDays(1));
        task.MarkReminded();
        ok &= !task.NeedsReminder(due);
        task.SnoozeUntil = due.AddMinutes(5);
        ok &= !task.NeedsReminder(due) && task.NeedsReminder(due.AddMinutes(5));
        task.MarkReminded();
        task.DueTime = At(16);
        ok &= task.NeedsReminder(due.AddMinutes(50));

        // 重複到下一次、存檔再讀回來都留著時間；清掉日期就一起清掉
        task.SetRepeat("daily");
        task.SetColumn(2);
        ok &= task.DueAt == today.AddDays(1) + At(16) && !task.NeedsReminder(due);
        var copy = System.Text.Json.JsonSerializer.Deserialize<TodoTask>(System.Text.Json.JsonSerializer.Serialize(task))!;
        ok &= copy.DueAt == task.DueAt;
        copy.DueDate = null;
        ok &= copy.DueTime == null;

        ok &= QuickCapture.Hotkeys.All(k => k == "" || QuickCapture.TryParse(k, out _, out _))
            && QuickCapture.TryParse("Win+Alt+Space", out var mods, out var key) && (mods, key) == (9u, 0x20u)
            && !QuickCapture.TryParse("Space", out _, out _) && !QuickCapture.TryParse("Ctrl+", out _, out _);
        return ok;
    }

    static bool RepeatTest()
    {
        var today = DateTime.Today;
        TodoTask Make(string repeat, DateTime? due)
        {
            var task = new TodoTask { DueDate = due, Steps = [new Step { Done = true }] };
            task.SetRepeat(repeat);
            return task;
        }
        // 完成後排到下一次；同一天再按不會多跳，按錯可以還原
        var daily = Make("daily", today.AddDays(-3));
        var ok = daily.IsRoutineToday && !daily.RepeatedToday;
        daily.SetColumn(2);
        daily.SetColumn(2);
        ok &= daily is { Column: 0, IsRoutineToday: true, RepeatedToday: true, RepeatCount: 1 } && daily.DueDate == today.AddDays(1) && !daily.Steps[0].Done;
        daily.UndoRepeat();
        ok &= daily.DueDate == today.AddDays(-3) && daily is { RepeatedToday: false, RepeatCount: 0, IsRoutineToday: true };
        ok &= Make("daily", null).DueDate == today && !Make("weekly", today.AddDays(1)).IsRoutineToday;

        // 每週維持星期幾，每月維持幾號
        ok &= Repeats.Next("weekly", new(2026, 12, 7), new(2026, 12, 23), 1, 7) == new DateTime(2026, 12, 28);
        ok &= Repeats.Next("monthly", new(2027, 1, 31), new(2027, 1, 31), 1, 31) == new DateTime(2027, 2, 28)
            && Repeats.Next("monthly", new(2027, 2, 28), new(2027, 2, 28), 2, 31) == new DateTime(2027, 3, 31);

        // 遺忘曲線：1、2、4、7、15、30 天後，複習完就真的完成
        var review = Make(Repeats.Review, today);
        var gaps = new List<int>();
        while (!review.IsDone && gaps.Count < 10)
        {
            if (review.RepeatedAt != null) review.RepeatedAt = today.AddDays(-1);
            review.SetColumn(2);
            if (!review.IsDone) gaps.Add((review.DueDate!.Value - today).Days);
        }
        ok &= gaps.SequenceEqual([1, 2, 4, 7, 15, 30]) && review.CompletedAt != null;
        review.UndoRepeat();
        ok &= review is { IsDone: false, RepeatCount: 6 };

        ok &= QuickEntry.Parse("背單字 ~遺忘曲線").ToTask() is { Title: "背單字", Repeat: Repeats.Review, InBacklog: false } word && word.DueDate == today
            && QuickEntry.Parse("倒垃圾 ~每周三").ToTask() is { Repeat: "weekly", DueDate.DayOfWeek: DayOfWeek.Wednesday }
            && QuickEntry.Parse("約 3~5 人 ~").Title == "約 3~5 人 ~";
        ok &= QuickEntry.Lines("- 買票\r\n\r\n2. 訂房 !明天\n- [x] 換錢\n2026 計畫").SequenceEqual(["買票", "訂房 !明天", "換錢", "2026 計畫"])
            && QuickEntry.LineTask("訂房 !明天") is { Title: "訂房" } room && room.DueDate == today.AddDays(1)
            && QuickEntry.LineTask("開會 @15:00").Title == "開會 @15:00";
        return ok;
    }

    static bool IntakeTest(string dir)
    {
        var file = Path.Combine(dir, "note.txt");
        File.WriteAllText(file, "x");
        var ok = Intake.Read(new DataObject(DataFormats.FileDrop, new[] { file })) is [{ Title: "note.txt" } fromFile] && fromFile.Content == file && Intake.Target(file) == file
            && Intake.Read(new DataObject(DataFormats.UnicodeText, " https://a.example/x ")) is [{ Title: "a.example", Content: "https://a.example/x" }]
            && Intake.Read(new DataObject(DataFormats.UnicodeText, " ")).Count == 0
            && Intake.Target("看 https://a.example/x 這篇") == "https://a.example/x" && Intake.Target(@"\\host\share\a.txt") == null && Intake.Target("沒有連結") == null;

        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var big5 = System.Text.Encoding.GetEncoding("big5").GetBytes("<html><meta http-equiv='Content-Type' content='text/html; charset=big5'><title>\n 台灣 &amp; 新聞 </title>");
        ok &= Intake.ParseTitle(big5, null) == "台灣 & 新聞" && Intake.ParseTitle("<TITLE lang=zh>標題</TITLE>"u8, "utf-8") == "標題" && Intake.ParseTitle("<p>無"u8, null) == null;

        var ev = new GoogleEvent { Title = "週會", Start = DateTime.Today.AddDays(2).AddHours(9), End = DateTime.Today.AddDays(2).AddHours(10), Location = "三樓" };
        ev.MeetingUrl = EventActions.FindMeeting("加入：<a href=\"https://us02web.zoom.us/j/1?pwd=a&amp;b=2\">連結</a>");
        ok &= ev.MeetingUrl == "https://us02web.zoom.us/j/1?pwd=a&b=2" && EventActions.FindMeeting("https://zoom.us.evil.example/j") == ""
            && EventActions.Prepare(ev) is { Title: "準備：週會" } prep && prep.DueDate == ev.Start.Date && prep.Note.Contains("三樓");

        var steps = new Stack<string>(["1", "2", "3", "4"]);
        CanvasBoardView.DropOldest(steps, 2);
        ok &= steps.SequenceEqual(["4", "3"]);
        const string path = @"C:\我的 工具\DeskHub.Mcp.exe";
        return ok && (string?)System.Text.Json.Nodes.JsonNode.Parse(SettingsWindow.McpSnippet("json", path))!["mcpServers"]!["deskhub"]!["command"] == path;
    }

    // 假的 Google 日曆：記得行程、可以改日期，換憑證一律回 invalid_grant。
    sealed class FakeGoogle : System.Net.Http.HttpMessageHandler
    {
        public string Start = "";
        public string LastPatch = "";
        public bool Revoked;
        public bool Missing;
        public string Status = "confirmed";

        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage req, CancellationToken ct)
        {
            var url = req.RequestUri!.AbsoluteUri;
            System.Net.Http.HttpResponseMessage Reply(string json, int code = 200) => new((System.Net.HttpStatusCode)code) { Content = new System.Net.Http.StringContent(json) };
            if (url.Contains("oauth2")) return Reply("""{"error":"invalid_grant"}""", 400);
            if (Revoked) return Reply("{}", 401);
            if (url.Contains("calendarList")) return Reply("""{"items":[{"id":"cal","summary":"主","primary":true,"accessRole":"owner"}]}""");
            if (req.Method == System.Net.Http.HttpMethod.Post || req.Method == System.Net.Http.HttpMethod.Patch)
            {
                if (Missing && req.Method == System.Net.Http.HttpMethod.Patch) return Reply("{}", 404);
                if (req.Method == System.Net.Http.HttpMethod.Post) (Missing, Status) = (false, "confirmed");
                LastPatch = await req.Content!.ReadAsStringAsync(ct);
                if (System.Text.Json.Nodes.JsonNode.Parse(LastPatch)!["start"] is { } start) Start = start.ToJsonString();
                return Reply("""{"id":"e1"}""");
            }
            if (url.EndsWith("/events/e1")) return Missing ? Reply("{}", 404) : Reply($$"""{"id":"e1","status":"{{Status}}","start":{{Start}}}""");
            var second = url.Contains("pageToken=p2");
            var items = string.Join(",", Enumerable.Range(second ? 250 : 0, second ? 5 : 250).Select(i => $$"""{"id":"x{{i}}","summary":"s","start":{"date":"2026-12-25"},"end":{"date":"2026-12-26"} }"""));
            return Reply("{\"items\":[" + items + "]" + (second ? "}" : ",\"nextPageToken\":\"p2\"}"));
        }
    }

    static bool GoogleTest()
    {
        static T Wait<T>(Task<T> work)
        {
            var frame = new DispatcherFrame();
            work.ContinueWith(_ => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            return work.Result;
        }
        var google = new FakeGoogle();
        GoogleCalendarService.UseForTest(google);
        Hub.Tasks.Clear();
        Hub.PendingGoogleDeletes.Clear();
        var day = new DateTime(2026, 12, 20);
        var task = new TodoTask { Title = "同步", DueDate = day };
        Hub.Tasks.Add(task);
        bool Sync() => Wait(GoogleCalendarService.SyncTasksOnlyAsync());

        var ok = Sync() && task.GoogleEventId == "e1" && google.Start.Contains("2026-12-20");
        // Google 改了日期和時段：帶回任務，而且不蓋掉時段
        google.Start = """{"dateTime":"2026-12-22T15:00:00+08:00"}""";
        ok &= Sync() && task.DueDate == new DateTimeOffset(2026, 12, 22, 15, 0, 0, TimeSpan.FromHours(8)).LocalDateTime.Date && !google.LastPatch.Contains("start");
        // 這邊改：送過去；兩邊都改：以這邊為準
        task.DueDate = day.AddDays(5);
        ok &= Sync() && google.Start.Contains("2026-12-25") && google.Start.Contains("\"dateTime\":null");
        google.Start = """{"date":"2026-12-30"}""";
        task.DueDate = day.AddDays(6);
        ok &= Sync() && task.DueDate == day.AddDays(6) && google.Start.Contains("2026-12-26");

        // 找不到行程（例如換了帳號）或這邊也改過日期：重建；單純在 Google 刪除：任務進回收桶，還原後會重新同步
        google.Missing = true;
        ok &= Sync() && !google.Missing && Hub.Tasks.Contains(task);
        google.Status = "cancelled";
        task.DueDate = day.AddDays(7);
        ok &= Sync() && google.Status == "confirmed" && google.Start.Contains("2026-12-27") && Hub.Tasks.Contains(task);
        google.Status = "cancelled";
        ok &= Sync() && google.Status == "cancelled" && !Hub.Tasks.Contains(task) && Hub.Trash is [var gone] && gone.Task == task;
        ok &= Trash.Restore(Hub.Trash[0]) && Sync() && google.Status == "confirmed" && Hub.Tasks.Contains(task);

        ok &= Wait(GoogleCalendarService.SyncAllAsync()) && Hub.GoogleEvents.Count == 255 && !GoogleCalendarService.NeedsReconnect;
        // 授權被撤銷：第一次同步失敗，下一次換不到憑證就要求重新連結
        Settings.Current.GoogleClientId = "id";
        google.Revoked = true;
        ok &= !Sync() && !Sync() && GoogleCalendarService.NeedsReconnect;
        GoogleCalendarService.Disconnect();
        return ok && !GoogleCalendarService.NeedsReconnect;
    }

    static bool SelfTest()
    {
        var dir = Directory.CreateTempSubdirectory("deskhub");
        Environment.SetEnvironmentVariable("DESKHUB_DATA_DIR", dir.CreateSubdirectory("data").FullName); // 要在第一次用到 DataDir 之前
        try
        {
            var safeOk = DataSafetyTest() && TrashTest() && BackupTest(dir.CreateSubdirectory("backup").FullName)
                && RepeatTest() && DueTimeTest() && IntakeTest(dir.FullName) && GoogleTest();

            var path = Path.Combine(dir.FullName, "todo.json");
            var store = new JsonStore<List<TodoTask>>(path);
            var task = new TodoTask { Title = "中文", InBacklog = true, Steps = [new Step { Name = "子", Done = true }] };
            task.SetColumn(2);
            store.Value.Add(task);
            store.Save();
            store.Save(); // overwrite path

            var loaded = new JsonStore<List<TodoTask>>(path).Value is
                [{ Title: "中文", Column: 2, InBacklog: true, CompletedAt: not null, Steps.Count: 1 }];
            task.SetColumn(1);
            var reopened = task is { Column: 1, CompletedAt: null };

            // A file written by an older version has no DueDate / Note / InBacklog.
            File.WriteAllText(path, """[{"Title":"舊","Column":1,"Steps":[]}]""");
            var old = new JsonStore<List<TodoTask>>(path).Value is [{ Title: "舊", Column: 1, DueDate: null, Note: "", InBacklog: false }];

            File.WriteAllText(path, "{ broken");
            var broken = new JsonStore<List<TodoTask>>(path);
            var kept = broken.Warning != null && broken.Value.Count == 0 && dir.GetFiles("todo.json.bak-*").Length == 1;

            // 舊版 notes.json 缺少座標欄位時，應自動給予預設值不拋例外
            var notesPath = Path.Combine(dir.FullName, "notes.json");
            File.WriteAllText(notesPath, """[{"Id":"n1","Content":"舊筆記","Pinned":true,"ColorTag":""}]""");
            var oldNotes = new JsonStore<List<NoteItem>>(notesPath).Value;
            var oldNotesOk = oldNotes is [{ Id: "n1", Content: "舊筆記", Pinned: true, Width: 220, Height: 160, ZIndex: 0 }] && !oldNotes[0].HasBoardPosition;
            // 還沒排位的隨手記（座標 NaN）要能存檔再讀回
            var noteStore = new JsonStore<List<NoteItem>>(Path.Combine(dir.FullName, "notes2.json"));
            noteStore.Value.Add(new NoteItem { Content = "新" });
            noteStore.Save();
            oldNotesOk &= new JsonStore<List<NoteItem>>(Path.Combine(dir.FullName, "notes2.json")).Value is [{ Content: "新", HasBoardPosition: false }];

            // 白板環狀參照 cycle guard 測試
            var cycleBoard = new BoardData
            {
                Nodes = [new BoardNode { Id = "A" }, new BoardNode { Id = "B" }, new BoardNode { Id = "C" }],
                Edges =
                [
                    new BoardEdge { FromId = "A", ToId = "B" },
                    new BoardEdge { FromId = "B", ToId = "C" },
                    new BoardEdge { FromId = "C", ToId = "A" },
                ],
            };
            var cycleSubtree = cycleBoard.GetSubtreeNodeIds("A");
            var cycleOk = cycleSubtree.Count == 3 && cycleSubtree.Contains("A") && cycleSubtree.Contains("B") && cycleSubtree.Contains("C");

            // 連同下游移除：收合的群組要帶走裡面的節點和它們的下游，展開的不帶
            BoardNode group = new() { Id = "G", Kind = "group", Collapsed = true };
            var groupBoard = new BoardData
            {
                Nodes = [new BoardNode { Id = "A" }, group, new BoardNode { Id = "M", GroupId = "G" }, new BoardNode { Id = "D" }, new BoardNode { Id = "X" }],
                Edges = [new BoardEdge { FromId = "A", ToId = "G" }, new BoardEdge { FromId = "M", ToId = "D" }],
            };
            cycleOk &= groupBoard.GetSubtreeNodeIds("A").SetEquals(["A", "G", "M", "D"]);
            group.Collapsed = false;
            cycleOk &= groupBoard.GetSubtreeNodeIds("A").SetEquals(["A", "G"]);

            // 對齊與均分
            BoardNode At(double x, double y, double w) => new() { X = x, Y = y, Width = w, Height = 100 };
            BoardNode[] trio = [At(0, 0, 100), At(130, 30, 200), At(600, 90, 100)];
            BoardLayout.Align(trio, AlignMode.SpreadX);
            var alignOk = trio.Select(n => n.X).SequenceEqual([0, 250, 600]);
            BoardLayout.Align(trio, AlignMode.Right);
            BoardLayout.Align(trio, AlignMode.Top);
            alignOk &= trio.All(n => n.X + n.Width == 700 && n.Y == 0);

            // 磁吸：左緣差 5 會吸上並畫線，差太遠不動
            var (snapBy, snapLines) = BoardLayout.Snap(new Rect(105, 300, 80, 50), [new Rect(100, 0, 200, 100)], 7);
            alignOk &= snapBy == new Vector(-5, 0) && snapLines is [var guide] && guide == (new Point(100, 0), new Point(100, 350));
            alignOk &= BoardLayout.Snap(new Rect(120, 300, 80, 50), [new Rect(100, 0, 300, 100)], 7) is { By: { X: 0, Y: 0 }, Lines.Count: 0 };

            // 便利貼轉任務：沒有標題時第一行當名稱，其餘進備註
            var noteTaskOk = new NoteItem { Content = "買票\n週五前\n兩張" }.ToTask() is { Title: "買票", Note: "週五前\n兩張", InBacklog: true }
                && new NoteItem { Title = "旅行", Content = "買票" }.ToTask() is { Title: "旅行", Note: "買票" }
                && new NoteItem { Content = " \n " }.ToTask() == null;

            var parsedOk = NaturalDateParser.TryParse("明天 繳電費", out var d1, out var t1)
                && d1.Date == DateTime.Today.AddDays(1) && t1 == "繳電費";

            var settings = new Settings();
            settings.SetWidgetPlacement("main", new Placement(10, 20, 300, 400));
            var topoOk = settings.GetWidgetPlacement("main") == new Placement(10, 20, 300, 400) && settings.Locked;

            var allDayEv = new GoogleEvent { IsAllDay = true, Start = new DateTime(2026, 12, 8), End = new DateTime(2026, 12, 10) };
            var timedEv = new GoogleEvent { IsAllDay = false, Start = new DateTime(2026, 12, 8, 14, 0, 0), End = new DateTime(2026, 12, 8, 15, 0, 0) };
            var gcal = allDayEv.OccursOn(new DateTime(2026, 12, 8)) && allDayEv.OccursOn(new DateTime(2026, 12, 9))
                && !allDayEv.OccursOn(new DateTime(2026, 12, 10))
                && timedEv.OccursOn(new DateTime(2026, 12, 8)) && !timedEv.OccursOn(new DateTime(2026, 12, 9));

            // The input line: !date, #where, @time.
            var today = DateTime.Today;
            var backlogEntry = QuickEntry.Parse("提交論文提案草稿 !明天 #backlog");
            var meeting = QuickEntry.Parse("團隊會議 @15:00-16:30");
            var dentist = QuickEntry.Parse("看牙 @明天9");
            var plain = QuickEntry.Parse("寄信給 a@b.com #進行中 !");
            var quick = backlogEntry is { Title: "提交論文提案草稿", Backlog: true, IsEvent: false } && backlogEntry.Due == today.AddDays(1)
                && meeting.Title == "團隊會議" && meeting.EventStart == today.AddHours(15) && meeting.EventEnd == today.AddHours(16.5)
                && dentist.EventStart == today.AddDays(1).AddHours(9) && dentist.EventEnd == today.AddDays(1).AddHours(10)
                && plain is { Title: "寄信給 a@b.com !", Column: 1, Backlog: false, Due: null, IsEvent: false }
                && !QuickEntry.Parse("x @25:00").IsEvent
                && QuickEntry.Parse("買牛奶 #記 @15:00") is { Title: "買牛奶", Note: true, IsEvent: false }
                && QuickEntry.Suggest("!明", DateTime.Now) is [("!明天", _, _), ("", _, _)]
                && QuickEntry.Suggest("@15", DateTime.Now)[0].Token == "@15:00"
                && QuickEntry.Suggest("@明天14", DateTime.Now)[1].Token == "@明天14:00-15:00"
                && QuickEntry.Suggest("#back", DateTime.Now) is [("#待辦池", _, _)];

            // 更新：只認比較新的版本；替換到一半失敗要全部還原
            const string release = """{"tag_name":"v2.2.0","assets":[{"name":"DeskHub-v2.2.0-win-x64.zip","digest":"sha256:ab","browser_download_url":"u"}]}""";
            var updateOk = Updater.Parse(release, new Version(2, 1, 1, 0)) == new UpdateInfo(new Version(2, 2, 0), "u", "ab")
                && Updater.Parse(release, new Version(2, 2, 0, 0)) == null;
            var (from, to) = (dir.CreateSubdirectory("from").FullName, dir.CreateSubdirectory("to").FullName);
            string Read(string name) => File.ReadAllText(Path.Combine(to, name));
            foreach (var name in new[] { "a", "b", "c" }) File.WriteAllText(Path.Combine(from, name), "new");
            foreach (var name in new[] { "a", "b" }) File.WriteAllText(Path.Combine(to, name), "old");
            using (File.Open(Path.Combine(to, "b"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { Updater.ReplaceFiles(from, to); updateOk = false; }
                catch (IOException) { }
            }
            updateOk &= Read("a") == "old" && Read("b") == "old" && Directory.GetFiles(to).Length == 2;
            Updater.ReplaceFiles(from, to);
            updateOk &= Read("a") == "new" && Read("b") == "new" && Read("c") == "new" && Directory.GetFiles(to).Length == 3;

            var themeOk = ThemeFiles.BuiltIn.Count == 9;
            var testDict = new ResourceDictionary();
            foreach (var theme in ThemeFiles.BuiltIn)
            {
                theme.ApplyResources(testDict);
                themeOk &= testDict.Contains("RootBackground")
                    && testDict.Contains("Text")
                    && testDict.Contains("Accent")
                    && testDict.Contains("RootCornerRadius");
                // 強調色不論預設、自訂或誤填透明，都要看得清楚
                foreach (var hex in new[] { null, "#E6AF58", "#C6AFFA", "#1A1326", "#00FFFFFF" })
                {
                    theme.ApplyResources(testDict);
                    ThemeManager.ApplyAccent(testDict, hex);
                    var accent = ((SolidColorBrush)testDict["Accent"]).Color;
                    themeOk &= accent.A == 255
                        && ThemeManager.Contrast(accent, ((SolidColorBrush)testDict["DialogPanel"]).Color) >= 4.5
                        && ThemeManager.Contrast(accent, ((SolidColorBrush)testDict["AccentText"]).Color) >= 4;
                }
            }

            return safeOk && loaded && reopened && old && kept && oldNotesOk && cycleOk && alignOk && noteTaskOk && parsedOk && topoOk && gcal && quick && updateOk && themeOk;
        }
        finally { dir.Delete(true); }
    }
}
