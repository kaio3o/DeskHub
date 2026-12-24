using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskHub;
using DeskHub.Mcp;

if (args is ["--selftest", ..]) return await SelfTest.RunAsync(args.ElementAtOrDefault(1));

// stdout 只能有 JSON-RPC 訊息，其他輸出一律走 stderr。
using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
while (await input.ReadLineAsync() is { } line)
    if (line.Length > 0 && await McpServer.HandleLineAsync(line) is { } reply)
        await output.WriteLineAsync(Wire.Text(reply));
return 0;

namespace DeskHub.Mcp
{
    // MCP stdio 的 JSON-RPC 2.0 邊界。
    static class McpServer
    {
        static readonly string[] Protocols = ["2025-03-26", "2024-11-05"];
        static readonly bool Debug = Environment.GetEnvironmentVariable("DESKHUB_MCP_LOG") == "debug";

        sealed class RpcException(int code, string message) : Exception(message)
        {
            public int Code => code;
        }

        // 不需要回應時回傳 null。
        public static async Task<JsonNode?> HandleLineAsync(string line)
        {
            JsonNode? message;
            try { message = Wire.Parse(line); }
            catch (JsonException) { return Error(null, -32700, "Parse error"); }
            if (message is not JsonArray { Count: > 0 } batch) return await HandleAsync(message);

            // 2025-03-26 規定要能接收批次
            var replies = new JsonArray();
            foreach (var each in batch)
                if (await HandleAsync(each) is { } reply) replies.Add(reply);
            return replies.Count > 0 ? replies : null;
        }

        static JsonObject Error(JsonNode? id, int code, string message) => new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        };

        static async Task<JsonObject?> HandleAsync(JsonNode? message)
        {
            if (message is not JsonObject request || request["method"] is not JsonValue m || !m.TryGetValue<string>(out var method))
                return Error(null, -32600, "Invalid Request");
            if (!request.ContainsKey("id")) return null; // notification
            var id = request["id"]?.DeepClone();
            if (id?.GetValueKind() is not (JsonValueKind.String or JsonValueKind.Number)) return Error(null, -32600, "Invalid Request: id must be a string or number");

            var clock = Stopwatch.StartNew();
            try
            {
                var parameters = request["params"] switch
                {
                    null => [],
                    JsonObject o => o,
                    _ => throw new RpcException(-32602, "params must be an object"),
                };
                JsonObject result = method switch
                {
                    "initialize" => Initialize(parameters),
                    "ping" => [],
                    "tools/list" => new() { ["tools"] = ToolSchemas.ListAll() },
                    "tools/call" => await CallAsync(parameters),
                    _ => throw new RpcException(-32601, $"Method not found: {method}"),
                };
                return new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
            }
            catch (RpcException e) { return Error(id, e.Code, e.Message); }
            finally { if (Debug) Console.Error.WriteLine($"[debug] {method} {clock.ElapsedMilliseconds}ms"); }
        }

        static JsonObject Initialize(JsonObject parameters)
        {
            var wanted = parameters["protocolVersion"] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
            return new()
            {
                ["protocolVersion"] = Protocols.Contains(wanted) ? wanted : Protocols[0],
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                ["serverInfo"] = new JsonObject { ["name"] = "deskhub-mcp", ["version"] = typeof(McpServer).Assembly.GetName().Version!.ToString(3) },
            };
        }

        static async Task<JsonObject> CallAsync(JsonObject parameters)
        {
            if (parameters["name"] is not JsonValue n || !n.TryGetValue<string>(out var name)) throw new RpcException(-32602, "params.name is required");
            if (!ToolSchemas.Exists(name)) throw new RpcException(-32602, $"Unknown tool: {name}");
            try
            {
                var args = parameters["arguments"] switch { null => [], JsonObject o => o, _ => throw HubTools.Invalid("arguments must be an object.") };
                var result = await Router.CallAsync(name, args);
                if (Debug) Console.Error.WriteLine($"[debug] {name} mode={result["mode"]}");
                // 整批都沒套用也算失敗，模型才不會以為已經改好
                var failed = result["errors"] is JsonArray { Count: > 0 } && result["applied"] is JsonArray { Count: 0 };
                return Content(Wire.Text(result), failed);
            }
            catch (Exception e)
            {
                var code = e is ToolException t ? t.Code : ToolException.InternalError;
                if (code == ToolException.InternalError) Console.Error.WriteLine($"[error] {name}: {e}");
                return Content($"{code}: {e.Message}", isError: true);
            }
        }

        static JsonObject Content(string text, bool isError)
        {
            var result = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) };
            if (isError) result["isError"] = true;
            return result;
        }
    }
}
