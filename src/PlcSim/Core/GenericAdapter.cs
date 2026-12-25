using System.Reflection;
using HslCommunication;
using HslCommunication.Core.Device;

namespace PlcSim.Core;

/// <summary>
/// 通用适配器：对任意 HSL 虚拟设备服务端用反射调用其数据池 Read/Write，
/// 因此新增协议只需被 ProtocolCatalog 发现，无需再写一个适配器类。
/// </summary>
public sealed class GenericAdapter : AdapterBase
{
    private readonly ProtocolDefinition _definition;
    private readonly MethodInfo _read;
    private readonly MethodInfo _write;

    public GenericAdapter(ProtocolDefinition definition, AdapterOptions options)
        : base((DeviceServer)ProtocolCatalog.CreateWithDefaultCtor(definition.ServerType), options)
    {
        _definition = definition;
        AddressTemplate = definition.AddressTemplate;
        AddressScale = definition.AddressScale;
        _read = FindMethod(definition.ServerType, "Read", typeof(string), typeof(ushort));
        _write = FindMethod(definition.ServerType, "Write", typeof(string), typeof(byte[]));
    }

    private static MethodInfo FindMethod(Type type, string name, params Type[] parameters) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .First(m => m.Name == name
                && m.GetParameters().Length == parameters.Length
                && m.GetParameters().Select(p => p.ParameterType).SequenceEqual(parameters));

    public ProtocolDefinition Definition => _definition;
    public override PlcProtocol Protocol => PlcProtocol.Extended;
    public override string Key => _definition.Key;
    public override string DisplayName => $"{_definition.Name} [{_definition.Category}]";
    public override WordByteOrder Order => _definition.Order;
    public override ReadLengthUnit LengthUnit => _definition.LengthUnit;
    public override string AddressExample => _definition.AddressExample;

    public override SimResult<byte[]> ReadRaw(string address, ushort length)
    {
        try
        {
            var result = (OperateResult<byte[]>)_read.Invoke(Server, new object[] { address, length })!;
            return HslConvert.Bytes(result);
        }
        catch (Exception ex) { return SimResult<byte[]>.Fail($"{ex.GetType().Name}: {ex.Message}"); }
    }

    public override SimResult WriteRaw(string address, byte[] data)
    {
        try
        {
            var result = (OperateResult)_write.Invoke(Server, new object[] { address, data })!;
            return HslConvert.Plain(result);
        }
        catch (Exception ex) { return SimResult.Fail($"{ex.GetType().Name}: {ex.Message}"); }
    }
}
