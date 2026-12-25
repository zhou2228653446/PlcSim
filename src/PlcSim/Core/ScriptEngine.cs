using System.Globalization;
using System.Text.RegularExpressions;

namespace PlcSim.Core;

/// <summary>
/// 轻量 PLC 行为脚本解释器（零外部依赖）。
/// 指令：WRITE / READ / SET / SLEEP / WAIT_UNTIL / LABEL / GOTO / IF...GOTO /
/// LOG / TRIGGER / SCENARIO / FAULT / RESET / PUSH / DUMP / END。
/// 地址写 D3010 或 3010；变量写 $name；表达式支持 + - * / % () 与地址/变量引用。
/// </summary>
public sealed class ScriptEngine : IDisposable
{
    private readonly SimulatorSession _session;
    private readonly Dictionary<string, long> _variables = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private Task? _task;

    public event Action<string>? Log;

    public bool IsRunning => _task is not null && !_task.IsCompleted;
    public int CurrentLine { get; private set; }
    public string LastError { get; private set; } = "";
    public IReadOnlyDictionary<string, long> Variables => _variables;

    public ScriptEngine(SimulatorSession session) => _session = session;

    public Task RunAsync(string script)
    {
        Stop();
        _variables.Clear();
        LastError = "";
        _cts = new CancellationTokenSource();
        _task = ExecuteAsync(script ?? "", _cts.Token);
        return _task;
    }

    public void Stop() => _cts?.Cancel();

    private async Task ExecuteAsync(string script, CancellationToken token)
    {
        var lines = script.Replace("\r\n", "\n").Split('\n');
        var labels = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < lines.Length; i++)
        {
            var (cmd, args) = SplitLine(lines[i]);
            if (cmd.Equals("LABEL", StringComparison.OrdinalIgnoreCase) && args.Length > 0)
                labels[args.Split(' ')[0]] = i;
        }

        var pc = 0;
        var steps = 0;
        _session.SetBehaviorPaused(true);
        Emit("脚本开始执行（内置行为引擎已暂停）");
        try
        {
            while (pc < lines.Length && !token.IsCancellationRequested)
            {
                CurrentLine = pc + 1;
                var (command, arguments) = SplitLine(lines[pc]);
                if (string.IsNullOrEmpty(command)) { pc++; continue; }

                var next = await ExecuteLineAsync(command, arguments, labels, token);
                pc = next ?? pc + 1;

                if (++steps > 100_000) { Emit("步数保护触发（100000 步），脚本已停止，检查是否有死循环"); break; }
                if (command.Equals("END", StringComparison.OrdinalIgnoreCase) ||
                    command.Equals("STOP", StringComparison.OrdinalIgnoreCase)) break;
            }
        }
        catch (Exception ex)
        {
            LastError = $"第 {CurrentLine} 行：{ex.GetType().Name} {ex.Message}";
            Emit($"脚本异常 {LastError}");
        }
        finally
        {
            _session.SetBehaviorPaused(false);
            Emit(token.IsCancellationRequested ? "脚本已手动停止" : "脚本执行结束（内置行为引擎已恢复）");
            CurrentLine = 0;
        }
    }

    private static (string Command, string Args) SplitLine(string raw)
    {
        var text = raw;
        var hash = text.IndexOf('#');
        if (hash >= 0) text = text[..hash];
        text = text.Trim();
        if (text.Length == 0) return ("", "");
        var space = text.IndexOf(' ');
        return space < 0
            ? (text, "")
            : (text[..space], text[(space + 1)..].Trim());
    }

    private async Task<int?> ExecuteLineAsync(string command, string args,
        Dictionary<string, int> labels, CancellationToken token)
    {
        switch (command.ToUpperInvariant())
        {
            case "LABEL":
            case "REM":
                return null;

            case "WRITE":
            {
                var parts = SplitTwo(args);
                var (deviceKey, addressText) = SplitDevice(parts.Item1);
                var value = (ushort)(Eval(parts.Item2) & 0xFFFF);
                if (deviceKey is not null)
                {
                    _session.DeviceWrite(deviceKey, addressText, value);
                    Emit($"WRITE {deviceKey}:{addressText} <- {value} (0x{value:X4}) -> 仅该设备");
                }
                else if (_session.GetDevice() is { } dev)
                {
                    _session.DeviceWrite(null, addressText, value);
                    if (TryParseDWordOffset(addressText, out var legacyOffset))
                        _session.Memory.Set(legacyOffset, value);
                    Emit($"WRITE {addressText} <- {value} (0x{value:X4}) -> 当前 PLC ({dev.ProtocolKey})");
                }
                else
                {
                    var offset = ParseAddress(addressText);
                    _session.ScriptWriteWord(offset, value);
                    Emit($"WRITE D{offset} <- {value} (0x{value:X4}) [兼容模式]");
                }
                return null;
            }

            case "READ":
            {
                var parts = SplitTwo(args);
                var (deviceKey, addressText) = SplitDevice(parts.Item1);
                var value = deviceKey is not null
                    ? _session.DeviceRead(deviceKey, addressText)
                    : _session.GetDevice() is not null
                        ? _session.DeviceRead(null, addressText)
                        : _session.ScriptReadWord(ParseAddress(addressText));
                _variables[NormalizeVar(parts.Item2)] = value;
                Emit($"READ {parts.Item1} = {value} (0x{value:X4}) -> {parts.Item2}");
                return null;
            }

            case "SET":
            {
                var match = Regex.Match(args, @"^(\$?\w+)\s*=\s*(.+)$");
                if (!match.Success) throw new FormatException("SET 语法：$变量 = 表达式");
                _variables[NormalizeVar(match.Groups[1].Value)] = Eval(match.Groups[2].Value);
                return null;
            }

            case "SLEEP":
            case "WAIT":
                await Task.Delay(Math.Clamp((int)Eval(args), 0, 60_000), token);
                return null;

            case "WAIT_UNTIL":
            {
                var match = Regex.Match(args, @"^(\S+)\s*(>=|<=|==|!=|>|<)\s*(\S+)(?:\s+(\d+))?$");
                if (!match.Success) throw new FormatException("WAIT_UNTIL 语法：<地址/点位> <比较符> <值> [超时ms]");
                var addrText = match.Groups[1].Value;
                var op = match.Groups[2].Value;
                var expected = Eval(match.Groups[3].Value);
                var timeout = match.Groups[4].Success ? int.Parse(match.Groups[4].Value) : 5000;
                var deadline = DateTime.UtcNow.AddMilliseconds(timeout);
                var useDevice = _session.GetDevice() is not null;
                var offset = useDevice ? 0 : ParseAddress(addrText);
                while (!token.IsCancellationRequested)
                {
                    var current = useDevice ? _session.DeviceRead(null, addrText) : _session.ScriptReadWord(offset);
                    if (Compare(current, op, expected))
                    {
                        Emit($"WAIT_UNTIL {addrText} {op} {expected} 满足");
                        return null;
                    }
                    if (DateTime.UtcNow >= deadline) { Emit($"WAIT_UNTIL {addrText} 超时（{timeout}ms）"); return null; }
                    await Task.Delay(50, token);
                }
                return null;
            }

            case "GOTO":
                return JumpTo(args.Split(' ')[0], labels);

            case "IF":
            {
                var match = Regex.Match(args, @"^(.+?)\s*(>=|<=|==|!=|>|<)\s*(.+?)\s+GOTO\s+(\S+)$", RegexOptions.IgnoreCase);
                if (!match.Success) throw new FormatException("IF 语法：<表达式> <比较符> <表达式> GOTO <标签>");
                return Compare(Eval(match.Groups[1].Value), match.Groups[2].Value, Eval(match.Groups[3].Value))
                    ? JumpTo(match.Groups[4].Value, labels)
                    : null;
            }

            case "LOG":
                Emit("[脚本] " + Interpolate(args));
                return null;

            case "TRIGGER":
                _session.ManualTrigger((ushort)(Eval(args) & 0xFFFF));
                Emit($"TRIGGER 工位 {Eval(args)}");
                return null;

            case "SCENARIO":
                _session.SetScenario(Enum.TryParse<ScenarioKind>(args, true, out var scenario) ? scenario : ScenarioKind.OK);
                Emit($"SCENARIO -> {args}");
                return null;

            case "FAULT":
                _session.SetFault(Enum.TryParse<FaultKind>(args, true, out var fault) ? fault : FaultKind.None);
                Emit($"FAULT -> {args}");
                return null;

            case "RESET":
                for (var i = 0; i < _session.Memory.WordCount; i++) _session.Memory.Set(i, 0);
                Emit("RESET 统一字镜像已清零");
                return null;

            case "PUSH":
                _session.PushProductCodes();
                Emit("PUSH 产品码区段已推送");
                return null;

            case "DUMP":
            {
                var parts = SplitTwo(args);
                var offset = ParseAddress(parts.Item1);
                var count = Math.Clamp((int)Eval(parts.Item2), 1, 64);
                var words = _session.Memory.GetRange(offset, count);
                Emit($"DUMP D{offset}..D{offset + count - 1}: " + string.Join(" ", words.Select(w => w.ToString("X4"))));
                return null;
            }

            case "END":
            case "STOP":
                return null;

            default:
                throw new FormatException($"未知指令 {command}");
        }
    }

    private static int JumpTo(string label, Dictionary<string, int> labels)
    {
        if (!labels.TryGetValue(label, out var index)) throw new FormatException($"找不到标签 {label}");
        return index;
    }

    private static (string, string) SplitTwo(string args)
    {
        var parts = args.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) throw new FormatException($"需要两个参数：{args}");
        return (parts[0], parts[1]);
    }

    private static string NormalizeVar(string name) => name.StartsWith('$') ? name[1..] : name;

    /// <summary>识别 "设备key:原生地址"；只有前缀确实是已注册设备时才拆分，避免误伤 A9:100 这类地址。</summary>
    private (string? Device, string Address) SplitDevice(string text)
    {
        var colon = text.IndexOf(':');
        if (colon > 0 && _session.GetDevice(text[..colon]) is not null)
            return (text[..colon], text[(colon + 1)..]);
        return (null, text);
    }

    private static bool TryParseDWordOffset(string text, out int offset)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith('D') || trimmed.StartsWith('d')) trimmed = trimmed[1..];
        return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out offset) && offset >= 0;
    }

    private static int ParseAddress(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith('D') || trimmed.StartsWith('d')) trimmed = trimmed[1..];
        if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset) || offset < 0)
            throw new FormatException($"地址无效：{text}（示例 D3010 或 3010）");
        return offset;
    }

    private static bool Compare(long left, string op, long right) => op switch
    {
        ">" => left > right,
        "<" => left < right,
        ">=" => left >= right,
        "<=" => left <= right,
        "==" => left == right,
        "!=" => left != right,
        _ => false
    };

    private string Interpolate(string text) => Regex.Replace(text, @"\$(\w+)", m =>
        _variables.TryGetValue(m.Groups[1].Value, out var value) ? value.ToString() : m.Value);

    // ---- 表达式解析：数字 / $变量 / D地址 / 四则运算 / 括号 ----
    private string _expression = "";
    private int _position;

    private long Eval(string expression)
    {
        _expression = expression;
        _position = 0;
        var value = ParseAddSub();
        SkipSpaces();
        if (_position < _expression.Length) throw new FormatException($"表达式无法解析：{expression}");
        return value;
    }

    private long ParseAddSub()
    {
        var value = ParseMulDiv();
        while (true)
        {
            SkipSpaces();
            if (Peek() is not ('+' or '-')) return value;
            var op = _expression[_position++];
            var right = ParseMulDiv();
            value = op == '+' ? value + right : value - right;
        }
    }

    private long ParseMulDiv()
    {
        var value = ParseAtom();
        while (true)
        {
            SkipSpaces();
            if (Peek() is not ('*' or '/' or '%')) return value;
            var op = _expression[_position++];
            var right = ParseAtom();
            value = op switch
            {
                '*' => value * right,
                '/' => right == 0 ? 0 : value / right,
                _ => right == 0 ? 0 : value % right
            };
        }
    }

    private long ParseAtom()
    {
        SkipSpaces();
        if (Peek() == '-') { _position++; return -ParseAtom(); }
        if (Peek() == '(')
        {
            _position++;
            var value = ParseAddSub();
            SkipSpaces();
            if (Peek() != ')') throw new FormatException("缺少右括号");
            _position++;
            return value;
        }
        if (Peek() == '$')
        {
            _position++;
            var start = _position;
            while (_position < _expression.Length && (char.IsLetterOrDigit(_expression[_position]) || _expression[_position] == '_')) _position++;
            var name = _expression[start.._position];
            return _variables.TryGetValue(name, out var value) ? value : 0;
        }
        if (char.ToUpperInvariant(Peek()) == 'D' && _position + 1 < _expression.Length && char.IsDigit(_expression[_position + 1]))
        {
            var start = _position;
            _position++;
            while (_position < _expression.Length && char.IsDigit(_expression[_position])) _position++;
            return _session.ScriptReadWord(ParseAddress(_expression[start.._position]));
        }
        var digitStart = _position;
        while (_position < _expression.Length && char.IsDigit(_expression[_position])) _position++;
        if (digitStart == _position) throw new FormatException($"表达式在位置 {_position} 处无效：{_expression}");
        return long.Parse(_expression[digitStart.._position], CultureInfo.InvariantCulture);
    }

    private char Peek() => _position < _expression.Length ? _expression[_position] : '\0';

    private void SkipSpaces()
    {
        while (_position < _expression.Length && char.IsWhiteSpace(_expression[_position])) _position++;
    }

    private void Emit(string message) => Log?.Invoke($"{DateTime.Now:HH:mm:ss.fff} [script] {message}");

    public void Dispose()
    {
        Stop();
        _cts?.Dispose();
    }
}
