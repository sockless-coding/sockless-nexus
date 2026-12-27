using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Changes;

/// <summary>A preview, or what became of it. Everyone may look; the handlers that change something check for more.</summary>
[Authorize(Capabilities.View)]
public sealed class ShowChangeModel(NexusDbContext db, DeviceChanger changer, UserManager<NexusUser> users, SignInManager<NexusUser> signIn) : PageModel
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    public Change Change { get; private set; } = null!;
    public string? Safety { get; private set; }
    public bool MayConfirm => Change.Outcome == ChangeOutcome.Proposed && Change.By == User.Identity!.Name && User.Can(Capabilities.ChangeDevices);

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostConfirmAsync(string? password, CancellationToken ct)
    {
        if (!User.Can(Capabilities.ChangeDevices))
            return Forbid();
        if (!await LoadAsync(ct))
            return NotFound();
        if (Change.Request.IsRisky && await WrongPasswordAsync(password) is { } wrong)
            return Problem(wrong);
        try
        {
            var finished = await changer.ConfirmAsync(User, Id, ct);
            await Task.WhenAny(finished, Task.Delay(Wait, ct)); // most are done by then, and the page follows the others
            return Redirect($"/changes/{Id}");
        }
        catch (SourceException e)
        {
            return Problem(e.Message);
        }
    }

    /// <summary>The same change again, with a new look at the device.</summary>
    public Task<IActionResult> OnPostAgainAsync(CancellationToken ct) => ProposeAsync(change => change.Outcome is ChangeOutcome.Failed or ChangeOutcome.Undone || (change.Outcome == ChangeOutcome.Unknown && change.Request.IsAction) ? change.Request : null, isUndo: false, ct);
    public Task<IActionResult> OnPostUndoAsync(CancellationToken ct) => ProposeAsync(change => change.Outcome == ChangeOutcome.Applied ? change.Undo : null, isUndo: true, ct);

    private async Task<IActionResult> ProposeAsync(Func<Change, ChangeRequest?> choose, bool isUndo, CancellationToken ct)
    {
        if (!User.Can(Capabilities.ChangeDevices))
            return Forbid();
        if (!await LoadAsync(ct) || choose(Change) is not { } request || Change is not { SourceId: { } source, DeviceId: { } device })
            return NotFound();
        try
        {
            return Redirect($"/changes/{(await changer.ProposeAsync(User, source, device, request, isUndo ? Id : Change.UndoOf, ct)).Id}");
        }
        catch (SourceException e)
        {
            return Problem(e.Message);
        }
    }

    private PageResult Problem(string message)
    {
        ModelState.AddModelError("", message);
        return Page();
    }

    /// <summary>Counts like a failed sign-in, so this page can't be used to guess the password.</summary>
    private async Task<string?> WrongPasswordAsync(string? password)
    {
        if (await users.GetUserAsync(User) is not { } user)
            return "Sign in again.";
        var result = await signIn.CheckPasswordSignInAsync(user, password ?? "", lockoutOnFailure: true);
        return result.Succeeded ? null : result.IsLockedOut ? "Too many wrong passwords. Try again in 15 minutes." : "The password is wrong.";
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.Changes.AsNoTracking().FirstOrDefaultAsync(c => c.Id == Id, ct) is not { } change)
            return false;
        Change = change;
        Safety = await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == change.SourceId, ct) is { } source ? changer.For(source.Kind)?.Safety : null;
        return true;
    }
}
