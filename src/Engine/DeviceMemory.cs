using System.Diagnostics;
using System.Globalization;
using System.Buffers.Binary;

namespace McSimulator;

internal readonly record struct Device(byte Code, uint Index, ushort? Module = null)
{
    internal bool IsBit => Code is 0x90 or 0x91 or 0x92 or 0x9c or 0x9d or 0xa0;
    internal bool Valid => IsBit || Code is 0xa8 or 0xa9 or 0xb0 or 0xb4;
    private static readonly Dictionary<string,byte> Codes = new()
    {
        ["SM"]=0x91, ["SD"]=0xa9,
        ["M"]=0x90, ["L"]=0x92, ["X"]=0x9c, ["Y"]=0x9d,
        ["B"]=0xa0, ["D"]=0xa8, ["ZR"]=0xb0, ["W"]=0xb4
    };

    internal static Device Parse(string address)
    {
        var text = address.Trim().ToUpperInvariant();
        if (text.StartsWith('U'))
        {
            int split = text.IndexOf(@"\G", StringComparison.Ordinal);
            if (split is >= 2 and <= 4 &&
                ushort.TryParse(text.AsSpan(1,split-1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort module) &&
                uint.TryParse(text.AsSpan(split+2), NumberStyles.None, CultureInfo.InvariantCulture, out uint head) &&
                !text.AsSpan(split+2).ContainsAnyExceptInRange('0','9'))
                return new(0xab,head,module);
            throw new FormatException(@"모듈 주소 예시 U1\G800");
        }
        int prefix = text.Length > 1 && text[..2] is "ZR" or "SD" or "SM" ? 2 : 1;
        if (text.Length <= prefix || !Codes.TryGetValue(text[..prefix], out var code))
            throw new FormatException("지원하지 않는 주소입니다.");
        bool hex = code is 0x9c or 0x9d or 0xa0 or 0xb4;
        var digits = text.AsSpan(prefix);
        if (digits.ContainsAnyExcept(hex ? "0123456789ABCDEF" : "0123456789") ||
            !uint.TryParse(digits, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
            CultureInfo.InvariantCulture, out var index))
            throw new FormatException("디바이스 번호를 확인하세요.");
        return new(code, index);
    }

    public override string ToString()
    {
        if (Module is ushort module) return FormattableString.Invariant($@"U{module:X}\G{Index}");
        byte key = Code;
        return Codes.First(p => p.Value == key).Key + Index.ToString(
            Code is 0x9c or 0x9d or 0xa0 or 0xb4 ? "X" : "D", CultureInfo.InvariantCulture);
    }
}

public sealed class DeviceMemory
{
    private readonly Dictionary<Device,ushort> cells = [];
    private readonly Stopwatch timer = Stopwatch.StartNew();
    private bool demo;
    public bool Demo
    {
        get { lock (cells) return demo; }
        set { lock (cells) { if (demo != value) timer.Restart(); demo = value; } }
    }

    public ushort Get(string address)
    {
        var device = Device.Parse(address);
        lock (cells) return Value(device, timer.ElapsedMilliseconds / 1000);
    }

    private ushort Value(Device d, long seconds)
    {
        if (cells.TryGetValue(d, out var v)) return v;
        // Diagnostic devices are stable even when ordinary demo counters are enabled.
        if (d.Module!=null || !demo || d.Code is 0x91 or 0xa9) return 0;
        if (d.IsBit) return (ushort)(((d.Index + seconds / 2) & 1) == 0 ? 1 : 0);
        if (d.Index < 6) return BinaryPrimitives.ReadUInt16LittleEndian("HELLO WORLD\0"u8[((int)d.Index * 2)..]);
        return unchecked((ushort)(d.Index + seconds));
    }

    public void Set(string address, ushort value) => Write(Device.Parse(address), [value]);

    public void SetMany(IReadOnlyDictionary<string, ushort> values)
    {
        var batch = new Dictionary<Device, ushort>();
        foreach (var (key, value) in values)
        {
            var d = Device.Parse(key);
            if (d.IsBit && value > 1 || !batch.TryAdd(d,value))
                throw new ArgumentException("비트 값이나 중복 주소를 확인하세요.");
        }
        lock (cells)
        {
            if (cells.Count + batch.Keys.Count(k => !cells.ContainsKey(k)) > 262144)
                throw new InvalidOperationException("가상 메모리 한도에 도달했습니다.");
            foreach (var (key, value) in batch) cells[key] = value;
        }
    }
    internal Dictionary<string,ushort> Export()
    {
        lock (cells) return cells.ToDictionary(pair => pair.Key.ToString(), pair => pair.Value);
    }

    internal void Replace(IReadOnlyDictionary<string,ushort> values)
    {
        var validated = new DeviceMemory();
        validated.SetMany(values);
        lock (cells)
        {
            cells.Clear();
            foreach (var pair in validated.cells) cells.Add(pair.Key,pair.Value);
            timer.Restart();
        }
    }

    public void Clear() { lock (cells) { cells.Clear(); timer.Restart(); } }

    internal ushort[] Read(Device first, int count)
    {
        var result = new ushort[count];
        lock (cells)
        {
            long t = timer.ElapsedMilliseconds / 1000;
            for (uint i = 0; i < count; i++) result[i] = Value(first with { Index = first.Index + i }, t);
        }
        return result;
    }

    internal void Write(Device first, ReadOnlySpan<ushort> values)
    {
        if (first.IsBit && values.ContainsAnyExcept((ushort)0, (ushort)1))
            throw new ArgumentException("비트는 0 또는 1만 허용합니다.");
        lock (cells)
        {
            int added = 0;
            for (uint i = 0; i < values.Length; i++)
                if (!cells.ContainsKey(first with { Index = first.Index + i })) added++;
            if (cells.Count + added > 262144) throw new InvalidOperationException("가상 메모리 한도에 도달했습니다.");
            for (uint i = 0; i < values.Length; i++) cells[first with { Index = first.Index + i }] = values[(int)i];
        }
    }
}
