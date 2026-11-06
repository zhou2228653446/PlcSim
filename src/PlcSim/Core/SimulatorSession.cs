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

/// <summary>点位监视行。</summary>
public sealed class WatchRow : INotifyPropertyChanged
{
    private string _valueText = "0";
    public required string Name { get; init; }
    public required int Offset { get; init; }
    public required string Note { get; init; }
    public string OffsetText => $"D{Offset}";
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
    private readonly Dictionary<string, PlcDevice> _devices = new(StringComparer.OrdinalIgnoreCase);
    private PlcMemory? _memory;
    private BehaviorEngine? _behavior;
    private readonly Dictionary<string, BehaviorEngine> _behaviors = new();
    private bool _behaviorPaused;

    public event Action<string>? Log;

    public SimConfig Config { get; }
    public IReadOnlyList<ProtocolRow> Rows => _rows;
    public IReadOnlyList<IPlcAdapter> Adapters => _adapters;
    public IReadOnlyDictionary<string, PlcDevice> Devices => _devices;
    public PlcMemory Memory => _memory ??= new PlcMemory(65536);
    public BehaviorEngine? Behavior => _behavior;
    public bool IsRunning => _adapters.Any(a => a.IsStarted);

    public SimulatorSession(SimConfig config)
    {
        Config = config;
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
        BuildDevices();
    }

    /// <summary>
    /// 按配置构建每台 PLC 的独立地址空间。没有 Devices 段时退化为单设备兼容模式
    /// （旧的全局 D 区点位照旧可用），保证既有配置 / 脚本 / 自检不破。
    /// </summary>
    private void BuildDevices()
    {
        if (Config.Devices.Count == 0)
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
            _devices["default"] = legacy;
            return;
        }

        foreach (var (key, cfg) in Config.Devices)
        {
            var device = new PlcDevice
            {
                Key = key,
                ProtocolKey = cfg.Protocol,
                Space = new DeviceAddressSpace(cfg.Areas) { Order = cfg.Order },
                AddressTemplate = cfg.AddressTemplate,
                AddressScale = cfg.AddressScale,
                DefaultArea = cfg.DefaultArea
            };
            foreach (var (point, address) in cfg.PointMap)
                device.PointMap[point] = PlcAddress.Parse(address);
            _devices[key] = device;
        }
    }

    public PlcDevice? GetDevice(string? key = null)
    {
        if (string.IsNullOrWhiteSpace(key)) return _devices.Values.FirstOrDefault();
        return _devices.TryGetValue(key, out var device) ? device : null;
    }

    /// <summary>按设备读：先从该设备自己的协议数据池回读，再读独立地址空间。</summary>
    public ushort DeviceRead(string? deviceKey, string pointOrAddress)
    {
        var device = GetDevice(deviceKey) ?? throw new InvalidOperationException($"未知设备 {deviceKey}");
        device.PullFromAdapter(pointOrAddress);
        return device.ReadWord(pointOrAddress);
    }

    /// <summary>按设备写：只写该设备自己的地址空间与协议数据池，不再广播到其它协议。</summary>
    public void DeviceWrite(string? deviceKey, string pointOrAddress, ushort value)
    {
        var device = GetDevice(deviceKey) ?? throw new InvalidOperationException($"未知设备 {deviceKey}");
        device.WriteWord(pointOrAddress, value);
    }

    public string DevicesJson() => System.Text.Json.JsonSerializer.Serialize(new
    {
        total = _devices.Count,
        devices = _devices.Values.Select(d => new
        {
            key = d.Key,
            protocol = d.ProtocolKey,
            defaultArea = d.DefaultArea,
            addressTemplate = d.AddressTemplate,
            areas = d.Space.Areas,
            bound = d.Adapter is not null && d.Adapter.IsStarted,
            points = d.Points.Select(p => new { name = p.Key, address = p.Value.Raw, area = p.Value.Area, offset = p.Value.Offset, kind = p.Value.Kind.ToString() })
        })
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

    public SimResult Start()
    {
        Stop();
        var selected = _rows.Where(r => r.Enabled).ToList();
        if (selected.Count == 0) return SimResult.Fail("没有勾选任何协议");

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
                    WordCount = 6000,
                    AddressTemplate = template?.Template,
                    AddressScale = template?.Scale
                });
                adapter.Log += Emit;
                var result = adapter.Start();
                row.Running = result.Ok;
                row.Status = result.Ok ? "运行中" : $"失败: {result.Message}";
                if (result.Ok) { _adapters.Add(adapter); adapter = null; }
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
        // 每台设备绑定自己的协议通道；地址空间字节序跟随该协议
        foreach (var device in _devices.Values)
        {
            device.Adapter = _adapters.FirstOrDefault(a => a.Key == device.ProtocolKey);
            if (device.Adapter is not null) device.Space.Order = device.Adapter.Order;
        }
        // P2：每台设备一个独立行为引擎，各自跑自己的心跳/触发/结果，不再共享全局点位
        foreach (var device in _devices.Values)
        {
            var key = device.Key;
            var behavior = new BehaviorEngine(_memory, _adapters, Config.Behavior, Config.Primary, device);
            behavior.Paused = _behaviorPaused;
            behavior.Log += message => Emit($"[{key}] {message}");
            _behaviors[key] = behavior;
        }
        _behavior = _behaviors.Values.FirstOrDefault();
        var message = $"已启动 {_adapters.Count}/{selected.Count} 个协议，{_behaviors.Count} 台设备独立行为引擎，主协议 {Config.Primary}，场景 {_behavior?.Scenario}";
        Emit(message);
        return SimResult.Success(message);
    }

    public void Stop()
    {
        var hadRunning = _adapters.Count > 0;
        foreach (var behavior in _behaviors.Values) behavior.Dispose();
        _behaviors.Clear();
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
        foreach (var behavior in _behaviors.Values) behavior.Paused = paused;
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
        foreach (var behavior in _behaviors.Values) behavior.SetScenario(kind);
    }

    public void SetFault(FaultKind kind)
    {
        foreach (var behavior in _behaviors.Values) behavior.SetFault(kind);
    }
    public void SetWord(int offset, ushort value) => Memory.Set(offset, value);
    public ushort GetWord(int offset) => Memory.Get(offset);
    public void PushProductCodes()
    {
        foreach (var behavior in _behaviors.Values) behavior.PushProductCodes();
    }
    /// <summary>模拟上位机写触发：必须写进主协议的数据池，由同步循环回读到镜像，否则会被覆盖。</summary>
    public void ManualTrigger(ushort station = 1)
    {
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

    public void Dispose() => Stop();
}
