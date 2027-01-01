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

/// <summary>Waiting updates by program, to bring the same one to every machine that needs it. The handler is for Admins, and only asks for previews.</summary>
[Authorize(Capabilities.RunCollections)]
public sealed class ListUpdatesModel(NexusDbContext db, SoftwareChanger changer) : PageModel
{
    private const int MaxRows = 200;

    /// <param name="Obstacle">Why it can't be updated from here now. Null when it can.</param>
    public sealed record Place(Guid SourceId, string Machine, string? Version, string Available, string? Obstacle);

    public sealed record Row(string Value, string Name, string? User, bool IsSecurity, List<Place> Places)
    {
        public bool CanUpdate => Places.Exists(p => p.Obstacle is null);
    }

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public bool Security { get; set; }

    /// <summary>Tick everything that is shown.</summary>
    [BindProperty(SupportsGet = true)] public bool Choose { get; set; }
    [BindProperty] public List<string> Targets { get; set; } = [];
    [BindProperty] public bool MayRestart { get; set; }
    public List<Row> Rows { get; private set; } = [];
    public int Total { get; private set; }
    public bool CanChange => User.Can(Capabilities.ChangeDevices) && Rows.Exists(r => r.CanUpdate);

    public Task OnGetAsync(CancellationToken ct) => LoadAsync(ct);

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!User.Can(Capabilities.ChangeDevices))
            return Forbid();
        try
        {
            if (GetMachineModel.Parse(Targets) is not { Count: > 0 } targets)
                throw new ChangeRefusedException("Choose at least one program first.");
            var ids = targets.Select(t => t.Id).ToList();
            var machines = await db.Agents.AsNoTracking().ToDictionaryAsync(a => a.SourceId, a => a.WorkAskedAt, ct);
            var able = (await db.Sources.AsNoTracking().Where(s => s.Kind == SourceKind.Agent).ToListAsync(ct)).Where(s => ListSoftwareModel.ObstacleOf(s, machines.GetValueOrDefault(s.Id)) is null).Select(s => s.Id).ToList();
            var items = await db.Software.AsNoTracking().Where(i => able.Contains(i.SourceId) && ids.Contains(i.ItemId) && i.Available != null && i.IsManaged).ToListAsync(ct);
            var requests = items.Select(i => (i.SourceId, Target: new WorkTarget(i.ItemId, i.Form))).Where(x => targets.Contains(x.Target)).GroupBy(x => x.SourceId)
                .Select(g => new SoftwareRequest(g.Key, WorkAction.Update) { Targets = [.. g.Select(x => x.Target)], MayRestart = MayRestart }).ToList();
            if (requests.Count == 0)
                throw new ChangeRefusedException("No machine that can be changed now waits for this update any more.");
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
        var items = db.Software.AsNoTracking().Where(i => i.Available != null);
        if ((Q = Q.OrNull()) is { Length: <= 100 } text && text.ToLower() is var words)
            items = items.Where(i => i.Name.ToLower().Contains(words) || i.ItemId.ToLower().Contains(words) || i.Source!.ToLower().Contains(words)); // vulnerabilities go by what it was built from
        var groups = (await items.ToListAsync(ct)).GroupBy(i => (i.Form, i.ItemId)).Where(g => !Security || g.Any(i => i.IsSecurity)).ToList();
        Total = groups.Count;
        Rows = [.. groups.Select(g => new Row(GetMachineModel.ValueOf(g.First()), g.First().Name, g.First().User, g.Any(i => i.IsSecurity),
                [.. g.Select(i => new Place(i.SourceId, sources[i.SourceId].Name, i.Version, i.Available!, i.IsManaged ? ListSoftwareModel.ObstacleOf(sources[i.SourceId], asked.GetValueOrDefault(i.SourceId)) : i.Form == SoftwareForm.UserApplication ? "Only while this user is signed in" : "Only by hand"))
                    .OrderBy(p => Labels.SortKey(p.Machine), StringComparer.Ordinal)]))
            .OrderByDescending(r => r.IsSecurity).ThenByDescending(r => r.Places.Count).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Take(MaxRows)];
    }
}
