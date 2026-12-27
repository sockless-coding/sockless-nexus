using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

public enum NexusLock : long { Users = 7401 }

public sealed class NexusDbContext(DbContextOptions<NexusDbContext> options) : IdentityUserContext<NexusUser, Guid>(options)
{
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<NexusUser>().Property(u => u.Role).HasConversion<string>();
        builder.Entity<AuditEntry>(e =>
        {
            e.Property(a => a.Before).HasColumnType("jsonb");
            e.Property(a => a.After).HasColumnType("jsonb");
            e.HasIndex(a => a.At);
        });
    }

    /// <summary>Serialises changes that must see each other. Released when the transaction ends.</summary>
    public Task LockAsync(NexusLock which, CancellationToken ct) =>
        Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({(long)which})", ct);
}
