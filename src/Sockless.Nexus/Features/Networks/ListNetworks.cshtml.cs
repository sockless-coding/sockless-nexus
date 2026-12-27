using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Networks;

[Authorize(Capabilities.View)]
public sealed class ListNetworksModel(NexusDbContext db) : PageModel
{
    public List<(Network Network, int Used)> Rows { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var used = await db.Addresses.Select(a => a.Ip).Distinct().ToListAsync(ct);
        Rows = [.. (await db.Networks.AsNoTracking().ToListAsync(ct)).OrderBy(n => n.VlanId ?? 0).ThenBy(n => Network.SortKey(n.Prefix.BaseAddress))
            .Select(n => (n, used.Count(ip => n.Prefix.Contains(ip))))];
    }
}
