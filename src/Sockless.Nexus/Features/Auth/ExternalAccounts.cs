using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Auth;

/// <summary>
/// Accounts that belong to an OpenID Connect provider. They are made on first sign-in and recognised
/// by a permanent identifier. They are never matched with a local account by name: whoever can choose a name elsewhere
/// could then take that account over.
/// </summary>
public sealed class ExternalAccounts(
    UserManager<NexusUser> users, SignInManager<NexusUser> signIn, NexusDbContext db, ILogger<ExternalAccounts> logger)
{
    /// <summary>Brings the account up to date with what its source says. Returns the account, or a problem for Describe.</summary>
    public async Task<(NexusUser? User, string? Problem)> UpdateAsync(string source, string label, string key, string name, Role? role, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Users, ct);
        if (!await db.Users.AnyAsync(ct))
            return (null, "failed"); // the first account is always a local Admin

        var user = await users.FindByLoginAsync(source, key);
        if (role is null)
        {
            logger.LogWarning("{Name} signed in through {Source}, but is in none of the groups for Sockless Nexus", name, label);
            if (user is not null)
            {
                Check(await users.UpdateSecurityStampAsync(user)); // ends sessions from before the group was taken away
                await transaction.CommitAsync(ct);
            }

            return (null, "no-role");
        }

        if (user is null)
        {
            if (name.Length is 0 or > 128)
                return (null, "no-name");
            if (await users.FindByNameAsync(name) is not null)
                return (null, "name-taken");

            user = new() { UserName = name, Role = role.Value };
            if (!(await users.CreateAsync(user)).Succeeded)
                return (null, "no-name"); // characters that usernames can't have
            Check(await users.AddLoginAsync(user, new(source, key, label)));
            db.Audit.Add(AuditEntry.For(name, "user.created", name, null, user.Snapshot()));
        }
        else if (!await signIn.CanSignInAsync(user))
        {
            return (null, "disabled");
        }
        else if (user.Role != role)
        {
            var before = user.Snapshot();
            user.Role = role.Value;
            Check(await users.UpdateSecurityStampAsync(user));
            db.Audit.Add(AuditEntry.For(user.UserName!, "user.updated", user.UserName!, before, user.Snapshot()));
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (user, null);
    }

    private static void Check(IdentityResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join(" ", result.Errors.Select(e => e.Description)));
    }

    public static string? Describe(string? problem, string label) => problem switch
    {
        null => null,
        "unreachable" => $"{label} can't be reached right now. Local accounts still work.",
        "no-role" => $"Your password at {label} is right, but you don't have access to Sockless Nexus. Ask an administrator to add you to a group.",
        "no-name" => $"{label} sent no username that can be used here. Ask an administrator to check the settings.",
        "name-taken" => "There is already another account with your username. Ask an administrator to rename it.",
        "disabled" => "Your account is turned off in Sockless Nexus.",
        _ => $"Signing in through {label} failed. Try again.",
    };
}
