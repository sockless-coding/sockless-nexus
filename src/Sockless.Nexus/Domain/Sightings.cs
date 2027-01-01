using System.Net;
using System.Net.NetworkInformation;

namespace Sockless.Nexus.Domain;

/// <summary>Whether something was seen on the network when its sources were last read.</summary>
/// <param name="IsNow">In the latest reading of a source that still answers.</param>
/// <param name="At">Null when it never was, such as a reservation that nothing used yet.</param>
public sealed record Seen(bool IsNow, DateTimeOffset? At);

/// <summary>
/// Tells what is on the network from what is only written down. A reservation in a DHCP server says that somebody expects a device, and
/// not that it is there. Nothing of it is stored, except when an address was last seen.
/// </summary>
public sealed class Sightings
{
    /// <summary>Between reading the first and the last part of a source.</summary>
    private static readonly TimeSpan Reading = TimeSpan.FromMinutes(5);

    /// <summary>As patient as the alerts: a source may miss two readings.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(30);

    private readonly ILookup<Guid, SourceRecord> _records;
    private readonly Dictionary<Guid, Source> _sources;

    /// <summary>When each source was last read. Without those that stopped answering: what they said says nothing about now.</summary>
    private readonly Dictionary<Guid, DateTimeOffset> _readAt;
    private readonly Dictionary<PhysicalAddress, Seen> _behindPorts;

    public Sightings(IEnumerable<SourceRecord> records, IEnumerable<Source> sources, DateTimeOffset now)
    {
        var all = records.ToList();
        _sources = sources.ToDictionary(s => s.Id);
        _records = all.Where(r => r.DeviceId is not null && _sources.ContainsKey(r.SourceId)).ToLookup(r => r.DeviceId!.Value);
        _readAt = all.Where(r => _sources.ContainsKey(r.SourceId)).GroupBy(r => r.SourceId).Select(g => (g.Key, At: g.Max(r => r.LastSeenAt)))
            .Where(x => _sources[x.Key].Enabled && x.At + (2 * TimeSpan.FromMinutes(_sources[x.Key].IntervalMinutes)) + Fresh >= now).ToDictionary();
        _behindPorts = (from r in all where _sources.ContainsKey(r.SourceId) from i in r.Facts.Interfaces from b in i.Behind select (b.Mac, r.SourceId, r.LastSeenAt))
            .GroupBy(x => x.Mac).ToDictionary(g => g.Key, g => new Seen(g.Any(x => IsNow(x.SourceId, x.LastSeenAt)), g.Max(x => x.LastSeenAt)));
    }

    /// <summary>Null when this can't tell: for what nobody reads, and for a device that a source knows itself, which then says how it is.</summary>
    public Seen? Of(Device device)
    {
        var records = _records[device.Id].ToList();
        if (device.Status != DeviceStatus.Active || records.Count == 0 || records.Exists(r => r is { Facts.IsWhole: true, MissingSince: null }))
            return null;
        List<Seen> seen =
        [
            .. records.Where(r => !IsWrittenDown(r)).Select(r => new Seen(IsNow(r.SourceId, r.LastSeenAt), r.LastSeenAt)),
            .. device.Interfaces.SelectMany(i => i.Addresses).Select(a => Of(device, a)),
            .. device.Interfaces.Select(i => i.Mac is { } mac ? _behindPorts.GetValueOrDefault(mac) : null).OfType<Seen>(),
        ];
        return new(seen.Exists(s => s.IsNow), seen.Max(s => s.At));
    }

    public Seen Of(Device device, InterfaceAddress address) => new(
        _records[device.Id].Any(r => r.Facts.Interfaces.SelectMany(i => i.Addresses).Any(a => a.Ip.Equals(address.Ip) && a.LastSeenAt is { } at && IsNow(r.SourceId, at))), address.LastSeenAt);

    /// <summary>A firewall lists its reservations between what it sees. Only the time of an address tells them apart. Other sources list what is there.</summary>
    private bool IsWrittenDown(SourceRecord record) => _sources[record.SourceId].Kind == SourceKind.PfSense || record.Facts.IsWhole;

    private bool IsNow(Guid source, DateTimeOffset at) => _readAt.TryGetValue(source, out var read) && at >= read - Reading;

    /// <summary>The reservations that a device doesn't use now, while it does use another address: it is in another network at the moment.</summary>
    public HashSet<IPAddress> Spare(Device device)
    {
        var all = device.Interfaces.SelectMany(i => i.Addresses).ToLookup(a => Of(device, a).IsNow);
        return all[true].Any() ? [.. all[false].Where(a => a.Assignment == Assignment.Reservation).Select(a => a.Ip).Except(all[true].Select(a => a.Ip))] : [];
    }
}
