using System.Text;
using System.Text.Json;

namespace PlcSim.Core;

/// <summary>一条 agent 通过 MCP 发起的操作记录。</summary>
public sealed class AgentEvent
{
    public DateTime Time { get; set; } = DateTime.Now;
    public string Source { get; set; } = "agent";
    public string Tool { get; set; } = "";
    public string Kind { get; set; } = "other";
    public string Summary { get; set; } = "";
    public string Address { get; set; } = "";
    public string Value { get; set; } = "";
    public string Detail { get; set; } = "";
    public bool Success { get; set; } = true;
}

/// <summary>
/// 跨进程事件总线：MCP 是独立 stdio 进程，UI 是另一个进程，用 append-only JSONL + 轮询增量读取
/// 实现「实时看到 agent 操作」。FileShare.ReadWrite 保证两端同时读写不冲突。
/// </summary>
public static class AgentActivityLog
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>自检时可重定向到临时文件，避免污染工程运行日志。</summary>
    public static string? PathOverride { get; set; }

    public static string ResolvePath()
    {
        if (!string.IsNullOrWhiteSpace(PathOverride)) return PathOverride;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var configDir = Path.Combine(dir.FullName, "config");
            if (Directory.Exists(configDir)) return Path.Combine(configDir, "mcp-events.jsonl");
        }
        return Path.Combine(AppContext.BaseDirectory, "mcp-events.jsonl");
    }

    public static void Record(AgentEvent value)
    {
        lock (Gate)
        {
            try
            {
                var path = ResolvePath();
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                writer.WriteLine(JsonSerializer.Serialize(value, JsonOptions));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[plcsim] 写入 agent 事件失败: {ex.Message}");
            }
        }
    }

    /// <summary>从指定字节位置读增量，返回新位置，供 UI 每 300ms 轮询。</summary>
    public static List<AgentEvent> ReadFrom(long startPosition, out long endPosition)
    {
        var result = new List<AgentEvent>();
        endPosition = startPosition;
        try
        {
            var path = ResolvePath();
            if (!File.Exists(path)) return result;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            endPosition = stream.Length;
            if (startPosition >= stream.Length) return result;
            if (startPosition < 0) startPosition = 0;
            stream.Seek(startPosition, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var text = reader.ReadToEnd();
            foreach (var line in text.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var item = JsonSerializer.Deserialize<AgentEvent>(line.Trim(), JsonOptions);
                    if (item is not null) result.Add(item);
                }
                catch { /* 半行或坏行，下轮补齐 */ }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[plcsim] 读取 agent 事件失败: {ex.Message}");
        }
        return result;
    }

    public static long CurrentLength()
    {
        try
        {
            var path = ResolvePath();
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch { return 0; }
    }

    public static List<AgentEvent> Tail(int count)
    {
        var items = ReadFrom(0, out _);
        if (items.Count <= count) return items;
        return items.Skip(items.Count - count).ToList();
    }

    public static string Classify(string tool) => tool switch
    {
        "guide" or "plc_status" or "plc_list_protocols" or "plc_list_points" or "plc_list_devices"
            or "plc_get_script" or "plc_get_template" or "plc_read" or "plc_device_read"
            or "plc_list_rules" or "hsl_list_services" or "hsl_comm_messages" => "read",
        "plc_write" or "plc_device_write" or "plc_trigger" or "plc_reset_memory"
            or "hsl_comm_send" => "write",
        "plc_run_script" or "plc_stop_script" or "plc_save_script" => "script",
        "plc_select_protocol" or "plc_start" or "plc_stop"
            or "hsl_comm_start" or "hsl_comm_stop" => "service",
        "plc_set_scenario" or "plc_inject_fault"
            or "plc_add_rule" or "plc_remove_rule" or "plc_clear_rules" => "business",
        "plc_set_template" or "plc_save_config" or "plc_enable_address" => "config",
        _ => "other"
    };
}
