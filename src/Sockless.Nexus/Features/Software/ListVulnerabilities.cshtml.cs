using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Software;

/// <summary>Known vulnerabilities on all machines, or on one. Not for Viewers: it says where to attack.</summary>
[Authorize(Capabilities.RunCollections)]
public sealed class ListVulnerabilitiesModel(NexusDbContext db, IOptions<NexusOptions> options) : PageModel
{
    private const int MaxRows = 300;

    public sealed record Row(string Cve, string Package, string? Fixed, Severity Severity, bool IsExploited, string Summary, List<(Guid Id, string Name)> Machines);

    [BindProperty(SupportsGet = true)] public Guid? Machine { get; set; }

    /// <summary>Also those that nothing can be done about yet.</summary>
    [BindProperty(SupportsGet = true)] public bool All { get; set; }
    public string? MachineName { get; private set; }
    public List<Row> Rows { get; private set; } = [];
    public int Total { get; private set; }
    public List<VulnerabilityFeed> Feeds { get; private set; } = [];
    public List<string> Waiting { get; private set; } = [];
    public bool IsOn => options.Value.VulnerabilityFeeds;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        var names = await db.Sources.AsNoTracking().Where(s => s.Kind == SourceKind.Agent).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        if (Machine is { } id && !names.ContainsKey(id))
            return NotFound();
        MachineName = Machine is { } one ? names[one] : null;
        Feeds = await db.VulnerabilityFeeds.AsNoTracking().Where(f => !RefreshVulnerabilities.Publishers.Contains(f.Name)).OrderBy(f => f.Name).ToListAsync(ct);
        Waiting = [.. (await db.Machines.AsNoTracking().Where(m => Machine == null || m.SourceId == Machine).ToListAsync(ct)).Where(m => Vulnerabilities.FeedOf(m) is { } feed && !Feeds.Exists(f => f.Name == feed && f.ReadAt is not null)).Select(m => names[m.SourceId])];

        var found = await db.Findings.AsNoTracking().Where(f => (Machine == null || f.SourceId == Machine) && (All || f.Fixed != null)).ToListAsync(ct);
        var groups = found.GroupBy(f => (f.Cve, f.Package, f.Fixed)).ToList();
        Total = groups.Count;
        Rows = [.. groups.Select(g => new Row(g.Key.Cve, g.Key.Package, g.Key.Fixed, g.Max(f => f.Severity), g.Any(f => f.IsExploited), g.First().Summary, [.. g.Select(f => (f.SourceId, names[f.SourceId])).OrderBy(m => m.Item2, StringComparer.OrdinalIgnoreCase)]))
            .OrderByDescending(r => r.IsExploited).ThenByDescending(r => r.Severity).ThenByDescending(r => Labels.SortKey(r.Cve), StringComparer.Ordinal).Take(MaxRows)];
        return Page();
    }
}
