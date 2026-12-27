using System.Security.Claims;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

public enum NexusLock : long { Users = 7401, Inventory = 7402 }

public sealed class NexusDbContext(DbContextOptions<NexusDbContext> options) : IdentityUserContext<NexusUser, Guid>(options)
{
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<NetworkInterface> Interfaces => Set<NetworkInterface>();
    public DbSet<InterfaceAddress> Addresses => Set<InterfaceAddress>();
    public DbSet<Network> Networks => Set<Network>();
    public DbSet<Location> Locations => Set<Location>();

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
        builder.Entity<Device>(e =>
        {
            e.Property(d => d.Id).ValueGeneratedNever();
            e.ComplexProperty(d => d.Entered, f => f.Property(x => x.Kind).HasConversion<string>());
            e.ComplexProperty(d => d.Discovered, f => f.Property(x => x.Kind).HasConversion<string>());
            e.Property(d => d.Status).HasConversion<string>();
            e.HasOne<Device>().WithMany().HasForeignKey(d => d.ParentId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Location>().WithMany().HasForeignKey(d => d.LocationId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(d => d.Interfaces).WithOne().HasForeignKey(i => i.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<NetworkInterface>(e =>
        {
            e.Property(i => i.Id).ValueGeneratedNever();
            e.Property(i => i.Kind).HasConversion<string>();
            e.HasIndex(i => i.Mac);
            e.HasMany(i => i.Addresses).WithOne().HasForeignKey(a => a.InterfaceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<InterfaceAddress>(e =>
        {
            e.Property(a => a.Id).ValueGeneratedNever();
            e.Property(a => a.Assignment).HasConversion<string>();
            e.HasIndex(a => a.Ip);
        });
        builder.Entity<Network>(e =>
        {
            e.Property(n => n.Id).ValueGeneratedNever();
            e.HasIndex(n => n.Prefix); // EF can't use this type in a unique index. Writers hold NexusLock.Inventory and check
        });
        builder.Entity<Location>(e =>
        {
            e.Property(l => l.Id).ValueGeneratedNever();
            e.Property(l => l.Kind).HasConversion<string>();
            e.HasOne<Location>().WithMany().HasForeignKey(l => l.ParentId).OnDelete(DeleteBehavior.Restrict);
        });
    }

    /// <summary>Adds a line to the audit log, which is saved together with the change itself.</summary>
    public void Record(ClaimsPrincipal user, string action, string target, object? before, object? after) =>
        Audit.Add(AuditEntry.For(user.Identity!.Name!, action, target, before, after));

    /// <summary>Serialises changes that must see each other. Released when the transaction ends.</summary>
    public Task LockAsync(NexusLock which, CancellationToken ct) =>
        Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({(long)which})", ct);
}
