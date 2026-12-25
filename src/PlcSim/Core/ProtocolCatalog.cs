using System.Reflection;
using System.Text.RegularExpressions;
using HslCommunication;
using HslCommunication.Core.Device;
using PlcSim.Core;

namespace PlcSim.Core;

/// <summary>一条 HSL 虚拟设备服务端的完整描述，由程序集自动发现生成。</summary>
public sealed class ProtocolDefinition
{
    public required string Key { get; init; }
    public required string Name { get; init; }
    public required string Category { get; init; }
    public required Type ServerType { get; init; }
    public Type? ClientType { get; init; }
    public required int DefaultPort { get; init; }
    public required Func<int, string> NativeAddress { get; init; }
    public required string AddressExample { get; init; }
    public required WordByteOrder Order { get; init; }
    public required ReadLengthUnit LengthUnit { get; init; }
    public string Note { get; init; } = "";

    public bool HasClient => ClientType is not null;

    /// <summary>可编辑的原生地址模板，占位符 {0} = 逻辑字偏移 × AddressScale。</summary>
    public string AddressTemplate { get; set; } = "D{0}";
    public int AddressScale { get; set; } = 1;

    public string FormatAddress(int wordOffset) => string.Format(AddressTemplate, wordOffset * AddressScale);

    /// <summary>从默认地址生成函数反推模板：D100→D{0}、DB1.DBW200→DB1.DBW{0}(×2)、100→{0}。</summary>
    public void DeriveFromNative()
    {
        try
        {
            var sample = NativeAddress(100);
            var match = System.Text.RegularExpressions.Regex.Match(sample, @"\d+$");
            if (!match.Success) return;
            var numeric = int.Parse(match.Value);
            if (numeric == 0 || numeric % 100 != 0) return;
            AddressScale = numeric / 100;
            AddressTemplate = sample[..match.Index] + "{0}";
        }
        catch { /* 保留默认模板 */ }
    }

    /// <summary>按协议构造 loopback 客户端；构造不成功返回 null。</summary>
    public object? CreateClient(int port)
    {
        if (ClientType is null) return null;
        // 按构造参数类型自动填值：IP 字符串、端口、站号、PLC 型号枚举、默认参数。
        foreach (var ctor in ClientType.GetConstructors().OrderBy(c => c.GetParameters().Length))
        {
            var ps = ctor.GetParameters();
            if (ps.Length == 0) continue;
            var args = new object[ps.Length];
            var matched = true;
            for (var i = 0; i < ps.Length; i++)
            {
                var p = ps[i];
                var t = p.ParameterType;
                if (t == typeof(string)) args[i] = "127.0.0.1";
                else if (t == typeof(int)) args[i] = port;
                else if (t == typeof(byte) || t == typeof(short)) args[i] = Convert.ChangeType(1, t);
                else if (t.IsEnum) args[i] = Enum.GetValues(t).GetValue(0)!;
                else if (p.HasDefaultValue) args[i] = p.DefaultValue!;
                else { matched = false; break; }
            }
            if (!matched) continue;
            try
            {
                var client = ctor.Invoke(args);
                if (client is null) continue;
                TrySetPort(client, port);
                return client;
            }
            catch { /* 换下一个构造函数 */ }
        }
        return null;
    }

    private static void TrySetPort(object client, int port)
    {
        var prop = client.GetType().GetProperty("Port");
        if (prop is not null && prop.CanWrite && prop.PropertyType == typeof(int))
            prop.SetValue(client, port);
    }
}

/// <summary>
/// 运行时扫描 HslCommunication 程序集，把全部具备数据池 Read/Write 的 DeviceServer 子类
/// 自动纳入注册表。HSL 升级后新增的虚拟设备无需改代码即可被识别。
/// </summary>
public static class ProtocolCatalog
{
    private static readonly Lazy<IReadOnlyList<ProtocolDefinition>> Cache = new(Discover);

    public static IReadOnlyList<ProtocolDefinition> All => Cache.Value;

    public static ProtocolDefinition? Find(string key) =>
        All.FirstOrDefault(d => string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase));

    // 已经用强类型适配器实现并验证过的 4 个，自动发现时跳过，避免重复注册。
    private static readonly HashSet<string> Excluded = new()
    {
        "OmronFinsServer", "ModbusTcpServer", "SiemensS7Server", "MelsecMcServer",
        "DeviceServer", "DebugRemoteServer"
    };

    private static readonly Dictionary<string, (int Port, Func<int, string> Address, string Example, WordByteOrder Order, ReadLengthUnit Unit)> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["OmronFinsUdpServer"] = (9600, o => $"D{o}", "D100", WordByteOrder.BigEndian, ReadLengthUnit.Word),
        ["OmronCipServer"] = (44818, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["OmronHostLinkServer"] = (9600, o => $"D{o}", "D100", WordByteOrder.BigEndian, ReadLengthUnit.Word),
        ["OmronHostLinkCModeServer"] = (9600, o => $"D{o}", "D100", WordByteOrder.BigEndian, ReadLengthUnit.Word),
        ["AllenBradleyServer"] = (44818, o => $"N{o}", "N100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["AllenBradleyPcccServer"] = (44818, o => $"N{o}", "N100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["SiemensFetchWriteServer"] = (102, o => $"DB1.DBW{o * 2}", "DB1.DBW200", WordByteOrder.BigEndian, ReadLengthUnit.Byte),
        ["SiemensPPIServer"] = (9600, o => $"V{o}", "V100", WordByteOrder.BigEndian, ReadLengthUnit.Byte),
        ["MelsecA1EServer"] = (2000, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["MelsecA3CServer"] = (2000, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["MelsecFxLinksServer"] = (2000, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["MelsecFxSerialServer"] = (2000, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["GeSRTPServer"] = (18245, o => $"R{o}", "R100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["LSisServer"] = (2000, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["KeyenceNanoServer"] = (8501, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["PanasonicMewtocolServer"] = (10000, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["FatekProgramServer"] = (500, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["VigorServer"] = (5000, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["XinJEServer"] = (502, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["YokogawaLinkServer"] = (5000, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["MemobusTcpServer"] = (502, o => $"{o}", "100", WordByteOrder.BigEndian, ReadLengthUnit.Word),
        ["BeckhoffAdsServer"] = (48898, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["CimonServer"] = (5000, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["FujiSPBServer"] = (5000, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["FujiSPHServer"] = (5000, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["FujiCommandSettingTypeServer"] = (5000, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["DigitronCPLServer"] = (5000, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["ReaderServer"] = (20029, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["ToyoPucServer"] = (5000, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["DLT645Server"] = (2000, o => $"{o}", "100", WordByteOrder.LittleEndian, ReadLengthUnit.Byte),
        ["DLT645With1997Server"] = (2000, o => $"{o}", "100", WordByteOrder.LittleEndian, ReadLengthUnit.Byte),
        ["DLT698Server"] = (2000, o => $"{o}", "100", WordByteOrder.LittleEndian, ReadLengthUnit.Byte),
        ["IEC104Server"] = (2404, o => $"{o}", "100", WordByteOrder.LittleEndian, ReadLengthUnit.Byte),
        ["TemperatureControllerServer"] = (5000, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word),
        ["FanucRobotServer"] = (2000, o => $"D{o}", "D100", WordByteOrder.LittleEndian, ReadLengthUnit.Word)
    };

    // 由 --selftest-all 实测得到的可用地址语法，覆盖默认地址翻译。
    private static readonly Dictionary<string, (Func<int, string> Address, string Example)> AddressOverrides = new()
    {
        ["allen-bradley-pccc"] = (o => $"A9:{o}", "A9:100"),
        ["beckhoff-ads"] = (o => $"M{o}", "M100"),
        ["siemens-fetch-write"] = (o => $"M{o}", "M100"),
        ["reader"] = (o => $"{o}", "100")
    };

    private static IReadOnlyList<ProtocolDefinition> Discover()
    {
        var assembly = typeof(DeviceServer).Assembly;
        var types = assembly.GetTypes()
            .Where(t => t.IsPublic && !t.IsAbstract && !t.IsGenericType
                        && typeof(DeviceServer).IsAssignableFrom(t)
                        && HasZeroOrDefaultCtor(t))
            .Where(HasDataPoolReadWrite)
            .Where(t => !Excluded.Contains(t.Name))
            .OrderBy(t => t.FullName)
            .ToList();

        var result = new List<ProtocolDefinition>(types.Count);
        for (var i = 0; i < types.Count; i++)
        {
            var type = types[i];
            Known.TryGetValue(type.Name, out var known);
            var fallbackPort = 20000 + i;
            var key = ToKey(type.Name);
            AddressOverrides.TryGetValue(key, out var addressOverride);
            var definition = new ProtocolDefinition
            {
                Key = key,
                Name = type.Name.Replace("Server", ""),
                Category = CategoryOf(type),
                ServerType = type,
                ClientType = FindClientType(type, assembly),
                DefaultPort = known.Port != 0 ? known.Port : fallbackPort,
                NativeAddress = addressOverride.Address ?? known.Address ?? (o => $"D{o}"),
                AddressExample = addressOverride.Example ?? known.Example ?? "D100",
                Order = known.Order,
                LengthUnit = known.Unit,
                Note = known.Address is null ? "地址语法未内置，默认 D 区，按现场协议调整" : ""
            };
            result.Add(definition);
        }
        return result;
    }

    private static bool HasZeroOrDefaultCtor(Type type) =>
        type.GetConstructors().Any(c => c.GetParameters().All(p => p.HasDefaultValue));

    internal static object CreateWithDefaultCtor(Type type)
    {
        var ctor = type.GetConstructors()
            .Where(c => c.GetParameters().All(p => p.HasDefaultValue))
            .OrderBy(c => c.GetParameters().Length)
            .First();
        var args = ctor.GetParameters().Select(p => p.DefaultValue).ToArray();
        return ctor.Invoke(args);
    }

    private static bool HasDataPoolReadWrite(Type type)
    {
        var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance);
        var hasRead = methods.Any(m => m.Name == "Read"
            && m.GetParameters().Length == 2
            && m.GetParameters()[0].ParameterType == typeof(string)
            && m.GetParameters()[1].ParameterType == typeof(ushort)
            && m.ReturnType.IsGenericType
            && m.ReturnType.GetGenericTypeDefinition() == typeof(OperateResult<>));
        var hasWrite = methods.Any(m => m.Name == "Write"
            && m.GetParameters().Length == 2
            && m.GetParameters()[0].ParameterType == typeof(string)
            && m.GetParameters()[1].ParameterType == typeof(byte[])
            && m.ReturnType == typeof(OperateResult));
        return hasRead && hasWrite;
    }

    private static Type? FindClientType(Type serverType, Assembly assembly)
    {
        var stem = serverType.Name.EndsWith("Server")
            ? serverType.Name[..^"Server".Length]
            : serverType.Name;
        var candidates = new[] { stem + "Net", stem, stem + "TcpNet", stem + "Tcp", stem + "Udp" };
        foreach (var name in candidates)
        {
            var found = assembly.GetTypes().FirstOrDefault(t =>
                t.IsPublic && !t.IsAbstract && t.Name == name && HasClientApi(t));
            if (found is not null) return found;
        }
        return null;
    }

    private static bool HasClientApi(Type type) =>
        type.GetMethods().Any(m => m.Name == "ReadInt16"
            && m.GetParameters().Length == 1
            && m.GetParameters()[0].ParameterType == typeof(string));

    private static string CategoryOf(Type type)
    {
        var ns = type.Namespace ?? "";
        if (ns.Contains(".Instrument.")) return "仪表/规约";
        if (ns.Contains(".Robot.")) return "机器人";
        if (ns.Contains(".Profinet.")) return "PLC";
        return "其他虚拟设备";
    }

    private static string ToKey(string typeName)
    {
        var stem = typeName.EndsWith("Server") ? typeName[..^"Server".Length] : typeName;
        // 在「小写/数字 → 大写」以及「大写 → 大写+小写」边界分词，保留 DLT645 / SPB 这类缩写。
        return Regex.Replace(stem, @"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", "-")
            .ToLowerInvariant().Trim('-');
    }
}
