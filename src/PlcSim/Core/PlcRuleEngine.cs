using System.Collections.Concurrent;

namespace PlcSim.Core;

public enum RuleOperator
{
    Eq,
    Ne,
    Gt,
    Lt,
    Ge,
    Le,
    Changed,
    Rising
}

public sealed class PlcLinkRule
{
    public required string Id { get; init; }
    public bool Enabled { get; set; } = true;
    public required string WatchAddress { get; init; }
    public RuleOperator Operator { get; init; } = RuleOperator.Eq;
    public ushort TargetValue { get; init; }
    public required string WriteAddress { get; init; }
    public ushort WriteValue { get; init; }
    public int DelayMs { get; init; }
    public bool OneShot { get; init; }
    public bool EdgeTriggered { get; init; } = true;
    public int TriggerCount { get; set; }
    public DateTime? LastTriggeredAt { get; set; }
    internal bool WasMatched { get; set; }
    internal ushort? LastSeenValue { get; set; }
}

/// <summary>
/// 非阻塞 PLC 地址联动规则引擎：后台 50ms 轮询监听地址条件，
/// 满足条件时自动向目标地址写值，不阻塞 MCP 且不暂停 BehaviorEngine 心跳。
/// </summary>
public sealed class PlcRuleEngine : IDisposable
{
    private readonly SimulatorSession _session;
    private readonly ConcurrentDictionary<string, PlcLinkRule> _rules = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private int _seq;
    private int _disposed;

    public event Action<string>? Log;
    public event Action? Changed;

    public PlcRuleEngine(SimulatorSession session)
    {
        _session = session;
        _loop = Task.Run(RunAsync);
    }

    public IReadOnlyList<PlcLinkRule> All => _rules.Values.OrderBy(r => r.Id, StringComparer.OrdinalIgnoreCase).ToList();

    public PlcLinkRule Add(
        string watchAddress,
        RuleOperator op,
        ushort targetValue,
        string writeAddress,
        ushort writeValue,
        int delayMs = 0,
        bool oneShot = false,
        bool edgeTriggered = true,
        string? id = null)
    {
        var ruleId = string.IsNullOrWhiteSpace(id) ? $"R{Interlocked.Increment(ref _seq)}" : id.Trim();
        var rule = new PlcLinkRule
        {
            Id = ruleId,
            WatchAddress = watchAddress.Trim(),
            Operator = op,
            TargetValue = targetValue,
            WriteAddress = writeAddress.Trim(),
            WriteValue = writeValue,
            DelayMs = Math.Clamp(delayMs, 0, 60_000),
            OneShot = oneShot,
            EdgeTriggered = edgeTriggered
        };
        _rules[ruleId] = rule;
        Emit($"添加联动规则 {ruleId}：当 {rule.WatchAddress} {FormatOp(op)} {targetValue} -> 写入 {rule.WriteAddress} = {writeValue}" +
             (rule.DelayMs > 0 ? $"（延时 {rule.DelayMs}ms）" : "") + (oneShot ? " [单次]" : ""));
        Changed?.Invoke();
        return rule;
    }

    public bool SetEnabled(string id, bool enabled)
    {
        if (!_rules.TryGetValue(id, out var rule)) return false;
        rule.Enabled = enabled;
        Emit($"联动规则 {id} -> {(enabled ? "已启用" : "已禁用")}");
        Changed?.Invoke();
        return true;
    }

    public bool Remove(string id)
    {
        var removed = _rules.TryRemove(id, out _);
        if (removed)
        {
            Emit($"已删除联动规则 {id}");
            Changed?.Invoke();
        }
        return removed;
    }

    public int Clear()
    {
        var count = _rules.Count;
        _rules.Clear();
        if (count > 0)
        {
            Emit($"已清空全部联动规则（{count} 条）");
            Changed?.Invoke();
        }
        return count;
    }

    public void LoadConfigs(IEnumerable<PlcRuleConfig>? configs)
    {
        _rules.Clear();
        if (configs is not null)
        {
            foreach (var cfg in configs)
            {
                if (string.IsNullOrWhiteSpace(cfg.WatchAddress) || string.IsNullOrWhiteSpace(cfg.WriteAddress)) continue;
                RuleOperator op;
                try { op = ParseOperator(cfg.Operator); }
                catch { op = RuleOperator.Eq; }
                var id = string.IsNullOrWhiteSpace(cfg.Id) ? $"R{Interlocked.Increment(ref _seq)}" : cfg.Id.Trim();
                if (id.StartsWith('R') && int.TryParse(id[1..], out var num) && num > _seq)
                    Interlocked.Exchange(ref _seq, num);
                _rules[id] = new PlcLinkRule
                {
                    Id = id,
                    Enabled = cfg.Enabled,
                    WatchAddress = cfg.WatchAddress.Trim(),
                    Operator = op,
                    TargetValue = cfg.TargetValue,
                    WriteAddress = cfg.WriteAddress.Trim(),
                    WriteValue = cfg.WriteValue,
                    DelayMs = Math.Clamp(cfg.DelayMs, 0, 60_000),
                    OneShot = cfg.OneShot,
                    EdgeTriggered = cfg.EdgeTriggered
                };
            }
        }
        Changed?.Invoke();
    }

    public List<PlcRuleConfig> ExportConfigs() => All.Select(r => new PlcRuleConfig
    {
        Id = r.Id,
        Enabled = r.Enabled,
        WatchAddress = r.WatchAddress,
        Operator = FormatOp(r.Operator),
        TargetValue = r.TargetValue,
        WriteAddress = r.WriteAddress,
        WriteValue = r.WriteValue,
        DelayMs = r.DelayMs,
        OneShot = r.OneShot,
        EdgeTriggered = r.EdgeTriggered
    }).ToList();

    public static RuleOperator ParseOperator(string text) => text.Trim().ToLowerInvariant() switch
    {
        "==" or "=" or "eq" => RuleOperator.Eq,
        "!=" or "<>" or "ne" => RuleOperator.Ne,
        ">" or "gt" => RuleOperator.Gt,
        "<" or "lt" => RuleOperator.Lt,
        ">=" or "ge" => RuleOperator.Ge,
        "<=" or "le" => RuleOperator.Le,
        "changed" or "change" => RuleOperator.Changed,
        "rising" or "edge" => RuleOperator.Rising,
        _ => throw new ArgumentException($"不支持的比较符：{text}（支持 == != > < >= <= changed rising）")
    };

    public static string FormatOp(RuleOperator op) => op switch
    {
        RuleOperator.Eq => "==",
        RuleOperator.Ne => "!=",
        RuleOperator.Gt => ">",
        RuleOperator.Lt => "<",
        RuleOperator.Ge => ">=",
        RuleOperator.Le => "<=",
        RuleOperator.Changed => "changed",
        RuleOperator.Rising => "rising",
        _ => "=="
    };

    private async Task RunAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                if (_session.IsRunning && !_rules.IsEmpty)
                {
                    foreach (var rule in _rules.Values)
                    {
                        if (!rule.Enabled) continue;
                        EvaluateRule(rule);
                    }
                }
            }
            catch (Exception ex)
            {
                Emit($"规则轮询异常: {ex.Message}");
            }

            try { await Task.Delay(50, _cts.Token); }
            catch (TaskCanceledException) { break; }
        }
    }

    private void EvaluateRule(PlcLinkRule rule)
    {
        ushort current;
        try { current = _session.DeviceRead(null, rule.WatchAddress); }
        catch { return; }

        var matched = rule.Operator switch
        {
            RuleOperator.Eq => current == rule.TargetValue,
            RuleOperator.Ne => current != rule.TargetValue,
            RuleOperator.Gt => current > rule.TargetValue,
            RuleOperator.Lt => current < rule.TargetValue,
            RuleOperator.Ge => current >= rule.TargetValue,
            RuleOperator.Le => current <= rule.TargetValue,
            RuleOperator.Changed => rule.LastSeenValue.HasValue && current != rule.LastSeenValue.Value,
            RuleOperator.Rising => rule.LastSeenValue.HasValue && rule.LastSeenValue.Value == 0 && current != 0,
            _ => false
        };

        rule.LastSeenValue = current;

        bool shouldFire;
        if (rule.Operator is RuleOperator.Changed or RuleOperator.Rising)
        {
            shouldFire = matched;
        }
        else
        {
            shouldFire = rule.EdgeTriggered ? (matched && !rule.WasMatched) : matched;
        }
        rule.WasMatched = matched;

        if (!shouldFire) return;

        rule.TriggerCount++;
        rule.LastTriggeredAt = DateTime.Now;
        if (rule.OneShot) rule.Enabled = false;
        Changed?.Invoke();

        if (rule.DelayMs > 0)
        {
            var delay = rule.DelayMs;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delay, _cts.Token);
                    ApplyWrite(rule, current);
                }
                catch (OperationCanceledException) { }
            });
        }
        else
        {
            ApplyWrite(rule, current);
        }
    }

    private void ApplyWrite(PlcLinkRule rule, ushort observed)
    {
        try
        {
            _session.DeviceWrite(null, rule.WriteAddress, rule.WriteValue);
            Emit($"触发 {rule.Id}：{rule.WatchAddress}={observed} -> 写入 {rule.WriteAddress} <- {rule.WriteValue} (0x{rule.WriteValue:X4})");
        }
        catch (Exception ex)
        {
            Emit($"规则 {rule.Id} 写入失败：{ex.Message}");
        }
    }

    private void Emit(string message) => Log?.Invoke($"{DateTime.Now:HH:mm:ss.fff} [rule] {message}");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        try { _loop.Wait(1000); } catch { /* ignore */ }
        _cts.Dispose();
    }
}
