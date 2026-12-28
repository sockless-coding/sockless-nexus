using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

public static class PageExtensions
{
    public static void Notify(this PageModel page, string message) => page.TempData["Notice"] = message;

    /// <summary>Null when it is right. Counts like a failed sign-in, so no page can be used to guess it.</summary>
    public static async Task<string?> WrongPasswordAsync(this PageModel page, SignInManager<NexusUser> signIn, string? password)
    {
        if (await signIn.UserManager.GetUserAsync(page.User) is not { } user)
            return "Sign in again.";
        var result = await signIn.CheckPasswordSignInAsync(user, password ?? "", lockoutOnFailure: true);
        return result.Succeeded ? null : result.IsLockedOut ? "Too many wrong passwords. Try again in 15 minutes." : "The password is wrong.";
    }

    public static bool HasError(this ModelStateDictionary state, string key) =>
        state.TryGetValue(key, out var entry) && entry.Errors.Count > 0;
}
