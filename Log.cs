using System.IO;

namespace DeskHub;

// 例外日誌：logs\deskhub.log，滿 1 MB 換新檔，保留最近 3 份。
// 只能用 DataDir：啟動失敗時 Settings 和 Hub 可能就是壞掉的那個。
static class Log
{
    const long MaxBytes = 1024 * 1024;
    static readonly object Gate = new();

    public static string FilePath => Path.Combine(DataDir.Dir, "logs", "deskhub.log");

    public static void Write(string what, object error) => Write(FilePath, what, error, MaxBytes);

    internal static void Write(string path, string what, object error, long maxBytes)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length >= maxBytes)
                {
                    var (first, second) = (Path.ChangeExtension(path, ".1.log"), Path.ChangeExtension(path, ".2.log"));
                    if (File.Exists(first)) File.Move(first, second, overwrite: true);
                    File.Move(path, first);
                }
                File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] v{typeof(Log).Assembly.GetName().Version!.ToString(3)} {what}\n{error}\n\n");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 記錄失敗不能再引發另一個錯誤
        }
    }
}
