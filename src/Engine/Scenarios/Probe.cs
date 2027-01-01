using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace McSimulator.Scenarios;

// Only the bound port of this run is passed in. Scenario files cannot select a remote host.
internal static class Probe
{
    private static (byte[] frame,bool bit) Request(string preset, Check check)
    {
        if (preset=="modbus-tcp")
        {
            var (fc,index)=ModbusMemory.Parse(check.Address);
            var query=new byte[]{0,1,0,0,0,6,1,fc,0,0,0,0};
            BinaryPrimitives.WriteUInt16BigEndian(query.AsSpan(8),index);
            BinaryPrimitives.WriteUInt16BigEndian(query.AsSpan(10),checked((ushort)check.Count));
            return (query,fc<=2);
        }
        string text = check.Address.Trim().ToUpperInvariant();
        bool servo = preset is "qd77ms4" or "rd77ms2";
        if (servo && text.StartsWith('G')) text = @"U1\" + text;
        var device = Device.Parse(text);
        bool module = device.Module.HasValue;
        bool extended = preset=="iqr" || module && preset=="rd77ms2";
        int sub = (extended ? 2 : 0) | (module ? 128 : device.IsBit ? 1 : 0);
        using var output = new MemoryStream();
        using var w = new BinaryWriter(output);
        w.Write(Convert.FromHexString("500000FFFF0300000010000104"));
        w.Write((ushort)sub);
        if (module) w.Write((ushort)0);
        w.Write((ushort)device.Index);
        w.Write((byte)(device.Index >> 16));
        if (extended) w.Write((byte)(device.Index >> 24));
        w.Write(device.Code);
        if (extended) w.Write((byte)0);
        if (module) { w.Write((ushort)0); w.Write(device.Module!.Value); w.Write((byte)0xf8); }
        w.Write((ushort)check.Count);
        var frame = output.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(7),(ushort)(frame.Length-9));
        return (frame, device.IsBit);
    }

    internal static bool IsBit(string preset, Check check) => Request(preset,check).bit;

    public static async Task<(ushort[]? Values,string? Error)> Read(VirtualPlc server, string preset, Check check, CancellationToken cancel)
    {
        var (frame,bit) = Request(preset,check);
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        connect.CancelAfter(3000);
        using var lifetime = new CancellationTokenSource();
        int observed = 0;
        try
        {
            await client.ConnectAsync(IPAddress.Loopback,server.BoundPort,connect.Token);
            int localPort = ((IPEndPoint)client.Client.LocalEndPoint!).Port;
            var token = lifetime.Token;
            server.ObserveProbe = port =>
            {
                if (port != localPort) return default;
                Interlocked.Exchange(ref observed,1);
                return token;
            };
            var stream = client.GetStream();
            await stream.WriteAsync(frame,connect.Token);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            deadline.CancelAfter(check.Timeout);
            var result = preset=="modbus-tcp"
                ? await ReceiveModbus(stream,frame,bit,check.Count,deadline.Token)
                : await Receive(stream,bit,check.Count,deadline.Token);
            return Volatile.Read(ref observed)==1 ? result : (null,"unprocessed");
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        { return (null,"transport"); }
        finally
        {
            server.ObserveProbe = null;
            lifetime.Cancel();
        }
    }

    internal static async Task<(ushort[]? Values,string? Error)> ReceiveModbus(Stream stream,byte[] query,bool bit,int count,CancellationToken deadline)
    {
        byte[] header=new byte[9];
        await stream.ReadExactlyAsync(header,deadline);
        int size=BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
        if (!header.AsSpan(0,4).SequenceEqual(query.AsSpan(0,4)) || header[6]!=query[6]) return (null,"route");
        if (header[7]==(query[7]|128) && size==3) return (null,$"modbus_{header[8]:x2}");
        int bytes=bit ? (count+7)/8 : 2*count;
        if (header[7]!=query[7] || header[8]!=bytes || size!=bytes+3) return (null,"bad_length");
        var body=new byte[bytes];
        await stream.ReadExactlyAsync(body,deadline);
        if (bit && count%8!=0 && (body[^1]>>(count%8))!=0) return (null,"bad_bits");
        ushort[] values=new ushort[count];
        for (int i=0;i<count;i++)
            values[i]=bit ? (ushort)((body[i/8]>>(i%8))&1) : BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(i*2));
        return (values,null);
    }

    internal static async Task<(ushort[]? Values,string? Error)> Receive(Stream stream, bool bit, int count, CancellationToken deadline)
    {
        var header = new byte[9];
        bool started = false;
        try
        {
            if (await stream.ReadAsync(header.AsMemory(0,1),deadline)==0) return (null,"disconnect");
            started = true;
            await stream.ReadExactlyAsync(header.AsMemory(1),deadline);
            if (!header.AsSpan(0,7).SequenceEqual(Convert.FromHexString("D00000FFFF0300"))) return (null,"route");
            int size = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(7));
            if (size != 2 && size != 2 + (bit ? (count+1)/2 : count*2)) return (null,"bad_length");
            var body = new byte[size];
            await stream.ReadExactlyAsync(body,deadline);
            int end = BinaryPrimitives.ReadUInt16LittleEndian(body);
            if (end != 0) return (null,$"end_code_{end:x4}");
            if (size==2) return (null,"bad_length");
            if (bit && ((count%2==1 && (body[^1]&15)!=0) || body.Skip(2).Any(b => (b&0xee)!=0)))
                return (null,"bad_bits");
            var values = new ushort[count];
            for (int i=0; i<values.Length; i++)
                values[i] = bit ? (ushort)((body[2+i/2] >> (i%2==0 ? 4 : 0)) & 15)
                    : BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(2+i*2));
            return (values,null);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { return (null,"timeout"); }
        catch (EndOfStreamException) { return (null,started ? "bad_length" : "disconnect"); }
        catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
        { return (null,started ? "bad_length" : "disconnect"); }
    }
}
