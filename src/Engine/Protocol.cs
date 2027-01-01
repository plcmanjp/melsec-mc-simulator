using System.Buffers.Binary;
using System.Text;

namespace McSimulator;

internal static class Protocol
{
    public const int MaxFrame = 4096;
    private static ushort U16(ReadOnlySpan<byte> span) => BinaryPrimitives.ReadUInt16LittleEndian(span);
    private static byte[] Response(ushort end, int size = 0)
    {
        byte[] data = new byte[11 + size];
        data[0] = 0xd0;
        data[3] = data[4] = 0xff;
        data[5] = 3;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(7), (ushort)(size + 2));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(9), end);
        return data;
    }

    internal static byte[] Reply(ReadOnlySpan<byte> frame, DeviceMemory memory, bool iqR,
        bool allowWrite, bool udp, bool forceError, out string label, ServoStation? servo, bool extendedDevices, ReadRules? rules, out (Fault mode,int delay,string reason) decision)
    {
        decision=(Fault.None,0,"invalid");
        label = "REJECT";
        if (frame.Length is < 15 or > MaxFrame ||
            !frame[..7].SequenceEqual((ReadOnlySpan<byte>)[0x50,0,0,0xff,0xff,3,0]) ||
            U16(frame[7..]) != frame.Length - 9) return Response(0xc059);
        ushort command = U16(frame[11..]), sub = U16(frame[13..]);
        if (rules!=null && command!=0x0401)
        {
            decision=(Fault.EndCode,0,"denied");
            return ReadRules.Error(frame,0xc059);
        }
        if (command == 0x0101 && sub == 0 && frame.Length == 15)
        {
            label = "CPU";
            var reply = Response(0,18);
            Encoding.ASCII.GetBytes((iqR ? "R04CPU" : "Q06UDVCPU").PadRight(16), reply.AsSpan(11));
            BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(27), iqR ? (ushort)0x4800 : (ushort)0x0368);
            return reply;
        }
        if (servo == null && command == 0x0401 && sub is 0x80 or 0x82)
        {
            if (rules!=null || (sub==0x82)!=extendedDevices) return Response(0xc059);
            return BufferReply(frame,null,sub,forceError,out label,memory,udp);
        }
        if (servo != null)
        {
            if (command != 0x0401)
            {
                label = $"SERVO REJECT cmd=0x{command:X4} sub=0x{sub:X4}";
                return Response(0xc059);
            }
            if (sub is 0x80 or 0x82)
                return BufferReply(frame, servo, sub, forceError, out label);
            // The monitor uses Q/L-format ordinary devices for both module profiles.
            if (sub > 1) return Response(0xc059);
            if (frame.Length != 21) return Response(0xc061);
        }
        bool write = command == 0x1401;
        bool extended = sub is 2 or 3;
        bool bit = (sub & 1) != 0;
        int header = extended ? 23 : 21;
        if (command is not (0x0401 or 0x1401) || sub > 3 || extended != extendedDevices ||
            frame.Length < header || (extended && frame[20] != 0) ||
            (write && (!allowWrite || udp))) return Response(0xc059);

        uint address = BinaryPrimitives.ReadUInt32LittleEndian(frame[15..]) & (extended ? uint.MaxValue : 0xffffff);
        Device start = new(frame[extended ? 19 : 18], address);
        int count = U16(frame[(header - 2)..]);
        int bytes = bit ? (count + 1) / 2 : count * 2;
        if (!start.Valid || start.IsBit != bit || count < 1 || count > (bit ? 3584 : udp ? 720 : 960) ||
            (ulong)address + (uint)count - 1 > (extended ? uint.MaxValue : 0xffffffu) ||
            frame.Length != header + (write ? bytes : 0)) return Response(0xc051);

        label = $"{(write ? "WRITE" : "READ")} {start} x{count}";
        if (rules!=null)
        {
            var selected=rules.Select(start,count);
            decision=(selected.mode,selected.delay,selected.reason);
            if (selected.code!=0) return ReadRules.Error(frame,selected.code);
        }
        if (forceError) return Response(0x0051);
        if (write)
        {
            var payload = frame[header..];
            if (bit && (count & 1) != 0 && (payload[^1] & 15) != 0) return Response(0xc051);
            var values = new ushort[count];
            for (int i = 0; i < count; i++)
            {
                if (bit && (payload[i / 2] & 0xee) != 0) return Response(0xc051);
                values[i] = bit ? (ushort)((payload[i / 2] >> (i % 2 == 0 ? 4 : 0)) & 1) : U16(payload[(2 * i)..]);
            }
            try { memory.Write(start, values); }
            catch (InvalidOperationException) { return Response(0xc051); }
            return Response(0);
        }
        var result = Response(0,bytes);
        var cells = servo != null && start.Code == 0x9c
            ? servo.ReadX(address, count) : memory.Read(start, count);
        for (int i = 0; i < count; i++)
        {
            if (bit) result[11 + i / 2] |= (byte)(cells[i] << (i % 2 == 0 ? 4 : 0));
            else BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(11 + 2 * i), cells[i]);
        }
        return result;
    }

    private static byte[] BufferReply(ReadOnlySpan<byte> frame, ServoStation? servo, ushort sub,
        bool forceError, out string label, DeviceMemory? memory=null, bool udp=false)
    {
        label = "SERVO REJECT";
        bool q = servo==null ? sub==0x80 : servo.Preset == ServoPreset.QD77MS4;
        if (sub != (q ? 0x80 : 0x82)) return Response(0xc059);
        int module = q ? 23 : 25;
        if (frame.Length != module + 5) return Response(0xc061);
        if (U16(frame[15..]) != 0 || (q ? frame[20] : U16(frame[21..])) != 0xab ||
            U16(frame[(module - 2)..]) != 0 || frame[module + 2] != 0xf8) return Response(0xc059);

        uint head = BinaryPrimitives.ReadUInt32LittleEndian(frame[17..]) & (q ? 0xffffffu : uint.MaxValue);
        int count = U16(frame[(module + 3)..]);
        ushort unit = U16(frame[module..]);
        if (servo==null)
        {
            if (unit>0xfff || count<1 || count>(udp ? 720 : 960) ||
                (ulong)head+(uint)count-1>(q ? 0xffffffu : uint.MaxValue)) return Response(0xc051);
            var device = new Device(0xab,head,unit);
            label = $"BUFFER {device} x{count}";
            if (forceError) return Response(0x0051);
            var values = memory!.Read(device,count);
            var data = Response(0,count*2);
            for (int i=0;i<count;i++) BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(11+i*2),values[i]);
            return data;
        }
        if (unit != 1 || count is < 1 or > 100 ||
            head < servo.BaseAddress || head > servo.BaseAddress + 100 - count) return Response(0xc051);

        label = $"SERVO BUFFER U1 G{head} x{count}";
        if (forceError) return Response(0x0051);
        var words = servo.ReadBuffer((int)head, count);
        var result = Response(0, count * 2);
        for (int i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(11 + i * 2), words[i]);
        return result;
    }
}
