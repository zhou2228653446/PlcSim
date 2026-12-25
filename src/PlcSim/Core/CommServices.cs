using System.Collections.Concurrent;
using System.Net;
using System.Text;
using HslCommunication;
using HslCommunication.Core.IMessage;
using HslCommunication.Core.Net;
using HslCommunication.Enthernet;
using HslCommunication.Enthernet.Ftp;
using HslCommunication.MQTT;
using HslCommunication.Profinet.OpenProtocol;
using HslCommunication.Profinet.Sick;
using HslCommunication.Profinet.Toledo;
using HslCommunication.Secs;
using HslCommunication.Secs.Types;
using HslCommunication.WebSocket;

namespace PlcSim.Core;

public enum CommFramingMode
{
    Raw,
    NewLine,
    CrLf,
    HslMessage
}

public enum CommReplyMode
{
    None,
    Echo,
    Fixed,
    Rules
}

public sealed record CommServiceDescriptor(
    string Key,
    string Name,
    string Category,
    int DefaultPort,
    string HslTypeName,
    string Description,
    bool SupportsFraming = false,
    bool SupportsReply = true,
    bool SupportsSend = true,
    bool SupportsChannel = false,
    string ChannelLabel = "Topic / Key");

public sealed class CommStartOptions
{
    public string Key { get; set; } = "tcp-free";
    public int Port { get; set; } = 8000;
    public CommFramingMode Framing { get; set; } = CommFramingMode.Raw;
    public string EncodingName { get; set; } = "UTF-8";
    public CommReplyMode ReplyMode { get; set; } = CommReplyMode.Echo;
    public string ReplyPayload { get; set; } = "OK:{msg}";
    public bool ReplyAsHex { get; set; }
    public string ForwardTargetIp { get; set; } = "127.0.0.1";
    public int ForwardTargetPort { get; set; } = 9600;
    public string RootDirectory { get; set; } = "";
}

public sealed record CommMessageEntry(
    DateTime Time,
    string Direction,
    string Peer,
    string Channel,
    string Text,
    string Hex);

public sealed record HslAssemblyServerInfo(string Name, string FullName, string BaseType);

public static class CommServiceCatalog
{
    public static IReadOnlyList<CommServiceDescriptor> All { get; } = new CommServiceDescriptor[]
    {
        new("tcp-free", "TCP 自由协议 (Raw/分帧)", "自由协议", 8000, nameof(CommunicationServer),
            "原始 TCP 自由字节/文本收发，支持裸流/换行/HslMessage 分帧、自动应答规则与主动群发"),
        new("udp-free", "UDP 自由协议", "自由协议", 8001, nameof(CommunicationServer),
            "无连接 UDP 自由报文收发，支持文本/HEX 自动回包与调试"),
        new("hsl-udp", "HSL UDP 通信服务", "HSL 网络", 8002, nameof(NetUdpServer),
            "对接 HslCommunication NetUdpClient 的 NetHandle + 文本/字节服务", SupportsChannel: true, ChannelLabel: "NetHandle"),
        new("hsl-simplify", "HSL 同步应答 (NetSimplify)", "HSL 网络", 8003, nameof(NetSimplifyServer),
            "对接 NetSimplifyClient 的同步请求/应答通信（NetHandle + 字符串/字节）", SupportsChannel: true, ChannelLabel: "NetHandle"),
        new("hsl-complex", "HSL 异步双工 (NetComplex)", "HSL 网络", 8004, nameof(NetComplexServer),
            "对接 NetComplexClient 的多客户端异步双工推送与在线管理", SupportsChannel: true, ChannelLabel: "NetHandle"),
        new("hsl-push", "HSL 发布订阅 (NetPush)", "HSL 网络", 8005, nameof(NetPushServer),
            "对接 NetPushClient 的 Key 订阅推送服务端", SupportsReply: false, SupportsChannel: true, ChannelLabel: "Push Key"),
        new("mqtt-broker", "MQTT Broker 服务端", "IoT / Web", 1883, nameof(MqttServer),
            "内置 MQTT Broker：支持客户端订阅/发布、Retain、Topic 广播与报文监控", SupportsChannel: true, ChannelLabel: "Topic"),
        new("websocket", "WebSocket 服务端", "IoT / Web", 8080, nameof(WebSocketServer),
            "WebSocket 全双工服务端：支持文本/二进制、Topic 订阅推送与全量广播", SupportsChannel: true, ChannelLabel: "Topic(可选)"),
        new("http-server", "HTTP WebAPI 服务端", "IoT / Web", 8088, nameof(HttpServer),
            "本地 HTTP 接口模拟：记录请求方法/路径/Body 并按规则返回 JSON 或文本", SupportsSend: false),
        new("ftp-server", "FTP 文件服务端", "文件 / 转发", 2121, nameof(FtpServer),
            "本地 FTP 服务（默认匿名可访问），用于文件上传下载联调", SupportsReply: false, SupportsSend: false),
        new("tcp-forward", "TCP 端口转发与抓包", "文件 / 转发", 9610, nameof(TcpForward),
            "把本地端口透明转发至目标 IP:Port，实时监控上下行 TCP 报文", SupportsReply: false, SupportsSend: false),
        new("sick-icr", "Sick 扫码枪服务端", "专用设备", 2112, nameof(SickIcrTcpServer),
            "西克条码扫码枪 TCP 服务端，接收条码触发与原始报文", SupportsReply: false),
        new("toledo-scale", "Toledo 电子秤服务端", "专用设备", 1702, nameof(ToledoTcpServer),
            "梅特勒-托利多电子秤 TCP 服务端，实时解析称重数据", SupportsReply: false, SupportsSend: false),
        new("open-protocol", "Atlas OpenProtocol 拧紧枪", "专用设备", 4545, nameof(OpenProtocolServer),
            "阿特拉斯拧紧枪 OpenProtocol 服务端，支持设置 VIN 与发布 MID", SupportsReply: false, SupportsChannel: true, ChannelLabel: "MID"),
        new("secs-hsms", "SECS/GEM HSMS 服务端", "专用设备", 5000, nameof(SecsHsmsServer),
            "半导体设备 SECS-II / HSMS 协议服务端，接收并响应 SxFy 消息", SupportsChannel: true, ChannelLabel: "SxFy")
    };

    public static CommServiceDescriptor? Find(string key) =>
        All.FirstOrDefault(d => string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase));

    private static readonly Lazy<IReadOnlyList<HslAssemblyServerInfo>> AssemblyServersCache = new(DiscoverNonDeviceServers);

    /// <summary>扫描 HslCommunication 程序集中全部非 DeviceServer 的通信/网络服务端类。</summary>
    public static IReadOnlyList<HslAssemblyServerInfo> AllHslNetworkServers => AssemblyServersCache.Value;

    private static IReadOnlyList<HslAssemblyServerInfo> DiscoverNonDeviceServers()
    {
        var asm = typeof(CommunicationServer).Assembly;
        return asm.GetExportedTypes()
            .Where(t => t.IsPublic && !t.IsAbstract && !t.IsGenericType)
            .Where(t => !typeof(HslCommunication.Core.Device.DeviceServer).IsAssignableFrom(t))
            .Where(t => typeof(CommunicationTcpServer).IsAssignableFrom(t)
                        || typeof(NetworkServerBase).IsAssignableFrom(t)
                        || t == typeof(HttpServer))
            .OrderBy(t => t.FullName)
            .Select(t => new HslAssemblyServerInfo(t.Name, t.FullName ?? t.Name, t.BaseType?.Name ?? ""))
            .ToList();
    }
}

/// <summary>
/// 统一托管 HslCommunication 全系列自由协议与网络/IoT/专用通信服务端，
/// 独立于单台 PLC 寄存器模型，支持并行启停、实时抓包、自动应答与主动广播。
/// </summary>
public sealed class CommServiceHost : IDisposable
{
    private readonly object _gate = new();
    private readonly ConcurrentQueue<CommMessageEntry> _messages = new();
    private readonly ConcurrentDictionary<string, PipeSession> _pipeSessions = new();
    private readonly ConcurrentDictionary<string, AppSession> _appSessions = new();

    private object? _server;
    private CommStartOptions _options = new();
    private CommServiceDescriptor? _descriptor;
    private int _onlineCount;

    public event Action<CommMessageEntry>? MessageLogged;
    public event Action<string>? Log;
    public event Action? StateChanged;

    public bool IsRunning { get; private set; }
    public string ActiveKey => _descriptor?.Key ?? "";
    public string ActiveName => _descriptor?.Name ?? "未启动";
    public int ActivePort => _options.Port;
    public int OnlineCount => Volatile.Read(ref _onlineCount);
    public CommStartOptions Options => _options;

    public IReadOnlyList<CommMessageEntry> RecentMessages => _messages.ToArray();

    public void ClearMessages()
    {
        while (_messages.TryDequeue(out _)) { }
    }

    public SimResult Start(CommStartOptions options)
    {
        Stop();
        var descriptor = CommServiceCatalog.Find(options.Key);
        if (descriptor is null) return SimResult.Fail($"未知通信服务：{options.Key}");
        if (options.Port <= 0 || options.Port > 65535) return SimResult.Fail("端口必须在 1-65535 之间");

        lock (_gate)
        {
            try
            {
                _options = CloneOptions(options);
                _descriptor = descriptor;
                _pipeSessions.Clear();
                _appSessions.Clear();
                Interlocked.Exchange(ref _onlineCount, 0);

                _server = options.Key.ToLowerInvariant() switch
                {
                    "tcp-free" => StartTcpFree(_options),
                    "udp-free" => StartUdpFree(_options),
                    "hsl-udp" => StartNetUdp(_options),
                    "hsl-simplify" => StartNetSimplify(_options),
                    "hsl-complex" => StartNetComplex(_options),
                    "hsl-push" => StartNetPush(_options),
                    "mqtt-broker" => StartMqtt(_options),
                    "websocket" => StartWebSocket(_options),
                    "http-server" => StartHttp(_options),
                    "ftp-server" => StartFtp(_options),
                    "tcp-forward" => StartTcpForward(_options),
                    "sick-icr" => StartSickIcr(_options),
                    "toledo-scale" => StartToledo(_options),
                    "open-protocol" => StartOpenProtocol(_options),
                    "secs-hsms" => StartSecsHsms(_options),
                    _ => throw new NotSupportedException(options.Key)
                };

                IsRunning = true;
                Record("SYS", "local", options.Key, $"已启动 {descriptor.Name} @ :{options.Port}", Array.Empty<byte>());
                StateChanged?.Invoke();
                return SimResult.Success($"已启动 {descriptor.Name} @ :{options.Port}");
            }
            catch (Exception ex)
            {
                StopInternal();
                return SimResult.Fail($"启动 {descriptor.Name} 失败：{ex.Message}");
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (!IsRunning && _server is null) return;
            var name = _descriptor?.Name ?? ActiveKey;
            StopInternal();
            Record("SYS", "local", ActiveKey, $"已停止 {name}", Array.Empty<byte>());
            StateChanged?.Invoke();
        }
    }

    private void StopInternal()
    {
        IsRunning = false;
        Interlocked.Exchange(ref _onlineCount, 0);
        _pipeSessions.Clear();
        _appSessions.Clear();
        if (_server is null) return;
        try
        {
            switch (_server)
            {
                case CommunicationTcpServer comm:
                    comm.ServerClose();
                    break;
                case NetworkServerBase net:
                    net.ServerClose();
                    break;
                case HttpServer http:
                    http.Close();
                    break;
            }
            if (_server is IDisposable d) d.Dispose();
        }
        catch { /* ignore close errors */ }
        finally { _server = null; }
    }

    public SimResult Send(string payload, string? channel = null, bool asHex = false)
    {
        if (!IsRunning || _server is null || _descriptor is null)
            return SimResult.Fail("当前通信服务未启动");

        try
        {
            var encoding = ResolveEncoding(_options.EncodingName);
            var bytes = asHex ? ParseHex(payload) : encoding.GetBytes(payload);
            var textPreview = asHex ? payload : payload;
            var ch = channel?.Trim() ?? "";

            switch (_descriptor.Key)
            {
                case "tcp-free":
                case "sick-icr":
                {
                    var sessions = ((CommunicationServer)_server).GetPipeSessions();
                    if (sessions.Length == 0) return SimResult.Fail("当前没有在线 TCP 客户端");
                    var sent = 0;
                    foreach (var s in sessions)
                    {
                        var r = s.Communication.Send(bytes);
                        if (r.IsSuccess) sent++;
                    }
                    Record("TX", $"{sent} clients", ch, textPreview, bytes);
                    return SimResult.Success($"已向 {sent} 个 TCP 会话发送 {bytes.Length} 字节");
                }
                case "udp-free":
                {
                    var sessions = ((CommunicationServer)_server).GetPipeSessions();
                    if (sessions.Length == 0) return SimResult.Fail("尚未收到 UDP 对端报文，暂无可回发会话");
                    var sent = 0;
                    foreach (var s in sessions)
                    {
                        var r = s.Communication.Send(bytes);
                        if (r.IsSuccess) sent++;
                    }
                    Record("TX", $"{sent} peers", ch, textPreview, bytes);
                    return SimResult.Success($"已向 {sent} 个 UDP 对端发送 {bytes.Length} 字节");
                }
                case "hsl-simplify":
                {
                    var simplify = (NetSimplifyServer)_server;
                    var handle = ParseHandle(ch, 1);
                    var sent = 0;
                    foreach (var s in _appSessions.Values)
                    {
                        if (asHex) simplify.SendMessage(s, handle, bytes);
                        else simplify.SendMessage(s, handle, payload);
                        sent++;
                    }
                    if (sent == 0) return SimResult.Fail("当前没有在线 NetSimplify 客户端");
                    Record("TX", $"{sent} clients", $"handle={handle}", textPreview, bytes);
                    return SimResult.Success($"已发送至 {sent} 个 NetSimplify 客户端");
                }
                case "hsl-complex":
                {
                    var complex = (NetComplexServer)_server;
                    var handle = ParseHandle(ch, 1);
                    if (asHex) complex.SendAllClients(handle, bytes);
                    else complex.SendAllClients(handle, payload);
                    Record("TX", "all", $"handle={handle}", textPreview, bytes);
                    return SimResult.Success($"已广播到 NetComplex 全量客户端 (handle={handle})");
                }
                case "hsl-push":
                {
                    var push = (NetPushServer)_server;
                    var key = string.IsNullOrWhiteSpace(ch) ? "default" : ch;
                    push.PushString(key, payload);
                    Record("TX", "subscribers", key, payload, bytes);
                    return SimResult.Success($"已推送到 Key={key}");
                }
                case "mqtt-broker":
                {
                    var mqtt = (MqttServer)_server;
                    var topic = string.IsNullOrWhiteSpace(ch) ? "plcsim/test" : ch;
                    mqtt.PublishAllClientTopicPayload(topic, bytes, false);
                    Record("TX", "mqtt-all", topic, textPreview, bytes);
                    return SimResult.Success($"已发布到 MQTT Topic={topic}");
                }
                case "websocket":
                {
                    var ws = (WebSocketServer)_server;
                    if (!string.IsNullOrWhiteSpace(ch))
                    {
                        if (asHex) ws.PublishClientPayload(ch, bytes);
                        else ws.PublishClientPayload(ch, payload);
                    }
                    else
                    {
                        if (asHex) ws.PublishAllClientPayload(bytes);
                        else ws.PublishAllClientPayload(payload);
                    }
                    Record("TX", "ws-all", string.IsNullOrWhiteSpace(ch) ? "*" : ch, textPreview, bytes);
                    return SimResult.Success($"已广播 WebSocket 消息 ({bytes.Length} 字节)");
                }
                case "open-protocol":
                {
                    var op = (OpenProtocolServer)_server;
                    if (ch.Equals("VIN", StringComparison.OrdinalIgnoreCase))
                    {
                        op.SetVinNumber(payload);
                        Record("TX", "open-protocol", "VIN", payload, bytes);
                        return SimResult.Success($"已设置 VIN={payload}");
                    }
                    var mid = int.TryParse(ch, out var m) ? m : 61;
                    op.Publish(mid, 1, 1, 1, new List<string> { payload });
                    Record("TX", "open-protocol", $"MID {mid}", payload, bytes);
                    return SimResult.Success($"已发布 OpenProtocol MID={mid}");
                }
                case "secs-hsms":
                {
                    var secs = (SecsHsmsServer)_server;
                    var (s, f) = ParseStreamFunction(ch);
                    var r = secs.PublishSecsMessage(s, f, new SecsValue(payload));
                    if (!r.IsSuccess) return SimResult.Fail(r.Message);
                    Record("TX", "secs-all", $"S{s}F{f}", payload, bytes);
                    return SimResult.Success($"已发送 SECS S{s}F{f}");
                }
                default:
                    return SimResult.Fail($"{_descriptor.Name} 不支持主动发送");
            }
        }
        catch (Exception ex)
        {
            return SimResult.Fail($"发送失败：{ex.Message}");
        }
    }

    // ---- 各服务端启动实现 ----

    private CommunicationServer StartTcpFree(CommStartOptions opt)
    {
        var srv = new CommunicationServer();
        if (opt.Framing == CommFramingMode.NewLine) srv.CreateNewMessage = () => new SpecifiedCharacterMessage((byte)'\n');
        else if (opt.Framing == CommFramingMode.CrLf) srv.CreateNewMessage = () => new SpecifiedCharacterMessage(0x0D, 0x0A);
        else if (opt.Framing == CommFramingMode.HslMessage) srv.CreateNewMessage = () => new HslMessage();

        srv.OnClientOnline += (_, session) =>
        {
            _pipeSessions[session.SessionID] = session;
            Interlocked.Exchange(ref _onlineCount, srv.GetPipeSessions().Length);
            Record("SYS", SessionLabel(session), "online", "客户端已连接", Array.Empty<byte>());
            StateChanged?.Invoke();
        };
        srv.OnClientOffline += (_, session) =>
        {
            _pipeSessions.TryRemove(session.SessionID, out PipeSession? _);
            Interlocked.Exchange(ref _onlineCount, srv.GetPipeSessions().Length);
            Record("SYS", SessionLabel(session), "offline", "客户端已断开", Array.Empty<byte>());
            StateChanged?.Invoke();
        };
        srv.OnPipeMessageReceived += (session, buffer) =>
        {
            var text = DecodeText(buffer);
            Record("RX", SessionLabel(session), opt.Framing.ToString(), text, buffer);
            var reply = BuildAutoReply(text, buffer);
            if (reply is { Length: > 0 })
            {
                session.Communication.Send(reply);
                Record("TX", SessionLabel(session), "auto-reply", DecodeText(reply), reply);
            }
        };
        srv.ServerStart(opt.Port, true);
        return srv;
    }

    private CommunicationServer StartUdpFree(CommStartOptions opt)
    {
        var srv = new CommunicationServer();
        srv.OnPipeMessageReceived += (session, buffer) =>
        {
            var text = DecodeText(buffer);
            Record("RX", SessionLabel(session), "UDP", text, buffer);
            var reply = BuildAutoReply(text, buffer);
            if (reply is { Length: > 0 })
            {
                session.Communication.Send(reply);
                Record("TX", SessionLabel(session), "auto-reply", DecodeText(reply), reply);
            }
        };
        srv.ServerStart(opt.Port, false);
        return srv;
    }

    private SafeHslUdpEndpoint StartNetUdp(CommStartOptions opt) =>
        new(opt, this);

    private sealed class SafeHslUdpEndpoint : IDisposable
    {
        private readonly System.Net.Sockets.UdpClient _udp;
        private readonly CancellationTokenSource _cts = new();
        private readonly CommStartOptions _opt;
        private readonly CommServiceHost _host;

        public SafeHslUdpEndpoint(CommStartOptions opt, CommServiceHost host)
        {
            _opt = opt;
            _host = host;
            _udp = new System.Net.Sockets.UdpClient(opt.Port);
            _ = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var result = await _udp.ReceiveAsync(_cts.Token);
                    var buf = result.Buffer;
                    if (buf.Length < 32) continue;

                    var handle = BitConverter.ToInt32(buf, 4);
                    var len = BitConverter.ToInt32(buf, 28);
                    if (len < 0 || 32 + len > buf.Length) continue;

                    var raw = new byte[len];
                    for (var i = 0; i < len; i++) raw[i] = (byte)(buf[32 + i] ^ 0xB5);

                    var incomingText = len >= 2 && len % 2 == 0
                        ? Encoding.Unicode.GetString(raw)
                        : _host.DecodeText(raw);
                    var peer = result.RemoteEndPoint.ToString();
                    _host.Record("RX", peer, $"handle={handle}", incomingText, raw);

                    var reply = _host.BuildAutoReply(incomingText, raw);
                    if (reply is { Length: > 0 })
                    {
                        var replyText = _host.DecodeText(reply);
                        var replyWirePayload = Encoding.Unicode.GetBytes(replyText);
                        var packet = new byte[32 + replyWirePayload.Length];
                        Array.Copy(buf, 0, packet, 0, 28);
                        BitConverter.GetBytes(replyWirePayload.Length).CopyTo(packet, 28);
                        for (var i = 0; i < replyWirePayload.Length; i++) packet[32 + i] = (byte)(replyWirePayload[i] ^ 0xB5);
                        await _udp.SendAsync(packet, packet.Length, result.RemoteEndPoint);
                        _host.Record("TX", peer, $"handle={handle}", replyText, reply);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch { /* ignore transient socket errors */ }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _udp.Close(); _udp.Dispose(); } catch { /* ignore */ }
            _cts.Dispose();
        }
    }

    private NetSimplifyServer StartNetSimplify(CommStartOptions opt)
    {
        var srv = new NetSimplifyServer();
        srv.OnClientOnline += (_, session) =>
        {
            _appSessions[session.ClientUniqueID] = session;
            Interlocked.Exchange(ref _onlineCount, srv.ClientCount);
            Record("SYS", session.IpAddress ?? "client", "online", "客户端已连接", Array.Empty<byte>());
            StateChanged?.Invoke();
        };
        srv.OnClientOffline += (_, session) =>
        {
            _appSessions.TryRemove(session.ClientUniqueID, out AppSession? _);
            Interlocked.Exchange(ref _onlineCount, srv.ClientCount);
            Record("SYS", session.IpAddress ?? "client", "offline", "客户端已断开", Array.Empty<byte>());
            StateChanged?.Invoke();
        };
        srv.ReceiveStringEvent += (session, handle, str) =>
        {
            var raw = ResolveEncoding(opt.EncodingName).GetBytes(str);
            Record("RX", session.IpAddress ?? "client", $"handle={handle}", str, raw);
            var reply = BuildAutoReply(str, raw) ?? raw;
            var replyText = DecodeText(reply);
            srv.SendMessage(session, handle, replyText);
            Record("TX", session.IpAddress ?? "client", $"handle={handle}", replyText, reply);
        };
        srv.ReceiveStringArrayEvent += (session, handle, arr) =>
        {
            var joined = string.Join(" | ", arr);
            Record("RX", session.IpAddress ?? "client", $"handle={handle}[]", joined, Array.Empty<byte>());
            srv.SendMessage(session, handle, arr);
            Record("TX", session.IpAddress ?? "client", $"handle={handle}[]", joined, Array.Empty<byte>());
        };
        srv.ReceivedBytesEvent += (session, handle, bytes) =>
        {
            var text = DecodeText(bytes);
            Record("RX", session.IpAddress ?? "client", $"handle={handle}", text, bytes);
            var reply = BuildAutoReply(text, bytes) ?? bytes;
            srv.SendMessage(session, handle, reply);
            Record("TX", session.IpAddress ?? "client", $"handle={handle}", DecodeText(reply), reply);
        };
        srv.ServerStart(opt.Port);
        return srv;
    }

    private NetComplexServer StartNetComplex(CommStartOptions opt)
    {
        var srv = new NetComplexServer();
        srv.AllClientsStatusChange += count =>
        {
            Interlocked.Exchange(ref _onlineCount, count);
            StateChanged?.Invoke();
        };
        srv.ClientOnline += session => Record("SYS", session.IpAddress ?? "client", "online", "客户端上线", Array.Empty<byte>());
        srv.ClientOffline += (session, reason) => Record("SYS", session.IpAddress ?? "client", "offline", reason, Array.Empty<byte>());
        srv.AcceptString += (session, handle, str) =>
        {
            var raw = ResolveEncoding(opt.EncodingName).GetBytes(str);
            Record("RX", session.IpAddress ?? "client", $"handle={handle}", str, raw);
            var reply = BuildAutoReply(str, raw);
            if (reply is { Length: > 0 })
            {
                var replyText = DecodeText(reply);
                srv.Send(session, handle, replyText);
                Record("TX", session.IpAddress ?? "client", $"handle={handle}", replyText, reply);
            }
        };
        srv.AcceptByte += (session, handle, bytes) =>
        {
            var text = DecodeText(bytes);
            Record("RX", session.IpAddress ?? "client", $"handle={handle}", text, bytes);
            var reply = BuildAutoReply(text, bytes);
            if (reply is { Length: > 0 })
            {
                srv.Send(session, handle, reply);
                Record("TX", session.IpAddress ?? "client", $"handle={handle}", DecodeText(reply), reply);
            }
        };
        srv.ServerStart(opt.Port);
        return srv;
    }

    private NetPushServer StartNetPush(CommStartOptions opt)
    {
        var srv = new NetPushServer();
        srv.ServerStart(opt.Port);
        return srv;
    }

    private MqttServer StartMqtt(CommStartOptions opt)
    {
        var srv = new MqttServer();
        srv.OnClientConnected += session =>
        {
            Interlocked.Exchange(ref _onlineCount, srv.OnlineCount);
            Record("SYS", session.ClientId, "online", $"MQTT 上线 {session.EndPoint}", Array.Empty<byte>());
            StateChanged?.Invoke();
        };
        srv.OnClientDisConnected += session =>
        {
            Interlocked.Exchange(ref _onlineCount, srv.OnlineCount);
            Record("SYS", session.ClientId, "offline", "MQTT 离线", Array.Empty<byte>());
            StateChanged?.Invoke();
        };
        srv.OnClientSubscribe += (session, topics) =>
        {
            var text = topics is null ? "" : string.Join(",", topics);
            Record("SYS", session.ClientId, "subscribe", text, Array.Empty<byte>());
            return 0;
        };
        srv.OnClientApplicationMessageReceive += (session, msg) =>
        {
            var payload = msg.Payload ?? Array.Empty<byte>();
            var text = DecodeText(payload);
            Record("RX", session.ClientId, msg.Topic, text, payload);
            var reply = BuildAutoReply(text, payload);
            if (reply is { Length: > 0 })
            {
                var replyTopic = msg.Topic + "/ack";
                srv.PublishAllClientTopicPayload(replyTopic, reply, false);
                Record("TX", "mqtt-all", replyTopic, DecodeText(reply), reply);
            }
        };
        srv.ServerStart(opt.Port);
        return srv;
    }

    private WebSocketServer StartWebSocket(CommStartOptions opt)
    {
        var srv = new WebSocketServer();
        srv.OnClientConnected += session =>
        {
            Interlocked.Exchange(ref _onlineCount, srv.OnlineCount);
            Record("SYS", SessionLabel(session), "online", "WebSocket 连接", Array.Empty<byte>());
            StateChanged?.Invoke();
        };
        srv.OnClientDisConnected += session =>
        {
            Interlocked.Exchange(ref _onlineCount, srv.OnlineCount);
            Record("SYS", SessionLabel(session), "offline", "WebSocket 断开", Array.Empty<byte>());
            StateChanged?.Invoke();
        };
        srv.OnClientApplicationMessageReceive += (session, msg) =>
        {
            var payload = msg.Payload ?? Array.Empty<byte>();
            var text = DecodeText(payload);
            Record("RX", SessionLabel(session), $"op={msg.OpCode}", text, payload);
            var reply = BuildAutoReply(text, payload);
            if (reply is { Length: > 0 })
            {
                srv.SendClientPayload(session, DecodeText(reply));
                Record("TX", SessionLabel(session), "auto-reply", DecodeText(reply), reply);
            }
        };
        srv.ServerStart(opt.Port);
        return srv;
    }

    private HttpServer StartHttp(CommStartOptions opt)
    {
        var srv = new HttpServer
        {
            IsCrossDomain = true,
            HandleRequestFunc = (req, resp, data) =>
            {
                var path = req.RawUrl ?? "/";
                var raw = ResolveEncoding(opt.EncodingName).GetBytes(data ?? "");
                Record("RX", req.RemoteEndPoint?.ToString() ?? "http", $"{req.HttpMethod} {path}", data ?? "", raw);
                var reply = BuildAutoReply(data ?? "", raw);
                var resultObj = reply is { Length: > 0 }
                    ? DecodeText(reply)
                    : System.Text.Json.JsonSerializer.Serialize(new
                    {
                        ok = true,
                        method = req.HttpMethod,
                        url = path,
                        received = data,
                        time = DateTime.Now.ToString("O")
                    });
                Record("TX", req.RemoteEndPoint?.ToString() ?? "http", "200 OK", resultObj, Array.Empty<byte>());
                return resultObj;
            }
        };
        try
        {
            srv.Start(opt.Port);
        }
        catch (HttpListenerException)
        {
            srv.Start($"http://127.0.0.1:{opt.Port}/");
        }
        return srv;
    }

    private FtpServer StartFtp(CommStartOptions opt)
    {
        var dir = string.IsNullOrWhiteSpace(opt.RootDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "ftp-root")
            : opt.RootDirectory;
        Directory.CreateDirectory(dir);
        var srv = new FtpServer
        {
            CurrentDirectory = dir,
            AllowAnonymous = true
        };
        srv.ServerStart(opt.Port);
        return srv;
    }

    private TcpForward StartTcpForward(CommStartOptions opt)
    {
        var srv = new TcpForward(opt.Port, opt.ForwardTargetIp, opt.ForwardTargetPort);
        srv.OnClientMessageReceive += (session, data) =>
            Record("RX", SessionLabel(session), $"->{opt.ForwardTargetIp}:{opt.ForwardTargetPort}", DecodeText(data), data);
        srv.OnRemoteMessageReceived += (session, data) =>
            Record("TX", SessionLabel(session), $"<-{opt.ForwardTargetIp}:{opt.ForwardTargetPort}", DecodeText(data), data);
        srv.ServerStart(opt.Port);
        return srv;
    }

    private SickIcrTcpServer StartSickIcr(CommStartOptions opt)
    {
        var srv = new SickIcrTcpServer();
        srv.OnReceivedBarCode += (ip, code) =>
            Record("RX", ip, "barcode", code, ResolveEncoding(opt.EncodingName).GetBytes(code));
        srv.OnPipeMessageReceived += (session, buffer) =>
            Record("RX", SessionLabel(session), "raw", DecodeText(buffer), buffer);
        srv.ServerStart(opt.Port, true);
        return srv;
    }

    private ToledoTcpServer StartToledo(CommStartOptions opt)
    {
        var srv = new ToledoTcpServer();
        srv.OnToledoStandardDataReceived += (_, data) =>
            Record("RX", "scale", "toledo", data.ToString() ?? "", Array.Empty<byte>());
        srv.ServerStart(opt.Port, true);
        return srv;
    }

    private OpenProtocolServer StartOpenProtocol(CommStartOptions opt)
    {
        var srv = new OpenProtocolServer();
        srv.OnClientOnline += (_, session) =>
        {
            Interlocked.Exchange(ref _onlineCount, srv.GetPipeSessions().Length);
            Record("SYS", SessionLabel(session), "online", "拧紧枪客户端上线", Array.Empty<byte>());
            StateChanged?.Invoke();
        };
        srv.OnClientOffline += (_, session) =>
        {
            Interlocked.Exchange(ref _onlineCount, srv.GetPipeSessions().Length);
            Record("SYS", SessionLabel(session), "offline", "拧紧枪客户端离线", Array.Empty<byte>());
            StateChanged?.Invoke();
        };
        srv.OnPipeMessageReceived += (session, buffer) =>
            Record("RX", SessionLabel(session), "open-protocol", DecodeText(buffer), buffer);
        srv.ServerStart(opt.Port, true);
        return srv;
    }

    private SecsHsmsServer StartSecsHsms(CommStartOptions opt)
    {
        var srv = new SecsHsmsServer();
        srv.OnSecsMessageReceived += (_, session, msg) =>
        {
            var desc = $"S{msg.StreamNo}F{msg.FunctionNo} W={msg.W} {msg.GetItemValues()}";
            Record("RX", SessionLabel(session), $"S{msg.StreamNo}F{msg.FunctionNo}", desc, msg.Data ?? Array.Empty<byte>());
            if (opt.ReplyMode != CommReplyMode.None && msg.W)
            {
                var replyFunc = (byte)(msg.FunctionNo + 1);
                var replyText = string.IsNullOrWhiteSpace(opt.ReplyPayload) ? "ACK" : opt.ReplyPayload;
                srv.SendByCommand(session, msg, msg.StreamNo, replyFunc, new SecsValue(replyText), false);
                Record("TX", SessionLabel(session), $"S{msg.StreamNo}F{replyFunc}", replyText, Array.Empty<byte>());
            }
        };
        srv.ServerStart(opt.Port, true);
        return srv;
    }

    // ---- 编解码 & 自动应答 ----

    private byte[]? BuildAutoReply(string incomingText, byte[] incomingBytes)
    {
        var enc = ResolveEncoding(_options.EncodingName);
        switch (_options.ReplyMode)
        {
            case CommReplyMode.None:
                return null;
            case CommReplyMode.Echo:
                return incomingBytes.Length > 0 ? incomingBytes : enc.GetBytes(incomingText);
            case CommReplyMode.Fixed:
            {
                var text = (_options.ReplyPayload ?? "").Replace("{msg}", incomingText).Replace("{time}", DateTime.Now.ToString("HH:mm:ss"));
                return _options.ReplyAsHex ? ParseHex(text) : enc.GetBytes(text);
            }
            case CommReplyMode.Rules:
            {
                var lines = (_options.ReplyPayload ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                string? wildcard = null;
                foreach (var line in lines)
                {
                    if (line.StartsWith('#')) continue;
                    var sep = line.IndexOf("=>", StringComparison.Ordinal);
                    if (sep <= 0) continue;
                    var match = line[..sep].Trim();
                    var resp = line[(sep + 2)..].Trim().Replace("{msg}", incomingText).Replace("{time}", DateTime.Now.ToString("HH:mm:ss"));
                    if (match == "*") { wildcard = resp; continue; }
                    if (incomingText.Contains(match, StringComparison.OrdinalIgnoreCase)
                        || BitConverter.ToString(incomingBytes).Replace("-", " ").Contains(match, StringComparison.OrdinalIgnoreCase))
                        return resp.StartsWith("HEX:", StringComparison.OrdinalIgnoreCase)
                            ? ParseHex(resp[4..])
                            : enc.GetBytes(resp);
                }
                if (wildcard is not null)
                    return wildcard.StartsWith("HEX:", StringComparison.OrdinalIgnoreCase)
                        ? ParseHex(wildcard[4..])
                        : enc.GetBytes(wildcard);
                return null;
            }
            default:
                return null;
        }
    }

    private string DecodeText(byte[] bytes)
    {
        if (bytes.Length == 0) return "";
        if (string.Equals(_options.EncodingName, "HEX", StringComparison.OrdinalIgnoreCase))
            return BitConverter.ToString(bytes).Replace("-", " ");
        return ResolveEncoding(_options.EncodingName).GetString(bytes);
    }

    private static Encoding ResolveEncoding(string name) => name.ToUpperInvariant() switch
    {
        "ASCII" => Encoding.ASCII,
        "GBK" or "GB2312" => Encoding.UTF8,
        _ => Encoding.UTF8
    };

    private static byte[] ParseHex(string text)
    {
        var cleaned = text.Replace("0x", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" ", "")
            .Replace("-", "")
            .Replace("\r", "")
            .Replace("\n", "");
        if (cleaned.Length % 2 != 0) cleaned = "0" + cleaned;
        return Convert.FromHexString(cleaned);
    }

    private static int ParseHandle(string text, int fallback) =>
        int.TryParse(text, out var h) ? h : fallback;

    private static (byte S, byte F) ParseStreamFunction(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text ?? "", @"S(\d+)F(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (m.Success && byte.TryParse(m.Groups[1].Value, out var s) && byte.TryParse(m.Groups[2].Value, out var f))
            return (s, f);
        return (1, 1);
    }

    private static string SessionLabel(PipeSession session) =>
        session.Communication?.ToString() is { Length: > 0 } label ? label : session.SessionID;

    private void Record(string direction, string peer, string channel, string text, byte[] bytes)
    {
        var hex = bytes.Length == 0 ? "" : BitConverter.ToString(bytes.Take(32).ToArray()).Replace("-", " ") + (bytes.Length > 32 ? " ..." : "");
        var entry = new CommMessageEntry(DateTime.Now, direction, peer, channel, text, hex);
        _messages.Enqueue(entry);
        while (_messages.Count > 300) _messages.TryDequeue(out _);
        MessageLogged?.Invoke(entry);
        Log?.Invoke($"[comm:{ActiveKey}] {direction} {peer} ({channel}): {text}");
    }

    private static CommStartOptions CloneOptions(CommStartOptions o) => new()
    {
        Key = o.Key,
        Port = o.Port,
        Framing = o.Framing,
        EncodingName = o.EncodingName,
        ReplyMode = o.ReplyMode,
        ReplyPayload = o.ReplyPayload,
        ReplyAsHex = o.ReplyAsHex,
        ForwardTargetIp = o.ForwardTargetIp,
        ForwardTargetPort = o.ForwardTargetPort,
        RootDirectory = o.RootDirectory
    };

    public void Dispose() => Stop();
}
