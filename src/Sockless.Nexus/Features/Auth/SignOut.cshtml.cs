using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Auth;

[Authorize]
public sealed class SignOutModel(SignInManager<NexusUser> signIn) : PageModel
{
    public IActionResult OnGet() => Redirect("/overview");

    public async Task<IActionResult> OnPostAsync()
    {
        await signIn.SignOutAsync();
        return Redirect("/sign-in");
    }
}
