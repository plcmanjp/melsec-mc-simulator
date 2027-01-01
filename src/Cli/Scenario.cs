using System.Diagnostics;
using System.Text.Json;

namespace McSimulator.Cli;

internal static class Scenario
{
    private static void Fields(JsonElement item, params string[] names)
    {
        foreach (var field in item.EnumerateObject())
            if (!names.Contains(field.Name)) throw new FormatException($"Unknown field: {field.Name}");
    }

    private static string Text(JsonElement item, string key) =>
        item.GetProperty(key).GetString() ?? throw new FormatException(key);

    public static async Task<int> Run(string[] args, Action<object> emit)
    {
        if (args is not (["run","--file",_] or ["run","--file",_,"--port",_]))
            throw new FormatException("Use run --file <path> [--port <port>]");
        using var input = File.OpenRead(args[2]);
        if (input.Length is < 1 or > 262144) throw new FormatException("Expected 1..262144 bytes");
        using var document = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth=6, AllowDuplicateProperties=false });
        var root = document.RootElement;
        Fields(root, "preset","steps");
        var options = Options.Parse(["serve","--preset",Text(root,"preset"),"--port",args.Length == 5 ? args[4] : "0"]);
        var steps = root.GetProperty("steps");
        if (steps.GetArrayLength() is < 1 or > 256) throw new FormatException("Expected 1..256 steps");

        // Validate every step in isolated memory before opening a listener.
        int checks = 0, budget = 0, index = 0;
        await using (var preview = new Session(options))
        {
            foreach (var item in steps.EnumerateArray())
            {
                index++;
                try
                {
                    switch (Text(item,"op"))
                    {
                        case "wait":
                            Fields(item,"op","ms");
                            int ms = item.GetProperty("ms").GetInt32();
                            if (ms is < 1 or > 60000) throw new FormatException("Invalid wait");
                            budget += ms;
                            break;
                        case "expect":
                            Fields(item,"op","address","values","error","timeoutMs");
                            var check = Check.Parse(item);
                            preview.Read(check.Address,check.Count);
                            if (Probe.IsBit(options.Preset,check) && check.Values?.Any(v => v>1)==true)
                                throw new FormatException("Bit values must be 0 or 1");
                            budget += check.Timeout;
                            checks++;
                            break;
                        case "mode" or "fault" or "demo" or "set" or "clear":
                            preview.Execute(item,preflight:true);
                            break;
                        default: throw new FormatException("Unknown scenario operation");
                    }
                }
                catch (Exception e) when (e is FormatException or InvalidOperationException or ArgumentException
                    or KeyNotFoundException or OverflowException)
                {
                    throw new FormatException($"Step {index}: {e.Message}", e);
                }
            }
        }
        if (checks == 0 || budget > 300000) throw new FormatException("Include an expect step within 300000 ms");
        // Reset the servo clock and lamp changes made during preflight.
        if (options.Server.Servo is {} station)
            options = options with { Server = options.Server with { Servo = new ServoStation(station.Preset) } };
        await using var session = new Session(options);
        session.Start();
        var results = new List<object>();
        int passed = 0;
        index = 0;
        foreach (var item in steps.EnumerateArray())
        {
            index++;
            string op = Text(item,"op");
            if (op == "wait") await Task.Delay(item.GetProperty("ms").GetInt32());
            else if (op == "expect")
            {
                var check = Check.Parse(item);
                long start = Stopwatch.GetTimestamp();
                var actual = await Probe.Read(session.Server, options.Preset, check);
                bool ok = check.Values != null ? actual.Values?.SequenceEqual(check.Values) == true
                    : actual.Error == check.Error;
                if (ok) passed++;
                results.Add(new { step=index, ok, address=check.Address, expected=new {values=check.Values,error=check.Error},
                    actual=new {values=actual.Values,error=actual.Error}, elapsedMs=Stopwatch.GetElapsedTime(start).TotalMilliseconds });
            }
            else session.Execute(item);
        }
        await session.DisposeAsync();
        emit(new { ok=passed==checks, protocol=1, preset=options.Preset, checks, passed, failed=checks-passed,
            results, status=session.Status() });
        return passed==checks ? 0 : 1;
    }
}

internal sealed record Check(string Address, ushort[]? Values, string? Error, int Timeout)
{
    public int Count => Values?.Length ?? 1;
    public static Check Parse(JsonElement item)
    {
        var address = item.GetProperty("address").GetString() ?? throw new FormatException("Missing address");
        int timeout = item.TryGetProperty("timeoutMs",out var ms) ? ms.GetInt32() : 1500;
        if (timeout is < 50 or > 30000) throw new FormatException("Expected timeoutMs 50..30000");
        if (item.TryGetProperty("values",out var values) == item.TryGetProperty("error",out var error))
            throw new FormatException("Specify exactly one of values or error");
        if (values.ValueKind != JsonValueKind.Undefined)
            return new(address,values.EnumerateArray().Select(v => v.GetUInt16()).ToArray(),null,timeout);
        string? type = error.GetString();
        if (type is not ("timeout" or "disconnect" or "bad_length" or "end_code_0051"))
            throw new FormatException("Unknown error");
        return new(address,null,type,timeout);
    }
}
