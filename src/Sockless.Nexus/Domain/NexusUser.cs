using Microsoft.AspNetCore.Identity;

namespace Sockless.Nexus.Domain;

public sealed class NexusUser : IdentityUser<Guid>
{
    public Role Role { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Signs in through an OpenID Connect provider, which also decides the role. Has no password here.</summary>
    public bool IsExternal => PasswordHash is null;

    public object Snapshot() => new { UserName, Role = Role.ToString(), Enabled, TwoFactor = TwoFactorEnabled, External = IsExternal };
}
