using System.Buffers.Binary;
using System.Globalization;

namespace McSimulator;

internal sealed class ModbusMemory
{
    private static readonly string[] Areas = ["coil","discrete","holding","input"];
    private readonly ushort[][] data = [new ushort[65536],new ushort[65536],new ushort[65536],new ushort[65536]];
    private int? failCoil;
    private long phase;
    internal long Phase { get { lock (data) return phase; } }
    internal int? FailCoil
    {
        get { lock (data) return failCoil; }
        set
        {
            if (value is <0 or >65535) throw new ArgumentOutOfRangeException(nameof(value));
            lock (data) { failCoil=value; phase++; }
        }
    }

    internal static (byte Function,ushort Index) Parse(string address)
    {
        var parts=address.Trim().ToLowerInvariant().Split(':');
        int area=Array.IndexOf(Areas,parts[0]);
        if (parts.Length!=2 || area<0 || !ushort.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out ushort index))
            throw new FormatException("Modbus 주소는 coil:10, discrete:0, holding:0, input:0 형식으로 입력하세요.");
        return ((byte)(area+1),index);
    }

    internal static string Normalize(string address)
    {
        var (fc,index)=Parse(address);
        return $"{Areas[fc-1]}:{index}";
    }
    internal static bool IsBit(string address) => Parse(address).Function<=2;

    internal ushort[] Read(string address,int count=1)
    {
        var (fc,index)=Parse(address);
        if (count<1 || count>(fc<=2 ? 2000 : 125) || index+count>65536)
            throw new ArgumentOutOfRangeException(nameof(count),"Modbus 읽기 범위를 확인하세요.");
        lock (data) return data[fc-1].AsSpan(index,count).ToArray();
    }

    internal void SetMany(IReadOnlyDictionary<string,ushort> values)
    {
        var changes=new Dictionary<(byte Function,ushort Index),ushort>();
        foreach (var (address,value) in values)
        {
            var key=Parse(address);
            if (key.Function<=2 && value>1 || !changes.TryAdd(key,value))
                throw new ArgumentException("비트 값 또는 중복 주소를 확인하세요.");
        }
        if (changes.Count==0) throw new ArgumentException("값을 입력하세요.");
        lock (data)
        {
            foreach (var (key,value) in changes) data[key.Function-1][key.Index]=value;
            phase++;
        }
    }

    internal bool TryEdit(string address, ushort expected, ushort value)
    {
        var (fc,index)=Parse(address);
        if (fc<=2 && value>1) throw new ArgumentOutOfRangeException(nameof(value));
        lock (data)
        {
            if (data[fc-1][index]!=expected) return false;
            data[fc-1][index]=value;
            phase++;
            return true;
        }
    }

    internal void Clear()
    {
        lock (data) { foreach (var area in data) Array.Clear(area); phase++; }
    }

    // Header framing, protocol identifier and Unit ID are checked by the TCP listener.
    internal (byte[] response,long phase,string reason) Reply(byte[] request, bool allowWrites = false)
    {
        byte fc=request[7];
        byte[] Frame(int bytes)
        {
            byte[] reply=new byte[9+bytes];
            request.AsSpan(0,4).CopyTo(reply);
            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(4),(ushort)(3+bytes));
            reply[6]=request[6];
            reply[7]=fc;
            reply[8]=(byte)bytes;
            return reply;
        }
        (byte[],long,string) Fail(byte code,string reason)
        {
            var reply=Frame(0);
            reply[7]|=0x80;
            reply[8]=code;
            return (reply,phase,reason);
        }
        lock (data)
        {
            if (allowWrites && fc is 5 or 6 or 15 or 16)
            {
                if (request.Length<12) return Fail(3,"length");
                int address=BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(8));
                ushort field=BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(10));
                bool coils=fc is 5 or 15;
                var target=data[coils ? 0 : 2];
                if (fc is 5 or 6)
                {
                    if (request.Length!=12) return Fail(3,"length");
                    if (coils && field is not (0 or 0xff00)) return Fail(3,"value");
                    target[address]=coils ? (ushort)(field>>15) : field;
                }
                else
                {
                    if (field<1 || field>(coils ? 1968 : 123)) return Fail(3,"quantity");
                    int bytes=coils ? (field+7)/8 : field*2;
                    if (request.Length!=13+bytes || request[12]!=bytes) return Fail(3,"length");
                    if (coils && field%8!=0 && (request[^1]>>(field%8))!=0) return Fail(3,"padding");
                    if (address+field>65536) return Fail(2,"address");
                    // Validate the entire PDU before changing any point.
                    for (int i=0;i<field;i++)
                        target[address+i]=coils ? (ushort)((request[13+i/8]>>(i%8))&1)
                            : BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(13+i*2));
                }
                var ack=request[..12];
                BinaryPrimitives.WriteUInt16BigEndian(ack.AsSpan(4),6);
                return (ack,++phase,"write");
            }
            if (fc is <1 or >4) return Fail(1,"unsupported");
            if (request.Length!=12) return Fail(3,"length");
            int start=BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(8));
            int count=BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(10));
            bool bit=fc<=2;
            if (count<1 || count>(bit ? 2000 : 125)) return Fail(3,"quantity");
            if (start+count>65536) return Fail(2,"address");
            if (fc==1 && failCoil>=start && failCoil<start+count) return Fail(4,"injected");
            var response=Frame(bit ? (count+7)/8 : count*2);
            for (int i=0;i<count;i++)
            {
                ushort value=data[fc-1][start+i];
                if (bit) response[9+i/8]|=(byte)(value<<(i%8));
                else BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(9+i*2),value);
            }
            return (response,phase,"read");
        }
    }
}
