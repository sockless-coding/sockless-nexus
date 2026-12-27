using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Users;

[Authorize(Capabilities.ManageUsers)]
public sealed class ListUsersModel(NexusDbContext db) : PageModel
{
    public List<NexusUser> Users { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        Users = await db.Users.AsNoTracking().OrderBy(u => u.UserName).ToListAsync(ct);
    }
}
