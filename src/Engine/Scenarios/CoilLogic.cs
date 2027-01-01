namespace McSimulator.Scenarios;

// Virtual time advances only on scan. All outputs use the same input snapshot.
internal sealed class CoilLogic(VirtualPlc plc)
{
    private readonly record struct Contact(Device Key, bool Inverted);
    private sealed record Coil(Device Output, Contact[][] When, Contact[][] Block, int Delay)
    {
        public int Elapsed { get; set; }
        public IEnumerable<Contact> Inputs => When.Concat(Block).SelectMany(group => group);
    }

    private readonly List<Coil> coils = [];
    public bool Active => coils.Count != 0;

    private Device Bit(string text)
    {
        var key = Device.Parse(text);
        if (!key.IsBit) throw new FormatException("Expected a bit device");
        plc.Inspect(text); // Includes preset-specific address range checks.
        return key;
    }

    private Contact[][] Parse(string text)
    {
        if (text.Length is < 1 or > 256) throw new FormatException("Expected 1..256 characters");
        return text.Split('|').Select(group => group.Split('&').Select(token =>
        {
            var term = token.Trim();
            bool inverted = term.StartsWith('!');
            return new Contact(Bit(inverted ? term[1..] : term), inverted);
        }).ToArray()).ToArray();
    }

    public void Define(string address, string when, string? block, int delay)
    {
        if (coils.Count >= 64 || delay is < 0 or > 60000)
            throw new FormatException("Expected at most 64 coils and a delay of 0..60000 ms");
        var output = Bit(address);
        if (output.Code is not (0x90 or 0x9d)) throw new FormatException("Expected an M or Y output");
        if (coils.Any(c => c.Output == output)) throw new FormatException("Duplicate coil");
        var next = new Coil(output, Parse(when), block == null ? [] : Parse(block), delay);
        if (coils.Append(next).SelectMany(c => c.Inputs).Any(t => t.Key == output)
            || next.Inputs.Any(t => coils.Any(c => c.Output == t.Key)))
            throw new FormatException("Coil outputs and input contacts must be separate");
        coils.Add(next);
        try { Apply([], 0); }
        catch { coils.Remove(next); throw; }
    }

    public void Scan(int ms)
    {
        if (!Active || ms is < 1 or > 60000)
            throw new FormatException("Define a coil before scanning 1..60000 ms");
        Apply([], ms);
    }

    public void Apply(Dictionary<string,ushort> values, int ms = 0)
    {
        if (!Active) { plc.Memory.SetMany(values); return; }
        var inputs = values.ToDictionary(pair => Device.Parse(pair.Key), pair => pair.Value);
        if (coils.Any(c => inputs.ContainsKey(c.Output)))
            throw new FormatException("Cannot set an active coil output");

        bool Closed(Contact t)
        {
            if (!inputs.TryGetValue(t.Key, out ushort value))
                inputs[t.Key] = value = plc.Memory.Get(t.Key.ToString());
            return (value != 0) != t.Inverted;
        }
        bool Matches(Contact[][] expression) => expression.Any(group => group.All(Closed));

        var elapsed = new int[coils.Count];
        var changes = new Dictionary<string,ushort>(values);
        for (int i = 0; i < coils.Count; i++)
        {
            var coil = coils[i];
            bool enabled = !Matches(coil.Block) && Matches(coil.When);
            elapsed[i] = enabled ? Math.Min(coil.Delay, coil.Elapsed + ms) : 0;
            changes.Add(coil.Output.ToString(), (ushort)(enabled && elapsed[i] >= coil.Delay ? 1 : 0));
        }
        // Commit timer state only after the complete memory batch passes validation.
        plc.Memory.SetMany(changes);
        for (int i = 0; i < coils.Count; i++) coils[i].Elapsed = elapsed[i];
    }

    public void Clear() => coils.Clear();
}
