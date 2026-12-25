using HslCommunication.Core.Device;

namespace PlcSim.Core;

/// <summary>
/// 协议适配器契约。新增一种 PLC 只需实现本接口并在 AdapterFactory 注册，
/// 行为引擎、内存镜像、场景、UI 全部不用改。
/// </summary>
public interface IPlcAdapter : IDisposable
{
    PlcProtocol Protocol { get; }
    string Key { get; }
    string DisplayName { get; }
    string BindIp { get; }
    int Port { get; }
    int WordCount { get; }
    bool IsStarted { get; }
    WordByteOrder Order { get; }
    ReadLengthUnit LengthUnit { get; }
    string AddressExample { get; }

    /// <summary>可编辑的原生地址模板，{0} = 逻辑字偏移 × AddressScale。</summary>
    string AddressTemplate { get; set; }
    int AddressScale { get; set; }

    /// <summary>把统一逻辑字偏移翻译成本协议的原生地址。</summary>
    string NativeWordAddress(int wordOffset);

    /// <summary>把「要读多少字」换算成本协议 Read 的 length 实参。</summary>
    ushort LengthForWords(int wordCount);

    SimResult Start();
    void Stop();

    /// <summary>确保底层服务端支持指定的区或原生地址（例如 S7 按需添加 DB 块）。</summary>
    void EnsureArea(string areaOrAddress, int byteLength = 4096);

    /// <summary>读虚拟服务端数据池原始字节。</summary>
    SimResult<byte[]> ReadRaw(string address, ushort length);

    /// <summary>写虚拟服务端数据池原始字节。</summary>
    SimResult WriteRaw(string address, byte[] data);

    /// <summary>读虚拟服务端位地址。</summary>
    SimResult<bool> ReadBool(string address);

    /// <summary>写虚拟服务端位地址。</summary>
    SimResult WriteBool(string address, bool value);

    event Action<string>? Log;
}

public abstract class AdapterBase : IPlcAdapter
{
    protected readonly DeviceServer Server;
    protected readonly AdapterOptions Options;

    public event Action<string>? Log;

    protected AdapterBase(DeviceServer server, AdapterOptions options)
    {
        Server = server;
        Options = options;
    }

    public abstract PlcProtocol Protocol { get; }
    public abstract string Key { get; }
    public abstract string DisplayName { get; }
    public abstract WordByteOrder Order { get; }
    public virtual ReadLengthUnit LengthUnit => ReadLengthUnit.Word;
    public abstract string AddressExample { get; }
    public string AddressTemplate { get; set; } = "D{0}";
    public int AddressScale { get; set; } = 1;
    public virtual string NativeWordAddress(int wordOffset) =>
        string.Format(AddressTemplate, wordOffset * AddressScale);
    public abstract SimResult<byte[]> ReadRaw(string address, ushort length);
    public abstract SimResult WriteRaw(string address, byte[] data);
    public virtual SimResult<bool> ReadBool(string address) => HslConvert.Value(Server.ReadBool(address));
    public virtual SimResult WriteBool(string address, bool value) => HslConvert.Plain(Server.Write(address, value));

    public ushort LengthForWords(int wordCount) =>
        (ushort)(LengthUnit == ReadLengthUnit.Byte ? wordCount * 2 : wordCount);

    public string BindIp => string.IsNullOrWhiteSpace(Options.BindIp) ? "0.0.0.0" : Options.BindIp.Trim();
    public int Port => Options.Port;
    public int WordCount => Options.WordCount;
    public bool IsStarted => Server.IsStarted;

    public virtual void EnsureArea(string areaOrAddress, int byteLength = 4096) { }

    public virtual SimResult Start()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(Options.BindIp)
                && Options.BindIp.Trim() != "0.0.0.0")
            {
                if (!System.Net.IPAddress.TryParse(Options.BindIp.Trim(), out var ip))
                    return SimResult.Fail($"{Key}: 无效的监听 IP '{Options.BindIp}'");
                Server.LocalAddress = ip;
            }
            Server.Port = Options.Port;
            Server.EnableWrite = true;
            Server.ActiveTimeSpan = TimeSpan.FromHours(24);
            Server.ServerStart();
            if (!Server.IsStarted)
                return SimResult.Fail($"{Key}: {BindIp}:{Options.Port} 启动失败（可能端口被占用或本机未配置该 IP）");
            Emit($"启动 {DisplayName} @ {Server.LocalAddress}:{Options.Port}，镜像 {Options.WordCount} 字，示例地址 {AddressExample}");
            return SimResult.Success();
        }
        catch (Exception ex)
        {
            return SimResult.Fail($"{Key}: {ex.GetType().Name} {ex.Message}");
        }
    }

    public virtual void Stop()
    {
        if (!Server.IsStarted) return;
        Server.ServerClose();
        Emit($"已停止 {DisplayName}");
    }

    protected void Emit(string message) => Log?.Invoke($"[{Key}] {message}");

    public virtual void Dispose() => Stop();
}
