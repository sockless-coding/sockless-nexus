using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Api;

/// <summary>Tokens with which other programs read the inventory.</summary>
[Authorize(Capabilities.ManageUsers)]
public sealed class ManageProgramsModel(NexusDbContext db) : PageModel
{
    public List<ApiToken> Tokens { get; private set; } = [];

    /// <summary>Shown once, right after it was made.</summary>
    public string? Created { get; private set; }

    public async Task OnGetAsync(CancellationToken ct) => Tokens = await db.ApiTokens.AsNoTracking().OrderBy(t => t.Name).ToListAsync(ct);

    public async Task<IActionResult> OnPostAsync(string? name, CancellationToken ct)
    {
        if (name.OrNull() is not { Length: <= 100 } given)
        {
            ModelState.AddModelError("", "Enter the name of the program, up to 100 characters.");
        }
        else
        {
            Created = AgentSecret.Create();
            db.ApiTokens.Add(new() { Name = given, Hash = AgentSecret.Hash(Created) });
            db.Record(User, "program.added", given, null, null);
            await db.SaveChangesAsync(ct);
            Response.Headers.CacheControl = "no-store";
        }
        await OnGetAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync(Guid id, CancellationToken ct)
    {
        if (await db.ApiTokens.FirstOrDefaultAsync(t => t.Id == id, ct) is not { } token)
            return NotFound();
        db.ApiTokens.Remove(token);
        db.Record(User, "program.removed", token.Name, null, null);
        await db.SaveChangesAsync(ct);
        this.Notify($"{token.Name} can't read the inventory any more.");
        return Redirect("/users/programs");
    }
}
