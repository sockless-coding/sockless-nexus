using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Software;

[Authorize(Capabilities.RunCollections)]
public sealed class ListRulesModel(NexusDbContext db) : PageModel
{
    public List<UpdateRule> Rules { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct) => Rules = await db.UpdateRules.AsNoTracking().OrderBy(r => r.Name).ToListAsync(ct);
}
