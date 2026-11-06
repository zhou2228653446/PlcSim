using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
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
}

/// <summary>
/// UI 侧实时跟随 agent：每 300ms 轮询 MCP 进程写入的 JSONL 增量，
/// 事件列表 + 最近写入表 + 「跟随」开关。对应参考项目网页版的「MCP 跟随」状态栏。
/// </summary>
public sealed class AgentActivityViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly DispatcherTimer _timer;
    private long _position;
    private bool _followEnabled = true;
    private string _statusText = "等待 agent 操作";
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
            if (value) _position = AgentActivityLog.CurrentLength();  // 重新开启时从当前位置续读
            UpdateStatus();
        }
    }

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public string FilePathText => AgentActivityLog.ResolvePath();

    /// <summary>读取增量；也可由无窗口自检直接调用。</summary>
    public void Poll()
    {
        if (!FollowEnabled) { StatusText = "跟随已关闭（事件仍在记录）"; return; }
        var items = AgentActivityLog.ReadFrom(_position, out var end);
        _position = end;
        foreach (var item in items) Add(item, true);
        UpdateStatus();
    }

    private void Add(AgentEvent item, bool notify)
    {
        var row = new AgentEventRow
        {
            TimeText = item.Time.ToString("HH:mm:ss.fff"),
            Tool = item.Tool,
            Kind = item.Kind,
            Summary = item.Summary,
            Address = item.Address,
            Value = item.Value,
            SuccessText = item.Success ? "OK" : "FAIL"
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
        if (!FollowEnabled) { StatusText = "跟随已关闭（事件仍在记录）"; return; }
        var age = (DateTime.Now - _lastEventAt).TotalSeconds;
        StatusText = _totalEvents == 0
            ? "等待 agent 操作"
            : age < 5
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
