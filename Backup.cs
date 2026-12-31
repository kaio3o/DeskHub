using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;

namespace DeskHub;

// 備份檔是 zip，裡面的路徑和資料夾相同。每日備份只含文字資料；附件和小熊貓素材要手動匯出才一起打包。附件不會被改寫，清理時也只移到資源回收筒，手動匯出才一起打包。
// 還原分兩步：先驗證並解壓到 restore\，重新啟動、還沒載入任何資料時才換上去。
static class Backup
{
    const int Keep = 7;
    const string AutoPrefix = "自動備份-";
    const string Secret = nameof(Settings.GoogleClientSecret);
    static readonly string[] Files = ["todo.json", "notes.json", "trash.json", "settings.json"];
    static readonly string[] JsonFolders = ["boards", "themes"];
    const string Attachments = "attachments";
    const string Mascot = "assets/mascot";
    static readonly string[] MascotFolders = [.. new[] { "angles", "expressions", "poses", "fx" }.Select(f => $"{Mascot}/{f}")];

    public static string Dir => Path.Combine(DataDir.Dir, "backups");

    static DateTime tried; // 失敗時當天不再重試，免得每 15 秒記一筆

    public static void Daily()
    {
        if (tried == DateTime.Today) return;
        tried = DateTime.Today;
        var target = Path.Combine(Dir, $"{AutoPrefix}{DateTime.Today:yyyyMMdd}.zip");
        if (File.Exists(target)) return;
        try
        {
            Hub.Save();
            Pack(target, ReadTexts(DataDir.Dir), []);
            Prune(Dir);
        }
        catch (Exception e) when (IsExpected(e)) { Log.Write("每日備份失敗", e); }
    }

    internal static void Prune(string dir)
    {
        foreach (var old in Directory.GetFiles(dir, AutoPrefix + "*.zip").OrderDescending(StringComparer.Ordinal).Skip(Keep)) File.Delete(old);
    }

    public static bool IsExpected(Exception e) =>
        e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or NotSupportedException;

    // 在 UI 執行緒呼叫：所有寫檔都在那裡，讀到的各檔才會是同一個時間點。
    public static List<(string Name, string Text)> ReadTexts(string dir)
    {
        var texts = new List<(string, string)>();
        foreach (var name in Files.Where(f => File.Exists(Path.Combine(dir, f))))
        {
            var text = AtomicFile.Read(Path.Combine(dir, name));
            if (name == "settings.json")
            {
                // 備份檔可能會放到雲端或交給別人，不帶密鑰
                if (JsonNode.Parse(text) is not JsonObject settings) continue;
                settings[Secret] = "";
                text = settings.ToJsonString(DataJson.Options);
            }
            texts.Add((name, text));
        }
        foreach (var folder in JsonFolders.Where(f => Directory.Exists(Path.Combine(dir, f))))
            foreach (var file in Directory.GetFiles(Path.Combine(dir, folder)).Where(IsJson))
                texts.Add(($"{folder}/{Path.GetFileName(file)}", AtomicFile.Read(file)));
        return texts;
    }

    // 附件和小熊貓素材：備份裡的名稱、檔案位置
    public static List<(string Name, string Path)> MediaFiles(string dir) =>
        [.. MascotFolders.Append(Mascot).Append(Attachments)
            .Where(f => Directory.Exists(Path.Combine(dir, f)))
            .SelectMany(f => Directory.GetFiles(Path.Combine(dir, f)).Select(p => ($"{f}/{Path.GetFileName(p)}", p)))
            .Where(f => IsKnown(f.Item1))];

    // 完整寫好才換上正式檔名，中途失敗不會留下壞掉的備份。
    public static void Pack(string target, List<(string Name, string Text)> texts, List<(string Name, string Path)> media)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + ".tmp";
        File.Delete(temp);
        try
        {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                foreach (var (name, text) in texts)
                {
                    using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                    writer.Write(text);
                }
                foreach (var (name, path) in media) zip.CreateEntryFromFile(path, name);
            }
            File.Move(temp, target, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    static bool IsJson(string path) => Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase); // GetFiles("*.json") 會連 .json.bak 一起比對到

    // 只收備份會寫出的路徑；zip 裡的 ..\ 或絕對路徑不能寫到資料夾外面。
    static bool IsKnown(string name) =>
        Files.Contains(name)
        || name.LastIndexOf('/') is > 0 and var cut && (name[..cut], name[(cut + 1)..]) is var (folder, file) && file.Length > 0 && file.Trim('.', ' ').Length > 0
            && file.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && (folder == Attachments || (JsonFolders.Contains(folder) || folder == Mascot) && IsJson(file) || MascotFolders.Contains(folder) && file.EndsWith(".png", StringComparison.OrdinalIgnoreCase));

    // 有任何問題就拋例外，現有資料完全不動。只有壞掉的主題檔是略過並回傳檔名：平常就容許它存在，不該擋住整份還原，也不能蓋掉現有的。
    public static List<string> Stage(string zipPath, string dir)
    {
        var (temp, ready) = (Path.Combine(dir, "restore.tmp"), Path.Combine(dir, "restore"));
        foreach (var old in new[] { temp, ready }) if (Directory.Exists(old)) Directory.Delete(old, true);
        try
        {
            using (var zip = ZipFile.OpenRead(zipPath))
                foreach (var entry in zip.Entries)
                {
                    var name = entry.FullName.Replace('\\', '/');
                    if (name.EndsWith('/')) continue;
                    if (!IsKnown(name)) throw new InvalidDataException($"這不是 DeskHub 備份檔，裡面有不認得的檔案：{name}");
                    var target = Path.Combine(temp, name);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target);
                }
            Check<List<TodoTask>>("todo.json");
            Check<List<NoteItem>>("notes.json");
            foreach (var (name, check) in new (string, Action<string>)[] { ("trash.json", Check<List<TrashItem>>), ("settings.json", Check<Settings>) })
                if (File.Exists(Path.Combine(temp, name))) check(name);
            if (Directory.Exists(Path.Combine(temp, "boards")))
                foreach (var file in Directory.GetFiles(Path.Combine(temp, "boards")))
                {
                    var name = "boards/" + Path.GetFileName(file);
                    if (name == "boards/index.json") Check<List<BoardIndexEntry>>(name);
                    else Check<BoardData>(name);
                }
            var skipped = new List<string>();
            if (Directory.Exists(Path.Combine(temp, "themes")))
                foreach (var file in Directory.GetFiles(Path.Combine(temp, "themes")).Where(f => ThemeFiles.ReadFile(f).Theme == null))
                {
                    File.Delete(file);
                    skipped.Add(Path.GetFileName(file));
                }
            Directory.Move(temp, ready);
            return skipped;
        }
        catch
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
            throw;
        }

        void Check<T>(string name)
        {
            var path = Path.Combine(temp, name);
            if (!File.Exists(path)) throw new InvalidDataException($"這不是 DeskHub 備份檔，缺少 {name}。");
            try { if (JsonSerializer.Deserialize<T>(File.ReadAllText(path), DataJson.Options) != null) return; }
            catch (JsonException) { }
            throw new InvalidDataException($"備份檔裡的 {name} 已損壞，沒有還原。");
        }
    }

    // 啟動時、載入任何資料之前呼叫。中斷的話 restore\ 還在，下次啟動會重做一次。
    public static void FinishRestore()
    {
        while (Directory.Exists(Path.Combine(DataDir.Dir, "restore")))
        {
            try { Apply(DataDir.Dir); }
            catch (Exception e) when (IsExpected(e))
            {
                Log.Write("還原備份失敗", e);
                if (MessageBox.Show($"還原沒有完成：{e.Message}\n\n要再試一次嗎？選「否」會放棄還原，原本的資料在 backups 資料夾的「還原前」備份。",
                    "DeskHub", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes) continue;
                Directory.Delete(Path.Combine(DataDir.Dir, "restore"), true);
            }
        }
    }

    internal static void Apply(string dir)
    {
        var from = Path.Combine(dir, "restore");
        List<(string Name, string Text)> current;
        try { current = ReadTexts(dir); }
        catch (JsonException) { current = ReadTexts(MoveBrokenSettings(dir)); }
        SyncState.Forget(dir); // 備份比較舊：沒有的資料是還沒建立，不是使用者刪除
        Pack(Path.Combine(dir, "backups", $"還原前-{DateTime.Now:yyyyMMdd-HHmmss}.zip"), current, []);

        var settingsPath = Path.Combine(from, "settings.json");
        if (File.Exists(settingsPath) && JsonNode.Parse(File.ReadAllText(settingsPath)) is JsonObject settings)
        {
            var mine = Path.Combine(dir, "settings.json");
            if (File.Exists(mine) && JsonNode.Parse(AtomicFile.Read(mine)) is JsonObject old && old[Secret] is { } secret)
                settings[Secret] = secret.DeepClone();
            AtomicFile.Write(mine, settings.ToJsonString());
        }
        foreach (var name in Files.Where(f => f != "settings.json" && File.Exists(Path.Combine(from, f))))
            AtomicFile.Write(Path.Combine(dir, name), File.ReadAllText(Path.Combine(from, name)));

        // 備份之後才新增的白板要拿掉，不然索引裡沒有它、檔案卻還在。附件、素材和主題只加不刪。
        var boards = Path.Combine(from, "boards");
        if (Directory.Exists(boards) && Directory.Exists(Path.Combine(dir, "boards")))
            foreach (var file in Directory.GetFiles(Path.Combine(dir, "boards")).Where(IsJson))
                if (!File.Exists(Path.Combine(boards, Path.GetFileName(file)))) File.Delete(file);
        foreach (var folder in JsonFolders.Append(Attachments).Append(Mascot).Concat(MascotFolders).Where(f => Directory.Exists(Path.Combine(from, f))))
        {
            Directory.CreateDirectory(Path.Combine(dir, folder));
            foreach (var file in Directory.GetFiles(Path.Combine(from, folder)))
                File.Copy(file, Path.Combine(dir, folder, Path.GetFileName(file)), overwrite: true);
        }
        Directory.Delete(from, true);
    }

    static string MoveBrokenSettings(string dir)
    {
        var path = Path.Combine(dir, "settings.json");
        File.Move(path, $"{path}.bak-{DateTime.Now:yyyyMMdd-HHmmss}");
        return dir;
    }
}
