using System.Text.Json;
using PlcSim.Adapters;
using PlcSim.Core;

var config = LoadConfig();
var adapters = new List<IPlcAdapter>();

if (args.Contains("--list"))
{
    var all = AdapterFactory.All;
    Console.WriteLine($"HSL 12.9.1 虚拟设备服务端：共 {all.Count} 个（4 个强类型适配器 + {all.Count - 4} 个自动发现）");
    Console.WriteLine($"{"key",-34}{"分类",-12}{"名称",-30}{"默认端口",-10}{"地址示例",-14}{"客户端",-8}备注");
    foreach (var d in all)
        Console.WriteLine($"  {d.Key,-32} {d.Category,-12} {d.Name,-30} {d.DefaultPort,-10} {d.AddressExample,-14} {(d.HasClient ? "有" : "无"),-8} {d.Note}");
    return 0;
}

if (args.Contains("--selftest-all")) return SelfTestAll();

foreach (var (key, options) in config.Protocols)
{
    if (!options.Enabled) continue;
    var adapter = AdapterFactory.Create(key, options);
    adapter.Log += msg => Console.WriteLine($"[sim] {msg}");
    adapters.Add(adapter);
}

var selfTest = args.Contains("--selftest");
var started = new List<IPlcAdapter>();
foreach (var adapter in adapters)
{
    var result = adapter.Start();
    Console.WriteLine($"{(result.Ok ? "OK  " : "FAIL")} {adapter.Key,-20} :{adapter.Port,-6} {result.Message}");
    if (result.Ok) started.Add(adapter);
}

if (started.Count == 0)
{
    Console.WriteLine("没有任何协议启动成功，检查端口占用与 HSL 授权。");
    return 2;
}

if (selfTest)
{
    Console.WriteLine();
    Console.WriteLine($"{"协议",-20} {"连通",-6} {"客户端读写",-12} {"Read(1字)",-12} {"模拟器写→客户端读",-20} 说明");
    var failed = 0;
    foreach (var adapter in started)
    {
        var probe = LoopbackProbe(adapter);
        Console.WriteLine($"{adapter.Key,-20} {(probe.Connected ? "OK" : "FAIL"),-6} {(probe.ClientRw ? "OK" : "FAIL"),-12} {probe.RawHex,-12} {(probe.SimWrite ? "OK" : "FAIL"),-20} {probe.Detail}");
        if (!probe.Connected || !probe.ClientRw || !probe.SimWrite) failed++;
    }
    foreach (var adapter in started) adapter.Stop();
    foreach (var adapter in adapters) adapter.Dispose();
    Console.WriteLine();
    Console.WriteLine(failed == 0 ? $"自检通过：{started.Count}/{started.Count} 个协议端到端连通。" : $"自检失败：{failed} 个协议异常。");
    return failed == 0 ? 0 : 1;
}

if (args.Contains("--smoke"))
{
    var smokeMemory = new PlcMemory(65536);
    using var smokeBehavior = new BehaviorEngine(smokeMemory, started, config.Behavior, config.Primary);
    smokeBehavior.Log += msg => Console.WriteLine($"[sim] {msg}");
    var primary = started.FirstOrDefault(a => a.Key == config.Primary) ?? started[0];
    var p = config.Behavior.Points;
    Console.WriteLine();
    Console.WriteLine($"业务链路冒烟（主协议 {primary.Key}）：写触发 -> 1s 后校验心跳 / 结果码 / 产品码");

    dynamic client = AdapterFactory.CreateLoopbackClient(primary.Protocol, primary.Port);
    var conn = client.ConnectServer();
    if (!conn.IsSuccess)
    {
        Console.WriteLine($"连接失败: {conn.Message}");
        return 3;
    }

    Thread.Sleep(700);
    var h0 = client.ReadInt16(primary.NativeWordAddress(p.HeartbeatFromPlc));
    client.Write(primary.NativeWordAddress(p.TriggerInv), (short)1);
    Thread.Sleep(1900);
    var h1 = client.ReadInt16(primary.NativeWordAddress(p.HeartbeatFromPlc));
    var result = client.ReadInt16(primary.NativeWordAddress(p.ResultInv));
    var code = client.ReadInt16(primary.NativeWordAddress(p.ProductCodeInv));
    client.ConnectClose();

    var heartbeatOk = h0.IsSuccess && h1.IsSuccess && h1.Content > h0.Content;
    var resultOk = result.IsSuccess && result.Content == 1;
    var codeOk = code.IsSuccess && code.Content != 0;
    Console.WriteLine($"  心跳自增      {(heartbeatOk ? "OK" : "FAIL")}  {h0.Content} -> {h1.Content}");
    Console.WriteLine($"  结果码 = 1    {(resultOk ? "OK" : "FAIL")}  实际 {result.Content}");
    Console.WriteLine($"  产品码非空    {(codeOk ? "OK" : "FAIL")}  0x{code.Content:X4}");
    foreach (var adapter in started) adapter.Stop();
    foreach (var adapter in adapters) adapter.Dispose();
    var passed = heartbeatOk && resultOk && codeOk;
    Console.WriteLine(passed ? "冒烟通过：行为引擎 -> 协议适配 -> 上位机客户端链路打通。" : "冒烟失败。");
    return passed ? 0 : 1;
}

var memory = new PlcMemory(65536);
using var behavior = new BehaviorEngine(memory, started, config.Behavior, config.Primary);
behavior.Log += msg => Console.WriteLine($"[sim] {msg}");
Console.WriteLine();
Console.WriteLine($"模拟 PLC 已启动：{started.Count} 种协议并行，统一字镜像 65536 字。");
Console.WriteLine("命令: status | get <偏移> | set <偏移> <值> | scenario <OK|NG|Abnormal|Timeout|StickyNG> | inject <None|HeartbeatStop|FreezeOutput|StickyTrigger> | pushcode | quit");
Console.WriteLine("把上位机 PLC IP 改为 127.0.0.1，端口保持各协议默认值即可接入。");

while (true)
{
    Console.Write("> ");
    var line = Console.ReadLine();
    if (line is null || line.Trim().Equals("quit", StringComparison.OrdinalIgnoreCase)) break;
    var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length == 0) continue;
    switch (parts[0].ToLowerInvariant())
    {
        case "status":
            foreach (var a in started) Console.WriteLine($"  {a.Key,-20} :{a.Port,-6} {(a.IsStarted ? "运行中" : "已停止")}  {a.AddressExample}");
            Console.WriteLine($"  场景={behavior.Scenario} 故障={behavior.Fault} 心跳={memory.Get(config.Behavior.Points.HeartbeatFromPlc)}");
            break;
        case "get" when parts.Length == 2 && int.TryParse(parts[1], out var g):
            Console.WriteLine($"  D{g} = {memory.Get(g)} (0x{memory.Get(g):X4})");
            break;
        case "set" when parts.Length == 3 && int.TryParse(parts[1], out var s) && ushort.TryParse(parts[2], out var v):
            memory.Set(s, v);
            Console.WriteLine($"  D{s} <- {v}");
            break;
        case "scenario" when parts.Length == 2:
            behavior.SetScenario(BehaviorEngine.ParseScenario(parts[1]));
            break;
        case "inject" when parts.Length == 2 && Enum.TryParse<FaultKind>(parts[1], true, out var f):
            behavior.SetFault(f);
            break;
        case "pushcode":
            behavior.PushProductCodes();
            break;
        default:
            Console.WriteLine("  未知命令或参数不正确");
            break;
    }
}

foreach (var adapter in started) adapter.Stop();
foreach (var adapter in adapters) adapter.Dispose();
Console.WriteLine("已停止全部协议服务。");
return 0;

static SimConfig LoadConfig()
{
    var path = Path.Combine(AppContext.BaseDirectory, "simconfig.json");
    if (!File.Exists(path))
    {
        Console.WriteLine($"未找到 {path}，使用内置默认配置。");
        var fallback = new SimConfig();
        foreach (var (key, _, port, _) in AdapterFactory.Catalog)
            fallback.Protocols[key] = new AdapterOptions { Enabled = true, Port = port };
        return fallback;
    }
    var json = File.ReadAllText(path);
    return JsonSerializer.Deserialize<SimConfig>(json, new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    }) ?? new SimConfig();
}

static (bool Connected, bool ClientRw, string RawHex, bool SimWrite, string Detail) LoopbackProbe(IPlcAdapter adapter)
{
    var address = adapter.NativeWordAddress(100);
    try
    {
        dynamic client = AdapterFactory.CreateLoopbackClient(adapter.Protocol, adapter.Port);
        var connect = client.ConnectServer();
        if (!connect.IsSuccess) return (false, false, "-", false, connect.Message);

        // 1. 客户端写 0x1234 再读回，并用服务端 ReadRaw 观察原始字节与 length 单位
        var write = client.Write(address, (short)0x1234);
        var read = client.ReadInt16(address);
        var clientRw = write.IsSuccess && read.IsSuccess && (ushort)read.Content == 0x1234;
        var raw = adapter.ReadRaw(address, adapter.LengthForWords(1));
        var rawHex = raw.Ok && raw.Value is not null ? Convert.ToHexString(raw.Value) : "-";

        // 2. 模拟器按声明的字节序写 0x5678，客户端读回，验证 Order 配置是否正确
        var simBytes = adapter.Order == WordByteOrder.BigEndian
            ? new byte[] { 0x56, 0x78 }
            : new byte[] { 0x78, 0x56 };
        var simWrite = adapter.WriteRaw(address, simBytes);
        var verify = client.ReadInt16(address);
        var simWriteOk = simWrite.Ok && verify.IsSuccess && (ushort)verify.Content == 0x5678;
        client.ConnectClose();

        var detail = $"{address} | length单位={adapter.LengthUnit} | 字节序={adapter.Order}";
        if (!clientRw && read.IsSuccess) detail += $" | 客户端读回=0x{read.Content:X4}";
        if (!simWriteOk && verify.IsSuccess) detail += $" | 模拟器写后读回=0x{verify.Content:X4}";
        if (!simWrite.Ok) detail += $" | {simWrite.Message}";
        return (true, clientRw, rawHex, simWriteOk, detail);
    }
    catch (Exception ex)
    {
        return (false, false, "-", false, $"{ex.GetType().Name}: {ex.Message}");
    }
}

/// <summary>把 AdapterFactory.All 里的每个虚拟服务端都起一遍并做端到端读写，输出能力报告。</summary>
static int SelfTestAll()
{
    var definitions = AdapterFactory.All;
    Console.WriteLine($"全量自检：{definitions.Count} 个虚拟设备服务端，端口池 21001+（与业务端口隔离）");
    Console.WriteLine($"{"key",-34}{"启动",-6}{"客户端",-8}{"读写",-8}说明");
    var started = 0;
    var passed = 0;
    var poolPassed = 0;
    var naCount = 0;

    for (var i = 0; i < definitions.Count; i++)
    {
        var def = definitions[i];
        var port = 21001 + i;
        IPlcAdapter? adapter = null;
        var startOk = false;
        var poolOk = false;
        var clientOk = false;
        var rwOk = false;
        var na = false;
        var detail = "";
        try
        {
            adapter = AdapterFactory.Create(def.Key, new AdapterOptions { Port = port, WordCount = 6000 });
            var start = adapter.Start();
            startOk = start.Ok;
            if (!startOk) detail = start.Message;
            else
            {
                started++;
                // 通用适配器的反射 Read/Write 是否真的能操作该协议的数据池
                var poolAddr = def.NativeAddress(100);
                var poolRead = adapter.ReadRaw(poolAddr, adapter.LengthForWords(1));
                var poolWrite = adapter.WriteRaw(poolAddr, new byte[] { 0x12, 0x34 });
                poolOk = poolRead.Ok && poolWrite.Ok;
                // 内置 4 个用已验证的强类型客户端工厂；其余用自动发现的构造。
                object? client = def.Key switch
                {
                    "omron-fins-tcp" => AdapterFactory.CreateLoopbackClient(PlcProtocol.OmronFinsTcp, port),
                    "modbus-tcp" => AdapterFactory.CreateLoopbackClient(PlcProtocol.ModbusTcp, port),
                    "siemens-s7" => AdapterFactory.CreateLoopbackClient(PlcProtocol.SiemensS7, port),
                    "melsec-mc" => AdapterFactory.CreateLoopbackClient(PlcProtocol.MelsecMcQna3E, port),
                    _ => def.CreateClient(port)
                };
                if (client is null) detail = "无可用 TCP 客户端（串口/特殊协议）";
                else
                {
                    clientOk = true;
                    dynamic c = client;
                    try { c.ConnectTimeOut = 1000; c.ReceiveTimeOut = 1000; } catch { /* 属性不存在 */ }
                    // 部分客户端是短连接 / UDP，没有 ConnectServer，读写时会自动建链。
                    try
                    {
                        var conn = c.ConnectServer();
                        if (!conn.IsSuccess) detail = "连接失败: " + conn.Message;
                    }
                    catch (Exception ex) { detail = $"无显式连接({ex.GetType().Name})"; }

                    // 各品牌地址语法不同，按候选逐个探测，把真正可用的地址打印出来供配置使用。
                    var candidates = new[]
                    {
                        def.NativeAddress(100), "D100", "100", "M100", "N100", "R100",
                        "W100", "V100", "A9:0", "DB1.200", "DB1.DBW200"
                    }.Distinct();
                    var firstError = true;
                    foreach (var addr in candidates)
                    {
                        try
                        {
                            var w = c.Write(addr, (short)0x1234);
                            if (!w.IsSuccess)
                            {
                                if (firstError) { detail = $"{addr}: {w.Message}"; firstError = false; }
                                continue;
                            }
                            var r = c.ReadInt16(addr);
                            if (r.IsSuccess && (ushort)r.Content == 0x1234)
                            {
                                rwOk = true;
                                detail = $"{addr} = 0x{r.Content:X4}";
                                break;
                            }
                            if (firstError)
                            {
                                detail = r.IsSuccess ? $"{addr} 读回 0x{r.Content:X4}" : $"{addr}: {r.Message}";
                                firstError = false;
                            }
                        }
                        catch (Exception ex)
                        {
                            if (firstError) { detail = $"{ex.GetType().Name}: {ex.Message}"; firstError = false; }
                        }
                    }
                    try { c.ConnectClose(); } catch { /* ignore */ }
                }
            }
        }
        catch (Exception ex) { detail = $"{ex.GetType().Name}: {ex.Message}"; }
        finally
        {
            try { adapter?.Stop(); adapter?.Dispose(); } catch { /* ignore */ }
        }

        if (poolOk) poolPassed++;
        if (rwOk) passed++;
        else
        {
            na = !clientOk || IsNotApplicable(detail);
            if (na) naCount++;
        }
        if (detail.Length > 80) detail = detail[..80];
        var poolTag = poolOk ? "池OK" : "池FAIL";
        Console.WriteLine($"  {def.Key,-32} {(startOk ? "OK" : "FAIL"),-6} {(clientOk ? "OK" : "-"),-8} {(rwOk ? "OK" : (na ? "N/A" : "FAIL")),-8} [{poolTag}] {detail}");
    }

    Console.WriteLine();
    Console.WriteLine($"汇总：启动成功 {started}/{definitions.Count}，数据池可读写 {poolPassed}/{definitions.Count}，端到端读写通过 {passed}/{definitions.Count}");
    Console.WriteLine($"     仅服务端可用（串口/规约/需预置 Tag）{naCount} 个，需适配 {definitions.Count - passed - naCount} 个");
    Console.WriteLine("说明：N/A 多为串口类或仪表规约，需虚拟串口对/专用 API；自检会打印各协议实际可用的地址语法。");

    static bool IsNotApplicable(string text) =>
        text.Contains("串口") || text.Contains("COM") || text.Contains("SerialPort")
        || text.Contains("规约") || text.Contains("标记不存在") || text.Contains("没有正确生成")
        || text.Contains("功能逻辑不支持") || text.Contains("功能没有实现")
        || text.Contains("地址格式配对失败") || text.Contains("Address prase wrong")
        || text.Contains("无可用 TCP 客户端") || text.Contains("Time out")
        || text.Contains("引用的特定项") || text.Contains("PipeSerialPort");
    return 0;
}
