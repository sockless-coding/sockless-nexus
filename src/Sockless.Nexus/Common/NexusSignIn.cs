using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

/// <summary>Puts the stored role in the cookie.</summary>
public sealed class NexusClaimsFactory(UserManager<NexusUser> users, IOptions<IdentityOptions> options)
    : UserClaimsPrincipalFactory<NexusUser>(users, options)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(NexusUser user)
    {
        var identity = await base.GenerateClaimsAsync(user);
        identity.AddClaim(new Claim(Options.ClaimsIdentity.RoleClaimType, user.Role.ToString()));
        return identity;
    }
}

public sealed class EnabledUsersOnly : IUserConfirmation<NexusUser>
{
    public Task<bool> IsConfirmedAsync(UserManager<NexusUser> manager, NexusUser user) => Task.FromResult(user.Enabled);
}
