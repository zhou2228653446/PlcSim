using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PlcSim.Core;

public enum PlcAreaKind { Bit, Byte, Word, DWord, Real, String, Tag }

/// <summary>
/// 带区类型的原生地址：D3000 / D100.05 / DB1.DBW6020 / M100.3 / A9:100 / 3000。
/// Raw 保留配置里写的原始字符串，直接作为 HSL 的原生地址使用，不再统一套 D 区模板。
/// </summary>
public sealed record PlcAddress
{
    public required string Area { get; init; }
    public required int Offset { get; init; }
    public int Bit { get; init; } = -1;
    public int Length { get; init; } = 1;
    public PlcAreaKind Kind { get; init; } = PlcAreaKind.Word;
    public string Raw { get; init; } = "";

    public static PlcAddress Parse(string text)
    {
        var raw = text.Trim();
        if (raw.Length == 0) throw new FormatException("地址不能为空");

        var bitMatch = Regex.Match(raw, @"^(?<prefix>.*?)(?<offset>\d+)\.(?<bit>\d+)$");
        if (bitMatch.Success)
        {
            var prefix = bitMatch.Groups["prefix"].Value;
            return new PlcAddress
            {
                Area = NormalizeArea(prefix, raw),
                Offset = int.Parse(bitMatch.Groups["offset"].Value, CultureInfo.InvariantCulture),
                Bit = int.Parse(bitMatch.Groups["bit"].Value, CultureInfo.InvariantCulture),
                Kind = PlcAreaKind.Bit,
                Raw = raw
            };
        }

        var match = Regex.Match(raw, @"^(?<prefix>.*?)(?<num>\d+)$");
        if (!match.Success) throw new FormatException($"地址无法解析：{raw}");
        var areaText = match.Groups["prefix"].Value;
        var number = int.Parse(match.Groups["num"].Value, CultureInfo.InvariantCulture);
        // Modbus 4x/3x 的 5 位写法换算成 0 基寄存器号
        var offset = number >= 40001 && number < 50000 ? number - 40001 : number;
        return new PlcAddress
        {
            Area = NormalizeArea(areaText, raw),
            Offset = offset,
            Kind = areaText.Contains("DBW", StringComparison.OrdinalIgnoreCase) ? PlcAreaKind.Word : PlcAreaKind.Word,
            Raw = raw
        };
    }

    private static string NormalizeArea(string prefix, string raw)
    {
        var cleaned = prefix.TrimEnd('.', ':', '.');
        if (cleaned.StartsWith("DB", StringComparison.OrdinalIgnoreCase))
        {
            var db = Regex.Match(cleaned, @"^DB\d+", RegexOptions.IgnoreCase);
            if (db.Success) return db.Value.ToUpperInvariant();
        }
        if (cleaned.Length == 0)
            return raw.Length >= 5 && raw.All(char.IsDigit) ? "Holding" : "Holding";
        return cleaned.ToUpperInvariant();
    }
}

/// <summary>单台 PLC 的独立地址空间：按区名分区，支持位 / 字节 / 字 / 双字 / REAL / STRING。</summary>
public sealed class DeviceAddressSpace
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ushort[]> _areas = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _defaultWords;

    public WordByteOrder Order { get; set; } = WordByteOrder.BigEndian;

    public DeviceAddressSpace(Dictionary<string, int>? areas = null, int defaultWords = 8192)
    {
        _defaultWords = defaultWords;
        if (areas is not null)
            foreach (var (area, words) in areas)
                _areas[area] = new ushort[Math.Max(words, 16)];
        if (_areas.Count == 0) _areas["DM"] = new ushort[defaultWords];
    }

    public IReadOnlyCollection<string> Areas => _areas.Keys;

    private ushort[] GetArea(string area)
    {
        lock (_gate)
        {
            if (!_areas.TryGetValue(area, out var words))
            {
                words = new ushort[_defaultWords];
                _areas[area] = words;
            }
            return words;
        }
    }

    private static void Ensure(ref ushort[] words, int offset)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (offset < words.Length) return;
        var grown = new ushort[Math.Max(offset + 1, words.Length * 2)];
        Array.Copy(words, grown, words.Length);
        words = grown;
    }

    public ushort ReadWord(string area, int offset)
    {
        lock (_gate)
        {
            var words = GetArea(area);
            Ensure(ref words, offset);
            _areas[area] = words;
            return words[offset];
        }
    }

    public void WriteWord(string area, int offset, ushort value)
    {
        lock (_gate)
        {
            var words = GetArea(area);
            Ensure(ref words, offset);
            words[offset] = value;
            _areas[area] = words;
        }
    }

    public bool ReadBit(string area, int offset, int bit) =>
        (ReadWord(area, offset) & (1 << bit)) != 0;

    public void WriteBit(string area, int offset, int bit, bool value)
    {
        var current = ReadWord(area, offset);
        var mask = (ushort)(1 << bit);
        WriteWord(area, offset, value ? (ushort)(current | mask) : (ushort)(current & ~mask));
    }

    public uint ReadDWord(string area, int offset)
    {
        var low = ReadWord(area, offset);
        var high = ReadWord(area, offset + 1);
        return Order == WordByteOrder.BigEndian
            ? (uint)((low << 16) | high)
            : (uint)((high << 16) | low);
    }

    public void WriteDWord(string area, int offset, uint value)
    {
        var low = (ushort)(value & 0xFFFF);
        var high = (ushort)(value >> 16);
        if (Order == WordByteOrder.BigEndian) { WriteWord(area, offset, high); WriteWord(area, offset + 1, low); }
        else { WriteWord(area, offset, low); WriteWord(area, offset + 1, high); }
    }

    public float ReadReal(string area, int offset) =>
        BitConverter.Int32BitsToSingle(unchecked((int)ReadDWord(area, offset)));

    public void WriteReal(string area, int offset, float value) =>
        WriteDWord(area, offset, unchecked((uint)BitConverter.SingleToInt32Bits(value)));

    /// <summary>STRING：每字放两个 ASCII 字符，或按 UTF-16 一字一字符。</summary>
    public void WriteString(string area, int offset, string text, int charCount, bool utf16 = false)
    {
        if (utf16)
        {
            for (var i = 0; i < charCount; i++)
                WriteWord(area, offset + i, i < text.Length ? text[i] : (ushort)0);
            return;
        }
        var bytes = Encoding.ASCII.GetBytes(text);
        for (var i = 0; i < charCount / 2 + charCount % 2; i++)
        {
            var low = i * 2 < bytes.Length ? bytes[i * 2] : (byte)0;
            var high = i * 2 + 1 < bytes.Length ? bytes[i * 2 + 1] : (byte)0;
            WriteWord(area, offset + i, (ushort)((high << 8) | low));
        }
    }

    public byte[] ReadBytes(PlcAddress address)
    {
        var count = Math.Max(1, address.Length);
        var bytes = new byte[count * 2];
        for (var i = 0; i < count; i++)
        {
            var word = ReadWord(address.Area, address.Offset + i);
            if (Order == WordByteOrder.BigEndian)
            {
                bytes[i * 2] = (byte)(word >> 8);
                bytes[i * 2 + 1] = (byte)word;
            }
            else
            {
                bytes[i * 2] = (byte)word;
                bytes[i * 2 + 1] = (byte)(word >> 8);
            }
        }
        return bytes;
    }

    public void WriteBytes(PlcAddress address, byte[] data)
    {
        var count = Math.Min(data.Length / 2, Math.Max(1, address.Length));
        for (var i = 0; i < count; i++)
        {
            var a = data[i * 2];
            var b = data[i * 2 + 1];
            var word = Order == WordByteOrder.BigEndian
                ? (ushort)((a << 8) | b)
                : (ushort)((b << 8) | a);
            WriteWord(address.Area, address.Offset + i, word);
        }
    }
}

/// <summary>一台虚拟 PLC：自己的协议通道 + 自己的地址空间 + 自己的点位映射。</summary>
public sealed class PlcDevice
{
    public required string Key { get; init; }
    public string ProtocolKey { get; set; } = "";   // UI 单选切换当前 PLC 协议时需要可写
    public required DeviceAddressSpace Space { get; init; }
    public Dictionary<string, PlcAddress> PointMap { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string AddressTemplate { get; set; } = "D{0}";
    public int AddressScale { get; set; } = 1;
    public string DefaultArea { get; set; } = "DM";
    public IPlcAdapter? Adapter { get; set; }

    public string NativeAddress(PlcAddress address) =>
        !string.IsNullOrEmpty(address.Raw)
            ? address.Raw
            : string.Format(AddressTemplate, address.Offset * AddressScale);

    public PlcAddress Resolve(string pointOrAddress) =>
        PointMap.TryGetValue(pointOrAddress, out var mapped)
            ? mapped
            : PlcAddress.Parse(pointOrAddress);

    public ushort ReadWord(string pointOrAddress)
    {
        var address = Resolve(pointOrAddress);
        if (address.Kind == PlcAreaKind.Bit)
            return ReadWordDirect(address);
        return Space.ReadWord(address.Area, address.Offset);
    }

    private ushort ReadWordDirect(PlcAddress address) =>
        (ushort)(Space.ReadBit(address.Area, address.Offset, Math.Max(0, address.Bit)) ? 1 : 0);

    public void WriteWord(string pointOrAddress, ushort value)
    {
        var address = Resolve(pointOrAddress);
        if (address.Kind == PlcAreaKind.Bit)
        {
            Space.WriteBit(address.Area, address.Offset, Math.Max(0, address.Bit), value != 0);
        }
        else
        {
            Space.WriteWord(address.Area, address.Offset, value);
        }
        PushToAdapter(address);
    }

    /// <summary>只把本设备这一条地址写到自己的协议数据池，不再广播到其它设备。</summary>
    private void PushToAdapter(PlcAddress address)
    {
        var adapter = Adapter;
        if (adapter is null || !adapter.IsStarted) return;
        var bytes = Space.ReadBytes(new PlcAddress
        {
            Area = address.Area,
            Offset = address.Offset,
            Length = 1,
            Raw = NativeAddress(address)
        });
        adapter.WriteRaw(NativeAddress(address), bytes);
    }

    public void PullFromAdapter(string pointOrAddress)
    {
        var adapter = Adapter;
        if (adapter is null || !adapter.IsStarted) return;
        var address = Resolve(pointOrAddress);
        var result = adapter.ReadRaw(NativeAddress(address), adapter.LengthForWords(1));
        if (!result.Ok || result.Value is not { Length: >= 2 }) return;
        var bytes = result.Value;
        var word = adapter.Order == WordByteOrder.BigEndian
            ? (ushort)((bytes[0] << 8) | bytes[1])
            : (ushort)((bytes[1] << 8) | bytes[0]);
        Space.WriteWord(address.Area, address.Offset, word);
    }

    /// <summary>只读写已映射的逻辑点位；缺失点位返回 0 / 忽略写入，行为引擎用它避免伪造地址。</summary>
    public ushort ReadPoint(string name) => PointMap.ContainsKey(name) ? ReadWord(name) : (ushort)0;

    public void WritePoint(string name, ushort value)
    {
        if (PointMap.ContainsKey(name)) WriteWord(name, value);
    }

    /// <summary>兼容旧的 D 区偏移写入：只写本设备，不再广播到其它协议。</summary>
    public void WriteLegacyWord(int offset, ushort value)
    {
        var address = new PlcAddress
        {
            Area = DefaultArea,
            Offset = offset,
            Raw = string.Format(AddressTemplate, offset * AddressScale)
        };
        Space.WriteWord(address.Area, offset, value);
        PushToAdapter(address);
    }

    public ushort ReadLegacyWord(int offset)
    {
        var address = new PlcAddress
        {
            Area = DefaultArea,
            Offset = offset,
            Raw = string.Format(AddressTemplate, offset * AddressScale)
        };
        if (Adapter is { IsStarted: true })
        {
            var result = Adapter.ReadRaw(address.Raw, Adapter.LengthForWords(1));
            if (result.Ok && result.Value is { Length: >= 2 })
            {
                var bytes = result.Value;
                var word = Space.Order == WordByteOrder.BigEndian
                    ? (ushort)((bytes[0] << 8) | bytes[1])
                    : (ushort)((bytes[1] << 8) | bytes[0]);
                Space.WriteWord(address.Area, offset, word);
            }
        }
        return Space.ReadWord(address.Area, offset);
    }

    /// <summary>把一段字一次性推到本设备的协议数据池（产品码等批量写入用）。</summary>
    public void FlushRange(string pointName, int wordCount, int slot = 0)
    {
        if (!PointMap.TryGetValue(pointName, out var address)) return;
        var adapter = Adapter;
        if (adapter is null || !adapter.IsStarted) return;
        var bytes = new byte[wordCount * 2];
        for (var i = 0; i < wordCount; i++)
        {
            var word = Space.ReadWord(address.Area, address.Offset + slot * 25 + i);
            if (Space.Order == WordByteOrder.BigEndian)
            {
                bytes[i * 2] = (byte)(word >> 8);
                bytes[i * 2 + 1] = (byte)word;
            }
            else
            {
                bytes[i * 2] = (byte)word;
                bytes[i * 2 + 1] = (byte)(word >> 8);
            }
        }
        adapter.WriteRaw(NativeAddress(address), bytes);
    }

    /// <summary>STRING[49]：每元素 25 个 UTF-16 字，字内小端 CDAB。</summary>
    public void WriteProductCode(string pointName, int slot, string code)
    {
        if (!PointMap.TryGetValue(pointName, out var address)) return;
        var chars = new char[25];
        var source = code.Take(25).ToArray();
        Array.Copy(source, chars, source.Length);
        var bytes = Encoding.Unicode.GetBytes(chars);
        for (var i = 0; i < 25; i++)
        {
            var low = bytes[i * 2];
            var high = bytes[i * 2 + 1];
            Space.WriteWord(address.Area, address.Offset + slot * 25 + i, (ushort)((low << 8) | high));
        }
        FlushRange(pointName, 25, slot);
    }

    public IReadOnlyList<KeyValuePair<string, PlcAddress>> Points => PointMap.ToList();
}
