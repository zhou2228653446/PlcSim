using HslCommunication;
using HslCommunication.ModBus;
using HslCommunication.Profinet.Melsec;
using HslCommunication.Profinet.Omron;
using HslCommunication.Profinet.Siemens;
using PlcSim.Core;

namespace PlcSim.Adapters;

/// <summary>欧姆龙 FINS/TCP（NX502 / CJ / CP，默认 9600）。HQ-DXX 主用。</summary>
public sealed class OmronFinsTcpAdapter(AdapterOptions options)
    : AdapterBase(new OmronFinsServer(), options)
{
    public override PlcProtocol Protocol => PlcProtocol.OmronFinsTcp;
    public override string Key => "omron-fins-tcp";
    public override string DisplayName => "欧姆龙 FINS/TCP";
    public override WordByteOrder Order => WordByteOrder.BigEndian;
    public override ReadLengthUnit LengthUnit => ReadLengthUnit.Word;
    public override string AddressExample => "D3000";
    public override SimResult<byte[]> ReadRaw(string address, ushort length) =>
        HslConvert.Bytes(((OmronFinsServer)Server).Read(address, length));
    public override SimResult WriteRaw(string address, byte[] data) =>
        HslConvert.Plain(((OmronFinsServer)Server).Write(address, data));
}

/// <summary>Modbus TCP（汇川 H5U / 台达 / 通用从站，默认 502）。</summary>
public sealed class ModbusTcpAdapter(AdapterOptions options)
    : AdapterBase(new ModbusTcpServer(), options)
{
    public override PlcProtocol Protocol => PlcProtocol.ModbusTcp;
    public override string Key => "modbus-tcp";
    public override string DisplayName => "Modbus TCP";
    public override WordByteOrder Order => WordByteOrder.BigEndian;
    public override string AddressExample => "3000";
    public override SimResult<byte[]> ReadRaw(string address, ushort length) =>
        HslConvert.Bytes(((ModbusTcpServer)Server).Read(address, length));
    public override SimResult WriteRaw(string address, byte[] data) =>
        HslConvert.Plain(((ModbusTcpServer)Server).Write(address, data));
}

/// <summary>西门子 S7（模拟 S7-1200，默认 102）。地址按字节寻址，一字 = 2 字节。</summary>
public sealed class SiemensS7Adapter(AdapterOptions options)
    : AdapterBase(new SiemensS7Server(), options)
{
    private readonly HashSet<int> _addedDbs = new() { 1, 2, 3, 4, 5 };

    public override PlcProtocol Protocol => PlcProtocol.SiemensS7;
    public override string Key => "siemens-s7";
    public override string DisplayName => "西门子 S7 (S7-1200 虚拟)";
    public override WordByteOrder Order => WordByteOrder.BigEndian;
    public override ReadLengthUnit LengthUnit => ReadLengthUnit.Byte;
    public override string AddressExample => "DB1.DBW0";

    public override void EnsureArea(string areaOrAddress, int byteLength = 4096)
    {
        var match = System.Text.RegularExpressions.Regex.Match(areaOrAddress ?? "", @"^DB(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var db) || db <= 0) return;
        if (!_addedDbs.Add(db)) return;
        try
        {
            ((SiemensS7Server)Server).AddDbBlock(db, Math.Max(byteLength, 4096));
            Emit($"已启用 S7 数据块 DB{db} ({Math.Max(byteLength, 4096)} 字节)");
        }
        catch { /* 已存在或不支持时忽略 */ }
    }

    public override SimResult<byte[]> ReadRaw(string address, ushort length) =>
        HslConvert.Bytes(((SiemensS7Server)Server).Read(address, length));
    public override SimResult WriteRaw(string address, byte[] data) =>
        HslConvert.Plain(((SiemensS7Server)Server).Write(address, data));
}

/// <summary>三菱 MC Qna-3E（Q / iQ-R / FX5U，默认 6000）。</summary>
public sealed class MelsecMcAdapter(AdapterOptions options)
    : AdapterBase(new MelsecMcServer(), options)
{
    public override PlcProtocol Protocol => PlcProtocol.MelsecMcQna3E;
    public override string Key => "melsec-mc";
    public override string DisplayName => "三菱 MC Qna-3E";
    public override WordByteOrder Order => WordByteOrder.LittleEndian;
    public override string AddressExample => "D3000";
    public override SimResult<byte[]> ReadRaw(string address, ushort length) =>
        HslConvert.Bytes(((MelsecMcServer)Server).Read(address, length));
    public override SimResult WriteRaw(string address, byte[] data) =>
        HslConvert.Plain(((MelsecMcServer)Server).Write(address, data));
}

public static class AdapterFactory
{
    public static readonly IReadOnlyList<(string Key, string Name, int DefaultPort, string Address)> Catalog = new[]
    {
        ("omron-fins-tcp", "欧姆龙 FINS/TCP", 9600, "D3000"),
        ("modbus-tcp", "Modbus TCP", 502, "3000"),
        ("siemens-s7", "西门子 S7-1200 虚拟", 102, "DB1.DBW0"),
        ("melsec-mc", "三菱 MC Qna-3E", 6000, "D3000")
    };

    private static readonly Lazy<IReadOnlyList<ProtocolDefinition>> AllCache = new(BuildAll);

    /// <summary>4 个强类型适配器 + HSL 程序集里自动发现的全部虚拟设备服务端。</summary>
    public static IReadOnlyList<ProtocolDefinition> All => AllCache.Value;

    public static ProtocolDefinition? FindDefinition(string key) =>
        All.FirstOrDefault(d => string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<ProtocolDefinition> BuildAll()
    {
        var list = new List<ProtocolDefinition>
        {
            new() { Key = "omron-fins-tcp", Name = "欧姆龙 FINS/TCP", Category = "PLC", ServerType = typeof(OmronFinsServer), ClientType = typeof(OmronFinsNet), DefaultPort = 9600, NativeAddress = o => $"D{o}", AddressExample = "D3000", Order = WordByteOrder.BigEndian, LengthUnit = ReadLengthUnit.Word },
            new() { Key = "modbus-tcp", Name = "Modbus TCP", Category = "PLC", ServerType = typeof(ModbusTcpServer), ClientType = typeof(ModbusTcpNet), DefaultPort = 502, NativeAddress = o => $"{o}", AddressExample = "3000", Order = WordByteOrder.BigEndian, LengthUnit = ReadLengthUnit.Word },
            new() { Key = "siemens-s7", Name = "西门子 S7-1200 虚拟", Category = "PLC", ServerType = typeof(SiemensS7Server), ClientType = typeof(SiemensS7Net), DefaultPort = 102, NativeAddress = o => $"DB1.DBW{o * 2}", AddressExample = "DB1.DBW0", Order = WordByteOrder.BigEndian, LengthUnit = ReadLengthUnit.Byte },
            new() { Key = "melsec-mc", Name = "三菱 MC Qna-3E", Category = "PLC", ServerType = typeof(MelsecMcServer), ClientType = typeof(MelsecMcNet), DefaultPort = 6000, NativeAddress = o => $"D{o}", AddressExample = "D3000", Order = WordByteOrder.LittleEndian, LengthUnit = ReadLengthUnit.Word }
        };
        list.AddRange(ProtocolCatalog.All);
        // 把默认的地址生成函数反推成可编辑的模板字符串（D{0} / DB1.DBW{0}×2 / A9:{0} / {0}）。
        foreach (var definition in list) definition.DeriveFromNative();
        return list;
    }

    /// <summary>按 key 创建适配器，并应用注册表默认模板 + 配置里的可编辑模板覆盖。</summary>
    public static IPlcAdapter Create(string key, AdapterOptions options)
    {
        IPlcAdapter adapter = key switch
        {
            "omron-fins-tcp" => new OmronFinsTcpAdapter(options),
            "modbus-tcp" => new ModbusTcpAdapter(options),
            "siemens-s7" => new SiemensS7Adapter(options),
            "melsec-mc" => new MelsecMcAdapter(options),
            _ => new GenericAdapter(ProtocolCatalog.Find(key)
                 ?? throw new NotSupportedException($"未注册的协议适配器: {key}，用 --list 查看全部可用 key"), options)
        };

        var definition = FindDefinition(key);
        if (definition is not null)
        {
            adapter.AddressTemplate = definition.AddressTemplate;
            adapter.AddressScale = definition.AddressScale;
        }
        if (!string.IsNullOrWhiteSpace(options.AddressTemplate))
            adapter.AddressTemplate = options.AddressTemplate;
        if (options.AddressScale.HasValue && options.AddressScale.Value > 0)
            adapter.AddressScale = options.AddressScale.Value;
        return adapter;
    }

    public static object CreateLoopbackClient(PlcProtocol protocol, int port) => protocol switch
    {
        PlcProtocol.OmronFinsTcp => new OmronFinsNet("127.0.0.1", port),
        PlcProtocol.ModbusTcp => new ModbusTcpNet("127.0.0.1", port),
        PlcProtocol.SiemensS7 => new SiemensS7Net(SiemensPLCS.S1200, "127.0.0.1") { Port = port },
        PlcProtocol.MelsecMcQna3E => new MelsecMcNet("127.0.0.1", port),
        _ => throw new NotSupportedException(protocol.ToString())
    };
}
