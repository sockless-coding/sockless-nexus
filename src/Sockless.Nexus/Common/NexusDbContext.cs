using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

public enum NexusLock : long { Users = 7401, Inventory = 7402, Changes = 7403 }

public sealed class NexusDbContext(DbContextOptions<NexusDbContext> options) : IdentityUserContext<NexusUser, Guid>(options)
{
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<ZigbeeMesh> ZigbeeMeshes => Set<ZigbeeMesh>();
    public DbSet<NetworkInterface> Interfaces => Set<NetworkInterface>();
    public DbSet<InterfaceAddress> Addresses => Set<InterfaceAddress>();
    public DbSet<Network> Networks => Set<Network>();
    public DbSet<AddressRange> Ranges => Set<AddressRange>();
    public DbSet<Location> Locations => Set<Location>();
    public DbSet<Source> Sources => Set<Source>();
    public DbSet<Agent> Agents => Set<Agent>();
    public DbSet<AgentAbsence> AgentAbsences => Set<AgentAbsence>();
    public DbSet<AgentInvitation> Invitations => Set<AgentInvitation>();
    public DbSet<SourceRecord> Records => Set<SourceRecord>();
    public DbSet<Site> Sites => Set<Site>();
    public DbSet<ContainerHost> ContainerHosts => Set<ContainerHost>();
    public DbSet<CollectionRun> Runs => Set<CollectionRun>();
    public DbSet<ConfigBackup> ConfigBackups => Set<ConfigBackup>();
    public DbSet<Link> Links => Set<Link>();
    public DbSet<SwitchLink> SwitchLinks => Set<SwitchLink>();
    public DbSet<BatteryRule> BatteryRules => Set<BatteryRule>();
    public DbSet<Protection> Protections => Set<Protection>();
    public DbSet<Rack> Racks => Set<Rack>();
    public DbSet<Cable> Cables => Set<Cable>();
    public DbSet<FloorMap> FloorMaps => Set<FloorMap>();
    public DbSet<FloorImage> FloorImages => Set<FloorImage>();
    public DbSet<MapPin> Pins => Set<MapPin>();
    public DbSet<MapRoom> MapRooms => Set<MapRoom>();
    public DbSet<Change> Changes => Set<Change>();
    public DbSet<HistoryEvent> Events => Set<HistoryEvent>();
    public DbSet<Alert> Alerts => Set<Alert>();
    public DbSet<AlertSettings> AlertSettings => Set<AlertSettings>();
    public DbSet<Report> Reports => Set<Report>();
    public DbSet<ReportSchedule> ReportSchedules => Set<ReportSchedule>();
    public DbSet<ModelServer> ModelServers => Set<ModelServer>();
    public DbSet<Question> Questions => Set<Question>();
    public DbSet<ApiToken> ApiTokens => Set<ApiToken>();
    public DbSet<Distinction> Distinctions => Set<Distinction>();

    public DbSet<MachineSoftware> Machines => Set<MachineSoftware>();
    public DbSet<SoftwareItem> Software => Set<SoftwareItem>();
    public DbSet<SoftwareJob> SoftwareJobs => Set<SoftwareJob>();
    public DbSet<SoftwareLog> SoftwareLogs => Set<SoftwareLog>();
    public DbSet<DeviceType> DeviceTypes => Set<DeviceType>();
    public DbSet<UpdateRule> UpdateRules => Set<UpdateRule>();
    public DbSet<VulnerabilityFeed> VulnerabilityFeeds => Set<VulnerabilityFeed>();
    public DbSet<KnownVulnerability> KnownVulnerabilities => Set<KnownVulnerability>();
    public DbSet<SystemRelease> SystemReleases => Set<SystemRelease>();
    public DbSet<Finding> Findings => Set<Finding>();
    public DbSet<Rating> Ratings => Set<Rating>();
    public DbSet<Advisory> Advisories => Set<Advisory>();
    public DbSet<ImageScan> ImageScans => Set<ImageScan>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<NexusUser>().Property(u => u.Role).HasConversion<string>();
        // The Identity schema with passkeys also shortens these. They stay as long as they were: the key of an external account is the
        // address of its provider and its id there.
        builder.Entity<NexusUser>().Property(u => u.PhoneNumber).Metadata.SetMaxLength(null);
        builder.Entity<IdentityUserLogin<Guid>>().Property(l => l.LoginProvider).Metadata.SetMaxLength(null);
        builder.Entity<IdentityUserLogin<Guid>>().Property(l => l.ProviderKey).Metadata.SetMaxLength(null);
        builder.Entity<IdentityUserToken<Guid>>().Property(t => t.LoginProvider).Metadata.SetMaxLength(null);
        builder.Entity<IdentityUserToken<Guid>>().Property(t => t.Name).Metadata.SetMaxLength(null);
        builder.Entity<AuditEntry>(e =>
        {
            e.Property(a => a.Before).HasColumnType("jsonb");
            e.Property(a => a.After).HasColumnType("jsonb");
            e.HasIndex(a => a.At);
        });
        builder.Entity<DeviceType>().Property(t => t.Id).ValueGeneratedNever();
        builder.Entity<Device>(e =>
        {
            e.HasOne(d => d.Type).WithMany().HasForeignKey(d => d.TypeId).OnDelete(DeleteBehavior.Restrict);
            e.Navigation(d => d.Type).AutoInclude();
            e.Property(d => d.Id).ValueGeneratedNever();
            e.ComplexProperty(d => d.Entered, f => f.Property(x => x.Kind).HasConversion<string>());
            e.ComplexProperty(d => d.Discovered, f => f.Property(x => x.Kind).HasConversion<string>());
            e.Property(d => d.Status).HasConversion<string>();
            e.HasOne<Device>().WithMany().HasForeignKey(d => d.ParentId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Device>().WithMany().HasForeignKey(d => d.DiscoveredParentId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Location>().WithMany().HasForeignKey(d => d.LocationId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(d => d.Interfaces).WithOne().HasForeignKey(i => i.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<NetworkInterface>(e =>
        {
            e.Property(i => i.Id).ValueGeneratedNever();
            e.Property(i => i.Kind).HasConversion<string>();
            e.Property(i => i.Poe).HasConversion<string>();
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
        builder.Entity<AddressRange>(e =>
        {
            e.Property(r => r.Id).ValueGeneratedNever();
            e.Property(r => r.Kind).HasConversion<string>();
            e.Ignore(r => r.Text);
            e.HasOne<Network>().WithMany().HasForeignKey(r => r.NetworkId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Source>().WithMany().HasForeignKey(r => r.SourceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<Source>(e =>
        {
            e.Property(s => s.Id).ValueGeneratedNever();
            e.Property(s => s.Kind).HasConversion<string>();
        });
        builder.Entity<Agent>(e =>
        {
            e.HasKey(a => a.SourceId);
            e.HasIndex(a => a.CredentialHash).IsUnique();
            e.Property(a => a.WhenSilent).HasConversion<string>().HasDefaultValue(SilenceRule.Learned);
            e.Property(a => a.AutoUpdate).HasDefaultValue(true).HasSentinel(true);
            e.HasOne<Source>().WithOne().HasForeignKey<Agent>(a => a.SourceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<AgentAbsence>(e =>
        {
            e.HasKey(a => new { a.SourceId, a.From });
            e.HasOne<Source>().WithMany().HasForeignKey(a => a.SourceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<AgentInvitation>(e => e.HasKey(i => i.TokenHash));
        builder.Entity<SourceRecord>(e =>
        {
            e.Property(r => r.Id).ValueGeneratedNever();
            e.HasIndex(r => new { r.SourceId, r.Key }).IsUnique();
            Facts(e.Property(r => r.Facts));
            e.HasOne<Source>().WithMany().HasForeignKey(r => r.SourceId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Device>().WithMany().HasForeignKey(r => r.DeviceId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<ZigbeeMesh>(e =>
        {
            e.HasKey(m => m.SourceId);
            e.Property(m => m.SourceId).ValueGeneratedNever();
            Facts(e.Property(m => m.Facts));
            e.HasOne<Source>().WithOne().HasForeignKey<ZigbeeMesh>(m => m.SourceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<Site>(e =>
        {
            e.Property(s => s.Id).ValueGeneratedNever();
            e.HasIndex(s => new { s.SourceId, s.Key }).IsUnique();
            Facts(e.Property(s => s.Facts));
            e.HasOne<Source>().WithMany().HasForeignKey(s => s.SourceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ContainerHost>(e =>
        {
            e.Property(h => h.Id).ValueGeneratedNever();
            e.HasIndex(h => new { h.SourceId, h.Key }).IsUnique();
            Facts(e.Property(h => h.Facts));
            e.HasOne<Source>().WithMany().HasForeignKey(h => h.SourceId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Device>().WithMany().HasForeignKey(h => h.DeviceId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<CollectionRun>(e =>
        {
            e.Property(r => r.Id).ValueGeneratedNever();
            e.Property(r => r.Outcome).HasConversion<string>();
            e.HasIndex(r => new { r.SourceId, r.StartedAt });
            e.HasOne<Source>().WithMany().HasForeignKey(r => r.SourceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ConfigBackup>(e =>
        {
            e.Property(b => b.Id).ValueGeneratedNever();
            e.Property(b => b.Format).HasConversion<string>();
            e.HasIndex(b => new { b.SourceId, b.TakenAt });
            e.HasOne<Source>().WithMany().HasForeignKey(b => b.SourceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<Distinction>(e =>
        {
            e.HasKey(d => new { d.FirstId, d.SecondId });
            e.HasOne<Device>().WithMany().HasForeignKey(d => d.FirstId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Device>().WithMany().HasForeignKey(d => d.SecondId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<Link>(e =>
        {
            e.Property(l => l.Id).ValueGeneratedNever();
            e.HasIndex(l => l.DeviceId).IsUnique();
            e.HasOne<Device>().WithMany().HasForeignKey(l => l.DeviceId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Device>().WithMany().HasForeignKey(l => l.UplinkId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<NetworkInterface>().WithMany().HasForeignKey(l => l.InterfaceId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<NetworkInterface>().WithMany().HasForeignKey(l => l.UplinkInterfaceId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<SwitchLink>(e =>
        {
            e.Property(l => l.Id).ValueGeneratedNever();
            e.HasIndex(l => new { l.SourceId, l.Entity }).IsUnique();
            e.HasOne<Device>().WithMany().HasForeignKey(l => l.DeviceId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Source>().WithMany().HasForeignKey(l => l.SourceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<Protection>(e =>
        {
            e.Property(p => p.Id).ValueGeneratedNever();
            e.HasOne<Device>().WithMany().HasForeignKey(p => p.DeviceId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<NetworkInterface>().WithMany().HasForeignKey(p => p.InterfaceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<Rack>(e =>
        {
            e.Property(r => r.Id).ValueGeneratedNever();
            e.HasOne<Location>().WithMany().HasForeignKey(r => r.LocationId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(r => r.Items).WithOne().HasForeignKey(i => i.RackId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<RackItem>(e =>
        {
            e.Property(i => i.Id).ValueGeneratedNever();
            e.Property(i => i.Face).HasConversion<string>();
            e.HasIndex(i => i.DeviceId).IsUnique();
            e.HasOne<Device>().WithMany().HasForeignKey(i => i.DeviceId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<RackItem>().WithMany().HasForeignKey(i => i.StandsOnId).OnDelete(DeleteBehavior.SetNull);
            e.Property(i => i.HeightMm).HasPrecision(6, 1);
            e.Ignore(i => i.Place);
        });
        builder.Entity<Cable>(e =>
        {
            e.Property(c => c.Id).ValueGeneratedNever();
            e.Property(c => c.Kind).HasConversion<string>();
            e.HasOne<Device>().WithMany().HasForeignKey(c => c.FromId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Device>().WithMany().HasForeignKey(c => c.ToId).OnDelete(DeleteBehavior.Cascade);
            // A source may drop a port. The cable is still there.
            e.HasOne<NetworkInterface>().WithMany().HasForeignKey(c => c.FromInterfaceId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<NetworkInterface>().WithMany().HasForeignKey(c => c.ToInterfaceId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<FloorMap>(e =>
        {
            e.Property(m => m.Id).ValueGeneratedNever();
            e.HasOne<Location>().WithMany().HasForeignKey(m => m.LocationId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(m => m.Pins).WithOne().HasForeignKey(p => p.MapId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(m => m.Rooms).WithOne().HasForeignKey(r => r.MapId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MapRoom>(e =>
        {
            e.Property(r => r.Id).ValueGeneratedNever();
            e.HasIndex(r => r.LocationId).IsUnique();
            Json(e.Property(r => r.Corners));
            e.HasOne<Location>().WithMany().HasForeignKey(r => r.LocationId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<FloorImage>(e =>
        {
            e.HasKey(i => i.MapId);
            e.HasOne<FloorMap>().WithOne().HasForeignKey<FloorImage>(i => i.MapId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MapPin>(e =>
        {
            e.Property(p => p.Id).ValueGeneratedNever();
            e.HasIndex(p => p.DeviceId).IsUnique();
            e.HasIndex(p => p.RackId).IsUnique();
            e.HasOne<Device>().WithMany().HasForeignKey(p => p.DeviceId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Rack>().WithMany().HasForeignKey(p => p.RackId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<Change>(e =>
        {
            e.Property(c => c.Id).ValueGeneratedNever();
            e.Property(c => c.Outcome).HasConversion<string>();
            Json(e.Property(c => c.Request));
            Json(e.Property(c => c.Undo).IsRequired(false));
            Json(e.Property(c => c.Values));
            Json(e.Property(c => c.Notes));
            Json(e.Property(c => c.Affected));
            e.HasIndex(c => new { c.DeviceId, c.ProposedAt });
            e.HasIndex(c => c.Outcome);
            // The history stays when the device or source is gone.
            e.HasOne<Source>().WithMany().HasForeignKey(c => c.SourceId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Device>().WithMany().HasForeignKey(c => c.DeviceId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<ApiToken>(e =>
        {
            e.Property(t => t.Id).ValueGeneratedNever();
            e.HasIndex(t => t.Hash).IsUnique();
        });
        builder.Entity<HistoryEvent>(e =>
        {
            e.Property(h => h.Kind).HasConversion<string>();
            e.HasIndex(h => h.At);
            e.HasOne<Device>().WithMany().HasForeignKey(h => h.DeviceId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<Alert>(e =>
        {
            e.Property(a => a.Id).ValueGeneratedNever();
            e.Property(a => a.Kind).HasConversion<string>();
            e.HasIndex(a => a.Key).IsUnique();
        });
        builder.Entity<AlertSettings>(e =>
        {
            e.Property(s => s.Id).ValueGeneratedNever();
            e.Property(s => s.WebhookFormat).HasConversion<string>();
            e.Property(s => s.MailSecurity).HasConversion<string>();
            e.PrimitiveCollection(s => s.Muted).ElementType().HasConversion<string>();
        });
        builder.Entity<Report>(e =>
        {
            e.Property(r => r.Id).ValueGeneratedNever();
            e.Property(r => r.Kind).HasConversion<string>().HasDefaultValue(ReportKind.Status).HasSentinel(ReportKind.Status);
            Json(e.Property(r => r.Sections));
            e.HasIndex(r => r.MadeAt);
        });
        builder.Entity<ReportSchedule>(e =>
        {
            e.Property(s => s.Id).ValueGeneratedNever();
            e.Property(s => s.Cadence).HasConversion<string>();
        });
        builder.Entity<ModelServer>(e =>
        {
            e.Property(s => s.Id).ValueGeneratedNever();
            e.Property(s => s.Api).HasConversion<string>();
        });
        builder.Entity<Question>(e =>
        {
            e.Property(q => q.Id).ValueGeneratedNever();
            e.Property(q => q.About).HasConversion<string>();
            Json(e.Property(q => q.Steps));
            e.HasIndex(q => new { q.UserId, q.AskedAt });
            e.HasOne<NexusUser>().WithMany().HasForeignKey(q => q.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MachineSoftware>(e =>
        {
            e.HasKey(m => m.SourceId);
            Json(e.Property(m => m.Troubles).IsRequired(false));
            e.HasOne<Source>().WithOne().HasForeignKey<MachineSoftware>(m => m.SourceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<SoftwareItem>(e =>
        {
            e.Property(i => i.Form).HasConversion<string>();
            Json(e.Property(i => i.Owners).IsRequired(false));
            e.HasIndex(i => new { i.SourceId, i.Form, i.ItemId }).IsUnique();
            e.HasOne<Source>().WithMany().HasForeignKey(i => i.SourceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<SoftwareLog>(e =>
        {
            e.HasKey(l => l.JobId);
            e.HasOne<SoftwareJob>().WithOne().HasForeignKey<SoftwareLog>(l => l.JobId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<SoftwareJob>(e =>
        {
            e.Property(j => j.Id).ValueGeneratedNever();
            e.Property(j => j.Action).HasConversion<string>();
            e.Property(j => j.State).HasConversion<string>();
            Json(e.Property(j => j.Targets));
            Json(e.Property(j => j.Changes));
            Json(e.Property(j => j.Notes));
            Json(e.Property(j => j.Wake).IsRequired(false));
            e.HasIndex(j => new { j.SourceId, j.AskedAt });
            e.HasIndex(j => j.State);
            e.HasIndex(j => j.BatchId);
            // A rule runs once in each window, whatever happens at the same moment.
            e.HasIndex(j => new { j.SourceId, j.RuleId, j.WindowStart }).IsUnique();
            // The history stays when the agent, device or rule is gone.
            e.HasOne<Source>().WithMany().HasForeignKey(j => j.SourceId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Device>().WithMany().HasForeignKey(j => j.DeviceId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<UpdateRule>().WithMany().HasForeignKey(j => j.RuleId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<BatteryRule>().WithMany().HasForeignKey(j => j.BatteryRuleId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<BatteryRule>(e =>
        {
            e.Property(r => r.Id).ValueGeneratedNever();
            e.HasIndex(r => r.DeviceId).IsUnique();
            e.HasOne<Device>().WithMany().HasForeignKey(r => r.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<UpdateRule>(e =>
        {
            e.Property(r => r.Id).ValueGeneratedNever();
            e.PrimitiveCollection(r => r.Days).ElementType().HasConversion<string>();
        });
        builder.Entity<VulnerabilityFeed>(e => e.HasKey(f => f.Name));
        builder.Entity<SystemRelease>(e => e.HasKey(r => new { r.System, r.Key }));
        builder.Entity<KnownVulnerability>(e =>
        {
            e.Property(v => v.Severity).HasConversion<string>();
            e.HasIndex(v => new { v.Feed, v.Package });
        });
        builder.Entity<Rating>(e => e.HasKey(r => r.Cve)); // some 400,000, so the severity stays a number
        builder.Entity<Advisory>(e =>
        {
            e.HasKey(a => a.Url);
            e.HasIndex(a => a.PublishedAt);
        });
        builder.Entity<ImageScan>(e =>
        {
            e.Property(s => s.Id).ValueGeneratedNever();
            e.HasIndex(s => new { s.SourceId, s.ImageId }).IsUnique();
            Facts(e.Property(s => s.Facts));
            e.HasOne<Source>().WithMany().HasForeignKey(s => s.SourceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<Finding>(e =>
        {
            e.HasKey(f => new { f.SourceId, f.Cve, f.Package });
            e.Property(f => f.Severity).HasConversion<string>();
            e.HasOne<Source>().WithMany().HasForeignKey(f => f.SourceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<Location>(e =>
        {
            e.Property(l => l.Id).ValueGeneratedNever();
            e.Property(l => l.Kind).HasConversion<string>();
            e.HasOne<Location>().WithMany().HasForeignKey(l => l.ParentId).OnDelete(DeleteBehavior.Restrict);
        });
    }

    /// <summary>What a source said. Compared as JSON: the lists in it make two equal facts look different.</summary>
    private static void Facts<T>(PropertyBuilder<T> property) => property.HasColumnType("jsonb").HasConversion(
        f => JsonSerializer.Serialize(f, NetworkJson.Options), f => JsonSerializer.Deserialize<T>(f, NetworkJson.Options)!,
        new ValueComparer<T>((a, b) => JsonSerializer.Serialize(a, NetworkJson.Options) == JsonSerializer.Serialize(b, NetworkJson.Options), f => 0, f => f));

    /// <summary>Stored once and never edited.</summary>
    private static void Json<T>(PropertyBuilder<T> property) => property.HasColumnType("jsonb").HasConversion(
        v => JsonSerializer.Serialize(v, NetworkJson.Options), v => JsonSerializer.Deserialize<T>(v, NetworkJson.Options)!, new ValueComparer<T>((a, b) => ReferenceEquals(a, b), v => 0, v => v));

    /// <summary>Adds a line to the audit log, which is saved together with the change itself.</summary>
    public void Record(ClaimsPrincipal user, string action, string target, object? before, object? after) =>
        Audit.Add(AuditEntry.For(user.Identity!.Name!, action, target, before, after));

    /// <summary>The agent that reads a UPS now. Null when none does.</summary>
    public async Task<Guid?> ReaderOfUpsAsync(Guid deviceId, CancellationToken ct) =>
        (await Records.AsNoTracking().Where(r => r.DeviceId == deviceId && r.MissingSince == null && r.Key.StartsWith("ups/")).ToListAsync(ct)).Where(r => r.Facts.Ups is not null).MaxBy(r => r.LastSeenAt)?.SourceId;

    /// <summary>Serialises changes that must see each other. Released when the transaction ends.</summary>
    public Task LockAsync(NexusLock which, CancellationToken ct) =>
        Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({(long)which})", ct);
}
