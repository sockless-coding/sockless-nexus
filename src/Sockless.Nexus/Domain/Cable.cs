namespace Sockless.Nexus.Domain;

public enum CableKind { Network, Power }

/// <summary>A cable that a person entered, from one device to another. For power, the first end is what gets it.</summary>
public sealed class Cable
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public CableKind Kind { get; init; }
    public Guid FromId { get; set; }
    public Guid? FromInterfaceId { get; set; }
    public Guid ToId { get; set; }
    public Guid? ToInterfaceId { get; set; }

    /// <summary>For power: which socket. A name is enough, because sockets are not in the inventory.</summary>
    public string? Socket { get; set; }

    /// <summary>What is written on the cable.</summary>
    public string? Label { get; set; }
    public string? Notes { get; set; }

    public LinkEnd From => new(FromId, FromInterfaceId);
    public LinkEnd To => new(ToId, ToInterfaceId);
    public object Snapshot() => new { Kind = Kind.ToString(), FromId, FromInterfaceId, ToId, ToInterfaceId, Socket, Label, Notes };
}

/// <summary>Follows cables from end to end, through patch panels and wall outlets.</summary>
public sealed class Cabling(IReadOnlyDictionary<Guid, Device> devices, IReadOnlyCollection<Cable> cables)
{
    private readonly ILookup<Guid, Cable> _byDevice = cables.SelectMany(c => new[] { (c.FromId, c), (c.ToId, c) }).ToLookup(x => x.Item1, x => x.c);

    /// <summary>Only passes on what is on its other side.</summary>
    public static bool IsPassive(DeviceKind kind) => kind is DeviceKind.PatchPanel or DeviceKind.WallOutlet;

    /// <summary>It does its work without a network, so not knowing its place there says nothing.</summary>
    public static bool NeedsNoNetwork(DeviceKind kind) => IsPassive(kind) || kind is DeviceKind.PowerOutlet or DeviceKind.PowerStrip or DeviceKind.Ups or DeviceKind.EnergyMeter;

    /// <summary>How many cables a port can have: a passive one has a front and a back.</summary>
    public static int Room(DeviceKind kind) => IsPassive(kind) ? 2 : 1;

    public IEnumerable<Cable> Network(Guid device) => _byDevice[device].Where(c => c.Kind == CableKind.Network);

    /// <summary>Everything that a cable leads to, the nearest first.</summary>
    public List<LinkEnd> Follow(Guid device, Cable cable)
    {
        List<LinkEnd> way = [];
        var at = cable.FromId == device ? cable.To : cable.From;
        HashSet<Guid> used = [cable.Id];
        while (true)
        {
            way.Add(at);
            if (at.InterfaceId is null || !devices.TryGetValue(at.DeviceId, out var passed) || !IsPassive(passed.Kind)
                || Network(at.DeviceId).FirstOrDefault(c => !used.Contains(c.Id) && (c.From == at || c.To == at)) is not { } next)
                return way;
            used.Add(next.Id);
            at = next.From == at ? next.To : next.From;
        }
    }

    /// <summary>What a device gets its power from, and that in turn, each with its distance.</summary>
    public List<(Cable Cable, int Depth)> Supply(Guid device)
    {
        List<(Cable, int)> all = [];
        HashSet<Guid> seen = [device];
        Add(device, 0);
        return all;

        void Add(Guid id, int depth)
        {
            foreach (var cable in _byDevice[id].Where(c => c.Kind == CableKind.Power && c.FromId == id))
            {
                all.Add((cable, depth));
                if (seen.Add(cable.ToId))
                    Add(cable.ToId, depth + 1);
            }
        }
    }

    /// <summary>What a person said about the device itself. Otherwise those of what it is plugged into.</summary>
    public Phases PhasesOf(Guid device)
    {
        HashSet<Guid> seen = [];
        return Of(device);

        Phases Of(Guid id) =>
            !seen.Add(id) || !devices.TryGetValue(id, out var at) ? Phases.None
            : at.Phases != Phases.None ? at.Phases
            : _byDevice[id].Where(c => c.Kind == CableKind.Power && c.FromId == id).Aggregate(Phases.None, (all, c) => all | Of(c.ToId));
    }

    public IEnumerable<Cable> Supplies(Guid device) => _byDevice[device].Where(c => c.Kind == CableKind.Power && c.ToId == device);
}
