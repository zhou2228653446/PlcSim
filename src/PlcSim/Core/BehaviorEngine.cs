namespace PlcSim.Core;

public enum ScenarioKind { OK, NG, Abnormal, Timeout, StickyNG }

public enum FaultKind { None, HeartbeatStop, FreezeOutput, StickyTrigger }

/// <summary>
/// 与协议无关的业务行为引擎：只操作 PlcMemory 的逻辑字偏移。
/// 复现 HQ-DXX 的 500ms 心跳、触发上升沿、触发后 1s 写产品码、结果码回写。
/// </summary>
public sealed class BehaviorEngine : IDisposable
{
    private readonly PlcMemory _memory;
    private readonly IReadOnlyList<IPlcAdapter> _adapters;
    private readonly BehaviorOptions _options;
    private readonly string _primaryKey;
    private readonly PlcDevice? _device;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private ushort _lastInvTrigger;
    private ushort _lastDimTrigger;
    private DateTime? _pendingAt;
    private int _pendingSlot;
    private int _sequence;
    private ushort _plcHeartbeat;
    private FaultKind _fault;

    public event Action<string>? Log;

    /// <summary>脚本运行时置 true，暂停内置心跳/触发/结果逻辑，避免两边抢写同一地址。</summary>
    public bool Paused { get; set; }

    public ScenarioKind Scenario { get; private set; } = ScenarioKind.OK;
    public FaultKind Fault { get; private set; } = FaultKind.None;

    public BehaviorEngine(PlcMemory memory, IReadOnlyList<IPlcAdapter> adapters, BehaviorOptions options,
                          string primaryKey = "omron-fins-tcp", PlcDevice? device = null)
    {
        _memory = memory;
        _adapters = adapters;
        _options = options;
        _primaryKey = primaryKey;
        _device = device;
        Scenario = ParseScenario(options.Scenario);
        _loop = Task.Run(RunAsync);
    }

    public static ScenarioKind ParseScenario(string name) =>
        Enum.TryParse<ScenarioKind>(name, true, out var value) ? value : ScenarioKind.OK;

    public void SetScenario(ScenarioKind value)
    {
        Scenario = value;
        Emit($"场景切换 -> {value}");
    }

    public void SetFault(FaultKind value)
    {
        Fault = value;
        _fault = value;
        Emit($"故障注入 -> {value}");
    }

    private async Task RunAsync()
    {
        var nextHeartbeat = DateTime.UtcNow;
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                if (!Paused)
                {
                    if (_device is null)
                    {
                        PullFromServers();
                        Step();

                        if (DateTime.UtcNow >= nextHeartbeat)
                        {
                            TickHeartbeat();
                            nextHeartbeat = DateTime.UtcNow.AddMilliseconds(_options.HeartbeatMs);
                        }

                        if (_fault != FaultKind.FreezeOutput) PushChangedPoints();
                    }
                    else
                    {
                        // P2：按设备跑，只回读 / 写本设备的点位与协议数据池，不广播
                        DevicePull();
                        DeviceStep();
                        if (DateTime.UtcNow >= nextHeartbeat)
                        {
                            DeviceTickHeartbeat();
                            nextHeartbeat = DateTime.UtcNow.AddMilliseconds(_options.HeartbeatMs);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Emit($"行为循环异常: {ex.GetType().Name} {ex.Message}");
            }

            try { await Task.Delay(_options.SyncMs, _cts.Token); }
            catch (TaskCanceledException) { break; }
        }
    }

    private void Step()
    {
        var p = _options.Points;
        var inv = _memory.Get(p.TriggerInv);
        var dim = _memory.Get(p.TriggerDim);

        if (inv != 0 && _lastInvTrigger == 0)
        {
            _pendingAt = DateTime.UtcNow.AddMilliseconds(_options.TriggerDelayMs);
            // HQ-DXX 工位号 1-8 -> slot 0-7；完整映射为 (Index-1)*2 + CurrentMachineSlot。
            _pendingSlot = Math.Clamp((int)inv - 1, 0, 7);
            Emit($"耐压触发上升沿 inv={inv} -> slot={_pendingSlot}，{_options.TriggerDelayMs}ms 后写产品码");
        }
        if (dim != 0 && _lastDimTrigger == 0)
        {
            _pendingAt ??= DateTime.UtcNow.AddMilliseconds(_options.TriggerDelayMs);
            Emit($"尺寸触发上升沿 dim={dim}");
        }

        _lastInvTrigger = Fault == FaultKind.StickyTrigger ? inv : inv;
        _lastDimTrigger = dim;

        if (_pendingAt is not null && DateTime.UtcNow >= _pendingAt)
        {
            _pendingAt = null;
            _sequence++;
            var code = $"SN{DateTime.Now:yyyyMMdd}{_sequence:D5}";
            _memory.WriteProductCode(p.ProductCodeInv, _pendingSlot, code);
            _memory.WriteProductCode(p.ProductCodeDim, _pendingSlot, code);
            _memory.WriteProductCode(p.ProductCodeMark, _pendingSlot, code);
            PushProductCodes(false);
            Emit($"写入产品码 {code} @ slot={_pendingSlot}");

            if (Scenario != ScenarioKind.Timeout)
            {
                var result = Scenario switch
                {
                    ScenarioKind.OK => (ushort)1,
                    ScenarioKind.NG => (ushort)2,
                    ScenarioKind.Abnormal => (ushort)3,
                    ScenarioKind.StickyNG => (ushort)2,
                    _ => (ushort)1
                };
                _memory.Set(p.ResultInv, result);
                _memory.Set(p.ResultDim, result);
                _memory.Set(p.HoldInv, 1);
                _memory.Set(p.HoldDim, 1);
                Emit($"结果码 = {result}（{Scenario}）");
            }
        }

        if (Scenario != ScenarioKind.StickyNG && _pendingAt is null && _memory.Get(p.ResultInv) != 0)
        {
            // 上位机回写 INV_PhotoResult 后由上位机清触发；这里不主动抹结果，避免抢写。
        }
    }

    private void TickHeartbeat()
    {
        if (Fault == FaultKind.HeartbeatStop) return;
        _plcHeartbeat++;
        _memory.Set(_options.Points.HeartbeatFromPlc, _plcHeartbeat);
        _memory.Set(_options.Points.HeartbeatFromPlcDim, _plcHeartbeat);
    }

    private int[] WatchedPoints()
    {
        var p = _options.Points;
        return new[]
        {
            p.HeartbeatFromPc, p.HeartbeatFromPlc, p.HeartbeatFromPlcDim,
            p.TriggerInv, p.TriggerDim, p.ResultInv, p.ResultDim,
            p.HoldInv, p.HoldDim
        };
    }

    /// <summary>把上位机写入服务端数据池的关键点位读回统一镜像。</summary>
    private void PullFromServers()
    {
        // 上位机写入只从主协议回读，避免多协议并行时 0 值互相覆盖；PLC 侧输出仍广播给全部协议。
        foreach (var adapter in _adapters.Where(a => a.IsStarted && a.Key == _primaryKey))
        {
            foreach (var point in WatchedPoints())
            {
                var result = adapter.ReadRaw(adapter.NativeWordAddress(point), adapter.LengthForWords(1));
                if (!result.Ok || result.Value is null || result.Value.Length < 2) continue;
                var word = adapter.Order == WordByteOrder.BigEndian
                    ? (ushort)((result.Value[0] << 8) | result.Value[1])
                    : (ushort)((result.Value[1] << 8) | result.Value[0]);
                if (_memory.Get(point) != word && IsPcWrittenPoint(point))
                    _memory.Set(point, word);
            }
        }
    }

    private bool IsPcWrittenPoint(int point)
    {
        var p = _options.Points;
        return point == p.HeartbeatFromPc || point == p.TriggerInv || point == p.TriggerDim;
    }

    /// <summary>把 PLC 侧点位（心跳、结果、保压、产品码）推到每个协议的数据池。</summary>
    private void PushChangedPoints()
    {
        var p = _options.Points;
        foreach (var adapter in _adapters.Where(a => a.IsStarted))
        {
            foreach (var point in WatchedPoints())
            {
                if (IsPcWrittenPoint(point)) continue;
                var bytes = _memory.GetBytes(point, 1, adapter.Order);
                adapter.WriteRaw(adapter.NativeWordAddress(point), bytes);
            }
        }
    }

    /// <summary>手动 set 后立刻全量推送产品码区段，供交互调试。</summary>
    public void PushProductCodes(bool log = true)
    {
        if (_device is not null)
        {
            _device.FlushRange("ProductCodeInv", 25);
            _device.FlushRange("ProductCodeDim", 25);
            _device.FlushRange("ProductCodeMark", 25);
            if (log) Emit("产品码区段已推送到本设备");
            return;
        }
        var p = _options.Points;
        foreach (var adapter in _adapters.Where(a => a.IsStarted))
        {
            foreach (var baseWord in new[] { p.ProductCodeInv, p.ProductCodeDim, p.ProductCodeMark })
            {
                var bytes = _memory.GetBytes(baseWord, 25 * 8, adapter.Order);
                adapter.WriteRaw(adapter.NativeWordAddress(baseWord), bytes);
            }
        }
        if (log) Emit("产品码区段已推送到全部协议");
    }

    // ---- P2：按设备独立运行的行为逻辑 ----

    private static readonly string[] PcPointNames = { "HeartbeatFromPc", "TriggerInv", "TriggerDim" };

    /// <summary>只从本设备的协议数据池回读上位机写入的点位。</summary>
    private void DevicePull()
    {
        foreach (var name in PcPointNames)
            if (_device!.PointMap.ContainsKey(name)) _device.PullFromAdapter(name);
    }

    private void DeviceStep()
    {
        var device = _device!;
        var inv = device.ReadPoint("TriggerInv");
        var dim = device.ReadPoint("TriggerDim");

        if (inv != 0 && _lastInvTrigger == 0)
        {
            _pendingAt = DateTime.UtcNow.AddMilliseconds(_options.TriggerDelayMs);
            _pendingSlot = Math.Clamp((int)inv - 1, 0, 7);
            Emit($"耐压触发上升沿 inv={inv} -> slot={_pendingSlot}，{_options.TriggerDelayMs}ms 后写产品码");
        }
        if (dim != 0 && _lastDimTrigger == 0)
        {
            _pendingAt ??= DateTime.UtcNow.AddMilliseconds(_options.TriggerDelayMs);
            Emit($"尺寸触发上升沿 dim={dim}");
        }

        _lastInvTrigger = inv;
        _lastDimTrigger = dim;

        if (_pendingAt is not null && DateTime.UtcNow >= _pendingAt)
        {
            _pendingAt = null;
            _sequence++;
            var code = $"SN{DateTime.Now:yyyyMMdd}{_sequence:D5}";
            device.WriteProductCode("ProductCodeInv", _pendingSlot, code);
            device.WriteProductCode("ProductCodeDim", _pendingSlot, code);
            device.WriteProductCode("ProductCodeMark", _pendingSlot, code);
            Emit($"写入产品码 {code} @ slot={_pendingSlot}");

            if (Scenario != ScenarioKind.Timeout)
            {
                var result = Scenario switch
                {
                    ScenarioKind.OK => (ushort)1,
                    ScenarioKind.NG => (ushort)2,
                    ScenarioKind.Abnormal => (ushort)3,
                    ScenarioKind.StickyNG => (ushort)2,
                    _ => (ushort)1
                };
                device.WritePoint("ResultInv", result);
                device.WritePoint("ResultDim", result);
                device.WritePoint("HoldInv", 1);
                device.WritePoint("HoldDim", 1);
                Emit($"结果码 = {result}（{Scenario}）");
            }
        }
    }

    private void DeviceTickHeartbeat()
    {
        if (Fault == FaultKind.HeartbeatStop) return;
        _plcHeartbeat++;
        _device!.WritePoint("HeartbeatFromPlc", _plcHeartbeat);
        _device.WritePoint("HeartbeatFromPlcDim", _plcHeartbeat);
    }

    private void Emit(string message) => Log?.Invoke($"[behavior] {message}");

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop.Wait(1500); } catch { /* ignore */ }
        _cts.Dispose();
    }
}
