using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using McSimulator.Scenarios;

namespace McSimulator;

// Immutable after parsing. Matches are exact, including the point count and device unit.
internal sealed class ReadRules
{
    private readonly record struct Key(Device Start, int Count);
    private readonly record struct Action(Fault Mode, ushort Code, int Delay);
    private readonly HashSet<Key> allowed = [];
    private readonly Dictionary<Key,Action> faults = [];
    private uint? zrWords;

    internal static ReadRules Load(string path, bool extended)
    {
        try
        {
            using var doc = JsonDocument.Parse(Scenario.Load(path), new JsonDocumentOptions {
                MaxDepth=5, AllowDuplicateProperties=false });
            var root = doc.RootElement;
            static void Only(JsonElement item, params string[] keys)
            {
                foreach (var p in item.EnumerateObject())
                    if (!keys.Contains(p.Name)) throw new FormatException($"Unknown rule field: {p.Name}");
            }
            var result = new ReadRules();
            Only(root,"allow","zrWords","faults");
            ulong size=extended ? 1UL<<32 : 1UL<<24;
            if (root.TryGetProperty("zrWords",out var capacity))
            {
                result.zrWords=capacity.GetUInt32();
                if (result.zrWords>size) throw new FormatException("Invalid ZR capacity");
            }
            Key ReadKey(JsonElement item)
            {
                var start=Device.Parse(item.GetProperty("address").GetString() ?? "");
                if (start.Module!=null) throw new FormatException("Module reads are outside this rule set");
                int count=item.GetProperty("count").GetInt32();
                if (count<1 || count>(start.IsBit ? 3584 : 960) || (ulong)start.Index+(uint)count>size)
                    throw new FormatException("Invalid rule range");
                return new(start,count);
            }
            if (root.TryGetProperty("allow",out var allow))
            {
                if (allow.GetArrayLength() is <1 or >256) throw new FormatException("Expected 1..256 permitted reads");
                foreach (var item in allow.EnumerateArray())
                {
                    Only(item,"address","count");
                    if (!result.allowed.Add(ReadKey(item))) throw new FormatException("Duplicate permitted read");
                }
            }
            if (root.TryGetProperty("faults",out var faults))
            {
                if (faults.GetArrayLength() is <1 or >256) throw new FormatException("Expected 1..256 faults");
                foreach (var item in faults.EnumerateArray())
                {
                    var key=ReadKey(item);
                    if (!result.Permitted(key) || result.Outside(key)) throw new FormatException("Unreachable fault");
                    var mode=Options.Choice<Fault>(item.GetProperty("value").GetString() ?? "");
                    int delay=0;
                    ushort code=0;
                    if (mode==Fault.EndCode)
                    {
                        Only(item,"address","count","value","code");
                        string hex=item.GetProperty("code").GetString() ?? "";
                        if (hex.Length!=4 || !ushort.TryParse(hex,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out code) || code==0)
                            throw new FormatException("Expected a nonzero four-digit hex code");
                    }
                    else if (mode==Fault.Delay)
                    {
                        Only(item,"address","count","value","delayMs");
                        delay=item.GetProperty("delayMs").GetInt32();
                        if (delay is <1 or >30000) throw new FormatException("Invalid rule delay");
                    }
                    else
                    {
                        Only(item,"address","count","value");
                        if (mode==Fault.None) throw new FormatException("Remove the rule to clear the fault");
                    }
                    if (!result.faults.TryAdd(key,new(mode,code,delay))) throw new FormatException("Duplicate fault");
                }
            }
            if (result.allowed.Count==0 && result.zrWords==null && result.faults.Count==0)
                throw new FormatException("Empty read rules");
            return result;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or UnauthorizedAccessException)
        {
            throw new FormatException("Invalid read rules: "+e.Message,e);
        }
    }

    private bool Permitted(Key k) => allowed.Count==0 || allowed.Contains(k);
    private bool Outside(Key k) => k.Start.Code==0xb0 && zrWords is uint n && (ulong)k.Start.Index+(uint)k.Count>n;

    // The protocol parser has already checked the frame, command, count and device type.
    internal (Fault mode, int delay, string reason, ushort code) Select(Device start, int count)
    {
        Key key=new(start,count);
        if (!Permitted(key)) return (Fault.EndCode,0,"denied",0xc059);
        if (Outside(key)) return (Fault.EndCode,0,"zr_limit",0xc056);
        if (faults.TryGetValue(key,out var action)) return (action.Mode,action.Delay,"injected",action.Code);
        return (Fault.None,0,"read",0);
    }

    internal static byte[] Error(ReadOnlySpan<byte> request, ushort code)
    {
        byte[] reply=new byte[20];
        reply[0]=0xd0;
        request[2..7].CopyTo(reply.AsSpan(2));
        reply[7]=11;
        BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(9),code);
        request[2..7].CopyTo(reply.AsSpan(11));
        request[11..15].CopyTo(reply.AsSpan(16));
        return reply;
    }
}
