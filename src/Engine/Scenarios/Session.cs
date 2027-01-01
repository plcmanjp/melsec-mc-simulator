using System.Text.Json;

namespace McSimulator.Scenarios;

internal sealed class Session : IAsyncDisposable
{
    private readonly Options options;
    private readonly VirtualPlc plc;
    private readonly CoilLogic logic;
    private bool CanSimulate => Modbus == null && Station == null && options.Server.Rules == null
        && !options.Server.AllowWrites && options.Server.Address == "127.0.0.1" && !plc.Memory.Demo;
    private readonly Queue<string> history = new();
    private bool running;
    private ModbusMemory? Modbus => options.Server.Modbus;
    private ServoStation? Station => options.Server.Servo;

    public Session(Options options)
    {
        this.options = options;
        plc = new VirtualPlc(options.Server);
        logic = new(plc);
        if (options.Demo) plc.Memory.Demo = true;
        plc.Log += message =>
        {
            lock (history)
            {
                if (history.Count == 100) history.Dequeue();
                history.Enqueue(message);
            }
        };
    }

    public void Start()
    {
        if (options.Command != "serve") return;
        plc.Start();
        running = true;
    }

    public async ValueTask DisposeAsync()
    {
        await plc.DisposeAsync();
        running = false;
    }

    public object Status() => new
    {
        preset=options.Preset, running, bind=running ? options.Server.Address : null,
        allowedPeer=running ? options.Server.AllowedPeer : null,
        port=plc.BoundPort, tcp=running && options.Server.Tcp, udp=running && options.Server.Udp,
        writeEnabled=running && options.Server.AllowWrites, writeRequests=plc.WriteRequests,
        clients=plc.Clients, requests=plc.Requests, errors=plc.Errors,
        mode=Station?.Mode.ToString().ToLowerInvariant(), lampsOn=Station?.LampsOn,
        baseAddress=Station?.BaseAddress, demo=plc.Memory.Demo, fault=plc.Fault.ToString(),
        delayMs=plc.DelayMs, rules=options.Server.Rules!=null, phase=Modbus?.Phase ?? plc.Trace.Phase,
        wireProtocol=Modbus==null ? "mc" : "modbus-tcp", unit=Modbus==null ? (byte?)null : options.Server.Unit,
        failCoil=Modbus?.FailCoil
    };

    public object Get(string address, int count)
    {
        var words = plc.Inspect(address,count);
        return new { address, values=words, int32=Modbus==null && words.Length == 2 ? (int?)(words[0] | words[1] << 16) : null };
    }

    public ushort[] Read(string address, int count) => plc.Inspect(address, count);
    public VirtualPlc Server => plc;

    public (object result, bool stop) Execute(JsonElement request, bool preflight=false)
    {
        string Text(string key) => request.GetProperty(key).GetString() ?? throw new FormatException(key);
        void Only(params string[] fields)
        {
            foreach (var entry in request.EnumerateObject())
                if (entry.Name is not ("op" or "id") && !fields.Contains(entry.Name))
                    throw new ArgumentException($"Unknown field: {entry.Name}");
        }
        switch (Text("op"))
        {
            case "status":
                Only();
                break;
            case "stop":
                Only();
                return (Status(),true);
            case "get":
                Only("address","count");
                return (Get(Text("address"),request.TryGetProperty("count",out var n) ? n.GetInt32() : 1),false);
            case "mode" when Station != null:
                Only("value");
                Station.Mode = Options.Choice<LampMode>(Text("value"));
                break;
            case "coil" when CanSimulate:
                Only("address","when","block","delayMs");
                logic.Define(Text("address"), Text("when"),
                    request.TryGetProperty("block",out _) ? Text("block") : null,
                    request.TryGetProperty("delayMs",out var preset) ? preset.GetInt32() : 0);
                break;
            case "scan" when CanSimulate:
                Only("ms");
                logic.Scan(request.GetProperty("ms").GetInt32());
                break;
            case "set" when Station == null:
                Only("values");
                Dictionary<string,ushort> values = [];
                foreach (var entry in request.GetProperty("values").EnumerateObject())
                {
                    plc.Inspect(entry.Name);
                    values.Add(entry.Name, entry.Value.GetUInt16());
                }
                if (values.Count == 0) throw new FormatException("Expected at least one device");
                if (Modbus!=null)
                {
                    Modbus.SetMany(values);
                    return (new { updated=values.Count,phase=Modbus.Phase },false);
                }
                lock (plc.Trace.Sync)
                {
                    logic.Apply(values);
                    if (options.Server.Rules!=null) plc.Trace.Advance();
                }
                return (options.Server.Rules==null ? (object)new { updated=values.Count } : new { updated=values.Count,phase=plc.Trace.Phase },false);
            case "clear" when Station == null && options.Server.Rules==null:
                Only();
                if (Modbus!=null) Modbus.Clear();
                else { logic.Clear(); plc.Memory.Clear(); }
                break;
            case "failCoil" when Modbus!=null:
                Only("address");
                var address=Text("address");
                if (address=="") Modbus.FailCoil=null;
                else
                {
                    var key=ModbusMemory.Parse(address);
                    if (key.Function!=1) throw new FormatException("Expected coil address");
                    Modbus.FailCoil=key.Index;
                }
                break;
            case "demo" when Modbus==null && Station == null && options.Server.Rules==null && !logic.Active:
                Only("enabled");
                plc.Memory.Demo = request.GetProperty("enabled").GetBoolean();
                break;
            case "trace":
                Only("after","limit");
                return (plc.Trace.Page(request.TryGetProperty("after",out var cursor) ? cursor.GetInt64() : 0,
                    request.TryGetProperty("limit",out var page) ? page.GetInt32() : 32),false);
            case "fault" when Modbus==null && (running || preflight) && options.Server.Rules==null:
                Only("value","delayMs");
                var fault = Options.Choice<Fault>(Text("value"));
                if (request.TryGetProperty("delayMs",out var ms))
                {
                    int delay=ms.GetInt32();
                    if (fault != Fault.Delay || delay is < 1 or > 30000) throw new ArgumentException("Invalid delay");
                    plc.DelayMs = delay;
                }
                plc.Fault = fault;
                break;
            case "logs":
                Only("limit");
                int limit = request.TryGetProperty("limit", out var l) ? l.GetInt32() : 10;
                if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException("limit");
                lock (history) return (new { lines=history.TakeLast(limit).ToArray() },false);
            default: throw new ArgumentException("Unsupported operation for the active preset or command");
        }
        return (Status(), false);
    }
}
