using System.Diagnostics;

namespace McSimulator;

internal sealed class ReadTrace
{
    internal sealed record Entry(long sequence,long ticks,long connection,long phase,string request,string? response,string mode,string reason);
    private readonly Queue<Entry> entries = new();
    private long last, phase;
    internal object Sync { get; } = new();
    internal long Phase => Interlocked.Read(ref phase);
    internal void Advance() => Interlocked.Increment(ref phase);

    internal void Record(long connection,long snapshot,byte[] request,byte[]? response,Fault mode,string reason)
    {
        lock (entries)
        {
            if (entries.Count==1024) entries.Dequeue();
            entries.Enqueue(new(++last,Stopwatch.GetTimestamp(),connection,snapshot,
                Convert.ToHexString(request),response==null ? null : Convert.ToHexString(response),
                mode.ToString(),response==null && mode is not (Fault.Disconnect or Fault.Drop) ? "incomplete" : reason));
        }
    }

    internal Entry[] Snapshot(long after)
    {
        lock (entries) return last<=after ? [] : entries.Where(e=>e.sequence>after).ToArray();
    }

    internal object Page(long after,int limit)
    {
        lock (entries)
        {
            if (after<0 || after>last || limit is <1 or >100) throw new ArgumentException("Invalid trace cursor or limit");
            var rows=entries.Where(x=>x.sequence>after).Take(limit).ToArray();
            return new { last, lost=Math.Max(0,last-entries.Count-after), frequency=Stopwatch.Frequency, entries=rows };
        }
    }
}
