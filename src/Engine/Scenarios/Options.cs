using System.Globalization;

namespace McSimulator.Scenarios;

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

        string wire=Take("--protocol") ?? "mc";
        if (wire is not ("mc" or "modbus-tcp")) throw new FormatException("Unknown protocol");
        bool modbus=wire=="modbus-tcp";
        if (modbus && flags.Keys.Any(k=>k is "--preset" or "--allow-writes" or "--demo" or "--rules" or "--peer"))
            throw new ArgumentException("Incompatible MC option");
        byte unit=modbus ? (byte)Number(Take("--unit") ?? "1",1,247) : (byte)1;
        string preset = (Take("--preset") ?? "q").ToLowerInvariant();
        ServoStation? servo = preset is "q" or "iqr" or "iqr-compat" ? null : new(Choice<ServoPreset>(preset));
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
            writes, peer, preset is "iqr" or "iqr-compat" or "rd77ms2", Servo: servo) { QCompatible = preset == "iqr-compat" };
        if (modbus)
        {
            if (host!="127.0.0.1" || transport!="tcp") throw new ArgumentException("Modbus requires loopback TCP");
            server=server with { Modbus=new(), Unit=unit };
            preset=wire;
        }
        if (serve && Take("--rules") is string path)
        {
            if (servo!=null || writes || host!="127.0.0.1" || transport!="tcp")
                throw new ArgumentException("Rules require a read-only loopback TCP memory server");
            server=server with { Rules=ReadRules.Load(path,server.Extended) };
        }
        int? duration = serve && Take("--duration-ms") is string time ? Number(time,1,86400000) : null;
        string? address = command == "inspect" ? Take("--address") ?? throw new ArgumentException("Missing --address") : null;
        int count = command == "inspect" ? Number(Take("--count") ?? "1",1,3584) : 1;
        if (flags.Count != 0) throw new ArgumentException($"Unknown or incompatible option: {flags.Keys.First()}");
        return new(command,preset,server,address,count,duration,demo);
    }
}
