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
        BookmarkletServer.Start();
        BoardText.Start();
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
        SessionEnding += (_, _) => { Hub.Save(); SyncService.Flush(); };
        Activated += (_, _) => SyncService.OnActivated();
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

        _ = SyncService.StartAsync();
        var lastGitHub = DateTime.MinValue;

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
            if (Settings.Current.GitHubImport && (DateTime.Now - lastGitHub).TotalMinutes >= 10)
            {
                lastGitHub = DateTime.Now;
                _ = GitHubIssues.ImportAsync();
            }
            SyncService.Tick();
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
        BookmarkletServer.Stop();
        Pomodoro.Stop();
        WorkspaceWindow.ForceClose();
        Hub.Save();
        SyncService.Flush();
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
            Hub.Tasks.Add(new TodoTask { Title = "WPF 動畫效能筆記", InInbox = true, Source = "bookmarklet", SourceUrl = "https://example.com/wpf" });
            Hub.GoogleEvents.Clear();
            Hub.GoogleEvents.AddRange([
                new GoogleEvent { Id = "d1", Title = "設計討論", Start = today.AddHours(10), End = today.AddHours(11.5) },
                new GoogleEvent { Id = "d2", Title = "週會", Start = today.AddHours(20), End = today.AddHours(21) },
                new GoogleEvent { Id = "d3", Title = "線上課程", Start = today.AddHours(20.5), End = today.AddHours(22) },
                new GoogleEvent { Id = "d4", Title = "發佈日", Start = today.AddDays(1), End = today.AddDays(2), IsAllDay = true },
            ]);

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

            WorkspaceWindow.Open("home");
            await Task.Delay(700);
            if (WorkspaceWindow.CaptureRoot is { } root0)
                SaveElementPng(root0, Path.Combine(outputDir, "workspace-home.png"));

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
        Put("assets/mascot/manifest.json", "{}");
        Put("assets/mascot/fx/zzz.png", "備份的圖");
        Put("google_auth.dat", "token");
        var zip = At("out.zip");
        Backup.Pack(zip, Backup.ReadTexts(dir), Backup.MediaFiles(dir));
        using (var made = System.IO.Compression.ZipFile.OpenRead(zip))
        {
            var names = made.Entries.Select(x => x.FullName).ToList();
            using var reader = new StreamReader(made.GetEntry("settings.json")!.Open());
            if (names.Contains("google_auth.dat") || !names.Contains("attachments/a.png") || !names.Contains("assets/mascot/manifest.json") || reader.ReadToEnd().Contains("s3cret")) return false;
        }

        // 備份之後的修改：還原後要消失，但留在「還原前」備份裡
        Put("todo.json", """[{"Title":"之後"}]""");
        Put("boards/b2.json", """{"Id":"b2"}""");
        Put("assets/mascot/fx/zzz.png", "之後的圖");
        Backup.Stage(zip, dir);
        var ok = File.ReadAllText(At("todo.json")).Contains("之後");
        Backup.Apply(dir);
        ok &= File.ReadAllText(At("todo.json")).Contains("備份時") && !File.Exists(At("boards/b2.json")) && File.Exists(At("boards/b1.json"))
            && File.ReadAllText(At("assets/mascot/fx/zzz.png")) == "備份的圖"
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
            [("todo.json", "[]"), ("notes.json", "[]"), ("assets/mascot/fx/../../../evil.png", "x")],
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

        // 工作站的按鍵在每一頁都有效，不能和頁面自己的重複
        var keys = Shortcuts.All.Take(2).SelectMany(g => g.Items).Select(i => i.Keys).ToList();
        ok &= keys.Distinct().Count() == keys.Count;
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

        // N13 來源欄位防重複 + N14 收件匣 + N17 書籤按鈕核心邏輯
        var prevTasks = Hub.Tasks.ToList();
        try
        {
            Hub.Tasks.Clear();
            var (dup1, id1, _) = BookmarkletServer.AddToInboxCore("範例網頁", "https://example.com/page/#sec", "備註");
            var (dup2, id2, _) = BookmarkletServer.AddToInboxCore("重複網頁", "https://example.com/page", "");
            ok &= !dup1 && dup2 && id1 == id2 && Hub.Tasks.Count == 1 && Hub.Tasks[0] is { InInbox: true, Source: "bookmarklet", IsFromExternal: true };
            ok &= Hub.Tasks[0].SameSource("bookmarklet", "", "https://example.com/page/") && !Hub.Tasks[0].NeedsReminder(DateTime.Now);
            // 確認前不能出現在看板、時間線或 Google；開始做就算確認
            ok &= !Hub.LiveTasks.Any();
            KanbanView.Move(Hub.Tasks[0], KanbanView.Backlog);
            ok &= Hub.LiveTasks.Single() is { InBacklog: true, InInbox: false };
            // Gmail 這類網站每封信只差在 # 後面；影片代碼只差大小寫也是不同頁
            ok &= !BookmarkletServer.AddToInboxCore("信一", "https://mail.example/#inbox/a1", "").Duplicate && !BookmarkletServer.AddToInboxCore("信二", "https://mail.example/#inbox/b2", "").Duplicate
                && !BookmarkletServer.AddToInboxCore("影片一", "https://v.example/Ab", "").Duplicate && !BookmarkletServer.AddToInboxCore("影片二", "https://v.example/aB", "").Duplicate;
        }
        finally
        {
            Hub.Tasks.Clear();
            Hub.Tasks.AddRange(prevTasks);
        }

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
        public bool Revoked, TasksOff;
        public bool Missing, Linked;
        public int Created;
        public string Status = "confirmed";

        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage req, CancellationToken ct)
        {
            var url = req.RequestUri!.AbsoluteUri;
            System.Net.Http.HttpResponseMessage Reply(string json, int code = 200) => new((System.Net.HttpStatusCode)code) { Content = new System.Net.Http.StringContent(json) };
            if (url.Contains("oauth2")) return Reply("""{"error":"invalid_grant"}""", 400);
            if (Revoked) return Reply("{}", 401);
            if (url.Contains("/users/@me/lists")) return Reply("""{"items":[{"id":"L"}]}""");
            if (url.Contains("tasks/v1")) return TasksOff ? Reply("""{"error":{"message":"disabled"}}""", 403) : url.Contains("pageToken")
                ? Reply("""{"items":[{"id":"g2","title":"第二頁","status":"needsAction"},{"id":"g3","title":" "}]}""")
                : Reply("""{"items":[{"id":"g1","title":"手機記的","notes":"備註","due":"2026-12-30T00:00:00.000Z","webViewLink":"https://tasks.google.com/task/g1"}],"nextPageToken":"p"}""");
            if (url.Contains("privateExtendedProperty")) return Reply(Linked ? """{"items":[{"id":"e1"}]}""" : """{"items":[]}""");
            if (url.Contains("calendarList")) return Reply("""{"items":[{"id":"cal","summary":"主","primary":true,"accessRole":"owner"}]}""");
            if (req.Method == System.Net.Http.HttpMethod.Post || req.Method == System.Net.Http.HttpMethod.Patch)
            {
                if (Missing && req.Method == System.Net.Http.HttpMethod.Patch) return Reply("{}", 404);
                if (req.Method == System.Net.Http.HttpMethod.Post) (Missing, Status, Created) = (false, "confirmed", Created + 1);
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

        // 另一台裝置已經建好行程、紀錄還沒傳過來：沿用，不再建一個
        var created = google.Created;
        (google.Linked, task.GoogleEventId) = (true, null);
        ok &= Sync() && task.GoogleEventId == "e1" && google.Created == created;

        ok &= Wait(GoogleCalendarService.SyncAllAsync()) && Hub.GoogleEvents.Count == 255 && !GoogleCalendarService.NeedsReconnect;
        // Google Tasks 進收件匣，日期不受時區影響；丟掉的不再回來，讀不到時日曆照常同步
        Settings.Current.GoogleTasksImport = true;
        List<TodoTask> Phone() => Hub.Tasks.Where(t => t.Source == "google-tasks").ToList();
        ok &= Wait(GoogleCalendarService.SyncAllAsync()) && Phone() is [{ Title: "手機記的", Note: "備註", InInbox: true } first, { DueDate: null }] && first.DueDate == new DateTime(2026, 12, 30);
        Hub.Tasks.RemoveAll(t => t.Source == "google-tasks");
        ok &= Wait(GoogleCalendarService.SyncAllAsync()) && Phone().Count == 0;
        google.TasksOff = true;
        ok &= Wait(GoogleCalendarService.SyncAllAsync()) && GoogleCalendarService.TasksStatus.Contains("Google Tasks API") && Settings.Current.ImportSeen["google-tasks"].Count == 2;
        Settings.Current.GoogleTasksImport = false;
        // 授權被撤銷：第一次同步失敗，下一次換不到憑證就要求重新連結
        Settings.Current.GoogleClientId = "id";
        google.Revoked = true;
        ok &= !Sync() && !Sync() && GoogleCalendarService.NeedsReconnect;
        GoogleCalendarService.Disconnect();
        return ok && !GoogleCalendarService.NeedsReconnect;
    }

    // 真的把工作站開出來：視窗屬性可能蓋掉還原的位置，只看設定檔測不到。
    static bool WorkspacePlacementTest()
    {
        Current.ShutdownMode = ShutdownMode.OnExplicitShutdown; // 關掉測試視窗時不要跟著結束
        ThemeManager.ApplyCurrent();
        Point OpenAt(Placement p)
        {
            Settings.Current.SetWidgetPlacement("workspace", p);
            WorkspaceWindow.Open();
            var window = Current.Windows.OfType<WorkspaceWindow>().Single();
            var at = new Point(window.Left, window.Top);
            WorkspaceWindow.ForceClose();
            return at;
        }
        return OpenAt(new Placement(23, 17, 960, 600)) == new Point(23, 17)
            && OpenAt(new Placement(-90000, 17, 960, 600)).X > -90000; // 存的位置已經不在任何螢幕上
    }

    static bool HomeTest()
    {
        // 時間軸：重疊的往下排，前面空出來就回到第一列
        var ok = TimeAxis.Pack([(0, 100), (50, 100), (120, 50), (300, 40)]).SequenceEqual([0, 1, 0, 0]);

        var task = new TodoTask { Title = "今天的", DueDate = DateTime.Today };
        var mail = new TodoTask { Title = "還沒確認", InInbox = true, DueDate = DateTime.Today };
        Hub.Tasks.AddRange([task, mail]);
        ok &= HomeView.TodayTasks().Contains(task) && !HomeView.TodayTasks().Contains(mail);

        // 今天的清單超過三項才能捲，還有項目的那一側變透明；做完的算進進度
        WorkspaceWindow.Open("home");
        var home = WorkspaceWindow.HomeViewForTest!;
        ok &= home.FadesAt(0) == (false, false);
        var more = Enumerable.Range(0, 5).Select(i => new TodoTask { Title = $"多 {i}", DueDate = DateTime.Today }).ToList();
        Hub.Tasks.AddRange(more);
        ok &= home.FadesAt(0) == (false, true) && home.FadesAt(40) == (true, true) && home.FadesAt(9999) == (true, false);
        var doneBefore = HomeView.DoneToday();
        more[0].SetColumn(2);
        (more[1].Column, more[1].CompletedAt) = (2, DateTime.Now.AddDays(-1));
        ok &= HomeView.DoneToday() == doneBefore + 1;
        Hub.Tasks.RemoveAll(more.Contains);
        WorkspaceWindow.ForceClose();

        // 真的開出來，每種範圍都畫一次
        var days = Settings.Current.HomeDays;
        foreach (var range in new[] { 1, 3, 7, 14 })
        {
            Settings.Current.HomeDays = range;
            WorkspaceWindow.Open();
            ok &= WorkspaceWindow.CaptureRoot != null;
            WorkspaceWindow.ForceClose();
        }
        Settings.Current.HomeDays = days;
        Hub.Tasks.RemoveAll(t => t == task || t == mail);
        return ok;
    }

    static bool ReviewTest()
    {
        var monday = new DateTime(2026, 12, 21);
        TodoTask late = new() { Title = "又逾期又卡住", Column = 1, StartedAt = monday, DueDate = monday }, done = new() { Title = "做完", Column = 2, CompletedAt = monday.AddDays(6).AddHours(23) },
            next = new() { Title = "下週才完成", Column = 2, CompletedAt = monday.AddDays(7) };
        var report = WeeklyReviewReport.Build([late, done, next], monday, monday.AddDays(7));
        return report is { CompletedThisWeek: [var only], OverdueTasks.Count: 1, StuckTasks.Count: 1, AttentionCount: 1 } && only == done
            && report.ToMarkdown() is var text && text.Contains("## 完成（1）") && text.Contains("- 做完（12/27 完成）") && !text.Contains("下週才完成");
    }

    static bool GitHubTest()
    {
        var (items, count) = GitHubIssues.Parse("""
            [{"number":7,"title":"修正","body":null,"html_url":"https://github.com/a/b/issues/7","repository":{"full_name":"a/b"}},
             {"number":8,"title":"PR","body":"","html_url":"https://github.com/a/b/pull/8","repository":{"full_name":"a/b"},"pull_request":{}}]
            """);
        var ok = count == 2 && items is [{ Id: "a/b#7", Title: "修正", Note: "a/b#7" }];
        ok &= Imports.Add("github", items) == 1 && Imports.Add("github", items) == 0;
        Hub.Tasks.RemoveAll(t => t.Source == "github");
        ok &= Imports.Add("github", items) == 0; // 丟掉的不再帶入
        return ok && Imports.Add("github", []) == 0 && Imports.Add("github", items) == 1 && Hub.Tasks.RemoveAll(t => t.Source == "github") == 1; // 關閉後重開要再出現
    }

    static bool OutlineTest(string dir)
    {
        var tasks = new List<TodoTask>();
        var lost = new List<BoardNode>();
        var board = new BoardData { Name = "原名" };
        string? Apply(string text) => BoardOutline.Apply(text, board, tasks, lost);
        BoardNode Node(string title) => board.Nodes.Single(n => n.Title == title);
        bool Linked(string from, string to, string label) => board.Edges.Any(e => e.FromId == Node(from).Id && e.ToId == Node(to).Id && e.Label == label);
        const string text = "# DeskHub\r\n<!-- 說明 -> -->\r\n工作站\r\n\t時間線\r\n\t白板\r\n\t\t文字架構\r\n任務\r\n  - [x] 重複任務\r\n  - [ ] 附件\r\n白板 -> 任務 : 節點可轉任務\r\n";
        var ok = Apply(text) == null && board is { Name: "DeskHub", Nodes.Count: 7, Edges.Count: 6 }
            && Linked("工作站", "白板", "") && Linked("白板", "文字架構", "") && Linked("白板", "任務", "節點可轉任務")
            && Node("重複任務") is { Kind: "task", Done: true } && Node("附件") is { Kind: "task", Done: false } && Node("白板").X > Node("工作站").X;

        // 搬位置、改名都沿用原本的節點；連到待辦的不改完成狀態
        var (moved, renamed) = (Node("附件"), Node("時間線"));
        (moved.ChildBoardId, moved.LinkedTaskId, moved.Done, renamed.ColorTag) = ("c", "t", true, "sky");
        ok &= Apply("工作站\n  日程\n  白板\n    文字架構\n任務\n  [x] 重複任務\n  [ ] 附件") == null && Node("日程") == renamed && renamed.ColorTag == "sky" && board.Edges.Count == 5;
        ok &= Apply("工作站\n  日程\n  白板\n    文字架構\n    [ ] 附件\n任務\n  [x] 重複任務") == null && Node("附件") == moved && moved is { ChildBoardId: "c", Done: true };
        // 剪下存檔、再貼上存檔
        ok &= Apply("工作站\n  白板\n    文字架構\n    [ ] 附件\n任務\n  [x] 重複任務") == null && board.Nodes.Count == 6
            && Apply("工作站\n  白板\n    文字架構\n    [ ] 附件\n任務\n  [x] 重複任務\n  日程") == null && Node("日程") == renamed && Linked("任務", "日程", "");

        // 寫到一半或寫錯：說出第幾行，白板不變
        var (nodes, edges) = (board.Nodes, board.Edges);
        foreach (var (bad, line) in new[] { ("甲\n甲 ->", 2), ("甲\n甲 -> 乙", 2), ("甲\n  乙\n  乙\n甲 -> 乙", 4), ("甲\n    乙\n  丙", 3), ("甲\n[ ]", 2), ("甲\n# 名稱", 2), ("甲\n##", 2), ("甲\n甲 -> 甲", 2) })
            ok &= Apply(bad)?.StartsWith($"第 {line} 行") == true;
        ok &= Apply(" \n") != null && board.Nodes == nodes && board.Edges == edges;

        // 手動排過、有群組和圖片的白板：原有的不動，新的不重疊，寫不出來的線留著
        board = new() { Name = "手排" };
        BoardNode Put(string kind, string title, double x, double y, string? group = null)
        {
            var n = new BoardNode { Kind = kind, Title = title, X = x, Y = y, Width = 240, Height = 120, GroupId = group };
            board.Nodes.Add(n);
            return n;
        }
        var g = Put("group", "前置", 0, 0);
        (g.Width, g.Height) = (300, 220);
        var (a, b, pic) = (Put("text", "甲", 20, 60, g.Id), Put("text", "乙", 500, 10), Put("image", "圖", 830, 10));
        board.Edges = [new() { FromId = a.Id, ToId = b.Id, Label = "接著", Color = "sky" }, new() { FromId = b.Id, ToId = pic.Id }];
        var written = BoardOutline.Write(board, tasks);
        ok &= written.Contains("\n- 乙\n\n## 前置\n- 甲\n\n甲 -> 乙 : 接著\n") && !written.Contains("圖")
            && Apply(written.Replace("- 乙", "- 乙\n  - 丙\n  - 丁").Replace("- 甲\n", "- 甲\n- 戊\n").Replace("接著", "然後") + "\n## 之後\n己") == null;
        ok &= (a.X, a.Y, b.X, b.Y, pic.X) == (20, 60, 500, 10, 830) && a.GroupId == g.Id && Node("戊").GroupId == g.Id && Node("己").GroupId == Node("之後").Id
            && Linked("甲", "乙", "然後") && board.Edges.First(e => e.Label == "然後").Color == "sky" && Linked("乙", "圖", "") && Linked("乙", "丙", "");
        static Rect Box(BoardNode n) => new(n.X, n.Y, n.Width, n.Height);
        var cards = board.Nodes.Where(n => n.Kind != "group").ToList();
        ok &= cards.All(n => cards.All(m => m == n || Rect.Intersect(Box(n), Box(m)) is { IsEmpty: true } or { Width: 0 } or { Height: 0 }))
            && cards.Where(n => n.GroupId != null).All(n => Box(board.Nodes.Single(m => m.Id == n.GroupId)).Contains(Box(n)));

        // 任何白板轉成文字再轉回來，內容和位置都不變
        var random = new Random(7);
        string[] titles = ["甲", "乙", "丙", "丁", "甲", "一：二", "a: b", "- 項目", "[x] 做", "# 井", "x -> y", "", " 空白 ", "兩\n行", "C#"], labels = ["", "", "說明", "a -> b", "甲：乙"];
        for (var i = 0; i < 300; i++)
        {
            board = new() { Name = "隨機" };
            var ids = Enumerable.Range(0, random.Next(0, 3)).Select(k => Put("group", k == 0 ? "區一" : titles[random.Next(titles.Length)], k * 900, 0).Id).Append(null).ToList();
            for (var k = random.Next(1, 9); k > 0; k--)
                Put(random.Next(5) switch { 0 => "image", 1 => "task", _ => "text" }, titles[random.Next(titles.Length)], random.Next(900), random.Next(900), ids[random.Next(ids.Count)]).Done = random.Next(2) == 0;
            foreach (var n in board.Nodes) { if (n.Kind != "task") n.Done = false; if (random.Next(9) == 0) n.LinkedTaskId = "不在"; }
            for (var k = random.Next(0, 10); k > 0; k--)
                board.Edges.Add(new() { FromId = board.Nodes[random.Next(board.Nodes.Count)].Id, ToId = board.Nodes[random.Next(board.Nodes.Count)].Id, Label = labels[random.Next(labels.Length)], Arrow = "both" });
            board.Edges = board.Edges.Where(e => e.FromId != e.ToId).DistinctBy(e => (e.FromId, e.ToId)).ToList();
            string State() => System.Text.Json.JsonSerializer.Serialize(new { N = board.Nodes.OrderBy(n => n.Id), E = board.Edges.OrderBy(e => e.Id) });
            var (before, first) = (State(), BoardOutline.Write(board, tasks));
            if (BoardOutline.Apply(first, board, tasks) is { } why || State() != before || BoardOutline.Write(board, tasks) != first)
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "deskhub-outline.txt"), $"{i}\n{first}\n{before}\n{State()}\n{BoardOutline.Write(board, tasks)}");
                return false;
            }
        }

        // 真的存檔，等監看把白板換掉；工作站開著時也要一起換，反過來改白板也要寫回檔案
        var saved = new BoardData { Name = "專案/一", Nodes = [new() { Kind = "text", Title = "甲", X = 300, Y = 200 }] };
        BoardStore.SaveBoard(saved);
        File.WriteAllText(Path.Combine(dir, "專案_一.md"), "別人的檔案");
        var file = BoardText.Link(saved, dir);
        var id = saved.Id;
        ok &= Path.GetFileName(file) == "專案_一 (2).md" && File.ReadAllText(Path.Combine(dir, "專案_一.md")) == "別人的檔案" && File.ReadAllText(file).Contains("- 甲\n");
        static void Pump(int ms)
        {
            var frame = new DispatcherFrame();
            _ = Task.Delay(ms).ContinueWith(_ => frame.Continue = false);
            Dispatcher.PushFrame(frame);
        }
        static bool Becomes(Func<bool> done)
        {
            var until = DateTime.UtcNow.AddSeconds(5);
            while (!done() && DateTime.UtcNow < until) Pump(50);
            return done();
        }
        WorkspaceWindow.ShowBoardNode(id, null);
        File.WriteAllText(file + ".new", "# 新名稱\n\n甲\n\t乙\n\t丙");
        File.Move(file + ".new", file, overwrite: true);
        ok &= Becomes(() => BoardStore.LoadBoard(id) is { Name: "新名稱", Nodes.Count: 3 }) && BoardStore.LoadBoard(id).Nodes.Single(n => n.Title == "甲") is { X: 300, Y: 200 };
        Pump(500);
        ok &= File.ReadAllText(file) == "# 新名稱\n\n甲\n\t乙\n\t丙"; // 只是讀進來，不重寫使用者的排版
        var edited = BoardStore.LoadBoard(id);
        edited.Nodes.Single(n => n.Title == "丙").Title = "丙改";
        edited.Nodes.Add(new() { Kind = "task", Title = "丁", Done = true });
        WorkspaceWindow.SaveBoard(edited);
        ok &= Becomes(() => File.ReadAllText(file) is var t && t.Contains("  - 丙改\n") && t.Contains("- [x] 丁\n"));
        // 文字寫到一半時，白板的修改不能蓋掉它
        File.WriteAllText(file, "甲\n甲 -> 戊");
        ok &= Becomes(() => BoardText.ProblemOf(id) != null) && BoardStore.LoadBoard(id).Nodes.Count == 4;
        WorkspaceWindow.SaveBoard(BoardStore.LoadBoard(id));
        Pump(500);
        ok &= File.ReadAllText(file) == "甲\n甲 -> 戊";
        BoardText.Unlink(id);

        // 白板旁的大綱：打字更新圖、圖改了更新文字、寫錯不動圖，連續打字只算一步復原
        static string Key(string text, Func<string, int, int, (int Start, int Length, string Text)> edit) // | 是游標，兩個 | 是選取範圍
        {
            var (start, end) = (text.IndexOf('|'), text.LastIndexOf('|'));
            var plain = text.Replace("|", "");
            var change = edit(plain, start, start == end ? 0 : end - start - 1);
            return plain.Remove(change.Start, change.Length).Insert(change.Start, change.Text).Replace("\r\n", "\n");
        }
        ok &= Key("- 甲|", OutlineKeys.Enter) == "- 甲\n- " && Key("  - [x] 甲|", OutlineKeys.Enter) == "  - [x] 甲\n  - [ ] " && Key("- 甲\n  - |", OutlineKeys.Enter) == "- 甲\n- "
            && Key("- 甲\n- |", OutlineKeys.Enter) == "- 甲\n" && Key("# 名|", OutlineKeys.Enter) == "# 名\n" && Key("|- 甲", OutlineKeys.Enter) == "\n- 甲";
        ok &= Key("- 甲\n- 乙|", (t, s, l) => OutlineKeys.Indent(t, s, l, false)) == "- 甲\n  - 乙" && Key("|- 甲\n- 乙\n|- 丙", (t, s, l) => OutlineKeys.Indent(t, s, l, false)) == "  - 甲\n  - 乙\n- 丙"
            && Key("|  - 甲\n\t- 乙\n- 丙|", (t, s, l) => OutlineKeys.Indent(t, s, l, true)) == "- 甲\n- 乙\n- 丙";
        ok &= OutlineKeys.Ready("- 甲\r\n  - \r\n- [ ] \r\n乙") == "- 甲\r\n\r\n\r\n乙" && OutlineKeys.Follow("甲\n乙", "新\n甲\n乙", 3) == 5 && OutlineKeys.Follow("甲\n乙", "甲\n乙\n丙", 1) == 1 && OutlineKeys.Follow("甲乙丙", "甲丙", 2) == 1;

        var view = WorkspaceWindow.BoardViewForTest!;
        List<string> Titles() => BoardStore.LoadBoard(id).Nodes.Select(n => n.Title).Order().ToList();
        var opened = view.TypeOutline(null);
        ok &= opened.StartsWith("# 新名稱\r\n") && !opened.Contains("<!--") && opened.Contains("  - 丙改");
        var start = Titles();
        view.TypeOutline("- 戊\r\n  - 己\r\n  - ");
        ok &= Titles().SequenceEqual(new[] { "己", "戊" }.Order()) && view.TypeOutline(null) == "- 戊\r\n  - 己\r\n  - "; // 打字的內容不會被重排
        view.TypeOutline("- 戊\r\n  - 己\r\n  - 庚");
        view.TypeOutline("- 戊\r\n  - 己\r\n甲 ->");
        ok &= view.OutlineProblem?.StartsWith("第 3 行") == true && Titles().Count == 3;
        view.TypeOutline("- 戊\r\n  - 己\r\n  - 庚\r\n- 辛");
        ok &= view.OutlineProblem == null && Titles().Count == 4;
        foreach (var next in new[] { "## 區\n- 戊\n  - 己\n- 辛\n\n- 壬", "- 戊\n  - [x] 己\n- 辛二\n\n## 區\n- 壬\n\n戊 -> 壬 : 線", "- 戊\n  - 己\n  - 庚\n- 辛" })
        {
            view.TypeOutline(next);
            ok &= view.OutlineProblem == null && view.DrawnInFull();
        }
        // 箭頭後面列出名稱：重複的和自己不列，接著打字會篩選，對不上就收起來
        view.TypeOutline("# 名\r\n\r\n- 甲乙\r\n  - [x] 丙\r\n- 同\r\n- 同\r\n\r\n## 區\r\n- 丁\r\n\r\n");
        ok &= view.JumpLine("丙") == 4 && view.JumpLine("區") == 8 && view.JumpLine("丁") == 9;
        ok &= view.TypeLink("甲乙").Count == 0 && view.TypeLink(" ->").SequenceEqual(["丙", "丁"]) && view.TypeLink(" ").Count == 2 && view.TypeLink("丁").SequenceEqual(["丁"]);
        ok &= view.PressOutline(System.Windows.Input.Key.Enter).EndsWith("\r\n甲乙 -> 丁") && view.TypeLink(" ->").SequenceEqual(["甲乙", "丙"]) && view.PressOutline(System.Windows.Input.Key.Enter).EndsWith("-> 丁 -> 甲乙");
        ok &= view.TypeLink("\n丙 -> 新").Count == 0 && view.PressOutline(System.Windows.Input.Key.Enter).EndsWith("新\r\n") && view.TypeLink("- 戊").Count == 0 && view.PressOutline(System.Windows.Input.Key.Enter).EndsWith("- 戊\r\n- ") && view.PressOutline(System.Windows.Input.Key.Tab).EndsWith("\r\n  - ");
        view.UndoBoard();
        ok &= Titles().SequenceEqual(start) && view.TypeOutline(null).Contains("  - 丙改");
        var outside = BoardStore.LoadBoard(id);
        outside.Nodes.Add(new() { Kind = "text", Title = "外面加的" });
        WorkspaceWindow.SaveBoard(outside);
        ok &= view.TypeOutline(null).Contains("- 外面加的");

        // 從 VS Code 的記錄挑資料夾：最近用的在前，同名的優先，不存在、整個磁碟和壞掉的記錄略過
        var storage = Path.Combine(dir, "storage");
        var (one, two) = (Directory.CreateDirectory(Path.Combine(dir, "專案 一")).FullName, Directory.CreateDirectory(Path.Combine(dir, "b#2")).FullName);
        var records = new[] { one, two, Path.Combine(dir, "沒有"), Path.GetPathRoot(dir)! }.Select(p => $"{{\"folder\":\"file:///{Uri.EscapeDataString(p.Replace('\\', '/')).Replace("%2F", "/")}\"}}").Append("{壞掉").ToList();
        for (var i = 0; i < records.Count; i++)
        {
            var record = Directory.CreateDirectory(Path.Combine(storage, $"{i}")).FullName;
            File.WriteAllText(Path.Combine(record, "workspace.json"), records[i]);
            File.WriteAllText(Path.Combine(record, "state.vscdb"), "");
            File.SetLastWriteTimeUtc(Path.Combine(record, "state.vscdb"), DateTime.UtcNow.AddDays(i));
        }
        ok &= BoardText.Folders("別的", storage) is [var newest, var older, var own] && (newest, older) == (two, one) && Path.GetFileName(own) == "DeskHub"
            && BoardText.Folders("專案 一", storage)[0] == one && BoardText.Folders("", Path.Combine(dir, "沒有")).Count == 1;

        // 小地圖：放開前畫面就要跟著移動
        ok &= WorkspaceWindow.MapMoves(new Point(1234, -567));
        ok &= WorkspaceWindow.PageFillsWhilePulling();
        WorkspaceWindow.ForceClose();
        return ok;
    }

    static bool ExchangeTest()
    {
        static BoardExchange.Imported Read(string json) => BoardExchange.Read(System.Text.Encoding.UTF8.GetBytes(json));
        const string sample = """
            {
              "format": "deskhub-board", "version": 1, "name": "影片企劃",
              "nodes": [
                { "id": "prep", "kind": "group", "title": "前置作業", "colorTag": "sky" },
                { "id": "script", "kind": "task", "title": "寫腳本", "content": "先列三個重點", "groupId": "prep", "done": true },
                { "id": "record", "kind": "task", "title": "錄影", "colorTag": "amber" },
                { "id": "ref", "kind": "link", "title": "參考影片", "url": "https://example.com/video" }
              ],
              "edges": [ { "from": "script", "to": "record", "label": "完成後" }, { "from": "ref", "to": "script" } ]
            }
            """;
        var first = Read(sample);
        if (first is not { Errors.Count: 0, Board: { Nodes.Count: 4, Edges.Count: 2 } board }) return false;
        var ok = board.Nodes[1].GroupId == board.Nodes[0].Id && Read(sample).Board!.Id != board.Id && Read(sample).Board!.Nodes[0].Id != board.Nodes[0].Id;

        // 匯出再匯入：ID 以外都相同；圖片連同它的連線略過，連動任務寫出目前的內容
        static string Shape(BoardData b)
        {
            int At(string? id) => b.Nodes.FindIndex(n => n.Id == id);
            return System.Text.Json.JsonSerializer.Serialize(new
            {
                b.Name,
                Nodes = b.Nodes.Select(n => new { n.Kind, n.Title, n.Content, n.ColorTag, n.Url, n.Done, n.Collapsed, n.X, n.Y, n.Width, n.Height, Group = At(n.GroupId) }),
                Edges = b.Edges.Select(e => new { From = At(e.FromId), To = At(e.ToId), e.FromAnchor, e.ToAnchor, e.Label, e.Style, e.Arrow, e.Color }),
            });
        }
        (board.Nodes[0].Width, board.Nodes[0].Collapsed, board.Nodes[2].X) = (board.Nodes[0].Width + 33, true, -812.5);
        (board.Edges[0].Style, board.Edges[0].Arrow, board.Edges[0].Color) = ("dashed", "both", "rose");
        var before = Shape(board);
        ok &= Shape(Read(BoardExchange.ToJson(board, []).Json).Board!) == before;
        var task = new TodoTask { Title = "任務\"標題#1\"", Note = "備註", Column = 2 };
        var picture = new BoardNode { Kind = "image", Title = "圖" };
        board.Nodes[2].LinkedTaskId = task.Id;
        board.Nodes[2].ChildBoardId = "x";
        board.Nodes.Add(picture);
        board.Edges.Add(new BoardEdge { FromId = picture.Id, ToId = board.Nodes[2].Id });
        board.Edges.Add(new BoardEdge { FromId = board.Nodes[2].Id, ToId = board.Nodes[1].Id }); // 繞成環
        var (json, files, subBoards) = BoardExchange.ToJson(board, [task]);
        ok &= files == 1 && subBoards == 1 && Read(json).Board is { Nodes.Count: 4, Edges.Count: 3 } again && again.Nodes[2] is { Title: "任務\"標題#1\"", Content: "備註", Done: true };
        var markdown = BoardExchange.ToMarkdown(board, [task]);
        ok &= markdown.StartsWith("# 影片企劃\n") && markdown.Contains("## 前置作業\n\n- [x] 寫腳本\n  先列三個重點") && markdown.Contains("- [參考影片](<https://example.com/video>)")
            && markdown.Contains("寫腳本 → 任務\"標題#1\"：完成後");
        var mermaid = BoardExchange.ToMermaid(board, [task]);
        ok &= mermaid.StartsWith("flowchart LR\n  subgraph n1[\"前置作業\"]\n    n2[\"✓ 寫腳本\"]\n  end\n") && mermaid.Contains("n3[\"✓ 任務#quot;標題#35;1#quot;\"]") && mermaid.Contains("n2 <-.->|\"完成後\"| n3");

        // 每種錯誤都擋下並指出位置
        static string Node(string body) => $$"""{"format":"deskhub-board","version":1,"name":"x","nodes":[{"id":"a","kind":"text"},{{{body}}}]}""";
        foreach (var (bad, message) in new (string, string)[]
        {
            ("{\n\"format\": oops", "第 2 行不是有效的 JSON。"),
            ("""{"format":"other"}""", "這不是 DeskHub 白板檔。"), ("[]", "這不是 DeskHub 白板檔。"),
            ("""{"format":"deskhub-board","version":2}""", "這個檔案的格式是第 2 版，請先更新 DeskHub。"),
            ("""{"format":"deskhub-board","version":1,"nodes":[]}""", "缺少 name。"),
            (Node("\"id\":\"b\""), "nodes[1]：缺少 kind。"),
            (Node("\"id\":\"a\",\"kind\":\"text\""), "nodes[1].id：「a」重複了。"),
            (Node("\"id\":\"b\",\"kind\":\"text\",\"groupId\":\"a\""), "nodes[1].groupId：「a」不是群組。"),
            (Node("\"id\":\"b\",\"kind\":\"link\",\"url\":\"file:///C:/x\""), "nodes[1].url：只接受 http 或 https 網址。"),
            (Node("\"id\":\"b\",\"kind\":\"text\",\"done\":true"), "nodes[1].done：只能用在 task。"),
            (Node("\"id\":\"b\",\"kind\":\"text\",\"x\":1e999"), "nodes[1].x：必須是數字。"),
            ("""{"format":"deskhub-board","version":1,"name":"x","nodes":[{"id":"a","kind":"text"}],"edges":[{"from":"a","to":"b"}]}""", "edges[0].to：找不到節點「b」。"),
        })
            ok &= Read(bad) is { Board: null } failed && failed.Errors.Contains(message);
        ok &= Read(Node("\"id\":\"b\",\"kind\":\"text\",\"done\":false,\"url\":null,\"colour\":1")) is { Board: not null, Skipped: ["colour"] };

        // 匯出圖片：離原點很遠的節點也要畫在圖中央
        var far = BoardStore.EnsureDefaultBoard();
        far.Nodes = [new BoardNode { Kind = "text", Title = "遠", X = 5000, Y = -3000, Width = 240, Height = 108 }];
        BoardStore.SaveBoard(far);
        var boardView = new CanvasBoardView();
        boardView.Measure(new Size(1000, 700));
        boardView.Arrange(new Rect(0, 0, 1000, 700));
        var picked = boardView.RenderImage();
        var pixels = new int[picked.PixelWidth * picked.PixelHeight];
        picked.CopyPixels(pixels, picked.PixelWidth * 4, 0);
        ok &= picked.PixelWidth == 640 && picked.PixelHeight == 376 && pixels[picked.PixelWidth * 188 + 320] != pixels[0];

        // 適應畫面：整塊都看得到，小白板不放大
        var view = new Size(1000, 700);
        var box = new Rect(-3000, 500, 4000, 900);
        ok &= new Rect(view).Contains(Rect.Transform(box, CanvasBoardView.Fit(box, view))) && CanvasBoardView.Fit(new Rect(0, 0, 200, 100), view).M11 == 1;
        return ok;
    }

    static bool TaskFilesTest(string dir)
    {
        var source = Path.Combine(dir, "報 告_1.txt");
        File.WriteAllText(source, "x");
        var task = new TodoTask { Title = "有附件" };
        var ok = TaskFiles.Import(task.Attachments, [source, dir, Path.Combine(dir, "沒有.txt")]) is { Length: > 0 } && task.Attachments is [var entry] && TaskFiles.NameOf(entry) == "報 告_1.txt";
        if (!ok) return false;
        var file = task.Attachments[0].Split('|')[0];
        bool Orphan() => AttachmentStore.FindOrphans().Any(f => f.Name == file);
        ok = File.Exists(AttachmentStore.ResolvePath(file)) && Orphan();
        Hub.Tasks.Add(task);
        ok &= !Orphan();
        Hub.Tasks.Remove(task);
        return ok && TaskFiles.NameOf("abc.png") == "abc.png";
    }

    static bool ImageTextTest()
    {
        var ok = ImageText.JoinCjk("繁 體 中文 DeskHub 白 板 v 2") == "繁體中文 DeskHub 白板 v 2";
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 460, 80));
            dc.DrawText(new FormattedText("DeskHub 2468", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 32, Brushes.Black, 1), new Point(20, 16));
        }
        var image = new RenderTargetBitmap(460, 80, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        var text = ImageText.ReadAsync(image).GetAwaiter().GetResult(); // null：這台電腦沒裝辨識語言，例如 CI
        return ok && (text == null || text.Contains("2468"));
    }

    static bool DailyTest()
    {
        static SearchPalette.Hit Hit(string title, string body) => new("", title, body, "", () => { });
        List<SearchPalette.Hit> all = [Hit("買菜", "週末 DeskHub"), Hit("DeskHub 週末", ""), Hit("別的", "週末")];
        var ok = SearchPalette.Find(all, " deskhub  週末 ").Select(h => h.Title).SequenceEqual(["DeskHub 週末", "買菜"]) && !SearchPalette.Find(all, "  ").Any();

        var now = DateTime.Now;
        var (first, second) = (new TodoTask { Title = "甲" }, new TodoTask { Title = "乙" });
        Hub.Tasks.AddRange([first, second]);
        Pomodoro.Start(first, now);
        Pomodoro.Start(second, now.AddMinutes(7.5)); // 換任務：前一個記 7 分鐘
        Pomodoro.Stop(now.AddHours(9)); // 睡眠很久也只算一輪
        ok &= first.FocusMinutes == 7 && second.FocusMinutes == Pomodoro.WorkMinutes && !Pomodoro.Running;
        Pomodoro.Start(null, now);
        Pomodoro.Stop(now.AddMinutes(5));
        ok &= first.FocusMinutes == 7 && second.FocusMinutes == Pomodoro.WorkMinutes; // 休息不記

        var today = DateTime.Today;
        (first.PlannedFor, first.DueDate, first.DueTime) = (today, today.AddDays(-1), TimeSpan.FromHours(9));
        DailyPlan.Decide(first, 0, today);
        ok &= first.PlannedFor == today.AddDays(1) && first.DueDate == today.AddDays(1) && first.DueTime == TimeSpan.FromHours(9);
        (second.PlannedFor, second.Column) = (today, 1);
        DailyPlan.Decide(second, 1, today);
        ok &= second is { PlannedFor: null, InBacklog: true, Column: 0 };
        Hub.Tasks.RemoveAll(t => t == first || t == second);
        return ok;
    }

    static bool SelfTest()
    {
        var dir = Directory.CreateTempSubdirectory("deskhub");
        Environment.SetEnvironmentVariable("DESKHUB_DATA_DIR", dir.CreateSubdirectory("data").FullName); // 要在第一次用到 DataDir 之前
        try
        {
            var safeOk = DataSafetyTest() && TrashTest() && BackupTest(dir.CreateSubdirectory("backup").FullName)
                && RepeatTest() && DueTimeTest() && IntakeTest(dir.FullName) && GoogleTest() && WorkspacePlacementTest() && HomeTest()
                && ExchangeTest() && TaskFilesTest(dir.FullName) && ImageTextTest() && DailyTest() && ReviewTest() && GitHubTest() && OutlineTest(dir.FullName) && SyncSelfTest.Run(dir.CreateSubdirectory("sync").FullName);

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
