namespace McSimulator;

public enum ServoPreset { QD77MS4, RD77MS2 }
public enum LampMode { Toggle, On, Off }

/// <summary>One simulated axis on module U1. Values are synthetic, in raw monitor units.</summary>
public sealed class ServoStation
{
    private readonly TimeProvider clock;
    private readonly long epoch;
    private volatile LampMode mode;
    public ServoPreset Preset { get; }
    public int BaseAddress => Preset == ServoPreset.QD77MS4 ? 800 : 2400;
    public LampMode Mode
    {
        get => mode;
        set => mode = Enum.IsDefined(value) ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }
    public bool LampsOn => Mode switch
    {
        LampMode.On => true,
        LampMode.Off => false,
        _ => clock.GetElapsedTime(epoch).Ticks / (2 * TimeSpan.TicksPerSecond) % 2 == 0
    };

    public ServoStation(ServoPreset preset, TimeProvider? time = null)
    {
        if (!Enum.IsDefined(preset)) throw new ArgumentOutOfRangeException(nameof(preset));
        Preset = preset;
        clock = time ?? TimeProvider.System;
        epoch = clock.GetTimestamp();
    }

    public ushort[] ReadBuffer(int address, int count)
    {
        if (count is < 1 or > 100 || address < BaseAddress || address > BaseAddress + 100 - count)
            throw new ArgumentOutOfRangeException(nameof(address), "U1 축 1의 100워드 범위를 확인하세요.");
        bool q = Preset == ServoPreset.QD77MS4;
        bool on = LampsOn;
        Span<ushort> words = stackalloc ushort[100];
        words.Clear();
        Pair(words, 0, q ? 123456 : -123456);
        Pair(words, 10, 34567);
        Pair(words, 12, -12345);
        Pair(words, 18, 234567);
        words[6] = 37;
        words[7] = 12;
        if (on)
        {
            words[16] = 0x0043;
            words[17] = q ? (ushort)0x0014 : (ushort)0x2014;
            words[77] = 0x1003;
        }
        words[56] = unchecked((ushort)-123);
        words[76] = 0xA55A;
        words[79] = 42;
        words[80] = 67;
        words[88] = 91;
        return words.Slice(address - BaseAddress, count).ToArray();
    }

    private static void Pair(Span<ushort> output, int offset, int value)
    {
        output[offset] = unchecked((ushort)value);
        output[offset + 1] = unchecked((ushort)(value >> 16));
    }

    public ushort[] ReadX(uint address, int count)
    {
        if (count is < 1 or > 3584 || (ulong)address + (uint)count > 0x1000000)
            throw new ArgumentOutOfRangeException(nameof(count));
        var result = new ushort[count];
        if (LampsOn)
        {
            for (uint i = 0; i < count; i++)
                if (Preset == ServoPreset.QD77MS4 ? address + i is 0x18 or 0x1c : address + i == 0x20)
                    result[i] = 1;
        }
        return result;
    }
}
