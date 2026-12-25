using Avalonia;
using Avalonia.Headless;
using PlcSim.Adapters;
using PlcSim.Core;

namespace PlcSim.UI;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // 无窗口自检：验证 UI 背后的编排层与业务链路，不启动 Avalonia 桌面生命周期。
        if (args.Contains("--vmcheck") || args.Contains("--headless") || args.Contains("--scripttest") || args.Contains("--loopback"))
        {
            // WinExe 附加到控制台时默认用本地 ANSI 代码页，显式切 UTF-8 避免中文乱码。
            try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { /* 无控制台 */ }
            if (args.Contains("--headless")) return HeadlessCheck();
            if (args.Contains("--scripttest")) return ScriptTest();
            if (args.Contains("--loopback")) return LoopbackTest();
            return SelfCheck();
        }
        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace()
            .StartWithClassicDesktopLifetime(args);
    }

    /// <summary>
    /// 读写一致性回环自检：每个协议用 HSL 官方 demo 客户端（与 demo 同一组类）真连真读写，
    /// 双向验证「demo 客户端 ↔ 本模拟器」的读写结果与 HSL demo 完全一致：
    /// 方向 1 = 客户端写字 → 我们按适配器 Order 解码必须得到同一个数；
    /// 方向 2 = 我们按 Order 编码写入 → 客户端读必须得到同一个数。
    /// </summary>
    private static int LoopbackTest()
    {
        var cases = new (string Key, PlcProtocol Protocol, string Name)[]
        {
            ("omron-fins-tcp", PlcProtocol.OmronFinsTcp, "欧姆龙 FINS/TCP"),
            ("modbus-tcp", PlcProtocol.ModbusTcp, "Modbus TCP"),
            ("siemens-s7", PlcProtocol.SiemensS7, "西门子 S7"),
            ("melsec-mc", PlcProtocol.MelsecMcQna3E, "三菱 MC Qna-3E")
        };
        var ports = new Dictionary<string, int>
        {
            ["omron-fins-tcp"] = 31961, ["modbus-tcp"] = 31502, ["siemens-s7"] = 3102, ["melsec-mc"] = 36000
        };
        const ushort probe = 0x1234, push = 0x5678;
        var allOk = true;
        foreach (var (key, protocol, name) in cases)
        {
            try
            {
                using var adapter = AdapterFactory.Create(key, new AdapterOptions { Port = ports[key], WordCount = 6000 });
                var start = adapter.Start();
                if (!start.Ok) { Console.WriteLine($"{name}: 启动失败 {start.Message}"); allOk = false; continue; }
                dynamic client = AdapterFactory.CreateLoopbackClient(protocol, ports[key]);
                var connect = client.ConnectServer();
                var addrA = adapter.NativeWordAddress(100);
                var addrB = adapter.NativeWordAddress(200);

                // 方向 1：demo 客户端写 → HSL 服务端数据池 → 我们按 Order 解码
                var w = client.Write(addrA, (short)probe);
                var raw = adapter.ReadRaw(addrA, adapter.LengthForWords(1));
                ushort decoded = 0;
                if (raw.Ok && raw.Value is { Length: >= 2 } b)
                    decoded = adapter.Order == WordByteOrder.BigEndian
                        ? (ushort)((b[0] << 8) | b[1])
                        : (ushort)((b[1] << 8) | b[0]);

                // 方向 2：我们按 Order 编码写入 → HSL 服务端数据池 → demo 客户端读
                var bytes = adapter.Order == WordByteOrder.BigEndian
                    ? new byte[] { (byte)(push >> 8), (byte)(push & 0xFF) }
                    : new byte[] { (byte)(push & 0xFF), (byte)(push >> 8) };
                var w2 = adapter.WriteRaw(addrB, bytes);
                var r2 = client.ReadInt16(addrB);
                ushort clientRead = r2.IsSuccess ? (ushort)r2.Content : (ushort)0;
                client.ConnectClose();

                var ok = connect.IsSuccess && w.IsSuccess && decoded == probe && w2.Ok && r2.IsSuccess && clientRead == push;
                Console.WriteLine($"{name}: 客户端写 0x{probe:X4}→内部解码 0x{decoded:X4}；" +
                                  $"内部写 0x{push:X4}(Order={adapter.Order})→客户端读 0x{clientRead:X4}  {(ok ? "一致" : "★不一致!")}");
                allOk &= ok;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{name}: 异常 {ex.GetType().Name}: {ex.Message}");
                allOk = false;
            }
        }
        Console.WriteLine(allOk ? "四协议 HSL demo 客户端回环读写全部一致" : "存在与 HSL demo 不一致的读写路径，见上方 ★ 行");
        return allOk ? 0 : 1;
    }

    /// <summary>无窗口：跑一段脚本，用真实 HSL 客户端验证脚本写入能被上位机读到。</summary>
    private static int ScriptTest()
    {
        var config = SimulatorSession.LoadConfig();
        var session = new SimulatorSession(config);
        session.Log += Console.WriteLine;
        var port = 32001;
        foreach (var row in session.Rows) if (row.Enabled) row.Port = port++;
        var start = session.Start();
        var primary = session.Adapters.FirstOrDefault(a => a.Key == config.Primary) ?? session.Adapters.FirstOrDefault();
        if (!start.Ok || primary is null) { Console.WriteLine("会话启动失败"); return 1; }

        using var engine = new ScriptEngine(session);
        engine.Log += Console.WriteLine;
        const string script = """
            RESET
            WRITE D3500 4660
            SET $x = 2 + 3 * 4
            WRITE D3501 $x
            READ D3500 $v
            LOG 脚本读出 D3500 = $v
            IF $v == 4660 GOTO ok
            LOG 断言失败
            END
            LABEL ok
            LOG 表达式与条件跳转通过
            END
            """;
        engine.RunAsync(script).GetAwaiter().GetResult();

        dynamic client = AdapterFactory.CreateLoopbackClient(primary.Protocol, primary.Port);
        var connect = client.ConnectServer();
        var read = client.ReadInt16(primary.NativeWordAddress(3500));
        var readX = client.ReadInt16(primary.NativeWordAddress(3501));
        client.ConnectClose();
        var value = read.IsSuccess ? (ushort)read.Content : (ushort)0;
        var exprValue = readX.IsSuccess ? (ushort)readX.Content : (ushort)0;
        Console.WriteLine($"上位机客户端读 D3500 = 0x{value:X4}，D3501 = {exprValue}（期望 4660 / 14）");
        Console.WriteLine($"脚本变量 v = {(engine.Variables.TryGetValue("v", out var v) ? v : -1)}，错误 = {engine.LastError}");
        var passed = connect.IsSuccess && value == 4660 && exprValue == 14 && engine.LastError.Length == 0;
        session.Stop();
        session.Dispose();
        Console.WriteLine(passed ? "脚本端到端自检通过（未打开窗口）" : "脚本端到端自检失败");
        return passed ? 0 : 1;
    }

    /// <summary>不弹窗，用 Avalonia Headless 真正加载 XAML 并验证绑定与命令链路。</summary>
    private static int HeadlessCheck()
    {
        try
        {
            // 模拟 MCP 进程先写一条事件，验证 UI 侧的跟随链路（临时文件，不碰工程日志）
            var followPath = Path.Combine(Path.GetTempPath(), "plcsim-ui-follow.jsonl");
            try { if (File.Exists(followPath)) File.Delete(followPath); } catch { /* ignore */ }
            AgentActivityLog.PathOverride = followPath;
            AgentActivityLog.Record(new AgentEvent { Tool = "plc_write", Kind = "write", Address = "D3500", Value = "4660", Summary = "跟随链路自检" });

            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions())
                .SetupWithoutStarting();

            var window = new MainWindow();
            window.Show();
            var vm = window.DataContext as MainViewModel
                     ?? throw new InvalidOperationException("DataContext 未绑定 MainViewModel");

            Console.WriteLine($"XAML 加载 OK：协议行 {vm.Protocols.Count}，监视点位 {vm.Watch.Count}，地址模板 {vm.Templates.Count}，点位行 {vm.PointRows.Count}");

            // 单台模型：单选协议，选另一个时互斥且只剩 1 个
            vm.SelectProtocolCommand.Execute("siemens-s7");
            var selectedCount = vm.Protocols.Count(r => r.Enabled);
            var selectedKey = vm.Protocols.FirstOrDefault(r => r.Enabled)?.Key;
            vm.SelectProtocolCommand.Execute("omron-fins-tcp");
            var finalCount = vm.Protocols.Count(r => r.Enabled);
            var finalKey = vm.Protocols.FirstOrDefault(r => r.Enabled)?.Key;
            var singleOk = selectedCount == 1 && selectedKey == "siemens-s7" && finalCount == 1 && finalKey == "omron-fins-tcp";
            Console.WriteLine($"协议单选 OK：切 s7 后仅 {selectedCount} 个选中，切回欧姆龙后仅 {finalCount} 个（当前 {finalKey}）");
            vm.TriggerCommand.Execute(null);
            vm.ClearLogCommand.Execute(null);

            // 独立变量监视：内置行随当前 PLC 的 PointMap；添加/删除自定义监视与地址配置互不影响
            var watchBuiltIn = vm.Watch.Count;
            var watchAllNative = vm.Watch.All(r => !string.IsNullOrEmpty(r.AddressText));
            vm.NewWatchAddress = "D3100";
            vm.AddWatchCommand.Execute(null);
            var omronKey = vm.CurrentProtocolKey;
            var watchAdded = vm.Watch.Count == watchBuiltIn + 1
                             && vm.Config.WatchItemsByProtocol.TryGetValue(omronKey, out var omronList)
                             && omronList.Count == 1 && omronList[0] == "D3100";

            // 监视列表按协议（PLC）独立：欧姆龙的监视项不出现在 S7 的列表里，切回欧姆龙又回来
            vm.SelectProtocolCommand.Execute("siemens-s7");
            var s7WatchBuiltIn = vm.Watch.Count;
            var s7ListEmpty = !vm.Config.WatchItemsByProtocol.TryGetValue("siemens-s7", out var s7List) || s7List.Count == 0;
            vm.NewWatchAddress = "DB1.DBW6020";
            vm.AddWatchCommand.Execute(null);
            var s7Added = vm.Watch.Count == s7WatchBuiltIn + 1;
            vm.SelectProtocolCommand.Execute("omron-fins-tcp");
            var omronRestored = vm.Watch.Count == watchBuiltIn + 1
                                && vm.Watch.Any(r => r.IsCustom && r.AddressText == "D3100");
            var omronHasNoS7Item = !vm.Watch.Any(r => r.AddressText == "DB1.DBW6020");
            // 清理两条测试自定义项
            vm.SelectProtocolCommand.Execute("siemens-s7");
            vm.RemoveWatchCommand.Execute(vm.Watch.First(r => r.IsCustom));
            vm.SelectProtocolCommand.Execute("omron-fins-tcp");
            vm.RemoveWatchCommand.Execute(vm.Watch.First(r => r.IsCustom));
            var watchRemoved = vm.Watch.Count == watchBuiltIn
                               && vm.Config.WatchItemsByProtocol.Values.All(l => l.Count == 0);
            var watchOk = watchBuiltIn >= 13 && watchAllNative && watchAdded && s7Added
                          && s7ListEmpty && omronRestored && omronHasNoS7Item && watchRemoved;
            Console.WriteLine($"按 PLC 独立监视 OK：欧姆龙内置 {watchBuiltIn} 行，加 D3100={watchAdded}；" +
                              $"切 S7 后内置 {s7WatchBuiltIn} 行（不含欧姆龙项={omronHasNoS7Item}），加 DB1.DBW6020={s7Added}；" +
                              $"切回欧姆龙 D3100 恢复={omronRestored}；清理后各协议桶全空={watchRemoved}");

            // 地址模板可编辑：改 S7 模板，验证适配器地址翻译跟着变
            var s7 = vm.Templates.First(t => t.Key == "siemens-s7");
            s7.Template = "DB2.DBW{0}";
            vm.ApplyTemplatesCommand.Execute(null);
            using (var probe = AdapterFactory.Create("siemens-s7",
                       new AdapterOptions { Port = 31999, AddressTemplate = s7.Template, AddressScale = s7.Scale }))
            {
                var native = probe.NativeWordAddress(100);
                Console.WriteLine($"模板编辑 OK：D100 -> {native}");
                if (native != "DB2.DBW200") return 1;
            }

            // 点位偏移可编辑：改触发点，验证配置对象已更新（与变量监视无关，互不影响）
            var watchCountBeforeEdit = vm.Watch.Count;
            var trigger = vm.PointRows.First(p => p.PropertyName == "TriggerInv");
            trigger.Offset = 3500;
            vm.ApplyTemplatesCommand.Execute(null);
            var editedOffset = vm.Config.Behavior.Points.TriggerInv;
            var watchUnaffected = vm.Watch.Count == watchCountBeforeEdit;
            Console.WriteLine($"点位编辑 OK：TriggerInv -> D{editedOffset}；变量监视行数不受影响：{watchUnaffected}");

            // 配置持久化往返：写临时文件再读回，不触碰工程配置
            var activeRow = vm.Protocols.First(r => r.Enabled);
            var origPort = activeRow.Port;
            activeRow.Port = 39600;
            var portSyncedOk = vm.Config.Device is null || vm.Config.Device.Port == 39600;

            vm.Rules.WatchAddress = "D3010";
            vm.Rules.SelectedOperator = "==";
            vm.Rules.TargetValueText = "5";
            vm.Rules.WriteAddress = "D3001";
            vm.Rules.WriteValueText = "88";
            vm.Rules.AddCommand.Execute(null);
            var ruleAddedOk = vm.Rules.Rows.Count >= 1;

            vm.Comm.SelectedService = vm.Comm.Services.First(s => s.Key == "mqtt-broker");
            vm.Comm.Port = 31883;
            var tempPath = Path.Combine(Path.GetTempPath(), "plcsim_addrtest.json");
            var saved = vm.SaveConfigTo(tempPath);
            var reloaded = SimulatorSession.LoadConfig(tempPath);
            var templateOk = reloaded.AddressTemplates.TryGetValue("siemens-s7", out var tpl)
                             && tpl.Template == "DB2.DBW{0}" && tpl.Scale == 2;
            var pointOk = reloaded.Behavior.Points.TriggerInv == 3500;
            var commConfigOk = reloaded.Comm.Key == "mqtt-broker" && reloaded.Comm.Port == 31883;
            var ruleConfigOk = reloaded.Rules.Any(r => r.WatchAddress == "D3010" && r.TargetValue == 5 && r.WriteAddress == "D3001" && r.WriteValue == 88);
            activeRow.Port = origPort;
            if (File.Exists(tempPath)) File.Delete(tempPath);
            Console.WriteLine($"配置往返 OK：保存={saved.Ok} 模板={templateOk} 点位={pointOk} 自由协议={commConfigOk} 端口同步={portSyncedOk} 规则={ruleConfigOk}");

            var deviceOk = vm.DevicePoints.Count >= 12
                           && vm.DevicePoints.All(r => r.DeviceKey == vm.DevicePoints[0].DeviceKey);
            Console.WriteLine($"当前 PLC 地址空间：{vm.DevicePoints.Count} 行点位，单一设备分组");
            var followOk = vm.Agent.Events.Count >= 1 && vm.Agent.RecentWrites.Count >= 1;
            Console.WriteLine($"Agent 跟随：事件 {vm.Agent.Events.Count} 条，最近写入 {vm.Agent.RecentWrites.Count} 条");
            vm.Agent.FollowEnabled = false;
            vm.Agent.FollowEnabled = true;
            vm.Agent.Poll();
            vm.Dispose();
            window.Close();
            AgentActivityLog.PathOverride = null;
            try { if (File.Exists(followPath)) File.Delete(followPath); } catch { /* ignore */ }
            var passed = singleOk && editedOffset == 3500 && saved.Ok && templateOk && pointOk && commConfigOk && portSyncedOk && ruleAddedOk && ruleConfigOk && followOk && deviceOk && watchOk && watchUnaffected;
            Console.WriteLine(passed ? "命令链路 + 协议单选 + 独立变量监视 + Agent 跟随 + 设备监视 OK" : "校验失败");
            return passed ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Headless 校验失败：{ex}");
            return 1;
        }
    }

    private static int SelfCheck()
    {
        var config = SimulatorSession.LoadConfig();
        var session = new SimulatorSession(config);
        session.Log += message => Console.WriteLine(message);

        var port = 31001;
        foreach (var row in session.Rows)
            if (row.Enabled) row.Port = port++;

        var result = session.Start();
        var runningCount = session.Adapters.Count;
        var device = session.GetDevice();   // P2 后行为引擎按设备跑，读默认设备自己的点位
        Thread.Sleep(1200);
        var heartbeat = device?.ReadPoint("HeartbeatFromPlc") ?? 0;
        session.ManualTrigger(1);
        Thread.Sleep(1700);
        var resultCode = device?.ReadPoint("ResultInv") ?? 0;
        var productCode = session.DeviceRead(null, "ProductCodeInv");
        session.Stop();
        session.Dispose();

        Console.WriteLine($"启动={result.Ok}  运行协议={runningCount}  心跳={heartbeat}  结果码={resultCode}  产品码=0x{productCode:X4}");
        var passed = result.Ok && heartbeat > 0 && resultCode == 1 && productCode != 0;
        Console.WriteLine(passed ? "UI 编排层自检通过（未打开窗口）" : "UI 编排层自检失败");
        return passed ? 0 : 1;
    }
}
