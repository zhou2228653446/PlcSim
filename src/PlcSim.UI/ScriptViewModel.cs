using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using PlcSim.Core;

namespace PlcSim.UI;

/// <summary>可编辑行为脚本的视图模型：编辑、运行/停止、保存到 config/plcsim.script。</summary>
public sealed class ScriptViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly SimulatorSession _session;
    private readonly ScriptEngine _engine;
    private string _text = "";
    private string _statusText = "已停止";
    private string _lineText = "";
    private string _errorText = "";

    public event Action<string>? Log;
    public event PropertyChangedEventHandler? PropertyChanged;

    public ICommand RunCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand ReloadCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand ExampleCommand { get; }

    public const string MinimalExample = """
        # PlcSim 行为脚本示例
        # 地址 D3010 或 3010；变量 $x；注释用 #
        RESET
        WRITE D3500 4660
        SET $x = 2 + 3 * 4
        WRITE D3501 $x
        READ D3500 $v
        LOG 读出 D3500 = $v
        WAIT_UNTIL D3500 == 4660 2000
        SET $n = 0
        LABEL loop
        SET $n = $n + 1
        WRITE D3021 $n
        SLEEP 300
        IF $n < 5 GOTO loop
        LOG 循环结束
        END
        """;

    public ScriptViewModel(SimulatorSession session)
    {
        _session = session;
        _engine = new ScriptEngine(session);
        _engine.Log += message => Log?.Invoke(message);
        _text = session.LoadScript();

        RunCommand = new RelayCommand(_ => Run());
        StopCommand = new RelayCommand(_ => { _engine.Stop(); RefreshStatus(); });
        ReloadCommand = new RelayCommand(_ => { Text = _session.LoadScript(); Emit("已重新载入脚本文件"); });
        SaveCommand = new RelayCommand(_ =>
        {
            var result = _session.SaveScript(Text);
            Emit(result.Ok ? $"脚本已保存：{result.Message}" : result.Message);
        });
        ExampleCommand = new RelayCommand(_ => { Text = MinimalExample; Emit("已载入内置示例（未保存，点「保存脚本」写文件）"); });
    }

    public string Text { get => _text; set => Set(ref _text, value); }
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public string LineText { get => _lineText; private set => Set(ref _lineText, value); }
    public string ErrorText { get => _errorText; private set => Set(ref _errorText, value); }
    public bool IsRunning => _engine.IsRunning;
    public string PathText => SimulatorSession.ResolveScriptPath();

    private void Run()
    {
        if (_engine.IsRunning) { Emit("脚本已在运行"); return; }
        if (!_session.IsRunning)
            Emit("提示：协议服务未启动，脚本仍会读写统一镜像，但不会推送到上位机数据池");
        _ = _engine.RunAsync(Text);
        RefreshStatus();
    }

    public void RefreshStatus()
    {
        StatusText = _engine.IsRunning ? "运行中" : "已停止";
        LineText = _engine.IsRunning
            ? $"第 {_engine.CurrentLine} 行"
            : (_engine.LastError.Length > 0 ? _engine.LastError : "");
        ErrorText = _engine.LastError;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRunning)));
    }

    private void Emit(string message) => Log?.Invoke(message);

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    public void Dispose()
    {
        _engine.Stop();
        _engine.Dispose();
    }
}
