using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Software;

/// <summary>All machines, and a search through all of them. Not for Viewers: it is also a list of weak spots.</summary>
[Authorize(Capabilities.RunCollections)]
public sealed class ListSoftwareModel(NexusDbContext db) : PageModel
{
    public const int MaxHits = 200;

    public sealed record Row(MachineSoftware Machine, string Name, int Installed, int Updates, int Security, int Vulnerable, int Exploited, bool IsChecked);

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    public List<Row> Rows { get; private set; } = [];
    public List<(SoftwareItem Item, string Machine)> Hits { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var names = await db.Sources.AsNoTracking().Where(s => s.Kind == SourceKind.Agent).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        var counts = await db.Software.GroupBy(i => i.SourceId).Select(g => new { g.Key, Installed = g.Count(i => i.Version != null), Updates = g.Count(i => i.Available != null), Security = g.Count(i => i.Available != null && i.IsSecurity) }).ToDictionaryAsync(c => c.Key, ct);
        var findings = await db.Findings.Where(f => f.Fixed != null).GroupBy(f => f.SourceId).Select(g => new { g.Key, All = g.Select(f => f.Cve).Distinct().Count(), Exploited = g.Where(f => f.IsExploited).Select(f => f.Cve).Distinct().Count() }).ToDictionaryAsync(c => c.Key, ct);
        var feeds = await db.VulnerabilityFeeds.Where(f => f.ReadAt != null).Select(f => f.Name).ToListAsync(ct);
        Rows = [.. (await db.Machines.AsNoTracking().ToListAsync(ct)).Select(m => (Machine: m, Count: counts.GetValueOrDefault(m.SourceId), Found: findings.GetValueOrDefault(m.SourceId)))
            .Select(x => new Row(x.Machine, names[x.Machine.SourceId], x.Count?.Installed ?? 0, x.Count?.Updates ?? 0, x.Count?.Security ?? 0, x.Found?.All ?? 0, x.Found?.Exploited ?? 0, Vulnerabilities.FeedOf(x.Machine) is { } feed && feeds.Contains(feed)))
            .OrderBy(r => Labels.SortKey(r.Name), StringComparer.Ordinal)];
        if ((Q = Q.OrNull()) is not { Length: <= 100 } text)
            return;
        var words = text.ToLower();
        Hits = [.. (await db.Software.AsNoTracking().Where(i => i.Version != null && (i.Name.ToLower().Contains(words) || i.ItemId.ToLower().Contains(words))).OrderBy(i => i.Name).ThenBy(i => i.SourceId).Take(MaxHits).ToListAsync(ct)).Select(i => (i, names[i.SourceId]))];
    }
}
