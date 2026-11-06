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
    public IReadOnlyList<ProtocolRow> Rows => _rows;
    public IReadOnlyList<IPlcAdapter> Adapters => _adapters;
    public PlcDevice? Device => _device;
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
        BuildDevice();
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

    /// <summary>UI 单选：把当前唯一这台 PLC 的协议换成 key，其它协议一律不启动。</summary>
    public SimResult SelectProtocol(string key)
    {
        var row = _rows.FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase));
        if (row is null) return SimResult.Fail($"未知协议 {key}");
        Config.Primary = row.Key;
        if (Config.Device is not null) Config.Device.Protocol = row.Key;
        if (_device is not null) _device.ProtocolKey = row.Key;
        foreach (var r in _rows) r.Enabled = string.Equals(r.Key, row.Key, StringComparison.OrdinalIgnoreCase);
        Emit($"当前 PLC 协议 = {row.Key}（单选；点「启动」生效，只监听 :{row.Port}）");
        return SimResult.Success($"当前 PLC 协议 = {row.Key}");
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
        var message = $"已启动 1 台 PLC：{protocolKey} @ :{selected[0].Port}，场景 {_behavior.Scenario}";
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
    public void PushProductCodes()
    {
        _behavior?.PushProductCodes();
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
