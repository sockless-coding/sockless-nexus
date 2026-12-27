using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Networks;

/// <summary>Who uses which address in a network, which are free, and which are used twice.</summary>
[Authorize(Capabilities.View)]
public sealed class GetNetworkModel(NexusDbContext db) : PageModel
{
    public sealed record Row(InterfaceAddress Address, NetworkInterface Interface, Device Device);

    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    public Network Network { get; private set; } = null!;
    public List<Row> Rows { get; private set; } = [];
    public List<IPAddress> Conflicts { get; private set; } = [];

    /// <summary>Only counted for IPv4 networks up to /16. Null for others.</summary>
    public int? Free { get; private set; }
    public IPAddress? NextFree { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await db.Networks.AsNoTracking().FirstOrDefaultAsync(n => n.Id == Id, ct) is not { } network)
            return NotFound();
        Network = network;
        var devices = await db.Devices.AsNoTracking().Where(d => d.Status != DeviceStatus.Retired).Include(d => d.Interfaces).ThenInclude(i => i.Addresses).AsSplitQuery().ToListAsync(ct);
        Rows = [.. from d in devices from i in d.Interfaces from a in i.Addresses where network.Prefix.Contains(a.Ip) orderby Network.SortKey(a.Ip), d.Name select new Row(a, i, d)];
        Conflicts = FindConflicts(Rows);

        if (network.Prefix.BaseAddress.AddressFamily == AddressFamily.InterNetwork && network.Prefix.PrefixLength is >= 16 and <= 30)
        {
            HashSet<IPAddress> used = [.. Rows.Select(r => r.Address.Ip)];
            if (network.Gateway is not null)
                used.Add(network.Gateway);
            var free = Hosts(network.Prefix).Where(ip => !used.Contains(ip)).ToList();
            (Free, NextFree) = (free.Count, free.FirstOrDefault());
        }
        return Page();
    }

    /// <summary>One interface may be known twice, entered and discovered. Only different MAC addresses are a conflict.</summary>
    public static List<IPAddress> FindConflicts(IEnumerable<Row> rows) =>
        [.. rows.Where(r => r.Interface.Mac is { } mac && !MacAddress.IsShared(mac)).GroupBy(r => r.Address.Ip).Where(g => g.Select(r => r.Interface.Mac).Distinct().Count() > 1).Select(g => g.Key)];

    public static IEnumerable<IPAddress> Hosts(IPNetwork prefix)
    {
        var start = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(prefix.BaseAddress.GetAddressBytes());
        var count = 1u << 32 - prefix.PrefixLength;
        for (var i = 1u; i < count - 1; i++) // without the network's own address and the broadcast address
        {
            var bytes = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, start + i);
            yield return new IPAddress(bytes);
        }
    }
}
