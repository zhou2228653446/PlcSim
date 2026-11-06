using System.Text.Json;
using PlcSim.Adapters;
using PlcSim.Core;

var config = LoadConfig();
var adapters = new List<IPlcAdapter>();

if (args.Contains("--list"))
{
    Console.WriteLine("支持的 PLC 协议适配器：");
    foreach (var item in AdapterFactory.Catalog)
        Console.WriteLine($"  {item.Key,-20} {item.Name,-26} 默认端口 {item.DefaultPort,-6} 示例地址 {item.Address}");
    return 0;
}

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
        PropertyNameCaseInsensitive = true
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
