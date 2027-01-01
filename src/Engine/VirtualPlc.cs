using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace McSimulator;

public sealed record ServerOptions(string Address, int Port, bool Tcp = true, bool Udp = false,
    bool AllowWrites = false, string? AllowedPeer = null, bool IqR = false, DeviceMemory? Memory = null);

public enum Fault { None, Delay, Drop, Disconnect, Split, BadLength, EndCode }

public sealed class VirtualPlc(ServerOptions options) : IAsyncDisposable
{
    public DeviceMemory Memory { get; } = options.Memory ?? new();
    public event Action<string>? Log;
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

    public void Start()
    {
        lock (lifecycle)
        {
            if (running != null || stopped != null) throw new InvalidOperationException("새 서버를 생성하세요.");
            if (!options.Tcp && !options.Udp || options.Port is < 1 or > 65535)
                throw new ArgumentException("포트와 전송 방식을 확인하세요.");
            var local = options.Address == "127.0.0.1";
            if (!local && options.Udp || options.AllowWrites && !options.Tcp)
                throw new ArgumentException("LAN 또는 쓰기에는 TCP가 필요합니다.");
            var endpoint = new IPEndPoint(local ? IPAddress.Loopback : PrivateIp(options.Address), options.Port);
            peer = local ? IPAddress.Loopback : PrivateIp(options.AllowedPeer);
            if (!local && endpoint.Address.Equals(peer)) throw new ArgumentException("허용 상대는 다른 주소를 사용하세요.");
            try
            {
                if (options.Tcp)
                {
                    tcp = new TcpListener(endpoint) { ExclusiveAddressUse = true };
                    tcp.Start(16);
                }
                if (options.Udp)
                {
                    udp = new UdpClient(AddressFamily.InterNetwork);
                    udp.Client.ExclusiveAddressUse = true;
                    udp.Client.Bind(endpoint);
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
        Interlocked.Increment(ref clients);
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            var header = new byte[9];
            while (!token.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                idle.CancelAfter(TimeSpan.FromMinutes(2));
                if (await stream.ReadAsync(header.AsMemory(0, 1), idle.Token) == 0) return;
                await stream.ReadExactlyAsync(header.AsMemory(1), idle.Token);
                int length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(7));
                if (length < 6 || length > Protocol.MaxFrame - 9) { Error("TCP 길이 오류"); return; }
                byte[] request = new byte[9 + length];
                header.CopyTo(request, 0);
                await stream.ReadExactlyAsync(request.AsMemory(9), idle.Token);
                var (response, mode) = await Process(request, false, idle.Token);
                if (mode == Fault.Disconnect) return;
                if (mode == Fault.Drop) continue;
                if (mode == Fault.Split)
                {
                    await stream.WriteAsync(response.AsMemory(0,5), idle.Token);
                    await Task.Delay(30, idle.Token);
                    await stream.WriteAsync(response.AsMemory(5), idle.Token);
                }
                else await stream.WriteAsync(response, idle.Token);
                if (mode == Fault.BadLength) return;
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
                var (response, mode) = await Process(data.Buffer, true, token);
                if (mode is not (Fault.Drop or Fault.Disconnect))
                    await server.SendAsync(response, data.RemoteEndPoint, token);
            }
            catch (Exception) when (token.IsCancellationRequested) { return; }
            catch (SocketException ex) { Error(ex.Message); }
        }
    }

    private async Task<(byte[],Fault)> Process(byte[] request, bool datagram, CancellationToken token)
    {
        long start = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref requests);
        var mode = BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(11)) == 0x0401 ? Fault : Fault.None;
        var response = Protocol.Reply(request, Memory, options.IqR, options.AllowWrites, datagram,
            mode == Fault.EndCode, out string label);
        if (mode == Fault.Delay) await Task.Delay(DelayMs, token);
        if (mode == Fault.BadLength) response[7] ^= 1;
        ushort end = BinaryPrimitives.ReadUInt16LittleEndian(response.AsSpan(9));
        if (end != 0 || mode is Fault.Drop or Fault.BadLength or Fault.Disconnect) Interlocked.Increment(ref errors);
        Notify($"{(datagram ? "UDP" : "TCP")} {label} {end:X4} {mode} {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms  RX {Hex(request)}  TX {(mode is Fault.Drop or Fault.Disconnect ? "-" : Hex(response))}");
        return (response, mode);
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
