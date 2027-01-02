using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Software;

/// <summary>What CERTs published, and what of it may be about something here. That is worked out here, each time.</summary>
[Authorize(Capabilities.RunCollections)]
public sealed class ListAdvisoriesModel(NexusDbContext db, IOptions<NexusOptions> options) : PageModel
{
    private const int MaxRows = 100;

    /// <param name="Found">Vulnerabilities in it that a machine or image has.</param>
    /// <param name="Makers">Makers of devices here that its title names.</param>
    public sealed record Row(Advisory Advisory, List<string> Found, List<string> Makers);

    public List<Row> Rows { get; private set; } = [];
    public List<VulnerabilityFeed> Feeds { get; private set; } = [];
    public bool IsOn => options.Value.VulnerabilityFeeds;

    public async Task OnGetAsync(CancellationToken ct)
    {
        Feeds = await db.VulnerabilityFeeds.AsNoTracking().Where(f => RefreshVulnerabilities.Publishers.Contains(f.Name)).OrderBy(f => f.Name).ToListAsync(ct);
        var advisories = await db.Advisories.AsNoTracking().OrderByDescending(a => a.PublishedAt).Take(MaxRows).ToListAsync(ct);
        var named = advisories.SelectMany(a => a.Cves).Distinct().ToList();
        var here = (await db.Findings.Where(f => named.Contains(f.Cve)).Select(f => f.Cve).Distinct().ToListAsync(ct)).ToHashSet();
        here.UnionWith((await db.ImageScans.AsNoTracking().ToListAsync(ct)).SelectMany(s => s.Facts.Findings).Select(f => f.Id));
        var makers = Advisories.MakersOf((await db.Devices.AsNoTracking().Where(d => d.Status != DeviceStatus.Retired).ToListAsync(ct)).Select(d => d.Manufacturer));
        Rows = [.. advisories.Select(a => new Row(a, [.. a.Cves.Where(here.Contains)], [.. makers.Where(m => Advisories.Names(a.Title, m))]))];
    }
}
