using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

/// <summary>Loads what is published, and what Nexus knows about where that leads.</summary>
public sealed class ExposureReader(NexusDbContext db)
{
    /// <summary>A site, or a path of it that leads somewhere else.</summary>
    /// <param name="Path">Null for the site itself.</param>
    /// <param name="SignIn">The service where visitors sign in first here.</param>
    /// <param name="Destination">Null when visitors are only sent on to another site.</param>
    public sealed record Entry(Site Site, string? Path, AccessFact Access, string? SignIn, Destination? Destination);

    /// <param name="Hosts">With those that are gone, last.</param>
    public sealed record Result(List<Site> Sites, List<ContainerHost> Hosts, Exposures Exposures)
    {
        public List<Entry> Entries(Site site)
        {
            var facts = site.Facts;
            return
            [
                new(site, null, facts.Access, facts.SignIn, facts.Backend is { } backend ? Exposures.Resolve(backend) : null),
                .. facts.Paths.Select(p => new Entry(site, p.Path, p.Access ?? facts.Access, p.SkipsSignIn ? null : facts.SignIn, Exposures.Resolve(p.Backend))),
            ];
        }
    }

    public async Task<Result> ReadAsync(IEnumerable<Device> devices, CancellationToken ct)
    {
        var hosts = await db.ContainerHosts.AsNoTracking().ToListAsync(ct);
        return new([.. (await db.Sites.AsNoTracking().ToListAsync(ct)).OrderBy(s => s.Facts.Address, StringComparer.OrdinalIgnoreCase)],
            [.. hosts.OrderBy(h => h.MissingSince is not null).ThenBy(h => h.Facts.Name, StringComparer.CurrentCultureIgnoreCase)], new(hosts, devices));
    }
}
