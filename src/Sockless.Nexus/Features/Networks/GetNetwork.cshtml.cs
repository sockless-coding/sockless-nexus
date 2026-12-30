using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Networks;

/// <summary>Who uses which address in a network, which are free or set apart, and which are used twice.</summary>
[Authorize(Capabilities.View)]
public sealed class GetNetworkModel(NexusDbContext db) : PageModel
{
    public sealed record Row(InterfaceAddress Address, NetworkInterface Interface, Device Device);

    /// <summary>One line of the address plan: an address that a device uses, or a block that none uses.</summary>
    public sealed record Line(IPAddress First, Row? Used, AddressPlan.Block? Unused);

    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(30);

    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    public Network Network { get; private set; } = null!;
    public List<Row> Rows { get; private set; } = [];
    public List<Line> Lines { get; private set; } = [];
    public List<AddressRange> Ranges { get; private set; } = [];
    public List<IPAddress> Conflicts { get; private set; } = [];

    /// <summary>Who had an address before the one that has it now, such as a container that was made again and got another MAC address.</summary>
    public HashSet<Row> Earlier { get; private set; } = [];
    public List<(Device Device, NetworkInterface Port)> Ports { get; private set; } = [];
    public string? Source { get; private set; }

    /// <summary>Null for a network that is too large to count, or without a range.</summary>
    public AddressPlan? Plan { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await db.Networks.AsNoTracking().FirstOrDefaultAsync(n => n.Id == Id, ct) is not { } network)
            return NotFound();
        Network = network;
        Source = await db.Sources.Where(s => s.Id == network.SourceId).Select(s => s.Name).FirstOrDefaultAsync(ct);
        var devices = await db.Devices.AsNoTracking().Where(d => d.Status != DeviceStatus.Retired).Include(d => d.Interfaces).ThenInclude(i => i.Addresses).AsSplitQuery().ToListAsync(ct);
        Rows = [.. from d in devices from i in d.Interfaces from a in i.Addresses where network.Contains(a.Ip) orderby Network.SortKey(a.Ip), d.Name select new Row(a, i, d)];
        Earlier = FindEarlier(Rows, await db.Sources.ToDictionaryAsync(s => s.Id, s => TimeSpan.FromMinutes(s.IntervalMinutes), ct));
        Conflicts = FindConflicts(Rows.Where(r => !Earlier.Contains(r)));
        Ranges = [.. (await db.Ranges.AsNoTracking().Where(r => r.NetworkId == Id).ToListAsync(ct)).OrderBy(r => Network.SortKey(r.First))];
        Plan = AddressPlan.Of(network, Ranges, Rows.Select(r => r.Address.Ip));
        Lines = [.. Rows.Select(r => new Line(r.Address.Ip, r, null)).Concat((Plan?.Blocks ?? []).Select(b => new Line(b.First, null, b))).OrderBy(l => Network.SortKey(l.First))];
        if (network.VlanId is { } vlan)
            Ports = [.. from d in devices orderby d.Name from i in d.Interfaces where i.UntaggedVlan == vlan || i.TaggedVlans.Contains(vlan) orderby d.Name, Labels.SortKey(i.Name) select (d, i)];
        return Page();
    }

    /// <summary>
    /// Not seen anymore when another MAC address was last seen with the same address. As patient as the alert: two readings of its
    /// source may miss it. What a person entered, and what has no time, is never earlier.
    /// </summary>
    public static HashSet<Row> FindEarlier(IReadOnlyCollection<Row> rows, IReadOnlyDictionary<Guid, TimeSpan> intervals)
    {
        var seen = rows.Where(r => r.Interface.Mac is { } mac && !MacAddress.IsShared(mac) && r.Address.LastSeenAt is not null).ToLookup(r => r.Address.Ip);
        return [.. from same in seen from row in same
                   where row.Address.SourceId is { } source && row.Address.LastSeenAt + (2 * intervals.GetValueOrDefault(source)) + Fresh is var until
                       && same.Any(r => !r.Interface.Mac!.Equals(row.Interface.Mac) && r.Address.LastSeenAt > until)
                   select row];
    }

    /// <summary>One interface may be known twice, entered and discovered. Only different MAC addresses of different devices are a conflict.</summary>
    public static List<IPAddress> FindConflicts(IEnumerable<Row> rows) =>
        [.. rows.Where(r => r.Interface.Mac is { } mac && !MacAddress.IsShared(mac)).GroupBy(r => r.Address.Ip).Where(g => g.Select(r => r.Interface.Mac).Distinct().Count() > 1 && g.Select(r => r.Device.Id).Distinct().Count() > 1).Select(g => g.Key)];
}
