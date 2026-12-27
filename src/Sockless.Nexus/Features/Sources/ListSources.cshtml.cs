using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Sources;

public sealed record SourceState(Source Source, CollectionRun? Last, bool Running)
{
    public (string Tone, string Text) Badge => (Source.Enabled, Running, Last?.Outcome) switch
    {
        (false, _, _) => ("", "Off"),
        (_, true, _) => ("info", "Collecting"),
        (_, _, null) => ("info", "Waiting"),
        (_, _, RunOutcome.Complete) => ("success", "Working"),
        (_, _, RunOutcome.Partial) => ("warning", "Incomplete"),
        _ => ("danger", "Failing"),
    };
}

[Authorize(Capabilities.RunCollections)]
public sealed class ListSourcesModel(NexusDbContext db, CollectionRunner runner, IEnumerable<ICollector> collectors) : PageModel
{
    public List<SourceState> Rows { get; private set; } = [];
    public IEnumerable<ICollector> Collectors => collectors;
    public string Label(SourceKind kind) => runner.For(kind).Label;

    public async Task OnGetAsync(CancellationToken ct)
    {
        foreach (var source in await db.Sources.AsNoTracking().Where(s => s.Kind != SourceKind.Agent).OrderBy(s => s.Name).ToListAsync(ct))
            Rows.Add(new(source, await db.Runs.AsNoTracking().Where(r => r.SourceId == source.Id).OrderByDescending(r => r.StartedAt).FirstOrDefaultAsync(ct), runner.IsRunning(source.Id)));
    }
}
