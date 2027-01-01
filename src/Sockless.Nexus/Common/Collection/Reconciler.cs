using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common.Collection;

/// <summary>
/// Brings what sources say together with the devices. The rules are in <see cref="Matching"/> and <see cref="Projection"/>; this
/// loads and saves. Every method expects a transaction that holds <see cref="NexusLock.Inventory"/>, and leaves saving to its caller.
/// </summary>
public sealed class Reconciler(NexusDbContext db)
{
    private List<Device> _devices = [];
    private List<SourceRecord> _records = [];
    private Dictionary<Guid, SourceKind> _kinds = [];
    private List<Link> _links = [];
    private List<Protection> _protections = [];
    private List<ContainerHost> _hosts = [];

    public async Task ApplyAsync(Source source, Snapshot snapshot, DateTimeOffset now, CancellationToken ct)
    {
        await LoadAsync(ct);
        _kinds[source.Id] = source.Kind;
        var before = _devices.ToDictionary(d => d.Id, DeviceState.Of);
        var own = _records.Where(r => r.SourceId == source.Id).ToDictionary(r => r.Key);
        var seen = new HashSet<string>();
        foreach (var fact in snapshot.Devices)
        {
            if (!seen.Add(fact.Key))
                continue;
            if (!own.TryGetValue(fact.Key, out var record))
            {
                own[fact.Key] = record = new() { SourceId = source.Id, Key = fact.Key, FirstSeenAt = now };
                db.Records.Add(record);
                _records.Add(record);
            }
            (record.Facts, record.LastSeenAt, record.MissingSince) = (fact.BackupServer is { } backups ? fact with { BackupServer = backups.KeepFrom(record.Facts.BackupServer) } : fact, now, null);
        }
        if (snapshot.IsComplete)
            foreach (var record in own.Values.Where(r => !seen.Contains(r.Key)))
                record.MissingSince ??= now;

        var outside = Topology.Outside(_devices, _records);
        // Those that know the whole device first: the others then find it.
        foreach (var record in own.Values.Where(r => r.DeviceId is null && r.MissingSince is null).OrderBy(r => !r.Facts.IsWhole).ThenBy(r => r.Key, StringComparer.Ordinal))
        {
            var match = Matching.Match(record.Facts, source.Id, Identities());
            if (match is NewDevice && IsOutside(record.Facts))
            {
                // Somebody else's. It isn't kept at all, or it would wait in the review list.
                _records.Remove(record);
                db.Records.Remove(record);
                continue;
            }
            record.DeviceId = match switch
            {
                SameDevice same => same.DeviceId,
                NewDevice => Add(new Device { CreatedAt = now, NewSince = source.IsSettled(now) ? now : null }).Id,
                Unclear => null,
            };
        }
        Absorb(own.Values.Where(r => r is { Facts.IsWhole: true, MissingSince: null, DeviceId: not null }).Select(r => r.DeviceId!.Value).Distinct());
        Rebuild(own.Values.Select(r => r.DeviceId), now);
        await ApplyNetworksAsync(source, snapshot, ct);
        await ApplySitesAsync(source, snapshot, now, ct);
        await ApplyContainerHostsAsync(source, snapshot, now, ct);
        await ApplyImageScansAsync(source, snapshot, ct);
        if (source.IsSettled(now))
            Remember(own.Values.Select(r => r.DeviceId).Distinct(), before, source, now);
        else if (source.SettledAt is null && snapshot.IsComplete)
            db.Events.Add(new() { At = now, Kind = EventKind.Found, Subject = source.Name, Text = $"Read completely for the first time, with {snapshot.Summary}" });

        bool IsOutside(DeviceFact fact) => !fact.IsWhole && fact.Interfaces.Exists(i => i.Mac is not null) && fact.Interfaces.All(i => i.Mac is null || outside.Contains(i.Mac));
    }

    /// <summary>Puts what is different now in the history. The first time a source is read, everything would be.</summary>
    private void Remember(IEnumerable<Guid?> devices, Dictionary<Guid, DeviceState> before, Source source, DateTimeOffset now)
    {
        var all = _devices.ToDictionary(d => d.Id);
        foreach (var id in devices)
            if (id is null || !all.TryGetValue(id.Value, out var device))
                continue;
            else if (before.TryGetValue(device.Id, out var state))
                db.Events.AddRange(DeviceState.Compare(device, state, DeviceState.Of(device), host => all.GetValueOrDefault(host)?.Name ?? "a deleted device", now));
            else
                db.Events.Add(new() { At = now, Kind = EventKind.Found, DeviceId = device.Id, Subject = device.Name, Text = $"Seen for the first time, by {source.Name}" });
    }

    /// <summary>Everything about one device becomes part of another. What a person entered there fills the gaps here.</summary>
    public async Task<(Device Into, Device From)?> MergeAsync(Guid into, Guid from, CancellationToken ct)
    {
        await LoadAsync(ct);
        if (into == from || _devices.Find(d => d.Id == into) is not { } target || _devices.Find(d => d.Id == from) is not { } other)
            return null;
        foreach (var record in _records.Where(r => r.DeviceId == from || r.DeviceId == into))
            record.Pinned = true;
        Move(other, target);
        target.NewSince = null;
        Rebuild([into], DateTimeOffset.UtcNow);
        return (target, other);
    }

    /// <summary>A person says which device a record belongs to. Without one, it becomes a device of its own.</summary>
    public async Task<Device?> AssignAsync(Guid recordId, Guid? deviceId, CancellationToken ct)
    {
        await LoadAsync(ct);
        if (_records.Find(r => r.Id == recordId) is not { } record || (deviceId is not null && _devices.All(d => d.Id != deviceId)))
            return null;
        var before = record.DeviceId;
        var device = deviceId is null ? Add(new Device()) : _devices.Single(d => d.Id == deviceId);
        (record.DeviceId, record.Pinned, device.NewSince) = (device.Id, true, null);
        if (before is not null)
            foreach (var rest in _records.Where(r => r.DeviceId == before))
                rest.Pinned = true; // or the rules would put them together again
        Rebuild([before, device.Id], DateTimeOffset.UtcNow);
        return device;
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        _devices = await db.Devices.Include(d => d.Interfaces).ThenInclude(i => i.Addresses).AsSplitQuery().ToListAsync(ct);
        _records = await db.Records.ToListAsync(ct);
        _links = await db.Links.ToListAsync(ct);
        _protections = await db.Protections.ToListAsync(ct);
        _hosts = await db.ContainerHosts.ToListAsync(ct);
        _kinds = await db.Sources.ToDictionaryAsync(s => s.Id, s => s.Kind, ct);
    }

    private Device Add(Device device)
    {
        db.Devices.Add(device);
        _devices.Add(device);
        return device;
    }

    private List<Identity> Identities()
    {
        var records = _records.ToLookup(r => r.DeviceId);
        return [.. _devices.Select(d => Identity.Of(d, records[d.Id]))];
    }

    private void Absorb(IEnumerable<Guid> devices)
    {
        foreach (var id in devices)
        {
            var identities = Identities();
            foreach (var sighting in Matching.Absorbed(identities.Single(i => i.DeviceId == id), identities))
                Move(_devices.Single(d => d.Id == sighting), _devices.Single(d => d.Id == id));
        }
    }

    private void Move(Device from, Device to)
    {
        foreach (var record in _records.Where(r => r.DeviceId == from.Id))
            record.DeviceId = to.Id;
        foreach (var child in _devices.Where(d => d.ParentId == from.Id))
            child.ParentId = child.Id == to.Id ? null : to.Id;
        foreach (var child in _devices.Where(d => d.DiscoveredParentId == from.Id))
            child.DiscoveredParentId = child.Id == to.Id ? null : to.Id;

        var (a, b) = (to.Entered, from.Entered);
        if (a.Kind is null && to.TypeId is null)
            to.Choose(b.Kind, from.Type);
        (a.Name, a.Manufacturer) = (a.Name ?? b.Name, a.Manufacturer ?? b.Manufacturer);
        (a.Model, a.SerialNumber, a.Software) = (a.Model ?? b.Model, a.SerialNumber ?? b.SerialNumber, a.Software ?? b.Software);
        (to.Owner, to.LocationId, to.PurchasedOn, to.WarrantyEndsOn) = (to.Owner ?? from.Owner, to.LocationId ?? from.LocationId, to.PurchasedOn ?? from.PurchasedOn, to.WarrantyEndsOn ?? from.WarrantyEndsOn);
        to.SupportEndsOn ??= from.SupportEndsOn;
        to.Phases = to.Phases == Phases.None ? from.Phases : to.Phases;
        to.ParentId ??= from.ParentId == to.Id ? null : from.ParentId;
        to.Notes = to.Notes is null ? from.Notes : from.Notes is null ? to.Notes : $"{to.Notes}\n\n{from.Notes}";
        to.Tags = [.. to.Tags.Union(from.Tags, StringComparer.OrdinalIgnoreCase)];

        // Someone knew it. That another source now knows more about it doesn't make it new again.
        if (from.NewSince is null || to.NewSince is null)
            to.NewSince = null;

        foreach (var item in from.Interfaces.Where(i => i.SourceId is null || i.LeadsToInternet).ToList())
        {
            from.Interfaces.Remove(item);
            item.DeviceId = to.Id;
            to.Interfaces.Add(item);
        }
        MoveLinks(from.Id, to.Id);
        foreach (var change in db.Changes.Where(c => c.DeviceId == from.Id))
            change.DeviceId = to.Id;
        foreach (var link in db.SwitchLinks.Where(l => l.DeviceId == from.Id))
            link.DeviceId = to.Id;
        if (!db.BatteryRules.Any(r => r.DeviceId == to.Id))
            foreach (var rule in db.BatteryRules.Where(r => r.DeviceId == from.Id))
                rule.DeviceId = to.Id;
        foreach (var past in db.Events.Where(e => e.DeviceId == from.Id))
            past.DeviceId = to.Id;
        foreach (var host in db.ContainerHosts.Where(h => h.DeviceId == from.Id))
            host.DeviceId = to.Id;
        MoveAlerts(from.Id, to.Id);
        MovePlaces(from.Id, to.Id);
        _devices.Remove(from);
        db.Devices.Remove(from);
    }

    /// <summary>So that nobody hears about the same device twice.</summary>
    private void MoveAlerts(Guid from, Guid to)
    {
        var alerts = db.Alerts.Where(a => a.SubjectId == from || a.SubjectId == to).ToList();
        foreach (var alert in alerts.Where(a => a.SubjectId == from))
        {
            var key = alert.Key.Replace(from.ToString(), to.ToString());
            if (key != alert.Key && alerts.Exists(a => a.Key == key))
                db.Alerts.Remove(alert);
            else
                (alert.Key, alert.SubjectId) = (key, to);
        }
    }

    /// <summary>In the rack, on a map and on cables. A device is in one place only, so the place of the one that stays wins.</summary>
    private void MovePlaces(Guid from, Guid to)
    {
        var places = db.Set<RackItem>().Where(i => i.DeviceId == from || i.DeviceId == to).ToList();
        if (places.Find(i => i.DeviceId == from) is { } place && !places.Exists(i => i.DeviceId == to))
            place.DeviceId = to;
        var pins = db.Pins.Where(p => p.DeviceId == from || p.DeviceId == to).ToList();
        if (pins.Find(p => p.DeviceId == from) is { } pin && !pins.Exists(p => p.DeviceId == to))
            pin.DeviceId = to;
        foreach (var cable in db.Cables.Where(c => c.FromId == from || c.ToId == from).ToList())
        {
            (cable.FromId, cable.ToId) = (cable.FromId == from ? to : cable.FromId, cable.ToId == from ? to : cable.ToId);
            if (cable.FromId == cable.ToId)
                db.Cables.Remove(cable);
        }
    }

    /// <summary>Where a person said it is plugged in, unless the other device already has a place.</summary>
    private void MoveLinks(Guid from, Guid to)
    {
        foreach (var link in _links.Where(l => l.UplinkId == from))
            link.UplinkId = to;
        if (_links.Find(l => l.DeviceId == from) is { } own && !_links.Exists(l => l.DeviceId == to))
            own.DeviceId = to;
        foreach (var useless in _links.Where(l => l.DeviceId == from || l.DeviceId == l.UplinkId).ToList())
        {
            _links.Remove(useless);
            db.Links.Remove(useless);
        }
        foreach (var protection in _protections.Where(p => p.DeviceId == from))
            protection.DeviceId = to;
    }

    private void Rebuild(IEnumerable<Guid?> devices, DateTimeOffset now)
    {
        var records = _records.ToLookup(r => r.DeviceId);
        var keys = _records.Where(r => r.DeviceId is not null).ToDictionary(r => (r.SourceId, r.Key), r => r.DeviceId);
        var hosts = _hosts.ToDictionary(h => (h.SourceId, ContainerHost.ParentKey(h.Key)), h => h.DeviceId);
        foreach (var id in devices.Distinct())
            if (id is not null && _devices.Find(d => d.Id == id) is { } device)
                Projection.Apply(device, records[id].Select(r => new Projection.Origin(r, _kinds[r.SourceId])), (source, key) => keys.GetValueOrDefault((source, key)) ?? hosts.GetValueOrDefault((source, key)), now);
    }

    /// <summary>Nobody enters anything about a site, so one that a complete snapshot is without can go. The history keeps it.</summary>
    private async Task ApplySitesAsync(Source source, Snapshot snapshot, DateTimeOffset now, CancellationToken ct)
    {
        var known = await db.Sites.Where(s => s.SourceId == source.Id).ToDictionaryAsync(s => s.Key, ct);
        var seen = new HashSet<string>();
        foreach (var fact in snapshot.Sites.Where(f => seen.Add(f.Key)))
        {
            if (known.TryGetValue(fact.Key, out var site))
                foreach (var text in Site.Compare(site.Facts, fact))
                    Tell(EventKind.Changed, fact, text);
            else
            {
                db.Sites.Add(site = new() { SourceId = source.Id, Key = fact.Key, FirstSeenAt = now });
                Tell(EventKind.Found, fact, $"Published by {source.Name}, {(fact.IsOpen ? "and can be reached from the internet" : "not reachable from the internet")}");
            }
            (site.Facts, site.LastSeenAt) = (fact, now);
        }
        if (snapshot.IsComplete)
            foreach (var gone in known.Values.Where(s => !seen.Contains(s.Key)))
            {
                db.Sites.Remove(gone);
                Tell(EventKind.Changed, gone.Facts, $"Not published by {source.Name} any more");
            }

        void Tell(EventKind kind, SiteFact site, string text)
        {
            if (source.IsSettled(now))
                db.Events.Add(new() { At = now, Kind = kind, Subject = site.Address, Text = text });
        }
    }

    /// <summary>One that can't be read keeps what was known of it, and one that is gone keeps the device that a person chose.</summary>
    private async Task ApplyContainerHostsAsync(Source source, Snapshot snapshot, DateTimeOffset now, CancellationToken ct)
    {
        var known = await db.ContainerHosts.Where(h => h.SourceId == source.Id).ToDictionaryAsync(h => h.Key, ct);
        var seen = new HashSet<string>();
        foreach (var fact in snapshot.ContainerHosts.Where(f => seen.Add(f.Key)))
        {
            if (!known.TryGetValue(fact.Key, out var host))
                db.ContainerHosts.Add(host = new() { SourceId = source.Id, Key = fact.Key, FirstSeenAt = now });
            (host.Problem, host.MissingSince) = (fact.Problem, null);
            if (fact.Problem is null)
                (host.Facts, host.LastSeenAt) = (fact, now);
            else
                host.Facts = host.Facts with { Key = fact.Key, Name = fact.Name, Address = fact.Address };
        }
        if (snapshot.IsComplete)
            foreach (var host in known.Values.Where(h => !seen.Contains(h.Key)))
                host.MissingSince ??= now;
    }

    /// <summary>Only a complete snapshot can say that a scan is gone.</summary>
    private async Task ApplyImageScansAsync(Source source, Snapshot snapshot, CancellationToken ct)
    {
        var known = await db.ImageScans.Where(s => s.SourceId == source.Id).ToDictionaryAsync(s => s.ImageId, ct);
        foreach (var fact in snapshot.ImageScans.DistinctBy(f => f.ImageId))
            if (known.Remove(fact.ImageId, out var scan))
                scan.Facts = fact;
            else
                db.ImageScans.Add(new() { SourceId = source.Id, ImageId = fact.ImageId, Facts = fact });
        if (snapshot.IsComplete)
            db.ImageScans.RemoveRange(known.Values);
    }

    /// <summary>
    /// Networks are only added and kept up to date. The first source that knows the range of one keeps it, and others fill in what that
    /// one doesn't say. A VLAN without a known range is a network too, until a source or a person says which range it has.
    /// </summary>
    private async Task ApplyNetworksAsync(Source source, Snapshot snapshot, CancellationToken ct)
    {
        var networks = await db.Networks.ToListAsync(ct);
        var ranges = await db.Ranges.Where(r => r.SourceId == source.Id).ToListAsync(ct);
        Network Add(Network network)
        {
            db.Networks.Add(network);
            networks.Add(network);
            return network;
        }

        foreach (var fact in snapshot.Networks.DistinctBy(n => n.Prefix))
        {
            var network = networks.Find(n => n.Prefix == fact.Prefix) ?? networks.Find(n => n.Prefix is null && n.VlanId is not null && n.VlanId == fact.VlanId) ?? Add(new() { SourceId = source.Id });
            if (network.Prefix is null)
            {
                network.Prefix = fact.Prefix;
                if (network.SourceId is null)
                    network.Gateway ??= fact.Gateway; // a person entered the VLAN without its range
                else
                    network.SourceId = source.Id;
            }
            if (network.SourceId is { } owner && !_kinds.ContainsKey(owner))
                network.SourceId = source.Id; // that one was deleted
            if (network.SourceId == source.Id)
                (network.Name, network.VlanId, network.Gateway) = (fact.Name, fact.VlanId ?? network.VlanId, fact.Gateway ?? network.Gateway);
            else if (network.SourceId is not null)
                (network.VlanId, network.Gateway) = (network.VlanId ?? fact.VlanId, network.Gateway ?? fact.Gateway);

            if (fact.Pools is not { } pools)
                continue;
            var known = ranges.Where(r => r.NetworkId == network.Id).ToList();
            db.Ranges.RemoveRange(known.Where(r => !pools.Contains(new(r.First, r.Last))));
            db.Ranges.AddRange(pools.Distinct().Where(p => !known.Exists(r => new PoolFact(r.First, r.Last) == p))
                .Select(p => new AddressRange { NetworkId = network.Id, First = p.First, Last = p.Last, Kind = RangeKind.Dhcp, SourceId = source.Id }));
        }

        foreach (var vlan in snapshot.Devices.SelectMany(d => d.Vlans).Where(v => v.Id is > 0 and < 4095).DistinctBy(v => v.Id))
            if (networks.Find(n => n.VlanId == vlan.Id) is not { } known)
                Add(new() { Name = vlan.Name, VlanId = vlan.Id, SourceId = source.Id });
            else if (known.Prefix is null && known.SourceId is { } owner && (owner == source.Id || !_kinds.ContainsKey(owner)))
                (known.Name, known.SourceId) = (vlan.Name, source.Id);
        db.Networks.RemoveRange(networks.Where(n => n is { Prefix: null, SourceId: not null } && networks.Exists(other => other != n && other.VlanId == n.VlanId && (other.Prefix is not null || other.SourceId is null))));
    }
}
