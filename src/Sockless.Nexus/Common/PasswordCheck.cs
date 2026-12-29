using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

/// <summary>What the dialog in the layout asks for. It posts to the handler that wanted the password.</summary>
public sealed record PasswordPrompt(string Action, bool IsDanger, string? Why, bool Always, string? Error)
{
    public const string Key = "PasswordPrompt";
}

/// <summary>
/// Asks for the password again before something that can do harm, unless it was entered a short while ago in this browser.
/// That moment is in an encrypted cookie of its own: the session cookie is renewed on every request, so an answer that
/// was already on its way could overwrite it.
/// </summary>
public sealed class PasswordCheck(SignInManager<NexusUser> signIn, IDataProtectionProvider protection, TimeProvider time, IHostEnvironment environment)
{
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(30);
    private const string CookieName = "sockless-nexus-confirmed";

    private readonly IDataProtector _protector = protection.CreateProtector("password-confirmed");

    /// <summary>When false, return the page: it then shows the dialog. A password that is sent along is always checked.</summary>
    /// <param name="page">The page whose handler asks. Load it first.</param>
    /// <param name="password">From the form. Null when the dialog was not shown yet.</param>
    /// <param name="action">Names what will happen, and to what. It becomes the text of the button.</param>
    /// <param name="isDanger">Whether the button warns.</param>
    /// <param name="why">Shown above the password.</param>
    /// <param name="always">Ask every time, for what protects the account itself.</param>
    public async Task<bool> IsConfirmedAsync(PageModel page, string? password, string action, bool isDanger = false, string? why = null, bool always = false)
    {
        string? error = null;
        if (await signIn.UserManager.GetUserAsync(page.User) is not { } user)
            error = "Sign in again.";
        else if (password is null)
        {
            if (!always && WasEnteredRecently(page.HttpContext, user))
                return true;
        }
        else
        {
            // Counts like a failed sign-in, so no page can be used to guess it.
            var result = await signIn.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
            if (result.Succeeded)
            {
                Remember(page.HttpContext, user);
                return true;
            }
            error = result.IsLockedOut ? "Too many wrong passwords. Try again in 15 minutes." : "The password is wrong.";
        }

        page.ViewData[PasswordPrompt.Key] = new PasswordPrompt(action, isDanger, why, always, error);
        return false;
    }

    /// <summary>Call this only right after the password of this user was checked. It ends early when the security stamp changes.</summary>
    public void Remember(HttpContext http, NexusUser user)
    {
        var until = (time.GetUtcNow() + Grace).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        http.Response.Cookies.Append(CookieName, _protector.Protect($"{until}|{Owner(user)}"), Options(http, Grace));
    }

    public void Forget(HttpContext http) => http.Response.Cookies.Delete(CookieName, Options(http, null));

    private bool WasEnteredRecently(HttpContext http, NexusUser user)
    {
        if (http.Request.Cookies[CookieName] is not { } cookie)
            return false;
        try
        {
            return _protector.Unprotect(cookie).Split('|', 2) is [var until, var owner] && owner == Owner(user)
                && time.GetUtcNow().ToUnixTimeSeconds() < long.Parse(until, CultureInfo.InvariantCulture);
        }
        catch (CryptographicException)
        {
            return false; // made up, or the Data Protection keys were lost
        }
    }

    private static string Owner(NexusUser user) => $"{user.Id}|{user.SecurityStamp}";

    private CookieOptions Options(HttpContext http, TimeSpan? maxAge) => new()
    {
        HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = http.Request.IsHttps || !environment.IsDevelopment(), MaxAge = maxAge,
    };
}
