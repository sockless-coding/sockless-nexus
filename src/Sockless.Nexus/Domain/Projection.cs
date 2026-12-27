namespace Sockless.Nexus.Domain;

/// <summary>
/// Works out what is discovered about a device from what all its sources say. The result depends only on the records, not on the
/// order they came in, so it can be done again after a merge or a split.
/// </summary>
public static class Projection
{
    /// <summary>A phone that is out for the week is not missing. A VM that its hypervisor no longer lists is.</summary>
    public static readonly TimeSpan SightingGrace = TimeSpan.FromDays(7);

    public sealed record Origin(SourceRecord Record, SourceKind Kind);

    /// <summary>The most trusted source first. What a source no longer sees counts only when no other source sees the device.</summary>
    public static List<Origin> Order(IEnumerable<Origin> records)
    {
        var all = records.OrderBy(o => Source.Rank(o.Kind)).ThenBy(o => !o.Record.Facts.IsWhole).ThenBy(o => o.Record.SourceId).ThenBy(o => o.Record.Key, StringComparer.Ordinal).ToList();
        var live = all.Where(o => o.Record.MissingSince is null).ToList();
        return live.Count > 0 ? live : all;
    }

    /// <param name="parents">Which device a key of a source stands for.</param>
    public static void Apply(Device device, IEnumerable<Origin> records, Func<Guid, string, Guid?> parents, DateTimeOffset now)
    {
        var all = records.ToList();
        if (all.Count == 0)
            return; // keep what was last known
        var origins = Order(all);
        T? First<T>(Func<DeviceFact, T?> pick) => origins.Select(o => pick(o.Record.Facts)).FirstOrDefault(v => v is not null);

        var facts = device.Discovered;
        (facts.Name, facts.Kind, facts.Manufacturer) = (First(f => f.Name), First(f => f.Kind), First(f => f.Manufacturer));
        (facts.Model, facts.SerialNumber, facts.Software) = (First(f => f.Model), First(f => f.SerialNumber), First(f => f.Software));
        device.DiscoveredParentId = origins.Where(o => o.Record.Facts.ParentKey is not null).Select(o => parents(o.Record.SourceId, o.Record.Facts.ParentKey!)).FirstOrDefault(p => p is not null && p != device.Id);
        ApplyInterfaces(device, origins);

        device.IsTransient = Identity.Of(device, all.Select(o => o.Record)).IsTransient;
        if (device.Status != DeviceStatus.Retired)
            device.Status = all.All(o => IsGone(o.Record, now)) ? DeviceStatus.Missing : DeviceStatus.Active;
    }

    private static bool IsGone(SourceRecord record, DateTimeOffset now) => record.MissingSince is { } since && (record.Facts.IsWhole || now - since > SightingGrace);

    private static void ApplyInterfaces(Device device, List<Origin> origins)
    {
        var kept = new HashSet<Guid>();
        var seen = from o in origins from i in o.Record.Facts.Interfaces select (o.Record.SourceId, Fact: i);
        foreach (var same in seen.GroupBy(x => x.Fact.Mac?.ToString() ?? "name " + x.Fact.Name?.ToLowerInvariant()))
        {
            var (first, mac) = (same.First(), same.First().Fact.Mac);
            var name = same.Select(x => x.Fact.Name).FirstOrDefault(n => n is not null) ?? "Unnamed";
            // The row stays the same as long as possible: links and drawings point to it.
            var item = mac is null ? device.Interfaces.Find(i => i.SourceId is not null && i.Mac is null && i.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                : device.Interfaces.Where(i => mac.Equals(i.Mac)).OrderBy(i => i.SourceId is not null).FirstOrDefault();
            if (item is null)
                device.Interfaces.Add(item = new() { DeviceId = device.Id, SourceId = first.SourceId, Mac = mac });
            kept.Add(item.Id);
            if (item.SourceId is not null)
                (item.SourceId, item.Name, item.Kind, item.SpeedMbps) = (first.SourceId, name, first.Fact.Kind, same.Select(x => x.Fact.SpeedMbps).FirstOrDefault(s => s is not null));
            ApplyAddresses(item, [.. from x in same from a in x.Fact.Addresses select (x.SourceId, a)]);
        }
        device.Interfaces.RemoveAll(i => i.SourceId is not null && !kept.Contains(i.Id));
        foreach (var entered in device.Interfaces.Where(i => !kept.Contains(i.Id)))
            entered.Addresses.RemoveAll(a => a.SourceId is not null);
    }

    private static void ApplyAddresses(NetworkInterface item, List<(Guid SourceId, AddressFact Fact)> facts)
    {
        foreach (var same in facts.GroupBy(f => f.Fact.Ip))
        {
            var address = item.Addresses.Find(a => a.Ip.Equals(same.Key));
            if (address is null)
                item.Addresses.Add(address = new() { InterfaceId = item.Id, Ip = same.Key, SourceId = same.First().SourceId });
            address.LastSeenAt = same.Max(f => f.Fact.LastSeenAt) ?? address.LastSeenAt;
            if (address.SourceId is not null)
                (address.SourceId, address.Assignment) = (same.First().SourceId, same.Select(f => f.Fact.Assignment).FirstOrDefault(a => a != Assignment.Unknown));
        }
        item.Addresses.RemoveAll(a => a.SourceId is not null && !facts.Any(f => f.Fact.Ip.Equals(a.Ip)));
    }
}
