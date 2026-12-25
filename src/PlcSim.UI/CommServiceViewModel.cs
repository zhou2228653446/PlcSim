using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Avalonia.Media;
using Avalonia.Threading;
using PlcSim.Core;

namespace PlcSim.UI;

public sealed class CommMessageRow
{
    public required string TimeText { get; init; }
    public required string Direction { get; init; }
    public required string Peer { get; init; }
    public required string Channel { get; init; }
    public required string Text { get; init; }
    public required string Hex { get; init; }
    public required IBrush DirBg { get; init; }
    public required IBrush DirFg { get; init; }
}

/// <summary>自由协议与 HSL 全功能通信服务端视图模型。</summary>
public sealed class CommServiceViewModel : INotifyPropertyChanged, IDisposable
{
    private static readonly IBrush BgRx = new SolidColorBrush(Color.Parse("#DBEAFE"));
    private static readonly IBrush FgRx = new SolidColorBrush(Color.Parse("#1D4ED8"));
    private static readonly IBrush BgTx = new SolidColorBrush(Color.Parse("#DCFCE7"));
    private static readonly IBrush FgTx = new SolidColorBrush(Color.Parse("#15803D"));
    private static readonly IBrush BgSys = new SolidColorBrush(Color.Parse("#F1F5F9"));
    private static readonly IBrush FgSys = new SolidColorBrush(Color.Parse("#475569"));
    private static readonly IBrush BgRun = new SolidColorBrush(Color.Parse("#DCFCE7"));
    private static readonly IBrush FgRun = new SolidColorBrush(Color.Parse("#15803D"));
    private static readonly IBrush BgStop = new SolidColorBrush(Color.Parse("#F1F5F9"));
    private static readonly IBrush FgStop = new SolidColorBrush(Color.Parse("#64748B"));

    private readonly SimulatorSession _session;
    private readonly CommServiceHost _host;
    private readonly bool _initialized;
    private CommServiceDescriptor _selectedService;
    private int _port = 8000;
    private string _selectedFraming = nameof(CommFramingMode.Raw);
    private string _selectedEncoding = "UTF-8";
    private string _selectedReplyMode = nameof(CommReplyMode.Echo);
    private string _replyPayload = "PING => PONG\n* => OK:{msg}";
    private bool _replyAsHex;
    private string _forwardTargetIp = "127.0.0.1";
    private int _forwardTargetPort = 9600;
    private string _sendPayload = "HELLO FROM PLCSIM";
    private string _sendChannel = "";
    private bool _sendAsHex;
    private string _statusText = "未启动";
    private bool _isRunning;
    private int _onlineCount;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<string>? Log;

    public IReadOnlyList<CommServiceDescriptor> Services => CommServiceCatalog.All;
    public IReadOnlyList<string> FramingModes { get; } = Enum.GetNames<CommFramingMode>();
    public IReadOnlyList<string> Encodings { get; } = new[] { "UTF-8", "ASCII", "HEX" };
    public IReadOnlyList<string> ReplyModes { get; } = Enum.GetNames<CommReplyMode>();
    public ObservableCollection<CommMessageRow> Messages { get; } = new();

    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand SendCommand { get; }
    public ICommand ClearMessagesCommand { get; }

    public CommServiceViewModel(SimulatorSession session)
    {
        _session = session;
        _host = session.Comm;
        var saved = session.Config.Comm;
        _selectedService = CommServiceCatalog.Find(saved.Key) ?? CommServiceCatalog.All[0];
        _port = saved.Port > 0 ? saved.Port : _selectedService.DefaultPort;
        _selectedFraming = saved.Framing.ToString();
        _selectedEncoding = string.IsNullOrWhiteSpace(saved.EncodingName) ? "UTF-8" : saved.EncodingName;
        _selectedReplyMode = saved.ReplyMode.ToString();
        _replyPayload = string.IsNullOrEmpty(saved.ReplyPayload) ? "PING => PONG\n* => OK:{msg}" : saved.ReplyPayload;
        _replyAsHex = saved.ReplyAsHex;
        _forwardTargetIp = string.IsNullOrWhiteSpace(saved.ForwardTargetIp) ? "127.0.0.1" : saved.ForwardTargetIp;
        _forwardTargetPort = saved.ForwardTargetPort > 0 ? saved.ForwardTargetPort : 9600;
        _initialized = true;

        _host.MessageLogged += OnMessageLogged;
        _host.StateChanged += () => Dispatcher.UIThread.Post(RefreshState);

        StartCommand = new RelayCommand(_ => Start());
        StopCommand = new RelayCommand(_ => Stop());
        SendCommand = new RelayCommand(_ => Send());
        ClearMessagesCommand = new RelayCommand(_ =>
        {
            _host.ClearMessages();
            Messages.Clear();
        });
    }

    public CommServiceDescriptor SelectedService
    {
        get => _selectedService;
        set
        {
            if (value is null || !Set(ref _selectedService, value)) return;
            if (_initialized) Port = value.DefaultPort;
            OnPropertyChanged(nameof(ServiceDescription));
            OnPropertyChanged(nameof(ChannelLabel));
            OnPropertyChanged(nameof(IsForwardMode));
        }
    }

    public string ServiceDescription => _selectedService.Description;
    public string ChannelLabel => _selectedService.ChannelLabel;
    public bool IsForwardMode => _selectedService.Key == "tcp-forward";

    public int Port { get => _port; set => Set(ref _port, value); }
    public string SelectedFraming { get => _selectedFraming; set => Set(ref _selectedFraming, value); }
    public string SelectedEncoding { get => _selectedEncoding; set => Set(ref _selectedEncoding, value); }
    public string SelectedReplyMode { get => _selectedReplyMode; set => Set(ref _selectedReplyMode, value); }
    public string ReplyPayload { get => _replyPayload; set => Set(ref _replyPayload, value); }
    public bool ReplyAsHex { get => _replyAsHex; set => Set(ref _replyAsHex, value); }
    public string ForwardTargetIp { get => _forwardTargetIp; set => Set(ref _forwardTargetIp, value); }
    public int ForwardTargetPort { get => _forwardTargetPort; set => Set(ref _forwardTargetPort, value); }
    public string SendPayload { get => _sendPayload; set => Set(ref _sendPayload, value); }
    public string SendChannel { get => _sendChannel; set => Set(ref _sendChannel, value); }
    public bool SendAsHex { get => _sendAsHex; set => Set(ref _sendAsHex, value); }

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (!Set(ref _isRunning, value)) return;
            OnPropertyChanged(nameof(StatusBg));
            OnPropertyChanged(nameof(StatusFg));
        }
    }
    public int OnlineCount { get => _onlineCount; private set => Set(ref _onlineCount, value); }
    public IBrush StatusBg => IsRunning ? BgRun : BgStop;
    public IBrush StatusFg => IsRunning ? FgRun : FgStop;

    public CommStartOptions ToOptions() => new()
    {
        Key = SelectedService.Key,
        Port = Port,
        Framing = Enum.TryParse<CommFramingMode>(SelectedFraming, true, out var f) ? f : CommFramingMode.Raw,
        EncodingName = SelectedEncoding,
        ReplyMode = Enum.TryParse<CommReplyMode>(SelectedReplyMode, true, out var r) ? r : CommReplyMode.Echo,
        ReplyPayload = ReplyPayload,
        ReplyAsHex = ReplyAsHex,
        ForwardTargetIp = ForwardTargetIp,
        ForwardTargetPort = ForwardTargetPort
    };

    public void SyncToConfig()
    {
        var opts = ToOptions();
        _session.Config.Comm = opts;
    }

    private void Start()
    {
        var opts = ToOptions();
        _session.Config.Comm = opts;
        var res = _host.Start(opts);
        if (!res.Ok) Log?.Invoke(res.Message);
        RefreshState();
    }

    private void Stop()
    {
        _host.Stop();
        RefreshState();
    }

    private void Send()
    {
        var res = _host.Send(SendPayload, SendChannel, SendAsHex);
        if (!res.Ok) Log?.Invoke($"[comm] {res.Message}");
    }

    public void RefreshState()
    {
        IsRunning = _host.IsRunning;
        OnlineCount = _host.OnlineCount;
        StatusText = _host.IsRunning
            ? $"运行中 · {_host.ActiveName} @ :{_host.ActivePort} · 在线 {OnlineCount}"
            : "未启动";
    }

    private void OnMessageLogged(CommMessageEntry entry)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var (bg, fg) = entry.Direction switch
            {
                "RX" => (BgRx, FgRx),
                "TX" => (BgTx, FgTx),
                _ => (BgSys, FgSys)
            };
            Messages.Insert(0, new CommMessageRow
            {
                TimeText = entry.Time.ToString("HH:mm:ss.fff"),
                Direction = entry.Direction,
                Peer = entry.Peer,
                Channel = entry.Channel,
                Text = entry.Text,
                Hex = entry.Hex,
                DirBg = bg,
                DirFg = fg
            });
            while (Messages.Count > 200) Messages.RemoveAt(Messages.Count - 1);
        });
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    public void Dispose() => _host.MessageLogged -= OnMessageLogged;
}
