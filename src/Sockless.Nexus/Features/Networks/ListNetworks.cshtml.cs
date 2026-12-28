using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Networks;

[Authorize(Capabilities.View)]
public sealed class ListNetworksModel(NexusDbContext db) : PageModel
{
    /// <param name="Plan">Null when the network has no range, or one that is too large to count.</param>
    /// <param name="Source">Null when a person entered it.</param>
    public sealed record Row(Network Network, int Used, AddressPlan? Plan, string? Source);

    public List<Row> Rows { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var used = await (from d in db.Devices where d.Status != DeviceStatus.Retired from i in d.Interfaces from a in i.Addresses select a.Ip).Distinct().ToListAsync(ct);
        var ranges = (await db.Ranges.AsNoTracking().ToListAsync(ct)).ToLookup(r => r.NetworkId);
        var sources = await db.Sources.ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        Rows = [.. (await db.Networks.AsNoTracking().ToListAsync(ct)).OrderBy(n => n.VlanId ?? 0).ThenBy(n => n.Prefix is { } p ? Network.SortKey(p.BaseAddress) : 0)
            .Select(n => new Row(n, used.Count(n.Contains), AddressPlan.Of(n, ranges[n.Id], used), n.SourceId is { } id ? sources.GetValueOrDefault(id, "a deleted source") : null))];
    }
}
