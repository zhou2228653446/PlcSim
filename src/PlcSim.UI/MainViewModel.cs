using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Input;
using Avalonia.Media;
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

public sealed record AreaChip(string Name, string CapacityText);

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private static readonly IBrush BrushRunBg = new SolidColorBrush(Color.Parse("#DCFCE7"));
    private static readonly IBrush BrushRunFg = new SolidColorBrush(Color.Parse("#15803D"));
    private static readonly IBrush BrushRunDot = new SolidColorBrush(Color.Parse("#16A34A"));
    private static readonly IBrush BrushStopBg = new SolidColorBrush(Color.Parse("#F1F5F9"));
    private static readonly IBrush BrushStopFg = new SolidColorBrush(Color.Parse("#475569"));
    private static readonly IBrush BrushStopDot = new SolidColorBrush(Color.Parse("#94A3B8"));
    private static readonly IBrush BrushPulseOn = new SolidColorBrush(Color.Parse("#22C55E"));
    private static readonly IBrush BrushPulseOff = new SolidColorBrush(Color.Parse("#CBD5E1"));
    private static readonly IBrush BrushOkBg = new SolidColorBrush(Color.Parse("#DCFCE7"));
    private static readonly IBrush BrushOkFg = new SolidColorBrush(Color.Parse("#15803D"));
    private static readonly IBrush BrushNgBg = new SolidColorBrush(Color.Parse("#FEE2E2"));
    private static readonly IBrush BrushNgFg = new SolidColorBrush(Color.Parse("#B91C1C"));
    private static readonly IBrush BrushWarnBg = new SolidColorBrush(Color.Parse("#FEF3C7"));
    private static readonly IBrush BrushWarnFg = new SolidColorBrush(Color.Parse("#B45309"));
    private static readonly IBrush BrushMutedBg = new SolidColorBrush(Color.Parse("#F1F5F9"));
    private static readonly IBrush BrushMutedFg = new SolidColorBrush(Color.Parse("#64748B"));

    private readonly SimulatorSession _session;
    private readonly DispatcherTimer _timer;
    public ScriptViewModel Script { get; }
    public AgentActivityViewModel Agent { get; }
    public CommServiceViewModel Comm { get; }
    public RulesViewModel Rules { get; }

    private string _statusText = "未启动";
    private string _footerText = "";
    private string _bindIpText = "0.0.0.0";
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

    private string _protocolSearchText = "";
    private string _selectedProtocolCategory = "全部";
    private string _templateSearchText = "";
    private string _selectedLogCategory = "全部";

    private ushort _lastHeartbeat;
    private bool _pulseState;
    private string _kpiHeartbeatText = "0";
    private string _kpiHeartbeatSubtext = "等待心跳";
    private IBrush _heartbeatDotBrush = BrushPulseOff;
    private string _kpiTriggerText = "0";
    private string _kpiHoldText = "保压 0";
    private string _kpiResultText = "0 · 待测";
    private string _kpiResultSubtext = "场景 OK";
    private IBrush _kpiResultBg = BrushMutedBg;
    private IBrush _kpiResultFg = BrushMutedFg;
    private string _kpiProductCodeText = "（空）";
    private string _kpiProductCodeHex = "0x0000";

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
    public ObservableCollection<ProtocolRow> FilteredProtocols { get; } = new();
    public ObservableCollection<WatchRow> Watch { get; } = new();
    public ObservableCollection<TemplateRow> Templates { get; } = new();
    public ObservableCollection<TemplateRow> FilteredTemplates { get; } = new();
    public ObservableCollection<PointEditRow> PointRows { get; } = new();
    public ObservableCollection<DevicePointRow> DevicePoints { get; } = new();
    public ObservableCollection<AreaChip> DeviceAreaChips { get; } = new();
    public ObservableCollection<string> Logs { get; } = new();
    public ObservableCollection<string> FilteredLogs { get; } = new();

    public ObservableCollection<string> ProtocolCategories { get; } = new() { "全部", "PLC", "仪表/规约", "机器人", "其他" };
    public ObservableCollection<string> LogCategories { get; } = new() { "全部", "业务", "规则", "通信", "脚本", "Agent", "系统" };
    public ObservableCollection<string> Scenarios { get; } = new(Enum.GetNames<ScenarioKind>());
    public ObservableCollection<string> Faults { get; } = new(Enum.GetNames<FaultKind>());

    public string DevicesSummary => _session.Device is { } d
        ? $"当前 1 台 PLC · 协议 {d.ProtocolKey} · 字节序 {d.Space.Order} · 点位 {d.Points.Count} 个"
        : "当前 PLC：兼容模式（全局 D 区）";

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
    public ICommand WatchIncrementCommand { get; }
    public ICommand WatchZeroCommand { get; }
    public ICommand ClearProtocolSearchCommand { get; }

    public MainViewModel()
    {
        _session = new SimulatorSession(SimulatorSession.LoadConfig());
        _session.Log += OnLog;
        Script = new ScriptViewModel(_session);
        Script.Log += AddLog;
        Agent = new AgentActivityViewModel();
        Agent.Log += AddLog;
        Comm = new CommServiceViewModel(_session);
        Comm.Log += AddLog;
        Rules = new RulesViewModel(_session);
        Rules.Log += AddLog;

        foreach (var row in _session.Rows) Protocols.Add(row);
        _bindIpText = _session.Config.Device?.BindIp ?? "0.0.0.0";
        var current = _session.Device?.ProtocolKey ?? _session.Config.Primary;
        foreach (var row in Protocols) row.Enabled = string.Equals(row.Key, current, StringComparison.OrdinalIgnoreCase);
        foreach (var row in Protocols) HookProtocolRow(row);
        ApplyProtocolFilter();

        BuildTemplates();
        ApplyTemplateFilter();
        BuildPointRows();
        RebuildWatch();
        RebuildDevicePoints();

        StartCommand = new RelayCommand(_ => Start());
        StopCommand = new RelayCommand(_ => Stop());
        SelectProtocolCommand = new RelayCommand(key => { if (key is string k) SelectProtocol(k); });
        TriggerCommand = new RelayCommand(_ => _session.ManualTrigger(1));
        PushCodeCommand = new RelayCommand(_ => _session.PushProductCodes());
        ClearLogCommand = new RelayCommand(_ => { Logs.Clear(); ApplyLogFilter(); });
        ResetCommand = new RelayCommand(_ => ResetMemory());
        SaveConfigCommand = new RelayCommand(_ => SaveConfig());
        ApplyTemplatesCommand = new RelayCommand(_ => ApplyTemplates());
        WriteWordCommand = new RelayCommand(_ => WriteWord());
        ReadWordCommand = new RelayCommand(_ => ReadWord());
        AddPointCommand = new RelayCommand(_ => AddPoint());
        RemovePointCommand = new RelayCommand(p => { if (p is PointEditRow row && row.IsCustom) PointRows.Remove(row); });
        AddWatchCommand = new RelayCommand(_ => AddWatch());
        RemoveWatchCommand = new RelayCommand(p => RemoveWatch(p));
        WatchIncrementCommand = new RelayCommand(p => QuickAdjustWatch(p, 1));
        WatchZeroCommand = new RelayCommand(p => QuickSetZeroWatch(p));
        ClearProtocolSearchCommand = new RelayCommand(_ => { ProtocolSearchText = ""; SelectedProtocolCategory = "全部"; });

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        AddLog($"配置文件：{SimulatorSession.ResolveConfigPath()}");
        AddLog("就绪：支持左侧搜索切换 PLC 协议、实时 KPI 遥测、变量监视快捷改值与脚本调试。");
        Refresh();
    }

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public string FooterText { get => _footerText; private set => Set(ref _footerText, value); }
    public string BindIpText
    {
        get => _bindIpText;
        set
        {
            if (!Set(ref _bindIpText, value)) return;
            if (_session.Config.Device is not null && !string.IsNullOrWhiteSpace(value))
                _session.Config.Device.BindIp = value.Trim();
        }
    }
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (!Set(ref _isRunning, value)) return;
            OnPropertyChanged(nameof(StatusBg));
            OnPropertyChanged(nameof(StatusFg));
            OnPropertyChanged(nameof(StatusDotBrush));
        }
    }

    public IBrush StatusBg => IsRunning ? BrushRunBg : BrushStopBg;
    public IBrush StatusFg => IsRunning ? BrushRunFg : BrushStopFg;
    public IBrush StatusDotBrush => IsRunning ? BrushRunDot : BrushStopDot;

    public string ActiveProtocolLabel => CurrentProtocolKey;
    public string ActivePortLabel => $":{Protocols.FirstOrDefault(r => r.Enabled)?.Port ?? _session.Config.Device?.Port ?? 0}";
    public bool HasFault => !string.Equals(SelectedFault, "None", StringComparison.OrdinalIgnoreCase);
    public string FaultBadgeText => $"故障注入: {SelectedFault}";

    public string KpiHeartbeatText { get => _kpiHeartbeatText; private set => Set(ref _kpiHeartbeatText, value); }
    public string KpiHeartbeatSubtext { get => _kpiHeartbeatSubtext; private set => Set(ref _kpiHeartbeatSubtext, value); }
    public IBrush HeartbeatDotBrush { get => _heartbeatDotBrush; private set => Set(ref _heartbeatDotBrush, value); }
    public string KpiTriggerText { get => _kpiTriggerText; private set => Set(ref _kpiTriggerText, value); }
    public string KpiHoldText { get => _kpiHoldText; private set => Set(ref _kpiHoldText, value); }
    public string KpiResultText { get => _kpiResultText; private set => Set(ref _kpiResultText, value); }
    public string KpiResultSubtext { get => _kpiResultSubtext; private set => Set(ref _kpiResultSubtext, value); }
    public IBrush KpiResultBg { get => _kpiResultBg; private set => Set(ref _kpiResultBg, value); }
    public IBrush KpiResultFg { get => _kpiResultFg; private set => Set(ref _kpiResultFg, value); }
    public string KpiProductCodeText { get => _kpiProductCodeText; private set => Set(ref _kpiProductCodeText, value); }
    public string KpiProductCodeHex { get => _kpiProductCodeHex; private set => Set(ref _kpiProductCodeHex, value); }

    public string ConfigPathText => SimulatorSession.ResolveConfigPath();
    public SimConfig Config => _session.Config;
    public string LogCountText => $"{FilteredLogs.Count}/{Logs.Count} 条";

    public string ProtocolSearchText
    {
        get => _protocolSearchText;
        set { if (Set(ref _protocolSearchText, value)) ApplyProtocolFilter(); }
    }

    public string SelectedProtocolCategory
    {
        get => _selectedProtocolCategory;
        set { if (Set(ref _selectedProtocolCategory, value)) ApplyProtocolFilter(); }
    }

    public string TemplateSearchText
    {
        get => _templateSearchText;
        set { if (Set(ref _templateSearchText, value)) ApplyTemplateFilter(); }
    }

    public string SelectedLogCategory
    {
        get => _selectedLogCategory;
        set { if (Set(ref _selectedLogCategory, value)) ApplyLogFilter(); }
    }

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
            KpiResultSubtext = $"场景 {value}";
        }
    }

    public string SelectedFault
    {
        get => _selectedFault;
        set
        {
            if (!Set(ref _selectedFault, value)) return;
            if (Enum.TryParse<FaultKind>(value, true, out var kind)) _session.SetFault(kind);
            OnPropertyChanged(nameof(HasFault));
            OnPropertyChanged(nameof(FaultBadgeText));
        }
    }

    private void ApplyProtocolFilter()
    {
        FilteredProtocols.Clear();
        var query = ProtocolSearchText.Trim();
        var category = SelectedProtocolCategory;
        foreach (var row in Protocols)
        {
            if (category != "全部")
            {
                var catMatch = category == "其他"
                    ? row.Category.StartsWith("其他", StringComparison.OrdinalIgnoreCase)
                    : string.Equals(row.Category, category, StringComparison.OrdinalIgnoreCase);
                if (!catMatch) continue;
            }
            if (query.Length > 0
                && !row.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !row.Key.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            FilteredProtocols.Add(row);
        }
    }

    private void ApplyTemplateFilter()
    {
        FilteredTemplates.Clear();
        var query = TemplateSearchText.Trim();
        foreach (var row in Templates)
        {
            if (query.Length > 0
                && !row.Key.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !row.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !row.Template.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            FilteredTemplates.Add(row);
        }
    }

    private void ApplyLogFilter()
    {
        FilteredLogs.Clear();
        foreach (var line in Logs)
        {
            if (MatchesLogCategory(line, SelectedLogCategory))
                FilteredLogs.Add(line);
        }
        OnPropertyChanged(nameof(LogCountText));
    }

    private static bool MatchesLogCategory(string line, string category) => category switch
    {
        "业务" => line.Contains("[behavior]") || line.Contains("手动触发") || line.Contains("产品码"),
        "规则" => line.Contains("[rule]"),
        "通信" => line.Contains("[comm:"),
        "脚本" => line.Contains("[script]") || line.Contains("脚本"),
        "Agent" => line.Contains("[agent]"),
        "系统" => !line.Contains("[behavior]") && !line.Contains("[rule]") && !line.Contains("[comm:")
                  && !line.Contains("[script]") && !line.Contains("[agent]"),
        _ => true
    };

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
    }

    /// <summary>当前选中的协议 key（= 当前模拟的这台 PLC）。</summary>
    public string CurrentProtocolKey =>
        Protocols.FirstOrDefault(r => r.Enabled)?.Key
        ?? _session.Device?.ProtocolKey
        ?? _session.Config.Primary;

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
        OnPropertyChanged(nameof(WatchHeader));
    }

    public string WatchHeader =>
        $"当前 PLC（{CurrentProtocolKey}）实时监视 · 300ms 自动回读，支持行内快捷置零 / +1";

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

    private void QuickAdjustWatch(object? item, int delta)
    {
        if (item is not WatchRow row) return;
        try
        {
            var current = _session.DeviceRead(null, row.AddressText);
            var next = (ushort)Math.Clamp(current + delta, 0, 65535);
            _session.DeviceWrite(null, row.AddressText, next);
            row.ValueText = $"{next}  (0x{next:X4})";
            AddLog($"快捷改值 {row.Name} ({row.AddressText}) <- {next}");
        }
        catch (Exception ex) { AddLog($"快捷改值失败：{ex.Message}"); }
    }

    private void QuickSetZeroWatch(object? item)
    {
        if (item is not WatchRow row) return;
        try
        {
            _session.DeviceWrite(null, row.AddressText, 0);
            row.ValueText = "0  (0x0000)";
            AddLog($"快捷清零 {row.Name} ({row.AddressText}) <- 0");
        }
        catch (Exception ex) { AddLog($"快捷清零失败：{ex.Message}"); }
    }

    private void RebuildDevicePoints()
    {
        DevicePoints.Clear();
        DeviceAreaChips.Clear();
        var device = _session.Device;
        if (device is null) return;
        foreach (var (area, capacity) in device.Space.AreaSizes)
            DeviceAreaChips.Add(new AreaChip(area, $"{capacity} 字"));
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
        OnPropertyChanged(nameof(DevicesSummary));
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

        _session.Config.WatchItemsByProtocol[CurrentProtocolKey] =
            Watch.Where(r => r.IsCustom).Select(r => r.AddressText).ToList();

        _session.Config.AddressTemplates.Clear();
        foreach (var t in Templates)
            _session.Config.AddressTemplates[t.Key] = new AddressTemplateConfig { Template = t.Template, Scale = t.Scale };
        if (_session.Config.Device is not null)
        {
            var activeRow = Protocols.FirstOrDefault(r => r.Enabled);
            if (activeRow is { Port: > 0 }) _session.Config.Device.Port = activeRow.Port;
        }
        Comm.SyncToConfig();
        _session.Config.Rules = _session.Rules.ExportConfigs();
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
        var addr = ManualOffsetText.Trim();
        if (addr.Length == 0) { AddLog("请输入地址或点位名（示例 TriggerInv / D3010 / 3010）"); return; }
        if (!ushort.TryParse(ManualValueText, out var value)) { AddLog("值必须是 0-65535 的整数"); return; }
        try
        {
            if (_session.Device is not null) _session.DeviceWrite(null, addr, value);
            if (TryParseOffset(addr, out var offset)) _session.SetWord(offset, value);
            AddLog($"手动写入 {addr} <- {value} (0x{value:X4})");
            ReadWord();
        }
        catch (Exception ex) { AddLog($"手动写入失败：{ex.Message}"); }
    }

    private void ReadWord()
    {
        var addr = ManualOffsetText.Trim();
        if (addr.Length == 0) { ManualReadText = "地址无效"; return; }
        try
        {
            var value = _session.Device is not null
                ? _session.DeviceRead(null, addr)
                : (TryParseOffset(addr, out var offset) ? _session.GetWord(offset) : throw new FormatException("地址无效"));
            ManualReadText = $"{addr} = {value} (0x{value:X4})";
        }
        catch (Exception ex) { ManualReadText = $"读取失败: {ex.Message}"; }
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
                RebuildWatch();
                RebuildDevicePoints();
                OnPropertyChanged(nameof(ActiveProtocolLabel));
                OnPropertyChanged(nameof(ActivePortLabel));
            }
            else if (e.PropertyName is nameof(ProtocolRow.Port) && row.Enabled)
            {
                if (_session.Config.Device is not null && row.Port > 0)
                    _session.Config.Device.Port = row.Port;
                OnPropertyChanged(nameof(ActivePortLabel));
            }
        };
    }

    private void SelectProtocol(string key)
    {
        var row = Protocols.FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase));
        if (row is null) { AddLog($"未知协议 {key}"); return; }
        row.Enabled = true;
    }

    private void ResetMemory()
    {
        _session.ResetMemory();
        Refresh();
    }

    private void Refresh()
    {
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
        ushort trigger = 0;
        ushort hold = 0;
        ushort result = 0;
        try { heartbeat = _session.DeviceRead(null, "HeartbeatFromPlc"); } catch { }
        try { trigger = _session.DeviceRead(null, "TriggerInv"); } catch { }
        try { hold = _session.DeviceRead(null, "HoldInv"); } catch { }
        try { result = _session.DeviceRead(null, "ResultInv"); } catch { }

        UpdateKpis(heartbeat, trigger, hold, result);

        var selected = Protocols.FirstOrDefault(r => r.Enabled);
        FooterText = $"HSL 12.9.1 · 单台 PLC：{(selected is null ? "未选协议" : $"{selected.Key} @ :{selected.Port}{(IsRunning ? "（运行中）" : "（未启动）")}")} · 心跳 {heartbeat} · 场景 {SelectedScenario} · 故障 {SelectedFault}";
        Script.RefreshStatus();
        RefreshDevicePoints();
        Rules.Refresh();
    }

    private void UpdateKpis(ushort heartbeat, ushort trigger, ushort hold, ushort result)
    {
        if (heartbeat != _lastHeartbeat)
        {
            _lastHeartbeat = heartbeat;
            _pulseState = !_pulseState;
            HeartbeatDotBrush = _pulseState ? BrushPulseOn : BrushRunDot;
        }
        else if (!IsRunning || SelectedFault == "HeartbeatStop")
        {
            HeartbeatDotBrush = BrushPulseOff;
        }
        KpiHeartbeatText = heartbeat.ToString();
        KpiHeartbeatSubtext = SelectedFault == "HeartbeatStop"
            ? "已注入停跳故障"
            : (IsRunning ? "500ms 周期自增" : "服务未启动");

        KpiTriggerText = trigger.ToString();
        KpiHoldText = $"保压位 {hold}";

        (KpiResultText, KpiResultBg, KpiResultFg) = result switch
        {
            1 => ("1 · OK", BrushOkBg, BrushOkFg),
            2 => ("2 · NG", BrushNgBg, BrushNgFg),
            3 => ("3 · 异常", BrushWarnBg, BrushWarnFg),
            _ => ($"{result} · 待测", BrushMutedBg, BrushMutedFg)
        };
        KpiResultSubtext = $"当前场景 {SelectedScenario}";

        var (codeText, firstHex) = ReadProductCodePreview();
        KpiProductCodeText = codeText;
        KpiProductCodeHex = firstHex;
    }

    private (string Text, string Hex) ReadProductCodePreview()
    {
        var device = _session.Device;
        if (device is null || !device.PointMap.TryGetValue("ProductCodeInv", out var addr))
            return ("（未配置）", "0x0000");
        var firstWord = device.Space.ReadWord(addr.Area, addr.Offset);
        if (firstWord == 0) return ("（空）", "0x0000");

        var bytes = new byte[50];
        for (var i = 0; i < 25; i++)
        {
            var word = device.Space.ReadWord(addr.Area, addr.Offset + i);
            bytes[i * 2] = (byte)(word >> 8);
            bytes[i * 2 + 1] = (byte)(word & 0xFF);
        }
        var decoded = Encoding.Unicode.GetString(bytes).TrimEnd('\0');
        if (string.IsNullOrWhiteSpace(decoded)) decoded = "(非文本)";
        return (decoded, $"0x{firstWord:X4}");
    }

    private void OnLog(string message) => Dispatcher.UIThread.Post(() => AddLog(message));

    private void AddLog(string message)
    {
        Logs.Insert(0, message);
        while (Logs.Count > 400) Logs.RemoveAt(Logs.Count - 1);
        if (MatchesLogCategory(message, SelectedLogCategory))
        {
            FilteredLogs.Insert(0, message);
            while (FilteredLogs.Count > 400) FilteredLogs.RemoveAt(FilteredLogs.Count - 1);
        }
        OnPropertyChanged(nameof(LogCountText));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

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
        Comm.Dispose();
        Rules.Dispose();
        _session.Log -= OnLog;
        _session.Dispose();
    }
}
