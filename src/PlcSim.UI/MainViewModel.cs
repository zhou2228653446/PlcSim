using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Avalonia.Threading;
using PlcSim.Adapters;
using PlcSim.Core;

namespace PlcSim.UI;

public sealed class RelayCommand(Action<object?> execute) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => execute(parameter);
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>可编辑的协议原生地址模板行。</summary>
public sealed class TemplateRow : INotifyPropertyChanged
{
    private string _template = "D{0}";
    private int _scale = 1;
    public required string Key { get; init; }
    public required string Name { get; init; }
    public string Template { get => _template; set => Set(ref _template, value); }
    public int Scale { get => _scale; set => Set(ref _scale, value); }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>可编辑的点位行：内置点位关联 BehaviorPoints 属性名，自定义点位只用于监视。</summary>
public sealed class PointEditRow : INotifyPropertyChanged
{
    private int _offset;
    private string _name = "";
    private string _note = "";
    public string PropertyName { get; init; } = "";
    public bool IsCustom { get; init; }
    public string Name { get => _name; set => Set(ref _name, value); }
    public int Offset { get => _offset; set => Set(ref _offset, value); }
    public string Note { get => _note; set => Set(ref _note, value); }
    public ICommand? RemoveCommand { get; set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public sealed class DevicePointRow : INotifyPropertyChanged
{
    private string _valueText = "0";
    public required string DeviceKey { get; init; }
    public required string Protocol { get; init; }
    public required string PointName { get; init; }
    public required string Address { get; init; }
    public required string Area { get; init; }
    public required string Kind { get; init; }
    public string ValueText
    {
        get => _valueText;
        set { if (_valueText == value) return; _valueText = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ValueText))); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly SimulatorSession _session;
    private readonly DispatcherTimer _timer;
    public ScriptViewModel Script { get; }
    public AgentActivityViewModel Agent { get; }
    private string _statusText = "未启动";
    private string _footerText = "";
    private string _selectedScenario = "OK";
    private string _selectedFault = "None";
    private bool _isRunning;
    private string _manualOffsetText = "D3010";
    private string _manualValueText = "1";
    private string _manualReadText = "";
    private string _newPointName = "";
    private string _newPointOffset = "3100";
    private string _newPointNote = "";
    private string _newWatchAddress = "";

    private static readonly (string Property, string Name, string Note)[] BuiltinPoints =
    {
        ("HeartbeatFromPc", "上位机心跳", "上位机→PLC，500ms"),
        ("HeartbeatFromPlc", "PLC 心跳(耐压)", "PLC→上位机，500ms"),
        ("HeartbeatFromPlcDim", "PLC 心跳(尺寸)", "PLC→上位机，500ms"),
        ("TriggerInv", "耐压触发", "上位机→PLC，上升沿"),
        ("TriggerDim", "尺寸触发", "上位机→PLC，上升沿"),
        ("ResultInv", "耐压结果", "1=OK 2=NG 3=异常"),
        ("ResultDim", "尺寸结果", "1=OK 2=NG 3=异常"),
        ("HoldInv", "保压(耐压)", "PLC 侧"),
        ("HoldDim", "保压(尺寸)", "PLC 侧"),
        ("ProductCodeInv", "产品码 INV", "STRING[49] 字内小端 CDAB"),
        ("ProductCodeDim", "产品码 DIM", "STRING[49] 字内小端 CDAB"),
        ("ProductCodeMark", "产品码 Mark", "STRING[49] 字内小端 CDAB")
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<ProtocolRow> Protocols { get; } = new();
    public ObservableCollection<WatchRow> Watch { get; } = new();
    public ObservableCollection<TemplateRow> Templates { get; } = new();
    public ObservableCollection<PointEditRow> PointRows { get; } = new();
    public ObservableCollection<DevicePointRow> DevicePoints { get; } = new();
    public ObservableCollection<string> Logs { get; } = new();
    public string DevicesSummary => _session.Device is { } d
        ? $"当前 1 台 PLC · 协议 {d.ProtocolKey} · 区: {string.Join(",", d.Space.Areas)} · 点位 {d.Points.Count} 个（换品牌请改 config 的 Device 段）"
        : "当前 PLC：兼容模式（全局 D 区）";
    public ObservableCollection<string> Scenarios { get; } = new(Enum.GetNames<ScenarioKind>());
    public ObservableCollection<string> Faults { get; } = new(Enum.GetNames<FaultKind>());

    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand SelectProtocolCommand { get; }
    public ICommand TriggerCommand { get; }
    public ICommand PushCodeCommand { get; }
    public ICommand ClearLogCommand { get; }
    public ICommand ResetCommand { get; }
    public ICommand SaveConfigCommand { get; }
    public ICommand ApplyTemplatesCommand { get; }
    public ICommand WriteWordCommand { get; }
    public ICommand ReadWordCommand { get; }
    public ICommand AddPointCommand { get; }
    public ICommand RemovePointCommand { get; }
    public ICommand AddWatchCommand { get; }
    public ICommand RemoveWatchCommand { get; }

    public MainViewModel()
    {
        _session = new SimulatorSession(SimulatorSession.LoadConfig());
        _session.Log += OnLog;
        Script = new ScriptViewModel(_session);
        Script.Log += AddLog;
        Agent = new AgentActivityViewModel();
        Agent.Log += AddLog;

        foreach (var row in _session.Rows) Protocols.Add(row);
        // 单台模型：初始只选中当前 PLC 的协议（Device.Protocol，其次 Primary）
        var current = _session.Device?.ProtocolKey ?? _session.Config.Primary;
        foreach (var row in Protocols) row.Enabled = string.Equals(row.Key, current, StringComparison.OrdinalIgnoreCase);
        foreach (var row in Protocols) HookProtocolRow(row);
        BuildTemplates();
        BuildPointRows();
        RebuildWatch();
        BuildDevicePoints();

        StartCommand = new RelayCommand(_ => Start());
        StopCommand = new RelayCommand(_ => Stop());
        SelectProtocolCommand = new RelayCommand(key => { if (key is string k) SelectProtocol(k); });
        TriggerCommand = new RelayCommand(_ => _session.ManualTrigger(1));
        PushCodeCommand = new RelayCommand(_ => _session.PushProductCodes());
        ClearLogCommand = new RelayCommand(_ => Logs.Clear());
        ResetCommand = new RelayCommand(_ => ResetMemory());
        SaveConfigCommand = new RelayCommand(_ => SaveConfig());
        ApplyTemplatesCommand = new RelayCommand(_ => ApplyTemplates());
        WriteWordCommand = new RelayCommand(_ => WriteWord());
        ReadWordCommand = new RelayCommand(_ => ReadWord());
        AddPointCommand = new RelayCommand(_ => AddPoint());
        RemovePointCommand = new RelayCommand(p => { if (p is PointEditRow row && row.IsCustom) PointRows.Remove(row); });
        AddWatchCommand = new RelayCommand(_ => AddWatch());
        RemoveWatchCommand = new RelayCommand(p => RemoveWatch(p));

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        AddLog($"配置文件：{SimulatorSession.ResolveConfigPath()}");
        AddLog("就绪：协议端口、地址模板、点位偏移均可编辑，改完点「保存配置」写回文件。");
        Refresh();
    }

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public string FooterText { get => _footerText; private set => Set(ref _footerText, value); }
    public bool IsRunning { get => _isRunning; private set => Set(ref _isRunning, value); }
    public string ConfigPathText => SimulatorSession.ResolveConfigPath();
    public SimConfig Config => _session.Config;

    /// <summary>保存到指定路径（供无窗口自检验证配置往返，不污染工程配置）。</summary>
    public SimResult SaveConfigTo(string path)
    {
        SyncConfigFromUi();
        return _session.SaveConfig(path);
    }

    public string ManualOffsetText { get => _manualOffsetText; set => Set(ref _manualOffsetText, value); }
    public string ManualValueText { get => _manualValueText; set => Set(ref _manualValueText, value); }
    public string ManualReadText { get => _manualReadText; set => Set(ref _manualReadText, value); }
    public string NewPointName { get => _newPointName; set => Set(ref _newPointName, value); }
    public string NewPointOffset { get => _newPointOffset; set => Set(ref _newPointOffset, value); }
    public string NewPointNote { get => _newPointNote; set => Set(ref _newPointNote, value); }
    public string NewWatchAddress { get => _newWatchAddress; set => Set(ref _newWatchAddress, value); }

    public string SelectedScenario
    {
        get => _selectedScenario;
        set
        {
            if (!Set(ref _selectedScenario, value)) return;
            if (Enum.TryParse<ScenarioKind>(value, true, out var kind)) _session.SetScenario(kind);
        }
    }

    public string SelectedFault
    {
        get => _selectedFault;
        set
        {
            if (!Set(ref _selectedFault, value)) return;
            if (Enum.TryParse<FaultKind>(value, true, out var kind)) _session.SetFault(kind);
        }
    }

    private void BuildTemplates()
    {
        foreach (var def in AdapterFactory.All)
        {
            _session.Config.AddressTemplates.TryGetValue(def.Key, out var saved);
            Templates.Add(new TemplateRow
            {
                Key = def.Key,
                Name = def.Name,
                Template = saved?.Template ?? def.AddressTemplate,
                Scale = saved?.Scale ?? def.AddressScale
            });
        }
    }

    private void BuildPointRows()
    {
        var type = typeof(BehaviorPoints);
        foreach (var (property, name, note) in BuiltinPoints)
        {
            var value = (int)(type.GetProperty(property)?.GetValue(_session.Config.Behavior.Points) ?? 0);
            var row = new PointEditRow { PropertyName = property, Name = name, Offset = value, Note = note };
            HookPoint(row);
            PointRows.Add(row);
        }
        foreach (var custom in _session.Config.CustomPoints)
        {
            var row = new PointEditRow { IsCustom = true, Name = custom.Name, Offset = custom.Offset, Note = custom.Note };
            HookPoint(row);
            PointRows.Add(row);
        }
    }

    private void HookPoint(PointEditRow row)
    {
        row.RemoveCommand = new RelayCommand(p =>
        {
            if (p is PointEditRow target && target.IsCustom) PointRows.Remove(target);
        });
        // 点位编辑只影响地址配置，不再牵动变量监视（监视已独立）
    }

    /// <summary>当前选中的协议 key（= 当前模拟的这台 PLC）。</summary>
    public string CurrentProtocolKey =>
        Protocols.FirstOrDefault(r => r.Enabled)?.Key
        ?? _session.Device?.ProtocolKey
        ?? _session.Config.Primary;

    /// <summary>当前 PLC 自己的监视自定义项列表（按协议分桶，互不串台）。</summary>
    private List<string> CurrentWatchList()
    {
        var key = CurrentProtocolKey;
        if (!_session.Config.WatchItemsByProtocol.TryGetValue(key, out var list))
        {
            list = new List<string>();
            _session.Config.WatchItemsByProtocol[key] = list;
        }
        return list;
    }

    private void RebuildWatch()
    {
        // 变量监视按 PLC 独立：内置点位跟随当前 PLC 的 PointMap（原生地址体系），
        // 自定义项从当前协议自己的桶里取 —— 切换协议单选时整表跟着切换。
        Watch.Clear();
        var device = _session.Device;
        if (device is not null)
        {
            foreach (var (name, address) in device.Points)
                Watch.Add(new WatchRow
                {
                    Name = name,
                    AddressText = name,
                    IsCustom = false,
                    Note = $"{address.Raw} · {address.Area}"
                });
        }
        foreach (var item in CurrentWatchList())
            Watch.Add(new WatchRow { Name = item, AddressText = item, IsCustom = true, Note = "自定义监视" });
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WatchHeader)));
    }

    /// <summary>监视页标题：标明当前列表属于哪个 PLC。</summary>
    public string WatchHeader =>
        $"监视当前 PLC（{CurrentProtocolKey}）：内置点位随 PointMap 原生地址；监视列表按协议独立保存，切换 PLC 自动切换；300ms 从该 PLC 的协议数据池回读";

    private void AddWatch()
    {
        var text = NewWatchAddress.Trim();
        if (text.Length == 0) { AddLog("请输入要监视的点位名或原生地址（示例 TriggerInv / D3010 / DB1.DBW60 / 3010）"); return; }
        var device = _session.Device;
        if (device is null) { AddLog("当前无 PLC 设备，无法添加监视"); return; }
        try { device.Resolve(text); }
        catch { AddLog($"监视地址无法解析：{text}"); return; }
        if (device.PointMap.ContainsKey(text) ||
            CurrentWatchList().Contains(text, StringComparer.OrdinalIgnoreCase))
        { AddLog($"已在监视列表：{text}"); return; }
        CurrentWatchList().Add(text);
        Watch.Add(new WatchRow { Name = text, AddressText = text, IsCustom = true, Note = "自定义监视" });
        AddLog($"已添加监视（{CurrentProtocolKey}）：{text}");
        NewWatchAddress = "";
    }

    private void RemoveWatch(object? item)
    {
        if (item is not WatchRow row || !row.IsCustom) return;
        Watch.Remove(row);
        CurrentWatchList().Remove(row.AddressText);
        AddLog($"已移除监视（{CurrentProtocolKey}）：{row.AddressText}");
    }

    /// <summary>P3：按设备分组展开各自的点位与原生地址，变量监视不再只有一份全局 D 区。</summary>
    private void BuildDevicePoints()
    {
        var device = _session.Device;
        if (device is null) return;
        foreach (var (name, address) in device.Points)
        {
            DevicePoints.Add(new DevicePointRow
            {
                DeviceKey = device.Key,
                Protocol = device.ProtocolKey,
                PointName = name,
                Address = address.Raw,
                Area = address.Area,
                Kind = address.Kind.ToString()
            });
        }
    }

    private void RefreshDevicePoints()
    {
        foreach (var row in DevicePoints)
        {
            var value = _session.GetDevice(row.DeviceKey)?.ReadPoint(row.PointName) ?? 0;
            row.ValueText = $"{value}  (0x{value:X4})";
        }
    }

    private void SyncConfigFromUi()
    {
        var pointsType = typeof(BehaviorPoints);
        foreach (var row in PointRows.Where(r => !r.IsCustom))
        {
            var property = pointsType.GetProperty(row.PropertyName);
            if (property?.CanWrite == true) property.SetValue(_session.Config.Behavior.Points, row.Offset);
        }
        _session.Config.CustomPoints = PointRows.Where(r => r.IsCustom)
            .Select(r => new CustomPointConfig { Name = r.Name, Offset = r.Offset, Note = r.Note }).ToList();

        // 按协议独立的变量监视：把监视表的自定义项写回当前协议自己的桶，保存后重启仍生效
        _session.Config.WatchItemsByProtocol[CurrentProtocolKey] =
            Watch.Where(r => r.IsCustom).Select(r => r.AddressText).ToList();

        _session.Config.AddressTemplates.Clear();
        foreach (var t in Templates)
            _session.Config.AddressTemplates[t.Key] = new AddressTemplateConfig { Template = t.Template, Scale = t.Scale };
    }

    private void ApplyTemplates()
    {
        SyncConfigFromUi();
        var count = _session.ApplyTemplates();
        AddLog($"地址模板 / 点位已即时生效（运行中 {count} 个协议）；点「保存配置」写入文件");
    }

    private void SaveConfig()
    {
        SyncConfigFromUi();
        var result = _session.SaveConfig();
        AddLog(result.Ok ? $"配置已保存：{result.Message}" : result.Message);
    }

    private void WriteWord()
    {
        if (!TryParseOffset(ManualOffsetText, out var offset)) { AddLog("地址格式无法解析，示例：D3010 或 3010"); return; }
        if (!ushort.TryParse(ManualValueText, out var value)) { AddLog("值必须是 0-65535 的整数"); return; }
        _session.SetWord(offset, value);
        AddLog($"手动写入 D{offset} <- {value}");
        ReadWord();
    }

    private void ReadWord()
    {
        if (!TryParseOffset(ManualOffsetText, out var offset)) { ManualReadText = "地址无效"; return; }
        var value = _session.GetWord(offset);
        ManualReadText = $"D{offset} = {value} (0x{value:X4})";
    }

    private static bool TryParseOffset(string text, out int offset)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith('D') || trimmed.StartsWith('d')) trimmed = trimmed[1..];
        return int.TryParse(trimmed, out offset) && offset >= 0;
    }

    private void AddPoint()
    {
        if (!TryParseOffset(NewPointOffset, out var offset)) { AddLog("新点位地址无效"); return; }
        var row = new PointEditRow
        {
            IsCustom = true,
            Name = string.IsNullOrWhiteSpace(NewPointName) ? $"自定义 D{offset}" : NewPointName.Trim(),
            Offset = offset,
            Note = NewPointNote.Trim()
        };
        HookPoint(row);
        PointRows.Add(row);
        AddLog($"新增自定义点位 {row.Name} @ D{offset}（地址配置；如需监视请在「变量监视」里添加）");
        NewPointName = "";
        NewPointNote = "";
    }

    private void Start()
    {
        SyncConfigFromUi();
        var result = _session.Start();
        AddLog(result.Ok ? result.Message : $"启动失败：{result.Message}");
        Refresh();
    }

    private void Stop()
    {
        _session.Stop();
        Refresh();
    }

    /// <summary>单台模型：协议行互斥单选 —— 勾选某一个即取消其它，同步到会话，并把变量监视整表切到该 PLC 自己的列表。</summary>
    private void HookProtocolRow(ProtocolRow row)
    {
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ProtocolRow.Enabled) && row.Enabled)
            {
                foreach (var other in Protocols.Where(r => !ReferenceEquals(r, row)))
                {
                    if (other.Enabled) other.Enabled = false;
                }
                _session.SelectProtocol(row.Key);
                // 换 PLC = 换监视列表：内置行随新 PLC 的 PointMap，自定义项换成该协议自己的桶
                RebuildWatch();
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DevicesSummary)));
            }
        };
    }

    private void SelectProtocol(string key)
    {
        var row = Protocols.FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase));
        if (row is null) { AddLog($"未知协议 {key}"); return; }
        row.Enabled = true;   // HookProtocolRow 会完成互斥 + SelectProtocol
    }

    private void ResetMemory()
    {
        for (var i = 0; i < _session.Memory.WordCount; i++) _session.Memory.Set(i, 0);
        AddLog("统一字镜像已复位（全部清零）");
    }

    private void Refresh()
    {
        // 独立变量监视：从当前 PLC（自己的协议数据池 → 自己的地址空间）回读，不再读旧的全局 D 区镜像
        foreach (var row in Watch)
        {
            ushort value = 0;
            try { value = _session.DeviceRead(null, row.AddressText); }
            catch { /* 设备未就绪时显示 0 */ }
            row.ValueText = $"{value}  (0x{value:X4})";
        }
        _session.RefreshStatus();
        IsRunning = _session.IsRunning;
        var running = _session.Adapters.FirstOrDefault();
        StatusText = IsRunning && running is not null ? $"运行中 · {running.Key} @ :{running.Port}" : "已停止";
        ushort heartbeat = 0;
        try { heartbeat = _session.DeviceRead(null, "HeartbeatFromPlc"); } catch { /* 未就绪 */ }
        var selected = Protocols.FirstOrDefault(r => r.Enabled);
        FooterText = $"HSL 12.9.1 · 单台 PLC：{(selected is null ? "未选协议" : $"{selected.Key} @ :{selected.Port}{(IsRunning ? "（运行中）" : "（未启动）")}")} · 心跳 {heartbeat} · 场景 {SelectedScenario} · 故障 {SelectedFault}";
        Script.RefreshStatus();
        RefreshDevicePoints();
    }

    private void OnLog(string message) => Dispatcher.UIThread.Post(() => AddLog(message));

    private void AddLog(string message)
    {
        Logs.Insert(0, message);
        while (Logs.Count > 400) Logs.RemoveAt(Logs.Count - 1);
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    public void Dispose()
    {
        _timer.Stop();
        Script.Dispose();
        Agent.Dispose();
        _session.Log -= OnLog;
        _session.Dispose();
    }
}
