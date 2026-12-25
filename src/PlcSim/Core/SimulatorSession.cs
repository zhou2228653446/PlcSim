using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using PlcSim.Adapters;

namespace PlcSim.Core;

/// <summary>协议行：UI 双向绑定的数据模型。</summary>
public sealed class ProtocolRow : INotifyPropertyChanged
{
    private bool _enabled;
    private int _port;
    private bool _running;
    private string _status = "已停止";

    public required string Key { get; init; }
    public required string Name { get; init; }
    public required string Category { get; init; }
    public required string AddressExample { get; init; }
    public required bool HasClient { get; init; }

    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public int Port { get => _port; set => Set(ref _port, value); }
    public bool Running { get => _running; set => Set(ref _running, value); }
    public string Status { get => _status; set => Set(ref _status, value); }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>变量监视行：独立于地址配置，直接监视当前 PLC 的点位或任意原生地址。</summary>
public sealed class WatchRow : INotifyPropertyChanged
{
    private string _valueText = "0";
    public required string Name { get; init; }          // 显示名：点位名或地址原文
    public required string AddressText { get; init; }   // 传给 DeviceRead 的点位名或原生地址
    public required bool IsCustom { get; init; }
    public string Note { get; init; } = "";
    public string ValueText { get => _valueText; set { if (_valueText == value) return; _valueText = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ValueText))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// 控制台与 UI 共用的编排层：加载配置、按勾选启动协议、驱动行为引擎、暴露日志。
/// </summary>
public sealed class SimulatorSession : IDisposable
{
    private readonly List<IPlcAdapter> _adapters = new();
    private readonly List<ProtocolRow> _rows = new();
    private PlcDevice? _device;              // 当前唯一一台 PLC
    private PlcMemory? _memory;
    private BehaviorEngine? _behavior;       // 单台 PLC 只有一个行为引擎
    private bool _behaviorPaused;

    public event Action<string>? Log;

    public SimConfig Config { get; }
    public CommServiceHost Comm { get; } = new();
    public PlcRuleEngine Rules { get; }
    public IReadOnlyList<ProtocolRow> Rows => _rows;
    public IReadOnlyList<IPlcAdapter> Adapters => _adapters;
    public PlcDevice? Device => _device;
    public PlcMemory Memory => _memory ??= new PlcMemory(65536);
    public BehaviorEngine? Behavior => _behavior;
    public bool IsRunning => _adapters.Any(a => a.IsStarted);

    public SimulatorSession(SimConfig config)
    {
        Config = config;
        Rules = new PlcRuleEngine(this);
        Rules.Log += msg => Log?.Invoke(msg);
        foreach (var def in AdapterFactory.All)
        {
            config.Protocols.TryGetValue(def.Key, out var opt);
            _rows.Add(new ProtocolRow
            {
                Key = def.Key,
                Name = def.Name,
                Category = def.Category,
                AddressExample = def.AddressExample,
                HasClient = def.HasClient,
                Port = opt?.Port ?? def.DefaultPort,
                Enabled = opt?.Enabled ?? false
            });
        }
        Comm.Log += msg => Emit(msg);
        BuildDevice();
        Rules.LoadConfigs(Config.Rules);
    }

    /// <summary>
    /// 只构建「当前这一台」PLC 的地址空间。换品牌 = 替换 Config.Device 段，不是同时开多台。
    /// 没有 Device 段时退化为旧的全局 D 区兼容模式，保证既有配置 / 脚本 / 自检不破。
    /// </summary>
    private void BuildDevice()
    {
        if (Config.Device is null)
        {
            var legacy = new PlcDevice
            {
                Key = "default",
                ProtocolKey = Config.Primary,
                Space = new DeviceAddressSpace(new Dictionary<string, int> { ["DM"] = 65536 }),
                AddressTemplate = "D{0}",
                DefaultArea = "DM"
            };
            var points = Config.Behavior.Points;
            foreach (var property in typeof(BehaviorPoints).GetProperties())
                if (property.PropertyType == typeof(int))
                    legacy.PointMap[property.Name] = PlcAddress.Parse($"D{(int)property.GetValue(points)!}");
            _device = legacy;
            return;
        }

        var cfg = Config.Device;
        var device = new PlcDevice
        {
            Key = "plc",
            ProtocolKey = cfg.Protocol,
            Space = new DeviceAddressSpace(cfg.Areas) { Order = cfg.Order },
            AddressTemplate = cfg.AddressTemplate,
            AddressScale = cfg.AddressScale,
            DefaultArea = cfg.DefaultArea
        };
        foreach (var (point, address) in cfg.PointMap)
            device.PointMap[point] = PlcAddress.Parse(address);
        _device = device;
    }

    /// <summary>只有一台：key 为空或当前设备名时返回它；其它名字不匹配，避免把 A9:100 误当成设备前缀。</summary>
    public PlcDevice? GetDevice(string? key = null)
    {
        if (_device is null) return null;
        if (string.IsNullOrWhiteSpace(key)) return _device;
        return string.Equals(key, _device.Key, StringComparison.OrdinalIgnoreCase) ? _device : null;
    }

    /// <summary>读当前 PLC：先从自己的协议数据池回读，再读自己的地址空间。</summary>
    public ushort DeviceRead(string? deviceKey, string pointOrAddress)
    {
        var device = GetDevice(deviceKey) ?? throw new InvalidOperationException($"当前 PLC 为 {_device?.Key ?? "无"}，收到未知设备 {deviceKey}");
        device.PullFromAdapter(pointOrAddress);
        return device.ReadWord(pointOrAddress);
    }

    /// <summary>写当前 PLC：只写这一台的地址空间与协议数据池。</summary>
    public void DeviceWrite(string? deviceKey, string pointOrAddress, ushort value)
    {
        var device = GetDevice(deviceKey) ?? throw new InvalidOperationException($"当前 PLC 为 {_device?.Key ?? "无"}，收到未知设备 {deviceKey}");
        device.WriteWord(pointOrAddress, value);
    }

    /// <summary>按指定数据类型读当前 PLC 点位或原生地址。</summary>
    public object DeviceReadTyped(string? deviceKey, string pointOrAddress, string dataType, int length = 16)
    {
        var device = GetDevice(deviceKey) ?? throw new InvalidOperationException($"当前 PLC 为 {_device?.Key ?? "无"}，收到未知设备 {deviceKey}");
        return device.ReadTyped(pointOrAddress, dataType, length);
    }

    /// <summary>按指定数据类型写当前 PLC 点位或原生地址。</summary>
    public object DeviceWriteTyped(string? deviceKey, string pointOrAddress, string dataType, string valueText, int length = 16)
    {
        var device = GetDevice(deviceKey) ?? throw new InvalidOperationException($"当前 PLC 为 {_device?.Key ?? "无"}，收到未知设备 {deviceKey}");
        return device.WriteTyped(pointOrAddress, dataType, valueText, length);
    }

    public string DevicesJson() => System.Text.Json.JsonSerializer.Serialize(new
    {
        total = 1,
        device = _device is null ? null : new
        {
            key = _device.Key,
            protocol = _device.ProtocolKey,
            defaultArea = _device.DefaultArea,
            addressTemplate = _device.AddressTemplate,
            areas = _device.Space.Areas,
            bound = _device.Adapter is not null && _device.Adapter.IsStarted,
            points = _device.Points.Select(p => new { name = p.Key, address = p.Value.Raw, area = p.Value.Area, offset = p.Value.Offset, kind = p.Value.Kind.ToString() })
        }
    }, new System.Text.Json.JsonSerializerOptions
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    /// <summary>从输出目录向上找源码里的 config/simconfig.json，保证 UI 里保存能写回工程配置。</summary>
    public static string ResolveConfigPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "config", "simconfig.json");
            if (File.Exists(candidate)) return candidate;
        }
        return Path.Combine(AppContext.BaseDirectory, "simconfig.json");
    }

    public static SimConfig LoadConfig(string? path = null)
    {
        path ??= ResolveConfigPath();
        if (!File.Exists(path))
        {
            var fallback = new SimConfig();
            foreach (var (key, _, port, _) in AdapterFactory.Catalog)
                fallback.Protocols[key] = new AdapterOptions { Enabled = true, Port = port };
            return fallback;
        }
        return JsonSerializer.Deserialize<SimConfig>(File.ReadAllText(path),
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            }) ?? new SimConfig();
    }

    /// <summary>UI/MCP 单选：把当前唯一这台 PLC 的协议换成 key，并同步适配对应协议的原生地址体系。</summary>
    public SimResult SelectProtocol(string key, int? port = null, string? bindIp = null, bool applyProfile = true)
    {
        var row = _rows.FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase));
        if (row is null) return SimResult.Fail($"未知协议 {key}");
        var protocolChanged = !string.Equals(Config.Primary, row.Key, StringComparison.OrdinalIgnoreCase)
                              || !string.Equals(_device?.ProtocolKey, row.Key, StringComparison.OrdinalIgnoreCase);

        if (port is > 0) row.Port = port.Value;
        Config.Primary = row.Key;
        if (Config.Device is not null)
        {
            Config.Device.Protocol = row.Key;
            Config.Device.Port = row.Port;
            if (!string.IsNullOrWhiteSpace(bindIp)) Config.Device.BindIp = bindIp.Trim();
        }
        if (_device is not null) _device.ProtocolKey = row.Key;
        if (applyProfile && protocolChanged) ApplyProtocolProfile(row.Key);
        foreach (var r in _rows) r.Enabled = string.Equals(r.Key, row.Key, StringComparison.OrdinalIgnoreCase);

        var ip = Config.Device?.BindIp ?? "0.0.0.0";
        Emit($"当前 PLC 协议 = {row.Key}（单选；点「启动」生效，只监听 {ip}:{row.Port}）");
        return SimResult.Success($"当前 PLC 协议 = {row.Key} ({ip}:{row.Port})");
    }

    /// <summary>按协议族把 Device 地址区、模板与默认点位切换为该协议的原生地址体系。</summary>
    public void ApplyProtocolProfile(string protocolKey)
    {
        if (Config.Device is null || _device is null) return;
        var def = AdapterFactory.FindDefinition(protocolKey);
        var k = protocolKey.ToLowerInvariant();

        Dictionary<string, int> areas;
        string defaultArea;
        string template;
        int scale;
        WordByteOrder order;
        Dictionary<string, string> pointMap;

        if (k.Contains("siemens-s7") || k.Contains("siemens-ppi"))
        {
            defaultArea = "DB1";
            template = "DB1.DBW{0}";
            scale = 2;
            order = WordByteOrder.BigEndian;
            areas = new() { ["DB1"] = 8192, ["M"] = 1024, ["I"] = 256, ["Q"] = 256 };
            pointMap = new()
            {
                ["HeartbeatFromPc"] = "DB1.DBW0",
                ["HeartbeatFromPlc"] = "DB1.DBW42",
                ["HeartbeatFromPlcDim"] = "DB1.DBW26",
                ["TriggerInv"] = "DB1.DBW6020",
                ["TriggerDim"] = "DB1.DBW12",
                ["ResultInv"] = "DB1.DBW2",
                ["ResultDim"] = "DB1.DBW4",
                ["HoldInv"] = "DB1.DBW40",
                ["HoldDim"] = "DB1.DBW24",
                ["ProductCodeInv"] = "DB1.DBW130",
                ["ProductCodeDim"] = "DB1.DBW200",
                ["ProductCodeMark"] = "DB1.DBW270",
                ["DoorBit"] = "M100.5"
            };
        }
        else if (k.Contains("modbus") || k.Contains("xin-je") || k.Contains("memobus"))
        {
            defaultArea = "Holding";
            template = "{0}";
            scale = 1;
            order = def?.Order ?? WordByteOrder.BigEndian;
            areas = new() { ["Holding"] = 8192, ["Coil"] = 1024 };
            pointMap = new()
            {
                ["HeartbeatFromPc"] = "3000",
                ["HeartbeatFromPlc"] = "3021",
                ["HeartbeatFromPlcDim"] = "4013",
                ["TriggerInv"] = "3010",
                ["TriggerDim"] = "4006",
                ["ResultInv"] = "3001",
                ["ResultDim"] = "4001",
                ["HoldInv"] = "3020",
                ["HoldDim"] = "4012",
                ["ProductCodeInv"] = "3065",
                ["ProductCodeDim"] = "4057",
                ["ProductCodeMark"] = "5009",
                ["DoorBit"] = "100.05"
            };
        }
        else if (k.StartsWith("omron-"))
        {
            defaultArea = "DM";
            template = "D{0}";
            scale = 1;
            order = def?.Order ?? WordByteOrder.BigEndian;
            areas = new() { ["DM"] = 8192, ["CIO"] = 1024, ["WR"] = 512, ["HR"] = 512 };
            pointMap = new()
            {
                ["HeartbeatFromPc"] = "D3000",
                ["HeartbeatFromPlc"] = "D3021",
                ["HeartbeatFromPlcDim"] = "D4013",
                ["TriggerInv"] = "D3010",
                ["TriggerDim"] = "D4006",
                ["ResultInv"] = "D3001",
                ["ResultDim"] = "D4001",
                ["HoldInv"] = "D3020",
                ["HoldDim"] = "D4012",
                ["ProductCodeInv"] = "D3065",
                ["ProductCodeDim"] = "D4057",
                ["ProductCodeMark"] = "D5009",
                ["DoorBit"] = "D100.05"
            };
        }
        else
        {
            template = def?.AddressTemplate ?? "D{0}";
            scale = def?.AddressScale ?? 1;
            order = def?.Order ?? WordByteOrder.LittleEndian;
            var sampleAddr = PlcAddress.Parse(def?.AddressExample ?? "D100");
            defaultArea = sampleAddr.Area;
            areas = new() { [defaultArea] = 8192 };
            pointMap = new()
            {
                ["HeartbeatFromPc"] = string.Format(template, 3000 * scale),
                ["HeartbeatFromPlc"] = string.Format(template, 3021 * scale),
                ["HeartbeatFromPlcDim"] = string.Format(template, 4013 * scale),
                ["TriggerInv"] = string.Format(template, 3010 * scale),
                ["TriggerDim"] = string.Format(template, 4006 * scale),
                ["ResultInv"] = string.Format(template, 3001 * scale),
                ["ResultDim"] = string.Format(template, 4001 * scale),
                ["HoldInv"] = string.Format(template, 3020 * scale),
                ["HoldDim"] = string.Format(template, 4012 * scale),
                ["ProductCodeInv"] = string.Format(template, 3065 * scale),
                ["ProductCodeDim"] = string.Format(template, 4057 * scale),
                ["ProductCodeMark"] = string.Format(template, 5009 * scale)
            };
        }

        Config.Device.DefaultArea = defaultArea;
        Config.Device.AddressTemplate = template;
        Config.Device.AddressScale = scale;
        Config.Device.Order = order;
        Config.Device.Areas = areas;
        Config.Device.PointMap = pointMap;

        _device.DefaultArea = defaultArea;
        _device.AddressTemplate = template;
        _device.AddressScale = scale;
        _device.Space.Order = order;
        _device.Space.ResetAreas(areas);
        _device.PointMap.Clear();
        foreach (var (pt, addr) in pointMap)
            _device.PointMap[pt] = PlcAddress.Parse(addr);
    }

    /// <summary>动态启用指定地址区或原生地址（如 DB10.DBW100 / DB10 / M10.3），并可选绑定逻辑别名。</summary>
    public SimResult EnableAddress(string addressOrArea, string? alias = null, int words = 4096)
    {
        if (_device is null) return SimResult.Fail("当前处于兼容模式，无 Device 对象");
        var raw = addressOrArea.Trim();
        if (raw.Length == 0) return SimResult.Fail("地址不能为空");

        var isBareArea = System.Text.RegularExpressions.Regex.IsMatch(raw, @"^(DB\d+|[A-Za-z]+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        string area;
        int requiredWords = Math.Max(words, 16);
        PlcAddress? parsed = null;

        if (isBareArea)
        {
            area = raw.ToUpperInvariant();
        }
        else
        {
            parsed = PlcAddress.Parse(raw);
            area = parsed.Area;
            requiredWords = Math.Max(requiredWords, parsed.Offset + 128);
        }

        _device.Space.EnsureArea(area, requiredWords);
        if (Config.Device is not null)
        {
            if (!Config.Device.Areas.TryGetValue(area, out var existing) || existing < requiredWords)
                Config.Device.Areas[area] = requiredWords;
        }

        if (_device.Adapter is { IsStarted: true } adapter)
            adapter.EnsureArea(isBareArea ? area : parsed!.Raw, requiredWords * 2);

        if (parsed is not null)
        {
            if (!string.IsNullOrWhiteSpace(alias))
            {
                var key = alias.Trim();
                _device.PointMap[key] = parsed;
                if (Config.Device is not null) Config.Device.PointMap[key] = parsed.Raw;
            }
            else if (!_device.PointMap.Values.Any(v => string.Equals(v.Raw, parsed.Raw, StringComparison.OrdinalIgnoreCase)))
            {
                var proto = _device.ProtocolKey;
                if (!Config.WatchItemsByProtocol.TryGetValue(proto, out var watch))
                {
                    watch = new List<string>();
                    Config.WatchItemsByProtocol[proto] = watch;
                }
                if (!watch.Contains(parsed.Raw, StringComparer.OrdinalIgnoreCase))
                    watch.Add(parsed.Raw);
            }
        }

        Emit($"已启用地址 {(isBareArea ? area : parsed!.Raw)}" + (string.IsNullOrWhiteSpace(alias) ? "" : $"（别名 {alias}）"));
        return SimResult.Success(isBareArea ? area : parsed!.Raw);
    }

    public SimResult Start()
    {
        Stop();
        // 一次只模拟一台 PLC：只启动 Device.Protocol 指定的那一个协议，其余一律不监听
        var protocolKey = _device?.ProtocolKey ?? Config.Primary;
        foreach (var row in _rows)
            row.Enabled = string.Equals(row.Key, protocolKey, StringComparison.OrdinalIgnoreCase);
        var selected = _rows.Where(r => r.Enabled).ToList();
        if (selected.Count == 0) return SimResult.Fail($"找不到当前 PLC 的协议 {protocolKey}");
        if (Config.Device is { Port: > 0 }) selected[0].Port = Config.Device.Port;

        foreach (var row in selected)
        {
            IPlcAdapter? adapter = null;
            try
            {
                Config.AddressTemplates.TryGetValue(row.Key, out var template);
                adapter = AdapterFactory.Create(row.Key, new AdapterOptions
                {
                    Enabled = true,
                    Port = row.Port,
                    BindIp = Config.Device?.BindIp,
                    WordCount = 6000,
                    AddressTemplate = template?.Template,
                    AddressScale = template?.Scale
                });
                adapter.Log += Emit;
                var result = adapter.Start();
                row.Running = result.Ok;
                row.Status = result.Ok ? "运行中" : $"失败: {result.Message}";
                if (result.Ok)
                {
                    if (_device is not null)
                    {
                        foreach (var area in _device.Space.Areas)
                            adapter.EnsureArea(area, (_device.Space.AreaSizes.TryGetValue(area, out var w) ? w : 4096) * 2);
                        foreach (var pt in _device.PointMap.Values)
                            adapter.EnsureArea(pt.Raw);
                    }
                    foreach (var rule in Rules.All)
                    {
                        adapter.EnsureArea(rule.WatchAddress);
                        adapter.EnsureArea(rule.WriteAddress);
                    }
                    _adapters.Add(adapter);
                    adapter = null;
                }
                else { adapter.Log -= Emit; Emit($"启动失败 {row.Key}: {result.Message}"); }
            }
            catch (Exception ex)
            {
                row.Running = false;
                row.Status = $"异常: {ex.GetType().Name}";
                Emit($"启动异常 {row.Key}: {ex.Message}");
            }
            finally { adapter?.Dispose(); }
            if (row.Running) Emit($"已启动 {row.Key} @ :{row.Port} ({row.AddressExample})");
        }

        if (_adapters.Count == 0) return SimResult.Fail("没有任何协议启动成功");
        _memory ??= new PlcMemory(65536);
        // 当前 PLC 绑定自己的协议通道；地址空间字节序跟随该协议
        if (_device is not null)
        {
            _device.Adapter = _adapters.FirstOrDefault(a => a.Key == _device.ProtocolKey);
            if (_device.Adapter is not null) _device.Space.Order = _device.Adapter.Order;
        }
        // 单台 PLC 只有一个行为引擎，跑自己的点位与地址体系
        _behavior = new BehaviorEngine(_memory, _adapters, Config.Behavior, Config.Primary, _device);
        _behavior.Paused = _behaviorPaused;
        _behavior.Log += Emit;
        var bindIp = _adapters[0].BindIp;
        var message = $"已启动 1 台 PLC：{protocolKey} @ {bindIp}:{selected[0].Port}，场景 {_behavior.Scenario}";
        Emit(message);
        return SimResult.Success(message);
    }

    public void Stop()
    {
        var hadRunning = _adapters.Count > 0;
        _behavior?.Dispose();
        _behavior = null;
        foreach (var adapter in _adapters)
        {
            adapter.Log -= Emit;
            try { adapter.Stop(); adapter.Dispose(); } catch { /* ignore */ }
        }
        _adapters.Clear();
        foreach (var row in _rows) { row.Running = false; row.Status = "已停止"; }
        if (hadRunning) Emit("已停止全部协议服务");
    }

    public void RefreshStatus()
    {
        foreach (var row in _rows)
        {
            var adapter = _adapters.FirstOrDefault(a => a.Key == row.Key);
            row.Running = adapter?.IsStarted ?? false;
            row.Status = row.Running ? "运行中" : "已停止";
        }
    }

    /// <summary>把配置里的地址模板立即应用到运行中的适配器，无需重启服务。</summary>
    public int ApplyTemplates()
    {
        var count = 0;
        foreach (var adapter in _adapters)
        {
            if (!Config.AddressTemplates.TryGetValue(adapter.Key, out var tpl)) continue;
            if (string.IsNullOrWhiteSpace(tpl.Template) || tpl.Scale <= 0) continue;
            adapter.AddressTemplate = tpl.Template;
            adapter.AddressScale = tpl.Scale;
            count++;
            Emit($"地址模板更新 {adapter.Key} -> {tpl.Template} (×{tpl.Scale})");
        }
        return count;
    }

    /// <summary>把协议勾选/端口、点位偏移、地址模板、自定义点位持久化回 config/simconfig.json。</summary>
    public SimResult SaveConfig(string? path = null)
    {
        try
        {
            path ??= ResolveConfigPath();
            foreach (var row in _rows)
                Config.Protocols[row.Key] = new AdapterOptions { Enabled = row.Enabled, Port = row.Port, WordCount = 6000 };
            if (Config.Device is not null)
            {
                var activeRow = _rows.FirstOrDefault(r => string.Equals(r.Key, Config.Device.Protocol, StringComparison.OrdinalIgnoreCase))
                                ?? _rows.FirstOrDefault(r => r.Enabled);
                if (activeRow is { Port: > 0 }) Config.Device.Port = activeRow.Port;
            }
            Config.Rules = Rules.ExportConfigs();
            var json = JsonSerializer.Serialize(Config, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            File.WriteAllText(path, json);
            Emit($"配置已保存：{path}");
            return SimResult.Success(path);
        }
        catch (Exception ex) { return SimResult.Fail($"保存配置失败：{ex.Message}"); }
    }

    /// <summary>脚本运行时暂停内置行为引擎，避免两边抢写同一地址。</summary>
    public void SetBehaviorPaused(bool paused)
    {
        _behaviorPaused = paused;
        if (_behavior is not null) _behavior.Paused = paused;
    }

    /// <summary>脚本写：写统一镜像并立刻推到所有运行中协议的数据池，上位机可读到。</summary>
    public void ScriptWriteWord(int offset, ushort value)
    {
        Memory.Set(offset, value);              // 兼容镜像（旧 UI 变量监视仍读它）
        GetDevice()?.WriteLegacyWord(offset, value);  // P2：只写默认设备，不再广播到全部协议
    }

    /// <summary>脚本读：只从默认设备自己的协议数据池回读，并同步回兼容镜像。</summary>
    public ushort ScriptReadWord(int offset)
    {
        var device = GetDevice();
        if (device is null) return Memory.Get(offset);
        var value = device.ReadLegacyWord(offset);
        Memory.Set(offset, value);
        return value;
    }

    public static string ResolveScriptPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "config", "plcsim.script");
            if (File.Exists(candidate)) return candidate;
        }
        return Path.Combine(AppContext.BaseDirectory, "plcsim.script");
    }

    public string LoadScript()
    {
        var path = ResolveScriptPath();
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    public SimResult SaveScript(string text, string? path = null)
    {
        try
        {
            path ??= ResolveScriptPath();
            File.WriteAllText(path, text);
            Emit($"脚本已保存：{path}");
            return SimResult.Success(path);
        }
        catch (Exception ex) { return SimResult.Fail($"保存脚本失败：{ex.Message}"); }
    }

    public void SetScenario(ScenarioKind kind)
    {
        _behavior?.SetScenario(kind);
    }

    public void SetFault(FaultKind kind)
    {
        _behavior?.SetFault(kind);
    }
    public void SetWord(int offset, ushort value) => Memory.Set(offset, value);
    public ushort GetWord(int offset) => Memory.Get(offset);

    /// <summary>清零统一字镜像与当前 PLC 地址空间（含已映射点位的在线数据池）。</summary>
    public void ResetMemory()
    {
        for (var i = 0; i < Memory.WordCount; i++) Memory.Set(i, 0);
        _device?.Clear();
        Emit("内存镜像与当前 PLC 地址空间已清零");
    }
    public void PushProductCodes()
    {
        _behavior?.PushProductCodes();
    }
    /// <summary>模拟上位机写触发：优先写当前 PLC 的 TriggerInv 映射点位，兼容旧配置兜底。</summary>
    public void ManualTrigger(ushort station = 1)
    {
        if (_device is { Adapter.IsStarted: true } dev && dev.PointMap.TryGetValue("TriggerInv", out var triggerAddr))
        {
            dev.WriteWord("TriggerInv", station);
            Emit($"手动触发：{triggerAddr.Raw} <- {station}（工位号 1-8）");
            return;
        }
        var primary = _adapters.FirstOrDefault(a => a.Key == Config.Primary) ?? _adapters.FirstOrDefault();
        if (primary is null) { Emit("手动触发失败：没有运行中的协议"); return; }
        var address = primary.NativeWordAddress(Config.Behavior.Points.TriggerInv);
        var bytes = primary.Order == WordByteOrder.BigEndian
            ? new byte[] { (byte)(station >> 8), (byte)station }
            : new byte[] { (byte)station, (byte)(station >> 8) };
        var result = primary.WriteRaw(address, bytes);
        Emit(result.Ok
            ? $"手动触发：{address} <- {station}（工位号 1-8）"
            : $"手动触发失败：{result.Message}");
    }

    private void Emit(string message) => Log?.Invoke($"{DateTime.Now:HH:mm:ss.fff} {message}");

    public void Dispose()
    {
        Rules.Dispose();
        Comm.Dispose();
        Stop();
    }
}
