namespace PlcSim.Core;

/// <summary>
/// 与协议无关的统一字镜像：逻辑 D 区 ushort[WordCount]。
/// 行为引擎只操作这里，适配器负责把字偏移翻译成各 PLC 的原生地址。
/// </summary>
public sealed class PlcMemory
{
    private readonly object _gate = new();
    private readonly ushort[] _words;

    public event Action<int, ushort, ushort>? Changed;

    public PlcMemory(int wordCount = 65536) => _words = new ushort[wordCount];

    public int WordCount => _words.Length;

    public ushort Get(int offset)
    {
        lock (_gate) return _words[offset];
    }

    public void Set(int offset, ushort value)
    {
        ushort old;
        lock (_gate)
        {
            old = _words[offset];
            _words[offset] = value;
        }
        if (old != value) Changed?.Invoke(offset, old, value);
    }

    public ushort[] GetRange(int start, int count)
    {
        var buf = new ushort[count];
        lock (_gate) Array.Copy(_words, start, buf, 0, count);
        return buf;
    }

    public void SetRange(int start, ushort[] values)
    {
        lock (_gate) Array.Copy(values, 0, _words, start, values.Length);
        for (var i = 0; i < values.Length; i++) Changed?.Invoke(start + i, 0, values[i]);
    }

    public byte[] GetBytes(int start, int wordCount, WordByteOrder order)
    {
        var words = GetRange(start, wordCount);
        var bytes = new byte[wordCount * 2];
        for (var i = 0; i < wordCount; i++)
        {
            if (order == WordByteOrder.BigEndian)
            {
                bytes[i * 2] = (byte)(words[i] >> 8);
                bytes[i * 2 + 1] = (byte)words[i];
            }
            else
            {
                bytes[i * 2] = (byte)words[i];
                bytes[i * 2 + 1] = (byte)(words[i] >> 8);
            }
        }
        return bytes;
    }

    /// <summary>按协议的字节序把服务端数据池的原始字节合并回镜像。</summary>
    public void SetBytes(int start, byte[] bytes, WordByteOrder order)
    {
        var count = bytes.Length / 2;
        for (var i = 0; i < count; i++)
        {
            var a = bytes[i * 2];
            var b = bytes[i * 2 + 1];
            var value = order == WordByteOrder.BigEndian
                ? (ushort)((a << 8) | b)
                : (ushort)((b << 8) | a);
            Set(start + i, value);
        }
    }

    /// <summary>写入产品码：STRING[49] 每元素 50 字节 = 25 个 UTF-16 字符，字内小端 CDAB。</summary>
    public void WriteProductCode(int startWord, int slot, string code)
    {
        var element = new char[25];
        var chars = code.Take(25).ToArray();
        Array.Copy(chars, element, chars.Length);
        var bytes = System.Text.Encoding.Unicode.GetBytes(element);
        for (var i = 0; i < 25; i++)
        {
            var lo = bytes[i * 2];
            var hi = bytes[i * 2 + 1];
            Set(startWord + slot * 25 + i, (ushort)((lo << 8) | hi));
        }
    }
}
