using HslCommunication;

namespace PlcSim.Core;

public enum PlcProtocol
{
    OmronFinsTcp,
    ModbusTcp,
    SiemensS7,
    MelsecMcQna3E,

    /// <summary>由 ProtocolCatalog 自动发现的 HSL 虚拟设备服务端。</summary>
    Extended = 100
}

public enum WordByteOrder
{
    BigEndian,
    LittleEndian
}

/// <summary>各虚拟服务端 Read(address, length) 的 length 单位不同，实测：FINS/Modbus/MC=字，S7=字节。</summary>
public enum ReadLengthUnit
{
    Word,
    Byte
}

public readonly record struct SimResult(bool Ok, string Message)
{
    public static SimResult Success(string message = "") => new(true, message);
    public static SimResult Fail(string message) => new(false, message);
}

public readonly record struct SimResult<T>(bool Ok, string Message, T? Value)
{
    public static SimResult<T> Success(T value) => new(true, "", value);
    public static SimResult<T> Fail(string message) => new(false, message, default);
}

public sealed class AdapterOptions
{
    public bool Enabled { get; set; } = true;
    public int Port { get; set; }
    public string? BindIp { get; set; }
    public int WordCount { get; set; } = 6000;

    /// <summary>可编辑的原生地址模板，占位符 {0} = 逻辑字偏移 × Scale。</summary>
    public string? AddressTemplate { get; set; }
    public int? AddressScale { get; set; }
}

/// <summary>协议原生地址模板配置，例如 D{0} / DB1.DBW{0}(Scale=2) / A9:{0} / {0}。</summary>
public sealed class AddressTemplateConfig
{
    public string Template { get; set; } = "D{0}";
    public int Scale { get; set; } = 1;
}

/// <summary>一台虚拟 PLC 的完整配置：协议、区容量、原生地址模板、按设备的点位映射。</summary>
public sealed class DeviceConfig
{
    public string Protocol { get; set; } = "";
    public string BindIp { get; set; } = "0.0.0.0";
    public int Port { get; set; }
    public Dictionary<string, int> Areas { get; set; } = new();
    public string DefaultArea { get; set; } = "DM";
    public string AddressTemplate { get; set; } = "D{0}";
    public int AddressScale { get; set; } = 1;
    public WordByteOrder Order { get; set; } = WordByteOrder.BigEndian;
    public Dictionary<string, string> PointMap { get; set; } = new();
}

/// <summary>用户自定义的监视点位（不参与行为引擎，只读展示）。</summary>
public sealed class CustomPointConfig
{
    public string Name { get; set; } = "";
    public int Offset { get; set; }
    public string Note { get; set; } = "";
}

public sealed class BehaviorPoints
{
    public int HeartbeatFromPc { get; set; } = 3000;
    public int HeartbeatFromPlc { get; set; } = 3021;
    public int HeartbeatFromPlcDim { get; set; } = 4013;
    public int TriggerInv { get; set; } = 3010;
    public int TriggerDim { get; set; } = 4006;
    public int ResultInv { get; set; } = 3001;
    public int ResultDim { get; set; } = 4001;
    public int HoldInv { get; set; } = 3020;
    public int HoldDim { get; set; } = 4012;
    public int ProductCodeInv { get; set; } = 3065;
    public int ProductCodeDim { get; set; } = 4057;
    public int ProductCodeMark { get; set; } = 5009;
}

public sealed class BehaviorOptions
{
    public int HeartbeatMs { get; set; } = 500;
    public int TriggerDelayMs { get; set; } = 1000;
    public int SyncMs { get; set; } = 100;
    public string Scenario { get; set; } = "OK";
    public BehaviorPoints Points { get; set; } = new();
}

public sealed class SimConfig
{
    /// <summary>唯一的上位机写入来源，避免多协议并行时互相覆盖；输出仍广播到全部协议。</summary>
    public string Primary { get; set; } = "omron-fins-tcp";
    public Dictionary<string, AdapterOptions> Protocols { get; set; } = new();
    public Dictionary<string, AddressTemplateConfig> AddressTemplates { get; set; } = new();
    public List<CustomPointConfig> CustomPoints { get; set; } = new();

    /// <summary>
    /// 当前唯一一台虚拟 PLC。切换品牌时替换这一段的 Protocol / Areas / PointMap，
    /// 不是同时开多台。不配置时退化为旧的全局 D 区兼容模式。
    /// </summary>
    public DeviceConfig? Device { get; set; }

    /// <summary>
    /// 按协议（= 按当前模拟的 PLC）各自独立保存的变量监视自定义项，键为协议 key。
    /// 切换协议单选时监视列表整体切换：内置行随该 PLC 的 PointMap，自定义项互不串台。
    /// </summary>
    public Dictionary<string, List<string>> WatchItemsByProtocol { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>自由协议与 HSL 通信服务持久化配置。</summary>
    public CommStartOptions Comm { get; set; } = new();

    /// <summary>非阻塞 PLC 地址联动规则持久化配置。</summary>
    public List<PlcRuleConfig> Rules { get; set; } = new();

    public BehaviorOptions Behavior { get; set; } = new();
}

/// <summary>可序列化的 PLC 地址联动规则配置。</summary>
public sealed class PlcRuleConfig
{
    public string Id { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string WatchAddress { get; set; } = "";
    public string Operator { get; set; } = "==";
    public ushort TargetValue { get; set; }
    public string WriteAddress { get; set; } = "";
    public ushort WriteValue { get; set; }
    public int DelayMs { get; set; }
    public bool OneShot { get; set; }
    public bool EdgeTriggered { get; set; } = true;
}

public static class HslConvert
{
    public static SimResult<byte[]> Bytes(OperateResult<byte[]> result) =>
        result.IsSuccess ? SimResult<byte[]>.Success(result.Content) : SimResult<byte[]>.Fail(result.Message);

    public static SimResult<T> Value<T>(OperateResult<T> result) =>
        result.IsSuccess ? SimResult<T>.Success(result.Content) : SimResult<T>.Fail(result.Message);

    public static SimResult Plain(OperateResult result) =>
        result.IsSuccess ? SimResult.Success() : SimResult.Fail(result.Message);
}
