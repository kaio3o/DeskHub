using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;

namespace DeskHub;

record UpdateInfo(Version Version, string Url, string Sha256);

// 從 GitHub Releases 更新：下載並核對雜湊，解壓到暫存資料夾，再由新版的 exe 等舊版結束後替換檔案。
// 不在執行中替換自己：單檔 exe 會隨時回頭讀取自己的檔案，換掉可能當掉。
static class Updater
{
    const string LatestUrl = "https://api.github.com/repos/kaio3o/DeskHub/releases/latest";
    const string ApplyArg = "--apply-update";
    const string BackupSuffix = ".deskhub-old";
    static readonly string Staging = Path.Combine(Settings.Dir, "update");
    static readonly HttpClient Http = CreateClient();

    public static Version Current => typeof(Updater).Assembly.GetName().Version!;

    static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DeskHub");
        return http;
    }

    // 沒有比較新的版本時回傳 null。
    public static async Task<UpdateInfo?> CheckAsync()
    {
        using var resp = await Http.GetAsync(LatestUrl);
        if (!resp.IsSuccessStatusCode) throw new InvalidDataException($"讀不到 GitHub 上的發佈資料（{(int)resp.StatusCode}）。");
        return Parse(await resp.Content.ReadAsStringAsync(), Current);
    }

    internal static UpdateInfo? Parse(string json, Version current)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!Version.TryParse(root.GetProperty("tag_name").GetString()?.TrimStart('v'), out var version) || version <= current) return null;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString()?.EndsWith("win-x64.zip", StringComparison.OrdinalIgnoreCase) != true) continue;
            if (asset.TryGetProperty("digest", out var digest) && digest.GetString() is { } hash && hash.StartsWith("sha256:"))
                return new UpdateInfo(version, asset.GetProperty("browser_download_url").GetString()!, hash["sha256:".Length..]);
        }
        throw new InvalidDataException($"v{version} 沒有可以驗證的 win-x64 壓縮檔。");
    }

    // 下載完成後啟動新版來接手；呼叫端要接著結束程式。
    public static async Task DownloadAndLaunchAsync(UpdateInfo update, IProgress<int> progress)
    {
        if (Directory.Exists(Staging)) Directory.Delete(Staging, true);
        var files = Path.Combine(Staging, "files");
        Directory.CreateDirectory(files);
        var zip = Path.Combine(Staging, "update.zip");

        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        using (var resp = await Http.GetAsync(update.Url, HttpCompletionOption.ResponseHeadersRead, limit.Token))
        {
            resp.EnsureSuccessStatusCode();
            await using var from = await resp.Content.ReadAsStreamAsync(limit.Token);
            await using var to = File.Create(zip);
            var buffer = new byte[81920];
            long done = 0;
            for (int n; (n = await from.ReadAsync(buffer, limit.Token)) > 0;)
            {
                await to.WriteAsync(buffer.AsMemory(0, n), limit.Token);
                done += n;
                if (resp.Content.Headers.ContentLength is > 0 and var total) progress.Report((int)(done * 100 / total));
            }
        }

        await using (var stream = File.OpenRead(zip))
            if (!Convert.ToHexString(await SHA256.HashDataAsync(stream)).Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("下載的檔案驗證失敗，請再試一次。");
        await Task.Run(() => ZipFile.ExtractToDirectory(zip, files));

        var exe = Path.Combine(files, "DeskHub.exe");
        if (!File.Exists(exe)) throw new InvalidDataException("更新檔裡沒有 DeskHub.exe。");
        using var _ = Process.Start(new ProcessStartInfo(exe) { ArgumentList = { ApplyArg, Environment.ProcessId.ToString(), Environment.ProcessPath! } });
    }

    // 新版從暫存資料夾啟動時走這裡；回傳 false 代表是一般啟動。
    public static bool TryApply(string[] args)
    {
        if (args is not [ApplyArg, var pid, var target]) return false;
        try
        {
            if (!WaitForExit(int.Parse(pid))) throw new IOException("舊版還沒結束。");
            ReplaceFiles(AppContext.BaseDirectory, Path.GetDirectoryName(target)!);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show("更新沒有完成，會繼續使用原本的版本。\n" + e.Message, "DeskHub");
        }
        using var _ = Process.Start(new ProcessStartInfo(target) { WorkingDirectory = Path.GetDirectoryName(target)! });
        return true;
    }

    internal static bool WaitForExit(int pid)
    {
        try
        {
            using var old = Process.GetProcessById(pid);
            return old.WaitForExit(30_000);
        }
        catch (ArgumentException) { return true; } // 已經結束了
    }

    // 全部換成功才算數，中途失敗就把舊檔放回去。
    internal static void ReplaceFiles(string from, string to)
    {
        var replaced = new List<string>();
        try
        {
            foreach (var source in Directory.GetFiles(from))
            {
                var target = Path.Combine(to, Path.GetFileName(source));
                if (File.Exists(target)) File.Move(target, target + BackupSuffix, overwrite: true);
                replaced.Add(target);
                File.Copy(source, target);
            }
        }
        catch
        {
            foreach (var target in replaced)
            {
                File.Delete(target);
                if (File.Exists(target + BackupSuffix)) File.Move(target + BackupSuffix, target);
            }
            throw;
        }
        foreach (var target in replaced)
            try { File.Delete(target + BackupSuffix); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // 更新後第一次啟動時，接手的那個程式可能還沒完全結束，等一下再清。
    public static async Task CleanUpAsync()
    {
        if (!Directory.Exists(Staging)) return;
        await Task.Delay(TimeSpan.FromSeconds(10));
        if (SettingsWindow.Updating) return;
        try { Directory.Delete(Staging, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
