using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Avalonia.Threading;
using PlcSim.Core;

namespace PlcSim.UI;

public sealed class RuleRow : INotifyPropertyChanged
{
    private bool _enabled;
    private int _triggerCount;
    private string _lastTriggeredText = "-";

    public required string Id { get; init; }
    public required string ConditionText { get; init; }
    public required string ActionText { get; init; }
    public required string MetaText { get; init; }
    public required Action<bool> OnToggle { get; init; }

    public void SetEnabledSilent(bool value)
    {
        if (_enabled == value) return;
        _enabled = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Enabled)));
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Enabled)));
            OnToggle?.Invoke(value);
        }
    }

    public int TriggerCount
    {
        get => _triggerCount;
        set
        {
            if (_triggerCount == value) return;
            _triggerCount = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TriggerCount)));
        }
    }

    public string LastTriggeredText
    {
        get => _lastTriggeredText;
        set
        {
            if (_lastTriggeredText == value) return;
            _lastTriggeredText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LastTriggeredText)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>非阻塞 PLC 地址联动规则视图模型：新增/启停/删除/清空并支持随配置持久化。</summary>
public sealed class RulesViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly SimulatorSession _session;
    private string _watchAddress = "D3010";
    private string _selectedOperator = "==";
    private string _targetValueText = "1";
    private string _writeAddress = "D3001";
    private string _writeValueText = "1";
    private string _delayMsText = "0";
    private bool _oneShot;
    private bool _edgeTriggered = true;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<string>? Log;

    public ObservableCollection<RuleRow> Rows { get; } = new();
    public IReadOnlyList<string> Operators { get; } = new[] { "==", "!=", ">", "<", ">=", "<=", "changed", "rising" };

    public ICommand AddCommand { get; }
    public ICommand RemoveCommand { get; }
    public ICommand ToggleCommand { get; }
    public ICommand ClearCommand { get; }

    public RulesViewModel(SimulatorSession session)
    {
        _session = session;
        _session.Rules.Changed += OnRulesChanged;

        AddCommand = new RelayCommand(_ => AddRule());
        RemoveCommand = new RelayCommand(p =>
        {
            var id = p is RuleRow r ? r.Id : p as string;
            if (!string.IsNullOrWhiteSpace(id)) _session.Rules.Remove(id);
        });
        ToggleCommand = new RelayCommand(p =>
        {
            if (p is RuleRow r) _session.Rules.SetEnabled(r.Id, !r.Enabled);
        });
        ClearCommand = new RelayCommand(_ => _session.Rules.Clear());

        RebuildRows();
    }

    public string WatchAddress { get => _watchAddress; set => Set(ref _watchAddress, value); }
    public string SelectedOperator { get => _selectedOperator; set => Set(ref _selectedOperator, value); }
    public string TargetValueText { get => _targetValueText; set => Set(ref _targetValueText, value); }
    public string WriteAddress { get => _writeAddress; set => Set(ref _writeAddress, value); }
    public string WriteValueText { get => _writeValueText; set => Set(ref _writeValueText, value); }
    public string DelayMsText { get => _delayMsText; set => Set(ref _delayMsText, value); }
    public bool OneShot { get => _oneShot; set => Set(ref _oneShot, value); }
    public bool EdgeTriggered { get => _edgeTriggered; set => Set(ref _edgeTriggered, value); }

    private void AddRule()
    {
        var watch = WatchAddress.Trim();
        var write = WriteAddress.Trim();
        if (watch.Length == 0 || write.Length == 0)
        {
            Log?.Invoke("[rule] 监听地址和写入地址不能为空");
            return;
        }
        if (!ushort.TryParse(TargetValueText.Trim(), out var targetVal))
        {
            Log?.Invoke("[rule] 触发值必须是 0-65535 的整数");
            return;
        }
        if (!ushort.TryParse(WriteValueText.Trim(), out var writeVal))
        {
            Log?.Invoke("[rule] 写入值必须是 0-65535 的整数");
            return;
        }
        var delayMs = int.TryParse(DelayMsText.Trim(), out var d) ? Math.Clamp(d, 0, 60_000) : 0;

        RuleOperator op;
        try { op = PlcRuleEngine.ParseOperator(SelectedOperator); }
        catch (Exception ex) { Log?.Invoke($"[rule] {ex.Message}"); return; }

        var ew = _session.EnableAddress(watch);
        if (!ew.Ok) { Log?.Invoke($"[rule] 监听地址无效：{ew.Message}"); return; }
        var et = _session.EnableAddress(write);
        if (!et.Ok) { Log?.Invoke($"[rule] 写入地址无效：{et.Message}"); return; }

        _session.Rules.Add(watch, op, targetVal, write, writeVal, delayMs, OneShot, EdgeTriggered);
    }

    public void Refresh()
    {
        var all = _session.Rules.All;
        if (all.Count != Rows.Count)
        {
            RebuildRows();
            return;
        }
        foreach (var r in all)
        {
            var row = Rows.FirstOrDefault(x => x.Id == r.Id);
            if (row is null) { RebuildRows(); return; }
            row.TriggerCount = r.TriggerCount;
            row.LastTriggeredText = r.LastTriggeredAt?.ToString("HH:mm:ss.fff") ?? "-";
        }
    }

    private void OnRulesChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) RebuildRows();
        else Dispatcher.UIThread.Post(RebuildRows);
    }

    private void RebuildRows()
    {
        Rows.Clear();
        foreach (var r in _session.Rules.All)
        {
            var id = r.Id;
            var metaParts = new List<string>();
            if (r.DelayMs > 0) metaParts.Add($"延时 {r.DelayMs}ms");
            metaParts.Add(r.OneShot ? "单次" : "持续");
            if (r.Operator is not (RuleOperator.Changed or RuleOperator.Rising))
                metaParts.Add(r.EdgeTriggered ? "边沿" : "电平");

            var row = new RuleRow
            {
                Id = id,
                ConditionText = r.Operator is RuleOperator.Changed or RuleOperator.Rising
                    ? $"{r.WatchAddress} {PlcRuleEngine.FormatOp(r.Operator)}"
                    : $"{r.WatchAddress} {PlcRuleEngine.FormatOp(r.Operator)} {r.TargetValue}",
                ActionText = $"{r.WriteAddress} <- {r.WriteValue}",
                MetaText = string.Join(" · ", metaParts),
                TriggerCount = r.TriggerCount,
                LastTriggeredText = r.LastTriggeredAt?.ToString("HH:mm:ss.fff") ?? "-",
                OnToggle = enabled => _session.Rules.SetEnabled(id, enabled)
            };
            row.SetEnabledSilent(r.Enabled);
            Rows.Add(row);
        }
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    public void Dispose() => _session.Rules.Changed -= OnRulesChanged;
}
