using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PlcSim.Adapters;
using PlcSim.Core;

namespace PlcSim.Mcp;

internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Console.InputEncoding = Encoding.UTF8;
            Console.Out.NewLine = "\n";
        }
        catch { /* 无控制台时忽略 */ }

        if (args.Contains("--selftest")) return SelfTest();
        if (args.Contains("--print-config")) { Console.WriteLine(ConfigSnippet()); return 0; }

        var guide = LoadGuide();
        var session = new SimulatorSession(SimulatorSession.LoadConfig());
        session.Log += McpServer.Log;   // 全部日志走 stderr，stdout 只承载 JSON-RPC
        using var tools = new PlcTools(session, guide);
        var server = new McpServer(tools, guide);

        McpServer.Log("stdio MCP server 就绪，每行一条 JSON-RPC 2.0 消息");
        string? line;
        while ((line = Console.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var response = server.HandleLine(line);
            if (response is not null)
            {
                Console.Out.WriteLine(response);
                Console.Out.Flush();
            }
        }
        tools.Dispose();
        return 0;
    }

    private static string LoadGuide()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var name = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("AgentGuide.md", StringComparison.OrdinalIgnoreCase));
        if (name is null) return "# PlcSim MCP\n\n先调 guide。";
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string ConfigSnippet()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "PlcSim.Mcp.exe");
        var config = new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                ["plcsim"] = new JsonObject
                {
                    ["command"] = exe,
                    ["args"] = new JsonArray(),
                    ["env"] = new JsonObject()
                }
            }
        };
        return config.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>协议自检：分帧、通知不回、错误码、工具、资源、读写、脚本、模板全部走真实 HandleLine。</summary>
    private static int SelfTest()
    {
        var passed = 0;
        var failed = 0;

        void Check(string name, Func<bool> condition)
        {
            try
            {
                if (condition()) { passed++; Console.WriteLine($"PASS  {name}"); }
                else { failed++; Console.WriteLine($"FAIL  {name}"); }
            }
            catch (Exception ex) { failed++; Console.WriteLine($"FAIL  {name}: {ex.GetType().Name} {ex.Message}"); }
        }

        // 自检把 agent 事件重定向到临时文件，不污染工程运行日志
        var eventPath = Path.Combine(Path.GetTempPath(), "plcsim-mcp-selftest-events.jsonl");
        try { if (File.Exists(eventPath)) File.Delete(eventPath); } catch { /* ignore */ }
        AgentActivityLog.PathOverride = eventPath;

        var guide = LoadGuide();
        var config = SimulatorSession.LoadConfig();
        var session = new SimulatorSession(config);
        session.Log += McpServer.Log;
        var port = 33001;
        foreach (var row in session.Rows) if (row.Enabled) row.Port = port++;
        using var tools = new PlcTools(session, guide);
        var server = new McpServer(tools, guide);

        JsonObject Call(string method, JsonObject? parameters = null)
        {
            var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method };
            if (parameters is not null) request["params"] = parameters;
            return McpServer.ParseResponse(server.HandleLine(request.ToJsonString()));
        }

        static JsonObject Tool(string name, JsonObject? arguments = null) =>
            new() { ["name"] = name, ["arguments"] = arguments ?? new JsonObject() };

        static string TextOf(JsonObject response) =>
            (response["result"]?["content"] as JsonArray)?[0]?["text"]?.GetValue<string>() ?? "";

        static bool IsError(JsonObject response) =>
            response["result"]?["isError"]?.GetValue<bool>() ?? false;

        static int ErrorCode(JsonObject response) =>
            response["error"]?["code"]?.GetValue<int>() ?? 0;

        static int ValueOf(JsonObject response)
        {
            var match = System.Text.RegularExpressions.Regex.Match(TextOf(response), "\"value\":(\\d+)");
            return match.Success ? int.Parse(match.Groups[1].Value) : -1;
        }

        // --- 协议层 ---
        var init = Call("initialize", new JsonObject { ["protocolVersion"] = "2024-11-05", ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "selftest", ["version"] = "1.0" } });
        Check("initialize 返回协议版本", () => init["result"]?["protocolVersion"]?.GetValue<string>() == "2024-11-05");
        Check("initialize 带 instructions", () => (init["result"]?["instructions"]?.GetValue<string>() ?? "").Contains("黄金规则"));
        Check("initialize 声明 tools/resources 能力", () => init["result"]?["capabilities"]?["tools"] is not null && init["result"]?["capabilities"]?["resources"] is not null);

        var notification = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }.ToJsonString();
        Check("通知不回复", () => server.HandleLine(notification) is null);
        Check("非法 JSON 返回 -32700", () => ErrorCode(McpServer.ParseResponse(server.HandleLine("{not json")!)) == -32700);
        Check("未知方法返回 -32601", () => ErrorCode(Call("no/such/method")) == -32601);
        Check("ping 有 result", () => Call("ping")["result"] is not null);
        Check("shutdown 有 result", () => Call("shutdown")["result"] is not null);

        // --- 工具 / 资源 ---
        var list = Call("tools/list");
        var toolArray = list["result"]?["tools"] as JsonArray;
        Check("tools/list 首个工具是 guide", () => toolArray?[0]?["name"]?.GetValue<string>() == "guide");
        Check("tools/list 工具数 >= 18", () => (toolArray?.Count ?? 0) >= 18);
        Check("tools/list 每项都有 inputSchema", () => toolArray!.All(t => t?["inputSchema"] is not null));

        var resources = Call("resources/list");
        Check("resources/list 含 plc://guide", () => resources["result"]?["resources"]?.AsArray().Any(r => r?["uri"]?.GetValue<string>() == "plc://guide") == true);
        var guideResource = Call("resources/read", new JsonObject { ["uri"] = "plc://guide" });
        Check("resources/read 返回手册正文", () => (guideResource["result"]?["contents"]?[0]?["text"]?.GetValue<string>() ?? "").Contains("工具地图"));
        Check("未知资源返回 -32602", () => ErrorCode(Call("resources/read", new JsonObject { ["uri"] = "plc://nope" })) == -32602);
        Check("guide 工具返回手册", () => TextOf(Call("tools/call", Tool("guide"))).Contains("工具地图"));
        Check("未知工具 isError=true", () => IsError(Call("tools/call", Tool("no_such_tool"))));
        Check("缺参数 isError=true", () => IsError(Call("tools/call", Tool("plc_write"))));

        // --- 业务链路 ---
        var started = Call("tools/call", Tool("plc_start"));
        Check("plc_start 启动成功", () => TextOf(started).Contains("\"ok\":true") && session.IsRunning);
        Check("plc_status 显示运行中", () => TextOf(Call("tools/call", Tool("plc_status"))).Contains("\"running\":true"));

        var wrote = Call("tools/call", Tool("plc_write", new JsonObject { ["address"] = "D3500", ["value"] = 4660 }));
        Check("plc_write 写入并推送", () => TextOf(wrote).Contains("\"hex\":\"0x1234\""));
        var readBack = Call("tools/call", Tool("plc_read", new JsonObject { ["address"] = "3500" }));
        Check("plc_read 读回 4660", () => TextOf(readBack).Contains("4660"));

        var primary = session.Adapters.FirstOrDefault(a => a.Key == config.Primary);
        if (primary is not null)
        {
            dynamic client = AdapterFactory.CreateLoopbackClient(primary.Protocol, primary.Port);
            client.ConnectServer();
            var raw = client.ReadInt16(primary.NativeWordAddress(3500));
            client.ConnectClose();
            Check("真实 HSL 客户端读回 D3500=0x1234", () => raw.IsSuccess && (ushort)raw.Content == 4660);
        }

        const string script = """
            SET $x = 2 + 3 * 4
            WRITE D3501 $x
            READ D3500 $v
            IF $v == 4660 GOTO ok
            LOG 断言失败
            END
            LABEL ok
            LOG 脚本通过
            END
            """;
        var scriptResult = Call("tools/call", Tool("plc_run_script", new JsonObject { ["script"] = script }));
        Check("plc_run_script 无错误", () => TextOf(scriptResult).Contains("\"error\":\"\"") && !IsError(scriptResult));
        Check("脚本变量 v=4660", () => TextOf(scriptResult).Contains("\"v\":4660"));

        var template = Call("tools/call", Tool("plc_set_template", new JsonObject { ["key"] = "siemens-s7", ["template"] = "DB2.DBW{0}", ["scale"] = 2 }));
        Check("plc_set_template 返回成功", () => TextOf(template).Contains("DB2.DBW{0}"));
        var s7 = session.Adapters.FirstOrDefault(a => a.Key == "siemens-s7");
        Check("运行中 S7 模板即时生效", () => s7?.NativeWordAddress(100) == "DB2.DBW200");

        Check("plc_save_config 无 confirm 被拒绝", () => IsError(Call("tools/call", Tool("plc_save_config"))));
        Check("plc_save_script 无 confirm 被拒绝", () => IsError(Call("tools/call", Tool("plc_save_script", new JsonObject { ["script"] = "END" }))));
        Check("plc_list_protocols 返回 38 个", () => TextOf(Call("tools/call", Tool("plc_list_protocols"))).Contains("\"total\":38"));
        Check("plc_set_scenario 生效", () => TextOf(Call("tools/call", Tool("plc_set_scenario", new JsonObject { ["scenario"] = "NG" }))).Contains("NG"));

        // 按设备独立地址空间：不同区、不同原生地址、写入不再广播
        var devices = Call("tools/call", Tool("plc_list_devices"));
        Check("plc_list_devices 返回 3 台设备", () => TextOf(devices).Contains("\"total\":3"));
        Check("设备含 S7 的 DB1 与 Modbus 的 Holding 区", () => TextOf(devices).Contains("DB1") && TextOf(devices).Contains("Holding"));
        Check("配置里 S7 点位不是 D 区", () => TextOf(devices).Contains("DB1.DBW6020"));

        Call("tools/call", Tool("plc_device_write", new JsonObject { ["device"] = "inv-plc", ["address"] = "TriggerInv", ["value"] = 7 }));
        var readInv = Call("tools/call", Tool("plc_device_read", new JsonObject { ["device"] = "inv-plc", ["address"] = "TriggerInv" }));
        Check("inv-plc:TriggerInv 读回 7", () => TextOf(readInv).Contains("\"value\":7"));
        var readH5u = Call("tools/call", Tool("plc_device_read", new JsonObject { ["device"] = "h5u", ["address"] = "TriggerInv" }));
        Check("h5u 未被广播影响（仍为 0）", () => TextOf(readH5u).Contains("\"value\":0"));
        var readS7 = Call("tools/call", Tool("plc_device_read", new JsonObject { ["device"] = "s7-plc", ["address"] = "TriggerInv" }));
        Check("s7-plc 未被广播影响（仍为 0）", () => TextOf(readS7).Contains("\"value\":0"));

        Call("tools/call", Tool("plc_device_write", new JsonObject { ["device"] = "s7-plc", ["address"] = "StartBit", ["value"] = 1 }));
        var readBit = Call("tools/call", Tool("plc_device_read", new JsonObject { ["device"] = "s7-plc", ["address"] = "StartBit" }));
        Check("位地址 M100.3 可读写", () => TextOf(readBit).Contains("\"value\":1"));

        var deviceScript = Call("tools/call", Tool("plc_run_script", new JsonObject { ["script"] = "WRITE h5u:TriggerInv 9\nREAD h5u:TriggerInv $h\nEND" }));
        Check("脚本 device:address 语法可用", () => !IsError(deviceScript) && TextOf(deviceScript).Contains("\"h\":9"));

        // P2：每台设备一个独立行为引擎，各自心跳自增，触发只影响自己
        Call("tools/call", Tool("plc_set_scenario", new JsonObject { ["scenario"] = "OK" }));
        Thread.Sleep(1300);
        var hbInv = ValueOf(Call("tools/call", Tool("plc_device_read", new JsonObject { ["device"] = "inv-plc", ["address"] = "HeartbeatFromPlc" })));
        var hbS7 = ValueOf(Call("tools/call", Tool("plc_device_read", new JsonObject { ["device"] = "s7-plc", ["address"] = "HeartbeatFromPlc" })));
        var hbH5u = ValueOf(Call("tools/call", Tool("plc_device_read", new JsonObject { ["device"] = "h5u", ["address"] = "HeartbeatFromPlc" })));
        Check("三台设备各自心跳自增（独立行为引擎）", () => hbInv > 0 && hbS7 > 0 && hbH5u > 0);

        Call("tools/call", Tool("plc_device_write", new JsonObject { ["device"] = "inv-plc", ["address"] = "ResultInv", ["value"] = 0 }));
        Call("tools/call", Tool("plc_device_write", new JsonObject { ["device"] = "s7-plc", ["address"] = "ResultInv", ["value"] = 0 }));
        Call("tools/call", Tool("plc_device_write", new JsonObject { ["device"] = "s7-plc", ["address"] = "TriggerInv", ["value"] = 1 }));
        Thread.Sleep(1300);
        var resS7 = ValueOf(Call("tools/call", Tool("plc_device_read", new JsonObject { ["device"] = "s7-plc", ["address"] = "ResultInv" })));
        var resInv = ValueOf(Call("tools/call", Tool("plc_device_read", new JsonObject { ["device"] = "inv-plc", ["address"] = "ResultInv" })));
        Check("s7-plc 独立触发产生结果码 1", () => resS7 == 1);
        Check("inv-plc 结果未被 s7-plc 触发影响", () => resInv == 0);

        var stopped = Call("tools/call", Tool("plc_stop"));
        Check("plc_stop 停止服务", () => TextOf(stopped).Contains("\"running\":false") && !session.IsRunning);

        // 向后兼容：配置里没有 Devices 段时退化为单设备，旧脚本/旧点位照跑
        var legacyPath = Path.Combine(Path.GetTempPath(), "plcsim-legacy-config.json");
        File.WriteAllText(legacyPath, "{\"Primary\":\"omron-fins-tcp\",\"Protocols\":{},\"Behavior\":{}}");
        using (var legacy = new SimulatorSession(SimulatorSession.LoadConfig(legacyPath)))
            Check("无 Devices 配置退化为单设备兼容", () => legacy.Devices.Count == 1 && legacy.GetDevice()?.Key == "default");
        try { File.Delete(legacyPath); } catch { /* ignore */ }

        // agent 活动总线：MCP 写入的事件能被 UI 进程增量读到
        var recorded = AgentActivityLog.Tail(1000);
        Check("agent 事件已记录", () => recorded.Count >= 10);
        Check("事件含 plc_write 的地址与值", () => recorded.Any(e => e.Tool == "plc_write" && e.Address == "D3500" && e.Value == "4660"));
        Check("事件支持按字节位置增量读取", () =>
        {
            var incremental = AgentActivityLog.ReadFrom(0, out var end);
            return incremental.Count == recorded.Count && end > 0;
        });
        Check("事件分类正确", () => AgentActivityLog.Classify("plc_run_script") == "script" && AgentActivityLog.Classify("plc_start") == "service");

        session.Stop();
        AgentActivityLog.PathOverride = null;
        try { if (File.Exists(eventPath)) File.Delete(eventPath); } catch { /* ignore */ }
        Console.WriteLine();
        Console.WriteLine($"自检结果：通过 {passed}，失败 {failed}");
        Console.WriteLine(failed == 0 ? "MCP 协议自检通过" : "MCP 协议自检失败");
        return failed == 0 ? 0 : 1;
    }
}
