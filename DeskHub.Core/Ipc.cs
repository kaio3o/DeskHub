using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeskHub;

// 帶錯誤碼的業務錯誤：IPC 轉成 ok:false，MCP 轉成 isError:true。
sealed class ToolException(string code, string message) : Exception(message)
{
    public const string ProtocolMismatch = "PROTOCOL_MISMATCH";
    public const string InvalidArgs = "INVALID_ARGS";
    public const string NotFound = "NOT_FOUND";
    public const string RevisionConflict = "REVISION_CONFLICT";
    public const string UiBusy = "UI_BUSY";
    public const string LimitExceeded = "LIMIT_EXCEEDED";
    public const string InternalError = "INTERNAL_ERROR";

    public string Code => code;
}

// Pipe 和 stdio 上都是一行一個 JSON。
static class Wire
{
    public const int Version = 1;
    public const int MaxBytes = 1024 * 1024;

    static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };

    public static string Text(JsonNode node) => node.ToJsonString(Compact);
    public static JsonNode? Parse(string line) => JsonNode.Parse(line, documentOptions: Strict);

    public static byte[] Line(JsonNode node)
    {
        var bytes = Encoding.UTF8.GetBytes(Text(node) + "\n");
        return bytes.Length <= MaxBytes ? bytes
            : throw new ToolException(ToolException.LimitExceeded, "Message exceeds 1 MiB; narrow the request (smaller limit, fewer or shorter items).");
    }
}

// 有長度上限的逐行讀取；StreamReader.ReadLine 會無限制地吃記憶體。
sealed class LineReader(Stream stream)
{
    byte[] buffer = new byte[8192];
    int length;

    // 對方關閉連線時回傳 null。
    public async Task<string?> ReadAsync(CancellationToken ct = default)
    {
        var scanned = 0;
        while (true)
        {
            var end = Array.IndexOf(buffer, (byte)'\n', scanned, length - scanned);
            if (end >= 0)
            {
                var line = Encoding.UTF8.GetString(buffer, 0, end);
                length -= end + 1;
                Buffer.BlockCopy(buffer, end + 1, buffer, 0, length);
                return line;
            }
            scanned = length;
            if (length == buffer.Length)
            {
                if (length >= Wire.MaxBytes) throw new ToolException(ToolException.LimitExceeded, "Message exceeds 1 MiB.");
                Array.Resize(ref buffer, Math.Min(length * 2, Wire.MaxBytes));
            }
            var read = await stream.ReadAsync(buffer.AsMemory(length), ct);
            if (read == 0) return null;
            length += read;
        }
    }
}
