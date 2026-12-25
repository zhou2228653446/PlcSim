using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Avalonia.Media;
using Avalonia.Threading;
using PlcSim.Core;

namespace PlcSim.UI;

public sealed class AgentEventRow
{
    public required string TimeText { get; init; }
    public required string Tool { get; init; }
    public required string Kind { get; init; }
    public required string Summary { get; init; }
    public required string Address { get; init; }
    public required string Value { get; init; }
    public required string SuccessText { get; init; }
    public required IBrush KindBg { get; init; }
    public required IBrush KindFg { get; init; }
    public required IBrush SuccessBg { get; init; }
    public required IBrush SuccessFg { get; init; }
}

/// <summary>
/// UI 侧实时跟随 agent：每 300ms 轮询 MCP 进程写入的 JSONL 增量，
/// 事件列表 + 最近写入表 + 「跟随」开关。
/// </summary>
public sealed class AgentActivityViewModel : INotifyPropertyChanged, IDisposable
{
    private static readonly IBrush BgRead = new SolidColorBrush(Color.Parse("#EFF6FF"));
    private static readonly IBrush FgRead = new SolidColorBrush(Color.Parse("#1D4ED8"));
    private static readonly IBrush BgWrite = new SolidColorBrush(Color.Parse("#FEF3C7"));
    private static readonly IBrush FgWrite = new SolidColorBrush(Color.Parse("#B45309"));
    private static readonly IBrush BgScript = new SolidColorBrush(Color.Parse("#F3E8FF"));
    private static readonly IBrush FgScript = new SolidColorBrush(Color.Parse("#7E22CE"));
    private static readonly IBrush BgService = new SolidColorBrush(Color.Parse("#DCFCE7"));
    private static readonly IBrush FgService = new SolidColorBrush(Color.Parse("#15803D"));
    private static readonly IBrush BgBusiness = new SolidColorBrush(Color.Parse("#E0F2FE"));
    private static readonly IBrush FgBusiness = new SolidColorBrush(Color.Parse("#0369A1"));
    private static readonly IBrush BgConfig = new SolidColorBrush(Color.Parse("#F1F5F9"));
    private static readonly IBrush FgConfig = new SolidColorBrush(Color.Parse("#475569"));
    private static readonly IBrush BgOk = new SolidColorBrush(Color.Parse("#DCFCE7"));
    private static readonly IBrush FgOk = new SolidColorBrush(Color.Parse("#15803D"));
    private static readonly IBrush BgFail = new SolidColorBrush(Color.Parse("#FEE2E2"));
    private static readonly IBrush FgFail = new SolidColorBrush(Color.Parse("#B91C1C"));

    private readonly DispatcherTimer _timer;
    private long _position;
    private bool _followEnabled = true;
    private string _statusText = "等待 agent 操作";
    private bool _isRecentlyActive;
    private DateTime _lastEventAt = DateTime.MinValue;
    private int _totalEvents;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<string>? Log;

    public ObservableCollection<AgentEventRow> Events { get; } = new();
    public ObservableCollection<AgentEventRow> RecentWrites { get; } = new();
    public ICommand ClearCommand { get; }
    public ICommand ToggleCommand { get; }

    public AgentActivityViewModel()
    {
        foreach (var item in AgentActivityLog.Tail(50)) Add(item, false);
        _position = AgentActivityLog.CurrentLength();
        ClearCommand = new RelayCommand(_ => { Events.Clear(); RecentWrites.Clear(); });
        ToggleCommand = new RelayCommand(_ => FollowEnabled = !FollowEnabled);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _timer.Tick += (_, _) => Poll();
        _timer.Start();
        UpdateStatus();
    }

    public bool FollowEnabled
    {
        get => _followEnabled;
        set
        {
            if (!Set(ref _followEnabled, value)) return;
            if (value) _position = AgentActivityLog.CurrentLength();
            UpdateStatus();
        }
    }

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public bool IsRecentlyActive { get => _isRecentlyActive; private set => Set(ref _isRecentlyActive, value); }
    public string FilePathText => AgentActivityLog.ResolvePath();

    /// <summary>读取增量；也可由无窗口自检直接调用。</summary>
    public void Poll()
    {
        if (!FollowEnabled)
        {
            StatusText = "跟随已关闭（事件仍在记录）";
            IsRecentlyActive = false;
            return;
        }
        var items = AgentActivityLog.ReadFrom(_position, out var end);
        _position = end;
        foreach (var item in items) Add(item, true);
        UpdateStatus();
    }

    private void Add(AgentEvent item, bool notify)
    {
        var (kBg, kFg) = item.Kind switch
        {
            "read" => (BgRead, FgRead),
            "write" => (BgWrite, FgWrite),
            "script" => (BgScript, FgScript),
            "service" => (BgService, FgService),
            "business" => (BgBusiness, FgBusiness),
            _ => (BgConfig, FgConfig)
        };
        var row = new AgentEventRow
        {
            TimeText = item.Time.ToString("HH:mm:ss.fff"),
            Tool = item.Tool,
            Kind = item.Kind,
            Summary = item.Summary,
            Address = item.Address,
            Value = item.Value,
            SuccessText = item.Success ? "OK" : "FAIL",
            KindBg = kBg,
            KindFg = kFg,
            SuccessBg = item.Success ? BgOk : BgFail,
            SuccessFg = item.Success ? FgOk : FgFail
        };
        Events.Insert(0, row);
        while (Events.Count > 200) Events.RemoveAt(Events.Count - 1);

        if (item.Kind == "write" || (item.Kind == "script" && (!string.IsNullOrEmpty(item.Address) || !string.IsNullOrEmpty(item.Value))))
        {
            RecentWrites.Insert(0, row);
            while (RecentWrites.Count > 20) RecentWrites.RemoveAt(RecentWrites.Count - 1);
        }

        _lastEventAt = item.Time;
        _totalEvents++;
        if (notify) Log?.Invoke($"[agent] {item.Tool} · {item.Summary}");
    }

    private void UpdateStatus()
    {
        if (!FollowEnabled)
        {
            StatusText = "跟随已关闭（事件仍在记录）";
            IsRecentlyActive = false;
            return;
        }
        var age = (DateTime.Now - _lastEventAt).TotalSeconds;
        IsRecentlyActive = _totalEvents > 0 && age < 5;
        StatusText = _totalEvents == 0
            ? "等待 agent 操作"
            : IsRecentlyActive
                ? $"agent 活跃 · 累计 {_totalEvents} 次操作"
                : $"最近 {_lastEventAt:HH:mm:ss} · 累计 {_totalEvents} 次操作";
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    public void Dispose() => _timer.Stop();
}
