using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace McSimulator;

public sealed record ServerOptions(string Address, int Port, bool Tcp = true, bool Udp = false,
    bool AllowWrites = false, string? AllowedPeer = null, bool IqR = false, DeviceMemory? Memory = null,
    ServoStation? Servo = null)
{
    public bool QCompatible { get; init; }
    internal ModbusMemory? Modbus { get; init; }
    internal byte Unit { get; init; } = 1;
    internal ReadRules? Rules { get; init; }
    internal bool Extended => IqR && !QCompatible && Servo == null;
}

public enum Fault { None, Delay, Drop, Disconnect, Split, BadLength, EndCode }

public sealed class VirtualPlc(ServerOptions options) : IAsyncDisposable
{
    public DeviceMemory Memory { get; } = options.Servo == null ? options.Memory ?? new() : new() { Demo = true };
    public int BoundPort { get; private set; }
    public long WriteRequests => Interlocked.Read(ref writeRequests);
    private long writeRequests, nextConnection, appliedWrites;
    internal bool HasAppliedWrites => Interlocked.Read(ref appliedWrites)!=0;
    internal bool IsModbus => options.Modbus!=null;
    internal readonly ReadTrace Trace = new();
    public event Action<string>? Log;
    // A scenario can cancel its own timed-out read without affecting other clients.
    internal volatile Func<int,CancellationToken>? ObserveProbe;

    public ushort[] Inspect(string address, int count = 1)
    {
        if (options.Modbus!=null) return options.Modbus.Read(address,count);
        string text = address.Trim().ToUpperInvariant();
        if (options.Servo is { } servo)
        {
            if (text.StartsWith(@"U1\G", StringComparison.Ordinal)) text = text[3..];
            if (text.StartsWith('G') && int.TryParse(text.AsSpan(1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int head))
                return servo.ReadBuffer(head, count);
        }
        var start = Device.Parse(text);
        if (options.Servo!=null && start.Module!=null) throw new FormatException("U1 only");
        bool extended = options.Extended;
        if (count < 1 || count > (start.IsBit ? 3584 : 960) ||
            (ulong)start.Index + (uint)count - 1 > (extended ? uint.MaxValue : 0xffffffu))
            throw new ArgumentOutOfRangeException(nameof(count));
        return options.Servo != null && start.Code == 0x9c
            ? options.Servo.ReadX(start.Index, count) : Memory.Read(start, count);
    }
    private long requests, errors;
    private int clients;
    public long Requests => Interlocked.Read(ref requests);
    public long Errors => Interlocked.Read(ref errors);
    public int Clients => Volatile.Read(ref clients);
    private volatile Fault fault;
    private volatile int delayMs = 500;
    public Fault Fault { get => fault; set => fault = value; }
    public int DelayMs { get => delayMs; set => delayMs = Math.Clamp(value, 1, 30000); }

    private readonly CancellationTokenSource shutdown = new();
    private readonly object lifecycle = new();
    private TcpListener? tcp;
    private UdpClient? udp;
    private IPAddress? peer;
    private Task? running;
    private Task? stopped;

    private static IPAddress PrivateIp(string? text)
    {
        if (IPAddress.TryParse(text, out var ip) && ip.ToString() == text &&
            ip.GetAddressBytes() is [10,_,_,_] or [172, >= 16 and <= 31,_,_] or [192,168,_,_]) return ip;
        throw new ArgumentException("LAN에서는 로컬 주소와 허용할 상대의 사설 IPv4를 각각 지정하세요.");
    }

    internal static (IPEndPoint Endpoint, IPAddress Peer) ResolveBinding(ServerOptions options)
    {
        if (options.Modbus!=null && (options.Unit is 0 or >247 || options.Servo!=null || options.IqR ||
            !options.Tcp || options.Udp || options.Rules!=null))
            throw new ArgumentException("Modbus TCP의 Unit ID와 서버 설정을 확인하세요.");
        if (options.QCompatible && (!options.IqR || options.Servo != null))
            throw new ArgumentException("Q 호환 모드는 일반 iQ-R에서만 사용할 수 있습니다.");
        if (options.Servo is { } servo && (options.AllowWrites || options.Udp || !options.Tcp ||
            options.IqR != (servo.Preset == ServoPreset.RD77MS2)))
            throw new ArgumentException("서보 프리셋은 해당 기종의 TCP 읽기 전용입니다.");
        if (!options.Tcp && !options.Udp || options.Port is < 0 or > 65535 ||
            options.Port == 0 && options.Address != "127.0.0.1")
            throw new ArgumentException("포트와 전송 방식을 확인하세요.");
        var local = options.Address == "127.0.0.1";
        if (!local && options.Udp || options.AllowWrites && !options.Tcp)
            throw new ArgumentException("LAN 또는 쓰기에는 TCP가 필요합니다.");
        var endpoint = new IPEndPoint(local ? IPAddress.Loopback : PrivateIp(options.Address), options.Port);
        if (local && options.AllowedPeer!=null) throw new ArgumentException("허용 상대는 LAN에서만 지정하세요.");
        var peer = local ? IPAddress.Loopback : PrivateIp(options.AllowedPeer);
        if (!local && endpoint.Address.Equals(peer)) throw new ArgumentException("허용 상대는 다른 주소를 사용하세요.");
        return (endpoint, peer);
    }

    public void Start()
    {
        lock (lifecycle)
        {
            if (running != null || stopped != null) throw new InvalidOperationException("새 서버를 생성하세요.");
            var binding = ResolveBinding(options);
            var endpoint = binding.Endpoint;
            peer = binding.Peer;
            try
            {
                if (options.Tcp)
                {
                    tcp = new TcpListener(endpoint) { ExclusiveAddressUse = true };
                    tcp.Start(16);
                    endpoint = (IPEndPoint)tcp.LocalEndpoint;
                    BoundPort = endpoint.Port;
                }
                if (options.Udp)
                {
                    udp = new UdpClient(AddressFamily.InterNetwork);
                    udp.Client.ExclusiveAddressUse = true;
                    udp.Client.Bind(endpoint);
                    BoundPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
                }
                var token = shutdown.Token;
                running = Task.WhenAll(tcp == null ? Task.CompletedTask : Task.Run(() => Accept(tcp, token)),
                    udp == null ? Task.CompletedTask : Task.Run(() => Receive(udp, token)));
            }
            catch { tcp?.Stop(); udp?.Dispose(); throw; }
        }
    }

    private async Task Accept(TcpListener listener, CancellationToken token)
    {
        List<Task> tasks = [];
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(token);
                tasks.RemoveAll(t =>
                {
                    if (t.Exception is { } ex) Error(ex.GetBaseException().Message);
                    return t.IsCompleted;
                });
                if (!((IPEndPoint)client.Client.RemoteEndPoint!).Address.Equals(peer) || tasks.Count >= 16)
                {
                    client.Dispose();
                    continue;
                }
                tasks.Add(Serve(client, token));
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (SocketException ex) { Error(ex.Message); }
        finally { await Task.WhenAll(tasks); }
    }

    private async Task Serve(TcpClient client, CancellationToken token)
    {
        using var lease = client;
        long connection=Interlocked.Increment(ref nextConnection);
        Interlocked.Increment(ref clients);
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            bool modbus=options.Modbus!=null;
            byte[] prefix = new byte[2];
            while (!token.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                idle.CancelAfter(TimeSpan.FromMinutes(2));
                if (await stream.ReadAsync(prefix.AsMemory(0,1),idle.Token)==0) return;
                await stream.ReadExactlyAsync(prefix.AsMemory(1),idle.Token);
                byte[] header=new byte[modbus ? 7 : McWire.HeaderSize(prefix)];
                prefix.CopyTo(header,0);
                await stream.ReadExactlyAsync(header.AsMemory(2), idle.Token);
                int length = modbus ? BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4))-1
                    : McWire.BodyLength(header);
                if (modbus)
                {
                    if (header[2]!=0 || header[3]!=0 || length is <1 or >253 || header[6]!=options.Unit)
                    {
                        Error("Modbus TCP 헤더 또는 Unit ID 오류");
                        Trace.Record(connection,options.Modbus!.Phase,header,null,Fault.Disconnect,"invalid_header");
                        return;
                    }
                }
                else if (length < 6 || length > Protocol.MaxFrame - header.Length) { Error("TCP 길이 오류"); return; }
                byte[] request = new byte[header.Length + length];
                header.CopyTo(request, 0);
                await stream.ReadExactlyAsync(request.AsMemory(header.Length), idle.Token);
                var probe = ObserveProbe?.Invoke(((IPEndPoint)client.Client.RemoteEndPoint!).Port) ?? default;
                using var registration = probe.Register(idle.Cancel);
                var result = Process(request, false);
                var (response, mode, delay, _, _, _, _, _) = result;
                bool sent=false;
                try
                {
                    if (mode == Fault.Delay) await Task.Delay(delay, idle.Token);
                    if (mode == Fault.Disconnect) return;
                    if (mode == Fault.Drop) continue;
                    if (mode == Fault.Split)
                    {
                        await stream.WriteAsync(response.AsMemory(0,5), idle.Token);
                        await Task.Delay(30, idle.Token);
                        await stream.WriteAsync(response.AsMemory(5), idle.Token);
                    }
                    else await stream.WriteAsync(response, idle.Token);
                    sent=true;
                    if (mode == Fault.BadLength) return;
                }
                finally
                {
                    Finish(result,request,sent,connection);
                }
                await Task.Yield();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            if (!token.IsCancellationRequested) Error(ex.Message);
        }
        finally { Interlocked.Decrement(ref clients); }
    }

    private async Task Receive(UdpClient server, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var data = await server.ReceiveAsync(token);
                if (!data.RemoteEndPoint.Address.Equals(peer) || data.Buffer.Length is < 15 or > Protocol.MaxFrame) continue;
                var result = Process(data.Buffer, true);
                bool sent=false;
                try
                {
                    if (result.Mode == Fault.Delay) await Task.Delay(result.Delay, token);
                    if (result.Mode is not (Fault.Drop or Fault.Disconnect))
                    {
                        await server.SendAsync(result.Response, data.RemoteEndPoint, token);
                        sent=true;
                    }
                }
                finally { Finish(result,data.Buffer,sent,0); }
            }
            catch (Exception) when (token.IsCancellationRequested) { return; }
            catch (SocketException ex) { Error(ex.Message); }
        }
    }

    private readonly record struct Exchange(byte[] Response, Fault Mode, int Delay, string Reason,
        long Phase, long Start, string Label, int End);

    private Exchange Process(byte[] request, bool datagram)
    {
        long start = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref requests);
        if (options.Modbus is { } modbus)
        {
            byte fc=request[7];
            if (fc is 5 or 6 or 15 or 16 or 21 or 22 or 23) Interlocked.Increment(ref writeRequests);
            var reply=modbus.Reply(request,options.AllowWrites);
            if (reply.reason=="write") Interlocked.Increment(ref appliedWrites);
            if (reply.reason is not ("read" or "write")) Interlocked.Increment(ref errors);
            return new(reply.response,Fault.None,0,reply.reason,reply.phase,start,$"Modbus FC{fc:D2} {reply.reason}",reply.response[7]>=128 ? reply.response[8] : 0);
        }
        if (!McWire.Decode(request,out var wire,out var canonical))
        {
            Interlocked.Increment(ref errors);
            return new(wire.Encode([],Convert.FromHexString("D00000FFFF0300020059C0"),false),
                Fault.None,0,"invalid",Trace.Phase,start,"REJECT",0xc059);
        }
        var command = BinaryPrimitives.ReadUInt16LittleEndian(canonical.AsSpan(11));
        if (command == 0x1401) Interlocked.Increment(ref writeRequests);
        var mode = command == 0x0401 ? Fault : Fault.None;
        int delay=DelayMs;
        byte[] response;
        string label;
        (Fault mode,int delay,string reason) decision;
        long phase;
        lock (Trace.Sync)
        {
            phase=Trace.Phase;
            response = Protocol.Reply(canonical, Memory, options.IqR, options.AllowWrites, datagram,
                mode == Fault.EndCode, out label, options.Servo, options.Extended, options.Rules, out decision);
        }
        if (options.Rules!=null) { mode=decision.mode; delay=decision.delay; }
        ushort end = BinaryPrimitives.ReadUInt16LittleEndian(response.AsSpan(9));
        if (end==0 && command==0x1401) Interlocked.Increment(ref appliedWrites);
        if (end != 0 || mode is Fault.Drop or Fault.BadLength or Fault.Disconnect) Interlocked.Increment(ref errors);
        return new(wire.Encode(canonical,response,mode==Fault.BadLength),mode,delay,decision.reason,phase,start,label,end);
    }

    private void Finish(Exchange result,byte[] request,bool sent,long connection)
    {
        var (response,mode,_,reason,phase,start,label,end)=result;
        Trace.Record(connection,phase,request,sent ? response : null,mode,reason);
        Notify($"{(connection==0 ? "UDP" : "TCP")} {label} {end:X4} {mode} {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms  RX {Hex(request)}  TX {(sent ? Hex(response) : "-")}");
    }

    private static string Hex(byte[] data) => data.Length > 48 ? Convert.ToHexString(data,0,48) + "..." : Convert.ToHexString(data);
    private void Error(string message) { Interlocked.Increment(ref errors); Notify(message); }

    private void Notify(string message)
    {
        if (Log is not { } handlers) return;
        foreach (Action<string> subscriber in handlers.GetInvocationList())
        {
            try { subscriber(message); }
            catch (Exception) { Interlocked.Increment(ref errors); }
        }
    }

    public Task StopAsync()
    {
        lock (lifecycle) return stopped ??= StopCore();
    }

    private async Task StopCore()
    {
        shutdown.Cancel();
        tcp?.Stop();
        udp?.Dispose();
        try { if (running != null) await running.ConfigureAwait(false); }
        finally { shutdown.Dispose(); }
    }
    public ValueTask DisposeAsync() => new(StopAsync());
}
