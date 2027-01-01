using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Features.Software;

/// <summary>
/// All machines, and a search through all of them. Not for Viewers: it is also a list of weak spots. The handlers are for Admins, and
/// only ask the chosen machines for a preview.
/// </summary>
[Authorize(Capabilities.RunCollections)]
public sealed class ListSoftwareModel(NexusDbContext db, SoftwareChanger changer) : PageModel
{
    public const int MaxHits = 200;
    private const int RecentBatches = 5;

    /// <param name="Obstacle">Why it can't be changed from here now. Null when it can.</param>
    public sealed record Row(MachineSoftware Machine, string Name, int Installed, int Updates, int Security, int Vulnerable, int Exploited, bool IsChecked, string? Obstacle, SoftwareJob? Open, ReleaseState? Release);

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }

    /// <summary>Which machines are ticked to start with: security, updates or restart.</summary>
    [BindProperty(SupportsGet = true)] public string? Choose { get; set; }
    [BindProperty] public List<Guid> Machines { get; set; } = [];
    [BindProperty] public bool MayRestart { get; set; }
    public List<Row> Rows { get; private set; } = [];
    public List<(SoftwareItem Item, string Machine)> Hits { get; private set; } = [];

    /// <summary>The last changes that were asked of several machines at once.</summary>
    public List<List<SoftwareJob>> Batches { get; private set; } = [];
    public bool CanChange => User.Can(Capabilities.ChangeDevices) && Rows.Exists(r => r.Obstacle is null);

    public int Count(string choice) => Rows.Count(r => Fits(r, choice));
    public bool IsChosen(Row row) => row.Obstacle is null && (Machines.Contains(row.Machine.SourceId) || Fits(row, Choose));

    private static bool Fits(Row row, string? choice) => row.Obstacle is null && choice switch
    {
        "security" => row.Security > 0,
        "updates" => row.Updates > 0,
        "restart" => row.Machine.RestartNeeded,
        _ => false,
    };

    public Task OnGetAsync(CancellationToken ct) => LoadAsync(ct);

    public Task<IActionResult> OnPostUpdateSecurityAsync(CancellationToken ct) => AskAsync(WorkAction.UpdateAll, true, ct);
    public Task<IActionResult> OnPostUpdateAllAsync(CancellationToken ct) => AskAsync(WorkAction.UpdateAll, false, ct);
    public Task<IActionResult> OnPostRestartAsync(CancellationToken ct) => AskAsync(WorkAction.Restart, false, ct);
    public Task<IActionResult> OnPostShutDownAsync(CancellationToken ct) => AskAsync(WorkAction.ShutDown, false, ct);

    private async Task<IActionResult> AskAsync(WorkAction action, bool securityOnly, CancellationToken ct)
    {
        if (!User.Can(Capabilities.ChangeDevices))
            return Forbid();
        try
        {
            var requests = Machines.Distinct().Select(id => new SoftwareRequest(id, action) { SecurityOnly = securityOnly, MayRestart = MayRestart && !SoftwareJob.IsPowerOff(action) }).ToList();
            return Redirect($"/software/batches/{await changer.AskAsync(User, requests, ct)}");
        }
        catch (SourceException e)
        {
            ModelState.AddModelError("", e.Message);
            await LoadAsync(ct);
            return Page();
        }
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var sources = await db.Sources.AsNoTracking().Where(s => s.Kind == SourceKind.Agent).ToDictionaryAsync(s => s.Id, ct);
        var asked = await db.Agents.AsNoTracking().ToDictionaryAsync(a => a.SourceId, a => a.WorkAskedAt, ct);
        var counts = await db.Software.GroupBy(i => i.SourceId).Select(g => new { g.Key, Installed = g.Count(i => i.Version != null), Updates = g.Count(i => i.Available != null && i.Form != SoftwareForm.UserApplication), Security = g.Count(i => i.Available != null && i.IsSecurity) }).ToDictionaryAsync(c => c.Key, ct);
        var findings = await db.Findings.Where(f => f.Fixed != null).GroupBy(f => f.SourceId).Select(g => new { g.Key, All = g.Select(f => f.Cve).Distinct().Count(), Exploited = g.Where(f => f.IsExploited).Select(f => f.Cve).Distinct().Count() }).ToDictionaryAsync(c => c.Key, ct);
        var feeds = await db.VulnerabilityFeeds.Where(f => f.ReadAt != null).Select(f => f.Name).ToListAsync(ct);
        var open = (await db.SoftwareJobs.AsNoTracking().Where(j => j.SourceId != null && (j.State == JobState.Asked || j.State == JobState.Planned || j.State == JobState.Confirmed || j.State == JobState.Running)).ToListAsync(ct)).ToLookup(j => j.SourceId);
        var releases = await db.ReadReleasesAsync(DateTimeOffset.UtcNow, ct);
        Rows = [.. (await db.Machines.AsNoTracking().ToListAsync(ct)).Select(m => (Machine: m, Source: sources[m.SourceId], Count: counts.GetValueOrDefault(m.SourceId), Found: findings.GetValueOrDefault(m.SourceId)))
            .Select(x => new Row(x.Machine, x.Source.Name, x.Count?.Installed ?? 0, x.Count?.Updates ?? 0, x.Count?.Security ?? 0, x.Found?.All ?? 0, x.Found?.Exploited ?? 0, Vulnerabilities.FeedOf(x.Machine) is { } feed && feeds.Contains(feed),
                ObstacleOf(x.Source, asked.GetValueOrDefault(x.Source.Id)), open[x.Source.Id].MaxBy(j => j.AskedAt), releases.GetValueOrDefault(x.Source.Id)))
            .OrderBy(r => Labels.SortKey(r.Name), StringComparer.Ordinal)];

        var batches = await db.SoftwareJobs.Where(j => j.BatchId != null).GroupBy(j => j.BatchId).OrderByDescending(g => g.Max(j => j.AskedAt)).Take(RecentBatches).Select(g => g.Key).ToListAsync(ct);
        Batches = [.. (await db.SoftwareJobs.AsNoTracking().Where(j => batches.Contains(j.BatchId)).ToListAsync(ct)).GroupBy(j => j.BatchId).Select(g => g.ToList()).OrderByDescending(b => b.Max(j => j.AskedAt))];

        if ((Q = Q.OrNull()) is not { Length: <= 100 } text)
            return;
        var words = text.ToLower();
        Hits = [.. (await db.Software.AsNoTracking().Where(i => i.Version != null && (i.Name.ToLower().Contains(words) || i.ItemId.ToLower().Contains(words))).OrderBy(i => i.Name).ThenBy(i => i.SourceId).Take(MaxHits).ToListAsync(ct)).Select(i => (i, sources[i.SourceId].Name))];
    }

    /// <summary>For people. <see cref="SoftwareChanger"/> checks it again.</summary>
    public static string? ObstacleOf(Source source, DateTimeOffset? askedAt) =>
        source is not { Enabled: true, ChangesEnabled: true } ? "Changes not allowed" : askedAt is null || DateTimeOffset.UtcNow - askedAt > SoftwareChanger.Reachable ? "Not reachable now" : null;
}
