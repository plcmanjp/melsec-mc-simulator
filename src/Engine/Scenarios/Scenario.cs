using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace McSimulator.Scenarios;

internal sealed record Reading(ushort[]? values, string? error);
internal sealed record Outcome(int step, bool ok, string address, Reading expected, Reading actual, double elapsedMs);
internal sealed record Report(bool ok, int protocol, string preset, int checks, int passed, int failed,
    IReadOnlyList<Outcome> results, object status);
internal sealed record Plan(Options Options, JsonElement Steps, int Checks);

internal static class Scenario
{
    private static void Fields(JsonElement item, params string[] names)
    {
        foreach (var field in item.EnumerateObject())
            if (!names.Contains(field.Name)) throw new FormatException($"Unknown field: {field.Name}");
    }

    private static string Text(JsonElement item, string key) =>
        item.GetProperty(key).GetString() ?? throw new FormatException(key);

    private static readonly UTF8Encoding Utf8 = new(false, true);
    public const int MaxBytes = 262144;

    public static string Load(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length is < 1 or > MaxBytes) throw new FormatException("Expected 1..262144 bytes");
        var buffer = new byte[(int)input.Length];
        input.ReadExactly(buffer);
        var text = Utf8.GetString(buffer);
        return text.StartsWith('\uFEFF') ? text[1..] : text;
    }

    public static async Task<Plan> Validate(string json, string port="0", bool draft=false)
    {
        if (Utf8.GetByteCount(json) is < 1 or > MaxBytes) throw new FormatException("Expected 1..262144 bytes");
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth=6, AllowDuplicateProperties=false });
        var root = document.RootElement;
        Fields(root, "preset","steps");
        string preset=Text(root,"preset");
        bool modbus=preset=="modbus-tcp";
        var options = Options.Parse(["serve",modbus ? "--protocol" : "--preset",preset,"--port",port]);
        var steps = root.GetProperty("steps");
        if (steps.GetArrayLength() > 256 || (!draft && steps.GetArrayLength()==0)) throw new FormatException("Expected 1..256 steps");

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
                            if (check.Error!=null && (modbus ? check.Error!="modbus_04" : check.Error=="modbus_04"))
                                throw new FormatException("Error type does not match the protocol");
                            if (Probe.IsBit(options.Preset,check) && check.Values?.Any(v => v>1)==true)
                                throw new FormatException("Bit values must be 0 or 1");
                            budget += check.Timeout;
                            checks++;
                            break;
                        case "mode" or "fault" or "demo" or "set" or "clear" or "failCoil" or "coil" or "scan":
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
        if ((!draft && checks == 0) || budget > 300000) throw new FormatException("Include an expect step within 300000 ms");
        return new Plan(options,steps.Clone(),checks);
    }

    public static async Task<Report> Execute(string json, string port="0",
        CancellationToken cancel=default, IProgress<(int step,int total)>? progress=null)
    {
        var (options, steps, checks) = await Validate(json,port);
        cancel.ThrowIfCancellationRequested();
        // Reset the servo clock and lamp changes made during preflight.
        if (options.Server.Modbus!=null)
            options = options with { Server = options.Server with { Modbus = new ModbusMemory() } };
        if (options.Server.Servo is {} station)
            options = options with { Server = options.Server with { Servo = new ServoStation(station.Preset) } };
        await using var session = new Session(options);
        session.Start();
        var results = new List<Outcome>();
        int passed = 0;
        int index = 0;
        foreach (var item in steps.EnumerateArray())
        {
            cancel.ThrowIfCancellationRequested();
            index++;
            progress?.Report((index,steps.GetArrayLength()));
            string op = Text(item,"op");
            if (op == "wait") await Task.Delay(item.GetProperty("ms").GetInt32(),cancel);
            else if (op == "expect")
            {
                var check = Check.Parse(item);
                long start = Stopwatch.GetTimestamp();
                var actual = await Probe.Read(session.Server, options.Preset, check, cancel);
                cancel.ThrowIfCancellationRequested();
                bool ok = check.Values != null ? actual.Values?.SequenceEqual(check.Values) == true
                    : actual.Error == check.Error;
                if (ok) passed++;
                results.Add(new(index,ok,check.Address,new(check.Values,check.Error),
                    new(actual.Values,actual.Error),Stopwatch.GetElapsedTime(start).TotalMilliseconds));
            }
            else session.Execute(item);
        }
        await session.DisposeAsync();
        cancel.ThrowIfCancellationRequested();
        return new Report(passed==checks,1,options.Preset,checks,passed,checks-passed,results,session.Status());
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
        if (type is not ("timeout" or "disconnect" or "bad_length" or "end_code_0051" or "modbus_04"))
            throw new FormatException("Unknown error");
        return new(address,null,type,timeout);
    }
}
