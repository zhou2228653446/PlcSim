using System.Text.Json;
using System.Text.Json.Nodes;

namespace PlcSim.Mcp;

public sealed class McpException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>
/// MCP over stdio：JSON-RPC 2.0，每行一条消息；通知不回复；stdout 只走协议，日志全走 stderr。
/// 自研实现，零外部依赖（与参考项目 DDD_WRITING_HELPER 的 编辑器.Mcp 同构）。
/// </summary>
public sealed class McpServer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private readonly PlcTools _tools;

    public string Instructions { get; }
    public string GuideMarkdown { get; }

    public McpServer(PlcTools tools, string guideMarkdown)
    {
        _tools = tools;
        GuideMarkdown = guideMarkdown;
        Instructions = ExtractInstructions(guideMarkdown);
    }

    public string? HandleLine(string line)
    {
        JsonNode? request;
        try { request = JsonNode.Parse(line); }
        catch { return Error(null, -32700, "Parse error"); }

        if (request is not JsonObject obj) return Error(null, -32600, "Invalid Request");
        var id = obj.TryGetPropertyValue("id", out var idNode) ? idNode?.DeepClone() : null;
        var method = obj["method"]?.GetValue<string>() ?? "";

        // 没有 id 是通知，按规范绝不回复
        if (id is null) { Log($"notification {method}"); return null; }

        try
        {
            JsonNode result = method switch
            {
                "initialize" => Initialize(),
                "ping" => new JsonObject(),
                "tools/list" => new JsonObject { ["tools"] = _tools.ListDefinitions() },
                "tools/call" => CallTool(obj),
                "resources/list" => ListResources(),
                "resources/read" => ReadResource(obj),
                "shutdown" => new JsonObject(),
                _ => throw new McpException(-32601, $"Method not found: {method}")
            };
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["result"] = result
            }.ToJsonString(JsonOptions);
        }
        catch (McpException ex) { return Error(id, ex.Code, ex.Message); }
        catch (Exception ex) { return Error(id, -32603, $"{ex.GetType().Name}: {ex.Message}"); }
    }

    private JsonNode Initialize() => new JsonObject
    {
        ["protocolVersion"] = "2024-11-05",
        ["capabilities"] = new JsonObject
        {
            ["tools"] = new JsonObject(),
            ["resources"] = new JsonObject()
        },
        ["serverInfo"] = new JsonObject { ["name"] = "plcsim", ["version"] = "1.0.0" },
        ["instructions"] = Instructions
    };

    private JsonNode CallTool(JsonObject request)
    {
        var parameters = request["params"] as JsonObject ?? throw new McpException(-32602, "缺少 params");
        var name = parameters["name"]?.GetValue<string>() ?? throw new McpException(-32602, "缺少工具名 name");
        var arguments = parameters["arguments"] as JsonObject ?? new JsonObject();
        try
        {
            var text = _tools.Call(name, arguments);
            return new JsonObject
            {
                ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } },
                ["isError"] = false
            };
        }
        catch (McpException ex)
        {
            return new JsonObject
            {
                ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = ex.Message } },
                ["isError"] = true
            };
        }
        catch (Exception ex)
        {
            return new JsonObject
            {
                ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = $"{ex.GetType().Name}: {ex.Message}" } },
                ["isError"] = true
            };
        }
    }

    private JsonNode ListResources() => new JsonObject
    {
        ["resources"] = new JsonArray
        {
            new JsonObject { ["uri"] = "plc://guide", ["name"] = "PlcSim MCP 使用手册", ["mimeType"] = "text/markdown" },
            new JsonObject { ["uri"] = "plc://protocols", ["name"] = "协议清单（含地址模板）", ["mimeType"] = "application/json" },
            new JsonObject { ["uri"] = "plc://points", ["name"] = "统一点位表", ["mimeType"] = "application/json" }
        }
    };

    private JsonNode ReadResource(JsonObject request)
    {
        var parameters = request["params"] as JsonObject;
        var uri = parameters?["uri"]?.GetValue<string>() ?? throw new McpException(-32602, "缺少 uri");
        var text = uri switch
        {
            "plc://guide" => GuideMarkdown,
            "plc://protocols" => _tools.ProtocolsJson(),
            "plc://points" => _tools.PointsJson(),
            _ => throw new McpException(-32602, $"未知资源 {uri}")
        };
        return new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject { ["uri"] = uri, ["mimeType"] = uri.EndsWith("guide") ? "text/markdown" : "application/json", ["text"] = text }
            }
        };
    }

    private static string Error(JsonNode? id, int code, string message) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    }.ToJsonString(JsonOptions);

    /// <summary>手册里 BEGIN/END:instructions 之间的段落注入 initialize.instructions。</summary>
    private static string ExtractInstructions(string guide)
    {
        const string begin = "BEGIN:instructions";
        const string end = "END:instructions";
        var start = guide.IndexOf(begin, StringComparison.Ordinal);
        var stop = guide.IndexOf(end, StringComparison.Ordinal);
        if (start < 0 || stop <= start) return guide.Length > 2000 ? guide[..2000] : guide;
        return guide[(start + begin.Length)..stop].Trim();
    }

    public static void Log(string message) => Console.Error.WriteLine($"[plcsim-mcp] {message}");

    public static JsonObject ParseResponse(string? json)
    {
        if (json is null) throw new InvalidOperationException("通知不应有响应");
        return JsonNode.Parse(json) as JsonObject ?? throw new InvalidOperationException("响应不是对象");
    }
}
