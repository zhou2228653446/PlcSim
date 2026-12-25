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

    public IReadOnlyDictionary<string, int> AreaSizes
    {
        get
        {
            lock (_gate) return _areas.ToDictionary(kv => kv.Key, kv => kv.Value.Length, StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            foreach (var words in _areas.Values) Array.Clear(words);
        }
    }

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

    public void EnsureArea(string area, int minWords = 4096)
    {
        lock (_gate)
        {
            if (!_areas.TryGetValue(area, out var words))
            {
                _areas[area] = new ushort[Math.Max(minWords, 16)];
                return;
            }
            if (words.Length < minWords)
            {
                var grown = new ushort[minWords];
                Array.Copy(words, grown, words.Length);
                _areas[area] = grown;
            }
        }
    }

    public void ResetAreas(Dictionary<string, int> areas)
    {
        lock (_gate)
        {
            _areas.Clear();
            foreach (var (area, words) in areas)
                _areas[area] = new ushort[Math.Max(words, 16)];
            if (_areas.Count == 0) _areas["DM"] = new ushort[_defaultWords];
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

    /// <summary>STRING 读取：与 WriteString 对称。</summary>
    public string ReadString(string area, int offset, int charCount, bool utf16 = false)
    {
        if (utf16)
        {
            var chars = new char[charCount];
            for (var i = 0; i < charCount; i++)
                chars[i] = (char)ReadWord(area, offset + i);
            return new string(chars).TrimEnd('\0');
        }
        var wordCount = charCount / 2 + charCount % 2;
        var bytes = new byte[wordCount * 2];
        for (var i = 0; i < wordCount; i++)
        {
            var word = ReadWord(area, offset + i);
            bytes[i * 2] = (byte)(word & 0xFF);
            bytes[i * 2 + 1] = (byte)(word >> 8);
        }
        return Encoding.ASCII.GetString(bytes, 0, Math.Min(charCount, bytes.Length)).TrimEnd('\0');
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

    /// <summary>计算按字偏移后的原生地址（供多工位 FlushRange 等使用）。</summary>
    public string NativeAddressWithWordShift(PlcAddress address, int wordShift)
    {
        var raw = NativeAddress(address);
        if (wordShift == 0) return raw;
        var nativeDelta = wordShift * (Adapter?.LengthUnit == ReadLengthUnit.Byte ? 2 : Math.Max(1, AddressScale));
        return Regex.Replace(raw, @"\d+$", m =>
            (int.Parse(m.Value, CultureInfo.InvariantCulture) + nativeDelta).ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>只把本设备这一条地址写到自己的协议数据池，不再广播到其它设备。</summary>
    private void PushToAdapter(PlcAddress address)
    {
        var adapter = Adapter;
        if (adapter is null || !adapter.IsStarted) return;
        if (address.Kind == PlcAreaKind.Bit)
        {
            var bitValue = Space.ReadBit(address.Area, address.Offset, Math.Max(0, address.Bit));
            if (adapter.WriteBool(NativeAddress(address), bitValue).Ok) return;
        }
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
        if (address.Kind == PlcAreaKind.Bit)
        {
            var br = adapter.ReadBool(NativeAddress(address));
            if (br.Ok)
            {
                Space.WriteBit(address.Area, address.Offset, Math.Max(0, address.Bit), br.Value);
                return;
            }
        }
        var result = adapter.ReadRaw(NativeAddress(address), adapter.LengthForWords(1));
        if (!result.Ok || result.Value is not { Length: >= 2 }) return;
        var bytes = result.Value;
        var word = adapter.Order == WordByteOrder.BigEndian
            ? (ushort)((bytes[0] << 8) | bytes[1])
            : (ushort)((bytes[1] << 8) | bytes[0]);
        Space.WriteWord(address.Area, address.Offset, word);
    }

    /// <summary>按指定数据类型读取当前 PLC 点位或原生地址（bool/uint16/int16/uint32/int32/float/string）。</summary>
    public object ReadTyped(string pointOrAddress, string dataType, int length = 16)
    {
        var address = Resolve(pointOrAddress);
        var kind = (dataType ?? "uint16").Trim().ToLowerInvariant();
        var adapter = Adapter;

        if (kind == "bool")
        {
            if (address.Kind == PlcAreaKind.Bit)
            {
                PullFromAdapter(pointOrAddress);
                return Space.ReadBit(address.Area, address.Offset, Math.Max(0, address.Bit));
            }
            if (adapter is { IsStarted: true })
            {
                var br = adapter.ReadBool(NativeAddress(address));
                if (br.Ok) return br.Value;
            }
            PullFromAdapter(pointOrAddress);
            return Space.ReadWord(address.Area, address.Offset) != 0;
        }

        if (kind == "string")
        {
            var byteLen = Math.Clamp(length, 1, 128);
            var wordCount = (byteLen + 1) / 2;
            byte[] rawBytes;
            if (adapter is { IsStarted: true })
            {
                var reqLen = adapter.LengthUnit == ReadLengthUnit.Byte ? (ushort)byteLen : (ushort)wordCount;
                var rr = adapter.ReadRaw(NativeAddress(address), reqLen);
                if (rr.Ok && rr.Value is { Length: > 0 } data)
                {
                    var padded = data.Length % 2 == 0 ? data : data.Concat(new byte[] { 0 }).ToArray();
                    Space.WriteBytes(address with { Length = padded.Length / 2 }, padded);
                    rawBytes = data;
                }
                else
                {
                    rawBytes = Space.ReadBytes(address with { Length = wordCount });
                }
            }
            else
            {
                rawBytes = Space.ReadBytes(address with { Length = wordCount });
            }
            return Encoding.ASCII.GetString(rawBytes, 0, Math.Min(byteLen, rawBytes.Length)).TrimEnd('\0');
        }

        var words = kind is "uint32" or "int32" or "float" ? 2 : 1;
        if (adapter is { IsStarted: true })
        {
            var rr = adapter.ReadRaw(NativeAddress(address), adapter.LengthForWords(words));
            if (rr.Ok && rr.Value is { Length: >= 2 } data && data.Length >= words * 2)
                Space.WriteBytes(address with { Length = words }, data);
        }

        return kind switch
        {
            "uint16" or "word" or "ushort" => Space.ReadWord(address.Area, address.Offset),
            "int16" or "short" => unchecked((short)Space.ReadWord(address.Area, address.Offset)),
            "uint32" or "dword" or "uint" => Space.ReadDWord(address.Area, address.Offset),
            "int32" or "int" => unchecked((int)Space.ReadDWord(address.Area, address.Offset)),
            "float" or "real" => Space.ReadReal(address.Area, address.Offset),
            _ => throw new ArgumentException($"不支持的数据类型：{dataType}（支持 uint16/int16/uint32/int32/float/bool/string）")
        };
    }

    /// <summary>按指定数据类型写入当前 PLC 点位或原生地址，并同步推送至在线协议数据池。</summary>
    public object WriteTyped(string pointOrAddress, string dataType, string valueText, int length = 16)
    {
        var address = Resolve(pointOrAddress);
        var kind = (dataType ?? "uint16").Trim().ToLowerInvariant();
        var adapter = Adapter;
        var text = (valueText ?? "").Trim();

        if (kind == "bool")
        {
            var flag = text.Equals("true", StringComparison.OrdinalIgnoreCase)
                       || text == "1"
                       || text.Equals("on", StringComparison.OrdinalIgnoreCase);
            if (address.Kind == PlcAreaKind.Bit)
                Space.WriteBit(address.Area, address.Offset, Math.Max(0, address.Bit), flag);
            else
                Space.WriteWord(address.Area, address.Offset, flag ? (ushort)1 : (ushort)0);

            if (adapter is { IsStarted: true })
            {
                if (!adapter.WriteBool(NativeAddress(address), flag).Ok)
                    PushToAdapter(address);
            }
            return flag;
        }

        if (kind == "string")
        {
            var byteLen = Math.Clamp(Math.Max(length, Encoding.ASCII.GetByteCount(text)), 1, 128);
            var paddedLen = byteLen % 2 == 0 ? byteLen : byteLen + 1;
            var rawBytes = new byte[paddedLen];
            var src = Encoding.ASCII.GetBytes(text);
            Array.Copy(src, rawBytes, Math.Min(src.Length, paddedLen));
            Space.WriteBytes(address with { Length = paddedLen / 2 }, rawBytes);
            if (adapter is { IsStarted: true })
                adapter.WriteRaw(NativeAddress(address), rawBytes);
            return text;
        }

        object written;
        int words;
        switch (kind)
        {
            case "uint16" or "word" or "ushort":
            {
                var v = ParseUInt64(text);
                if (v > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(valueText), "uint16 范围为 0-65535");
                var u16 = (ushort)v;
                Space.WriteWord(address.Area, address.Offset, u16);
                written = u16;
                words = 1;
                break;
            }
            case "int16" or "short":
            {
                var s16 = checked((short)ParseInt64(text));
                Space.WriteWord(address.Area, address.Offset, unchecked((ushort)s16));
                written = s16;
                words = 1;
                break;
            }
            case "uint32" or "dword" or "uint":
            {
                var v = ParseUInt64(text);
                if (v > uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(valueText), "uint32 越界");
                var u32 = (uint)v;
                Space.WriteDWord(address.Area, address.Offset, u32);
                written = u32;
                words = 2;
                break;
            }
            case "int32" or "int":
            {
                var i32 = checked((int)ParseInt64(text));
                Space.WriteDWord(address.Area, address.Offset, unchecked((uint)i32));
                written = i32;
                words = 2;
                break;
            }
            case "float" or "real":
            {
                var f32 = float.Parse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture);
                Space.WriteReal(address.Area, address.Offset, f32);
                written = f32;
                words = 2;
                break;
            }
            default:
                throw new ArgumentException($"不支持的数据类型：{dataType}（支持 uint16/int16/uint32/int32/float/bool/string）");
        }

        if (adapter is { IsStarted: true })
        {
            var bytes = Space.ReadBytes(address with { Length = words });
            adapter.WriteRaw(NativeAddress(address), bytes);
        }
        return written;
    }

    private static ulong ParseUInt64(string text) =>
        text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.Parse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : ulong.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);

    private static long ParseInt64(string text) =>
        text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToInt64(text[2..], 16)
            : long.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);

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
        adapter.WriteRaw(NativeAddressWithWordShift(address, slot * 25), bytes);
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

    public void Clear()
    {
        Space.Clear();
        foreach (var address in PointMap.Values) PushToAdapter(address);
    }

    public IReadOnlyList<KeyValuePair<string, PlcAddress>> Points => PointMap.ToList();
}
