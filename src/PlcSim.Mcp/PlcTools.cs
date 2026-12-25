using System.Text.Json;
using System.Text.Json.Nodes;
using PlcSim.Adapters;
using PlcSim.Core;

namespace PlcSim.Mcp;

public sealed record ToolDefinition(string Name, string Description, JsonObject InputSchema);

/// <summary>
/// MCP 工具集：不重写任何业务逻辑，全部复用 SimulatorSession / ScriptEngine / AdapterFactory。
/// 与参考项目 DDD_WRITING_HELPER 的 NovelTools 同构。
/// </summary>
public sealed class PlcTools : IDisposable
{
    private readonly SimulatorSession _session;
    private readonly ScriptEngine _script;
    private readonly string _guide;
    private readonly List<ToolDefinition> _definitions = new();

    public PlcTools(SimulatorSession session, string guide)
    {
        _session = session;
        _script = new ScriptEngine(session);
        _script.Log += McpServer.Log;
        _guide = guide;
        Register();
    }

    public JsonArray ListDefinitions()
    {
        var array = new JsonArray();
        foreach (var tool in _definitions)
            array.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["inputSchema"] = tool.InputSchema.DeepClone()
            });
        return array;
    }

    /// <summary>所有工具调用统一入口：执行 + 记录 agent 活动，UI 侧据此实时跟随。</summary>
    public string Call(string name, JsonObject args)
    {
        try
        {
            var text = Dispatch(name, args);
            RecordActivity(name, args, text, true);
            return text;
        }
        catch (Exception ex)
        {
            RecordActivity(name, args, ex.Message, false);
            throw;
        }
    }

    private string Dispatch(string name, JsonObject args) => name switch
    {
        "guide" => _guide,
        "plc_status" => Status(),
        "plc_list_protocols" => ProtocolsJson(),
        "plc_list_points" => PointsJson(),
        "plc_select_protocol" => SelectProtocol(args),
        "plc_start" => Start(args),
        "plc_stop" => Stop(),
        "plc_read" => Read(args),
        "plc_write" => Write(args),
        "plc_trigger" => Trigger(args),
        "plc_run_script" => RunScript(args),
        "plc_stop_script" => StopScript(),
        "plc_get_script" => GetScript(),
        "plc_save_script" => SaveScript(args),
        "plc_set_scenario" => SetScenario(args),
        "plc_inject_fault" => InjectFault(args),
        "plc_get_template" => GetTemplate(args),
        "plc_set_template" => SetTemplate(args),
        "plc_save_config" => SaveConfig(args),
        "plc_reset_memory" => ResetMemory(args),
        "plc_list_devices" => _session.DevicesJson(),
        "plc_device_read" => DeviceRead(args),
        "plc_device_write" => DeviceWrite(args),
        "plc_enable_address" => EnableAddress(args),
        "plc_add_rule" => AddRule(args),
        "plc_list_rules" => ListRules(),
        "plc_remove_rule" => RemoveRule(args),
        "plc_clear_rules" => ClearRules(),
        "hsl_list_services" => ListCommServices(),
        "hsl_comm_start" => StartCommService(args),
        "hsl_comm_stop" => StopCommService(),
        "hsl_comm_send" => SendCommMessage(args),
        "hsl_comm_messages" => GetCommMessages(args),
        _ => throw new McpException(-32602, $"未知工具 {name}，先调 guide 看工具地图")
    };

    private static void RecordActivity(string name, JsonObject args, string resultText, bool success)
    {
        var address = args.TryGetPropertyValue("address", out var addressNode) ? addressNode?.ToString() ?? "" : "";
        if (string.IsNullOrEmpty(address))
        {
            var watchAddr = args.TryGetPropertyValue("watch_address", out var wNode) ? wNode?.ToString() ?? "" : "";
            var writeAddr = args.TryGetPropertyValue("write_address", out var wrNode) ? wrNode?.ToString() ?? "" : "";
            if (!string.IsNullOrEmpty(watchAddr) || !string.IsNullOrEmpty(writeAddr))
                address = $"{watchAddr} -> {writeAddr}";
            else if (args.TryGetPropertyValue("channel", out var chNode) && chNode is not null)
                address = chNode.ToString();
            else if (args.TryGetPropertyValue("key", out var keyNode) && keyNode is not null)
                address = keyNode.ToString();
        }
        var value = args.TryGetPropertyValue("value", out var valueNode) ? valueNode?.ToString() ?? "" : "";
        if (string.IsNullOrEmpty(value))
        {
            if (args.TryGetPropertyValue("write_value", out var wvNode) && wvNode is not null) value = wvNode.ToString();
            else if (args.TryGetPropertyValue("payload", out var pNode) && pNode is not null) value = pNode.ToString();
            else if (args.TryGetPropertyValue("scenario", out var sNode) && sNode is not null) value = sNode.ToString();
            else if (args.TryGetPropertyValue("fault", out var fNode) && fNode is not null) value = fNode.ToString();
        }
        var arguments = args.ToJsonString();
        if (arguments.Length > 300) arguments = arguments[..300];
        AgentActivityLog.Record(new AgentEvent
        {
            Tool = name,
            Kind = AgentActivityLog.Classify(name),
            Summary = resultText.Length > 160 ? resultText[..160] : resultText,
            Address = address,
            Value = value,
            Detail = $"args={arguments} result={resultText[..Math.Min(resultText.Length, 300)]}",
            Success = success
        });
    }

    // ---- 工具实现 ----

    private string Status()
    {
        ushort heartbeat = 0;
        try
        {
            heartbeat = _session.Device is not null
                ? _session.DeviceRead(null, "HeartbeatFromPlc")
                : _session.GetWord(_session.Config.Behavior.Points.HeartbeatFromPlc);
        }
        catch { /* 未就绪 */ }

        return Json(new
        {
            ok = true,
            running = _session.IsRunning,
            runningProtocols = _session.Adapters.Count,
            protocol = _session.Device?.ProtocolKey ?? _session.Config.Primary,
            bindIp = _session.Config.Device?.BindIp ?? "0.0.0.0",
            port = _session.Adapters.FirstOrDefault()?.Port ?? _session.Config.Device?.Port ?? 0,
            primary = _session.Config.Primary,
            scenario = _session.Behavior?.Scenario.ToString() ?? "未启动",
            fault = _session.Behavior?.Fault.ToString() ?? "None",
            heartbeat,
            ruleCount = _session.Rules.All.Count,
            scriptRunning = _script.IsRunning,
            configPath = SimulatorSession.ResolveConfigPath(),
            scriptPath = SimulatorSession.ResolveScriptPath()
        });
    }

    public string ProtocolsJson() => Json(new
    {
        total = _session.Rows.Count,
        protocols = _session.Rows.Select(r => new
        {
            key = r.Key,
            name = r.Name,
            port = r.Port,
            enabled = r.Enabled,
            running = r.Running,
            nativeAddressExample = r.AddressExample,
            template = _session.Config.AddressTemplates.TryGetValue(r.Key, out var t) ? t.Template : "D{0}",
            scale = _session.Config.AddressTemplates.TryGetValue(r.Key, out var t2) ? t2.Scale : 1
        })
    });

    public string PointsJson()
    {
        var p = _session.Config.Behavior.Points;
        return Json(new
        {
            protocol = _session.Device?.ProtocolKey ?? _session.Config.Primary,
            devicePoints = _session.Device?.Points.Select(pt => new
            {
                name = pt.Key,
                address = pt.Value.Raw,
                area = pt.Value.Area,
                offset = pt.Value.Offset,
                kind = pt.Value.Kind.ToString()
            }),
            points = new[]
            {
                new { name = "HeartbeatFromPc", offset = p.HeartbeatFromPc, direction = "上位机→PLC" },
                new { name = "HeartbeatFromPlc", offset = p.HeartbeatFromPlc, direction = "PLC→上位机" },
                new { name = "HeartbeatFromPlcDim", offset = p.HeartbeatFromPlcDim, direction = "PLC→上位机" },
                new { name = "TriggerInv", offset = p.TriggerInv, direction = "上位机→PLC" },
                new { name = "TriggerDim", offset = p.TriggerDim, direction = "上位机→PLC" },
                new { name = "ResultInv", offset = p.ResultInv, direction = "双向" },
                new { name = "ResultDim", offset = p.ResultDim, direction = "双向" },
                new { name = "HoldInv", offset = p.HoldInv, direction = "PLC" },
                new { name = "HoldDim", offset = p.HoldDim, direction = "PLC" },
                new { name = "ProductCodeInv", offset = p.ProductCodeInv, direction = "PLC" },
                new { name = "ProductCodeDim", offset = p.ProductCodeDim, direction = "PLC" },
                new { name = "ProductCodeMark", offset = p.ProductCodeMark, direction = "PLC" }
            },
            customPoints = _session.Config.CustomPoints
        });
    }

    private string SelectProtocol(JsonObject args)
    {
        var key = Str(args, "key", null) ?? throw new McpException(-32602, "缺少协议 key");
        var port = args.TryGetPropertyValue("port", out var _) ? Int(args, "port", 0) : 0;
        var bindIp = Str(args, "ip", null);
        var applyProfile = !args.ContainsKey("apply_profile") || Bool(args, "apply_profile", true);
        var result = _session.SelectProtocol(key, port > 0 ? port : null, bindIp, applyProfile);
        if (!result.Ok) throw new McpException(-32602, result.Message);
        return Json(new
        {
            ok = true,
            protocol = _session.Device?.ProtocolKey ?? _session.Config.Primary,
            bindIp = _session.Config.Device?.BindIp ?? "0.0.0.0",
            port = _session.Config.Device?.Port ?? 0,
            defaultArea = _session.Device?.DefaultArea ?? "DM",
            addressTemplate = _session.Device?.AddressTemplate ?? "D{0}",
            message = result.Message,
            restartRequired = _session.IsRunning
        });
    }

    private string Start(JsonObject args)
    {
        var key = Str(args, "key", null);
        var port = args.TryGetPropertyValue("port", out var _) ? Int(args, "port", 0) : 0;
        var bindIp = Str(args, "ip", null);
        if (args["keys"] is JsonArray keys)
        {
            var wanted = keys.Select(k => k?.ToString() ?? "").Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (wanted.Count > 1)
                throw new McpException(-32602, "单台 PLC 模型每次只能启动 1 个协议；请只传 1 个 key，或先调 plc_select_protocol");
            if (wanted.Count == 1) key = wanted[0];
        }
        if (!string.IsNullOrWhiteSpace(key))
        {
            var select = _session.SelectProtocol(key, port > 0 ? port : null, bindIp);
            if (!select.Ok) throw new McpException(-32602, select.Message);
        }
        else if (_session.Config.Device is not null)
        {
            if (port > 0) _session.Config.Device.Port = port;
            if (!string.IsNullOrWhiteSpace(bindIp)) _session.Config.Device.BindIp = bindIp.Trim();
        }
        var result = _session.Start();
        if (!result.Ok) throw new McpException(-32603, result.Message);
        return Json(new { ok = true, message = result.Message, running = _session.Adapters.Count, protocols = _session.Adapters.Select(a => new { a.Key, a.BindIp, a.Port }) });
    }

    private string Stop()
    {
        _session.Stop();
        return Json(new { ok = true, running = false });
    }

    private string Read(JsonObject args)
    {
        var offset = ParseAddress(Str(args, "address", null) ?? throw new McpException(-32602, "缺少 address"));
        var count = Math.Clamp(Int(args, "count", 1), 1, 64);
        var values = new List<ushort>();
        for (var i = 0; i < count; i++) values.Add(_session.ScriptReadWord(offset + i));
        return Json(new
        {
            ok = true,
            address = $"D{offset}",
            offset,
            values,
            hex = values.Select(v => $"0x{v:X4}")
        });
    }

    private string Write(JsonObject args)
    {
        var offset = ParseAddress(Str(args, "address", null) ?? throw new McpException(-32602, "缺少 address"));
        var raw = Int(args, "value", -1);
        if (raw is < 0 or > 65535) throw new McpException(-32602, "value 必须是 0-65535");
        _session.ScriptWriteWord(offset, (ushort)raw);
        return Json(new { ok = true, address = $"D{offset}", value = raw, hex = $"0x{raw:X4}", pushedTo = _session.Adapters.Count });
    }

    private string Trigger(JsonObject args)
    {
        var station = Math.Clamp(Int(args, "station", 1), 1, 8);
        _session.ManualTrigger((ushort)station);
        var address = _session.Device?.PointMap.TryGetValue("TriggerInv", out var trigAddr) == true
            ? trigAddr.Raw
            : $"D{_session.Config.Behavior.Points.TriggerInv}";
        return Json(new { ok = true, station, address });
    }

    private string RunScript(JsonObject args)
    {
        var script = Str(args, "script", null) ?? throw new McpException(-32602, "缺少 script");
        var timeout = Math.Clamp(Int(args, "timeout_ms", 30000), 100, 300000);
        if (_script.IsRunning) throw new McpException(-32603, "已有脚本在运行，先调 plc_stop_script");
        try
        {
            _script.RunAsync(script).WaitAsync(TimeSpan.FromMilliseconds(timeout)).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            _script.Stop();
            return Json(new { ok = false, timedOut = true, message = $"脚本超时 {timeout}ms，已停止" });
        }
        return Json(new
        {
            ok = string.IsNullOrEmpty(_script.LastError),
            error = _script.LastError,
            variables = _script.Variables,
            behaviorPausedRestored = true
        });
    }

    private string StopScript()
    {
        _script.Stop();
        return Json(new { ok = true, running = _script.IsRunning });
    }

    private string GetScript() => Json(new { ok = true, path = SimulatorSession.ResolveScriptPath(), script = _session.LoadScript() });

    private string SaveScript(JsonObject args)
    {
        RequireConfirm(args, "plc_save_script");
        var script = Str(args, "script", null) ?? throw new McpException(-32602, "缺少 script");
        var result = _session.SaveScript(script);
        if (!result.Ok) throw new McpException(-32603, result.Message);
        return Json(new { ok = true, path = result.Message });
    }

    private string SetScenario(JsonObject args)
    {
        var name = Str(args, "scenario", null) ?? throw new McpException(-32602, "缺少 scenario");
        if (!Enum.TryParse<ScenarioKind>(name, true, out var kind))
            throw new McpException(-32602, $"scenario 必须是 {string.Join("/", Enum.GetNames<ScenarioKind>())}");
        _session.SetScenario(kind);
        return Json(new { ok = true, scenario = kind.ToString() });
    }

    private string InjectFault(JsonObject args)
    {
        var name = Str(args, "fault", null) ?? throw new McpException(-32602, "缺少 fault");
        if (!Enum.TryParse<FaultKind>(name, true, out var kind))
            throw new McpException(-32602, $"fault 必须是 {string.Join("/", Enum.GetNames<FaultKind>())}");
        _session.SetFault(kind);
        return Json(new { ok = true, fault = kind.ToString() });
    }

    private string GetTemplate(JsonObject args)
    {
        var key = Str(args, "key", null) ?? throw new McpException(-32602, "缺少 key");
        var definition = AdapterFactory.FindDefinition(key) ?? throw new McpException(-32602, $"未知协议 {key}");
        _session.Config.AddressTemplates.TryGetValue(key, out var saved);
        return Json(new
        {
            ok = true,
            key,
            template = saved?.Template ?? definition.AddressTemplate,
            scale = saved?.Scale ?? definition.AddressScale,
            example = definition.AddressExample
        });
    }

    private string SetTemplate(JsonObject args)
    {
        var key = Str(args, "key", null) ?? throw new McpException(-32602, "缺少 key");
        var template = Str(args, "template", null) ?? throw new McpException(-32602, "缺少 template");
        if (!template.Contains("{0}")) throw new McpException(-32602, "template 必须包含 {0} 占位符");
        var scale = Math.Clamp(Int(args, "scale", 1), 1, 16);
        if (AdapterFactory.FindDefinition(key) is null) throw new McpException(-32602, $"未知协议 {key}");
        _session.Config.AddressTemplates[key] = new AddressTemplateConfig { Template = template, Scale = scale };
        var applied = _session.ApplyTemplates();
        return Json(new { ok = true, key, template, scale, appliedToRunningAdapters = applied, persisted = false, hint = "调 plc_save_config 才会写盘" });
    }

    private string SaveConfig(JsonObject args)
    {
        RequireConfirm(args, "plc_save_config");
        var result = _session.SaveConfig();
        if (!result.Ok) throw new McpException(-32603, result.Message);
        return Json(new { ok = true, path = result.Message });
    }

    private string ResetMemory(JsonObject args)
    {
        RequireConfirm(args, "plc_reset_memory");
        _session.ResetMemory();
        return Json(new { ok = true, wordsCleared = _session.Memory.WordCount, deviceCleared = _session.Device is not null });
    }

    private string DeviceRead(JsonObject args)
    {
        var device = Str(args, "device", null);
        var address = Str(args, "address", null) ?? throw new McpException(-32602, "缺少 address（点位名或原生地址）");
        var dataType = Str(args, "type", "uint16")!;
        var length = Math.Clamp(Int(args, "length", 16), 1, 128);
        if (string.Equals(dataType, "uint16", StringComparison.OrdinalIgnoreCase))
        {
            var value = _session.DeviceRead(device, address);
            return Json(new { ok = true, device = device ?? "(默认)", address, type = "uint16", value, hex = $"0x{value:X4}" });
        }
        object typedValue;
        try { typedValue = _session.DeviceReadTyped(device, address, dataType, length); }
        catch (Exception ex) { throw new McpException(-32602, ex.Message); }
        return Json(new { ok = true, device = device ?? "(默认)", address, type = dataType.ToLowerInvariant(), value = typedValue });
    }

    private string DeviceWrite(JsonObject args)
    {
        var device = Str(args, "device", null);
        var address = Str(args, "address", null) ?? throw new McpException(-32602, "缺少 address（点位名或原生地址）");
        var dataType = Str(args, "type", "uint16")!;
        var length = Math.Clamp(Int(args, "length", 16), 1, 128);
        var ensure = _session.EnableAddress(address);
        if (!ensure.Ok) throw new McpException(-32602, ensure.Message);

        if (string.Equals(dataType, "uint16", StringComparison.OrdinalIgnoreCase))
        {
            var raw = Int(args, "value", -1);
            if (raw is < 0 or > 65535) throw new McpException(-32602, "value 必须是 0-65535");
            _session.DeviceWrite(device, address, (ushort)raw);
            return Json(new { ok = true, device = device ?? "(默认)", address, type = "uint16", value = raw, broadcast = false });
        }

        var valueText = Str(args, "value", null) ?? throw new McpException(-32602, "缺少 value");
        object written;
        try { written = _session.DeviceWriteTyped(device, address, dataType, valueText, length); }
        catch (Exception ex) { throw new McpException(-32602, ex.Message); }
        return Json(new { ok = true, device = device ?? "(默认)", address, type = dataType.ToLowerInvariant(), value = written, broadcast = false });
    }

    private string EnableAddress(JsonObject args)
    {
        var address = Str(args, "address", null) ?? throw new McpException(-32602, "缺少 address（区名如 DB10 或地址如 DB10.DBW100）");
        var alias = Str(args, "alias", null);
        var words = Math.Clamp(Int(args, "size_words", 4096), 16, 65536);
        var result = _session.EnableAddress(address, alias, words);
        if (!result.Ok) throw new McpException(-32602, result.Message);
        return Json(new
        {
            ok = true,
            enabled = result.Message,
            alias = alias ?? "",
            areas = _session.Device?.Space.Areas
        });
    }

    private string AddRule(JsonObject args)
    {
        var watchAddr = Str(args, "watch_address", null) ?? throw new McpException(-32602, "缺少 watch_address");
        var writeAddr = Str(args, "write_address", null) ?? throw new McpException(-32602, "缺少 write_address");
        var opText = Str(args, "operator", "==")!;
        RuleOperator op;
        try { op = PlcRuleEngine.ParseOperator(opText); }
        catch (Exception ex) { throw new McpException(-32602, ex.Message); }

        var targetRaw = Int(args, "target_value", 0);
        if (targetRaw is < 0 or > 65535) throw new McpException(-32602, "target_value 必须是 0-65535");
        var writeRaw = Int(args, "write_value", -1);
        if (writeRaw is < 0 or > 65535) throw new McpException(-32602, "write_value 必须是 0-65535");

        // 自动确保监听与目标地址所在区均已启用（含 S7 DB 块）
        var ew = _session.EnableAddress(watchAddr);
        if (!ew.Ok) throw new McpException(-32602, $"watch_address 无效：{ew.Message}");
        var et = _session.EnableAddress(writeAddr);
        if (!et.Ok) throw new McpException(-32602, $"write_address 无效：{et.Message}");

        var delayMs = Int(args, "delay_ms", 0);
        var oneShot = Bool(args, "one_shot", false);
        var edgeTriggered = !args.ContainsKey("edge_triggered") || Bool(args, "edge_triggered", true);
        var id = Str(args, "id", null);

        var rule = _session.Rules.Add(watchAddr, op, (ushort)targetRaw, writeAddr, (ushort)writeRaw, delayMs, oneShot, edgeTriggered, id);
        return Json(new
        {
            ok = true,
            id = rule.Id,
            watchAddress = rule.WatchAddress,
            @operator = PlcRuleEngine.FormatOp(rule.Operator),
            targetValue = rule.TargetValue,
            writeAddress = rule.WriteAddress,
            writeValue = rule.WriteValue,
            delayMs = rule.DelayMs,
            oneShot = rule.OneShot,
            edgeTriggered = rule.EdgeTriggered
        });
    }

    private string ListRules() => Json(new
    {
        ok = true,
        total = _session.Rules.All.Count,
        rules = _session.Rules.All.Select(r => new
        {
            id = r.Id,
            enabled = r.Enabled,
            watchAddress = r.WatchAddress,
            @operator = PlcRuleEngine.FormatOp(r.Operator),
            targetValue = r.TargetValue,
            writeAddress = r.WriteAddress,
            writeValue = r.WriteValue,
            delayMs = r.DelayMs,
            oneShot = r.OneShot,
            triggerCount = r.TriggerCount,
            lastTriggeredAt = r.LastTriggeredAt?.ToString("HH:mm:ss.fff") ?? ""
        })
    });

    private string RemoveRule(JsonObject args)
    {
        var id = Str(args, "id", null) ?? throw new McpException(-32602, "缺少规则 id");
        var removed = _session.Rules.Remove(id);
        return Json(new { ok = removed, id });
    }

    private string ClearRules()
    {
        var cleared = _session.Rules.Clear();
        return Json(new { ok = true, cleared });
    }

    private string ListCommServices() => Json(new
    {
        ok = true,
        running = _session.Comm.IsRunning,
        activeKey = _session.Comm.ActiveKey,
        activePort = _session.Comm.ActivePort,
        onlineCount = _session.Comm.OnlineCount,
        services = CommServiceCatalog.All,
        assemblyNonDeviceServers = CommServiceCatalog.AllHslNetworkServers.Count
    });

    private string StartCommService(JsonObject args)
    {
        var saved = _session.Config.Comm;
        var key = Str(args, "key", null) ?? (string.IsNullOrWhiteSpace(saved.Key) ? "tcp-free" : saved.Key);
        var desc = CommServiceCatalog.Find(key) ?? throw new McpException(-32602, $"未知通信服务：{key}，先调 hsl_list_services 查看");
        var defaultPort = string.Equals(saved.Key, desc.Key, StringComparison.OrdinalIgnoreCase) && saved.Port > 0
            ? saved.Port
            : desc.DefaultPort;
        var port = Int(args, "port", defaultPort);
        var framingText = Str(args, "framing", saved.Framing.ToString())!;
        var replyModeText = Str(args, "reply_mode", saved.ReplyMode.ToString())!;
        var opts = new CommStartOptions
        {
            Key = desc.Key,
            Port = port,
            Framing = Enum.TryParse<CommFramingMode>(framingText, true, out var f) ? f : CommFramingMode.Raw,
            EncodingName = Str(args, "encoding", string.IsNullOrWhiteSpace(saved.EncodingName) ? "UTF-8" : saved.EncodingName)!,
            ReplyMode = Enum.TryParse<CommReplyMode>(replyModeText, true, out var rm) ? rm : CommReplyMode.Echo,
            ReplyPayload = Str(args, "reply_payload", string.IsNullOrEmpty(saved.ReplyPayload) ? "OK:{msg}" : saved.ReplyPayload)!,
            ReplyAsHex = args.ContainsKey("reply_as_hex") ? Bool(args, "reply_as_hex", false) : saved.ReplyAsHex,
            ForwardTargetIp = Str(args, "forward_ip", string.IsNullOrWhiteSpace(saved.ForwardTargetIp) ? "127.0.0.1" : saved.ForwardTargetIp)!,
            ForwardTargetPort = Int(args, "forward_port", saved.ForwardTargetPort > 0 ? saved.ForwardTargetPort : 9600)
        };
        _session.Config.Comm = opts;
        var result = _session.Comm.Start(opts);
        if (!result.Ok) throw new McpException(-32603, result.Message);
        return Json(new
        {
            ok = true,
            key = desc.Key,
            name = desc.Name,
            port = opts.Port,
            framing = opts.Framing.ToString(),
            replyMode = opts.ReplyMode.ToString(),
            message = result.Message
        });
    }

    private string StopCommService()
    {
        _session.Comm.Stop();
        return Json(new { ok = true, running = false });
    }

    private string SendCommMessage(JsonObject args)
    {
        var payload = Str(args, "payload", null) ?? throw new McpException(-32602, "缺少 payload");
        var channel = Str(args, "channel", "");
        var asHex = Bool(args, "as_hex", false);
        var result = _session.Comm.Send(payload, channel, asHex);
        if (!result.Ok) throw new McpException(-32603, result.Message);
        return Json(new { ok = true, message = result.Message });
    }

    private string GetCommMessages(JsonObject args)
    {
        var limit = Math.Clamp(Int(args, "limit", 50), 1, 300);
        var items = _session.Comm.RecentMessages.TakeLast(limit).Select(m => new
        {
            time = m.Time.ToString("HH:mm:ss.fff"),
            direction = m.Direction,
            peer = m.Peer,
            channel = m.Channel,
            text = m.Text,
            hex = m.Hex
        });
        return Json(new
        {
            ok = true,
            running = _session.Comm.IsRunning,
            activeKey = _session.Comm.ActiveKey,
            onlineCount = _session.Comm.OnlineCount,
            messages = items
        });
    }

    // ---- 辅助 ----

    private void Register()
    {
        Add("guide", "内置手册：工具地图、黄金规则、任务剧本。任何时候可调，不依赖服务是否启动。", Schema());
        Add("plc_status", "查看模拟器状态：运行中协议数、主协议、场景、故障、心跳、脚本状态与配置路径。", Schema());
        Add("plc_list_protocols", "列出全部 HSL 虚拟设备服务端（含 MelsecA1E 共 39 个）：key、端口、启用/运行、地址模板与倍率。", Schema());
        Add("plc_list_points", "列出当前 PLC 点位映射（devicePoints）及兼容偏移表（points + customPoints）。", Schema());
        Add("plc_select_protocol", "单选切换当前唯一 PLC 的协议并自动适配该协议的原生地址体系（如 S7 自动切 DB1），支持指定监听 IP 与端口。", Schema(("key", "string", "协议 key（先用 plc_list_protocols 查询）", true), ("ip", "string", "可选监听 IP（如 127.0.0.1 或 0.0.0.0）", false), ("port", "integer", "可选端口覆盖", false), ("apply_profile", "boolean", "是否自动切换为目标协议默认地址区与点位，默认 true", false)));
        Add("plc_start", "启动当前 PLC 协议服务（单台模型一次只启动 1 个协议）；可传 key/ip/port 或单元素 keys。", Schema(("key", "string", "要切换并启动的协议 key；不传则用当前选中协议", false), ("ip", "string", "可选监听 IP（如 127.0.0.1 或 0.0.0.0）", false), ("port", "integer", "可选监听端口", false), ("keys", "array", "兼容字段：仅允许传 1 个协议 key", false)));
        Add("plc_stop", "停止全部协议服务。", Schema());
        Add("plc_read", "读逻辑字地址，如 D3500 或 3500；count 可一次读 1-64 个字。优先从当前 PLC 数据池回读。", Schema(("address", "string", "地址：D3500 或 3500", true), ("count", "integer", "读几个字，默认 1", false)));
        Add("plc_write", "写逻辑字地址（0-65535），并立刻推到当前 PLC 协议数据池，上位机可读到。", Schema(("address", "string", "地址：D3500 或 3500", true), ("value", "integer", "0-65535", true)));
        Add("plc_trigger", "模拟上位机写耐压触发（工位号 1-8）。", Schema(("station", "integer", "工位号 1-8，默认 1", false)));
        Add("plc_run_script", "同步执行一段行为脚本（DSL），返回脚本变量与错误。运行时内置行为引擎自动暂停。", Schema(("script", "string", "脚本正文", true), ("timeout_ms", "integer", "超时毫秒，默认 30000", false)));
        Add("plc_stop_script", "停止正在运行的脚本。", Schema());
        Add("plc_get_script", "读取 config/plcsim.script 的当前内容。", Schema());
        Add("plc_save_script", "把脚本文本写入 config/plcsim.script，需要显式 confirm=true。", Schema(("script", "string", "脚本正文", true), ("confirm", "boolean", "必须显式传 true", true)));
        Add("plc_set_scenario", "切换场景：OK / NG / Abnormal / Timeout / StickyNG。", Schema(("scenario", "string", "场景名", true)));
        Add("plc_inject_fault", "故障注入：None / HeartbeatStop / FreezeOutput / StickyTrigger。", Schema(("fault", "string", "故障名", true)));
        Add("plc_get_template", "查看某协议的可编辑原生地址模板与倍率。", Schema(("key", "string", "协议 key", true)));
        Add("plc_set_template", "修改协议原生地址模板（必须含 {0}）与倍率，立即对运行中的适配器生效，但不写盘。", Schema(("key", "string", "协议 key", true), ("template", "string", "如 D{0} / DB1.DBW{0} / A9:{0}", true), ("scale", "integer", "字偏移倍率，默认 1；S7 用 2", false)));
        Add("plc_save_config", "把当前协议勾选/端口/地址模板/点位持久化到 config/simconfig.json，需要 confirm=true。", Schema(("confirm", "boolean", "必须显式传 true", true)));
        Add("plc_reset_memory", "把统一字镜像与当前 PLC 地址空间全部清零，需要 confirm=true。", Schema(("confirm", "boolean", "必须显式传 true", true)));
        Add("plc_list_devices", "查看当前唯一一台 PLC：协议、地址区、原生地址模板、点位映射。换品牌改 config 的 Device 段，不是同时开多台。", Schema());
        Add("plc_device_read", "读当前 PLC 的点位名或原生地址（支持 uint16/int16/uint32/int32/float/bool/string）。", Schema(("device", "string", "可省略；仅有当前一台 PLC", false), ("address", "string", "点位名或原生地址", true), ("type", "string", "数据类型：uint16（默认）/int16/uint32/int32/float/bool/string", false), ("length", "integer", "string 最大字节长度，默认 16", false)));
        Add("plc_device_write", "写当前 PLC 的点位名或原生地址（支持 uint16/int16/uint32/int32/float/bool/string），只写这一台的地址空间与协议数据池。", Schema(("device", "string", "可省略；仅有当前一台 PLC", false), ("address", "string", "点位名或原生地址", true), ("value", "string", "要写入的值（数字/布尔/字符串，兼容直接传数字）", true), ("type", "string", "数据类型：uint16（默认）/int16/uint32/int32/float/bool/string", false), ("length", "integer", "string 字节长度，默认 16", false)));
        Add("plc_enable_address", "动态启用指定地址区或原生地址（如 S7 的 DB10 / DB10.DBW100 / M10.3），并可选绑定逻辑别名。", Schema(("address", "string", "区名或原生地址，如 DB10.DBW100", true), ("alias", "string", "可选逻辑别名（注册进 PointMap）", false), ("size_words", "integer", "区容量（字），默认 4096", false)));
        Add("plc_add_rule", "添加非阻塞后台地址联动规则：当 watch_address 满足条件时自动向 write_address 写值（不阻塞 MCP、不暂停心跳）。", Schema(("watch_address", "string", "监听地址或点位名（如 DB10.DBW100）", true), ("operator", "string", "比较符：== != > < >= <= changed rising，默认 ==", false), ("target_value", "integer", "触发比较值（0-65535），changed/rising 可填 0", false), ("write_address", "string", "触发后写入的地址或点位名（如 DB10.DBW102）", true), ("write_value", "integer", "写入值（0-65535）", true), ("delay_ms", "integer", "可选触发延时毫秒，默认 0", false), ("one_shot", "boolean", "是否仅触发一次后自动禁用，默认 false", false), ("edge_triggered", "boolean", "是否仅在条件由假变真时触发（防重复刷写），默认 true", false), ("id", "string", "可选规则 ID", false)));
        Add("plc_list_rules", "查看全部后台地址联动规则及触发计数。", Schema());
        Add("plc_remove_rule", "删除指定 ID 的联动规则。", Schema(("id", "string", "规则 ID", true)));
        Add("plc_clear_rules", "清空全部后台地址联动规则。", Schema());
        Add("hsl_list_services", "列出全部 HSL 自由协议与通信/IoT/Web/专用服务端（tcp-free/udp-free/hsl-simplify/mqtt-broker/websocket/http-server 等）。", Schema());
        Add("hsl_comm_start", "启动自由协议或 HSL 通信服务端，支持分帧（Raw/NewLine/CrLf/HslMessage）与自动应答（None/Echo/Fixed/Rules）。", Schema(("key", "string", "服务 key，如 tcp-free / mqtt-broker / http-server", true), ("port", "integer", "监听端口，默认使用服务默认端口", false), ("framing", "string", "Raw / NewLine / CrLf / HslMessage", false), ("encoding", "string", "UTF-8 / ASCII / HEX", false), ("reply_mode", "string", "None / Echo / Fixed / Rules", false), ("reply_payload", "string", "Fixed 或 Rules 规则文本（如 PING=>PONG）", false), ("reply_as_hex", "boolean", "Fixed 回复按十六进制解析", false), ("forward_ip", "string", "tcp-forward 目标 IP", false), ("forward_port", "integer", "tcp-forward 目标端口", false)));
        Add("hsl_comm_stop", "停止当前运行的自由协议 / HSL 通信服务。", Schema());
        Add("hsl_comm_send", "通过当前通信服务主动向在线客户端发送/广播/发布消息（TCP/WebSocket/MQTT/NetPush/OpenProtocol/SECS 等）。", Schema(("payload", "string", "发送内容", true), ("channel", "string", "可选：MQTT Topic / NetHandle / Push Key / MID / SxFy", false), ("as_hex", "boolean", "是否按 HEX 字节发送", false)));
        Add("hsl_comm_messages", "查看自由协议 / HSL 通信服务最近收发报文记录（RX/TX/SYS）。", Schema(("limit", "integer", "返回条数，默认 50，最大 300", false)));
    }

    private void Add(string name, string description, JsonObject schema) =>
        _definitions.Add(new ToolDefinition(name, description, schema));

    private static JsonObject Schema(params (string Name, string Type, string Description, bool Required)[] props)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var (name, type, description, isRequired) in props)
        {
            properties[name] = new JsonObject { ["type"] = type, ["description"] = description };
            if (isRequired) required.Add(name);
        }
        return new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = required };
    }

    private static string? Str(JsonObject args, string name, string? fallback) =>
        args.TryGetPropertyValue(name, out var node) && node is not null ? node.ToString() : fallback;

    private static int Int(JsonObject args, string name, int fallback) =>
        args.TryGetPropertyValue(name, out var node) && node is not null
        && int.TryParse(node.ToString(), out var value) ? value : fallback;

    private static bool Bool(JsonObject args, string name, bool fallback) =>
        args.TryGetPropertyValue(name, out var node) && node is not null
        && bool.TryParse(node.ToString(), out var value) ? value : fallback;

    private static void RequireConfirm(JsonObject args, string tool)
    {
        if (!Bool(args, "confirm", false))
            throw new McpException(-32602, $"{tool} 会写本地文件，必须显式传 confirm=true");
    }

    private static int ParseAddress(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith('D') || trimmed.StartsWith('d')) trimmed = trimmed[1..];
        if (!int.TryParse(trimmed, out var offset) || offset < 0)
            throw new McpException(-32602, $"地址无效：{text}（示例 D3500 或 3500）");
        return offset;
    }

    private static string Json(object value) => JsonSerializer.Serialize(value, new JsonSerializerOptions
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    public void Dispose()
    {
        _script.Dispose();
        _session.Dispose();
    }
}
