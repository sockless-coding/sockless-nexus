using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Software;

/// <summary>The images of the containers that Sockless Port knows, with what its scanner found.</summary>
[Authorize(Capabilities.RunCollections)]
public sealed class ListImagesModel(NexusDbContext db) : PageModel
{
    /// <param name="Scan">Null when it wasn't scanned.</param>
    /// <param name="Fixable">Vulnerabilities with a solution.</param>
    public sealed record Row(string Name, List<string> Containers, ImageScan? Scan, int Fixable, int Exploited);

    public List<Row> Rows { get; private set; } = [];
    public bool HasPort { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        HasPort = await db.Sources.AnyAsync(s => s.Kind == SourceKind.Port, ct);
        var scans = (await db.ImageScans.AsNoTracking().ToListAsync(ct)).ToDictionary(s => (s.SourceId, s.ImageId));
        var exploited = (await db.VulnerabilityFeeds.AsNoTracking().Where(f => f.Name == VulnerabilityFeed.Exploited).Select(f => f.Items).FirstOrDefaultAsync(ct) ?? []).ToHashSet();
        Rows = [.. from host in await db.ContainerHosts.AsNoTracking().Where(h => h.MissingSince == null).ToListAsync(ct)
                   from container in host.Facts.Containers
                   group (Name: $"{container.Name} on {host.Facts.Name}", container.Image) by (host.SourceId, Id: container.ImageId ?? container.Image ?? "") into image
                   let scan = scans.GetValueOrDefault(image.Key)
                   let found = (scan?.Facts.Findings ?? []).Select(f => f.Id).Distinct().ToList()
                   let row = new Row(image.First().Image ?? scan?.Facts.Name ?? image.Key.Id, [.. image.Select(c => c.Name).Order(StringComparer.OrdinalIgnoreCase)], scan, found.Count, found.Count(exploited.Contains))
                   orderby row.Exploited descending, scan?.Facts.Critical descending, scan?.Facts.High descending, row.Name
                   select row];
    }
}
