using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

/// <summary>Loads what the topology is worked out from.</summary>
public sealed class TopologyReader(NexusDbContext db)
{
    public sealed record Result(Topology Topology, Dictionary<Guid, Device> Devices, List<SourceRecord> Records);

    public async Task<Result> ReadAsync(CancellationToken ct)
    {
        var devices = await db.Devices.AsNoTracking().Include(d => d.Interfaces).ThenInclude(i => i.Addresses).AsSplitQuery().ToListAsync(ct);
        var records = await db.Records.AsNoTracking().Where(r => r.DeviceId != null).ToListAsync(ct);
        return new(new(devices, records, await db.Links.AsNoTracking().ToListAsync(ct)), devices.ToDictionary(d => d.Id), records);
    }

    public async Task<ProtectedPaths> ProtectAsync(Result result, CancellationToken ct)
    {
        // A guest of a hypervisor has a parent; everything else that a source knows itself is managed through it. An agent comes to
        // Nexus, and not the other way. A Zigbee or Thread device has no way to it at all that Nexus uses, and neither has a meter behind its gateway.
        var sources = (await db.Sources.AsNoTracking().Where(s => s.Enabled && s.Kind != SourceKind.Agent && s.Kind != SourceKind.Zigbee2Mqtt && s.Kind != SourceKind.SmartMeter).Select(s => new { s.Id, s.Kind }).ToListAsync(ct)).ToDictionary(s => s.Id, s => s.Kind);
        var managed = result.Records.Where(r => r is { MissingSince: null, Facts: { IsWhole: true, ParentKey: null, Thread: null } } && sources.ContainsKey(r.SourceId)).ToLookup(r => r.DeviceId!.Value, r => sources[r.SourceId]);
        return new(result.Topology, result.Devices.Values, await db.Networks.AsNoTracking().ToListAsync(ct), await db.Protections.AsNoTracking().ToListAsync(ct),
            [.. managed.Select(m => m.Key)], managed.Where(m => m.All(kind => kind is SourceKind.Redfish or SourceKind.IntelAmt)).Select(m => m.Key).ToHashSet());
    }
}
