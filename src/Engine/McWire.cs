using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace McSimulator;

// Normalize the outer frame only. Protocol.Reply remains the single access and range check.
internal readonly record struct McWire(bool Ascii, bool Four, ushort Serial)
{
    internal static int HeaderSize(ReadOnlySpan<byte> first) => first[0] switch
    {
        0x54 => 13,
        (byte)'5' => first[1]=='4' ? 26 : 18,
        _ => 9
    };

    internal static int BodyLength(ReadOnlySpan<byte> header)
    {
        if (header[0]!='5') return BinaryPrimitives.ReadUInt16LittleEndian(header[^2..]);
        int n=0;
        foreach (byte c in header[^4..])
        {
            int digit=c switch { >=48 and <=57 => c-48, >=65 and <=70 => c-55, >=97 and <=102 => c-87, _ => -1 };
            if (digit<0) return -1;
            n=n*16+digit;
        }
        return n;
    }

    private static ushort Hex(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty || text.ContainsAnyExcept("0123456789ABCDEF") ||
            !ushort.TryParse(text,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out ushort v))
            throw new FormatException();
        return v;
    }

    internal static bool Decode(byte[] raw, out McWire wire, out byte[] frame)
    {
        int size=HeaderSize(raw);
        wire=new(size>=18,size is 13 or 26,0);
        frame=[];
        if (raw.Length<size || BodyLength(raw.AsSpan(0,size))!=raw.Length-size) return false;
        if (!wire.Ascii)
        {
            if (!wire.Four) { frame=raw; return raw.Length>=15; }
            wire=wire with { Serial=BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(2)) };
            if (raw.Length<19 || raw[1]!=0 || raw[4]!=0 || raw[5]!=0) return false;
            frame=raw[4..];
            frame[0]=0x50;
            return true;
        }
        if (raw.Length<size+12 || raw.Any(b=>b<32 || b>126)) return false;
        var text=Encoding.ASCII.GetString(raw).ToUpperInvariant();
        try
        {
            if (wire.Four) wire=wire with { Serial=Hex(text.AsSpan(4,4)) };
            if (wire.Four ? !text.StartsWith("5400",StringComparison.Ordinal) || text[8..12]!="0000"
                          : !text.StartsWith("5000",StringComparison.Ordinal)) return false;
            if (text[(size-14)..(size-4)]!="00FF03FF00") return false;
            var body=text.AsSpan(size);
            ushort command=Hex(body[4..8]), sub=Hex(body[8..12]);
            using var output=new MemoryStream();
            using var w=new BinaryWriter(output);
            w.Write(Convert.FromHexString("500000FFFF03000000"));
            w.Write(Hex(body[..4]));
            w.Write(command);
            w.Write(sub);
            var data=body[12..];
            if (command==0x0401 && sub is 0x80 or 0x82)
            {
                bool wide=sub==0x82;
                string prefix=wide ? "0000G***" : "000G*";
                int start=6+prefix.Length, digits=wide ? 8 : 6;
                if (data.Length!=(wide ? 30 : 24) || !data.StartsWith("00U") ||
                    !data[6..].StartsWith(prefix) || !data[(start+digits)..^4].SequenceEqual(wide ? "0000" : "000")) return false;
                uint head=uint.Parse(data.Slice(start,digits),NumberStyles.None,CultureInfo.InvariantCulture);
                w.Write((ushort)0);
                w.Write((ushort)head);
                w.Write((byte)(head>>16));
                if (wide) w.Write((byte)(head>>24));
                w.Write((byte)0xab);
                if (wide) w.Write((byte)0);
                w.Write((ushort)0);
                w.Write(Hex(data[3..6]));
                w.Write((byte)0xf8);
                w.Write(Hex(data[^4..]));
            }
            else if (command is 0x0401 or 0x1401)
            {
                if (sub>1 || data.Length<12 || !char.IsAsciiLetter(data[0])) return false;
                string code=data[..2].ToString().TrimEnd(' ','*');
                if (code is not ("D" or "W" or "ZR" or "SD" or "M" or "L" or "X" or "Y" or "B" or "SM")) return false;
                var digits=data[2..8];
                if (digits.ContainsAnyExcept("0123456789ABCDEF")) return false;
                var device=code=="ZR"
                    ? new Device(0xb0,uint.Parse(digits,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture))
                    : Device.Parse(code+digits.ToString());
                if (device.Module!=null || device.Index>0xffffff) return false;
                int count=Hex(data[8..12]);
                w.Write((ushort)device.Index);
                w.Write((byte)(device.Index>>16));
                w.Write(device.Code);
                w.Write((ushort)count);
                var values=data[12..];
                if (values.Length!=(command==0x0401 ? 0 : count*(sub==1 ? 1 : 4))) return false;
                if (sub==1)
                {
                    if (values.ContainsAnyExcept('0','1')) return false;
                    for(int i=0;i<values.Length;i+=2)
                        w.Write((byte)((values[i]-'0')*16+(i+1<values.Length ? values[i+1]-'0' : 0)));
                }
                else for(int i=0;i<values.Length;i+=4) w.Write(Hex(values.Slice(i,4)));
            }
            else if (command!=0x0101 || sub!=0 || !data.IsEmpty) return false;
            frame=output.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(7),(ushort)(frame.Length-9));
            return true;
        }
        catch (Exception e) when (e is FormatException or OverflowException) { return false; }
    }

    internal byte[] Encode(byte[] frame,byte[] reply,bool badLength)
    {
        if (!Ascii)
        {
            if (badLength) reply[7]^=1;
            if (!Four) return reply;
            byte[] extended=new byte[reply.Length+4];
            extended[0]=0xd4;
            BinaryPrimitives.WriteUInt16LittleEndian(extended.AsSpan(2),Serial);
            reply.AsSpan(2).CopyTo(extended.AsSpan(6));
            return extended;
        }
        var body=new StringBuilder();
        void Word(int offset) => body.Append(BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(offset)).ToString("X4"));
        Word(9);
        if (reply[9]==0 && reply[10]==0 && reply.Length>11)
        {
            if (frame[12]==1)
            {
                body.Append(Encoding.ASCII.GetString(reply,11,16));
                Word(27);
            }
            else if (frame[13]==1)
            {
                int count=BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(19));
                for(int i=0;i<count;i++) body.Append((char)('0'+((reply[11+i/2]>>(i%2==0?4:0))&1)));
            }
            else for(int i=11;i<reply.Length;i+=2) Word(i);
        }
        else if (reply.Length==20 && (reply[9]!=0 || reply[10]!=0))
        {
            body.Append("00FF03FF00");
            Word(16);
            Word(18);
        }
        string prefix=Four ? $"D400{Serial:X4}0000" : "D000";
        return Encoding.ASCII.GetBytes($"{prefix}00FF03FF00{(body.Length^(badLength ? 1 : 0)):X4}{body}");
    }
}
