using System.Buffers.Text;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Auth;

/// <summary>
/// The passkeys of the signed-in user: the fingerprint, face or PIN of a device, in place of the password and the code. Adding and
/// removing one asks for the password, every time, so someone at an unlocked computer can't do it.
/// </summary>
/// <remarks>Not for external users: their provider decides at every sign-in whether they may come in, and a passkey would pass it by.</remarks>
[Authorize(Capabilities.View)]
public sealed class PasskeysModel(UserManager<NexusUser> users, SignInManager<NexusUser> signIn, NexusDbContext db, PasswordCheck passwords) : PageModel
{
    public const int Most = 10;

    public sealed record Passkey(string Id, string Name, DateTimeOffset AddedAt);

    public IReadOnlyList<Passkey> Passkeys { get; private set; } = [];

    /// <summary>What the browser needs to make a passkey. Set right after the password was checked.</summary>
    public string? CreationOptions { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (await users.GetUserAsync(User) is not { } user)
            return Challenge();
        return user.IsExternal ? Redirect("/account/password") : await ShowAsync(user);
    }

    public async Task<IActionResult> OnPostStartAsync(string? password, CancellationToken ct) => await WithPasswordAsync(password, "Add a passkey", isDanger: false, async user =>
    {
        if ((await users.GetPasskeysAsync(user)).Count >= Most)
        {
            ModelState.AddModelError("", $"You have {Most} passkeys already. Remove one first.");
            return await ShowAsync(user);
        }

        // The question is also kept in an encrypted cookie for a few minutes. Only who has that can finish, so the password isn't asked again.
        CreationOptions = await signIn.MakePasskeyCreationOptionsAsync(new() { Id = user.Id.ToString(), Name = user.UserName!, DisplayName = user.UserName! });
        Response.Headers.CacheControl = "no-store";
        return await ShowAsync(user);
    });

    public async Task<IActionResult> OnPostAddAsync(string? credential, [StringLength(50)] string? name, CancellationToken ct)
    {
        if (await users.GetUserAsync(User) is not { } user)
            return Challenge();
        if (user.IsExternal)
            return Redirect("/account/password");

        if (!ModelState.IsValid || await MadeAsync(user, credential) is not { } passkey)
        {
            ModelState.AddModelError("", "The passkey was not added. Start again.");
            return await ShowAsync(user);
        }

        passkey.Name = string.IsNullOrWhiteSpace(name) ? "Passkey" : name.Trim();
        if (!(await users.AddOrUpdatePasskeyAsync(user, passkey)).Succeeded)
        {
            ModelState.AddModelError("", "The passkey was not added. Start again.");
            return await ShowAsync(user);
        }

        await AuditAsync(user, "user.passkey-added", null, new { passkey.Name }, ct);
        this.Notify($"The passkey {passkey.Name} was added. You can sign in with it from now on.");
        return Redirect("/account/passkeys");
    }

    public async Task<IActionResult> OnPostRemoveAsync(string? password, string id, CancellationToken ct) => await WithPasswordAsync(password, "Remove this passkey", isDanger: true, async user =>
    {
        if (!Base64Url.IsValid(id) || await users.GetPasskeyAsync(user, Base64Url.DecodeFromChars(id)) is not { } passkey)
            return NotFound();
        await users.RemovePasskeyAsync(user, passkey.CredentialId);
        await AuditAsync(user, "user.passkey-removed", new { passkey.Name }, null, ct);
        this.Notify($"The passkey {passkey.Name} was removed. You can also delete it on your device.");
        return Redirect("/account/passkeys");
    });

    private async Task<UserPasskeyInfo?> MadeAsync(NexusUser user, string? credential)
    {
        if (string.IsNullOrEmpty(credential))
            return null;
        try
        {
            var answer = await signIn.PerformPasskeyAttestationAsync(credential);
            return answer.Succeeded && answer.UserEntity.Id == user.Id.ToString() ? answer.Passkey : null;
        }
        catch (InvalidOperationException)
        {
            return null; // nobody asked for one in this browser, or too long ago
        }
    }

    private async Task<IActionResult> WithPasswordAsync(string? password, string what, bool isDanger, Func<NexusUser, Task<IActionResult>> action)
    {
        if (await users.GetUserAsync(User) is not { } user)
            return Challenge();
        if (user.IsExternal)
            return Redirect("/account/password");
        return await passwords.IsConfirmedAsync(this, password, what, isDanger, always: true) ? await action(user) : await ShowAsync(user);
    }

    private async Task<PageResult> ShowAsync(NexusUser user)
    {
        Passkeys = [.. (await users.GetPasskeysAsync(user)).OrderBy(p => p.CreatedAt).Select(p => new Passkey(Base64Url.EncodeToString(p.CredentialId), p.Name ?? "Passkey", p.CreatedAt))];
        return Page();
    }

    private async Task AuditAsync(NexusUser user, string action, object? before, object? after, CancellationToken ct)
    {
        db.Audit.Add(AuditEntry.For(user.UserName!, action, user.UserName!, before, after));
        await db.SaveChangesAsync(ct);
    }
}
