using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Net.Codecrete.QrCodeGenerator;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Auth;

/// <summary>
/// Turns two-factor sign-in on and off for the signed-in user. Every step that changes something asks for the password,
/// every time, so someone at an unlocked computer can't do it.
/// </summary>
[Authorize(Capabilities.View)]
public sealed class TwoFactorModel(UserManager<NexusUser> users, SignInManager<NexusUser> signIn, NexusDbContext db, PasswordCheck passwords) : PageModel
{
    private const string Issuer = "Sockless Nexus";
    private const int CodeCount = 10;

    public bool IsOn { get; private set; }
    public int CodesLeft { get; private set; }

    /// <summary>Set while the app has been given a key but no code has been entered yet.</summary>
    public string? PendingKey { get; private set; }
    public string QrPath { get; private set; } = "";
    public int QrSize { get; private set; }

    /// <summary>Shown once, right after they are made. Only hashes are stored.</summary>
    public IReadOnlyList<string> NewCodes { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync()
    {
        if (await users.GetUserAsync(User) is not { } user)
            return Challenge();
        return user.IsExternal ? Redirect("/account/password") : await ShowAsync(user);
    }

    public async Task<IActionResult> OnPostStartAsync(string? password) => await WithPasswordAsync(password, "Set up two-factor sign-in", isDanger: false, async user =>
    {
        if (!user.TwoFactorEnabled)
        {
            await users.ResetAuthenticatorKeyAsync(user);
            await signIn.RefreshSignInAsync(user);
        }

        return Redirect("/account/two-factor");
    });

    public async Task<IActionResult> OnPostConfirmAsync(string? code, CancellationToken ct)
    {
        if (await users.GetUserAsync(User) is not { } user)
            return Challenge();
        if (user.TwoFactorEnabled || await users.GetAuthenticatorKeyAsync(user) is null)
            return Redirect("/account/two-factor");

        var digits = string.Concat((code ?? "").Where(char.IsAsciiDigit));
        if (!await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, digits))
        {
            ModelState.AddModelError("", "The code is wrong. Check that the clocks of your phone and this server are right, and try the next code.");
            return await ShowAsync(user);
        }

        await users.SetTwoFactorEnabledAsync(user, true);
        return await ShowNewCodesAsync(user, "user.two-factor-on", ct);
    }

    public async Task<IActionResult> OnPostCodesAsync(string? password, CancellationToken ct) => await WithPasswordAsync(password, "Make new recovery codes", isDanger: false, async user =>
        user.TwoFactorEnabled ? await ShowNewCodesAsync(user, "user.recovery-codes-replaced", ct) : Redirect("/account/two-factor"));

    public async Task<IActionResult> OnPostOffAsync(string? password, CancellationToken ct) => await WithPasswordAsync(password, "Turn off two-factor sign-in", isDanger: true, async user =>
    {
        await users.TurnOffTwoFactorAsync(user);
        await AuditAsync(user, "user.two-factor-off", ct);
        await signIn.RefreshSignInAsync(user);
        this.Notify("Two-factor sign-in is off.");
        return Redirect("/account/two-factor");
    });

    private async Task<IActionResult> WithPasswordAsync(string? password, string what, bool isDanger, Func<NexusUser, Task<IActionResult>> action)
    {
        if (await users.GetUserAsync(User) is not { } user)
            return Challenge();
        if (user.IsExternal)
            return Redirect("/account/password");
        return await passwords.IsConfirmedAsync(this, password, what, isDanger, always: true) ? await action(user) : await ShowAsync(user);
    }

    private async Task<IActionResult> ShowNewCodesAsync(NexusUser user, string action, CancellationToken ct)
    {
        NewCodes = [.. await users.GenerateNewTwoFactorRecoveryCodesAsync(user, CodeCount) ?? []];
        await AuditAsync(user, action, ct);
        await signIn.RefreshSignInAsync(user);
        Response.Headers.CacheControl = "no-store";
        return await ShowAsync(user);
    }

    private async Task<PageResult> ShowAsync(NexusUser user)
    {
        IsOn = user.TwoFactorEnabled;
        CodesLeft = IsOn ? await users.CountRecoveryCodesAsync(user) : 0;
        if (!IsOn && await users.GetAuthenticatorKeyAsync(user) is { } key)
        {
            PendingKey = string.Join(' ', key.Chunk(4).Select(part => new string(part)));
            var label = Uri.EscapeDataString($"{Issuer}:{user.UserName}");
            var qr = QrCode.EncodeText($"otpauth://totp/{label}?secret={key}&issuer={Uri.EscapeDataString(Issuer)}&digits=6", QrCode.Ecc.Medium);
            (QrPath, QrSize) = (qr.ToGraphicsPath(4), qr.Size + 8); // a margin of 4 is part of the standard
            Response.Headers.CacheControl = "no-store";
        }

        return Page();
    }

    private async Task AuditAsync(NexusUser user, string action, CancellationToken ct)
    {
        db.Audit.Add(AuditEntry.For(user.UserName!, action, user.UserName!, null, null));
        await db.SaveChangesAsync(ct);
    }
}
