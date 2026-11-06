using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Avalonia.Threading;
using PlcSim.Core;

namespace PlcSim.UI;

public sealed class RelayCommand(Action<object?> execute) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => execute(parameter);
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly SimulatorSession _session;
    private readonly DispatcherTimer _timer;
    private string _statusText = "未启动";
    private string _footerText = "";
    private string _selectedScenario = "OK";
    private string _selectedFault = "None";
    private bool _isRunning;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<ProtocolRow> Protocols { get; } = new();
    public ObservableCollection<WatchRow> Watch { get; } = new();
    public ObservableCollection<string> Logs { get; } = new();
    public ObservableCollection<string> Scenarios { get; } = new(Enum.GetNames<ScenarioKind>());
    public ObservableCollection<string> Faults { get; } = new(Enum.GetNames<FaultKind>());

    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand SelectAllCommand { get; }
    public ICommand SelectNoneCommand { get; }
    public ICommand SelectDefaultCommand { get; }
    public ICommand TriggerCommand { get; }
    public ICommand PushCodeCommand { get; }
    public ICommand ClearLogCommand { get; }
    public ICommand ResetCommand { get; }

    public MainViewModel()
    {
        _session = new SimulatorSession(SimulatorSession.LoadConfig());
        _session.Log += OnLog;

        foreach (var row in _session.Rows) Protocols.Add(row);
        BuildWatch();

        StartCommand = new RelayCommand(_ => Start());
        StopCommand = new RelayCommand(_ => Stop());
        SelectAllCommand = new RelayCommand(_ => SetAll(true));
        SelectNoneCommand = new RelayCommand(_ => SetAll(false));
        SelectDefaultCommand = new RelayCommand(_ => SelectDefault());
        TriggerCommand = new RelayCommand(_ => _session.ManualTrigger(1));
        PushCodeCommand = new RelayCommand(_ => _session.PushProductCodes());
        ClearLogCommand = new RelayCommand(_ => Logs.Clear());
        ResetCommand = new RelayCommand(_ => ResetMemory());

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        AddLog("就绪：勾选协议后点「启动」。上位机把 PLC IP 改为 127.0.0.1 即可接入。");
        Refresh();
    }

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public string FooterText { get => _footerText; private set => Set(ref _footerText, value); }
    public bool IsRunning { get => _isRunning; private set => Set(ref _isRunning, value); }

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

    private void Start()
    {
        var result = _session.Start();
        AddLog(result.Ok ? result.Message : $"启动失败：{result.Message}");
        Refresh();
    }

    private void Stop()
    {
        _session.Stop();
        Refresh();
    }

    private void SetAll(bool enabled)
    {
        foreach (var row in Protocols) row.Enabled = enabled;
    }

    private void SelectDefault()
    {
        foreach (var row in Protocols)
            row.Enabled = row.Key is "omron-fins-tcp" or "modbus-tcp" or "siemens-s7" or "melsec-mc";
    }

    private void ResetMemory()
    {
        for (var i = 0; i < _session.Memory.WordCount; i++) _session.Memory.Set(i, 0);
        AddLog("统一字镜像已复位（全部清零）");
    }

    private void BuildWatch()
    {
        var p = _session.Config.Behavior.Points;
        Add("上位机心跳", p.HeartbeatFromPc, "上位机→PLC，500ms");
        Add("PLC 心跳(耐压)", p.HeartbeatFromPlc, "PLC→上位机，500ms");
        Add("PLC 心跳(尺寸)", p.HeartbeatFromPlcDim, "PLC→上位机，500ms");
        Add("耐压触发", p.TriggerInv, "上位机→PLC，上升沿");
        Add("尺寸触发", p.TriggerDim, "上位机→PLC，上升沿");
        Add("耐压结果", p.ResultInv, "1=OK 2=NG 3=异常");
        Add("尺寸结果", p.ResultDim, "1=OK 2=NG 3=异常");
        Add("保压(耐压)", p.HoldInv, "PLC 侧");
        Add("保压(尺寸)", p.HoldDim, "PLC 侧");
        Add("产品码 INV", p.ProductCodeInv, "STRING[49] 字内小端 CDAB");
        Add("产品码 DIM", p.ProductCodeDim, "STRING[49] 字内小端 CDAB");
        Add("产品码 Mark", p.ProductCodeMark, "STRING[49] 字内小端 CDAB");

        void Add(string name, int offset, string note) =>
            Watch.Add(new WatchRow { Name = name, Offset = offset, Note = note });
    }

    private void Refresh()
    {
        foreach (var row in Watch)
        {
            var value = _session.GetWord(row.Offset);
            row.ValueText = $"{value}  (0x{value:X4})";
        }
        _session.RefreshStatus();
        IsRunning = _session.IsRunning;
        StatusText = IsRunning ? $"运行中 · {_session.Adapters.Count} 个协议" : "已停止";
        var heartbeat = _session.GetWord(_session.Config.Behavior.Points.HeartbeatFromPlc);
        var enabled = Protocols.Count(r => r.Enabled);
        FooterText = $"HSL 12.9.1 · 协议 {Protocols.Count} 个 / 已勾选 {enabled} / 运行中 {_session.Adapters.Count} · 心跳 {heartbeat} · 场景 {SelectedScenario} · 故障 {SelectedFault} · 主协议 {_session.Config.Primary}";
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
        _session.Log -= OnLog;
        _session.Dispose();
    }
}
