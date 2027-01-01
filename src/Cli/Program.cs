using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using McSimulator;
using McSimulator.Scenarios;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);

void Emit(object data)
{
    Console.WriteLine(JsonSerializer.Serialize(data));
    Console.Out.Flush();
}

try
{
    if (args is [] or ["--help"] or ["help"] or ["-h"])
    {
        Emit(new {
            name="vplc", version=typeof(Session).Assembly.GetName().Version!.ToString(3), protocol=1,
            commands=new[] {"serve", "stdio", "inspect", "run", "help"},
            scenario="vplc run --file examples/monitor.json [--port 0]",
            presets=new[] {"q","iqr","iqr-compat","qd77ms4","rd77ms2"},
            operations=new[] {"status","get","set","coil","scan","mode","demo","clear","fault","failCoil","logs","trace","stop"},
            examples=new[] {"vplc serve --protocol modbus-tcp --unit 1 --port 0", "vplc serve --preset qd77ms4 --port 0", "vplc inspect --preset rd77ms2 --address G2400 --count 2", "vplc stdio --preset q"},
            options="--protocol mc|modbus-tcp --unit --rules --preset --mode on|off|toggle --address --count --port --bind --peer --transport tcp|udp|both --demo --allow-writes --duration-ms",
            control="One JSON object per line on stdin and stdout. Send an op and optional id. See CLI.md."
        });
        return 0;
    }
    if (args[0] == "run")
    {
        try
        {
            if (args is not (["run","--file",_] or ["run","--file",_,"--port",_]))
                throw new FormatException("Use run --file <path> [--port <port>]");
            var report = await Scenario.Execute(Scenario.Load(args[2]), args.Length == 5 ? args[4] : "0");
            Emit(report);
            return report.ok ? 0 : 1;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or ArgumentException or
            FormatException or InvalidOperationException or OverflowException or IOException or UnauthorizedAccessException)
        {
            Emit(new { ok=false, error="invalid_scenario", message=ex.Message });
            return 2;
        }
    }
    var options = Options.Parse(args);
    await using var session = new Session(options);
    if (options.Command == "inspect")
    {
        Emit(new { ok=true, preset=options.Preset, result=session.Get(options.Address!,options.Count) });
        return 0;
    }

    var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; exit.TrySetResult(); };
    session.Start();
    Emit(new { ok=true, @event="ready", protocol=1, pid=Environment.ProcessId, result=session.Status() });
    var deadline = options.DurationMs is int ms ? Task.Delay(ms) : Task.Delay(Timeout.Infinite);
    using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false, true));
    bool failed = false;
    while (true)
    {
        var pending = Task.Run(() => ReadCommand(reader));
        Task done = await Task.WhenAny(exit.Task, deadline, pending);
        if (done != pending)
        {
            await session.DisposeAsync();
            Emit(new { ok=true, @event="stopped", reason=done == exit.Task ? "signal" : "duration", result=session.Status() });
            break;
        }
        string? line;
        try { line = await pending; }
        catch (InvalidDataException ex)
        {
            failed = true;
            Emit(new { ok=false, error="invalid_input", message=ex.Message });
            continue;
        }
        catch (DecoderFallbackException ex)
        {
            Emit(new { ok=false, error="invalid_input", message=ex.Message });
            return 1;
        }
        if (line == null)
        {
            if (options.DurationMs == null) break;
            var end = await Task.WhenAny(exit.Task, deadline);
            await session.DisposeAsync();
            Emit(new { ok=true, @event="stopped", reason=end == exit.Task ? "signal" : "duration", result=session.Status() });
            break;
        }
        if (string.IsNullOrWhiteSpace(line)) continue;
        JsonElement? id = null;
        try
        {
            // Validate the complete object before changing session state.
            using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth=6, AllowDuplicateProperties=false });
            var req = doc.RootElement;
            if (req.ValueKind != JsonValueKind.Object) throw new FormatException("object required");
            if (req.TryGetProperty("id", out var identity)) id = identity.Clone();
            var (result, stop) = session.Execute(req);
            if (stop) await session.DisposeAsync();
            Emit(new { ok=true, id, result=stop ? session.Status() : result });
            if (stop) break;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or JsonException or OverflowException or KeyNotFoundException)
        {
            failed = true;
            Emit(new { ok=false, id, error="invalid_request", message=ex.Message });
        }
    }
    return failed ? 1 : 0;
}
catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or SocketException or IOException)
{
    bool socket = ex is SocketException;
    Emit(new { ok=false, error=socket ? "bind_failed" : "invalid_start", message=ex.Message });
    return socket ? 3 : 2;
}

static string? ReadCommand(TextReader reader)
{
    var line = new StringBuilder();
    while (true)
    {
        int c = reader.Read();
        if (c == -1) return line.Length == 0 ? null : line.ToString();
        if (c == '\n') return line.ToString();
        if (line.Length >= 65536)
        {
            while (reader.Read() is not (-1 or '\n')) { }
            throw new InvalidDataException("Command exceeds 65536 characters");
        }
        line.Append((char)c);
    }
}
