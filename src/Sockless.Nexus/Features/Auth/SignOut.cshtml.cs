using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Auth;

[Authorize]
public sealed class SignOutModel(SignInManager<NexusUser> signIn, PasswordCheck passwords) : PageModel
{
    public IActionResult OnGet() => Redirect("/overview");

    public async Task<IActionResult> OnPostAsync()
    {
        await signIn.SignOutAsync();
        passwords.Forget(HttpContext);
        return Redirect("/sign-in");
    }
}
