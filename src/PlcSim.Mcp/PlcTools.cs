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
        _ => throw new McpException(-32602, $"未知工具 {name}，先调 guide 看工具地图")
    };

    private static void RecordActivity(string name, JsonObject args, string resultText, bool success)
    {
        var address = args.TryGetPropertyValue("address", out var addressNode) ? addressNode?.ToString() ?? "" : "";
        var value = args.TryGetPropertyValue("value", out var valueNode) ? valueNode?.ToString() ?? "" : "";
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

    private string Status() => Json(new
    {
        ok = true,
        running = _session.IsRunning,
        runningProtocols = _session.Adapters.Count,
        primary = _session.Config.Primary,
        scenario = _session.Behavior?.Scenario.ToString() ?? "未启动",
        fault = _session.Behavior?.Fault.ToString() ?? "None",
        heartbeat = _session.GetWord(_session.Config.Behavior.Points.HeartbeatFromPlc),
        scriptRunning = _script.IsRunning,
        configPath = SimulatorSession.ResolveConfigPath(),
        scriptPath = SimulatorSession.ResolveScriptPath()
    });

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

    private string Start(JsonObject args)
    {
        if (args["keys"] is JsonArray keys)
        {
            var wanted = keys.Select(k => k?.ToString() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var row in _session.Rows) row.Enabled = wanted.Contains(row.Key);
        }
        var result = _session.Start();
        if (!result.Ok) throw new McpException(-32603, result.Message);
        return Json(new { ok = true, message = result.Message, running = _session.Adapters.Count, protocols = _session.Adapters.Select(a => new { a.Key, a.Port }) });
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
        return Json(new { ok = true, station, address = $"D{_session.Config.Behavior.Points.TriggerInv}" });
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
        for (var i = 0; i < _session.Memory.WordCount; i++) _session.Memory.Set(i, 0);
        return Json(new { ok = true, wordsCleared = _session.Memory.WordCount });
    }

    private string DeviceRead(JsonObject args)
    {
        var device = Str(args, "device", null);
        var address = Str(args, "address", null) ?? throw new McpException(-32602, "缺少 address（点位名或原生地址）");
        var value = _session.DeviceRead(device, address);
        return Json(new { ok = true, device = device ?? "(默认)", address, value, hex = $"0x{value:X4}" });
    }

    private string DeviceWrite(JsonObject args)
    {
        var device = Str(args, "device", null);
        var address = Str(args, "address", null) ?? throw new McpException(-32602, "缺少 address（点位名或原生地址）");
        var raw = Int(args, "value", -1);
        if (raw is < 0 or > 65535) throw new McpException(-32602, "value 必须是 0-65535");
        _session.DeviceWrite(device, address, (ushort)raw);
        return Json(new { ok = true, device = device ?? "(默认)", address, value = raw, broadcast = false });
    }

    // ---- 辅助 ----

    private void Register()
    {
        Add("guide", "内置手册：工具地图、黄金规则、任务剧本。任何时候可调，不依赖服务是否启动。", Schema());
        Add("plc_status", "查看模拟器状态：运行中协议数、主协议、场景、故障、心跳、脚本状态与配置路径。", Schema());
        Add("plc_list_protocols", "列出全部 38 个 HSL 虚拟设备服务端：key、端口、启用/运行、地址模板与倍率。", Schema());
        Add("plc_list_points", "列出统一点位表（12 个内置点位 + 自定义点位）。", Schema());
        Add("plc_start", "按当前勾选启动协议服务；可传 keys 数组指定要启动的协议 key。", Schema(("keys", "array", "要启动的协议 key 数组；不传则用当前勾选状态", false)));
        Add("plc_stop", "停止全部协议服务。", Schema());
        Add("plc_read", "读逻辑字地址，如 D3500 或 3500；count 可一次读 1-64 个字。优先从主协议数据池回读。", Schema(("address", "string", "地址：D3500 或 3500", true), ("count", "integer", "读几个字，默认 1", false)));
        Add("plc_write", "写逻辑字地址（0-65535），并立刻推到全部运行中协议的数据池，上位机可读到。", Schema(("address", "string", "地址：D3500 或 3500", true), ("value", "integer", "0-65535", true)));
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
        Add("plc_reset_memory", "把统一字镜像全部清零，需要 confirm=true。", Schema(("confirm", "boolean", "必须显式传 true", true)));
        Add("plc_list_devices", "列出按设备分开管理的虚拟 PLC：各自协议、地址区、原生地址模板、点位映射。", Schema());
        Add("plc_device_read", "按设备读点位或原生地址（如 inv-plc:TriggerInv、s7-plc:DB1.DBW6020、h5u:3010）。只读该设备，不广播。", Schema(("device", "string", "设备 key，不传用默认设备", false), ("address", "string", "点位名或原生地址", true)));
        Add("plc_device_write", "按设备写点位或原生地址（0-65535）；只写该设备自己的地址空间与协议数据池，不影响其它设备。", Schema(("device", "string", "设备 key，不传用默认设备", false), ("address", "string", "点位名或原生地址", true), ("value", "integer", "0-65535", true)));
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
