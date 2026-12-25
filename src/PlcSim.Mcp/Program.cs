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
        if (config.Device is not null) config.Device.Port = port;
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

        var template = Call("tools/call", Tool("plc_set_template", new JsonObject { ["key"] = "omron-fins-tcp", ["template"] = "W{0}", ["scale"] = 1 }));
        Check("plc_set_template 返回成功", () => TextOf(template).Contains("W{0}"));
        var currentAdapter = session.Adapters.FirstOrDefault();
        Check("运行中当前 PLC 模板即时生效", () => currentAdapter?.NativeWordAddress(100) == "W100");

        Check("plc_save_config 无 confirm 被拒绝", () => IsError(Call("tools/call", Tool("plc_save_config"))));
        Check("plc_save_script 无 confirm 被拒绝", () => IsError(Call("tools/call", Tool("plc_save_script", new JsonObject { ["script"] = "END" }))));
        Check("plc_list_protocols 返回 >= 39 个", () => TextOf(Call("tools/call", Tool("plc_list_protocols"))).Contains("\"total\":39"));
        Check("plc_set_scenario 生效", () => TextOf(Call("tools/call", Tool("plc_set_scenario", new JsonObject { ["scenario"] = "NG" }))).Contains("NG"));

        // 一次只模拟一台 PLC：只启动一个协议，地址体系由当前 Device.Protocol 决定
        var devices = Call("tools/call", Tool("plc_list_devices"));
        Check("当前只有 1 台 PLC", () => TextOf(devices).Contains("\"total\":1"));
        Check("当前 PLC 是欧姆龙 D 区配置", () => TextOf(devices).Contains("\"protocol\":\"omron-fins-tcp\"") && TextOf(devices).Contains("D3010"));
        Check("只启动了 1 个协议端口", () => session.Adapters.Count == 1 && session.Adapters[0].Key == "omron-fins-tcp");
        Check("其余协议未监听", () => config.Protocols.Count > 1 && session.Adapters.Count == 1);

        Call("tools/call", Tool("plc_device_write", new JsonObject { ["address"] = "TriggerInv", ["value"] = 7 }));
        var deviceReadBack = Call("tools/call", Tool("plc_device_read", new JsonObject { ["address"] = "TriggerInv" }));
        Check("当前 PLC 点位写读一致", () => TextOf(deviceReadBack).Contains("\"value\":7"));

        Call("tools/call", Tool("plc_device_write", new JsonObject { ["address"] = "DoorBit", ["value"] = 1 }));
        var readBit = Call("tools/call", Tool("plc_device_read", new JsonObject { ["address"] = "DoorBit" }));
        Check("位地址 D100.05 可读写", () => TextOf(readBit).Contains("\"value\":1"));

        var deviceScript = Call("tools/call", Tool("plc_run_script", new JsonObject { ["script"] = "WRITE ResultInv 9\nREAD ResultInv $h\nEND" }));
        Check("脚本按当前 PLC 点位读写", () => !IsError(deviceScript) && TextOf(deviceScript).Contains("\"h\":9"));

        // 单台行为引擎：心跳自增，触发后 1s 出结果码
        Call("tools/call", Tool("plc_set_scenario", new JsonObject { ["scenario"] = "OK" }));
        Thread.Sleep(1300);
        var hb = ValueOf(Call("tools/call", Tool("plc_device_read", new JsonObject { ["address"] = "HeartbeatFromPlc" })));
        Check("单台 PLC 心跳自增", () => hb > 0);

        Call("tools/call", Tool("plc_device_write", new JsonObject { ["address"] = "ResultInv", ["value"] = 0 }));
        Call("tools/call", Tool("plc_device_write", new JsonObject { ["address"] = "TriggerInv", ["value"] = 0 }));
        Thread.Sleep(200);
        Call("tools/call", Tool("plc_device_write", new JsonObject { ["address"] = "TriggerInv", ["value"] = 1 }));
        Thread.Sleep(1300);
        var res = ValueOf(Call("tools/call", Tool("plc_device_read", new JsonObject { ["address"] = "ResultInv" })));
        Check("触发后结果码 = 1", () => res == 1);

        var statusAfterHb = TextOf(Call("tools/call", Tool("plc_status")));
        Check("plc_status 反映当前 Device 心跳与协议", () =>
        {
            var m = System.Text.RegularExpressions.Regex.Match(statusAfterHb, "\"heartbeat\":(\\d+)");
            return m.Success && int.Parse(m.Groups[1].Value) > 0 && statusAfterHb.Contains("\"protocol\":\"omron-fins-tcp\"");
        });
        Check("plc_list_points 含 devicePoints", () => TextOf(Call("tools/call", Tool("plc_list_points"))).Contains("\"devicePoints\""));

        Check("plc_reset_memory 无 confirm 被拒绝", () => IsError(Call("tools/call", Tool("plc_reset_memory"))));
        var resetOk = Call("tools/call", Tool("plc_reset_memory", new JsonObject { ["confirm"] = true }));
        Check("plc_reset_memory 清零当前 Device 地址空间", () =>
            !IsError(resetOk) && TextOf(resetOk).Contains("\"deviceCleared\":true")
            && ValueOf(Call("tools/call", Tool("plc_device_read", new JsonObject { ["address"] = "ResultInv" }))) == 0);

        Check("plc_start 传多个 keys 被单台模型拒绝", () =>
            IsError(Call("tools/call", Tool("plc_start", new JsonObject { ["keys"] = new JsonArray("omron-fins-tcp", "modbus-tcp") }))));

        var switched = Call("tools/call", Tool("plc_select_protocol", new JsonObject { ["key"] = "modbus-tcp", ["port"] = 33002 }));
        Check("plc_select_protocol 切换协议成功", () => !IsError(switched) && TextOf(switched).Contains("\"protocol\":\"modbus-tcp\"") && TextOf(switched).Contains("\"port\":33002"));
        var startedModbus = Call("tools/call", Tool("plc_start"));
        Check("切换后 plc_start 启动新协议", () => !IsError(startedModbus) && session.Adapters.Count == 1 && session.Adapters[0].Key == "modbus-tcp" && session.Adapters[0].Port == 33002);

        var stopped = Call("tools/call", Tool("plc_stop"));
        Check("plc_stop 停止服务", () => TextOf(stopped).Contains("\"running\":false") && !session.IsRunning);

        // 自由协议与 HSL 通信服务
        var servicesList = TextOf(Call("tools/call", Tool("hsl_list_services")));
        Check("hsl_list_services 含 tcp-free 与 mqtt-broker", () =>
            servicesList.Contains("tcp-free") && servicesList.Contains("mqtt-broker") && servicesList.Contains("http-server"));

        var commStart = Call("tools/call", Tool("hsl_comm_start", new JsonObject
        {
            ["key"] = "tcp-free",
            ["port"] = 33101,
            ["framing"] = "NewLine",
            ["reply_mode"] = "Rules",
            ["reply_payload"] = "PING => PONG\n* => OK:{msg}"
        }));
        Check("hsl_comm_start 启动 tcp-free", () => !IsError(commStart) && TextOf(commStart).Contains("\"port\":33101"));

        var tcpOk = false;
        using (var tcp = new System.Net.Sockets.TcpClient("127.0.0.1", 33101))
        {
            tcp.ReceiveTimeout = 2000;
            var stream = tcp.GetStream();
            var req = System.Text.Encoding.UTF8.GetBytes("PING\n");
            stream.Write(req, 0, req.Length);
            var buf = new byte[128];
            var n = stream.Read(buf, 0, buf.Length);
            var resp = System.Text.Encoding.UTF8.GetString(buf, 0, n);
            var pushed = Call("tools/call", Tool("hsl_comm_send", new JsonObject { ["payload"] = "SRV_PUSH" }));
            var n2 = stream.Read(buf, 0, buf.Length);
            var resp2 = System.Text.Encoding.UTF8.GetString(buf, 0, n2);
            tcpOk = resp == "PONG" && !IsError(pushed) && resp2 == "SRV_PUSH";
        }
        Check("tcp-free 真实客户端应答与主动推送", () => tcpOk);
        Check("hsl_comm_messages 记录 RX/TX", () =>
        {
            var msgs = TextOf(Call("tools/call", Tool("hsl_comm_messages")));
            return msgs.Contains("\"direction\":\"RX\"") && msgs.Contains("PING") && msgs.Contains("PONG");
        });
        Check("hsl_comm_stop 停止通信服务", () => TextOf(Call("tools/call", Tool("hsl_comm_stop"))).Contains("\"running\":false"));

        // 完整自然语言场景：模拟西门子 S7 + 指定 IP/端口 + 启用 DB10.DBW100/102 + 当 A=12 自动写 B=99
        var s7Sel = Call("tools/call", Tool("plc_select_protocol", new JsonObject
        {
            ["key"] = "siemens-s7",
            ["ip"] = "127.0.0.1",
            ["port"] = 33202
        }));
        Check("S7 切换同步加载 DB1 地址体系与绑定 IP", () =>
            !IsError(s7Sel)
            && TextOf(s7Sel).Contains("\"protocol\":\"siemens-s7\"")
            && TextOf(s7Sel).Contains("\"bindIp\":\"127.0.0.1\"")
            && TextOf(s7Sel).Contains("DB1.DBW{0}"));

        var enA = Call("tools/call", Tool("plc_enable_address", new JsonObject { ["address"] = "DB10.DBW100", ["alias"] = "A" }));
        var enB = Call("tools/call", Tool("plc_enable_address", new JsonObject { ["address"] = "DB10.DBW102", ["alias"] = "B" }));
        Check("plc_enable_address 启用 DB10 地址与别名", () => !IsError(enA) && !IsError(enB) && TextOf(enA).Contains("DB10"));

        var ruleAdd = Call("tools/call", Tool("plc_add_rule", new JsonObject
        {
            ["watch_address"] = "DB10.DBW100",
            ["operator"] = "==",
            ["target_value"] = 12,
            ["write_address"] = "DB10.DBW102",
            ["write_value"] = 99
        }));
        Check("plc_add_rule 添加非阻塞联动规则", () => !IsError(ruleAdd) && TextOf(ruleAdd).Contains("\"writeValue\":99"));

        var s7Start = Call("tools/call", Tool("plc_start"));
        Check("S7 按指定 IP/端口启动成功", () => !IsError(s7Start) && TextOf(s7Start).Contains("127.0.0.1") && TextOf(s7Start).Contains("33202"));

        var s7RuleOk = false;
        var s7BitOk = false;
        var s7TypedOk = false;
        var s7TriggerOk = false;
        var s7SlotOffsetOk = false;
        var s7Client = new HslCommunication.Profinet.Siemens.SiemensS7Net(HslCommunication.Profinet.Siemens.SiemensPLCS.S1200, "127.0.0.1") { Port = 33202 };
        if (s7Client.ConnectServer().IsSuccess)
        {
            var wA = s7Client.Write("DB10.DBW100", (short)12);
            Thread.Sleep(250);
            var rB = s7Client.ReadInt16("DB10.DBW102");
            s7RuleOk = wA.IsSuccess && rB.IsSuccess && rB.Content == 99;

            // 位地址与真实 S7 客户端双向互通
            var wb = s7Client.Write("M10.3", true);
            var bitReadText = TextOf(Call("tools/call", Tool("plc_device_read", new JsonObject { ["address"] = "M10.3" })));
            var bitWriteRes = Call("tools/call", Tool("plc_device_write", new JsonObject { ["address"] = "M10.3", ["value"] = 0 }));
            var rb = s7Client.ReadBool("M10.3");
            s7BitOk = wb.IsSuccess && bitReadText.Contains("\"value\":1") && !IsError(bitWriteRes) && rb.IsSuccess && rb.Content == false;

            // 多数据类型读写（float / int32 / string）
            Call("tools/call", Tool("plc_device_write", new JsonObject { ["address"] = "DB10.DBW120", ["type"] = "float", ["value"] = "12.5" }));
            Call("tools/call", Tool("plc_device_write", new JsonObject { ["address"] = "DB10.DBW130", ["type"] = "int32", ["value"] = "100000" }));
            Call("tools/call", Tool("plc_device_write", new JsonObject { ["address"] = "DB10.DBW140", ["type"] = "string", ["value"] = "ABC123", ["length"] = 6 }));
            var rf = s7Client.ReadFloat("DB10.DBW120");
            var ri = s7Client.ReadInt32("DB10.DBW130");
            var rs = s7Client.ReadString("DB10.DBW140", 6);
            var mcpRf = TextOf(Call("tools/call", Tool("plc_device_read", new JsonObject { ["address"] = "DB10.DBW120", ["type"] = "float" })));
            var mcpRi = TextOf(Call("tools/call", Tool("plc_device_read", new JsonObject { ["address"] = "DB10.DBW130", ["type"] = "int32" })));
            var mcpRs = TextOf(Call("tools/call", Tool("plc_device_read", new JsonObject { ["address"] = "DB10.DBW140", ["type"] = "string", ["length"] = 6 })));
            s7TypedOk = rf.IsSuccess && Math.Abs(rf.Content - 12.5f) < 0.001f
                        && ri.IsSuccess && ri.Content == 100000
                        && rs.IsSuccess && rs.Content == "ABC123"
                        && mcpRf.Contains("12.5") && mcpRi.Contains("100000") && mcpRs.Contains("ABC123");

            // plc_trigger 优先写 Device.PointMap["TriggerInv"]
            Call("tools/call", Tool("plc_enable_address", new JsonObject { ["address"] = "DB10.DBW100", ["alias"] = "TriggerInv" }));
            s7Client.Write("DB10.DBW100", (short)0);
            var trigRes = TextOf(Call("tools/call", Tool("plc_trigger", new JsonObject { ["station"] = 3 })));
            var trigRead = s7Client.ReadInt16("DB10.DBW100");
            s7TriggerOk = trigRes.Contains("DB10.DBW100") && trigRead.IsSuccess && trigRead.Content == 3;

            // 多工位 FlushRange 偏移：写 slot=1 不覆盖 slot=0，且 DB1.DBW180（130 + 25*2）非零
            s7Client.Write("DB1.DBW130", (short)0);
            session.Device?.WriteProductCode("ProductCodeInv", 1, "SN2026SLOT1");
            var slot0 = s7Client.ReadInt16("DB1.DBW130");
            var slot1 = s7Client.ReadInt16("DB1.DBW180");
            s7SlotOffsetOk = slot0.IsSuccess && slot0.Content == 0 && slot1.IsSuccess && slot1.Content != 0;

            s7Client.ConnectClose();
        }
        Check("S7 端到端：DB10.DBW100 写入 12 自动触发 DB10.DBW102 写入 99", () => s7RuleOk);
        Check("S7 位地址 M10.3 与真实客户端双向互通", () => s7BitOk);
        Check("S7 多数据类型 float/int32/string 双向互通", () => s7TypedOk);
        Check("plc_trigger 遵循自定义 TriggerInv 映射", () => s7TriggerOk);
        Check("产品码多工位 FlushRange 地址偏移正确", () => s7SlotOffsetOk);

        // 联动规则持久化往返（写临时文件，不污染工程配置）
        var ruleTempPath = Path.Combine(Path.GetTempPath(), "plcsim-rule-roundtrip.json");
        var ruleSaved = session.SaveConfig(ruleTempPath);
        var ruleReloaded = SimulatorSession.LoadConfig(ruleTempPath);
        try { if (File.Exists(ruleTempPath)) File.Delete(ruleTempPath); } catch { /* ignore */ }
        Check("联动规则持久化往返成功", () => ruleSaved.Ok && ruleReloaded.Rules.Count >= 1 && ruleReloaded.Rules.Any(r => r.WriteAddress == "DB10.DBW102" && r.WriteValue == 99));

        var s7Script = Call("tools/call", Tool("plc_run_script", new JsonObject { ["script"] = "WRITE DB10.DBW102 77\nREAD DB10.DBW102 $s7v\nEND" }));
        Check("脚本原生支持 S7 DB10.DBW102 读写", () => !IsError(s7Script) && TextOf(s7Script).Contains("\"s7v\":77"));

        var listRules = TextOf(Call("tools/call", Tool("plc_list_rules")));
        Check("plc_list_rules 记录触发次数", () => listRules.Contains("\"triggerCount\":1"));
        Check("plc_clear_rules 清空规则", () => TextOf(Call("tools/call", Tool("plc_clear_rules"))).Contains("\"cleared\":1"));
        Call("tools/call", Tool("plc_stop"));

        // 向后兼容：配置里没有 Device 段时退化为旧的全局 D 区
        var legacyPath = Path.Combine(Path.GetTempPath(), "plcsim-legacy-config.json");
        File.WriteAllText(legacyPath, "{\"Primary\":\"omron-fins-tcp\",\"Protocols\":{},\"Behavior\":{}}");
        using (var legacy = new SimulatorSession(SimulatorSession.LoadConfig(legacyPath)))
            Check("无 Device 配置退化为兼容模式", () => legacy.Device is not null && legacy.Device.Key == "default");
        try { File.Delete(legacyPath); } catch { /* ignore */ }

        // agent 活动总线：MCP 写入的事件能被 UI 进程增量读到
        var recorded = AgentActivityLog.Tail(1000);
        Check("agent 事件已记录", () => recorded.Count >= 10);
        Check("事件含 plc_write 的地址与值", () => recorded.Any(e => e.Tool == "plc_write" && e.Address == "D3500" && e.Value == "4660"));
        Check("事件含 plc_add_rule 的地址与值", () => recorded.Any(e => e.Tool == "plc_add_rule" && e.Address.Contains("DB10.DBW100") && e.Value == "99"));
        Check("事件支持按字节位置增量读取", () =>
        {
            var incremental = AgentActivityLog.ReadFrom(0, out var end);
            return incremental.Count == recorded.Count && end > 0;
        });
        Check("事件分类正确", () =>
            AgentActivityLog.Classify("plc_run_script") == "script"
            && AgentActivityLog.Classify("plc_start") == "service"
            && AgentActivityLog.Classify("plc_select_protocol") == "service"
            && AgentActivityLog.Classify("plc_list_devices") == "read"
            && AgentActivityLog.Classify("plc_device_read") == "read"
            && AgentActivityLog.Classify("plc_device_write") == "write");

        session.Stop();
        AgentActivityLog.PathOverride = null;
        try { if (File.Exists(eventPath)) File.Delete(eventPath); } catch { /* ignore */ }
        Console.WriteLine();
        Console.WriteLine($"自检结果：通过 {passed}，失败 {failed}");
        Console.WriteLine(failed == 0 ? "MCP 协议自检通过" : "MCP 协议自检失败");
        return failed == 0 ? 0 : 1;
    }
}
