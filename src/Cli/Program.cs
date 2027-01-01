using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using McSimulator;
using McSimulator.Cli;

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
            presets=new[] {"q","iqr","qd77ms4","rd77ms2"},
            operations=new[] {"status","get","set","mode","demo","clear","fault","logs","stop"},
            examples=new[] {"vplc serve --preset qd77ms4 --port 0", "vplc inspect --preset rd77ms2 --address G2400 --count 2", "vplc stdio --preset q"},
            options="--preset --mode on|off|toggle --address --count --port --bind --peer --transport tcp|udp|both --demo --allow-writes --duration-ms",
            control="One JSON object per line on stdin and stdout. Send an op and optional id. See CLI.md."
        });
        return 0;
    }
    if (args[0] == "run")
    {
        try { return await Scenario.Run(args, Emit); }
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

namespace McSimulator.Cli
{
    internal sealed record Options(string Command, string Preset, ServerOptions Server, string? Address,
        int Count, int? DurationMs, bool Demo)
    {
        internal static T Choice<T>(string text) where T : struct, Enum =>
            Enum.GetNames<T>().Any(s => s.Equals(text, StringComparison.OrdinalIgnoreCase))
                ? Enum.Parse<T>(text,true) : throw new FormatException($"Invalid {typeof(T).Name}: {text}");

        internal static Options Parse(string[] args)
        {
            string command = args[0];
            if (command is not ("serve" or "stdio" or "inspect")) throw new ArgumentException("Expected serve, stdio or inspect");
            Dictionary<string,string> flags = [];
            for (int i=1; i<args.Length; i++)
            {
                string key = args[i] == "--servo-preset" ? "--preset" : args[i];
                bool toggle = key is "--allow-writes" or "--demo";
                if (!toggle && (i+1 == args.Length || args[i+1].StartsWith("--",StringComparison.Ordinal)))
                    throw new ArgumentException($"Missing value: {key}");
                if (!flags.TryAdd(key, toggle ? "true" : args[++i])) throw new ArgumentException($"Duplicate: {key}");
            }
            string? Take(string key) => flags.Remove(key,out string? value) ? value : null;
            int Number(string text, int min, int max) =>
                int.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out int n) && n>=min && n<=max
                    ? n : throw new FormatException($"Expected {min}..{max}: {text}");

            string preset = (Take("--preset") ?? "q").ToLowerInvariant();
            ServoStation? servo = preset is "q" or "iqr" ? null : new(Choice<ServoPreset>(preset));
            if (servo == null && args.Contains("--servo-preset")) throw new ArgumentException("Expected qd77ms4 or rd77ms2");
            if (servo != null) servo.Mode = Choice<LampMode>(Take("--mode") ?? "toggle");
            bool serve = command == "serve";
            bool demo = servo == null && Take("--demo") != null;
            bool writes = serve && servo == null && Take("--allow-writes") != null;
            string host = (serve ? Take("--bind") : null) ?? "127.0.0.1";
            string? peer = serve && host != "127.0.0.1" ? Take("--peer") : null;
            int port = serve ? Number(Take("--port") ?? "5007",0,65535) : 0;
            string transport = (serve ? Take("--transport") : null) ?? "tcp";
            if (transport is not ("tcp" or "udp" or "both")) throw new FormatException("Invalid transport");
            var server = new ServerOptions(host, port, transport != "udp", transport != "tcp",
                writes, peer, preset is "iqr" or "rd77ms2", Servo: servo);
            int? duration = serve && Take("--duration-ms") is string time ? Number(time,1,86400000) : null;
            string? address = command == "inspect" ? Take("--address") ?? throw new ArgumentException("Missing --address") : null;
            int count = command == "inspect" ? Number(Take("--count") ?? "1",1,3584) : 1;
            if (flags.Count != 0) throw new ArgumentException($"Unknown or incompatible option: {flags.Keys.First()}");
            return new(command,preset,server,address,count,duration,demo);
        }
    }
}
